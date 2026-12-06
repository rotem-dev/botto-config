using ConfigurationService.Persistence.PostgreSql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace ConfigurationService.IntegrationTests;

/// <summary>One PostgreSQL container for the whole run; every test class gets its own migrated database.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();
    // Throwaway credentials for the disposable test container only.
    private readonly string _rolePassword = Guid.NewGuid().ToString("N");
    private NpgsqlConnectionStringBuilder _admin = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _admin = new NpgsqlConnectionStringBuilder(_container.GetConnectionString());
        await using var ds = NpgsqlDataSource.Create(_admin.ConnectionString);
        await using var c = ds.CreateCommand($@"
            CREATE ROLE configuration_api LOGIN PASSWORD '{_rolePassword}';
            CREATE ROLE configuration_retention LOGIN PASSWORD '{_rolePassword}';");
        await c.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var ds = NpgsqlDataSource.Create(_admin.ConnectionString))
        await using (var c = ds.CreateCommand($"CREATE DATABASE {name}"))
            await c.ExecuteNonQueryAsync();

        string Conn(string? user) => new NpgsqlConnectionStringBuilder(_admin.ConnectionString)
        {
            Database = name,
            Username = user ?? _admin.Username,
            Password = user is null ? _admin.Password : _rolePassword,
            Pooling = true,
        }.ConnectionString;

        var admin = NpgsqlDataSource.Create(Conn(null));
        await MigrationRunner.MigrateAsync(admin);
        return new TestDatabase(admin, NpgsqlDataSource.Create(Conn("configuration_api")), NpgsqlDataSource.Create(Conn("configuration_retention")))
        {
            ApiConnectionString = Conn("configuration_api"), RetentionConnectionString = Conn("configuration_retention"), AdminConnectionString = Conn(null),
        };
    }
}

public sealed class TestDatabase(NpgsqlDataSource admin, NpgsqlDataSource api, NpgsqlDataSource retention) : IAsyncDisposable
{
    public NpgsqlDataSource Admin { get; } = admin;
    public NpgsqlDataSource Api { get; } = api;
    public NpgsqlDataSource Retention { get; } = retention;
    public PostgreSqlStore ApiStore { get; } = new(api);
    public string ApiConnectionString { get; init; } = "";
    public string RetentionConnectionString { get; init; } = "";
    public string AdminConnectionString { get; init; } = "";

    public async Task<long> ScalarAsync(NpgsqlDataSource ds, string sql)
    {
        await using var c = ds.CreateCommand(sql);
        return Convert.ToInt64(await c.ExecuteScalarAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await Admin.DisposeAsync(); await Api.DisposeAsync(); await Retention.DisposeAsync();
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;
