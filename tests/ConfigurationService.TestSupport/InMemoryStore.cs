using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Resolution;

namespace ConfigurationService.TestSupport;

/// <summary>
/// In-memory fake of the persistence ports for domain tests. Reproduces the provider guarantees: atomic write scopes (copy on write),
/// serialized writers, uniqueness of (definition, scope), immutable history.
/// </summary>
public sealed class InMemoryStore : IConfigurationStore, IRevisionSource, IHistoryRetentionStore, IJobLock, IRegistrySyncLog
{
    private sealed class State
    {
        public Revision Revision = new(Guid.NewGuid(), 0);
        public long NextOperationId = 1;
        public Dictionary<Guid, KeyDefinition> Definitions = new();
        public Dictionary<Guid, ScopedValue> Values = new();
        public Dictionary<Guid, SharedGrant> Grants = new();
        public Dictionary<Guid, ChangeSet> ChangeSets = new();
        public Dictionary<Guid, Tenant> Tenants = new();
        public Dictionary<Guid, Application> Applications = new();
        public Dictionary<Guid, ServiceAccount> Accounts = new();
        public List<RegistryChange> RegistryChanges = new();

        public State Clone() => new()
        {
            Revision = Revision, NextOperationId = NextOperationId,
            Definitions = new(Definitions), Values = new(Values), Grants = new(Grants), ChangeSets = new(ChangeSets),
            Tenants = new(Tenants), Applications = new(Applications), Accounts = new(Accounts), RegistryChanges = new(RegistryChanges),
        };
    }

    private State _state = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly HashSet<string> _locks = [];

    /// <summary>True while a write scope holds the writer lock (it is taken when the revision is acquired).</summary>
    public bool WriterLockHeld => _writer.CurrentCount == 0;
    public int ScopedValueCount => _state.Values.Count;
    public int ChangeSetCount => _state.ChangeSets.Count;
    /// <summary>Test hook: make the next commit fail (simulates a crash between steps) to prove zero changes.</summary>
    public bool FailNextCommit { get; set; }

    private SyncRun? _lastRun;
    public Task RecordRunAsync(SyncRun run, CancellationToken ct = default) { _lastRun = run; return Task.CompletedTask; }
    public Task<SyncRun?> GetLastRunAsync(CancellationToken ct = default) => Task.FromResult(_lastRun);

    public Task<IUnitOfWork> BeginWriteAsync(CancellationToken ct = default) => Task.FromResult<IUnitOfWork>(new Uow(this));
    public Task<IReadScope> BeginReadAsync(CancellationToken ct = default) => Task.FromResult<IReadScope>(new ReadScope(_state));
    public Task<Revision> GetCurrentRevisionAsync(CancellationToken ct = default) => Task.FromResult(_state.Revision);

    public Task<IReadOnlyList<Guid>> ListExpiredChangeSetIdsAsync(DateTime before, int batchSize, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(_state.ChangeSets.Values.Where(c => c.CreatedUtc < before).OrderBy(c => c.CreatedUtc).Take(batchSize).Select(c => c.Id).ToList());

    public Task<bool> DeleteChangeSetAsync(Guid id, CancellationToken ct = default)
    {
        lock (_state) { var next = _state.Clone(); var removed = next.ChangeSets.Remove(id); _state = next; return Task.FromResult(removed); }
    }

    public Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default)
    {
        lock (_locks) { if (!_locks.Add(name)) return Task.FromResult<IAsyncDisposable?>(null); }
        return Task.FromResult<IAsyncDisposable?>(new Release(() => { lock (_locks) _locks.Remove(name); }));
    }

    private sealed class Release(Action a) : IAsyncDisposable { public ValueTask DisposeAsync() { a(); return ValueTask.CompletedTask; } }

