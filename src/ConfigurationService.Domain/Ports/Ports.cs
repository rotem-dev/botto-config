using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;

namespace ConfigurationService.Domain.Ports;

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>Read side of the repository. Every provider must return one consistent snapshot per read scope.</summary>
public interface IConfigurationReader
{
    Task<KeyDefinition?> GetDefinitionAsync(Guid id, CancellationToken ct = default);
    /// <summary>The names of every key definition, retired ones included (ADR-0004: a name reserves its .NET configuration path forever).</summary>
    Task<IReadOnlyList<string>> ListDefinitionNamesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<KeyDefinition>> ListDefinitionsAsync(bool includeRetired, CancellationToken ct = default);

    Task<ScopedValue?> GetValueAsync(Guid definitionId, ScopeRef scope, CancellationToken ct = default);
    Task<IReadOnlyList<ScopedValue>> ListValuesAsync(Guid definitionId, CancellationToken ct = default);

    /// <summary>Winning value per key for exactly this pair (four-scope precedence). Retired keys and keys with no applicable value are omitted.</summary>
    Task<IReadOnlyList<EffectiveValue>> GetEffectiveValuesAsync(Guid applicationId, Guid tenantId, CancellationToken ct = default);

    Task<IReadOnlyList<SharedGrant>> ListGrantsAsync(Guid? definitionId, CancellationToken ct = default);

    Task<ChangeSet?> GetChangeSetAsync(Guid id, CancellationToken ct = default);
    /// <summary>Change sets (newest first) that contain an operation on the given definition, or all when null.</summary>
    Task<IReadOnlyList<ChangeSet>> ListChangeSetsAsync(Guid? definitionId, int limit, CancellationToken ct = default);

    Task<Tenant?> GetTenantAsync(Guid id, CancellationToken ct = default);
    Task<Application?> GetApplicationAsync(Guid id, CancellationToken ct = default);
    Task<ServiceAccount?> GetServiceAccountByClientAsync(string keycloakClientId, CancellationToken ct = default);

    // Registry (read side).
    Task<Tenant?> GetTenantByOrgIdAsync(Guid keycloakOrgId, CancellationToken ct = default);
    Task<Application?> GetApplicationByClientIdAsync(string keycloakClientId, CancellationToken ct = default);
    Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Application>> ListApplicationsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ServiceAccount>> ListServiceAccountsAsync(CancellationToken ct = default);
    Task<ServiceAccount?> GetServiceAccountAsync(Guid id, CancellationToken ct = default);

