using ValueType = ConfigurationService.Domain.Model.ValueType;
using System.Text;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Resolution;
using ConfigurationService.Domain.Retention;
using ConfigurationService.Domain.Validation;

namespace ConfigurationService.TestSupport;

/// <summary>Access policy for tests: everything allowed except explicitly denied keys.</summary>
public sealed class TestPolicy : IAccessPolicy
{
    public HashSet<Guid> DeniedDefinitions { get; } = [];
    public bool CanEditValue(Principal principal, KeyDefinition? definition, ScopeRef scope) =>
        definition is null || !DeniedDefinitions.Contains(definition.Id);
}

/// <summary>Wires the domain services over any store (the in-memory fake or the PostgreSQL provider).</summary>
public sealed class Env
{
    public static readonly Principal Admin = new("admin-sub", "Admin") { Kind = PrincipalKind.Administrator };

    public IConfigurationStore Store { get; }
    public FakeClock Clock { get; }
    public TestPolicy Policy { get; } = new();
    public ChangeSetEngine Engine { get; }
    public DefinitionService Definitions { get; }
    public RollbackService Rollbacks { get; }
    public ValueValidator Validator { get; }
    public EffectiveConfigurationService Effective { get; }
    public RetentionJob Retention { get; }
    public IHistoryRetentionStore RetentionStore { get; }
    public IJobLock JobLock { get; }

    public Tenant T1 { get; } = Builders.NewTenant("t1");
    public Tenant T2 { get; } = Builders.NewTenant("t2");
    public Application A1 { get; } = Builders.NewApp("app1");
    public Application A2 { get; } = Builders.NewApp("app2");

    public Env(IConfigurationStore store, IHistoryRetentionStore retention, IJobLock jobLock, FakeClock? clock = null, ConfigurationLimits? limits = null,
        Func<ConfigurationLimits, IJsonSchemaEvaluator>? schemaFactory = null)
    {
        Store = store;
        Clock = clock ?? new FakeClock(new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc));
        limits ??= new ConfigurationLimits();
        var schemas = schemaFactory?.Invoke(limits) ?? new JsonSchemaNetEvaluator(limits);
        Validator = new ValueValidator(schemas, limits);
        Engine = new ChangeSetEngine(store, Validator, Policy, Clock, limits);
        Definitions = new DefinitionService(store, new DefinitionValidator(schemas, limits), Validator, Clock, limits);
        Rollbacks = new RollbackService(store, Engine, Validator, Policy, limits);
        Effective = new EffectiveConfigurationService(store);
        RetentionStore = retention; JobLock = jobLock;
        Retention = new RetentionJob(retention, jobLock, Clock);
    }

    public async Task SeedRegistryAsync()
    {
        await using var uow = await Store.BeginWriteAsync();
        foreach (var t in new[] { T1, T2 }) await uow.Repository.UpsertTenantAsync(t);
        foreach (var a in new[] { A1, A2 }) await uow.Repository.UpsertApplicationAsync(a);
        await uow.CommitAsync();
    }

    public async Task<KeyDefinition> DefineAsync(string name, ValueType type = ValueType.Text, ValidationRules? rules = null, bool userEditable = true)
    {
        var r = await Definitions.CreateAsync(Admin, Builders.Def(name, type, rules, userEditable));
        return r.Succeeded ? r.Value! : throw new InvalidOperationException($"Seed failed: {r.Errors.FirstOrDefault()?.Code}");
    }

    public async Task<ChangeSet> ApplyAsync(params OperationRequest[] ops)
    {
        var r = await Engine.ApplyAsync(Admin, new ChangeSetRequest(null, ops));
        return r.Succeeded ? r.Value! : throw new InvalidOperationException($"Apply failed: {r.Failure} {string.Join(",", r.Errors.Select(e => e.Code))}");
    }

    public async Task<ScopedValue?> GetAsync(KeyDefinition d, ScopeRef scope)
    {
        await using var read = await Store.BeginReadAsync();
        return await read.Reader.GetValueAsync(d.Id, scope);
    }

    public async Task<IReadOnlyDictionary<string, EffectiveValue>> EffectiveAsync(Application a, Tenant t) =>
        (await Effective.GetSnapshotAsync(a.Id, t.Id)).Values.ToDictionary(v => v.Name);

    /// <summary>A fingerprint of everything observable (revision, values, history) to prove "zero changes".</summary>
    public async Task<string> FingerprintAsync()
    {
        await using var read = await Store.BeginReadAsync();
        var sb = new StringBuilder();
        sb.Append((await read.GetRevisionAsync()).Number).Append('|');
        foreach (var d in await read.Reader.ListDefinitionsAsync(true))
        {
            sb.Append(d.Name).Append(':').Append(d.RowVersion).Append(':').Append(d.IsRetired).Append(';');
            foreach (var v in (await read.Reader.ListValuesAsync(d.Id)).OrderBy(v => v.Scope.Kind).ThenBy(v => v.Scope.TenantId).ThenBy(v => v.Scope.ApplicationId))
                sb.Append(v.Scope.Kind).Append(v.Scope.TenantId).Append(v.Scope.ApplicationId).Append('=').Append(ModelJson.ToText(v.Value)).Append('@').Append(v.RowVersion).Append(',');
        }
        sb.Append('|').Append((await read.Reader.ListChangeSetsAsync(null, 10_000)).Count);
        return sb.ToString();
    }
}
