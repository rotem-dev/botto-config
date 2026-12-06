using ConfigurationService.Persistence.PostgreSql;
using ConfigurationService.TestSupport;

namespace ConfigurationService.IntegrationTests;

/// <summary>The same visibility scenarios against the PostgreSQL provider's native predicates.</summary>
[Collection("postgres")]
public sealed class PostgreSqlVisibilityScenarios(PostgresFixture fx) : VisibilityScenarioTests, IAsyncLifetime
{
    private readonly List<TestDatabase> _dbs = [];
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() { foreach (var d in _dbs) await d.DisposeAsync(); }

    protected override async Task<Env> CreateEnvAsync()
    {
        var db = await fx.CreateDatabaseAsync();
        _dbs.Add(db);
        var env = new Env(db.ApiStore, new PostgreSqlHistoryRetentionStore(db.Retention), new PostgreSqlJobLock(db.Retention));
        await env.SeedRegistryAsync();
        return env;
    }
}
