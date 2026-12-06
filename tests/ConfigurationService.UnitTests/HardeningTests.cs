using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Runtime;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Domain.Retention;
using ConfigurationService.Domain.Validation;
using ConfigurationService.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.UnitTests;

/// <summary>Review/QA hardening: schema evaluation limits (M1, M8), registry sync guard (M3), retention floor (M7), administrator assertions (M9), dispatcher catch-up (QA#3).</summary>
public sealed class HardeningTests
{
    private static ValidationRules Schema(string json) => new() { JsonSchema = json };

    // ------------------------------------------------------------------ M1: regex timeout, caps, budget

    [Fact]
    public void A_catastrophic_pattern_hits_the_regex_timeout_instead_of_burning_cpu()
    {
        var evaluator = new JsonSchemaNetEvaluator(new ConfigurationLimits { SchemaEvaluationTimeout = TimeSpan.FromSeconds(20) });
        Assert.True(RegexGuard.IsEffective, "the process-wide default regex timeout must be in place");
        const string schema = """{"type":"string","pattern":"^(a+)+$"}""";
        var hostile = JsonValue.Create(new string('a', 60) + "!");
        var sw = Stopwatch.StartNew();
        var errors = evaluator.Evaluate(schema, hostile);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");   // far below the 20 s evaluation limit: the regex gave up by itself
        Assert.Equal("validation_timeout", Assert.Single(errors).Code);
    }

    [Fact]
    public void Abandoned_evaluations_keep_counting_and_a_flood_fails_fast_with_busy()
    {
        var evaluator = new JsonSchemaNetEvaluator(new ConfigurationLimits { MaxConcurrentSchemaEvaluations = 2, SchemaEvaluationTimeout = TimeSpan.FromMilliseconds(30) });
        using var release = new ManualResetEventSlim();
        evaluator.EvaluateOverride = (_, _) => { release.Wait(TimeSpan.FromSeconds(30)); return Json.Schema.JsonSchema.True.Evaluate(JsonDocument.Parse("1").RootElement); };
        const string schema = """{"type":"string"}""";
        var v = JsonValue.Create("x");

        // two evaluations time out but are still running: they hold both slots
        Assert.Equal("validation_timeout", evaluator.Evaluate(schema, v).Single().Code);
        Assert.Equal("validation_timeout", evaluator.Evaluate(schema, v).Single().Code);
        Assert.Throws<SchemaEvaluationBusyException>(() => evaluator.Evaluate(schema, v));
        Assert.IsAssignableFrom<TimeoutException>(new SchemaEvaluationBusyException());   // the API maps it to 503 with Retry-After

        release.Set();
        evaluator.EvaluateOverride = null;
        SpinWait.SpinUntil(() => { try { return evaluator.Evaluate(schema, v).Count == 0; } catch (SchemaEvaluationBusyException) { return false; } }, TimeSpan.FromSeconds(10));
        Assert.Empty(evaluator.Evaluate(schema, v));   // slots came back when the evaluations really finished
    }

    [Fact]
    public void The_request_budget_caps_total_evaluation_time_across_evaluations()
    {
        var evaluator = new JsonSchemaNetEvaluator();
        var spent = new ValidationBudget(TimeSpan.FromMilliseconds(1));
        Thread.Sleep(20);
        Assert.Equal("validation_timeout", evaluator.Evaluate("""{"type":"string"}""", JsonValue.Create("x"), spent).Single().Code);
        Assert.Empty(evaluator.Evaluate("""{"type":"string"}""", JsonValue.Create("x"), new ValidationBudget(TimeSpan.FromSeconds(5))));
    }