    /// <summary>Registry audit records, newest first (id descending); <paramref name="beforeId"/> is the paging cursor.</summary>
    Task<IReadOnlyList<RegistryChange>> ListRegistryChangesAsync(RegistryEntity? entity, Guid? entityId, long? beforeId, int limit, CancellationToken ct = default);
    /// <summary>True when a registry change was committed with a revision in (afterRevision, uptoRevision] (ADR-0003: open streams re-check their service account).</summary>
    Task<bool> HasRegistryChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default);

    /// <summary>Change sets with revision in (afterRevision, uptoRevision], oldest first, with their operations (ADR-0003 change feed).</summary>
    Task<IReadOnlyList<ChangeSet>> ListChangeSetsInRangeAsync(long afterRevision, long uptoRevision, CancellationToken ct = default);

    // Visibility-filtered reads (ADR-0002). The filter is applied INSIDE the query by the provider, never after retrieval,
    // so lists, search, counts, history and lookups cannot reveal hidden keys. Not visible and not existing are indistinguishable (null / absent).
    Task<KeyDefinition?> GetVisibleDefinitionAsync(Guid id, VisibilityFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<KeyDefinition>> ListVisibleDefinitionsAsync(VisibilityFilter filter, DefinitionQuery query, CancellationToken ct = default);
    Task<int> CountVisibleDefinitionsAsync(VisibilityFilter filter, DefinitionQuery query, CancellationToken ct = default);
    /// <summary>Stored values of the given keys that the filter allows; optionally narrowed to the rows that apply to a tenant and/or application context.</summary>
    Task<IReadOnlyList<ScopedValue>> ListVisibleValuesAsync(VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, Guid? tenantId, Guid? applicationId, CancellationToken ct = default);
    /// <summary>
    /// Effective values of a pair for those of the given keys that are visible (inherited values of editable keys, Q5 A). The ids narrow inside the
    /// authorized set (a settings page asks for its own keys only); an empty collection gives nothing.
    /// </summary>
    Task<IReadOnlyList<EffectiveValue>> GetVisibleEffectiveValuesAsync(Guid applicationId, Guid tenantId, VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, CancellationToken ct = default);
    /// <summary>
    /// ADR-0005: the winning value per visible key of the given ids for the pair when the pair rung is ignored (tenant, application, global). Same
    /// disclosure rule as the effective values: empty for a caller who may not <see cref="VisibilityFilter.CanSeeEffective"/> of this pair (the
    /// provider enforces it too, not only the endpoint). Keys without a lower value are absent.
    /// </summary>
    Task<IReadOnlyList<EffectiveValue>> GetVisibleFallbackValuesAsync(Guid applicationId, Guid tenantId, VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, CancellationToken ct = default);
    /// <summary>The change set with only the visible operations, or null when none is visible (or it does not exist).</summary>
    Task<ChangeSetView?> GetVisibleChangeSetAsync(Guid id, VisibilityFilter filter, CancellationToken ct = default);
    /// <summary>History newest first; only change sets with at least one visible operation, each carrying only its visible operations.</summary>
    Task<IReadOnlyList<ChangeSetView>> ListVisibleHistoryAsync(VisibilityFilter filter, HistoryQuery query, CancellationToken ct = default);
}

/// <summary><see cref="Ids"/>, when not null, keeps only these keys (an empty collection keeps none). Like every other member it narrows inside the authorized set.</summary>
public sealed record DefinitionQuery(bool IncludeRetired = false, string? Search = null, string? AfterName = null, int Limit = 50, IReadOnlyCollection<Guid>? Ids = null);
/// <summary>
/// Filters select change sets: one VISIBLE operation must match all of them. <see cref="TenantId"/> and <see cref="ApplicationId"/> (ADR-0005)
/// match value operations whose scope applies to that tenant or application (equal id, or no id); definition and grant operations never match them.
/// </summary>
public sealed record HistoryQuery(Guid? DefinitionId, ScopeKind? Scope, long? BeforeRevision, int Limit, Guid? TenantId = null, Guid? ApplicationId = null);
/// <summary>A change set reduced to what the caller may see; <see cref="PartiallyVisible"/> only says that something was hidden (never what or how much).</summary>
public sealed record ChangeSetView(ChangeSet Set, bool PartiallyVisible);

/// <summary>Write side. Only usable inside a write scope (<see cref="IUnitOfWork"/>).</summary>
public interface IConfigurationRepository : IConfigurationReader
{
    Task AddDefinitionAsync(KeyDefinition definition, CancellationToken ct = default);
    Task UpdateDefinitionAsync(KeyDefinition definition, CancellationToken ct = default);

    Task AddValueAsync(ScopedValue value, CancellationToken ct = default);
    Task UpdateValueAsync(ScopedValue value, CancellationToken ct = default);
    Task DeleteValueAsync(Guid valueId, CancellationToken ct = default);

    Task AddGrantAsync(SharedGrant grant, CancellationToken ct = default);
    Task DeleteGrantAsync(Guid grantId, CancellationToken ct = default);

    Task AddChangeSetAsync(ChangeSet changeSet, CancellationToken ct = default);

    Task UpsertTenantAsync(Tenant tenant, CancellationToken ct = default);
    Task UpsertApplicationAsync(Application application, CancellationToken ct = default);
    Task UpsertServiceAccountAsync(ServiceAccount account, CancellationToken ct = default);
    Task AddRegistryChangeAsync(RegistryChange change, CancellationToken ct = default);
}

