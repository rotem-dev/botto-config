using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ConfigurationService.Client.Core;
using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;

namespace ConfigurationService.Client.Tests;

internal enum Route { Token, Snapshot, Stream }

internal sealed record Call(Route Route, DateTimeOffset At, string? Bearer, string? IfNoneMatch, string? Form, Uri Address)
{
    /// <summary>A field of a token request.</summary>
    public string? Field(string name) => Form?.Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == name)
        .Select(p => Uri.UnescapeDataString(p[1].Replace('+', ' '))).SingleOrDefault();
}

/// <summary>A scripted token endpoint and runtime API.</summary>
internal sealed class FakeServer(FakeTimeProvider time)
{
    private readonly ConcurrentQueue<Call> _calls = new();
    private int _tokens;

    public string TokenPrefix { get; init; } = "token-";
    public int ExpiresIn { get; set; } = 300;
    public Guid Epoch { get; private set; } = Snapshots.Epoch;
    public long Number { get; private set; } = 1;
    public string Body { get; private set; } = Snapshots.Body(1, Snapshots.Text("Greeting", "hello"));
    public bool AutoHello { get; set; } = true;

    /// <summary>When set, the token endpoint refuses every other client secret.</summary>
    public string? ValidSecret { get; set; }

    /// <summary>Holds a token request back; the result, when not null, is its answer.</summary>
    public Func<Call, CancellationToken, Task<HttpResponseMessage?>>? HoldToken { get; set; }

    /// <summary>When set, answers instead of the default (return null to fall through).</summary>
    public Func<HttpResponseMessage?>? OnToken { get; set; }
    public Func<Call, HttpResponseMessage?>? OnSnapshot { get; set; }
    public Func<Call, HttpResponseMessage?>? OnStream { get; set; }
    public Func<CancellationToken, Task>? SnapshotDelay { get; set; }

    public ConcurrentQueue<FakeStream> Streams { get; } = new();
    public FakeStream Current => Streams.Last();

    public IReadOnlyList<Call> Calls(Route route) => _calls.Where(c => c.Route == route).ToList();

    public void Publish(long number, params string[] entries) => Publish(Epoch, number, entries);

    public void Publish(Guid epoch, long number, params string[] entries)
    {
        Epoch = epoch;
        Number = number;
        Body = Snapshots.BodyIn(epoch, number, entries);
    }

    public void Announce() => Current.Revision(Epoch, Number);

    public HttpMessageHandler Handler() => new Forward(this);

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var route = path.EndsWith("/token", StringComparison.Ordinal) ? Route.Token
            : path.EndsWith("/v1/runtime/changes", StringComparison.Ordinal) ? Route.Stream : Route.Snapshot;
        var form = route == Route.Token ? await request.Content!.ReadAsStringAsync(ct) : null;
        var call = new Call(route, time.GetUtcNow(), request.Headers.Authorization?.Parameter,
            request.Headers.TryGetValues("If-None-Match", out var v) ? v.Single() : null, form, request.RequestUri);
        _calls.Enqueue(call);

        switch (route)
        {
            case Route.Token:
                if (HoldToken is { } hold && await hold(call, ct) is { } held) return held;
                if (ValidSecret is { } valid && call.Field("client_secret") != valid)
                    return Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
                return OnToken?.Invoke() ?? Json(HttpStatusCode.OK,
                    $$"""{"access_token":"{{TokenPrefix}}{{Interlocked.Increment(ref _tokens)}}","expires_in":{{ExpiresIn}},"token_type":"Bearer"}""");
            case Route.Snapshot:
                if (SnapshotDelay is { } delay) await delay(ct);
                if (OnSnapshot?.Invoke(call) is { } scripted) return scripted;
                var etag = new SnapshotRevision(Epoch, Number).ETag;
                return call.IfNoneMatch == etag ? new HttpResponseMessage(HttpStatusCode.NotModified) : Json(HttpStatusCode.OK, Body);
            default:
                if (OnStream?.Invoke(call) is { } refused) return refused;
                var stream = new FakeStream();
                if (AutoHello) stream.Revision(Epoch, Number);
                Streams.Enqueue(stream);
                var content = new StreamContent(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status);
        if (retryAfter is { } wait) response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
        return response;
    }

    private sealed class Forward(FakeServer server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            server.HandleAsync(request, cancellationToken);
    }
}

/// <summary>A change stream the test writes to.</summary>
internal sealed class FakeStream : Stream
{
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
    private byte[] _rest = [];
    private volatile bool _waiting;
    private volatile bool _ended;
    public bool Disposed { get; private set; }

