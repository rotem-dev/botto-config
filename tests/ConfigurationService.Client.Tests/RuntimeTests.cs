using System.Diagnostics.Metrics;
using System.Net;
using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using static ConfigurationService.Client.Tests.Snapshots;

namespace ConfigurationService.Client.Tests;

/// <summary>The running client against a scripted server and a fake clock (ADR-0004 (d) and (g)).</summary>
public sealed class RuntimeTests
{
    private static Func<int> CountReloads(IConfiguration configuration)
    {
        var count = 0;
        ChangeToken.OnChange(configuration.GetReloadToken, () => Interlocked.Increment(ref count));
        return () => Volatile.Read(ref count);
    }

    private static Task Idle(Harness h) => h.IdleAsync();

    [Fact]
    public async Task An_announced_revision_is_read_conditionally_applied_once_and_removed_keys_disappear()
    {
        await using var h = await Harness.RunningAsync(x => x.Server.Publish(1, Text("Greeting", "hello"), Text("Old", "x")));
        await Idle(h);
        var reads = h.Server.Calls(Route.Snapshot).Count;
        var reloads = CountReloads(h.Configuration);

        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Value("Greeting") == "changed");
        await Idle(h);
        Assert.Null(h.Value("Old"));
        Assert.False(h.Configuration.GetSection("Old").Exists());
        Assert.Equal(1, reloads());
        Assert.Equal($"W/\"{Epoch}.1\"", h.Server.Calls(Route.Snapshot)[reads].IfNoneMatch);
        Assert.Contains(h.Logs.Client(LogLevel.Information), m => m.Contains($"revision {Epoch}.2, 2 changed paths"));

        // same content under a new revision: the revision moves, nobody is told
        h.Server.Publish(3, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Status().Revision == $"{Epoch}.3");
        await Idle(h);
        Assert.Equal(1, reloads());

