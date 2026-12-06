using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Changes;
using Microsoft.Extensions.DependencyInjection;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.IntegrationTests;

/// <summary>Runtime snapshot, ETag and SSE invalidation across replicas, reconnects and restarts (acceptance checks 1 and 5, ADR-0003).</summary>
[Collection("postgres")]
public sealed class RuntimeTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    public async Task InitializeAsync() => _w = await World.CreateAsync(fx);
    public async Task DisposeAsync() => await _w.DisposeAsync();

    private ScopeRef Pair11 => ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
    private ScopeRef Pair22 => ScopeRef.Pair(_w.A2.Id, _w.T2.Id);

    private async Task<long> AdminSetAsync(ApiHost host, KeyDefinition def, ScopeRef scope, string value)
    {
        var admin = host.Client(_w.Identity.Admin());
        await using var read = await _w.Db.ApiStore.BeginReadAsync();
        var existing = await read.Reader.GetValueAsync(def.Id, scope);
        var op = existing is null ? World.CreateOp(def, scope, value) : World.UpdateOp(def, scope, value, existing.RowVersion);
        var r = await admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(op));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (long)(await r.JsonAsync())!["revision"]!;
    }

    private static long Number(SseEvent e) => (long)e.Data!["number"]!;

    // ------------------------------------------------------------------ snapshot

    [Fact]
    public async Task Snapshot_is_typed_resolved_for_the_token_pair_only_with_etag_and_304()
    {
        var host = _w.StartHost();
        var port = await _w.Env.DefineAsync("Http.TimeoutSeconds", ValueType.Number);
        var flag = await _w.Env.DefineAsync("Feature.On", ValueType.Boolean);
        var mail = await _w.Env.DefineAsync("Mail.Allowed", ValueType.List);
        var txt = await _w.Env.DefineAsync("Greeting");
        await _w.Env.ApplyAsync(
            OperationRequest.Create(port.Id, ScopeRef.Global(), J("30")),
            OperationRequest.Create(port.Id, Pair11, J("45")),
            OperationRequest.Create(flag.Id, ScopeRef.Tenant(_w.T1.Id), J("true")),
            OperationRequest.Create(mail.Id, ScopeRef.Application(_w.A1.Id), J("[\"a.example\",\"b.example\"]")),
            OperationRequest.Create(txt.Id, Pair22, J("\"only-for-pair-22\"")));

        var c1 = host.Client(_w.Identity.Consumer("sa-app1-t1"));
        var r = await c1.GetAsync("/v1/runtime/configuration?tenantId=" + _w.T2.Id + "&applicationId=" + _w.A2.Id);   // scope comes from the token, never the request
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var snap = (await r.JsonAsync())!;
        var values = snap["values"]!.AsArray().ToDictionary(v => (string)v!["key"]!, v => v!);
        Assert.Equal(45, (int)values["Http.TimeoutSeconds"]!["value"]!);               // pair beats global
        Assert.Equal("number", (string)values["Http.TimeoutSeconds"]!["type"]!);
        Assert.True((bool)values["Feature.On"]!["value"]!);
        Assert.Equal(2, values["Mail.Allowed"]!["value"]!.AsArray().Count);
        Assert.False(values.ContainsKey("Greeting"));                                   // another pair's value never appears
        Assert.NotNull(snap["revision"]!["epoch"]); Assert.NotNull(snap["revision"]!["number"]);

        var etag = r.Headers.ETag!.ToString();
        Assert.StartsWith("W/\"", etag);
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/runtime/configuration");
        req.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await c1.SendAsync(req)).StatusCode);

        var other = (await host.Client(_w.Identity.Consumer("sa-app2-t2")).GetAsync("/v1/runtime/configuration"));
        var otherValues = (await other.JsonAsync())!["values"]!.AsArray().ToDictionary(v => (string)v!["key"]!, v => v!);
        Assert.Equal("only-for-pair-22", (string)otherValues["Greeting"]!["value"]!);
        Assert.Equal(30, (int)otherValues["Http.TimeoutSeconds"]!["value"]!);
        Assert.False(otherValues.ContainsKey("Feature.On"));

        // any commit changes the revision: the old ETag no longer matches, content is re-sent
        await AdminSetAsync(host, txt, Pair22, "changed");
        var again = new HttpRequestMessage(HttpMethod.Get, "/v1/runtime/configuration");
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var after = await c1.SendAsync(again);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.NotEqual(etag, after.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task Consumer_cannot_reach_admin_routes_or_other_pairs()
    {
        var host = _w.StartHost();
        var c = host.Client(_w.Identity.Consumer("sa-app1-t1"));
        foreach (var path in new[] { "/v1/admin/me", "/v1/admin/settings", "/v1/admin/history", "/v1/admin/key-definitions", "/v1/admin/tenants" })
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync(path)).StatusCode);
        var post = await c.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet());
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);   // route class is checked before the body is even read
    }

    // ------------------------------------------------------------------ SSE

    [Fact]
    public async Task Stream_sends_the_current_revision_on_connect_and_only_revisions()
    {
        var host = _w.StartHost();
        var key = await _w.Env.DefineAsync("K");
        var rev = await AdminSetAsync(host, key, Pair11, "v1");

        await using var sse = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        Assert.Equal("text/event-stream", sse.ContentType);
        var hello = await sse.NextAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(hello);
        Assert.Equal("revision", hello!.Event);
        Assert.Equal(rev, Number(hello));
        // payload is revision-only: no keys, values, tenants or applications
        Assert.Equal(["epoch", "number"], hello.Data!.AsObject().Select(p => p.Key).OrderBy(x => x).ToArray());

        // consumers only
        var admin = await SseClient.ConnectAsync(host.Client(_w.Identity.Admin()));
        Assert.Equal(HttpStatusCode.Forbidden, admin.Status);
        await admin.DisposeAsync();
    }

    [Fact]
    public async Task AC5_commit_reaches_affected_clients_on_every_replica_within_5_seconds_and_unaffected_pairs_get_nothing()
    {
        var key = await _w.Env.DefineAsync("Shared.Key");      // seed first: definition changes would (rightly) notify everyone
        var other = await _w.Env.DefineAsync("Other.Key");
        var hostA = _w.StartHost();           // default poll interval: 1000 ms
        var hostB = _w.StartHost();

        await using var onA = await SseClient.ConnectAsync(hostA.Client(_w.Identity.Consumer("sa-app1-t1")));
        await using var onB = await SseClient.ConnectAsync(hostB.Client(_w.Identity.Consumer("sa-app1-t1")));
        await using var unaffected = await SseClient.ConnectAsync(hostB.Client(_w.Identity.Consumer("sa-app2-t2")));
        foreach (var s in new[] { onA, onB, unaffected }) Assert.NotNull(await s.NextAsync(TimeSpan.FromSeconds(5)));   // hello

        // write through replica A, deliver through A and B
        var sw = Stopwatch.StartNew();
        var rev = await AdminSetAsync(hostA, key, Pair11, "x");
        var ea = await onA.NextAsync(TimeSpan.FromSeconds(5));
        var eb = await onB.NextAsync(TimeSpan.FromSeconds(5));
        sw.Stop();
        Assert.NotNull(ea); Assert.NotNull(eb);
        Assert.Equal(rev, Number(ea!)); Assert.Equal(rev, Number(eb!));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"delivery took {sw.Elapsed}");

        // a pair-scope change of (app1, tenant1) does not concern (app2, tenant2)
        Assert.Null(await unaffected.NextAsync(TimeSpan.FromSeconds(2.5)));

        // a global change concerns everyone; coalescing means at most the latest revision matters
        var rev2 = await AdminSetAsync(hostB, other, ScopeRef.Global(), "g");
        foreach (var s in new[] { onA, onB, unaffected })
        {
            var e = await s.NextAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(e);
            Assert.Equal(rev2, Number(e!));
        }

        // after the event, the conditional read returns the new content
        var snap = await hostA.Client(_w.Identity.Consumer("sa-app1-t1")).GetAsync("/v1/runtime/configuration");
        Assert.Equal(rev2, (long)(await snap.JsonAsync())!["revision"]!["number"]!);
    }

    [Fact]
    public async Task Tenant_and_application_scope_changes_reach_every_pair_they_cover()
    {
        var key = await _w.Env.DefineAsync("Wide.Key");
        var host = _w.StartHost(pollIntervalMs: 500);
        await using var p11 = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        await using var p22 = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app2-t2")));
        Assert.NotNull(await p11.NextAsync(TimeSpan.FromSeconds(5))); Assert.NotNull(await p22.NextAsync(TimeSpan.FromSeconds(5)));

        await AdminSetAsync(host, key, ScopeRef.Tenant(_w.T2.Id), "t2");                // only tenant 2
        Assert.NotNull(await p22.NextAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await p11.NextAsync(TimeSpan.FromSeconds(1.5)));

        await AdminSetAsync(host, key, ScopeRef.Application(_w.A1.Id), "a1");           // only application 1
        Assert.NotNull(await p11.NextAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await p22.NextAsync(TimeSpan.FromSeconds(1.5)));
    }

    [Fact]
    public async Task Reconnect_after_a_gap_discovers_missed_changes_from_the_hello_event()
    {
        var host = _w.StartHost();
        var key = await _w.Env.DefineAsync("Gap.Key");
        var consumer = host.Client(_w.Identity.Consumer("sa-app1-t1"));
        long before;
        await using (var first = await SseClient.ConnectAsync(consumer))
            before = Number((await first.NextAsync(TimeSpan.FromSeconds(5)))!);

        // changes committed while nobody is connected
        await AdminSetAsync(host, key, Pair11, "missed-1");
        var latest = await AdminSetAsync(host, key, Pair11, "missed-2");

        await using var second = await SseClient.ConnectAsync(consumer);
        var hello = await second.NextAsync(TimeSpan.FromSeconds(5));
        Assert.True(Number(hello!) > before);
        Assert.Equal(latest, Number(hello!));                                           // no replay log needed: current revision on connect
    }

    [Fact]
    public async Task Api_restart_loses_no_change_and_clients_resync_on_reconnect()
    {
        var key = await _w.Env.DefineAsync("Restart.Key");
        var hostA = _w.StartHost();
        var hostB = _w.StartHost();
        await using (var stream = await SseClient.ConnectAsync(hostA.Client(_w.Identity.Consumer("sa-app1-t1"))))
            Assert.NotNull(await stream.NextAsync(TimeSpan.FromSeconds(5)));

        await _w.StopHostAsync(hostA);                                                  // replica A restarts (drops its streams)
        var rev = await AdminSetAsync(hostB, key, Pair11, "while-a-was-down");

        var restarted = _w.StartHost();                                                 // new process, empty in-memory state
        await using var after = await SseClient.ConnectAsync(restarted.Client(_w.Identity.Consumer("sa-app1-t1")));
        Assert.Equal(rev, Number((await after.NextAsync(TimeSpan.FromSeconds(5)))!));
        var snap = await restarted.Client(_w.Identity.Consumer("sa-app1-t1")).GetAsync("/v1/runtime/configuration");
        Assert.Equal("while-a-was-down", (string)(await snap.JsonAsync())!["values"]![0]!["value"]!);
    }

    [Fact]
    public async Task A_failed_poll_or_change_read_never_loses_a_notification()
    {
        // The change feed fails twice (a database blip) after the revision moved; the dispatcher keeps its position and retries.
        var failures = 2;
        var key = await _w.Env.DefineAsync("Flaky.Key");
        var host = _w.StartHost(pollIntervalMs: 200, services: s => s.AddSingleton<IChangeFeed>(sp =>
            new FlakyFeed(new StoreChangeFeed(sp.GetRequiredService<IConfigurationStore>()), () => Interlocked.Decrement(ref failures) >= 0)));
        await using var sse = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        Assert.NotNull(await sse.NextAsync(TimeSpan.FromSeconds(5)));

        var rev = await AdminSetAsync(host, key, Pair11, "x");
        var e = await sse.NextAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(e);
        Assert.Equal(rev, Number(e!));
        Assert.True(failures < 0, "the failure path was exercised");
    }

    [Fact]
    public async Task Extra_wake_up_signals_are_hints_and_never_cause_duplicate_events()
    {
        var key = await _w.Env.DefineAsync("Hint.Key");
        var host = _w.StartHost(pollIntervalMs: 300, services: s => s.AddSingleton<IChangeNotifier, BurstyNotifier>());
        await using var sse = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        Assert.NotNull(await sse.NextAsync(TimeSpan.FromSeconds(5)));
        var rev = await AdminSetAsync(host, key, Pair11, "x");
        var e = await sse.NextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(rev, Number(e!));
        Assert.Null(await sse.NextAsync(TimeSpan.FromSeconds(1)));   // duplicate signals did not produce duplicate events
    }

    [Fact]
    public async Task Stream_closes_when_the_token_expires_and_when_the_service_account_is_deactivated()
    {
        var host = _w.StartHost(settings: new() { ["Notifications:RegistryRecheckSeconds"] = "1" });
        var shortLived = _w.Identity.Mint(new() { ["sub"] = "sa", ["azp"] = "sa-app1-t1" }, expires: DateTime.UtcNow.AddSeconds(2));
        await using (var s1 = await SseClient.ConnectAsync(host.Client(shortLived)))
        {
            Assert.NotNull(await s1.NextAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await s1.EndsWithinAsync(TimeSpan.FromSeconds(8)), "stream should close after the token expires");
        }

        await using var s2 = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app2-t2")));
        Assert.NotNull(await s2.NextAsync(TimeSpan.FromSeconds(5)));
        await using (var uow = await _w.Db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.UpsertServiceAccountAsync(_w.SaApp2Tenant2 with { Active = false });
            await uow.CommitAsync();
        }
        Assert.True(await s2.EndsWithinAsync(TimeSpan.FromSeconds(8)), "stream should close after registry deactivation");
    }

    [Fact]
    public async Task Heartbeat_comments_keep_the_stream_alive_and_the_dispatcher_reports_ready()
    {
        var host = _w.StartHost();
        await using var sse = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        Assert.NotNull(await sse.NextAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.True(sse.Heartbeats >= 1);
        Assert.Equal(HttpStatusCode.OK, (await host.Client().GetAsync("/health/ready")).StatusCode);
    }

    private sealed class FlakyFeed(IChangeFeed inner, Func<bool> shouldFail) : IChangeFeed
    {
        public Task<IReadOnlyList<ChangeSet>> GetChangesAsync(long after, long upto, CancellationToken ct = default) =>
            shouldFail() ? throw new InvalidOperationException("simulated change feed failure") : inner.GetChangesAsync(after, upto, ct);
    }

    /// <summary>Signals in bursts, far more often than needed: duplicates must be harmless.</summary>
    private sealed class BurstyNotifier : IChangeNotifier
    {
        public async Task WaitForSignalAsync(CancellationToken ct = default) => await Task.Delay(30, ct);
    }
}