/// <summary>
/// A write scope. Guarantees: atomic; writers serialized (revision N+1 never visible before N, no gaps from rolled-back
/// scopes); disposing without <see cref="CommitAsync"/> rolls everything back.
/// </summary>
public interface IUnitOfWork : IAsyncDisposable
{
    IConfigurationRepository Repository { get; }
    /// <summary>Takes the writer lock and returns the new revision number (current + 1). Call at most once per scope.</summary>
    Task<Revision> AcquireNextRevisionAsync(CancellationToken ct = default);
    Task CommitAsync(CancellationToken ct = default);
}

/// <summary>A read scope: revision and content come from one consistent snapshot.</summary>
public interface IReadScope : IAsyncDisposable
{
    IConfigurationReader Reader { get; }
    Task<Revision> GetRevisionAsync(CancellationToken ct = default);
}

public interface IConfigurationStore
{
    Task<IUnitOfWork> BeginWriteAsync(CancellationToken ct = default);
    Task<IReadScope> BeginReadAsync(CancellationToken ct = default);
}

/// <summary>ADR-0003 read side; default implementation polls through the store.</summary>
public interface IRevisionSource
{
    Task<Revision> GetCurrentRevisionAsync(CancellationToken ct = default);
}

/// <summary>Single-run lock for jobs. Returns null when another instance holds it.</summary>
public interface IJobLock
{
    Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default);
}

/// <summary>History pruning port; the PostgreSQL provider connects with the retention role (DELETE on change_set only).</summary>
public interface IHistoryRetentionStore
{
    Task<IReadOnlyList<Guid>> ListExpiredChangeSetIdsAsync(DateTime createdBeforeUtc, int batchSize, CancellationToken ct = default);
    /// <summary>Deletes one change set (and its operations) in its own transaction.</summary>
    Task<bool> DeleteChangeSetAsync(Guid id, CancellationToken ct = default);
}

public sealed class DuplicateException(string message) : Exception(message);

/// <summary>ADR-0003: the change-operation read side used by the dispatcher to compute affected pairs.</summary>
public interface IChangeFeed
{
    Task<IReadOnlyList<ChangeSet>> GetChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default);
    /// <summary>True when registry changes (admin registry or sync) were committed in the range. Default false for feeds that do not know; the periodic stream re-check still applies.</summary>
    Task<bool> HasRegistryChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default) => Task.FromResult(false);
}

/// <summary>ADR-0003: completes when something may have changed. A hint only; the dispatcher always re-reads the revision.</summary>
public interface IChangeNotifier
{
    Task WaitForSignalAsync(CancellationToken ct = default);
}

public sealed class PollingRevisionSource(IConfigurationStore store) : IRevisionSource
{
    public async Task<Revision> GetCurrentRevisionAsync(CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        return await scope.GetRevisionAsync(ct);
    }
}

public sealed class StoreChangeFeed(IConfigurationStore store) : IChangeFeed
{
    public async Task<IReadOnlyList<ChangeSet>> GetChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        return await scope.Reader.ListChangeSetsInRangeAsync(afterRevision, uptoRevision, ct);
    }

    public async Task<bool> HasRegistryChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        return await scope.Reader.HasRegistryChangesAsync(afterRevision, uptoRevision, ct);
    }
}

/// <summary>Result of one registry sync run (Q1 B); stored for the read-only sync-status route.</summary>
public sealed record SyncRun(DateTime StartedUtc, DateTime FinishedUtc, bool Succeeded, int Tenants, int Applications, int ServiceAccounts, int Deactivated, string? ErrorCode, int Conflicts = 0, string? ConflictDetails = null);

public interface IRegistrySyncLog
{
    Task RecordRunAsync(SyncRun run, CancellationToken ct = default);
    Task<SyncRun?> GetLastRunAsync(CancellationToken ct = default);
}
