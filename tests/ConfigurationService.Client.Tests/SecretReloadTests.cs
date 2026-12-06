using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static ConfigurationService.Client.Tests.Snapshots;

namespace ConfigurationService.Client.Tests;

/// <summary>ADR-0004, amendment on client secret reload: the running client follows the secret in the host configuration.</summary>
public sealed class SecretReloadTests
{
    private const string Key = "ConfigurationService:ClientSecret";
    private const string New = "sentinel-rotated-secret-19ac";
    private const string Wrong = "sentinel-wrong-secret-55e0";

    private static async Task<(Harness Harness, ReloadableSource Source)> RunningAsync(Action<Harness, ReloadableSource>? prepare = null)
    {
        var h = new Harness();
        var source = h.Source();
        h.Server.ValidSecret = Harness.Secret;
        prepare?.Invoke(h, source);
        h.Builder.AddConfigurationService(configure: h.Hooks());
        await h.StartAsync();
        await Wait.For(() => h.Status().SseConnected, "the change stream hello");
        await h.IdleAsync();
        return (h, source);
    }

    private static int Tokens(Harness h) => h.Server.Calls(Route.Token).Count;
    private static int Reads(Harness h) => h.Server.Calls(Route.Snapshot).Count;
    private static string? LastSecret(Harness h) => h.Server.Calls(Route.Token)[^1].Field("client_secret");

    private static IReadOnlyList<string> About(Harness h, LogLevel level, string text) => h.Logs.Client(level).Where(m => m.Contains(text)).ToList();

    /// <summary>Lets the pending check of a reload signal run, and the client finish what follows from it.</summary>
    private static Task CheckAsync(Harness h) => h.Pass(TimeSpan.FromSeconds(2.2));

    /// <summary>Makes the next read ask for a new token: the API refuses the cached one once.</summary>
    private static void RefuseNextRead(Harness h)
    {
        var once = 1;
        h.Server.OnSnapshot = _ => Interlocked.Exchange(ref once, 0) == 1 ? FakeServer.Status(HttpStatusCode.Unauthorized) : null;
        h.Server.Current.Send("event: revision\ndata: ?\n\n");
    }

    private static async Task RenewTokenAsync(Harness h)
    {
        var tokens = Tokens(h);
        RefuseNextRead(h);
        await Wait.For(() => Tokens(h) > tokens, "a new token request");
        await h.IdleAsync();
    }

