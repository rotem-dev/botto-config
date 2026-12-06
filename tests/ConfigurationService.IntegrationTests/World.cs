using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Persistence.PostgreSql;
using ConfigurationService.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace ConfigurationService.IntegrationTests;

/// <summary>A migrated database with a seeded registry plus any number of API replicas over it.</summary>
public sealed class World : IAsyncDisposable
{
    private readonly List<ApiHost> _hosts = [];
    public TestDatabase Db { get; private set; } = null!;
    public Env Env { get; private set; } = null!;
    public TestIdentity Identity { get; } = new();

    public ServiceAccount SaApp1Tenant1 { get; private set; } = null!;
    public ServiceAccount SaApp2Tenant2 { get; private set; } = null!;

    public Tenant T1 => Env.T1;
    public Tenant T2 => Env.T2;
    public Application A1 => Env.A1;
    public Application A2 => Env.A2;

    public static async Task<World> CreateAsync(PostgresFixture fx)
    {
        var w = new World { Db = await fx.CreateDatabaseAsync() };
        w.Env = new Env(w.Db.ApiStore, new PostgreSqlHistoryRetentionStore(w.Db.Retention), new PostgreSqlJobLock(w.Db.Retention));
        await w.Env.SeedRegistryAsync();
        w.SaApp1Tenant1 = new ServiceAccount(Guid.NewGuid(), "sa-app1-t1", w.A1.Id, w.T1.Id, true);
        w.SaApp2Tenant2 = new ServiceAccount(Guid.NewGuid(), "sa-app2-t2", w.A2.Id, w.T2.Id, true);
        await using var uow = await w.Db.ApiStore.BeginWriteAsync();
        await uow.Repository.UpsertServiceAccountAsync(w.SaApp1Tenant1);
        await uow.Repository.UpsertServiceAccountAsync(w.SaApp2Tenant2);
        await uow.CommitAsync();
        return w;
    }

    public ApiHost StartHost(bool organizationAuthorization = false, int pollIntervalMs = 1000, Dictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null)
    {
        var host = new ApiHost(Db, Identity, organizationAuthorization, pollIntervalMs, settings, services);
        _ = host.Server;   // start now so hosted services (the dispatcher) run
        _hosts.Add(host);
        return host;
    }

    public async Task<ApiHost> StopHostAsync(ApiHost host) { _hosts.Remove(host); await host.DisposeAsync(); return host; }

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
        await Db.DisposeAsync();
    }

    // ---- request body helpers
    public static JsonObject ScopeJson(ScopeRef s) => new()
    {
        ["kind"] = s.Kind.ToString().ToLowerInvariant(),
        ["tenantId"] = s.TenantId, ["applicationId"] = s.ApplicationId,
    };

    public static JsonObject CreateOp(KeyDefinition d, ScopeRef s, JsonNode? value) => new() { ["op"] = "create", ["definitionId"] = d.Id, ["scope"] = ScopeJson(s), ["value"] = value, ["expectedVersion"] = null };
    public static JsonObject UpdateOp(KeyDefinition d, ScopeRef s, JsonNode? value, long version) => new() { ["op"] = "update", ["definitionId"] = d.Id, ["scope"] = ScopeJson(s), ["value"] = value, ["expectedVersion"] = version };
    public static JsonObject DeleteOp(KeyDefinition d, ScopeRef s, long version) => new() { ["op"] = "delete", ["definitionId"] = d.Id, ["scope"] = ScopeJson(s), ["expectedVersion"] = version };
    public static JsonObject ChangeSet(params JsonObject[] ops) => new() { ["operations"] = new JsonArray(ops.Select(o => (JsonNode)o).ToArray()) };
}
