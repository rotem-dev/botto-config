using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Registry;
using ConfigurationService.TestSupport;

namespace ConfigurationService.UnitTests;

/// <summary>Admin-managed registry (ADR-0002 Q1, fallback A) over the in-memory store, and the precedence rules between manual entries and the optional Keycloak sync.</summary>
public sealed class RegistryAdminTests
{
    private static readonly Principal Admin = Env.Admin;
    private static readonly Principal Editor = new("editor", "Editor") { Kind = PrincipalKind.Editor, Access = VisibilityFilter.All };
    private static readonly Principal Consumer = new("sa", "SA") { Kind = PrincipalKind.Consumer, ConsumerPair = new PairRef(Guid.NewGuid(), Guid.NewGuid()) };
    private static readonly Principal Nobody = new("nobody");

    private readonly InMemoryStore _store = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc));
    private RegistryAdminService Svc => new(_store, _clock);

    private async Task<long> RevisionAsync() => (await _store.GetCurrentRevisionAsync()).Number;

    private async Task<(Tenant Acme, Application Billing, ServiceAccount Account)> BootstrapAsync()
    {
        var acme = (await Svc.CreateTenantAsync(Admin, new TenantInput(Guid.NewGuid(), "acme", "Acme"))).Value!;
        var billing = (await Svc.CreateApplicationAsync(Admin, new ApplicationInput("billing", "Billing"))).Value!;
        var account = (await Svc.CreateServiceAccountAsync(Admin, new ServiceAccountInput("billing-acme", billing.Id, acme.Id))).Value!;
        return (acme, billing, account);
    }

    // ------------------------------------------------------------------ deny by default

    [Fact]
    public async Task Only_platform_administrators_may_change_the_registry_even_if_the_route_class_were_bypassed()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var before = await RevisionAsync();
        foreach (var p in new[] { Editor, Consumer, Nobody })
        {
            Assert.Equal(FailureKind.Forbidden, (await Svc.CreateTenantAsync(p, new TenantInput(Guid.NewGuid(), "x", null))).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.UpdateTenantAsync(p, acme.Id, new TenantInput(null, "x", null), acme.RowVersion)).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.SetTenantActiveAsync(p, acme.Id, false, acme.RowVersion)).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.CreateApplicationAsync(p, new ApplicationInput("x", null))).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.SetApplicationActiveAsync(p, billing.Id, false, billing.RowVersion)).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.CreateServiceAccountAsync(p, new ServiceAccountInput("x", billing.Id, acme.Id))).Failure);
            Assert.Equal(FailureKind.Forbidden, (await Svc.SetServiceAccountActiveAsync(p, account.Id, false, account.RowVersion)).Failure);
        }
        Assert.Equal(before, await RevisionAsync());   // nothing written, no revision consumed
        await using var read = await _store.BeginReadAsync();
        Assert.True((await read.Reader.GetServiceAccountAsync(account.Id))!.Active);
    }

    // ------------------------------------------------------------------ happy paths and audit

    [Fact]
    public async Task Bootstrap_creates_manual_active_entries_with_audit_records()
    {
        var (acme, billing, account) = await BootstrapAsync();
        Assert.All(new object[] { acme, billing, account }, e => Assert.NotNull(e));
        Assert.Equal(RegistrySource.Manual, acme.Source);
        Assert.True(acme.Active && billing.Active && account.Active);
        Assert.Equal(1, acme.RowVersion);
        Assert.Equal(3, await RevisionAsync());

        await using var read = await _store.BeginReadAsync();
        var changes = await read.Reader.ListRegistryChangesAsync(null, null, null, 10);
        Assert.Equal(3, changes.Count);
        Assert.Equal([RegistryEntity.ServiceAccount, RegistryEntity.Application, RegistryEntity.Tenant], changes.Select(c => c.Entity));   // newest first
        var created = changes[^1];
        Assert.Equal((RegistryOp.Create, "admin-sub", _clock.UtcNow, RegistrySource.Manual), (created.Op, created.ActorSub, created.CreatedUtc, created.Source));
        Assert.Null(created.Before);
        Assert.Equal("acme", (string)created.After!["alias"]!);
        Assert.Contains(changes, c => c.Revision == 3);
    }

    [Fact]
    public async Task Update_and_deactivate_record_before_and_after_and_noops_commit_nothing()
    {
        var (acme, _, _) = await BootstrapAsync();
        var updated = (await Svc.UpdateTenantAsync(Admin, acme.Id, new TenantInput(null, "acme", "Acme Corporation"), acme.RowVersion)).Value!;
        Assert.Equal("Acme Corporation", updated.DisplayName);
        Assert.Equal(4, updated.RowVersion);

        var rev = await RevisionAsync();
        var same = await Svc.UpdateTenantAsync(Admin, acme.Id, new TenantInput(null, "acme", "Acme Corporation"), updated.RowVersion);
        Assert.True(same.Succeeded);
        Assert.Equal(rev, await RevisionAsync());   // identical manual entry: no new revision, no audit row

        var off = (await Svc.SetTenantActiveAsync(Admin, acme.Id, false, updated.RowVersion)).Value!;
        Assert.False(off.Active);
        var again = await Svc.SetTenantActiveAsync(Admin, acme.Id, false, off.RowVersion);
        Assert.True(again.Succeeded);
        Assert.Equal(off.RowVersion, again.Value!.RowVersion);   // idempotent
        var on = (await Svc.SetTenantActiveAsync(Admin, acme.Id, true, off.RowVersion)).Value!;
        Assert.True(on.Active);

        await using var read = await _store.BeginReadAsync();
        var history = await read.Reader.ListRegistryChangesAsync(RegistryEntity.Tenant, acme.Id, null, 10);
        Assert.Equal([RegistryOp.Activate, RegistryOp.Deactivate, RegistryOp.Update, RegistryOp.Create], history.Select(h => h.Op));
        var upd = history[2];
        Assert.Equal("Acme", (string)upd.Before!["displayName"]!);
        Assert.Equal("Acme Corporation", (string)upd.After!["displayName"]!);
        // audit rows carry identifiers and labels only
        Assert.All(history, h => Assert.DoesNotContain("secret", h.After!.ToJsonString(), StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ concurrency, conflicts, validation

    [Fact]
    public async Task Stale_versions_are_conflicts_with_the_current_version_and_unknown_ids_are_not_found()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var stale = await Svc.UpdateTenantAsync(Admin, acme.Id, new TenantInput(null, "acme", "New"), acme.RowVersion + 100);
        Assert.Equal(FailureKind.Conflict, stale.Failure);
        Assert.Equal("stale_version", stale.Errors[0].Code);
        Assert.Equal(acme.RowVersion, stale.Errors[0].CurrentVersion);
        Assert.Equal(FailureKind.Conflict, (await Svc.SetApplicationActiveAsync(Admin, billing.Id, false, 999)).Failure);
        Assert.Equal(FailureKind.Conflict, (await Svc.SetServiceAccountActiveAsync(Admin, account.Id, false, 999)).Failure);
        Assert.Equal(FailureKind.NotFound, (await Svc.SetTenantActiveAsync(Admin, Guid.NewGuid(), false, 1)).Failure);
        await using var read = await _store.BeginReadAsync();
        Assert.Equal("Acme", (await read.Reader.GetTenantAsync(acme.Id))!.DisplayName);
    }

    [Fact]
    public async Task Duplicates_are_conflicts_and_bad_input_is_a_field_level_validation_error()
    {
        var (acme, billing, account) = await BootstrapAsync();
        Assert.Equal("org_id_taken", (await Svc.CreateTenantAsync(Admin, new TenantInput(acme.KeycloakOrgId, "other", null))).Errors[0].Code);
        Assert.Equal("alias_taken", (await Svc.CreateTenantAsync(Admin, new TenantInput(Guid.NewGuid(), "acme", null))).Errors[0].Code);
        Assert.Equal("client_id_taken", (await Svc.CreateApplicationAsync(Admin, new ApplicationInput("billing", null))).Errors[0].Code);
        Assert.Equal("client_id_taken", (await Svc.CreateServiceAccountAsync(Admin, new ServiceAccountInput("billing-acme", billing.Id, acme.Id))).Errors[0].Code);
        var pair = await Svc.CreateServiceAccountAsync(Admin, new ServiceAccountInput("billing-acme-2", billing.Id, acme.Id));
        Assert.Equal((FailureKind.Conflict, "pair_taken"), (pair.Failure!.Value, pair.Errors[0].Code));

        var bad = await Svc.CreateTenantAsync(Admin, new TenantInput(Guid.Empty, " ", null));
        Assert.Equal(FailureKind.Invalid, bad.Failure);
        Assert.Equal(["/alias", "/keycloakOrgId"], bad.Errors.Select(e => e.Pointer).OrderBy(x => x));
        Assert.Equal("invalid_org_id", bad.Errors.Single(e => e.Pointer == "/keycloakOrgId").Code);
        Assert.Equal("invalid_alias", (await Svc.CreateTenantAsync(Admin, new TenantInput(Guid.NewGuid(), "has space", null))).Errors[0].Code);
        Assert.Equal("invalid_client_id", (await Svc.CreateApplicationAsync(Admin, new ApplicationInput("bad\tid", null))).Errors[0].Code);

        var unknown = await Svc.CreateServiceAccountAsync(Admin, new ServiceAccountInput("x", Guid.NewGuid(), Guid.NewGuid()));
        Assert.Equal(["unknown_application", "unknown_tenant"], unknown.Errors.Select(e => e.Code));

        Assert.Equal("immutable_field", (await Svc.UpdateTenantAsync(Admin, acme.Id, new TenantInput(Guid.NewGuid(), "acme", null), acme.RowVersion)).Errors[0].Code);
        Assert.Equal("immutable_field", (await Svc.UpdateApplicationAsync(Admin, billing.Id, new ApplicationInput("renamed", null), billing.RowVersion)).Errors[0].Code);
        Assert.Equal("immutable_field", (await Svc.UpdateServiceAccountAsync(Admin, account.Id, new ServiceAccountInput("renamed", null, null), account.RowVersion)).Errors[0].Code);
    }

    [Fact]
    public async Task Service_account_activation_needs_active_application_and_tenant_and_a_free_pair()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var off = (await Svc.SetServiceAccountActiveAsync(Admin, account.Id, false, account.RowVersion)).Value!;
        var replacement = (await Svc.CreateServiceAccountAsync(Admin, new ServiceAccountInput("billing-acme-v2", billing.Id, acme.Id))).Value!;
        var clash = await Svc.SetServiceAccountActiveAsync(Admin, account.Id, true, off.RowVersion);
        Assert.Equal("pair_taken", clash.Errors[0].Code);   // the replacement already serves the pair

        var offReplacement = (await Svc.SetServiceAccountActiveAsync(Admin, replacement.Id, false, replacement.RowVersion)).Value!;
        var tenantOff = (await Svc.SetTenantActiveAsync(Admin, acme.Id, false, acme.RowVersion)).Value!;
        Assert.Equal("inactive_tenant", (await Svc.SetServiceAccountActiveAsync(Admin, account.Id, true, off.RowVersion)).Errors[0].Code);
        await Svc.SetTenantActiveAsync(Admin, acme.Id, true, tenantOff.RowVersion);
        Assert.True((await Svc.SetServiceAccountActiveAsync(Admin, account.Id, true, off.RowVersion)).Value!.Active);
        Assert.False(offReplacement.Active);
    }

    // ------------------------------------------------------------------ source and precedence between manual entries and the sync

    private sealed class FakeSource : IRegistrySource
    {
        public RegistrySnapshot Snapshot { get; set; } = new([], [], []);
        public Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
    }

    private RegistrySyncService Sync(FakeSource source, RegistrySyncOptions? options = null) => new(_store, source, _store, _store, _clock, options);

    [Fact]
    public async Task Sync_never_deactivates_or_overwrites_manual_entries_and_does_not_count_them_in_the_guard()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var org = Guid.NewGuid();
        var source = new FakeSource { Snapshot = new RegistrySnapshot([new(org, "beta", "Beta")], [new("reports", "Reports")], [new("reports-beta", "reports", org)]) };
        var run = await Sync(source, new RegistrySyncOptions { MaxDeactivationPercent = 1, MaxDeactivationCount = 0 }).RunAsync();   // strictest guard: still passes, the manual rows are not "gone"
        Assert.True(run.Succeeded);
        Assert.Equal(0, run.Deactivated);

        await using var read = await _store.BeginReadAsync();
        Assert.True((await read.Reader.GetTenantAsync(acme.Id))!.Active);
        Assert.True((await read.Reader.GetApplicationAsync(billing.Id))!.Active);
        Assert.True((await read.Reader.GetServiceAccountAsync(account.Id))!.Active);
        Assert.Equal(RegistrySource.Sync, (await read.Reader.GetTenantByOrgIdAsync(org))!.Source);

        // an empty source is still an empty source for the sync rows, but manual rows alone do not trigger the guard
        source.Snapshot = new RegistrySnapshot([], [], []);
        var empty = await Sync(source).RunAsync();
        Assert.Equal("empty_source", empty.ErrorCode);   // the sync-created rows would all go
        await using var read2 = await _store.BeginReadAsync();
        Assert.True((await read2.Reader.GetServiceAccountAsync(account.Id))!.Active);
    }

    [Fact]
    public async Task Sync_reports_conflicts_with_manual_entries_and_does_not_apply_them()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var source = new FakeSource
        {
            Snapshot = new RegistrySnapshot(
                [new(acme.KeycloakOrgId, "acme-renamed", "Acme KC")],
                [new("billing", "Billing KC"), new("reports", "Reports")],
                [new("billing-acme", "reports", acme.KeycloakOrgId),            // same client id, different binding
                 new("billing-acme-kc", "billing", acme.KeycloakOrgId)]),       // other client for a pair a manual account already serves
        };
        var run = await Sync(source).RunAsync();
        Assert.True(run.Succeeded);
        Assert.Equal(3, run.Conflicts!.Count);
        Assert.Contains(run.Conflicts, c => c is { EntityType: "tenant", Reason: "alias_differs_from_manual_entry" });
        Assert.Contains(run.Conflicts, c => c is { EntityType: "service_account", Identifier: "billing-acme", Reason: "binding_differs_from_manual_entry" });
        Assert.Contains(run.Conflicts, c => c is { EntityType: "service_account", Identifier: "billing-acme-kc", Reason: "pair_held_by_manual_entry" });

        await using var read = await _store.BeginReadAsync();
        Assert.Equal(("acme", "Acme"), ((await read.Reader.GetTenantAsync(acme.Id))!.Alias, (await read.Reader.GetTenantAsync(acme.Id))!.DisplayName));
        Assert.Equal("Billing", (await read.Reader.GetApplicationAsync(billing.Id))!.DisplayName);
        var acc = (await read.Reader.GetServiceAccountAsync(account.Id))!;
        Assert.Equal((billing.Id, acme.Id), (acc.ApplicationId, acc.TenantId));
        Assert.Null(await read.Reader.GetServiceAccountByClientAsync("billing-acme-kc"));

        var last = (await _store.GetLastRunAsync())!;
        Assert.Equal(3, last.Conflicts);
        Assert.Contains("billing-acme-kc", last.ConflictDetails);   // identifiers only
    }

    [Fact]
    public async Task Sync_reports_an_alias_held_by_a_manual_tenant_instead_of_creating_a_duplicate_alias()
    {
        var (acme, billing, _) = await BootstrapAsync();
        var other = Guid.NewGuid();
        var source = new FakeSource { Snapshot = new RegistrySnapshot([new(other, "acme", "Other Acme")], [new("billing", "Billing")], [new("billing-other", "billing", other)]) };
        var run = await Sync(source).RunAsync();
        Assert.True(run.Succeeded);
        Assert.Contains(run.Conflicts!, c => c is { EntityType: "tenant", Reason: "alias_taken_by_manual_entry" } && c.Identifier == other.ToString());

        await using var read = await _store.BeginReadAsync();
        Assert.Null(await read.Reader.GetTenantByOrgIdAsync(other));
        Assert.Single(await read.Reader.ListTenantsAsync(), t => t.Alias == "acme");
        Assert.Null(await read.Reader.GetServiceAccountByClientAsync("billing-other"));   // its tenant is not enrolled

        // an existing sync tenant that would take a manual alias keeps its own alias
        var syncOrg = Guid.NewGuid();
        source.Snapshot = new RegistrySnapshot([new(syncOrg, "gamma", "Gamma")], [], []);
        Assert.True((await Sync(source).RunAsync()).Succeeded);
        source.Snapshot = new RegistrySnapshot([new(syncOrg, "acme", "Gamma")], [], []);
        var again = await Sync(source).RunAsync();
        Assert.Contains(again.Conflicts!, c => c.Reason == "alias_taken_by_manual_entry");
        await using var read2 = await _store.BeginReadAsync();
        Assert.Equal("gamma", (await read2.Reader.GetTenantByOrgIdAsync(syncOrg))!.Alias);
    }

    [Fact]
    public async Task Sync_does_not_bind_or_activate_service_accounts_for_an_inactive_manual_tenant_or_application()
    {
        var (acme, billing, account) = await BootstrapAsync();
        var reports = (await Svc.CreateApplicationAsync(Admin, new ApplicationInput("reports", "Reports"))).Value!;
        await Svc.SetServiceAccountActiveAsync(Admin, account.Id, false, account.RowVersion);
        await using (var r = await _store.BeginReadAsync()) acme = (await r.Reader.GetTenantAsync(acme.Id))!;
        await Svc.SetTenantActiveAsync(Admin, acme.Id, false, acme.RowVersion);
        await Svc.SetApplicationActiveAsync(Admin, reports.Id, false, reports.RowVersion);
        var other = Guid.NewGuid();
        var source = new FakeSource
        {
            Snapshot = new RegistrySnapshot(
                [new(acme.KeycloakOrgId, "acme", "Acme"), new(other, "other", "Other")],
                [new("billing", "Billing"), new("reports", "Reports"), new("other-app", "Other")],
                [new("billing-acme", "billing", acme.KeycloakOrgId),   // existing manual account (inactive) on an inactive manual tenant
                 new("sync-new", "other-app", acme.KeycloakOrgId),    // new account on the inactive manual tenant
                 new("reports-other", "reports", other)]),             // new account on an inactive manual application
        };
        var run = await Sync(source).RunAsync();
        Assert.True(run.Succeeded, run.ErrorCode);
        Assert.Contains(run.Conflicts!, c => c is { Identifier: "sync-new", Reason: "tenant_inactive_manual_entry" });
        Assert.Contains(run.Conflicts!, c => c is { Identifier: "reports-other", Reason: "application_inactive_manual_entry" });

        await using var read = await _store.BeginReadAsync();
        Assert.Null(await read.Reader.GetServiceAccountByClientAsync("sync-new"));
        Assert.Null(await read.Reader.GetServiceAccountByClientAsync("reports-other"));
        Assert.False((await read.Reader.GetServiceAccountAsync(account.Id))!.Active);
        Assert.False((await read.Reader.GetTenantAsync(acme.Id))!.Active);
    }

    [Fact]
    public async Task A_manual_edit_adopts_a_sync_entry_and_a_manual_deactivation_survives_the_next_sync()
    {
        var org = Guid.NewGuid();
        var source = new FakeSource { Snapshot = new RegistrySnapshot([new(org, "beta", "Beta")], [new("reports", "Reports")], [new("reports-beta", "reports", org)]) };
        var sync = Sync(source);
        Assert.True((await sync.RunAsync()).Succeeded);
        await using var read = await _store.BeginReadAsync();
        var beta = (await read.Reader.GetTenantByOrgIdAsync(org))!;
        var sa = (await read.Reader.GetServiceAccountByClientAsync("reports-beta"))!;
        Assert.All(new[] { beta.Source, sa.Source }, s => Assert.Equal(RegistrySource.Sync, s));

        // a no-change manual save of a sync row still adopts it
        var adopted = (await Svc.UpdateTenantAsync(Admin, beta.Id, new TenantInput(null, "beta", "Beta"), beta.RowVersion)).Value!;
        Assert.Equal(RegistrySource.Manual, adopted.Source);
        // a manual deactivation of a sync row marks it manual, so the sync (which still lists it) does not bring it back
        var off = (await Svc.SetServiceAccountActiveAsync(Admin, sa.Id, false, sa.RowVersion)).Value!;
        Assert.Equal(RegistrySource.Manual, off.Source);

        Assert.True((await sync.RunAsync()).Succeeded);
        await using var read2 = await _store.BeginReadAsync();
        Assert.False((await read2.Reader.GetServiceAccountAsync(sa.Id))!.Active);
        Assert.Equal(RegistrySource.Manual, (await read2.Reader.GetTenantAsync(beta.Id))!.Source);
    }

    [Fact]
    public async Task Sync_writes_audit_records_under_a_system_actor_and_an_unchanged_run_consumes_no_revision()
    {
        var org = Guid.NewGuid();
        var source = new FakeSource { Snapshot = new RegistrySnapshot([new(org, "beta", "Beta")], [new("reports", "Reports")], [new("reports-beta", "reports", org)]) };
        var sync = Sync(source);
        Assert.True((await sync.RunAsync()).Succeeded);
        var rev = await RevisionAsync();
        Assert.Equal(1, rev);   // one revision for the whole run

        Assert.True((await sync.RunAsync()).Succeeded);
        Assert.Equal(rev, await RevisionAsync());   // nothing changed: rolled back, no revision, no audit rows

        await using var read = await _store.BeginReadAsync();
        var changes = await read.Reader.ListRegistryChangesAsync(null, null, null, 50);
        Assert.Equal(3, changes.Count);
        Assert.All(changes, c => Assert.Equal(("system:registry-sync", RegistrySource.Sync, RegistryOp.Create), (c.ActorSub, c.Source, c.Op)));

        // removing the pair client deactivates it (a sync row), versioned and audited
        source.Snapshot = new RegistrySnapshot([new(org, "beta", "Beta")], [new("reports", "Reports")], []);
        Assert.True((await sync.RunAsync(force: true)).Succeeded);
        await using var read2 = await _store.BeginReadAsync();
        Assert.Equal(RegistryOp.Deactivate, (await read2.Reader.ListRegistryChangesAsync(RegistryEntity.ServiceAccount, null, null, 1))[0].Op);
        Assert.True(await read2.Reader.HasRegistryChangesAsync(rev, rev + 1));
        Assert.False(await read2.Reader.HasRegistryChangesAsync(rev + 1, rev + 5));
    }
}