        // duplicates and older announcements need no read
        reads = h.Server.Calls(Route.Snapshot).Count;
        h.Server.Announce();
        h.Server.Current.Revision(Epoch, 1);
        h.Server.Current.Send("event: other\ndata: {}\n\n");
        h.Server.Current.Heartbeat();
        await Idle(h);   // every frame is read and handled
        Assert.Equal(reads, h.Server.Calls(Route.Snapshot).Count);
    }

    [Theory]
    [InlineData("event: revision\ndata: nonsense\n\n")]
    [InlineData("event: revision\ndata: {\"epoch\":1}\n\n")]
    [InlineData("event: revision\n\n")]
    public async Task Unreadable_event_data_causes_a_read(string frame)
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Current.Send(frame);
        await Wait.For(() => h.Value("Greeting") == "changed");
    }

    [Fact]
    public async Task Older_revisions_never_replace_newer_ones_and_a_new_epoch_is_accepted()
    {
        await using var h = await Harness.RunningAsync(x => x.Server.Publish(10, Text("Greeting", "ten")));
        await Idle(h);
        var before = h.Status();
        var reloads = CountReloads(h.Configuration);

        h.Server.Publish(9, Text("Greeting", "nine"));
        h.Server.Current.Send("event: revision\ndata: ?\n\n");
        await Wait.For(() => h.Status().LastError == ConfigurationServiceErrorKind.OlderRevision);
        await Idle(h);
        Assert.Equal(("ten", 0), (h.Value("Greeting"), reloads()));
        Assert.Equal((ConfigurationServicePairState.Healthy, before.Revision, before.LastSuccessUtc), (h.Status().State, h.Status().Revision, h.Status().LastSuccessUtc));
        var warning = Assert.Single(h.Logs.Client(LogLevel.Warning));
        Assert.Contains($"pair '(host)': the service answered with an older revision ({Epoch}.9) than the one in use ({Epoch}.10)", warning);

        // the warning is written at most once a minute
        async Task ReadOlderAgain()
        {
            var reads = h.Server.Calls(Route.Snapshot).Count;
            h.Server.Current.Send("event: revision\ndata: ?\n\n");
            await Wait.For(() => h.Server.Calls(Route.Snapshot).Count > reads);
            await Idle(h);
        }
        await ReadOlderAgain();
        Assert.Single(h.Logs.Client(LogLevel.Warning));
        for (var i = 0; i < 2; i++)
        {
            await h.Pass(TimeSpan.FromSeconds(31), stepMs: 1000);
            h.Server.Current.Heartbeat();
            await Idle(h);
        }
        await ReadOlderAgain();
        Assert.Equal(2, h.Logs.Client(LogLevel.Warning).Count);

        h.Server.Publish(OtherEpoch, 1, Text("Greeting", "restored"));
        h.Server.Announce();
        await Wait.For(() => h.Value("Greeting") == "restored");
        await Idle(h);   // the new value is visible just before the reload callbacks run
        Assert.Equal($"{OtherEpoch}.1", h.Status().Revision);
        Assert.Equal(1, reloads());
    }

    [Fact]
    public async Task An_older_revision_leaves_a_degraded_pair_degraded_and_restores_a_revoked_one()
    {
        await using var h = await Harness.RunningAsync(x => x.Server.Publish(10, Text("Greeting", "ten")));
        await Idle(h);
        h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.ServiceUnavailable);
        h.Server.Current.Send("event: revision\ndata: ?\n\n");
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        await Idle(h);
        h.Server.Publish(9, Text("Greeting", "nine"));
        h.Server.OnSnapshot = null;
        await h.AdvanceUntil(() => h.Status().LastError == ConfigurationServiceErrorKind.OlderRevision, TimeSpan.FromSeconds(6));
        await Idle(h);
        Assert.Equal((ConfigurationServicePairState.Degraded, "ten"), (h.Status().State, h.Value("Greeting")));

        h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.Forbidden);
        await h.AdvanceUntil(() => h.Status().State == ConfigurationServicePairState.Revoked, TimeSpan.FromSeconds(6));
        await Idle(h);
        h.Server.OnSnapshot = null;
        await h.AdvanceUntil(() => h.Status().State == ConfigurationServicePairState.Healthy, TimeSpan.FromSeconds(61), stepMs: 500);
        Assert.Equal((ConfigurationServiceErrorKind.OlderRevision, "ten"), (h.Status().LastError, h.Value("Greeting")));
    }

    [Fact]
    public async Task A_rejected_snapshot_keeps_the_last_good_one_reports_degraded_and_is_retried()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        var reloads = CountReloads(h.Configuration);
        h.Server.Publish(2, Text("Greeting", "changed"), Text("Broken.Key", "a"), Text("broken:key", "b"));
        h.Server.Announce();
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        await Idle(h);
        Assert.Equal(("hello", 0, ConfigurationServiceErrorKind.InvalidSnapshot), (h.Value("Greeting"), reloads(), h.Status().LastError));
        Assert.True(h.Status().SseConnected);
        Assert.Equal(HealthStatus.Degraded, (await h.HealthAsync()).Status);
        var warning = Assert.Single(h.Logs.Client(LogLevel.Warning));
        Assert.Contains("Broken.Key", warning);

        var reads = h.Server.Calls(Route.Snapshot).Count;
        await h.Pass(TimeSpan.FromSeconds(11), stepMs: 250);
        Assert.Equal(reads + 2, h.Server.Calls(Route.Snapshot).Count);   // retried every 5 s although the stream is connected
        Assert.Single(h.Logs.Client(LogLevel.Warning));                  // the same rejection is not written again within a minute

        h.Server.Publish(3, Text("Greeting", "fixed"));
        await h.AdvanceUntil(() => h.Value("Greeting") == "fixed", TimeSpan.FromSeconds(6));
        Assert.Equal((ConfigurationServicePairState.Healthy, ConfigurationServiceErrorKind.None), (h.Status().State, h.Status().LastError));
    }

    [Fact]
    public async Task A_read_behind_the_announced_revision_is_repeated_once_after_a_second()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        var reads = h.Server.Calls(Route.Snapshot).Count;
        h.Server.Current.Revision(Epoch, 5);       // the server still answers revision 1
        await Wait.For(() => h.Server.Calls(Route.Snapshot).Count == reads + 1);
        await Idle(h);
        await h.Pass(TimeSpan.FromSeconds(0.8));
        Assert.Equal(reads + 1, h.Server.Calls(Route.Snapshot).Count);
        h.Server.Publish(5, Text("Greeting", "caught-up"));
        await h.AdvanceUntil(() => h.Value("Greeting") == "caught-up", TimeSpan.FromSeconds(1));
        await h.Pass(TimeSpan.FromSeconds(20), stepMs: 500);
        Assert.Equal(reads + 2, h.Server.Calls(Route.Snapshot).Count);
    }

    [Fact]
    public async Task A_transient_failure_keeps_the_values_retries_every_five_seconds_and_recovers()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnSnapshot = _ => throw new HttpRequestException(HttpRequestError.ConnectionError);
        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        await Idle(h);
        var health = await h.HealthAsync();
        Assert.Equal(HealthStatus.Degraded, health.Status);
        Assert.Equal(["cacheAgeSeconds", "lastError", "revision", "sseConnected", "state"], health.Data.Keys.Order());
        Assert.Equal("hello", h.Value("Greeting"));

        var reads = h.Server.Calls(Route.Snapshot).Count;
        await h.Pass(TimeSpan.FromSeconds(121), stepMs: 500);
        Assert.InRange(h.Server.Calls(Route.Snapshot).Count - reads, 20, 28);   // every 5 s, plus one per reconnect of the silent stream
        Assert.InRange(h.Logs.Client(LogLevel.Warning).Count, 2, 3);         // at once, then at most once a minute
        Assert.InRange(h.Status().CacheAge!.Value.TotalSeconds, 120, 130);
        Assert.Equal("hello", h.Value("Greeting"));

        h.Server.OnSnapshot = null;
        await h.AdvanceUntil(() => h.Value("Greeting") == "changed", TimeSpan.FromSeconds(8));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        Assert.Equal(HealthStatus.Healthy, (await h.HealthAsync()).Status);
    }

    [Fact]
    public async Task Retry_after_postpones_the_next_read()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        var once = 1;
        h.Server.OnSnapshot = _ => Interlocked.Exchange(ref once, 0) == 1 ? FakeServer.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(30)) : null;
        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        await Idle(h);
        var reads = h.Server.Calls(Route.Snapshot).Count;
        h.Server.Current.Revision(Epoch, 2);       // not even an event shortens the wait
        await h.Pass(TimeSpan.FromSeconds(28), stepMs: 500);
        Assert.Equal(reads, h.Server.Calls(Route.Snapshot).Count);
        await h.AdvanceUntil(() => h.Value("Greeting") == "changed", TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task While_the_stream_is_down_the_client_polls_every_five_seconds_and_stops_after_the_next_hello()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Status(HttpStatusCode.ServiceUnavailable);
        var start = h.Time.GetUtcNow();
        var reads = h.Server.Calls(Route.Snapshot).Count;
        var streams = h.Server.Calls(Route.Stream).Count;
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        await h.Pass(TimeSpan.FromSeconds(61));

        var polls = h.Server.Calls(Route.Snapshot).Skip(reads).ToList();
        Assert.InRange(polls.Count, 11, 12);
        Assert.InRange((polls[0].At - start).TotalSeconds, 5, 6);
        Assert.All(polls.Zip(polls.Skip(1), (a, b) => (b.At - a.At).TotalSeconds), gap => Assert.InRange(gap, 5, 5.6));
        Assert.All(polls, p => Assert.Equal($"W/\"{Epoch}.1\"", p.IfNoneMatch));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);   // polling works
        Assert.InRange(h.Status().CacheAge!.Value.TotalSeconds, 0, 6);          // 304 counts as a success

        var attempts = h.Server.Calls(Route.Stream).Skip(streams).ToList();
        Assert.InRange((attempts[0].At - start).TotalSeconds, 1, 1.6);          // first reconnect after one second
        Assert.All(attempts.Zip(attempts.Skip(1), (a, b) => (b.At - a.At).TotalSeconds), gap => Assert.InRange(gap, 1, 5.6));

        h.Server.Publish(2, Text("Greeting", "while-down"));
        await h.AdvanceUntil(() => h.Value("Greeting") == "while-down", TimeSpan.FromSeconds(6));

        h.Server.OnStream = null;
        await h.AdvanceUntil(() => h.Status().SseConnected, TimeSpan.FromSeconds(6));
        await Idle(h);
        reads = h.Server.Calls(Route.Snapshot).Count;
        await h.Pass(TimeSpan.FromSeconds(30), stepMs: 500);
        Assert.Equal(reads, h.Server.Calls(Route.Snapshot).Count);
    }

    [Fact]
    public async Task Every_reconnect_reads_the_snapshot_even_without_a_hello()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.AutoHello = false;
        h.Server.Publish(2, Text("Greeting", "missed"));
        h.Server.Current.End();
        await h.AdvanceUntil(() => h.Server.Streams.Count == 2, TimeSpan.FromSeconds(2));
        await Wait.For(() => h.Value("Greeting") == "missed");
        Assert.False(h.Status().SseConnected);   // connected means a hello arrived
    }

    [Fact]
    public async Task Heartbeats_keep_the_stream_alive_and_silence_ends_it_after_45_seconds()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        for (var i = 0; i < 6; i++)
        {
            await h.Pass(TimeSpan.FromSeconds(15), stepMs: 1000);
            h.Server.Current.Heartbeat();
            await Idle(h);
        }
        Assert.Single(h.Server.Streams);

        var silentSince = h.Time.GetUtcNow();
        await h.Pass(TimeSpan.FromSeconds(44), stepMs: 1000);
        Assert.Single(h.Server.Streams);
        await h.AdvanceUntil(() => h.Server.Streams.Count == 2, TimeSpan.FromSeconds(5));
        Assert.InRange((h.Time.GetUtcNow() - silentSince).TotalSeconds, 45, 48);
        Assert.True(h.Server.Streams.First().Disposed);
    }

    [Fact]
    public async Task A_definite_refusal_revokes_stops_updates_and_recovers_on_the_slow_retry()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        var reloads = CountReloads(h.Configuration);
        h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.Forbidden);
        h.Server.OnStream = _ => FakeServer.Status(HttpStatusCode.Forbidden);
        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Revoked);
        await Idle(h);

        var status = h.Status();
        Assert.Equal((ConfigurationServiceErrorKind.AccessDenied, false), (status.LastError, status.SseConnected));
        Assert.Equal(HealthStatus.Unhealthy, (await h.HealthAsync()).Status);
        Assert.Equal(("hello", 0), (h.Value("Greeting"), reloads()));
        Assert.True(h.Server.Streams.Last().Disposed);
        Assert.Single(h.Logs.Client(LogLevel.Error));

        var reads = h.Server.Calls(Route.Snapshot).Count;
        var tokens = h.Server.Calls(Route.Token).Count;
        var streams = h.Server.Calls(Route.Stream).Count;
        await h.Pass(TimeSpan.FromSeconds(58), stepMs: 500);
        Assert.Equal((reads, tokens, streams), (h.Server.Calls(Route.Snapshot).Count, h.Server.Calls(Route.Token).Count, h.Server.Calls(Route.Stream).Count));
        await h.Pass(TimeSpan.FromSeconds(130), stepMs: 500);
        Assert.Equal((reads + 3, tokens + 3, streams), (h.Server.Calls(Route.Snapshot).Count, h.Server.Calls(Route.Token).Count, h.Server.Calls(Route.Stream).Count));
        Assert.Single(h.Logs.Client(LogLevel.Error));
        Assert.Equal("hello", h.Value("Greeting"));

        // an outage while revoked changes nothing
        h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.BadGateway);
        await h.Pass(TimeSpan.FromSeconds(61), stepMs: 500);
        Assert.Equal(ConfigurationServicePairState.Revoked, h.Status().State);

        h.Server.OnSnapshot = null;
        h.Server.OnStream = null;
        await h.AdvanceUntil(() => h.Value("Greeting") == "changed", TimeSpan.FromSeconds(61), stepMs: 500);
        await h.AdvanceUntil(() => h.Status().SseConnected, TimeSpan.FromSeconds(6));
        await Idle(h);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        Assert.Equal(1, reloads());
        Assert.Contains(h.Logs.Client(LogLevel.Information), m => m.Contains("access restored"));
    }

    [Fact]
    public async Task A_disabled_client_revokes_at_the_next_token_renewal()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnToken = () => FakeServer.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        h.Server.Current.End();    // the server ends the stream at token expiry
        await h.AdvanceUntil(() => h.Status().State == ConfigurationServicePairState.Revoked, TimeSpan.FromSeconds(320), stepMs: 1000);
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, h.Status().LastError);
        Assert.Equal("hello", h.Value("Greeting"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_stream_that_alone_is_refused_keeps_the_token_polls_and_stays_within_a_bounded_request_rate(HttpStatusCode status)
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Status(status);
        var tokens = h.Server.Calls(Route.Token).Count;
        var reads = h.Server.Calls(Route.Snapshot).Count;
        var streams = h.Server.Calls(Route.Stream).Count;
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        await h.Pass(TimeSpan.FromMinutes(5), stepMs: 500);

        // Once a minute: the stream with the shared token, one separate token, the stream again and one confirming read.
        var attempts = h.Server.Calls(Route.Stream).Skip(streams).ToList();
        var polls = h.Server.Calls(Route.Snapshot).Skip(reads).ToList();
        Assert.InRange(attempts.Count, 8, 12);
        Assert.InRange(h.Server.Calls(Route.Token).Count - tokens, 4, 7);   // five separate tokens and the normal renewal
        Assert.InRange(polls.Count, 55, 70);                               // every five seconds
        Assert.InRange(polls.Select(p => p.Bearer).Distinct().Count(), 1, 2);   // the shared token changes only at its renewal
        Assert.Equal("token-1", polls[0].Bearer);
        var pairs = attempts.Chunk(2).ToList();
        Assert.All(pairs, p => Assert.NotEqual(p[0].Bearer, p[1].Bearer));
        Assert.All(pairs.Zip(pairs.Skip(1), (a, b) => (b[0].At - a[0].At).TotalSeconds), gap => Assert.InRange(gap, 60, 62));
        Assert.DoesNotContain(polls, p => pairs.Any(x => x[1].Bearer == p.Bearer));   // a refused separate token is never used for reads

        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        var warning = Assert.Single(h.Logs.Client(LogLevel.Warning));
        Assert.Contains("change stream refused; polling instead", warning);
        Assert.Empty(h.Logs.Client(LogLevel.Error));

        h.Server.Publish(2, Text("Greeting", "by-poll"));
        await h.AdvanceUntil(() => h.Value("Greeting") == "by-poll", TimeSpan.FromSeconds(6));

        h.Server.OnStream = null;
        await h.AdvanceUntil(() => h.Status().SseConnected, TimeSpan.FromSeconds(61), stepMs: 500);
    }

    [Fact]
    public async Task A_refused_stream_while_the_token_endpoint_fails_does_not_ask_for_tokens_every_few_seconds()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Status(HttpStatusCode.Forbidden);
        h.Server.OnToken = () => FakeServer.Status(HttpStatusCode.ServiceUnavailable);
        var tokens = h.Server.Calls(Route.Token).Count;
        var streams = h.Server.Calls(Route.Stream).Count;
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        await h.Pass(TimeSpan.FromMinutes(3), stepMs: 500);

        // About one stream attempt and one separate token request per minute, not one every 1 to 5 s.
        Assert.InRange(h.Server.Calls(Route.Stream).Count - streams, 3, 5);
        Assert.InRange(h.Server.Calls(Route.Token).Count - tokens, 3, 5);
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Warning), m => m.Contains("polling instead"));

        h.Server.OnToken = null;
        h.Server.OnStream = null;
        await h.AdvanceUntil(() => h.Status().SseConnected, TimeSpan.FromSeconds(61), stepMs: 500);
    }

    [Fact]
    public async Task A_refused_stream_whose_retry_fails_transiently_waits_long_before_the_next_cycle()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        // The shared token is refused; the retry with the separate token meets a 503.
        h.Server.OnStream = c => c.Bearer == "token-1" ? FakeServer.Status(HttpStatusCode.Forbidden) : FakeServer.Status(HttpStatusCode.ServiceUnavailable);
        var tokens = h.Server.Calls(Route.Token).Count;
        var streams = h.Server.Calls(Route.Stream).Count;
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        await h.Pass(TimeSpan.FromMinutes(3), stepMs: 500);

        Assert.InRange(h.Server.Calls(Route.Stream).Count - streams, 6, 10);   // about one cycle of two requests per minute
        Assert.InRange(h.Server.Calls(Route.Token).Count - tokens, 3, 5);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        h.Server.Publish(2, Text("Greeting", "by-poll"));
        await h.AdvanceUntil(() => h.Value("Greeting") == "by-poll", TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task A_refused_separate_token_does_not_claim_that_reads_still_work()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Status(HttpStatusCode.Unauthorized);
        h.Server.OnToken = () => FakeServer.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        var streams = h.Server.Calls(Route.Stream).Count;
        await h.Pass(TimeSpan.FromSeconds(30), stepMs: 500);
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Warning), m => m.Contains("polling instead"));
        Assert.InRange(h.Server.Calls(Route.Stream).Count - streams, 0, 1);   // the stream waits RevokedRetryInterval
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    [Fact]
    public async Task A_stream_answer_that_is_not_an_event_stream_is_retried_slowly()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Json(HttpStatusCode.OK, "{}");
        var streams = h.Server.Calls(Route.Stream).Count;
        h.Server.Current.End();
        await Wait.For(() => !h.Status().SseConnected);
        await h.Pass(TimeSpan.FromMinutes(3), stepMs: 500);
        Assert.InRange(h.Server.Calls(Route.Stream).Count - streams, 3, 5);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    [Fact]
    public async Task A_separate_token_that_the_stream_accepts_becomes_the_shared_token()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = c => c.Bearer == "token-1" ? FakeServer.Status(HttpStatusCode.Unauthorized) : null;
        h.Server.Current.End();
        await h.AdvanceUntil(() => h.Server.Streams.Count == 2 && h.Status().SseConnected, TimeSpan.FromSeconds(3));
        await Idle(h);
        h.Server.Publish(2, Text("Greeting", "changed"));
        h.Server.Announce();
        await Wait.For(() => h.Value("Greeting") == "changed");
        Assert.Equal("token-2", h.Server.Calls(Route.Snapshot)[^1].Bearer);
        Assert.Equal(2, h.Server.Calls(Route.Token).Count);
        Assert.Empty(h.Logs.Client(LogLevel.Warning));
    }

    [Fact]
    public async Task A_stream_answer_that_is_not_an_event_stream_says_so()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnStream = _ => FakeServer.Json(HttpStatusCode.OK, "{}");
        h.Server.Current.End();
        await h.AdvanceUntil(() => h.Logs.Client(LogLevel.Debug).Any(m => m.Contains("not an event stream")), TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(h.Logs.Client(LogLevel.Debug), m => m.Contains("unexpected status"));
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
    }

    [Fact]
    public async Task An_oversized_answer_is_not_read_into_memory()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        h.Server.OnSnapshot = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new DeclaredLength(PairRuntime.MaxResponseBytes + 1L) };
        h.Server.Current.Send("event: revision\ndata: ?\n\n");
        await Wait.For(() => h.Status().State == ConfigurationServicePairState.Degraded);
        Assert.Equal((ConfigurationServiceErrorKind.Network, "hello"), (h.Status().LastError, h.Value("Greeting")));
        Assert.Contains(h.Logs.Client(LogLevel.Warning), m => m.Contains("ConfigurationLimitExceeded"));
    }

    /// <summary>A body that only announces its length; reading it fails the test.</summary>
    private sealed class DeclaredLength(long length) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new InvalidOperationException("The body must not be read.");

        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }
    }

    [Fact]
    public async Task A_failing_change_callback_does_not_stop_the_client()
    {
        await using var h = await Harness.RunningAsync();
        await Idle(h);
        ChangeToken.OnChange(h.Configuration.GetReloadToken, () => throw new InvalidOperationException("boom"));
        h.Server.Publish(2, Text("Greeting", "two"));
        h.Server.Announce();
        await Wait.For(() => h.Value("Greeting") == "two");
        h.Server.Publish(3, Text("Greeting", "three"));
        h.Server.Announce();
        await Wait.For(() => h.Value("Greeting") == "three");
        await Idle(h);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status().State);
        Assert.Contains(h.Logs.Client(LogLevel.Warning), m => m.Contains("callback") && m.Contains("InvalidOperationException") && !m.Contains("boom"));
    }

    [Fact]
    public async Task Stopping_the_host_ends_all_traffic()
    {
        var h = await Harness.RunningAsync();
        await h.Host.StopAsync();
        var calls = h.Server.Calls(Route.Snapshot).Count + h.Server.Calls(Route.Stream).Count;
        await h.Pass(TimeSpan.FromSeconds(60), stepMs: 1000);
        Assert.Equal(calls, h.Server.Calls(Route.Snapshot).Count + h.Server.Calls(Route.Stream).Count);
        Assert.True(h.Server.Current.Disposed);
        Assert.False(h.Status().SseConnected);
        h.Host.Dispose();
    }
}

