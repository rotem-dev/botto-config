using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Persistence.PostgreSql;
using ConfigurationService.TestSupport;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.IntegrationTests;

/// <summary>The same domain scenarios as the unit tests, against real PostgreSQL (API role for reads/writes, retention role for pruning).</summary>
[Collection("postgres")]
public sealed class PostgreSqlScenarios(PostgresFixture fx) : ScenarioTests, IAsyncLifetime
{
    private readonly List<TestDatabase> _dbs = [];

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() { foreach (var d in _dbs) await d.DisposeAsync(); }

    protected override async Task<Env> CreateEnvAsync() => (await NewAsync()).env;

    private async Task<(Env env, TestDatabase db)> NewAsync()
    {
        var db = await fx.CreateDatabaseAsync();
        _dbs.Add(db);
        var env = new Env(db.ApiStore, new PostgreSqlHistoryRetentionStore(db.Retention), new PostgreSqlJobLock(db.Retention));
        await env.SeedRegistryAsync();
        return (env, db);
    }

    [Fact]
    public async Task Concurrent_conflicting_batches_commit_exactly_one()
    {
        var (env, _) = await NewAsync();
        var k = await env.DefineAsync("Race");
        await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"0\"")));
        var row = (await env.GetAsync(k, ScopeRef.Global()))!;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Update(k.Id, ScopeRef.Global(), J($"\"w{i}\""), row.RowVersion)]))));
        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.All(results.Where(r => !r.Succeeded), r => Assert.Equal(FailureKind.Conflict, r.Failure));
    }

    [Fact]
    public async Task Concurrent_independent_batches_get_gapless_ordered_revisions()
    {
        var (env, _) = await NewAsync();
        var keys = new List<KeyDefinition>();
        for (var i = 0; i < 6; i++) keys.Add(await env.DefineAsync($"K{i}"));
        var start = (await env.Effective.GetSnapshotAsync(env.A1.Id, env.T1.Id)).Revision.Number;
        var sets = await Task.WhenAll(keys.Select(k => env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"x\""))]))));
        Assert.All(sets, s => Assert.True(s.Succeeded));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => start + i), sets.Select(s => s.Value!.Revision).Order());
    }

    [Fact]
    public async Task Failed_batch_does_not_burn_a_revision_number()
    {
        var (env, _) = await NewAsync();
        var n = await env.DefineAsync("N", Domain.Model.ValueType.Number, new ValidationRules { Max = 1 });
        var before = (await env.Effective.GetSnapshotAsync(env.A1.Id, env.T1.Id)).Revision.Number;
        var bad = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(n.Id, ScopeRef.Global(), J("5"))]));
        Assert.False(bad.Succeeded);
        var ok = await env.ApplyAsync(OperationRequest.Create(n.Id, ScopeRef.Global(), J("1")));
        Assert.Equal(before + 1, ok.Revision);
    }

    [Fact]
    public async Task Job_lock_allows_a_single_runner_and_retention_role_prunes_expired_history()
    {
        var (env, db) = await NewAsync();
        var k = await env.DefineAsync("K");
        env.Clock.UtcNow = DateTime.UtcNow.AddYears(-3);
        await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"old\"")));
        env.Clock.UtcNow = DateTime.UtcNow;
        var locker = new PostgreSqlJobLock(db.Retention);
        await using (var held = await locker.TryAcquireAsync("retention"))
        {
            Assert.NotNull(held);
            Assert.False((await env.Retention.RunAsync()).Ran);   // second runner is refused
        }
        var run = await env.Retention.RunAsync();
        Assert.True(run.Ran);
        Assert.Equal(1, run.DeletedChangeSets);
        Assert.Equal("old", (string)(await env.GetAsync(k, ScopeRef.Global()))!.Value!);
    }
}
