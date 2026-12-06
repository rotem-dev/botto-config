using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Domain.Validation;
using ConfigurationService.TestSupport;
using Microsoft.Extensions.Logging;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.UnitTests;

/// <summary>Second hardening round: runaway evaluations (N1), regex guard failure (N2), budget clamping (N3), per-entity sync guard (N4), rollback validation outside the lock (N6).</summary>
public sealed class ResilienceHardeningTests
{
    private static ValidationRules Schema(string json) => new() { JsonSchema = json };

    // ------------------------------------------------------------------ N1: reference caps

    private static string Chain(int length, bool fanOut)
    {
        var defs = new List<string>();
        for (var i = 0; i < length; i++)
        {
            var next = i + 1 < length ? $"{{\"$ref\":\"#/$defs/d{i + 1}\"}}" : "{\"type\":\"string\"}";
            defs.Add(fanOut ? $"\"d{i}\":{{\"allOf\":[{next},{next}]}}" : $"\"d{i}\":{next}");
        }
        return "{\"$defs\":{" + string.Join(",", defs) + "},\"$ref\":\"#/$defs/d0\"}";
    }

    [Fact]
    public void A_reference_chain_deeper_than_the_cap_is_refused_without_overflowing_the_stack()
    {
        var evaluator = new JsonSchemaNetEvaluator();
        Assert.Empty(evaluator.CheckSchema(Chain(20, false)));
        Assert.Equal("limit_exceeded", Assert.Single(evaluator.CheckSchema(Chain(40, false))).Code);
        // thousands of links in one 64 KB schema: refused, and the checker's own recursion is bounded by the cap
        var huge = Chain(1_500, false);
        Assert.True(huge.Length < 64 * 1024);
        Assert.Equal("limit_exceeded", Assert.Single(evaluator.CheckSchema(huge)).Code);
    }

    [Fact]
    public void Exponential_reference_fan_out_is_refused_at_definition_time()
    {
        var evaluator = new JsonSchemaNetEvaluator();
        Assert.Empty(evaluator.CheckSchema(Chain(8, true)));    // 2^8 = 256 paths
        var fan = evaluator.CheckSchema(Chain(25, true));       // 2^25 paths, depth well below the depth cap
        Assert.Equal("limit_exceeded", Assert.Single(fan).Code);
    }

    // ------------------------------------------------------------------ N1: stuck slots