    [Fact]
    public async Task A_changed_secret_is_used_after_two_seconds_by_a_new_token_and_an_immediate_read()
    {
        var triggers = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == "ConfigurationService.Client" && i.Name == "configuration_client.refreshes") l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => triggers.Enqueue(string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))));
        listener.Start();

        var (h, source) = await RunningAsync();
        await using var _ = h;
        var (tokens, reads) = (Tokens(h), Reads(h));

        h.Server.ValidSecret = New;
        source.Change(Key, New);
        await h.Pass(TimeSpan.FromSeconds(1.9));
        Assert.Equal((tokens, reads), (Tokens(h), Reads(h)));   // still the window of the first signal

        h.Time.Advance(TimeSpan.FromSeconds(0.1));
        await Wait.For(() => Reads(h) == reads + 1, "the read with the new secret");
        await h.IdleAsync();
        Assert.Equal(tokens + 1, Tokens(h));
        Assert.Equal(New, LastSecret(h));
        var read = h.Server.Calls(Route.Snapshot)[^1];
        Assert.Equal(("token-2", $"W/\"{Epoch}.1\""), (read.Bearer, read.IfNoneMatch));   // the cached token was dropped
        Assert.Single(About(h, LogLevel.Information, "client secret changed"));
        Assert.Single(About(h, LogLevel.Information, "client secret changed (generation 2); requesting a new token"));
        Assert.Single(triggers, t => t.Contains("trigger=secret_changed,outcome=not_modified"));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        Assert.Empty(h.Logs.Client(LogLevel.Warning));
        Assert.Empty(h.Logs.Client(LogLevel.Error));

        // an older value that returns is a new generation
        h.Server.ValidSecret = Harness.Secret;
        source.Change(Key, Harness.Secret);
        await CheckAsync(h);
        Assert.Single(About(h, LogLevel.Information, "client secret changed (generation 3)"));
        Assert.Equal((tokens + 2, Harness.Secret), (Tokens(h), LastSecret(h)));
    }

    [Fact]
    public async Task The_same_value_again_does_nothing()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var (tokens, reads, checks) = (Tokens(h), Reads(h), source.SecretReads);
        source.Change(Key, Harness.Secret);
        await h.Pass(TimeSpan.FromSeconds(10));
        Assert.Equal(checks + 1, source.SecretReads);   // it was looked at
        Assert.Equal((tokens, reads), (Tokens(h), Reads(h)));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Information), m => m.Contains("secret"));
        Assert.Empty(h.Logs.Client(LogLevel.Warning));
    }

    [Fact]
    public async Task A_missing_or_empty_secret_keeps_the_old_one_and_warns_once()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var tokens = Tokens(h);
        foreach (var change in new Action[] { () => source.Change(Key, ""), () => source.Change(Key, "   "), () => source.Remove(Key), source.Raise })
        {
            change();
            await CheckAsync(h);
        }
        Assert.Equal(tokens, Tokens(h));
        var warning = Assert.Single(h.Logs.Client(LogLevel.Warning));
        Assert.Contains($"pair '(host)': client secret is missing or empty in configuration (key {Key}); the previous secret stays in use", warning);

        await RenewTokenAsync(h);
        Assert.Equal(Harness.Secret, LastSecret(h));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);

        h.Server.ValidSecret = New;
        source.Change(Key, New);
        await CheckAsync(h);
        Assert.Equal(New, LastSecret(h));
        Assert.Single(About(h, LogLevel.Information, "generation 2"));

        // after a value was seen again, the next gap is reported again
        source.Remove(Key);
        await CheckAsync(h);
        Assert.Equal(2, About(h, LogLevel.Warning, "missing or empty").Count);
    }

    [Fact]
    public async Task Ten_signals_within_two_seconds_make_one_check_and_one_token_request()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        h.Server.ValidSecret = New;
        var (tokens, checks) = (Tokens(h), source.SecretReads);
        for (var i = 0; i < 10; i++)
        {
            source.Change(Key, New);
            await h.Pass(TimeSpan.FromSeconds(0.1));
        }
        Assert.Equal((checks, tokens), (source.SecretReads, Tokens(h)));
        await h.Pass(TimeSpan.FromSeconds(1.1));
        Assert.Equal((checks + 1, tokens + 1), (source.SecretReads, Tokens(h)));
        await h.Pass(TimeSpan.FromSeconds(10));
        Assert.Equal((checks + 1, tokens + 1), (source.SecretReads, Tokens(h)));
    }

    [Theory]
    [InlineData(true)]    // the token endpoint refuses the old secret
    [InlineData(false)]   // the API refuses with 403
    public async Task A_corrected_secret_ends_a_revocation_at_once(bool tokenRefused)
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        if (tokenRefused)
        {
            h.Server.ValidSecret = New;   // rotated at the identity provider
            RefuseNextRead(h);
        }
        else
        {
            h.Server.ValidSecret = null;
            h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.Forbidden);
            h.Server.Current.Send("event: revision\ndata: ?\n\n");
        }
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Revoked);
        await h.IdleAsync();
        Assert.Equal(tokenRefused ? ConfigurationServiceErrorKind.TokenRefused : ConfigurationServiceErrorKind.AccessDenied, h.Status().LastError);

        h.Server.OnSnapshot = null;
        var (tokens, reads, streams, since) = (Tokens(h), Reads(h), h.Server.Calls(Route.Stream).Count, h.Time.GetUtcNow());
        source.Change(Key, New);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Healthy, "the recovery");
        Assert.Equal(TimeSpan.FromSeconds(2), h.Time.GetUtcNow() - since);   // long before the retry interval of an hour
        await Wait.For(() => h.Status().SseConnected, "the new change stream");
        await h.IdleAsync();
        Assert.Equal(tokens + 1, Tokens(h));
        Assert.Equal(New, LastSecret(h));
        Assert.Equal($"W/\"{Epoch}.1\"", h.Server.Calls(Route.Snapshot)[reads].IfNoneMatch);
        Assert.Equal(streams + 1, h.Server.Calls(Route.Stream).Count);
        Assert.Single(About(h, LogLevel.Information, "access restored"));
        Assert.Single(h.Logs.Client(LogLevel.Error));
    }

    [Fact]
    public async Task A_refusal_of_a_secret_that_was_replaced_meanwhile_does_not_revoke()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.HoldToken = (call, ct) => call.Field("client_secret") == Harness.Secret ? release.Task.WaitAsync(ct) : Task.FromResult<HttpResponseMessage?>(null);
        var tokens = Tokens(h);
        RefuseNextRead(h);
        await Wait.For(() => Tokens(h) == tokens + 1, "the held token request");

        h.Server.ValidSecret = New;
        source.Change(Key, New);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Single(About(h, LogLevel.Information, "generation 2"));
        release.SetResult(FakeServer.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}"""));

        await Wait.For(() => Tokens(h) == tokens + 2, "the token request with the new secret");
        await h.IdleAsync();
        Assert.Equal(New, LastSecret(h));
        Assert.Equal((ConfigurationServicePairState.Healthy, ConfigurationServiceErrorKind.None), (h.Status().State, h.Status().LastError));
        Assert.Empty(h.Logs.Client(LogLevel.Error));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Information), m => m.Contains("access restored"));
    }

    [Fact]
    public async Task A_late_token_of_a_replaced_secret_serves_its_request_but_is_not_kept()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        h.Server.ValidSecret = null;
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.HoldToken = (call, ct) => call.Field("client_secret") == Harness.Secret ? release.Task.WaitAsync(ct) : Task.FromResult<HttpResponseMessage?>(null);
        var (tokens, reads) = (Tokens(h), Reads(h));
        RefuseNextRead(h);
        await Wait.For(() => Tokens(h) == tokens + 1, "the held token request");

        source.Change(Key, New);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        release.SetResult(null);   // the old secret still gets its token

        await Wait.For(() => Tokens(h) == tokens + 2, "the token request with the new secret");
        await h.IdleAsync();
        Assert.Equal(New, LastSecret(h));
        // the refused read, its retry with the late token, then the read after the change with a token of the new secret
        Assert.Equal(["token-1", "token-2", "token-3"], h.Server.Calls(Route.Snapshot).Skip(reads).Select(c => c.Bearer));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    [Fact]
    public async Task A_wrong_new_secret_revokes_at_once_and_the_right_one_recovers_at_once()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var since = h.Time.GetUtcNow();
        source.Change(Key, Wrong);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Revoked);
        await h.IdleAsync();
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, h.Status().LastError);
        Assert.Equal(HealthStatus.Unhealthy, (await h.HealthAsync()).Status);
        Assert.Equal("hello", h.Value("Greeting"));
        Assert.Single(h.Logs.Client(LogLevel.Error));
        var tokens = Tokens(h);
        await h.Pass(TimeSpan.FromSeconds(5));
        Assert.Equal(tokens, Tokens(h));   // revoked: nothing more until the retry or the next change

        source.Change(Key, Harness.Secret);
        h.Time.Advance(TimeSpan.FromSeconds(2));
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Healthy, "the recovery");
        await h.IdleAsync();
        Assert.Equal(HealthStatus.Healthy, (await h.HealthAsync()).Status);
        Assert.Single(h.Logs.Client(LogLevel.Error));
        Assert.True(h.Time.GetUtcNow() - since < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_newer_secret_that_is_refused_too_logs_the_revocation_again_once()
    {
        const string WrongAgain = "sentinel-second-wrong-secret-0b7d";
        var (h, source) = await RunningAsync();
        await using var _ = h;

        async Task RetryAsync()
        {
            var tokens = Tokens(h);
            h.Time.Advance(TimeSpan.FromHours(1));
            await Wait.For(() => Tokens(h) == tokens + 1, "the slow retry");
            await h.IdleAsync();
        }

        source.Change(Key, Wrong);
        await CheckAsync(h);
        Assert.Equal(ConfigurationServicePairState.Revoked, h.Status().State);
        await RetryAsync();
        Assert.Single(h.Logs.Client(LogLevel.Error));   // the same secret is refused again: nothing new to say

        var before = Tokens(h);
        source.Change(Key, WrongAgain);
        await CheckAsync(h);
        Assert.Equal((before + 1, WrongAgain), (Tokens(h), LastSecret(h)));
        Assert.Equal(ConfigurationServicePairState.Revoked, h.Status().State);
        var errors = h.Logs.Client(LogLevel.Error);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Contains("access refused (TokenRefused", e));
        await RetryAsync();
        await RetryAsync();
        Assert.Equal(2, h.Logs.Client(LogLevel.Error).Count);
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains(Wrong) || e.Message.Contains(WrongAgain));
    }

    [Fact]
    public async Task A_server_that_asked_to_wait_is_still_given_the_time()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var once = 1;
        h.Server.OnSnapshot = _ => Interlocked.Exchange(ref once, 0) == 1 ? FakeServer.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(30)) : null;
        h.Server.Current.Send("event: revision\ndata: ?\n\n");
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        await h.IdleAsync();
        var (tokens, reads) = (Tokens(h), Reads(h));
        h.Server.ValidSecret = New;
        source.Change(Key, New);
        await h.Pass(TimeSpan.FromSeconds(28), stepMs: 500);
        Assert.Equal((tokens, reads), (Tokens(h), Reads(h)));
        await h.AdvanceUntil(() => h.Status().State == ConfigurationServicePairState.Healthy, TimeSpan.FromSeconds(4));
        Assert.Equal(New, LastSecret(h));
    }

    [Fact]
    public async Task Other_options_are_ignored_with_one_warning_for_each_key()
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var tokens = Tokens(h);
        source.Change("ConfigurationService:ClientId", "other-client-id-8841");
        source.Change("ConfigurationService:ApiBaseUrl", "https://elsewhere-8841.test");
        await CheckAsync(h);
        source.Change("ConfigurationService:ApiBaseUrl", "not an address 8841");   // invalid values raise no error
        await CheckAsync(h);

        var warnings = h.Logs.Client(LogLevel.Warning);
        Assert.Equal(2, warnings.Count);
        Assert.Single(warnings, w => w.Contains("configuration key ConfigurationService:ClientId changed"));
        Assert.Single(warnings, w => w.Contains("configuration key ConfigurationService:ApiBaseUrl changed"));
        Assert.All(warnings, w => Assert.Contains("applies after a restart", w));
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains("8841"));
        Assert.Empty(h.Logs.Client(LogLevel.Error));
        Assert.Equal(tokens, Tokens(h));

        await RenewTokenAsync(h);
        var token = h.Server.Calls(Route.Token)[^1];
        Assert.Equal(("billing-acme", "idp.test"), (token.Field("client_id"), token.Address.Host));
        Assert.Equal("config.test", h.Server.Calls(Route.Snapshot)[^1].Address.Host);
    }

    [Theory]
    [InlineData(true)]    // the delegate replaces the secret of the configuration
    [InlineData(false)]   // the configuration has none
    public async Task A_secret_set_in_code_is_not_reloaded(bool sectionHasOne)
    {
        var h = new Harness();
        var source = h.Source(secret: sectionHasOne ? "sentinel-from-configuration" : null);
        h.Builder.AddConfigurationService(configure: o => { h.Hooks()(o); o.ClientSecret = Harness.Secret; });
        await using var _ = h;
        await h.StartAsync();
        await Wait.For(() => h.Status().SseConnected);
        await h.IdleAsync();
        var (tokens, checks) = (Tokens(h), source.SecretReads);

        source.Change(Key, New);
        source.Change("ConfigurationService:ClientId", "other");
        await h.Pass(TimeSpan.FromSeconds(5));
        source.Remove(Key);
        await h.Pass(TimeSpan.FromSeconds(5));

        Assert.Equal((tokens, checks), (Tokens(h), source.SecretReads));
        Assert.Empty(h.Logs.Client(LogLevel.Warning));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Information), m => m.Contains("secret"));
        await RenewTokenAsync(h);
        Assert.Equal(Harness.Secret, LastSecret(h));
    }

    [Fact]
    public async Task A_change_between_registration_and_start_is_not_lost()
    {
        var h = new Harness();
        var source = h.Source();
        h.Builder.AddConfigurationService(configure: h.Hooks());
        await using var _ = h;
        source.Put(Key, New);   // without a signal: nobody listens yet
        h.Server.ValidSecret = New;
        await h.StartAsync();
        await Wait.For(() => Tokens(h) == 2 && h.Status().SseConnected, "the token with the new secret");
        await h.IdleAsync();
        Assert.Equal(New, LastSecret(h));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    [Fact]
    public async Task Changing_the_secret_of_one_pair_leaves_the_other_alone()
    {
        var h = new Harness();
        var other = new FakeServer(h.Time) { TokenPrefix = "other-", ValidSecret = Harness.Secret };
        h.Server.ValidSecret = Harness.Secret;
        var source = h.Source("A");
        h.Source("B", source: source);
        h.Builder.AddConfigurationServicePair("a", "A", h.Hooks());
        h.Builder.AddConfigurationServicePair("b", "B", h.Hooks(other));
        await using var _ = h;
        await h.StartAsync();
        await Wait.For(() => h.Status("a").SseConnected && h.Status("b").SseConnected && h.IsQuiet("a") && h.IsQuiet("b"));
        var before = h.Status("b");
        var (tokens, reads) = (other.Calls(Route.Token).Count, other.Calls(Route.Snapshot).Count);
        var bearer = other.Calls(Route.Snapshot)[^1].Bearer;

        source.Change("A:ClientSecret", Wrong);
        await CheckAsync(h);
        Assert.Equal(ConfigurationServicePairState.Revoked, h.Status("a").State);
        Assert.Equal(Wrong, LastSecret(h));
        source.Change("A:ClientSecret", New);
        h.Server.ValidSecret = New;
        await CheckAsync(h);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status("a").State);

        Assert.Equal((tokens, reads), (other.Calls(Route.Token).Count, other.Calls(Route.Snapshot).Count));
        Assert.Equal((ConfigurationServicePairState.Healthy, before.LastSuccessUtc, true), (h.Status("b").State, h.Status("b").LastSuccessUtc, h.Status("b").SseConnected));
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains("pair 'b': client secret"));

        // b still holds its token
        other.Publish(2, Text("Greeting", "for-b"));
        other.Announce();
        await Wait.For(() => h.Pairs.GetConfiguration("b")["Greeting"] == "for-b");
        Assert.Equal((tokens, bearer), (other.Calls(Route.Token).Count, other.Calls(Route.Snapshot)[^1].Bearer));
    }

    [Fact]
    public async Task The_host_pairs_own_settings_never_count_as_a_secret()
    {
        const string Stored = "stored-in-the-service";
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var tokens = Tokens(h);

        // a stored setting with the path of the pair's own secret, applied by the pair's own provider (which signals a reload)
        h.Server.Publish(2, Text("ConfigurationService.ClientSecret", Stored));
        h.Server.Announce();
        await Wait.For(() => h.Value(Key) == Stored);
        await h.IdleAsync();
        await CheckAsync(h);
        source.Raise();
        await CheckAsync(h);
        Assert.Equal(tokens, Tokens(h));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Information), m => m.Contains("secret"));
        Assert.Empty(h.Logs.Client(LogLevel.Warning));

        // without the key in the source the stored value is still not used
        source.Remove(Key);
        await CheckAsync(h);
        Assert.Single(About(h, LogLevel.Warning, "missing or empty"));
        await RenewTokenAsync(h);
        Assert.Equal(Harness.Secret, LastSecret(h));

        h.Server.ValidSecret = New;
        source.Change(Key, New);
        await CheckAsync(h);
        Assert.Equal(New, LastSecret(h));
        Assert.DoesNotContain(h.Server.Calls(Route.Token), c => c.Field("client_secret") == Stored);
    }

    [Fact]
    public void A_pair_provider_inside_a_chained_configuration_is_skipped_too()
    {
        var pair = new PairConfigurationProvider(p => p.Replace(new Dictionary<string, string> { [Key] = "stored", ["Only:Stored"] = "stored" }));
        var inner = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Inner"] = "chained" }).Add(pair).Build();
        var root = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "real", ["Inner"] = "outer" })
            .AddConfiguration(inner).Build();
        Assert.Equal("stored", root[Key]);   // what .NET itself would give
        Assert.Equal("real", OptionsOrigin.Read(root, Key));
        Assert.Equal("chained", OptionsOrigin.Read(root, "Inner"));
        Assert.Null(OptionsOrigin.Read(root, "Only:Stored"));
    }

    [Theory]
    [InlineData(true)]    // the host stops
    [InlineData(false)]   // the pair is disposed
    public async Task After_the_end_of_a_pair_reload_signals_do_nothing(bool stop)
    {
        var (h, source) = await RunningAsync();
        await using var _ = h;
        source.Change(Key, New);   // a check is scheduled
        if (stop) await h.Host.StopAsync();
        else h.Runtime().Dispose();
        var (tokens, reads, checks) = (Tokens(h), Reads(h), source.SecretReads);

        h.Time.Advance(TimeSpan.FromSeconds(5));
        source.Change(Key, Wrong);
        h.Time.Advance(TimeSpan.FromSeconds(5));
        source.Raise();
        h.Time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.Equal((tokens, reads, checks), (Tokens(h), Reads(h), source.SecretReads));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Information), m => m.Contains("secret"));
        Assert.Empty(h.Logs.Client(LogLevel.Error));
    }

    [Fact]
    public async Task A_provider_that_throws_keeps_the_old_secret_and_warns_without_its_message()
    {
        const string ProviderMessage = "provider-message-with-content-6d2f";
        var (h, source) = await RunningAsync();
        await using var _ = h;
        var tokens = Tokens(h);
        source.Failure = ProviderMessage;
        source.Change(Key, New);
        await CheckAsync(h);
        source.Raise();
        await CheckAsync(h);

        var warning = Assert.Single(h.Logs.Client(LogLevel.Warning));
        Assert.Contains("configuration could not be read (InvalidOperationException); the previous client secret stays in use", warning);
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains(ProviderMessage) || e.Exception is not null);
        Assert.Equal(tokens, Tokens(h));
        await RenewTokenAsync(h);
        Assert.Equal(Harness.Secret, LastSecret(h));

        source.Failure = null;
        h.Server.ValidSecret = New;
        source.Raise();
        await CheckAsync(h);
        Assert.Equal(New, LastSecret(h));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    /// <summary>A watcher on its own, with a source, a clock and a log that the test controls.</summary>
    private sealed class Watched : IDisposable
    {
        private readonly ILoggerFactory _factory;

        public Watched(ILogger? logger = null, Action<string>? secretRead = null, TimeProvider? time = null)
        {
            Source.Put(Key, Harness.Secret);
            var root = new ConfigurationBuilder().Add(Source).Build();
            _factory = LoggerFactory.Create(b => b.AddProvider(Logs));
            var log = new PairLog("", Time);
            log.Attach(logger ?? _factory.CreateLogger(PairLog.Category));
            Watcher = new SecretWatcher(OptionsOrigin.Capture(root, "ConfigurationService"), secretRead ?? Values.Enqueue, log, time ?? Time);
            Values.Clear();   // the check at construction
        }

        public ReloadableSource Source { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public CaptureLogs Logs { get; } = new();
        public ConcurrentQueue<string> Values { get; } = new();
        public SecretWatcher Watcher { get; }

        public void Delay() => Time.Advance(SecretWatcher.SecretCheckDelay);

        /// <summary>Starts a due check on another thread and holds it inside its read until the returned gate is set.</summary>
        public async Task<(Task Check, ManualResetEventSlim Release)> HoldCheckAsync()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new ManualResetEventSlim();
            Source.DuringSecretRead = () =>
            {
                Source.DuringSecretRead = null;
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            var check = Task.Factory.StartNew(Delay, TaskCreationOptions.LongRunning);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return (check, release);
        }

        public void Dispose()
        {
            Watcher.Dispose();
            _factory.Dispose();
        }
    }

    [Fact]
    public async Task A_signal_during_a_running_check_is_not_blocked_and_leads_to_another_check()
    {
        using var w = new Watched();
        w.Source.Change(Key, New);
        var (check, release) = await w.HoldCheckAsync();

        // the reload thread is not held up by the running check
        await Task.Run(() => w.Source.Change(Key, Wrong)).WaitAsync(TimeSpan.FromSeconds(5));
        release.Set();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([New], w.Values);   // what the running check had read

        w.Delay();
        Assert.Equal([New, Wrong], w.Values);
        Assert.Empty(w.Logs.Entries);
    }

    [Fact]
    public async Task Disposal_waits_for_a_running_check_and_nothing_happens_afterwards()
    {
        using var w = new Watched();
        w.Source.Change(Key, New);
        var (check, release) = await w.HoldCheckAsync();

        var disposal = Task.Factory.StartNew(w.Watcher.Dispose, TaskCreationOptions.LongRunning);
        await Task.Delay(100);
        Assert.False(disposal.IsCompleted);   // a swap can therefore not follow a finished stop or disposal
        release.Set();
        await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        var (values, lines) = (w.Values.Count, w.Logs.Entries.Count);

        w.Source.Remove(Key);
        w.Delay();
        w.Source.Change(Key, Wrong);
        w.Delay();
        Assert.Equal((values, lines), (w.Values.Count, w.Logs.Entries.Count));
    }

    [Theory]
    [InlineData(New)]     // a new secret was read
    [InlineData("")]      // the secret is missing: no warning either
    [InlineData(null)]    // the read fails: no warning either
    public void A_check_that_is_disposed_while_it_reads_swaps_and_logs_nothing(string? read)
    {
        using var w = new Watched();
        w.Source.Put("ConfigurationService:ClientId", "changed-meanwhile");
        w.Source.Change(Key, read ?? New);
        w.Source.DuringSecretRead = () =>
        {
            w.Watcher.Dispose();
            if (read is null) throw new InvalidOperationException("unreadable");
        };
        w.Delay();
        Assert.Empty(w.Values);
        Assert.Empty(w.Logs.Entries);
    }

    [Fact]
    public void A_signal_after_disposal_does_not_throw()
    {
        using var w = new Watched();
        w.Watcher.Dispose();
        w.Watcher.Signal();   // a reload callback that was already on its way
        w.Delay();
        Assert.Empty(w.Values);
    }

    [Fact]
    public void A_signal_that_loses_the_race_with_disposal_does_not_throw()
    {
        // the timer is already disposed although the watcher did not see its own disposal yet
        using var w = new Watched(time: new DisposedTimers());
        w.Watcher.Signal();
    }

    [Fact]
    public void Nothing_leaves_a_check_even_when_the_logger_fails()
    {
        var calls = 0;
        using var w = new Watched(new FailingLogger(), _ => { if (++calls > 1) throw new InvalidOperationException("swap failed"); });
        w.Source.Change(Key, New);
        w.Delay();   // the fake clock runs the timer callback here: an escaping exception would surface
        Assert.Equal(2, calls);
    }

    private sealed class FailingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("the log is broken");
    }

    /// <summary>Timers that behave like disposed ones when they are scheduled.</summary>
    private sealed class DisposedTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Disposed();

        private sealed class Disposed : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new ObjectDisposedException(nameof(ITimer));
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_host_configuration_that_cannot_be_watched_is_reported_once()
    {
        var h = new Harness();
        var section = new ConfigurationBuilder().Build().GetSection("Not.A.Root");
        var options = new ConfigurationServiceClientOptions { ApiBaseUrl = new Uri("https://config.test"), Authority = new Uri("https://idp.test/realms/r"), ClientId = "c", ClientSecret = Harness.Secret };
        h.Hooks()(options);
        using var runtime = new PairRuntime("odd", PairSettings.Create(options, "S", OptionsOrigin.Capture(section, "S")));
        using var factory = LoggerFactory.Create(b => b.AddProvider(h.Logs));
        runtime.Start(factory.CreateLogger(PairLog.Category));
        await runtime.StopAsync();
        Assert.Single(h.Logs.Client(LogLevel.Information), m => m.Contains("cannot be watched; a changed client secret applies after a restart"));
    }
}
