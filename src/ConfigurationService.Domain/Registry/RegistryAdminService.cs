using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Registry;

/// <summary>Input of a tenant create/update. <c>OrgId</c> is required on create; on update it may be omitted, or it must equal the stored id (the identity is immutable).</summary>
public sealed record TenantInput(Guid? OrgId, string? Alias, string? DisplayName);
/// <summary>Input of an application create/update. <c>ClientId</c> is the logical application client id; immutable once created.</summary>
public sealed record ApplicationInput(string? ClientId, string? DisplayName);
/// <summary>Input of a consumer service-account create/update. <c>ClientId</c> is the Keycloak service-account client id; immutable once created. The binding may be changed by an update.</summary>
public sealed record ServiceAccountInput(string? ClientId, Guid? ApplicationId, Guid? TenantId);

/// <summary>JSON shape of registry rows in audit records: identifiers, labels and state only (no secrets, no configuration values).</summary>
public static class RegistryJson
{
    public static string SourceName(RegistrySource s) => s == RegistrySource.Manual ? "manual" : "sync";

    public static JsonNode Of(Tenant t) => new JsonObject
    {
        ["id"] = t.Id, ["keycloakOrgId"] = t.KeycloakOrgId, ["alias"] = t.Alias, ["displayName"] = t.DisplayName,
        ["active"] = t.Active, ["source"] = SourceName(t.Source), ["version"] = t.RowVersion,
    };

    public static JsonNode Of(Application a) => new JsonObject
    {
        ["id"] = a.Id, ["clientId"] = a.KeycloakClientId, ["displayName"] = a.DisplayName,
        ["active"] = a.Active, ["source"] = SourceName(a.Source), ["version"] = a.RowVersion,
    };

    public static JsonNode Of(ServiceAccount s) => new JsonObject
    {
        ["id"] = s.Id, ["clientId"] = s.KeycloakClientId, ["applicationId"] = s.ApplicationId, ["tenantId"] = s.TenantId,
        ["active"] = s.Active, ["source"] = SourceName(s.Source), ["version"] = s.RowVersion,
    };
}

/// <summary>
/// Admin-managed registry (ADR-0002 Q1, owner decision: the Keycloak sync is the primary source, this admin registry is the supported manual fallback): administrators enroll tenants (Keycloak organization id + alias),
/// logical applications (client id) and consumer service accounts (service-account client id bound to one application-tenant pair).
/// <list type="bullet">
/// <item>Administrators only: asserted here as well as by the route class (deny by default).</item>
/// <item>Every mutation takes the writer lock, bumps the configuration revision (the row version is that revision, so If-Match works like for key definitions)
/// and writes an immutable <see cref="RegistryChange"/> in the same transaction. A no-op (same values, or already in the requested state) commits nothing.</item>
/// <item>Precedence: a manual create/update/deactivate/activate marks the row <see cref="RegistrySource.Manual"/>; the Keycloak sync never overwrites
/// or deactivates manual rows (<see cref="RegistrySyncService"/>). A sync-created row is adopted by the first manual edit.</item>
/// <item>The authorization effect is immediate: the principal factory reads these rows on every request; the revision bump together with the registry
/// change record makes every replica's dispatcher ask open streams to re-check, so a deactivated consumer's stream ends promptly.</item>
/// </list>
/// </summary>
public sealed class RegistryAdminService(IConfigurationStore store, IClock clock)
{
    public const string MeterName = "ConfigurationService.Registry";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Changes = Meter.CreateCounter<long>("configuration.registry.changes", description: "Committed admin registry changes by entity and operation");
    private static readonly Counter<long> Rejected = Meter.CreateCounter<long>("configuration.registry.rejected", description: "Rejected admin registry changes by entity and coarse reason");

    private const int MaxAlias = 128, MaxClientId = 255, MaxDisplayName = 200;

    // ------------------------------------------------------------------ validation helpers