    /// <summary>True when everything sent was read and processed: the client waits for more, or it has closed the stream.</summary>
    public bool Drained => Disposed || (_waiting && !_ended && _chunks.Reader.Count == 0);

    public void Send(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
    public void Revision(Guid epoch, long number) => Send($"id: {epoch}.{number}\nevent: revision\ndata: {{\"epoch\":\"{epoch}\",\"number\":{number}}}\n\n");
    public void Heartbeat() => Send(": heartbeat\n\n");
    public void End()
    {
        _ended = true;
        _chunks.Writer.TryComplete();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_rest.Length == 0)
        {
            _waiting = true;
            bool more;
            try { more = await _chunks.Reader.WaitToReadAsync(cancellationToken); }
            finally { _waiting = false; }
            if (!more || !_chunks.Reader.TryRead(out var next)) return 0;
            _rest = next;
        }
        var count = Math.Min(buffer.Length, _rest.Length);
        _rest.AsMemory(0, count).CopyTo(buffer);
        _rest = _rest[count..];
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A configuration source that a test changes while the host runs.</summary>
internal sealed class ReloadableSource : ConfigurationProvider, IConfigurationSource
{
    private int _secretReads;

    /// <summary>While set, reading a client secret throws this message.</summary>
    public volatile string? Failure;

    /// <summary>Runs inside a client secret lookup, after the value was taken.</summary>
    public volatile Action? DuringSecretRead;

    /// <summary>How often a client secret was looked up.</summary>
    public int SecretReads => Volatile.Read(ref _secretReads);

    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public override bool TryGet(string key, out string? value)
    {
        if (!key.EndsWith(":ClientSecret", StringComparison.OrdinalIgnoreCase)) return base.TryGet(key, out value);
        Interlocked.Increment(ref _secretReads);
        if (Failure is { } message) throw new InvalidOperationException(message);
        var found = base.TryGet(key, out value);
        DuringSecretRead?.Invoke();
        return found;
    }

    /// <summary>Sets a value without a reload signal.</summary>
    public void Put(string key, string? value) => Data = new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase) { [key] = value };

    public void Change(string key, string? value)
    {
        Put(key, value);
        Raise();
    }

    public void Remove(string key)
    {
        var data = new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase);
        data.Remove(key);
        Data = data;
        Raise();
    }

    public void Raise() => OnReload();
}

internal sealed class CaptureLogs : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);
    public void Dispose() { }

    public IReadOnlyList<string> Client(LogLevel level) =>
        Entries.Where(e => e.Category == "ConfigurationService.Client" && e.Level == level).Select(e => e.Message).ToList();

    private sealed class Capture(CaptureLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var parts = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
            owner.Entries.Enqueue((category, logLevel, formatter(state, exception) + " [" + parts + "]", exception));
        }
    }
}

