using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.TestSupport;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace ConfigurationService.IntegrationTests;

/// <summary>A throwaway signing key and token minting. No real secrets: everything is generated per test run.</summary>
public sealed class TestIdentity
{
    public const string Issuer = "https://idp.test/realms/configuration-test";
    public const string Audience = "configuration-api";
    public RsaSecurityKey SigningKey { get; } = new(RSA.Create(2048)) { KeyId = "test-key-1" };
    public RsaSecurityKey OtherKey { get; } = new(RSA.Create(2048)) { KeyId = "test-key-1" };   // same kid, different key: signature must fail

    public string Mint(Dictionary<string, object?> extra, SecurityKey? key = null, string? issuer = null, string? audience = null,
        DateTime? expires = null, DateTime? notBefore = null, string algorithm = SecurityAlgorithms.RsaSha256, bool defaults = true)
    {
        var claims = new Dictionary<string, object>();
        if (defaults)
        {
            claims["sub"] = "user-" + Guid.NewGuid().ToString("N")[..8];
            claims["scope"] = "openid configuration-api";
        }
        foreach (var (k, v) in extra) { if (v is null) claims.Remove(k); else claims[k] = v; }
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer, Audience = audience ?? Audience,
            IssuedAt = DateTime.UtcNow.AddSeconds(-1),
            NotBefore = notBefore ?? DateTime.UtcNow.AddMinutes(-1), Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            Claims = claims, SigningCredentials = new SigningCredentials(key ?? SigningKey, algorithm),
        });
    }

    public string Admin(string? sub = null) => Mint(new()
    {
        ["sub"] = sub ?? "admin-1", ["preferred_username"] = "admin",
        ["resource_access"] = new Dictionary<string, object> { [Audience] = new Dictionary<string, object> { ["roles"] = new[] { "platform-admin" } } },
    });

    /// <summary>A consumer service-account token: client identity only, no human session.</summary>
    public string Consumer(string clientId) => Mint(new() { ["sub"] = "sa-" + clientId, ["azp"] = clientId, ["client_id"] = clientId, ["preferred_username"] = "service-account-" + clientId });

    /// <summary>A human token with organization claims (nested roles) and an optional list of top-level client/realm roles.</summary>
    public string Human(string sub, Dictionary<string, object>? organization = null, Dictionary<string, object>? resourceAccess = null, string[]? realmRoles = null)
    {
        var c = new Dictionary<string, object?> { ["sub"] = sub, ["sid"] = "session-" + sub, ["azp"] = "admin-ui", ["preferred_username"] = sub };
        if (organization is not null) c["organization"] = organization;
        if (resourceAccess is not null) c["resource_access"] = resourceAccess;
        if (realmRoles is not null) c["realm_access"] = new Dictionary<string, object> { ["roles"] = realmRoles };
        return Mint(c);
    }

    public static Dictionary<string, object> Org(Tenant tenant, params (string appClient, string role)[] roles) => new()
    {
        [tenant.Alias] = new Dictionary<string, object>
        {
            ["id"] = tenant.KeycloakOrgId.ToString(),
            ["resource_access"] = roles.GroupBy(r => r.appClient).ToDictionary(g => g.Key, g => (object)new Dictionary<string, object> { ["roles"] = g.Select(r => r.role).ToArray() }),
        },
    };
}

/// <summary>Captures every log message and exception text so tests can prove values and tokens never reach the logs.</summary>
public sealed class CaptureLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);
    public void Dispose() { }

    private sealed class Capture(CaptureLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{category}|{logLevel}|{formatter(state, exception)}|{exception}");
    }
}

/// <summary>One API replica (a full ASP.NET Core host in memory) over a shared test database.</summary>
public sealed class ApiHost : WebApplicationFactory<Program>
{
    private readonly TestDatabase _db;
    private readonly TestIdentity _identity;
    private readonly Dictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _services;
    public CaptureLoggerProvider Logs { get; } = new();

    public ApiHost(TestDatabase db, TestIdentity identity, bool organizationAuthorization = false, int pollIntervalMs = 1000,
        Dictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null)
    {
        _db = db; _identity = identity; _services = services;
        _settings = new()
        {
            ["Authentication:Authority"] = TestIdentity.Issuer, ["Authentication:Audience"] = TestIdentity.Audience,
            ["Authorization:OrganizationClaimsEnabled"] = organizationAuthorization.ToString(),
            ["Notifications:PollIntervalMs"] = pollIntervalMs.ToString(), ["Notifications:HeartbeatSeconds"] = "1",
            ["Service:EnvironmentName"] = "test",
        };
        if (settings is not null) foreach (var (k, v) in settings) _settings[k] = v;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The API role connection: the same least-privilege identity production uses.
        _settings["ConnectionStrings:Configuration"] = _db.ApiConnectionString;
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(_settings));
        builder.ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Trace); l.AddProvider(Logs); });
        builder.ConfigureTestServices(s =>
        {
            s.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                var cfg = new OpenIdConnectConfiguration { Issuer = TestIdentity.Issuer };
                cfg.SigningKeys.Add(_identity.SigningKey);
                o.Configuration = cfg;
                o.RequireHttpsMetadata = false;
            });
            _services?.Invoke(s);
        });
    }

    public HttpClient Client(string? token = null)
    {
        var c = CreateClient();
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }
}

public static class HttpExtensions
{
    public static async Task<JsonNode?> JsonAsync(this HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync());

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient c, string url, JsonNode body, params (string, string)[] headers)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        return c.SendAsync(req);
    }

    public static Task<HttpResponseMessage> PutJsonAsync(this HttpClient c, string url, JsonNode body, params (string, string)[] headers)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body) };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        return c.SendAsync(req);
    }
}
