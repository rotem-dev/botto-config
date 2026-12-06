using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ConfigurationService.IntegrationTests.ClientPackage;

/// <summary>
/// The network between a client and the in-process API: runtime requests go to whichever replica is current (none = connection refused),
/// token requests are answered by the test identity after checking the client credentials.
/// </summary>
public sealed class ApiRouter(TestIdentity identity)
{
    private volatile Replica? _target;
    private readonly ConcurrentDictionary<string, string> _secrets = new(new Dictionary<string, string> { ["sa-app1-t1"] = "test-secret-one", ["sa-app2-t2"] = "test-secret-two" });

    /// <summary>The <c>expires_in</c> of the tokens handed out, in seconds.</summary>
    public int TokenLifetime { get; set; } = 300;

    /// <summary>One entry for each token request, accepted or not.</summary>
    public ConcurrentQueue<string> TokenRequests { get; } = new();

    /// <summary>Makes this the only secret the token endpoint accepts for the client, as a regeneration at the identity provider does.</summary>
    public void Rotate(string clientId, string secret) => _secrets[clientId] = secret;

    private sealed record Replica(HttpMessageInvoker Invoker);

    /// <summary>Bearer tokens each pair handler sent to the API.</summary>
    public ConcurrentQueue<(string Owner, string Bearer)> Bearers { get; } = new();

    /// <summary>When set, replaces the body of successful snapshot answers (a faulty proxy or server).</summary>
    public Func<string, string>? RewriteSnapshot { get; set; }

    public string? LastSnapshot { get; private set; }

    public void Connect(ApiHost host) => _target = new Replica(new HttpMessageInvoker(host.Server.CreateHandler()));

    public void Disconnect() => _target = null;

    public string Secret(string clientId) => _secrets[clientId];

    public HttpMessageHandler Handler(string owner) => new Routed(this, owner);

    private sealed class Routed(ApiRouter router, string owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal)) return await router.TokenAsync(request, cancellationToken);

            var target = router._target ?? throw new HttpRequestException(HttpRequestError.ConnectionError);
            router.Bearers.Enqueue((owner, request.Headers.Authorization!.Parameter!));
            var response = await target.Invoker.SendAsync(request, cancellationToken);
            if (!path.EndsWith("/v1/runtime/configuration", StringComparison.Ordinal) || response.StatusCode != HttpStatusCode.OK) return response;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            router.LastSnapshot = body;
            if (router.RewriteSnapshot is { } rewrite) body = rewrite(body);
            response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return response;
        }
    }

    private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = (await request.Content!.ReadAsStringAsync(ct)).Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        TokenRequests.Enqueue(form["client_id"]);
        if (form["grant_type"] != "client_credentials" || !_secrets.TryGetValue(form["client_id"], out var secret) || secret != form["client_secret"])
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var token = new JsonObject { ["access_token"] = identity.Consumer(form["client_id"]), ["expires_in"] = TokenLifetime };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(token.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

/// <summary>An application host that uses the client package against the router.</summary>
public sealed class ClientHost : IAsyncDisposable
{
    private readonly ApiRouter _router;
    private IHost? _host;
    public HostApplicationBuilder Builder { get; } = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    public CaptureLoggerProvider Logs { get; } = new();

    public ClientHost(ApiRouter router)
    {
        _router = router;
        Builder.Logging.AddProvider(Logs);
    }

    public Action<ConfigurationServiceClientOptions> Connect(string clientId, Action<ConfigurationServiceClientOptions>? more = null) => o =>
    {
        o.ApiBaseUrl = new Uri("https://config.test");
        o.Authority = new Uri("https://idp.test/realms/configuration-test");
        o.ClientId = clientId;
        o.ClientSecret = _router.Secret(clientId);
        o.HandlerFactory = () => _router.Handler(clientId);
        more?.Invoke(o);
    };

    public ClientHost AddHostPair(string clientId = "sa-app1-t1", Action<ConfigurationServiceClientOptions>? more = null)
    {
        Builder.AddConfigurationService(configure: Connect(clientId, more));
        return this;
    }

    public async Task<ClientHost> StartAsync()
    {
        _host = Builder.Build();
        await _host.StartAsync();
        return this;
    }

    public IServiceProvider Services => _host!.Services;
    public IConfiguration Configuration => Services.GetRequiredService<IConfiguration>();

    public ConfigurationServicePairStatus Status(string pair = "") => Services.GetRequiredService<IConfigurationServicePairs>().GetStatus(pair);

    public async Task<HealthStatus> HealthAsync(string name = "configuration-service") =>
        (await Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries[name].Status;

    public static async Task Until(Func<bool> condition, TimeSpan limit, string what)
    {
        var until = DateTime.UtcNow + limit;
        while (!condition())
        {
            if (DateTime.UtcNow > until) Assert.Fail($"{what} did not happen within {limit}");
            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is null) return;
        await _host.StopAsync();
        _host.Dispose();
    }
}