    [Fact]
    public async Task A_definition_update_over_many_values_stops_at_the_budget_with_validation_timeout()
    {
        var limits = new ConfigurationLimits { RequestValidationBudget = TimeSpan.FromMilliseconds(150), SchemaEvaluationTimeout = TimeSpan.FromSeconds(5) };
        var store = new InMemoryStore();
        var slow = new SlowEvaluator(new JsonSchemaNetEvaluator(limits), TimeSpan.FromMilliseconds(100));
        var env = new Env(store, store, store, limits: limits, schemaFactory: _ => slow);
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json, Schema("""{"type":"object"}"""));
        slow.Delay = TimeSpan.Zero;
        for (var i = 0; i < 6; i++)
        {
            var tenant = NewTenant("x" + i);
            await using var uow = await store.BeginWriteAsync();
            await uow.Repository.UpsertTenantAsync(tenant);
            await uow.Repository.AddValueAsync(Val(key.Id, ScopeRef.Tenant(tenant.Id), J("{}")));
            await uow.CommitAsync();
        }
        slow.Delay = TimeSpan.FromMilliseconds(100);   // six values x 100 ms exceeds the 150 ms budget
        var r = await env.Definitions.UpdateAsync(Env.Admin, key with { Validation = Schema("""{"type":"object","maxProperties":3}""") }, key.RowVersion);
        Assert.Equal(FailureKind.Invalid, r.Failure);
        Assert.Contains(r.Errors, e => e.Code == "validation_timeout");
    }

    private sealed class SlowEvaluator(IJsonSchemaEvaluator inner, TimeSpan delay) : IJsonSchemaEvaluator
    {
        public TimeSpan Delay { get; set; } = delay;
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => inner.CheckSchema(schemaText);
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null)
        {
            if (budget is not null && Delay > TimeSpan.Zero)
            {
                Thread.Sleep(Delay);
                if (budget.Exhausted) return [new("validation_timeout", "Validation took too long.", "/value")];
            }
            return inner.Evaluate(schemaText, instance, budget);
        }
    }

    // ------------------------------------------------------------------ M1: schema validation outside the revision lock

    private sealed class SpyEvaluator(IJsonSchemaEvaluator inner, InMemoryStore store) : IJsonSchemaEvaluator
    {
        public List<bool> LockHeldAtEvaluate { get; } = [];
        public Action? BeforeFirstEvaluate { get; set; }
        public int Evaluations { get; set; }
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => inner.CheckSchema(schemaText);
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null)
        {
            Evaluations++;
            LockHeldAtEvaluate.Add(store.WriterLockHeld);
            if (BeforeFirstEvaluate is { } a) { BeforeFirstEvaluate = null; var stale = inner.Evaluate(schemaText, instance, budget); a(); return stale; }
            return inner.Evaluate(schemaText, instance, budget);
        }
    }

    [Fact]
    public async Task Change_set_schema_validation_runs_before_the_revision_lock_and_is_not_repeated_under_it()
    {
        var store = new InMemoryStore();
        SpyEvaluator? spy = null;
        var env = new Env(store, store, store, schemaFactory: l => spy = new SpyEvaluator(new JsonSchemaNetEvaluator(l), store));
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json, Schema("""{"type":"object"}"""));
        spy!.LockHeldAtEvaluate.Clear();

        await env.ApplyAsync(OperationRequest.Create(key.Id, ScopeRef.Global(), J("{}")));
        Assert.Equal([false], spy.LockHeldAtEvaluate);   // evaluated once, outside the lock

        var bad = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(key.Id, ScopeRef.Tenant(env.T1.Id), J("[1]"))]));
        Assert.Equal(FailureKind.Invalid, bad.Failure);   // error semantics unchanged: still 422 from the pre-lock result
        Assert.Contains(bad.Errors, e => e.Code == "schema_violation");
    }

    [Fact]
    public async Task A_definition_that_changes_between_the_pre_lock_check_and_the_lock_is_revalidated_under_the_lock()
    {
        var store = new InMemoryStore();
        SpyEvaluator? spy = null;
        var env = new Env(store, store, store, schemaFactory: l => spy = new SpyEvaluator(new JsonSchemaNetEvaluator(l), store));
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json, Schema("""{"type":"object"}"""));
        // while the request is being pre-validated against the old definition, an administrator tightens it
        spy!.BeforeFirstEvaluate = () =>
            Assert.True(Task.Run(() => env.Definitions.UpdateAsync(Env.Admin, key with { Validation = Schema("""{"type":"object","maxProperties":0}""") }, key.RowVersion)).Result.Succeeded);
        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(key.Id, ScopeRef.Global(), J("""{"a":1}"""))]));
        Assert.Equal(FailureKind.Invalid, r.Failure);   // the stale pre-lock pass is not trusted
        Assert.Contains(r.Errors, e => e.Code == "schema_violation");
        await using var read = await env.Store.BeginReadAsync();
        Assert.Empty(await read.Reader.ListValuesAsync(key.Id));
    }

    [Fact]
    public async Task History_eligibility_is_cheap_while_preview_stays_authoritative()
    {
        var store = new InMemoryStore();
        SpyEvaluator? spy = null;
        var env = new Env(store, store, store, schemaFactory: l => spy = new SpyEvaluator(new JsonSchemaNetEvaluator(l), store));
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json, Schema("""{"type":"object"}"""));
        var first = await env.ApplyAsync(OperationRequest.Create(key.Id, ScopeRef.Global(), J("{}")));
        var row = (await env.GetAsync(key, ScopeRef.Global()))!;
        await env.ApplyAsync(OperationRequest.Update(key.Id, ScopeRef.Global(), J("""{"a":1}"""), row.RowVersion));
        ChangeSet second;
        await using (var read = await env.Store.BeginReadAsync()) second = (await read.Reader.ListChangeSetsAsync(null, 10))[0];
        spy!.Evaluations = 0;

        var cheap = await env.Rollbacks.CheckEligibilityAsync(Env.Admin, new RollbackRequest(second.Id, null, null, null));
        Assert.True(cheap.Succeeded);
        Assert.Equal(0, spy.Evaluations);   // no schema evaluation for the history hint

        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(second.Id, null, null, null));
        Assert.True(preview.Succeeded);
        Assert.True(spy.Evaluations > 0);
        _ = first;
    }

    // ------------------------------------------------------------------ M8: dangling and looping references, bounded cache

    [Theory]
    [InlineData("""{"properties":{"a":{"$ref":"#/$defs/missing"}}}""")]
    [InlineData("""{"$ref":"#/$defs/nope","$defs":{"other":{"type":"string"}}}""")]
    [InlineData("""{"items":{"$ref":"#/properties/x/y"}}""")]
    [InlineData("""{"$ref":"#"}""")]
    [InlineData("""{"$defs":{"a":{"$ref":"#/$defs/b"},"b":{"allOf":[{"$ref":"#/$defs/a"}]}},"$ref":"#/$defs/a"}""")]
    [InlineData("""{"type":"object","type":"string"}""")]   // duplicate keys
    public void Dangling_looping_or_duplicate_key_schemas_are_rejected_at_definition_time(string schema)
    {
        var errors = new JsonSchemaNetEvaluator().CheckSchema(schema);
        Assert.Contains(errors, e => e.Code == "invalid_schema");
    }

    [Theory]
    [InlineData("""{"$defs":{"s":{"type":"string"}},"properties":{"a":{"$ref":"#/$defs/s"}}}""")]
    [InlineData("""{"type":"object","properties":{"child":{"$ref":"#"}}}""")]   // recursion that descends into the value is fine
    [InlineData("""{"$defs":{"a/b":{"type":"string"},"c d":{"type":"number"}},"anyOf":[{"$ref":"#/$defs/a~1b"},{"$ref":"#/$defs/c%20d"}]}""")]
    public void Resolvable_local_references_are_accepted(string schema) => Assert.Empty(new JsonSchemaNetEvaluator().CheckSchema(schema));

    [Fact]
    public void The_compiled_schema_cache_is_bounded()
    {
        var evaluator = new JsonSchemaNetEvaluator(new ConfigurationLimits { MaxCompiledSchemas = 3 });
        for (var i = 0; i < 12; i++) Assert.Empty(evaluator.Evaluate($$"""{"type":"string","maxLength":{{i + 1}}}""", JsonValue.Create("x")));
        Assert.True(evaluator.CachedSchemaCount <= 3);
        Assert.Empty(evaluator.Evaluate("""{"type":"string","maxLength":12}""", JsonValue.Create("x")));   // evicted entries simply recompile
    }

    // ------------------------------------------------------------------ M9: administrator assertions

    [Fact]
    public async Task Definition_and_shared_grant_services_refuse_non_administrators()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("K");
        var editor = new Principal("editor", "Editor") { Kind = PrincipalKind.Editor };
        var consumer = new Principal("sa", "") { Kind = PrincipalKind.Consumer };
        var grants = new SharedGrantService(store, env.Clock);
        var before = await env.FingerprintAsync();

        foreach (var p in new[] { editor, consumer, new Principal("nobody") })
        {
            Assert.Equal(FailureKind.Forbidden, (await env.Definitions.CreateAsync(p, Def("Other"))).Failure);
            Assert.Equal(FailureKind.Forbidden, (await env.Definitions.UpdateAsync(p, key, key.RowVersion)).Failure);
            Assert.Equal(FailureKind.Forbidden, (await env.Definitions.RetireAsync(p, key.Id, key.RowVersion)).Failure);
            var grant = new SharedGrant { Id = Guid.Empty, DefinitionId = key.Id, Scope = ScopeRef.Global(), RoleType = GrantRoleType.Realm, RoleName = "r" };
            Assert.Equal(FailureKind.Forbidden, (await grants.CreateAsync(p, grant)).Failure);
            Assert.Equal(FailureKind.Forbidden, (await grants.DeleteAsync(p, Guid.NewGuid())).Failure);
        }
        Assert.Equal(before, await env.FingerprintAsync());   // nothing was written
        Assert.True((await grants.CreateAsync(Env.Admin, new SharedGrant { Id = Guid.Empty, DefinitionId = key.Id, Scope = ScopeRef.Global(), RoleType = GrantRoleType.Realm, RoleName = "r" })).Succeeded);
    }

    // ------------------------------------------------------------------ M7: retention floor

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Retention_below_two_years_fails_and_deletes_nothing(int years)
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("K");
        env.Clock.UtcNow = env.Clock.UtcNow.AddYears(-5);
        await env.ApplyAsync(OperationRequest.Create(key.Id, ScopeRef.Global(), J("\"x\"")));
        env.Clock.UtcNow = env.Clock.UtcNow.AddYears(5);
        var count = store.ChangeSetCount;

        var job = new RetentionJob(store, store, env.Clock, new RetentionOptions { RetentionYears = years });
        await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync());
        Assert.Equal(count, store.ChangeSetCount);

        var ok = await new RetentionJob(store, store, env.Clock, new RetentionOptions { RetentionYears = 2 }).RunAsync();
        Assert.True(ok.Ran);
        Assert.True(store.ChangeSetCount < count);
    }

    // ------------------------------------------------------------------ M3: registry sync mass-deactivation guard

    private sealed class FakeSource : IRegistrySource
    {
        public RegistrySnapshot Snapshot { get; set; } = new([], [], []);
        public Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
    }

    private static RegistrySnapshot Registry(int tenants)
    {
        var orgs = Enumerable.Range(0, tenants).Select(i => new RegistryTenant(new Guid(i + 1, 0, 0, new byte[8]), "t" + i, "T" + i)).ToList();
        return new RegistrySnapshot(orgs, [new("app", "App")], orgs.Select((t, i) => new RegistryServiceAccount("sa" + i, "app", t.OrgId)).ToList());
    }

    private static async Task<(int tenants, int accounts)> ActiveAsync(InMemoryStore store)
    {
        await using var read = await store.BeginReadAsync();
        return ((await read.Reader.ListTenantsAsync()).Count(t => t.Active), (await read.Reader.ListServiceAccountsAsync()).Count(a => a.Active));
    }

    [Fact]
    public async Task Registry_sync_refuses_an_empty_source_and_mass_deactivation_unless_forced()
    {
        var store = new InMemoryStore();
        var source = new FakeSource { Snapshot = Registry(10) };
        var sync = new RegistrySyncService(store, source, store, store, new FakeClock(DateTime.UtcNow), new RegistrySyncOptions { MaxDeactivationPercent = 50, MaxDeactivationCount = 50 });
        Assert.True((await sync.RunAsync()).Succeeded);
        Assert.Equal((10, 10), await ActiveAsync(store));

        // an empty answer (misconfigured realm, truncated response) must not wipe the registry
        source.Snapshot = new RegistrySnapshot([], [], []);
        var empty = await sync.RunAsync();
        Assert.False(empty.Succeeded);
        Assert.Equal("empty_source", empty.ErrorCode);
        Assert.Equal((10, 10), await ActiveAsync(store));

        // losing 8 of 10 tenants and their accounts (16 of 21 active entries) exceeds the percentage limit
        source.Snapshot = Registry(2);
        var mass = await sync.RunAsync();
        Assert.False(mass.Succeeded);
        Assert.Equal("mass_deactivation_blocked", mass.ErrorCode);
        Assert.Equal((10, 10), await ActiveAsync(store));
        Assert.Equal("mass_deactivation_blocked", (await store.GetLastRunAsync())!.ErrorCode);   // visible in sync-status

        // a small, ordinary removal goes through
        source.Snapshot = Registry(9);
        var small = await sync.RunAsync();
        Assert.True(small.Succeeded);
        Assert.Equal(2, small.Deactivated);
        Assert.Equal((9, 9), await ActiveAsync(store));

        // an operator who confirmed the loss can force it
        source.Snapshot = Registry(2);
        var forced = await sync.RunAsync(force: true);
        Assert.True(forced.Succeeded);
        Assert.Equal((2, 2), await ActiveAsync(store));
    }

    [Fact]
    public async Task Registry_sync_absolute_deactivation_count_limit_applies()
    {
        var store = new InMemoryStore();
        var source = new FakeSource { Snapshot = Registry(20) };
        var sync = new RegistrySyncService(store, source, store, store, new FakeClock(DateTime.UtcNow), new RegistrySyncOptions { MaxDeactivationPercent = 100, MaxDeactivationCount = 2 });   // the limit applies per entity type
        await sync.RunAsync();
        source.Snapshot = Registry(17);   // 3 tenants and 3 accounts gone: each type exceeds 2
        Assert.Equal("mass_deactivation_blocked", (await sync.RunAsync()).ErrorCode);
        source.Snapshot = Registry(19);   // 1 tenant and 1 account
        Assert.True((await sync.RunAsync()).Succeeded);
    }

    // ------------------------------------------------------------------ QA#3: dispatcher first-poll window

    private sealed class FixedSource(Revision r) : IRevisionSource
    {
        public Revision Current { get; set; } = r;
        public Task<Revision> GetCurrentRevisionAsync(CancellationToken ct = default) => Task.FromResult(Current);
    }

    private sealed class EmptyFeed : IChangeFeed
    {
        public Task<IReadOnlyList<ChangeSet>> GetChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ChangeSet>>([]);
    }

    private sealed class TickNotifier : IChangeNotifier
    {
        public Task WaitForSignalAsync(CancellationToken ct = default) => Task.Delay(10, ct);
    }

    private static ChangeDispatcher Dispatcher(IRevisionSource source, SseHub hub) =>
        new(source, new EmptyFeed(), new TickNotifier(), hub, new DispatcherHealth(), new SystemClock(), NullLogger<ChangeDispatcher>.Instance);

    [Fact]
    public async Task A_stream_that_connected_before_the_first_poll_is_told_about_changes_it_missed()
    {
        var epoch = Guid.NewGuid();
        var hub = new SseHub();
        using var behind = hub.Subscribe(new PairRef(Guid.NewGuid(), Guid.NewGuid()));
        behind.HelloRevision = new Revision(epoch, 5);   // hello was sent at 5; the revision is already 7 when the dispatcher first polls
        using var current = hub.Subscribe(new PairRef(Guid.NewGuid(), Guid.NewGuid()));
        current.HelloRevision = new Revision(epoch, 7);
        using var unknown = hub.Subscribe(new PairRef(Guid.NewGuid(), Guid.NewGuid()));   // hello not recorded yet: also gets the current revision (harmless)

        var d = Dispatcher(new FixedSource(new Revision(epoch, 7)), hub);
        await d.StartAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Assert.Equal(new Revision(epoch, 7), await behind.Channel.Reader.ReadAsync(cts.Token));
            Assert.Equal(new Revision(epoch, 7), await unknown.Channel.Reader.ReadAsync(cts.Token));
            await Task.Delay(100);
            Assert.False(current.Channel.Reader.TryRead(out _));   // already at the current revision: no event
        }
        finally { await d.StopAsync(CancellationToken.None); }
    }
}
