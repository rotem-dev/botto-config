using System.Net;
using System.Text;
using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace ConfigurationService.Client.Tests;

/// <summary>ADR-0004 (g): the server-sent events format and reconnect delays.</summary>
public sealed class SseParserTests
{
    private static List<SseMessage> Feed(string text, int chunk)
    {
        var parser = new SseParser();
        var bytes = Encoding.UTF8.GetBytes(text);
        var messages = new List<SseMessage>();
        for (var i = 0; i < bytes.Length; i += chunk) messages.AddRange(parser.Feed(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i))));
        return messages;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4096)]
    public void Frames_split_anywhere_with_lf_or_crlf_are_dispatched_on_the_empty_line(int chunk)
    {
        var bom = ((char)0xFEFF).ToString();
        var messages = Feed(bom + ": heartbeat\r\n\r\nid: a.1\r\nevent: revision\r\ndata: {\"n\":\"é€\"}\r\n\r\n: heartbeat\n\n"
            + "retry: 10\nevent:revision\ndata:first\ndata: second\ndata:\n\nevent: revision\ndata: unfinished\n", chunk);
        Assert.Equal(
            [new SseMessage("revision", "{\"n\":\"é€\"}", "a.1"), new SseMessage("revision", "first\nsecond\n", null)],
            messages);
    }

    [Fact]
    public void Unknown_events_keep_their_name_and_a_revision_without_data_is_still_reported()
    {
        var messages = Feed("data: plain\n\nevent: other\ndata: x\n\nevent: revision\n\n\n\nunknown: field\n\n", 7);
        Assert.Equal([new SseMessage("message", "plain", null), new SseMessage("other", "x", null), new SseMessage("revision", "", null)], messages);
    }

    [Fact]
    public void Endless_lines_and_events_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => Feed(new string('a', 70_000), 4096));
        Assert.Throws<InvalidDataException>(() => Feed(string.Concat(Enumerable.Repeat("data: " + new string('a', 1000) + "\n", 80)), 4096));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(50, 5)]
    [InlineData(int.MaxValue, 5)]
    public void Reconnect_delay_is_random_between_one_second_and_the_capped_power_of_two(int attempt, double upper)
    {
        Assert.Equal(TimeSpan.FromSeconds(1), ChangeStream.ReconnectDelay(attempt, 0));
        Assert.Equal(upper, ChangeStream.ReconnectDelay(attempt, 0.999999999).TotalSeconds, 3);
        for (var i = 0; i < 100; i++)
            Assert.InRange(ChangeStream.ReconnectDelay(attempt, Random.Shared.NextDouble()).TotalSeconds, 1, upper);
    }
}

/// <summary>ADR-0004 (d): every row of the classification table.</summary>
public sealed class ClassificationTests
{
    private static readonly FakeTimeProvider Time = new();