/// <summary>One host with the client wired to a fake server and a fake clock.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public const string Secret = "sentinel-client-secret-7f3a";

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero));
    public FakeServer Server { get; }
    public CaptureLogs Logs { get; } = new();
    public HostApplicationBuilder Builder { get; }
    private IHost? _host;
    public IHost Host => _host ?? throw new InvalidOperationException("Not started.");
    public IConfigurationServicePairs Pairs => Host.Services.GetRequiredService<IConfigurationServicePairs>();

    public Harness(string tokenPrefix = "token-")
    {
        Server = new FakeServer(Time) { TokenPrefix = tokenPrefix };
        Builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        Builder.Logging.SetMinimumLevel(LogLevel.Trace);
        Builder.Logging.AddProvider(Logs);
    }

    public Action<ConfigurationServiceClientOptions> Configure(FakeServer? server = null, string clientId = "billing-acme", string secret = Secret) => o =>
    {
        o.ApiBaseUrl = new Uri("https://config.test");
        o.Authority = new Uri("https://idp.test/realms/r");
        o.ClientId = clientId;
        o.ClientSecret = secret;
        o.Scope = "configuration-api";
        o.HandlerFactory = (server ?? Server).Handler;
        o.TimeProvider = Time;
    };

    /// <summary>Only the test hooks: every option comes from configuration.</summary>
    public Action<ConfigurationServiceClientOptions> Hooks(FakeServer? server = null) => o =>
    {
        o.HandlerFactory = (server ?? Server).Handler;
        o.TimeProvider = Time;
    };

    /// <summary>Adds a reloadable source with the options of one pair, secret included.</summary>
    public ReloadableSource Source(string section = "ConfigurationService", string? secret = Secret, ReloadableSource? source = null)
    {
        var isNew = source is null;
        source ??= new ReloadableSource();
        source.Put($"{section}:ApiBaseUrl", "https://config.test");
        source.Put($"{section}:Authority", "https://idp.test/realms/r");
        source.Put($"{section}:ClientId", "billing-acme");
        source.Put($"{section}:Scope", "configuration-api");
        source.Put($"{section}:RevokedRetryInterval", "01:00:00");   // so that only a secret change can end a revocation quickly
        source.Put($"{section}:ClientSecret", secret);
        if (isNew) ((IConfigurationBuilder)Builder.Configuration).Add(source);
        return source;
    }

    public Harness Add(Action<ConfigurationServiceClientOptions>? more = null)
    {
        Builder.AddConfigurationService(configure: o => { Configure()(o); more?.Invoke(o); });
        return this;
    }

    public async Task<Harness> StartAsync()
    {
        _host ??= Builder.Build();
        await _host.StartAsync();
        return this;
    }

    public IHost Build() => _host ??= Builder.Build();

    /// <summary>Adds the host pair, starts and waits for the change stream's hello.</summary>
    public static async Task<Harness> RunningAsync(Action<Harness>? prepare = null, Action<ConfigurationServiceClientOptions>? options = null)
    {
        var h = new Harness();
        prepare?.Invoke(h);
        h.Add(options);
        await h.StartAsync();
        await Wait.For(() => h.Status().SseConnected, "the change stream hello");
        await h.IdleAsync();
        return h;
    }

    public ConfigurationServicePairStatus Status(string pair = "") => Pairs.GetStatus(pair);
    public PairRuntime Runtime(string pair = "") => Host.Services.GetRequiredService<PairRegistry>().Runtime(pair);
    public IConfiguration Configuration => Host.Services.GetRequiredService<IConfiguration>();
    public string? Value(string key) => Configuration[key];

    /// <summary>True when the pair's loop and its change stream both wait, and the stream has nothing left to read.</summary>
    public bool IsQuiet(string pair = "") => Runtime(pair) is { IsIdle: true, IsStreamIdle: true } && StreamDrained;

    private bool StreamDrained => Server.Streams.LastOrDefault()?.Drained ?? true;

    /// <summary>Waits in real time until the client has nothing left to do.</summary>
    public Task IdleAsync(string pair = "") => Wait.For(() => IsQuiet(pair), "an idle client");

    public async Task<HealthReportEntry> HealthAsync(string name = "configuration-service") =>
        (await Host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Entries[name];

    /// <summary>Moves the fake clock in small steps until the condition holds.</summary>
    public async Task AdvanceUntil(Func<bool> condition, TimeSpan limit, string what = "the condition", int stepMs = 100)
    {
        for (var passed = TimeSpan.Zero; ; passed += TimeSpan.FromMilliseconds(stepMs))
        {
            if (await Wait.Briefly(condition)) return;
            if (passed >= limit) Assert.Fail($"{what} did not happen within {limit} of fake time");
            Time.Advance(TimeSpan.FromMilliseconds(stepMs));
        }
    }

    /// <summary>Moves the fake clock by the whole span in small steps, letting the client work in between.</summary>
    public async Task Pass(TimeSpan span, int stepMs = 100)
    {
        for (var passed = TimeSpan.Zero; passed < span; passed += TimeSpan.FromMilliseconds(stepMs))
        {
            await Task.Delay(1);
            await Settle();
            Time.Advance(TimeSpan.FromMilliseconds(stepMs));
        }
        await Task.Delay(1);
        await Settle();
    }

    /// <summary>Gives a busy client loop or change stream (up to two seconds) to finish its work, so a loaded machine does not outrun it with fake time.</summary>
    public async Task Settle()
    {
        if (_host is null) return;
        var registry = _host.Services.GetRequiredService<PairRegistry>();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while ((registry.Runtimes.Any(r => r.IsBusy) || !StreamDrained) && waited.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(2);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is null) return;
        await _host.StopAsync();
        _host.Dispose();
    }
}

internal static class Wait
{
    public static async Task<bool> Briefly(Func<bool> condition)
    {
        if (condition()) return true;
        await Task.Delay(2);
        return condition();
    }

    /// <summary>Waits in real time (no fake time passes).</summary>
    public static async Task For(Func<bool> condition, string what = "the condition")
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) Assert.Fail($"{what} did not happen");
            await Task.Delay(2);
        }
    }
}