    private abstract class Reader : IConfigurationReader
    {
        protected abstract State S { get; }
        public Task<KeyDefinition?> GetDefinitionAsync(Guid id, CancellationToken ct = default) => Task.FromResult(S.Definitions.GetValueOrDefault(id));
        public Task<IReadOnlyList<string>> ListDefinitionNamesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(S.Definitions.Values.Select(d => d.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
        public Task<IReadOnlyList<KeyDefinition>> ListDefinitionsAsync(bool includeRetired, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KeyDefinition>>(S.Definitions.Values.Where(d => includeRetired || !d.IsRetired).OrderBy(d => d.Name).ToList());
        public Task<ScopedValue?> GetValueAsync(Guid definitionId, ScopeRef scope, CancellationToken ct = default) =>
            Task.FromResult(S.Values.Values.FirstOrDefault(v => v.DefinitionId == definitionId && v.Scope == scope));
        public Task<IReadOnlyList<ScopedValue>> ListValuesAsync(Guid definitionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScopedValue>>(S.Values.Values.Where(v => v.DefinitionId == definitionId).ToList());
        public Task<IReadOnlyList<EffectiveValue>> GetEffectiveValuesAsync(Guid applicationId, Guid tenantId, CancellationToken ct = default) =>
            Task.FromResult(ScopeResolver.Resolve(S.Values.Values, S.Definitions.Values, applicationId, tenantId));
        public Task<IReadOnlyList<SharedGrant>> ListGrantsAsync(Guid? definitionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SharedGrant>>(S.Grants.Values.Where(g => definitionId is null || g.DefinitionId == definitionId).ToList());
        public Task<ChangeSet?> GetChangeSetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(S.ChangeSets.GetValueOrDefault(id));
        public Task<IReadOnlyList<ChangeSet>> ListChangeSetsAsync(Guid? definitionId, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ChangeSet>>(S.ChangeSets.Values.Where(c => definitionId is null || c.Operations.Any(o => o.DefinitionId == definitionId))
                .OrderByDescending(c => c.Revision).Take(limit).ToList());
        public Task<Tenant?> GetTenantByOrgIdAsync(Guid orgId, CancellationToken ct = default) => Task.FromResult(S.Tenants.Values.FirstOrDefault(t => t.KeycloakOrgId == orgId));
        public Task<Application?> GetApplicationByClientIdAsync(string clientId, CancellationToken ct = default) => Task.FromResult(S.Applications.Values.FirstOrDefault(a => a.KeycloakClientId == clientId));
        public Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Tenant>>(S.Tenants.Values.OrderBy(t => t.Alias).ToList());
        public Task<IReadOnlyList<Application>> ListApplicationsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Application>>(S.Applications.Values.OrderBy(a => a.KeycloakClientId).ToList());
        public Task<IReadOnlyList<ServiceAccount>> ListServiceAccountsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ServiceAccount>>(S.Accounts.Values.OrderBy(a => a.KeycloakClientId).ToList());

        public Task<IReadOnlyList<ChangeSet>> ListChangeSetsInRangeAsync(long after, long upto, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ChangeSet>>(S.ChangeSets.Values.Where(c => c.Revision > after && c.Revision <= upto).OrderBy(c => c.Revision).ToList());

        // Visibility-filtered reads: the reference rule (VisibilityFilter) applied inside the "query".
        public Task<KeyDefinition?> GetVisibleDefinitionAsync(Guid id, VisibilityFilter f, CancellationToken ct = default) =>
            Task.FromResult(S.Definitions.GetValueOrDefault(id) is { } d && f.CanViewDefinition(d) ? d : null);

        private IEnumerable<KeyDefinition> VisibleDefs(VisibilityFilter f, DefinitionQuery q) =>
            S.Definitions.Values.Where(f.CanViewDefinition)
                .Where(d => q.IncludeRetired || !d.IsRetired)
                .Where(d => string.IsNullOrEmpty(q.Search) || d.Name.Contains(q.Search, StringComparison.OrdinalIgnoreCase))
                .Where(d => q.Ids is null || q.Ids.Contains(d.Id));

        public Task<IReadOnlyList<KeyDefinition>> ListVisibleDefinitionsAsync(VisibilityFilter f, DefinitionQuery q, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KeyDefinition>>(VisibleDefs(f, q).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Where(d => q.AfterName is null || string.Compare(d.Name, q.AfterName, StringComparison.OrdinalIgnoreCase) > 0).Take(q.Limit).ToList());

        public Task<int> CountVisibleDefinitionsAsync(VisibilityFilter f, DefinitionQuery q, CancellationToken ct = default) => Task.FromResult(VisibleDefs(f, q).Count());

        public Task<IReadOnlyList<ScopedValue>> ListVisibleValuesAsync(VisibilityFilter f, IReadOnlyCollection<Guid> ids, Guid? tenantId, Guid? appId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScopedValue>>(S.Values.Values
                .Where(v => ids.Contains(v.DefinitionId) && f.CanViewValue(S.Definitions.GetValueOrDefault(v.DefinitionId), v.Scope))
                .Where(v => tenantId is null || v.Scope.TenantId is null || v.Scope.TenantId == tenantId)
                .Where(v => appId is null || v.Scope.ApplicationId is null || v.Scope.ApplicationId == appId)
                .OrderBy(v => v.DefinitionId).ThenBy(v => v.Scope.Kind).ToList());

        public Task<IReadOnlyList<EffectiveValue>> GetVisibleEffectiveValuesAsync(Guid app, Guid tenant, VisibilityFilter f, IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult(ScopeResolver.Resolve(S.Values.Values, VisibleOf(f, ids), app, tenant));

        public Task<IReadOnlyList<EffectiveValue>> GetVisibleFallbackValuesAsync(Guid app, Guid tenant, VisibilityFilter f, IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult(f.CanSeeEffective(app, tenant)
                ? ScopeResolver.Resolve(S.Values.Values.Where(v => v.Scope.Kind != ScopeKind.Pair), VisibleOf(f, ids), app, tenant)
                : []);

        private IEnumerable<KeyDefinition> VisibleOf(VisibilityFilter f, IReadOnlyCollection<Guid> ids) =>
            S.Definitions.Values.Where(d => ids.Contains(d.Id) && f.CanViewDefinition(d));

        private ChangeSetView? ViewOf(ChangeSet cs, VisibilityFilter f)
        {
            if (f.Unrestricted) return new ChangeSetView(cs, false);
            var visible = cs.Operations.Where(o => o.Target == OperationTarget.Value && o.Scope is { } sc && f.CanViewValue(S.Definitions.GetValueOrDefault(o.DefinitionId), sc)).ToList();
            return visible.Count == 0 ? null : new ChangeSetView(cs with { Operations = visible }, visible.Count != cs.Operations.Count);
        }

        public Task<ChangeSetView?> GetVisibleChangeSetAsync(Guid id, VisibilityFilter f, CancellationToken ct = default) =>
            Task.FromResult(S.ChangeSets.GetValueOrDefault(id) is { } cs ? ViewOf(cs, f) : null);

        public Task<IReadOnlyList<ChangeSetView>> ListVisibleHistoryAsync(VisibilityFilter f, HistoryQuery q, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ChangeSetView>>(S.ChangeSets.Values.OrderByDescending(c => c.Revision)
                .Where(c => q.BeforeRevision is null || c.Revision < q.BeforeRevision)
                .Select(c => ViewOf(c, f)).Where(v => v is not null).Select(v => v!)
                .Where(v => v.Set.Operations.Any(o => Matches(o, q)))
                .Take(q.Limit).ToList());

        private static bool Matches(ChangeOperation o, HistoryQuery q) =>
            (q.DefinitionId is null || o.DefinitionId == q.DefinitionId) && (q.Scope is null || o.Scope?.Kind == q.Scope)
            && ((q.TenantId is null && q.ApplicationId is null) || (o.Target == OperationTarget.Value && o.Scope is { } s
                && (q.TenantId is null || s.TenantId is null || s.TenantId == q.TenantId)
                && (q.ApplicationId is null || s.ApplicationId is null || s.ApplicationId == q.ApplicationId)));

        public Task<Tenant?> GetTenantAsync(Guid id, CancellationToken ct = default) => Task.FromResult(S.Tenants.GetValueOrDefault(id));
        public Task<Application?> GetApplicationAsync(Guid id, CancellationToken ct = default) => Task.FromResult(S.Applications.GetValueOrDefault(id));
        public Task<ServiceAccount?> GetServiceAccountByClientAsync(string clientId, CancellationToken ct = default) =>
            Task.FromResult(S.Accounts.Values.FirstOrDefault(a => a.KeycloakClientId == clientId));
        public Task<ServiceAccount?> GetServiceAccountAsync(Guid id, CancellationToken ct = default) => Task.FromResult(S.Accounts.GetValueOrDefault(id));
        public Task<IReadOnlyList<RegistryChange>> ListRegistryChangesAsync(RegistryEntity? entity, Guid? entityId, long? beforeId, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RegistryChange>>(S.RegistryChanges.Where(c => (entity is null || c.Entity == entity) && (entityId is null || c.EntityId == entityId) && (beforeId is null || c.Id < beforeId))
                .OrderByDescending(c => c.Id).Take(limit).ToList());
        public Task<bool> HasRegistryChangesAsync(long after, long upto, CancellationToken ct = default) => Task.FromResult(S.RegistryChanges.Any(c => c.Revision > after && c.Revision <= upto));
    }

    private sealed class ReadScope(State snapshot) : Reader, IReadScope
    {
        protected override State S => snapshot;
        public IConfigurationReader Reader => this;
        public Task<Revision> GetRevisionAsync(CancellationToken ct = default) => Task.FromResult(snapshot.Revision);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Uow(InMemoryStore owner) : Reader, IUnitOfWork, IConfigurationRepository
    {
        private State? _work;
        private bool _holdsLock;
        protected override State S => _work ?? owner._state;   // before the revision is acquired, reads see the committed state
        public IConfigurationRepository Repository => this;

        public async Task<Revision> AcquireNextRevisionAsync(CancellationToken ct = default)
        {
            await BeginWork(ct);
            _work!.Revision = _work.Revision with { Number = _work.Revision.Number + 1 };
            return _work.Revision;
        }

        private async Task BeginWork(CancellationToken ct)
        {
            if (_work is not null) return;
            await owner._writer.WaitAsync(ct);
            _holdsLock = true;
            _work = owner._state.Clone();
        }

        public Task CommitAsync(CancellationToken ct = default)
        {
            if (owner.FailNextCommit) { owner.FailNextCommit = false; throw new InvalidOperationException("Simulated commit failure."); }
            owner._state = _work!;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (_holdsLock) { _holdsLock = false; owner._writer.Release(); }
            return ValueTask.CompletedTask;
        }

        private State W { get { BeginWork(default).GetAwaiter().GetResult(); return _work!; } }

        public Task AddDefinitionAsync(KeyDefinition d, CancellationToken ct = default)
        {
            if (W.Definitions.Values.Any(x => string.Equals(x.Name, d.Name, StringComparison.OrdinalIgnoreCase))) throw new DuplicateException("name");
            W.Definitions[d.Id] = d; return Task.CompletedTask;
        }
        public Task UpdateDefinitionAsync(KeyDefinition d, CancellationToken ct = default) { W.Definitions[d.Id] = d; return Task.CompletedTask; }

        public Task AddValueAsync(ScopedValue v, CancellationToken ct = default)
        {
            if (W.Values.Values.Any(x => x.DefinitionId == v.DefinitionId && x.Scope == v.Scope)) throw new DuplicateException("scope");
            W.Values[v.Id] = v; return Task.CompletedTask;
        }
        public Task UpdateValueAsync(ScopedValue v, CancellationToken ct = default) { W.Values[v.Id] = v; return Task.CompletedTask; }
        public Task DeleteValueAsync(Guid id, CancellationToken ct = default) { W.Values.Remove(id); return Task.CompletedTask; }

        public Task AddGrantAsync(SharedGrant g, CancellationToken ct = default)
        {
            if (W.Grants.Values.Any(x => x.DefinitionId == g.DefinitionId && x.Scope == g.Scope && x.RoleType == g.RoleType && x.RoleClientId == g.RoleClientId && x.RoleName == g.RoleName))
                throw new DuplicateException("grant");
            W.Grants[g.Id] = g; return Task.CompletedTask;
        }
        public Task DeleteGrantAsync(Guid id, CancellationToken ct = default) { W.Grants.Remove(id); return Task.CompletedTask; }

        public Task AddChangeSetAsync(ChangeSet cs, CancellationToken ct = default)
        {
            var ops = cs.Operations.Select(o => o with { Id = W.NextOperationId++ }).ToList();
            W.ChangeSets[cs.Id] = cs with { Operations = ops };
            return Task.CompletedTask;
        }

        // The unique constraints of the PostgreSQL schema (org id, client ids, one active account per pair) are reproduced.
        public Task UpsertTenantAsync(Tenant t, CancellationToken ct = default)
        {
            if (W.Tenants.Values.Any(x => x.Id != t.Id && x.KeycloakOrgId == t.KeycloakOrgId)) throw new DuplicateException("org");
            W.Tenants[t.Id] = t; return Task.CompletedTask;
        }
        public Task UpsertApplicationAsync(Application a, CancellationToken ct = default)
        {
            if (W.Applications.Values.Any(x => x.Id != a.Id && x.KeycloakClientId == a.KeycloakClientId)) throw new DuplicateException("client");
            W.Applications[a.Id] = a; return Task.CompletedTask;
        }
        public Task UpsertServiceAccountAsync(ServiceAccount s, CancellationToken ct = default)
        {
            if (W.Accounts.Values.Any(x => x.Id != s.Id && x.KeycloakClientId == s.KeycloakClientId)) throw new DuplicateException("client");
            if (s.Active && W.Accounts.Values.Any(x => x.Id != s.Id && x.Active && x.ApplicationId == s.ApplicationId && x.TenantId == s.TenantId)) throw new DuplicateException("pair");
            W.Accounts[s.Id] = s; return Task.CompletedTask;
        }
        public Task AddRegistryChangeAsync(RegistryChange c, CancellationToken ct = default)
        {
            W.RegistryChanges.Add(c with { Id = W.RegistryChanges.Count + 1 }); return Task.CompletedTask;
        }
    }
}