    [Theory]
    [InlineData(408, FailureClass.Transient, ConfigurationServiceErrorKind.Timeout)]
    [InlineData(429, FailureClass.Transient, ConfigurationServiceErrorKind.TooManyRequests)]
    [InlineData(500, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    [InlineData(503, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    [InlineData(599, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    [InlineData(200, FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot)]
    [InlineData(302, FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot)]
    [InlineData(400, FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot)]
    [InlineData(404, FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot)]
    internal void Api_statuses(int status, FailureClass expected, ConfigurationServiceErrorKind kind)
    {
        var failure = ClientFailure.FromApi(FakeServer.Status((HttpStatusCode)status), Time, "the snapshot request");
        Assert.Equal((expected, kind), (failure.Class, failure.Kind));
    }

    [Theory]
    [InlineData(400, FailureClass.Definite, ConfigurationServiceErrorKind.TokenRefused)]
    [InlineData(401, FailureClass.Definite, ConfigurationServiceErrorKind.TokenRefused)]
    [InlineData(403, FailureClass.Definite, ConfigurationServiceErrorKind.TokenRefused)]
    [InlineData(404, FailureClass.Definite, ConfigurationServiceErrorKind.TokenRefused)]
    [InlineData(408, FailureClass.Transient, ConfigurationServiceErrorKind.Timeout)]
    [InlineData(429, FailureClass.Transient, ConfigurationServiceErrorKind.TooManyRequests)]
    [InlineData(500, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    [InlineData(502, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    [InlineData(307, FailureClass.Transient, ConfigurationServiceErrorKind.ServerError)]
    internal void Token_endpoint_statuses(int status, FailureClass expected, ConfigurationServiceErrorKind kind)
    {
        var failure = ClientFailure.FromTokenEndpoint(FakeServer.Status((HttpStatusCode)status), Time);
        Assert.Equal((expected, kind), (failure.Class, failure.Kind));
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(3600, 60)]
    public void Retry_after_is_honoured_up_to_one_minute(int sent, int used)
    {
        var failure = ClientFailure.FromApi(FakeServer.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(sent)), Time, "x");
        Assert.Equal(TimeSpan.FromSeconds(used), failure.RetryAfter);
        var date = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        date.Headers.RetryAfter = new(Time.GetUtcNow().AddSeconds(sent));
        Assert.Equal(TimeSpan.FromSeconds(used), ClientFailure.FromTokenEndpoint(date, Time).RetryAfter);
    }

    [Fact]
    public void Network_errors_are_transient()
    {
        var failure = ClientFailure.Transport(new HttpRequestException(HttpRequestError.NameResolutionError, "host secret.example"), "the snapshot request");
        Assert.Equal((FailureClass.Transient, ConfigurationServiceErrorKind.Network), (failure.Class, failure.Kind));
        Assert.DoesNotContain("secret.example", failure.Message);
    }
}

/// <summary>ADR-0004 (g): client-credentials tokens.</summary>
public sealed class TokenClientTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly FakeServer _server;

    public TokenClientTests() => _server = new FakeServer(_time);

    private TokenClient Client(string? scope = "configuration-api")
    {
        var settings = PairSettings.Create(new ConfigurationServiceClientOptions
        {
            ApiBaseUrl = new Uri("https://config.test/base/"), Authority = new Uri("https://idp.test/realms/r/"),
            ClientId = "billing-acme", ClientSecret = "s3cr et&=", Scope = scope, HandlerFactory = _server.Handler, TimeProvider = _time,
        }, "ConfigurationService");
        Assert.Equal("https://config.test/base/v1/runtime/configuration", settings.SnapshotUri.ToString());
        Assert.Equal("https://config.test/base/v1/runtime/changes", settings.ChangesUri.ToString());
        Assert.Equal("https://idp.test/realms/r/protocol/openid-connect/token", settings.TokenEndpoint.ToString());
        return new TokenClient(new HttpClient(_server.Handler()), settings, "p");
    }

    private static async Task<string> Value(TokenClient client, string? refused = null) => (await client.GetAsync(refused, default)).Value;

    [Fact]
    public async Task The_client_credentials_grant_sends_credentials_and_scope_in_the_form_body()
    {
        await Client().GetAsync(null, default);
        var call = Assert.Single(_server.Calls(Route.Token));
        Assert.Null(call.Bearer);
        Assert.Equal("grant_type=client_credentials&client_id=billing-acme&client_secret=s3cr+et%26%3D&scope=configuration-api", call.Form);
        await Client(scope: null).GetAsync(null, default);
        Assert.DoesNotContain("scope", _server.Calls(Route.Token)[1].Form);
    }

    [Theory]
    [InlineData(300, 240)]    // Keycloak: renewed 60 s (20 %) before expiry
    [InlineData(100, 70)]     // never less than 30 s before expiry
    [InlineData(3600, 2880)]
    [InlineData(60, 30)]      // the margin is never more than half the lifetime
    [InlineData(20, 10)]      // so a very short token is still reused
    public async Task Tokens_are_cached_and_renewed_before_expiry(int lifetime, int renewAfter)
    {
        _server.ExpiresIn = lifetime;
        var client = Client();
        Assert.Equal("token-1", await Value(client));
        _time.Advance(TimeSpan.FromSeconds(renewAfter - 1));
        Assert.Equal("token-1", await Value(client));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("token-2", await Value(client));
    }

    [Fact]
    public async Task Concurrent_callers_share_one_request_and_a_refused_token_is_replaced_once()
    {
        var client = Client();
        var first = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Value(client)));
        Assert.All(first, t => Assert.Equal("token-1", t));
        var renewed = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Value(client, "token-1")));
        Assert.All(renewed, t => Assert.Equal("token-2", t));
        Assert.Equal(2, _server.Calls(Route.Token).Count);
        client.Invalidate(client.Generation + 1);   // the cached token is of another secret generation: it stays
        Assert.Equal("token-2", await Value(client));
        client.Invalidate(client.Generation);
        Assert.Equal("token-3", await Value(client));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"access_token":""}""")]
    [InlineData("""{"access_token":"line\nbreak"}""")]
    public async Task An_unusable_token_response_is_transient_and_never_quoted(string body)
    {
        _server.OnToken = () => FakeServer.Json(HttpStatusCode.OK, body);
        var failure = await Assert.ThrowsAsync<ClientFailure>(() => Client().GetAsync(null, default));
        Assert.Equal((FailureClass.Transient, ConfigurationServiceErrorKind.ServerError), (failure.Class, failure.Kind));
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("break", failure.ToString());
    }
}

/// <summary>ADR-0004 (f): options come from configuration; errors name the key, never the value.</summary>
public sealed class SettingsTests
{
    private const string Bad = "sentinel-bad-value";

    private static PairSettings Create(params (string Key, string? Value)[] changes)
    {
        var values = new Dictionary<string, string?>
        {
            ["S:ApiBaseUrl"] = "https://config.test", ["S:Authority"] = "https://idp.test/realms/r", ["S:ClientId"] = "c", ["S:ClientSecret"] = "x",
        };
        foreach (var (k, v) in changes) values["S:" + k] = v;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return PairSettings.Create(PairSettings.Read(configuration, "S"), "S");
    }

    [Fact]
    public void Defaults_and_overrides_are_read()
    {
        var d = Create();
        Assert.Equal((30, 5, 60, 10), ((int)d.StartupTimeout.TotalSeconds, (int)d.FallbackPollInterval.TotalSeconds, (int)d.RevokedRetryInterval.TotalSeconds, (int)d.RequestTimeout.TotalSeconds));
        Assert.Null(d.Scope);
        var s = Create(("StartupTimeout", "00:01:00"), ("FallbackPollInterval", "00:00:02"), ("RevokedRetryInterval", "00:10:00"), ("RequestTimeout", "00:00:03"),
            ("Scope", "configuration-api"), ("TokenEndpoint", "https://other.test/token"), ("Authority", null));
        Assert.Equal((60, 2, 600, 3), ((int)s.StartupTimeout.TotalSeconds, (int)s.FallbackPollInterval.TotalSeconds, (int)s.RevokedRetryInterval.TotalSeconds, (int)s.RequestTimeout.TotalSeconds));
        Assert.Equal("https://other.test/token", s.TokenEndpoint.ToString());
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080")]
    public void Plain_http_is_accepted_for_loopback_only(string address) => Assert.StartsWith("http://", Create(("ApiBaseUrl", address)).SnapshotUri.ToString());

    [Theory]
    [InlineData("ApiBaseUrl", null)]
    [InlineData("ApiBaseUrl", "http://config.test")]
    [InlineData("ApiBaseUrl", "ftp://config.test")]
    [InlineData("ApiBaseUrl", Bad)]
    [InlineData("Authority", null)]
    [InlineData("Authority", "http://idp.test/realms/r")]
    [InlineData("TokenEndpoint", "http://idp.test/token")]
    [InlineData("ClientId", null)]
    [InlineData("ClientSecret", "")]
    [InlineData("StartupTimeout", "00:00:00.5")]
    [InlineData("StartupTimeout", "00:11:00")]
    [InlineData("StartupTimeout", Bad)]
    [InlineData("FallbackPollInterval", "00:01:01")]
    [InlineData("RevokedRetryInterval", "00:00:09")]
    [InlineData("RevokedRetryInterval", "01:00:01")]
    [InlineData("RequestTimeout", "00:00:00")]
    public void Invalid_settings_name_the_key_and_not_the_value(string key, string? value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Create((key, value)));
        Assert.Contains($"S:{key}", e.Message);
        Assert.DoesNotContain(Bad, e.ToString());
    }
}
