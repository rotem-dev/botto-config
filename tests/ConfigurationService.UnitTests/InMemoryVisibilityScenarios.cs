using ConfigurationService.TestSupport;

namespace ConfigurationService.UnitTests;

/// <summary>Visibility scenarios against the in-memory fake (the reference rule).</summary>
public sealed class InMemoryVisibilityScenarios : VisibilityScenarioTests
{
    protected override async Task<Env> CreateEnvAsync()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        return env;
    }
}