    [Fact]
    public async Task Abandoned_evaluations_are_reported_as_stuck_slots_and_exhaust_the_monitor_until_they_finish()
    {
        var limits = new ConfigurationLimits
        {
            MaxConcurrentSchemaEvaluations = 2, SchemaEvaluationTimeout = TimeSpan.FromMilliseconds(20), StuckEvaluationGrace = TimeSpan.FromMilliseconds(60),
        };
        var evaluator = new JsonSchemaNetEvaluator(limits);
        using var release = new ManualResetEventSlim();
        evaluator.EvaluateOverride = (_, _) => { release.Wait(TimeSpan.FromSeconds(30)); return Json.Schema.JsonSchema.True.Evaluate(JsonDocument.Parse("1").RootElement); };
        Assert.False(evaluator.GetSlotStatus().Exhausted);
        for (var i = 0; i < 2; i++) Assert.Equal("validation_timeout", evaluator.Evaluate("""{"type":"string"}""", JsonValue.Create("x")).Single().Code);

        Assert.True(SpinWait.SpinUntil(() => evaluator.GetSlotStatus().Exhausted, TimeSpan.FromSeconds(5)));
        var status = evaluator.GetSlotStatus();
        Assert.Equal(new SchemaSlotStatus(2, 2, 2), status);

        using var exporter = new MetricsExporter();
        var text = exporter.Render();
        Assert.Matches(@"(?m)^configuration_schema_evaluation_stuck_slots (\d+)$", text);
        Assert.True(double.Parse(System.Text.RegularExpressions.Regex.Match(text, @"(?m)^configuration_schema_evaluation_stuck_slots (\d+)$").Groups[1].Value) >= 2);

        release.Set();
        evaluator.EvaluateOverride = null;
        Assert.True(SpinWait.SpinUntil(() => evaluator.GetSlotStatus() == new SchemaSlotStatus(2, 0, 0), TimeSpan.FromSeconds(10)));   // slots reclaimed when the evaluations end
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------ N3: budget clamping

    [Fact]
    public void The_budget_never_reports_a_negative_remaining_time_and_odd_timeouts_never_reach_Wait()
    {
        var spent = new ValidationBudget(TimeSpan.FromMilliseconds(1));
        Thread.Sleep(30);
        Assert.Equal(TimeSpan.Zero, spent.Remaining);

        foreach (var timeout in new[] { Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(-5), TimeSpan.MaxValue })
        {
            var evaluator = new JsonSchemaNetEvaluator(new ConfigurationLimits { SchemaEvaluationTimeout = timeout });
            var errors = evaluator.Evaluate("""{"type":"string"}""", JsonValue.Create("x"), new ValidationBudget(TimeSpan.FromSeconds(5)));   // must not throw ArgumentOutOfRangeException
            Assert.True(errors.Count == 0 || errors.Single().Code == "validation_timeout");
        }
    }

    // ------------------------------------------------------------------ N2: regex guard

    private sealed class FailingApplier : IRegexGuardApplier { public bool Apply(TimeSpan timeout) => false; }
    private sealed class ThrowingApplier : IRegexGuardApplier { public bool Apply(TimeSpan timeout) => throw new FieldAccessException(); }

    private sealed class Capture : ILogger<RegexGuardStartup>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static long CounterTotal(string instrument, Func<Task> act)
    {
        long total = 0;
        using var l = new MeterListener();
        l.InstrumentPublished = (i, ml) => { if (i.Name == instrument) ml.EnableMeasurementEvents(i); };
        l.SetMeasurementEventCallback<long>((_, v, _, _) => Interlocked.Add(ref total, v));
        l.Start();
        act().GetAwaiter().GetResult();
        return Interlocked.Read(ref total);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_regex_guard_that_did_not_take_effect_warns_counts_and_fails_readiness_only_when_required(bool required)
    {
        foreach (IRegexGuardApplier applier in new IRegexGuardApplier[] { new FailingApplier(), new ThrowingApplier() })
        {
            var status = new RegexGuardStatus { Required = required };
            var log = new Capture();
            var failures = CounterTotal("configuration.regex_guard_failures", () => new RegexGuardStartup(new ConfigurationLimits(), applier, status, log).StartAsync(default));
            Assert.Equal(1, failures);
            Assert.True(status.Checked);
            Assert.False(status.Effective);
            Assert.Equal(!required, status.Healthy);   // fail closed by default
            Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning);
        }

        var ok = new RegexGuardStatus();
        var okLog = new Capture();
        Assert.Equal(0, CounterTotal("configuration.regex_guard_failures", () => new RegexGuardStartup(new ConfigurationLimits(), new RegexGuardApplier(), ok, okLog).StartAsync(default)));
        Assert.True(ok.Healthy);
        Assert.Empty(okLog.Lines);
        Assert.False(new RegexGuardStatus().Healthy);   // required and not yet checked: not ready
    }

    // ------------------------------------------------------------------ N4: per-entity deactivation guard

    private sealed class FakeSource : IRegistrySource
    {
        public RegistrySnapshot Snapshot { get; set; } = new([], [], []);
        public Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
    }

    private static RegistrySnapshot Registry(int tenants, int apps = 1, int accounts = -1)
    {
        var orgs = Enumerable.Range(0, tenants).Select(i => new RegistryTenant(new Guid(i + 1, 0, 0, new byte[8]), "t" + i, "T" + i)).ToList();
        var appList = Enumerable.Range(0, apps).Select(i => new RegistryApplication("app" + i, "App" + i)).ToList();
        var sas = orgs.Select((t, i) => new RegistryServiceAccount("sa" + i, "app0", t.OrgId)).Take(accounts < 0 ? tenants : accounts).ToList();
        return new RegistrySnapshot(orgs, appList, sas);
    }

    private static (RegistrySyncService Sync, FakeSource Source, InMemoryStore Store) NewSync(RegistrySyncOptions options)
    {
        var store = new InMemoryStore();
        var source = new FakeSource { Snapshot = Registry(20, apps: 10) };
        return (new RegistrySyncService(store, source, store, store, new FakeClock(DateTime.UtcNow), options), source, store);
    }

    [Fact]
    public async Task Each_entity_type_has_its_own_percent_and_count_thresholds()
    {
        // service accounts: at most 1 may go; tenants and applications keep the generous defaults
        var (sync, source, store) = NewSync(new RegistrySyncOptions { MaxDeactivationPercent = 100, MaxDeactivationCount = 100, ServiceAccounts = new DeactivationLimit { MaxCount = 1 } });
        Assert.True((await sync.RunAsync()).Succeeded);

        source.Snapshot = Registry(20, apps: 10, accounts: 17);   // 3 accounts gone, tenants and apps untouched
        var blocked = await sync.RunAsync();
        Assert.Equal("mass_deactivation_blocked", blocked.ErrorCode);
        Assert.Equal(["service_accounts"], blocked.BlockedEntityTypes);
        Assert.Equal(20, (await ActiveAccountsAsync(store)));   // nothing written

        source.Snapshot = Registry(20, apps: 10, accounts: 19);   // one account: within its count
        Assert.True((await sync.RunAsync()).Succeeded);
    }

    [Fact]
    public async Task A_small_share_overall_still_blocks_when_one_type_loses_most_of_itself()
    {
        // 9 of 10 applications gone is 9 of 50 active entries overall (18%), but 90% of the applications
        var (sync, source, _) = NewSync(new RegistrySyncOptions { MaxDeactivationPercent = 50, MaxDeactivationCount = 50 });
        await sync.RunAsync();
        source.Snapshot = Registry(20, apps: 1);
        var result = await sync.RunAsync();
        Assert.Equal("mass_deactivation_blocked", result.ErrorCode);
        Assert.Equal(["applications"], result.BlockedEntityTypes);

        var (sync2, source2, _) = NewSync(new RegistrySyncOptions { MaxDeactivationPercent = 50, MaxDeactivationCount = 50, Applications = new DeactivationLimit { MaxPercent = 95 } });
        await sync2.RunAsync();
        source2.Snapshot = Registry(20, apps: 1);
        Assert.True((await sync2.RunAsync()).Succeeded);   // per-type override
    }

    [Fact]
    public async Task A_blocked_run_is_counted_per_entity_type()
    {
        var (sync, source, _) = NewSync(new RegistrySyncOptions());
        await sync.RunAsync();
        source.Snapshot = Registry(2, apps: 10);   // 18 tenants and 18 accounts gone
        var seen = new List<string?>();
        using var l = new MeterListener();
        l.InstrumentPublished = (i, ml) => { if (i.Name == "configuration.registry_sync.blocked") ml.EnableMeasurementEvents(i); };
        l.SetMeasurementEventCallback<long>((_, _, tags, _) => { foreach (var t in tags) if (t.Key == "entity_type") lock (seen) seen.Add(t.Value?.ToString()); });
        l.Start();
        var r = await sync.RunAsync();
        Assert.False(r.Succeeded);
        lock (seen) Assert.Equal(new[] { "service_accounts", "tenants" }, seen.OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    private static async Task<int> ActiveAccountsAsync(InMemoryStore store)
    {
        await using var read = await store.BeginReadAsync();
        return (await read.Reader.ListServiceAccountsAsync()).Count(a => a.Active);
    }

    // ------------------------------------------------------------------ N6: rollback validates before the lock

    private sealed class SpyEvaluator(IJsonSchemaEvaluator inner, InMemoryStore store) : IJsonSchemaEvaluator
    {
        public List<bool> LockHeldAtEvaluate { get; } = [];
        public Action? BeforeNextEvaluate { get; set; }
        public bool TimeOut { get; set; }
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => inner.CheckSchema(schemaText);
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null)
        {
            LockHeldAtEvaluate.Add(store.WriterLockHeld);
            if (TimeOut) return [new("validation_timeout", "Validation took too long.", "/value")];
            if (BeforeNextEvaluate is { } a) { BeforeNextEvaluate = null; var stale = inner.Evaluate(schemaText, instance, budget); a(); return stale; }
            return inner.Evaluate(schemaText, instance, budget);
        }
    }

    private static async Task<(Env Env, SpyEvaluator Spy, KeyDefinition Key, ChangeSet Second)> RollbackSetupAsync()
    {
        var store = new InMemoryStore();
        SpyEvaluator? spy = null;
        var env = new Env(store, store, store, schemaFactory: l => spy = new SpyEvaluator(new JsonSchemaNetEvaluator(l), store));
        await env.SeedRegistryAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json, Schema("""{"type":"object"}"""));
        await env.ApplyAsync(OperationRequest.Create(key.Id, ScopeRef.Global(), J("""{"a":1,"b":2}""")));
        var row = (await env.GetAsync(key, ScopeRef.Global()))!;
        var second = await env.ApplyAsync(OperationRequest.Update(key.Id, ScopeRef.Global(), J("""{"x":1}"""), row.RowVersion));
        return (env, spy!, key, second);
    }

    private static async Task<RollbackRequest> PreviewedAsync(Env env, ChangeSet cs)
    {
        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(cs.Id, null, null, null));
        Assert.True(preview.Succeeded);
        return new RollbackRequest(cs.Id, null, null, preview.Value!.Items.Select(i => new ExpectedVersion(i.DefinitionId, i.Scope, i.CurrentVersion)).ToList());
    }