/// <summary>Verification criterion: no secret, token or setting value reaches logs, exceptions, health data or metric tags.</summary>
public sealed class LeakTests
{
    private const string TokenSentinel = "sentinel-token-";
    private const string ValueSentinel = "sentinel-value-93c1";
    private const string NewSecret = "sentinel-new-secret-b41c";
    private const string PropertySentinel = "sentinel-property-5d0e";

    private sealed class Typed
    {
        public int Number { get; set; }
    }

    [Fact]
    public async Task No_secret_token_or_value_leaks_anywhere()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new MeterListener();
        var instruments = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == "ConfigurationService.Client") l.EnableMeasurementEvents(instrument); };
        void Record<T>(Instrument i, T v, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            instruments[i.Name] = true;
            seen.Enqueue($"{i.Name}={v} " + string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}")));
        }
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<int>(Record);
        listener.SetMeasurementEventCallback<double>(Record);
        listener.Start();

        var h = new Harness(TokenSentinel);
        h.Server.Publish(1, Text("Number", "1"), Text("Greeting", ValueSentinel));
        var source = h.Source("Leak");
        h.Builder.AddConfigurationServicePair("leak-check", "Leak", h.Hooks()).BindOptions<Typed>();
        await h.StartAsync();
        await using var _ = h;
        await Wait.For(() => h.Status("leak-check").SseConnected);
        await h.IdleAsync("leak-check");
        h.Host.Services.GetRequiredService<IOptionsMonitor<Typed>>().OnChange((_, _) => { });

        async Task Observe()
        {
            seen.Enqueue(h.Status("leak-check").ToString());
            var health = await h.HealthAsync("configuration-service:leak-check");
            seen.Enqueue(health.Description + string.Join(";", health.Data.Select(d => $"{d.Key}={d.Value}")) + health.Exception);
            listener.RecordObservableInstruments();
        }

        async Task Step(long number, ConfigurationServiceErrorKind expected, params string[] entries)
        {
            h.Server.Publish(number, entries);
            h.Server.Announce();
            await h.AdvanceUntil(() => h.Status("leak-check").Revision == $"{Epoch}.{number}" || h.Status("leak-check").LastError == expected && expected != ConfigurationServiceErrorKind.None,
                TimeSpan.FromSeconds(10));
            await h.Settle();
            await Observe();
        }

        // the secret reload: unreadable, missing, another option changed, then a new secret
        async Task Reload(string expected)
        {
            await h.Pass(TimeSpan.FromSeconds(3));
            Assert.Contains(h.Logs.Client(LogLevel.Warning).Concat(h.Logs.Client(LogLevel.Information)), m => m.Contains(expected));
            await Observe();
        }

        source.Failure = $"{ValueSentinel} {Harness.Secret} {NewSecret}";
        source.Raise();
        await Reload("could not be read (InvalidOperationException)");
        source.Failure = null;
        source.Change("Leak:ClientSecret", "");
        await Reload("is missing or empty");
        source.Change("Leak:ClientId", NewSecret);
        await Reload("Leak:ClientId changed");
        source.Change("Leak:ClientSecret", NewSecret);
        await Reload("client secret changed (generation 2)");
        Assert.Equal(NewSecret, h.Server.Calls(Route.Token)[^1].Field("client_secret"));

        // a value that does not bind: the binder's exception quotes it
        await Step(2, ConfigurationServiceErrorKind.None, Text("Number", ValueSentinel));
        await Wait.For(() => h.Logs.Client(LogLevel.Warning).Any(m => m.Contains("callback")));
        await Step(3, ConfigurationServiceErrorKind.InvalidSnapshot, Entry("Doc", "json", $$"""{"{{PropertySentinel}}:x":"{{ValueSentinel}}"}"""));
        await Step(4, ConfigurationServiceErrorKind.InvalidSnapshot, Entry("Number", "number", $"\"{ValueSentinel}\""));
        h.Server.OnSnapshot = _ => FakeServer.Json(HttpStatusCode.OK, "{\"" + ValueSentinel);
        await Step(5, ConfigurationServiceErrorKind.InvalidSnapshot, Text("Number", "5"));
        h.Server.OnSnapshot = _ => FakeServer.Json(HttpStatusCode.InternalServerError, ValueSentinel);
        await Step(6, ConfigurationServiceErrorKind.ServerError, Text("Number", "6"));
        h.Server.OnSnapshot = _ => throw new HttpRequestException(ValueSentinel + Harness.Secret + NewSecret + TokenSentinel);
        await Step(7, ConfigurationServiceErrorKind.Network, Text("Number", "7"));
        h.Server.OnSnapshot = _ => FakeServer.Json(HttpStatusCode.Forbidden, ValueSentinel);
        h.Server.OnToken = () => FakeServer.Json(HttpStatusCode.OK, $$"""{"access_token":"{{TokenSentinel}} {{Harness.Secret}}"}""");
        await Step(8, ConfigurationServiceErrorKind.ServerError, Text("Number", "8"));
        h.Server.OnToken = () => FakeServer.Json(HttpStatusCode.BadRequest, $$"""{"error_description":"{{Harness.Secret}} {{NewSecret}}"}""");
        await h.AdvanceUntil(() => h.Status("leak-check").State == ConfigurationServicePairState.Revoked, TimeSpan.FromSeconds(30));
        await Observe();
        var tokenRequests = h.Server.Calls(Route.Token).Count;
        source.Change("Leak:ClientSecret", Harness.Secret);   // refused as well
        await h.Pass(TimeSpan.FromSeconds(3));
        Assert.Equal(tokenRequests + 1, h.Server.Calls(Route.Token).Count);
        await Observe();

        // startup failures
        foreach (var script in new Action<FakeServer>[]
        {
            s => s.OnToken = () => FakeServer.Json(HttpStatusCode.Unauthorized, Harness.Secret),
            s => s.OnSnapshot = _ => FakeServer.Json(HttpStatusCode.Unauthorized, ValueSentinel),
            s => s.Publish(1, Entry("Doc", "json", $$"""{"{{PropertySentinel}}":1,"{{PropertySentinel.ToUpperInvariant()}}":"{{ValueSentinel}}"}""")),
        })
        {
            var failing = new Harness(TokenSentinel);
            script(failing.Server);
            var error = Assert.Throws<ConfigurationServiceClientException>(() => failing.Add());
            seen.Enqueue(error.ToString());
        }

        Assert.NotEmpty(h.Logs.Client(LogLevel.Warning));
        Assert.NotEmpty(h.Logs.Client(LogLevel.Error));
        Assert.Superset(new HashSet<string>
        {
            "configuration_client.refreshes", "configuration_client.token_requests", "configuration_client.snapshot_age",
            "configuration_client.sse_connected", "configuration_client.state",
        }, instruments.Keys.ToHashSet());
        var mine = seen.Where(s => s.Contains("pair=leak-check")).ToList();
        Assert.Contains(mine, s => s.StartsWith("configuration_client.refreshes=1 ") && s.EndsWith("trigger=startup,outcome=applied"));
        Assert.Contains(mine, s => s.StartsWith("configuration_client.refreshes=1 ") && s.EndsWith("trigger=sse,outcome=applied"));
        Assert.Contains(mine, s => s.StartsWith("configuration_client.refreshes=1 ") && s.Contains("trigger=secret_changed,"));
        Assert.Contains(mine, s => s.EndsWith("outcome=rejected"));
        Assert.Contains(mine, s => s.EndsWith("outcome=failed"));
        Assert.Contains(mine, s => s.StartsWith("configuration_client.token_requests=1 ") && s.EndsWith("outcome=refused"));
        Assert.Contains(mine, s => s.StartsWith("configuration_client.token_requests=1 ") && s.EndsWith("outcome=transient"));
        Assert.Contains(mine, s => s.StartsWith("configuration_client.state=3 "));

        var everything = seen.Concat(h.Logs.Entries.Select(e => e.Message + e.Exception)).ToList();
        Assert.All(h.Logs.Entries.Where(e => e.Category == "ConfigurationService.Client"), e => Assert.Null(e.Exception));
        foreach (var sentinel in new[] { Harness.Secret, NewSecret, TokenSentinel, ValueSentinel, PropertySentinel })
            Assert.DoesNotContain(everything, line => line.Contains(sentinel, StringComparison.OrdinalIgnoreCase));
    }
}