    private static bool Token(string? s, int max) => !string.IsNullOrEmpty(s) && s.Length <= max && s.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));

    private static string? CleanLabel(string? s) => s is null ? null : s.Trim();

    private static bool LabelOk(string? s) => s is not null && s.Length is >= 1 and <= MaxDisplayName && s.All(c => !char.IsControl(c));

    private static Outcome<T> Fail<T>(RegistryEntity entity, FailureKind kind, params OperationError[] errors)
    {
        Rejected.Add(1, new KeyValuePair<string, object?>("entity", EntityName(entity)), new KeyValuePair<string, object?>("reason", kind.ToString().ToLowerInvariant()));
        return Outcome<T>.Fail(kind, errors);
    }

    private static Outcome<T> Fail<T>(RegistryEntity entity, FailureKind kind, IReadOnlyList<OperationError> errors)
    {
        Rejected.Add(1, new KeyValuePair<string, object?>("entity", EntityName(entity)), new KeyValuePair<string, object?>("reason", kind.ToString().ToLowerInvariant()));
        return Outcome<T>.Fail(kind, errors);
    }

    private static Outcome<T> NotFound<T>(RegistryEntity e) => Fail<T>(e, FailureKind.NotFound, new OperationError(null, "not_found", "The registry entry does not exist."));
    private static Outcome<T> Stale<T>(RegistryEntity e, long current) =>
        Fail<T>(e, FailureKind.Conflict, new OperationError(null, "stale_version", "The registry entry changed since it was read.", "", current));

    private static string EntityName(RegistryEntity e) => e switch { RegistryEntity.Tenant => "tenant", RegistryEntity.Application => "application", _ => "service_account" };

    private Task RecordAsync(IConfigurationRepository repo, Revision rev, Principal p, RegistryEntity entity, Guid id, RegistryOp op, RegistrySource source, JsonNode? before, JsonNode? after, CancellationToken ct)
    {
        Changes.Add(1, new KeyValuePair<string, object?>("entity", EntityName(entity)), new KeyValuePair<string, object?>("op", op.ToString().ToLowerInvariant()));
        return repo.AddRegistryChangeAsync(new RegistryChange
        {
            Revision = rev.Number, Entity = entity, EntityId = id, Op = op, ActorSub = p.Sub, ActorDisplay = p.Display, CreatedUtc = clock.UtcNow,
            Source = source, Before = before, After = after,
        }, ct);
    }

    // ------------------------------------------------------------------ tenants

    private static List<OperationError> ValidateTenant(TenantInput i, bool create, out string alias, out string displayName)
    {
        var errors = new List<OperationError>();
        alias = i.Alias?.Trim() ?? "";
        if (!Token(alias, MaxAlias)) errors.Add(new(null, "invalid_alias", $"The alias is required (1 to {MaxAlias} characters, no whitespace or control characters).", "/alias"));
        displayName = CleanLabel(i.DisplayName) is { Length: > 0 } d ? d : alias;
        if (!LabelOk(displayName) && (CleanLabel(i.DisplayName) is { Length: > 0 } || errors.Count == 0)) errors.Add(new(null, "invalid_display_name", $"The display name must be 1 to {MaxDisplayName} characters without control characters.", "/displayName"));
        if (create && (i.OrgId is null || i.OrgId == Guid.Empty))
            errors.Add(new(null, "invalid_org_id", "keycloakOrgId must be the Keycloak organization id (a non-empty uuid).", "/keycloakOrgId"));
        return errors;
    }

    public async Task<Outcome<Tenant>> CreateTenantAsync(Principal principal, TenantInput input, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Tenant>(principal) is { } denied) return denied;
        var errors = ValidateTenant(input, true, out var alias, out var displayName);
        if (errors.Count > 0) return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Invalid, errors);

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetTenantByOrgIdAsync(input.OrgId!.Value, ct) is not null)
            return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Conflict, new OperationError(null, "org_id_taken", "A tenant for this Keycloak organization already exists.", "/keycloakOrgId"));
        if ((await repo.ListTenantsAsync(ct)).Any(t => string.Equals(t.Alias, alias, StringComparison.Ordinal)))
            return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Conflict, new OperationError(null, "alias_taken", "A tenant with this alias already exists.", "/alias"));

        var created = new Tenant(Guid.NewGuid(), input.OrgId.Value, alias, displayName, true, rev.Number, RegistrySource.Manual);
        try { await repo.UpsertTenantAsync(created, ct); }
        catch (DuplicateException) { return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Conflict, new OperationError(null, "org_id_taken", "A tenant for this Keycloak organization already exists.", "/keycloakOrgId")); }
        await RecordAsync(repo, rev, principal, RegistryEntity.Tenant, created.Id, RegistryOp.Create, RegistrySource.Manual, null, RegistryJson.Of(created), ct);
        await uow.CommitAsync(ct);
        return Outcome<Tenant>.Ok(created);
    }

    public async Task<Outcome<Tenant>> UpdateTenantAsync(Principal principal, Guid id, TenantInput input, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Tenant>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetTenantAsync(id, ct) is not { } existing) return NotFound<Tenant>(RegistryEntity.Tenant);
        if (existing.RowVersion != expectedVersion) return Stale<Tenant>(RegistryEntity.Tenant, existing.RowVersion);

        var errors = ValidateTenant(input, false, out var alias, out var displayName);
        if (input.OrgId is { } org && org != existing.KeycloakOrgId)
            errors.Add(new(null, "immutable_field", "The Keycloak organization id cannot be changed; register a new tenant instead.", "/keycloakOrgId"));
        if (errors.Count > 0) return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Invalid, errors);
        if ((await repo.ListTenantsAsync(ct)).Any(t => t.Id != id && string.Equals(t.Alias, alias, StringComparison.Ordinal)))
            return Fail<Tenant>(RegistryEntity.Tenant, FailureKind.Conflict, new OperationError(null, "alias_taken", "A tenant with this alias already exists.", "/alias"));

        if (existing.Source == RegistrySource.Manual && existing.Alias == alias && existing.DisplayName == displayName) return Outcome<Tenant>.Ok(existing);   // no-op: nothing committed
        var updated = existing with { Alias = alias, DisplayName = displayName, RowVersion = rev.Number, Source = RegistrySource.Manual };
        await repo.UpsertTenantAsync(updated, ct);
        await RecordAsync(repo, rev, principal, RegistryEntity.Tenant, id, RegistryOp.Update, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<Tenant>.Ok(updated);
    }

    public async Task<Outcome<Tenant>> SetTenantActiveAsync(Principal principal, Guid id, bool active, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Tenant>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetTenantAsync(id, ct) is not { } existing) return NotFound<Tenant>(RegistryEntity.Tenant);
        if (existing.RowVersion != expectedVersion) return Stale<Tenant>(RegistryEntity.Tenant, existing.RowVersion);
        if (existing.Active == active) return Outcome<Tenant>.Ok(existing);

        var updated = existing with { Active = active, RowVersion = rev.Number, Source = RegistrySource.Manual };
        await repo.UpsertTenantAsync(updated, ct);
        await RecordAsync(repo, rev, principal, RegistryEntity.Tenant, id, active ? RegistryOp.Activate : RegistryOp.Deactivate, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<Tenant>.Ok(updated);
    }

    // ------------------------------------------------------------------ applications

    private static List<OperationError> ValidateApplication(ApplicationInput i, bool create, out string clientId, out string displayName)
    {
        var errors = new List<OperationError>();
        clientId = i.ClientId?.Trim() ?? "";
        if ((create || i.ClientId is not null) && !Token(clientId, MaxClientId))
            errors.Add(new(null, "invalid_client_id", $"The client id is required (1 to {MaxClientId} characters, no whitespace or control characters).", "/clientId"));
        displayName = CleanLabel(i.DisplayName) is { Length: > 0 } d ? d : clientId;
        if (!LabelOk(displayName) && (CleanLabel(i.DisplayName) is { Length: > 0 } || errors.Count == 0) && (create || i.DisplayName is not null))
            errors.Add(new(null, "invalid_display_name", $"The display name must be 1 to {MaxDisplayName} characters without control characters.", "/displayName"));
        return errors;
    }

    public async Task<Outcome<Application>> CreateApplicationAsync(Principal principal, ApplicationInput input, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Application>(principal) is { } denied) return denied;
        var errors = ValidateApplication(input, true, out var clientId, out var displayName);
        if (errors.Count > 0) return Fail<Application>(RegistryEntity.Application, FailureKind.Invalid, errors);

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetApplicationByClientIdAsync(clientId, ct) is not null)
            return Fail<Application>(RegistryEntity.Application, FailureKind.Conflict, new OperationError(null, "client_id_taken", "An application with this client id already exists.", "/clientId"));
        var created = new Application(Guid.NewGuid(), clientId, displayName, true, rev.Number, RegistrySource.Manual);
        try { await repo.UpsertApplicationAsync(created, ct); }
        catch (DuplicateException) { return Fail<Application>(RegistryEntity.Application, FailureKind.Conflict, new OperationError(null, "client_id_taken", "An application with this client id already exists.", "/clientId")); }
        await RecordAsync(repo, rev, principal, RegistryEntity.Application, created.Id, RegistryOp.Create, RegistrySource.Manual, null, RegistryJson.Of(created), ct);
        await uow.CommitAsync(ct);
        return Outcome<Application>.Ok(created);
    }

    public async Task<Outcome<Application>> UpdateApplicationAsync(Principal principal, Guid id, ApplicationInput input, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Application>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetApplicationAsync(id, ct) is not { } existing) return NotFound<Application>(RegistryEntity.Application);
        if (existing.RowVersion != expectedVersion) return Stale<Application>(RegistryEntity.Application, existing.RowVersion);

        var errors = ValidateApplication(input with { ClientId = input.ClientId ?? existing.KeycloakClientId }, false, out var clientId, out _);
        var displayName = CleanLabel(input.DisplayName) is { Length: > 0 } d ? d : existing.DisplayName;
        if (!LabelOk(displayName)) errors.Add(new(null, "invalid_display_name", $"The display name must be 1 to {MaxDisplayName} characters without control characters.", "/displayName"));
        if (errors.Count == 0 && clientId != existing.KeycloakClientId)
            errors.Add(new(null, "immutable_field", "The client id cannot be changed; register a new application instead.", "/clientId"));
        if (errors.Count > 0) return Fail<Application>(RegistryEntity.Application, FailureKind.Invalid, errors);

        if (existing.Source == RegistrySource.Manual && existing.DisplayName == displayName) return Outcome<Application>.Ok(existing);
        var updated = existing with { DisplayName = displayName, RowVersion = rev.Number, Source = RegistrySource.Manual };
        await repo.UpsertApplicationAsync(updated, ct);
        await RecordAsync(repo, rev, principal, RegistryEntity.Application, id, RegistryOp.Update, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<Application>.Ok(updated);
    }

    public async Task<Outcome<Application>> SetApplicationActiveAsync(Principal principal, Guid id, bool active, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<Application>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetApplicationAsync(id, ct) is not { } existing) return NotFound<Application>(RegistryEntity.Application);
        if (existing.RowVersion != expectedVersion) return Stale<Application>(RegistryEntity.Application, existing.RowVersion);
        if (existing.Active == active) return Outcome<Application>.Ok(existing);

        var updated = existing with { Active = active, RowVersion = rev.Number, Source = RegistrySource.Manual };
        await repo.UpsertApplicationAsync(updated, ct);
        await RecordAsync(repo, rev, principal, RegistryEntity.Application, id, active ? RegistryOp.Activate : RegistryOp.Deactivate, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<Application>.Ok(updated);
    }

    // ------------------------------------------------------------------ consumer service accounts

    /// <summary>The application and tenant of a binding must exist and be active; one active account per pair (also enforced by a unique index).</summary>
    private static async Task<List<OperationError>> CheckBindingAsync(IConfigurationReader repo, Guid? applicationId, Guid? tenantId, Guid? selfId, bool willBeActive, CancellationToken ct)
    {
        var errors = new List<OperationError>();
        Application? app = applicationId is { } a && a != Guid.Empty ? await repo.GetApplicationAsync(a, ct) : null;
        Tenant? tenant = tenantId is { } t && t != Guid.Empty ? await repo.GetTenantAsync(t, ct) : null;
        if (app is null) errors.Add(new(null, "unknown_application", "The application does not exist.", "/applicationId"));
        else if (willBeActive && !app.Active) errors.Add(new(null, "inactive_application", "The application is deactivated.", "/applicationId"));
        if (tenant is null) errors.Add(new(null, "unknown_tenant", "The tenant does not exist.", "/tenantId"));
        else if (willBeActive && !tenant.Active) errors.Add(new(null, "inactive_tenant", "The tenant is deactivated.", "/tenantId"));
        return errors;
    }

    private static bool PairTaken(IEnumerable<ServiceAccount> all, Guid applicationId, Guid tenantId, Guid? selfId) =>
        all.Any(x => x.Active && x.Id != selfId && x.ApplicationId == applicationId && x.TenantId == tenantId);

    private static readonly OperationError PairTakenError = new(null, "pair_taken", "An active consumer service account already exists for this application and tenant.", "/applicationId");

    public async Task<Outcome<ServiceAccount>> CreateServiceAccountAsync(Principal principal, ServiceAccountInput input, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<ServiceAccount>(principal) is { } denied) return denied;
        var errors = new List<OperationError>();
        var clientId = input.ClientId?.Trim() ?? "";
        if (!Token(clientId, MaxClientId)) errors.Add(new(null, "invalid_client_id", $"The service-account client id is required (1 to {MaxClientId} characters, no whitespace or control characters).", "/clientId"));
        if (input.ApplicationId is null || input.ApplicationId == Guid.Empty) errors.Add(new(null, "invalid_application_id", "applicationId must be the id of a registered application.", "/applicationId"));
        if (input.TenantId is null || input.TenantId == Guid.Empty) errors.Add(new(null, "invalid_tenant_id", "tenantId must be the id of a registered tenant.", "/tenantId"));
        if (errors.Count > 0) return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Invalid, errors);

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        errors = await CheckBindingAsync(repo, input.ApplicationId, input.TenantId, null, true, ct);
        if (errors.Count > 0) return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Invalid, errors);
        if (await repo.GetServiceAccountByClientAsync(clientId, ct) is not null)
            return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, new OperationError(null, "client_id_taken", "A service account with this client id already exists.", "/clientId"));
        if (PairTaken(await repo.ListServiceAccountsAsync(ct), input.ApplicationId!.Value, input.TenantId!.Value, null))
            return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError);

        var created = new ServiceAccount(Guid.NewGuid(), clientId, input.ApplicationId.Value, input.TenantId.Value, true, rev.Number, RegistrySource.Manual);
        try { await repo.UpsertServiceAccountAsync(created, ct); }
        catch (DuplicateException) { return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError); }
        await RecordAsync(repo, rev, principal, RegistryEntity.ServiceAccount, created.Id, RegistryOp.Create, RegistrySource.Manual, null, RegistryJson.Of(created), ct);
        await uow.CommitAsync(ct);
        return Outcome<ServiceAccount>.Ok(created);
    }

    public async Task<Outcome<ServiceAccount>> UpdateServiceAccountAsync(Principal principal, Guid id, ServiceAccountInput input, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<ServiceAccount>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetServiceAccountAsync(id, ct) is not { } existing) return NotFound<ServiceAccount>(RegistryEntity.ServiceAccount);
        if (existing.RowVersion != expectedVersion) return Stale<ServiceAccount>(RegistryEntity.ServiceAccount, existing.RowVersion);

        var errors = new List<OperationError>();
        if (input.ClientId is not null && input.ClientId.Trim() != existing.KeycloakClientId)
            errors.Add(new(null, "immutable_field", "The service-account client id cannot be changed; register a new service account instead.", "/clientId"));
        var appId = input.ApplicationId ?? existing.ApplicationId;
        var tenantId = input.TenantId ?? existing.TenantId;
        if (errors.Count == 0) errors = await CheckBindingAsync(repo, appId, tenantId, id, existing.Active, ct);
        if (errors.Count > 0) return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Invalid, errors);
        if (existing.Active && PairTaken(await repo.ListServiceAccountsAsync(ct), appId, tenantId, id))
            return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError);

        if (existing.Source == RegistrySource.Manual && existing.ApplicationId == appId && existing.TenantId == tenantId) return Outcome<ServiceAccount>.Ok(existing);
        var updated = existing with { ApplicationId = appId, TenantId = tenantId, RowVersion = rev.Number, Source = RegistrySource.Manual };
        try { await repo.UpsertServiceAccountAsync(updated, ct); }
        catch (DuplicateException) { return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError); }
        await RecordAsync(repo, rev, principal, RegistryEntity.ServiceAccount, id, RegistryOp.Update, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<ServiceAccount>.Ok(updated);
    }

    public async Task<Outcome<ServiceAccount>> SetServiceAccountActiveAsync(Principal principal, Guid id, bool active, long expectedVersion, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<ServiceAccount>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        if (await repo.GetServiceAccountAsync(id, ct) is not { } existing) return NotFound<ServiceAccount>(RegistryEntity.ServiceAccount);
        if (existing.RowVersion != expectedVersion) return Stale<ServiceAccount>(RegistryEntity.ServiceAccount, existing.RowVersion);
        if (existing.Active == active) return Outcome<ServiceAccount>.Ok(existing);

        if (active)
        {
            var errors = await CheckBindingAsync(repo, existing.ApplicationId, existing.TenantId, id, true, ct);
            if (errors.Count > 0) return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Invalid, errors);
            if (PairTaken(await repo.ListServiceAccountsAsync(ct), existing.ApplicationId, existing.TenantId, id))
                return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError);
        }
        var updated = existing with { Active = active, RowVersion = rev.Number, Source = RegistrySource.Manual };
        try { await repo.UpsertServiceAccountAsync(updated, ct); }
        catch (DuplicateException) { return Fail<ServiceAccount>(RegistryEntity.ServiceAccount, FailureKind.Conflict, PairTakenError); }
        await RecordAsync(repo, rev, principal, RegistryEntity.ServiceAccount, id, active ? RegistryOp.Activate : RegistryOp.Deactivate, RegistrySource.Manual, RegistryJson.Of(existing), RegistryJson.Of(updated), ct);
        await uow.CommitAsync(ct);
        return Outcome<ServiceAccount>.Ok(updated);
    }
}