    [Fact]
    public async Task Rollback_commit_evaluates_each_restored_value_once_and_outside_the_writer_lock()
    {
        var (env, spy, _, second) = await RollbackSetupAsync();
        var request = await PreviewedAsync(env, second);
        spy.LockHeldAtEvaluate.Clear();

        var result = await env.Rollbacks.CommitAsync(Env.Admin, request);
        Assert.True(result.Succeeded);
        Assert.Equal([false], spy.LockHeldAtEvaluate);   // once, before the lock: not again in the plan under the lock nor in the engine
    }

    [Fact]
    public async Task Rollback_revalidates_under_the_lock_when_the_definition_changed_after_the_pre_lock_check()
    {
        var (env, spy, key, second) = await RollbackSetupAsync();
        var request = await PreviewedAsync(env, second);
        // while the commit is validating the restored value, an administrator tightens the schema: the restored {"a":1,"b":2} no longer fits
        spy.BeforeNextEvaluate = () =>
            Assert.True(Task.Run(() => env.Definitions.UpdateAsync(Env.Admin, key with { Validation = Schema("""{"type":"object","maxProperties":1}""") }, key.RowVersion)).Result.Succeeded);

        var result = await env.Rollbacks.CommitAsync(Env.Admin, request);
        Assert.False(result.Succeeded);
        Assert.Equal(FailureKind.Ineligible, result.Failure);   // the stale pre-lock pass is not trusted
        var row = (await env.GetAsync(key, ScopeRef.Global()))!;
        Assert.Equal("""{"x":1}""", row.Value!.ToJsonString());   // nothing was rolled back
    }

    [Fact]
    public async Task A_timed_out_schema_evaluation_is_reported_as_validation_timeout_not_as_ineligible()
    {
        var (env, spy, _, second) = await RollbackSetupAsync();
        var request = await PreviewedAsync(env, second);
        spy.TimeOut = true;

        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, request);
        Assert.Equal(FailureKind.Invalid, preview.Failure);
        Assert.Equal("validation_timeout", Assert.Single(preview.Errors).Code);

        var commit = await env.Rollbacks.CommitAsync(Env.Admin, request);
        Assert.Equal(FailureKind.Invalid, commit.Failure);
        Assert.Contains(commit.Errors, e => e.Code == "validation_timeout");
        Assert.Equal([false], spy.LockHeldAtEvaluate.Skip(spy.LockHeldAtEvaluate.Count - 1).ToList());   // failed before the lock was ever taken
    }
}
