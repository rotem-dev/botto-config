using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Client;
using ConfigurationService.Domain.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Xunit.Abstractions;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.IntegrationTests.ClientPackage;

/// <summary>
/// ADR-0004, amendment on client secret reload: a rotated secret is picked up by a running application, against the real API and a real
/// database (real time). The retry interval of a revoked pair is an hour here, so every recovery comes from the secret change.
/// </summary>
[Collection("postgres")]
public sealed class SecretReloadAcceptanceTests(PostgresFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private const string App = "sa-app1-t1";
    private const string OtherApp = "sa-app2-t2";
    private const string S1 = "test-secret-one";
    private const string S2 = "test-secret-rotated";
    private const string S3 = "test-secret-wrong";
    private const string Key = "ConfigurationService:ClientSecret";
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);
    // A file change also waits for the file watcher of the operating system, which a loaded machine delays.
    private static readonly TimeSpan SoonForAFile = TimeSpan.FromSeconds(10);

    private TimeSpan _budget = Soon;

    private World _w = null!;
    private ApiRouter _router = null!;
    private ApiHost _api = null!;
    private KeyDefinition _greeting = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _router = new ApiRouter(_w.Identity) { TokenLifetime = 2 };   // reused for one second, so the next read asks again
        _api = _w.StartHost();
        _router.Connect(_api);
        var created = await _w.Env.Definitions.CreateAsync(TestSupport.Env.Admin, Def("Billing.Greeting"));
        Assert.True(created.Succeeded);
        _greeting = created.Value!;
        await CommitAsync(Pair11, "first");
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    private ScopeRef Pair11 => ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
    private ScopeRef Pair22 => ScopeRef.Pair(_w.A2.Id, _w.T2.Id);

    private async Task CommitAsync(ScopeRef scope, string value)
    {
        var existing = await _w.Env.GetAsync(_greeting, scope);
        var operation = existing is null ? World.CreateOp(_greeting, scope, value) : World.UpdateOp(_greeting, scope, value, existing.RowVersion);
        var response = await _api.Client(_w.Identity.Admin()).PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(operation));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private sealed class Billing
    {
        public string Greeting { get; set; } = "default";
    }

    /// <summary>A source the test changes while the host runs.</summary>
    private sealed class Reloadable : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void Change(string key, string value)
        {
            Data = new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase) { [key] = value };
            OnReload();
        }
    }

    private static Reloadable Add(ClientHost client, params (string Key, string Value)[] values)
    {
        var source = new Reloadable();
        foreach (var (key, value) in values) source.Change(key, value);
        ((IConfigurationBuilder)client.Builder.Configuration).Add(source);
        return source;
    }

    /// <summary>The options of a pair with its secret left to configuration.</summary>
    private Action<ConfigurationServiceClientOptions> FromConfiguration(string clientId)
    {
        var connect = new ClientHost(_router).Connect(clientId);
        return o =>
        {
            var secret = o.ClientSecret;
            connect(o);
            o.ClientSecret = secret;
            o.RevokedRetryInterval = TimeSpan.FromHours(1);
        };
    }

    private static ConcurrentQueue<string> Watch(ClientHost client)
    {
        var seen = new ConcurrentQueue<string>();
        client.Services.GetRequiredService<IOptionsMonitor<Billing>>().OnChange(v => seen.Enqueue(v.Greeting));
        return seen;
    }

    private async Task<ClientHost> StartAsync(Func<ClientHost, Reloadable?> addSource)
    {
        var client = new ClientHost(_router);
        addSource(client);
        client.Builder.AddConfigurationService(configure: FromConfiguration(App));
        client.Builder.Services.Configure<Billing>(client.Builder.Configuration.GetSection("Billing"));
        await client.StartAsync();
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");
        return client;
    }

    private async Task Within(string what, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        await ClientHost.Until(condition, _budget, what);
        output.WriteLine($"{what}: {watch.Elapsed.TotalSeconds:0.000} s");
    }

    /// <summary>Rotation at the identity provider first: the next change meets a refused token and the pair is revoked.</summary>
    private async Task RotateUntilRevokedAsync(ClientHost client)
    {
        _router.Rotate(App, S2);
        await Task.Delay(TimeSpan.FromSeconds(1.5));   // the cached token is due for renewal
        await CommitAsync(Pair11, "meanwhile");
        await Within("rotation to revoked", () => client.Status().State == ConfigurationServicePairState.Revoked);
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, client.Status().LastError);
        Assert.Equal(HealthStatus.Unhealthy, await client.HealthAsync());
        Assert.Equal("first", client.Configuration["Billing:Greeting"]);
    }

    private async Task RecoversAndFollowsAsync(ClientHost client, ConcurrentQueue<string> seen, Action supplyNewSecret)
    {
        var watch = Stopwatch.StartNew();
        supplyNewSecret();
        await ClientHost.Until(() => client.Status().State == ConfigurationServicePairState.Healthy, _budget, "recovery");
        output.WriteLine($"new secret to Healthy: {watch.Elapsed.TotalSeconds:0.000} s");
        await Within("the change made while revoked", () => seen.Contains("meanwhile"));
        Assert.Equal(HealthStatus.Healthy, await client.HealthAsync());
        await Within("the new change stream", () => client.Status().SseConnected);
        await CommitAsync(Pair11, "after");
        await Within("a committed change to OnChange", () => seen.Contains("after"));
    }

    [Fact]
    public async Task A_rotated_secret_ends_the_revocation_and_changes_arrive_again()
    {
        Reloadable source = null!;
        await using var client = await StartAsync(c => source = Add(c, (Key, S1)));
        var seen = Watch(client);
        await RotateUntilRevokedAsync(client);
        await RecoversAndFollowsAsync(client, seen, () => source.Change(Key, S2));
    }

    [Fact]
    public async Task A_wrong_new_secret_revokes_and_the_right_one_recovers_at_once()
    {
        Reloadable source = null!;
        await using var client = await StartAsync(c => source = Add(c, (Key, S1)));
        var seen = Watch(client);

        source.Change(Key, S3);
        await Within("wrong secret to revoked", () => client.Status().State == ConfigurationServicePairState.Revoked);
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, client.Status().LastError);
        Assert.Equal(HealthStatus.Unhealthy, await client.HealthAsync());
        await CommitAsync(Pair11, "meanwhile");

        await RecoversAndFollowsAsync(client, seen, () => source.Change(Key, S1));
        Assert.DoesNotContain(client.Logs.Lines, l => l.Contains(S1) || l.Contains(S3));
    }

    [Fact]
    public async Task A_secret_in_a_json_file_with_reload_on_change_is_picked_up()
    {
        _budget = SoonForAFile;
        var folder = Directory.CreateTempSubdirectory("configuration-client-secret-");
        var file = Path.Combine(folder.FullName, "client.json");
        void Write(string secret) => File.WriteAllText(file, new JsonObject { ["ConfigurationService"] = new JsonObject { ["ClientSecret"] = secret } }.ToJsonString());
        try
        {
            Write(S1);
            await using var client = await StartAsync(c =>
            {
                c.Builder.Configuration.AddJsonFile(file, optional: false, reloadOnChange: true);
                return null;
            });
            var seen = Watch(client);
            await RotateUntilRevokedAsync(client);
            await RecoversAndFollowsAsync(client, seen, () => Write(S2));
            Assert.DoesNotContain(client.Logs.Lines, l => l.Contains(S1) || l.Contains(S2));
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Only_the_pair_whose_secret_changed_is_affected()
    {
        _router.TokenLifetime = 300;
        await CommitAsync(Pair22, "other");
        await using var client = new ClientHost(_router);
        var source = Add(client, ("One:ClientSecret", S1), ("Two:ClientSecret", _router.Secret(OtherApp)));
        client.Builder.AddConfigurationServicePair("one", "One", FromConfiguration(App));
        client.Builder.AddConfigurationServicePair("two", "Two", FromConfiguration(OtherApp));
        await client.StartAsync();
        await ClientHost.Until(() => client.Status("one").SseConnected && client.Status("two").SseConnected, Soon, "both change streams");
        var pairs = client.Services.GetRequiredService<IConfigurationServicePairs>();
        int OtherTokens() => _router.TokenRequests.Count(id => id == OtherApp);
        var tokens = OtherTokens();
        var changes = 0;
        ChangeToken.OnChange(pairs.GetConfiguration("two").GetReloadToken, () => Interlocked.Increment(ref changes));

        source.Change("One:ClientSecret", S3);
        await Within("wrong secret of one pair to revoked", () => client.Status("one").State == ConfigurationServicePairState.Revoked);
        Assert.Equal(HealthStatus.Unhealthy, await client.HealthAsync("configuration-service:one"));
        Assert.Equal(HealthStatus.Healthy, await client.HealthAsync("configuration-service:two"));
        Assert.True(client.Status("two").SseConnected);

        _router.Rotate(App, S2);
        source.Change("One:ClientSecret", S2);
        await Within("recovery of that pair", () => client.Status("one").State == ConfigurationServicePairState.Healthy);
        Assert.Equal((tokens, 0), (OtherTokens(), Volatile.Read(ref changes)));
        Assert.Equal("other", pairs.GetConfiguration("two")["Billing:Greeting"]);
        Assert.Equal(ConfigurationServicePairState.Healthy, client.Status("two").State);
    }
}
