using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Registry;

/// <summary>A sync entry that disagrees with a manual registry entry; reported in the sync status, never applied. Identifiers only.</summary>
public sealed record RegistrySyncConflict(string EntityType, string Identifier, string Reason);

public sealed partial class RegistrySyncService
{
    private const string SyncActor = "system:registry-sync";

    private async Task<RegistrySyncResult> ApplyAsync(RegistrySnapshot s, bool force, CancellationToken ct)
    {
        // Ambiguity in the source (two records for one identity, or two clients for one pair) must never half-apply.
        static bool Dup<T, K>(IEnumerable<T> items, Func<T, K> key) where K : notnull => items.GroupBy(key).Any(g => g.Count() > 1);
        if (Dup(s.Tenants, t => t.OrgId) || Dup(s.Applications, a => a.ClientId) || Dup(s.ServiceAccounts, a => a.ClientId)
            || Dup(s.ServiceAccounts, a => (a.ApplicationClientId, a.OrgId)))
            return new RegistrySyncResult(true, false, 0, 0, 0, 0, "ambiguous_source");

        await using var uow = await store.BeginWriteAsync(ct);
        // Same writer lock as the admin registry: a sync run and an admin change never interleave. A run that changes nothing is rolled back (no revision consumed).
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        var deactivated = 0;
        var written = 0;
        var conflicts = new List<RegistrySyncConflict>();

        var existingTenants = (await repo.ListTenantsAsync(ct)).ToDictionary(t => t.KeycloakOrgId);
        var existingApps = (await repo.ListApplicationsAsync(ct)).ToDictionary(a => a.KeycloakClientId);
        var existingAccounts = (await repo.ListServiceAccountsAsync(ct)).ToDictionary(a => a.KeycloakClientId);

        // Precedence: manual rows belong to the administrators. The sync neither deactivates nor overwrites them, and the guard counts sync rows only.
        var syncTenants = existingTenants.Values.Where(t => t.Source == RegistrySource.Sync).ToList();
        var syncApps = existingApps.Values.Where(a => a.Source == RegistrySource.Sync).ToList();
        var syncAccounts = existingAccounts.Values.Where(a => a.Source == RegistrySource.Sync).ToList();
        var goneAccounts = syncAccounts.Where(a => a.Active && s.ServiceAccounts.All(x => x.ClientId != a.KeycloakClientId)).ToList();
        var goneApps = syncApps.Where(a => a.Active && s.Applications.All(x => x.ClientId != a.KeycloakClientId)).ToList();
        var goneTenants = syncTenants.Where(t => t.Active && s.Tenants.All(x => x.OrgId != t.KeycloakOrgId)).ToList();
        var wouldDeactivate = goneAccounts.Count + goneApps.Count + goneTenants.Count;
        if (!force && wouldDeactivate > 0)
        {
            var sourceEmpty = s.Tenants.Count == 0 && s.Applications.Count == 0 && s.ServiceAccounts.Count == 0;
            if (sourceEmpty)
                return new RegistrySyncResult(true, false, 0, 0, 0, wouldDeactivate, "empty_source");
            var blocked = new List<string>();
            void Check(string type, int gone, int active, DeactivationLimit? specific)
            {
                var (percent, count) = _options.For(specific);
                if (gone > 0 && (gone > count || gone * 100L > (long)percent * active)) blocked.Add(type);
            }
            Check("tenants", goneTenants.Count, syncTenants.Count(t => t.Active), _options.Tenants);
            Check("applications", goneApps.Count, syncApps.Count(a => a.Active), _options.Applications);
            Check("service_accounts", goneAccounts.Count, syncAccounts.Count(a => a.Active), _options.ServiceAccounts);
            if (blocked.Count > 0)
                return new RegistrySyncResult(true, false, 0, 0, 0, wouldDeactivate, "mass_deactivation_blocked", blocked);
        }

        Task Audit(RegistryEntity entity, Guid id, RegistryOp op, JsonNode? before, JsonNode after) => repo.AddRegistryChangeAsync(new RegistryChange
        {
            Revision = rev.Number, Entity = entity, EntityId = id, Op = op, ActorSub = SyncActor, ActorDisplay = "Registry sync", CreatedUtc = clock.UtcNow,
            Source = RegistrySource.Sync, Before = before, After = after,
        }, ct);
        static RegistryOp UpdateOp(bool wasActive) => wasActive ? RegistryOp.Update : RegistryOp.Activate;   // a sync write that re-enables an inactive row is an activation

        // Deactivate first so a moved pair never collides with the one-active-account-per-pair rule.
        foreach (var a in goneAccounts)
        {
            var u = a with { Active = false, RowVersion = rev.Number };
            await repo.UpsertServiceAccountAsync(u, ct);
            await Audit(RegistryEntity.ServiceAccount, a.Id, RegistryOp.Deactivate, RegistryJson.Of(a), RegistryJson.Of(u));
            existingAccounts[a.KeycloakClientId] = u; deactivated++; written++;
        }
        foreach (var a in goneApps)
        {
            var u = a with { Active = false, RowVersion = rev.Number };
            await repo.UpsertApplicationAsync(u, ct);
            await Audit(RegistryEntity.Application, a.Id, RegistryOp.Deactivate, RegistryJson.Of(a), RegistryJson.Of(u));
            deactivated++; written++;
        }
        foreach (var t in goneTenants)
        {
            var u = t with { Active = false, RowVersion = rev.Number };
            await repo.UpsertTenantAsync(u, ct);
            await Audit(RegistryEntity.Tenant, t.Id, RegistryOp.Deactivate, RegistryJson.Of(t), RegistryJson.Of(u));
            deactivated++; written++;
        }

        var tenantIds = new Dictionary<Guid, Guid>();
        var inactiveTenantIds = new HashSet<Guid>();   // mapped tenants that stay inactive (manual deactivation, or a sync update skipped by a conflict)
        // An alias held by a manual entry of another organization is never reused by a sync entry (aliases are the tenant's public name).
        bool AliasHeldByManual(Guid orgId, string alias) => existingTenants.Values.Any(m => m.Source == RegistrySource.Manual && m.KeycloakOrgId != orgId && string.Equals(m.Alias, alias, StringComparison.Ordinal));
        foreach (var t in s.Tenants)
        {
            if (existingTenants.TryGetValue(t.OrgId, out var e))
            {
                tenantIds[t.OrgId] = e.Id;
                if (!e.Active) inactiveTenantIds.Add(e.Id);
                if (e.Source == RegistrySource.Manual)
                {
                    // The manual entry wins; a different alias for the same organization is a binding conflict, reported and not applied.
                    if (!string.Equals(e.Alias, t.Alias, StringComparison.Ordinal)) conflicts.Add(new("tenant", t.OrgId.ToString(), "alias_differs_from_manual_entry"));
                    continue;
                }
                if (AliasHeldByManual(t.OrgId, t.Alias))
                {
                    conflicts.Add(new("tenant", t.OrgId.ToString(), "alias_taken_by_manual_entry"));
                    continue;
                }
                var u = e with { Alias = t.Alias, DisplayName = t.DisplayName, Active = true };
                inactiveTenantIds.Remove(e.Id);
                if (u == e) continue;   // unchanged: no write, no version bump
                u = u with { RowVersion = rev.Number };
                await repo.UpsertTenantAsync(u, ct);
                await Audit(RegistryEntity.Tenant, e.Id, UpdateOp(e.Active), RegistryJson.Of(e), RegistryJson.Of(u));
                written++;
            }
            else
            {
                if (AliasHeldByManual(t.OrgId, t.Alias))
                {
                    // Not created: no duplicate alias, and its service accounts are ignored below (the tenant is not enrolled).
                    conflicts.Add(new("tenant", t.OrgId.ToString(), "alias_taken_by_manual_entry"));
                    continue;
                }
                var n = new Tenant(Guid.NewGuid(), t.OrgId, t.Alias, t.DisplayName, true, rev.Number, RegistrySource.Sync);
                tenantIds[t.OrgId] = n.Id;
                await repo.UpsertTenantAsync(n, ct);
                await Audit(RegistryEntity.Tenant, n.Id, RegistryOp.Create, null, RegistryJson.Of(n));
                written++;
            }
        }
        var appIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var inactiveAppIds = new HashSet<Guid>();
        foreach (var a in s.Applications)
        {
            if (existingApps.TryGetValue(a.ClientId, out var e))
            {
                appIds[a.ClientId] = e.Id;
                if (!e.Active) inactiveAppIds.Add(e.Id);
                if (e.Source == RegistrySource.Manual) continue;   // the labels of a manual entry are the administrators' business
                var u = e with { DisplayName = a.DisplayName, Active = true };
                inactiveAppIds.Remove(e.Id);
                if (u == e) continue;
                u = u with { RowVersion = rev.Number };
                await repo.UpsertApplicationAsync(u, ct);
                await Audit(RegistryEntity.Application, e.Id, UpdateOp(e.Active), RegistryJson.Of(e), RegistryJson.Of(u));
                written++;
            }
            else
            {
                var n = new Application(Guid.NewGuid(), a.ClientId, a.DisplayName, true, rev.Number, RegistrySource.Sync);
                appIds[a.ClientId] = n.Id;
                await repo.UpsertApplicationAsync(n, ct);
                await Audit(RegistryEntity.Application, n.Id, RegistryOp.Create, null, RegistryJson.Of(n));
                written++;
            }
        }
        var accounts = 0;
        foreach (var sa in s.ServiceAccounts)
        {
            // A pair client that names an application or organization Keycloak does not list is ignored (not enrolled).
            if (!appIds.TryGetValue(sa.ApplicationClientId, out var appId) || !tenantIds.TryGetValue(sa.OrgId, out var tenantId)) continue;
            // A sync account is never bound to (nor activated against) an inactive manual tenant or application: administrators deactivated it on purpose.
            if (inactiveTenantIds.Contains(tenantId)) { conflicts.Add(new("service_account", sa.ClientId, "tenant_inactive_manual_entry")); continue; }
            if (inactiveAppIds.Contains(appId)) { conflicts.Add(new("service_account", sa.ClientId, "application_inactive_manual_entry")); continue; }
            existingAccounts.TryGetValue(sa.ClientId, out var e);
            if (e is { Source: RegistrySource.Manual })
            {
                if (e.ApplicationId != appId || e.TenantId != tenantId) conflicts.Add(new("service_account", sa.ClientId, "binding_differs_from_manual_entry"));
                continue;
            }
            // The pair is already served by another manual active account: the manual entry wins, the sync entry is reported and not applied.
            if (existingAccounts.Values.Any(x => x.Source == RegistrySource.Manual && x.Active && x.KeycloakClientId != sa.ClientId && x.ApplicationId == appId && x.TenantId == tenantId))
            {
                conflicts.Add(new("service_account", sa.ClientId, "pair_held_by_manual_entry"));
                continue;
            }
            try
            {
                if (e is null)
                {
                    var n = new ServiceAccount(Guid.NewGuid(), sa.ClientId, appId, tenantId, true, rev.Number, RegistrySource.Sync);
                    await repo.UpsertServiceAccountAsync(n, ct);
                    await Audit(RegistryEntity.ServiceAccount, n.Id, RegistryOp.Create, null, RegistryJson.Of(n));
                    existingAccounts[sa.ClientId] = n;
                    written++;
                }
                else
                {
                    var u = e with { ApplicationId = appId, TenantId = tenantId, Active = true };
                    if (u != e)
                    {
                        u = u with { RowVersion = rev.Number };
                        await repo.UpsertServiceAccountAsync(u, ct);
                        await Audit(RegistryEntity.ServiceAccount, e.Id, UpdateOp(e.Active), RegistryJson.Of(e), RegistryJson.Of(u));
                        existingAccounts[sa.ClientId] = u;
                        written++;
                    }
                }
            }
            catch (DuplicateException) { return new RegistrySyncResult(true, false, 0, 0, 0, 0, "pair_conflict"); }
            accounts++;
        }

        if (written > 0) await uow.CommitAsync(ct);   // otherwise the scope rolls back: no revision, no history
        return new RegistrySyncResult(true, true, s.Tenants.Count, s.Applications.Count, accounts, deactivated, null, null, conflicts);
    }
}
