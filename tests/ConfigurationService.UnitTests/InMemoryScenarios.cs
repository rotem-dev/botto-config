using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.TestSupport;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.UnitTests;

/// <summary>Runs the shared domain scenarios against the in-memory fake of the ports.</summary>
public sealed class InMemoryScenarios : ScenarioTests
{
    protected override async Task<Env> CreateEnvAsync()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        return env;
    }

    [Fact]
    public async Task A_failure_while_committing_leaves_nothing_behind()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        var a = await env.DefineAsync("A");
        var before = await env.FingerprintAsync();
        store.FailNextCommit = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\""))])));
        Assert.Equal(before, await env.FingerprintAsync());
        // the writer lock was released and the revision counter has no gap
        var cs = await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\"")));
        Assert.Equal(2, cs.Revision);
    }

    [Fact]
    public async Task Retention_does_not_run_twice_concurrently()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await using var held = await store.TryAcquireAsync("retention");
        var run = await env.Retention.RunAsync();
        Assert.False(run.Ran);
    }
}
