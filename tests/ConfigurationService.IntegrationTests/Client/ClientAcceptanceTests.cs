using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Client;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Persistence.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.IntegrationTests.ClientPackage;

/// <summary>docs/03 acceptance checks 1 to 4: the client package against the real API and a real database (real time, no fake clock).</summary>
[Collection("postgres")]
public sealed class ClientAcceptanceTests(PostgresFixture fx, ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(20);

    private World _w = null!;
    private ApiRouter _router = null!;
    private ApiHost _api = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _router = new ApiRouter(_w.Identity);
        _api = _w.StartHost();          // default dispatcher poll interval: 1000 ms
        _router.Connect(_api);
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    private ScopeRef Pair11 => ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
    private ScopeRef Pair22 => ScopeRef.Pair(_w.A2.Id, _w.T2.Id);
    private HttpClient Admin => _api.Client(_w.Identity.Admin());

    private async Task StopApiAsync()
    {
        _router.Disconnect();
        await _w.StopHostAsync(_api);
    }

    private void StartApi()
    {
        _api = _w.StartHost();
        _router.Connect(_api);
    }

    private async Task<JsonNode> CommitAsync(params JsonObject[] operations)
    {
        var response = await Admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(operations));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync())!;
    }

    private async Task<JsonObject> SetAsync(KeyDefinition definition, ScopeRef scope, JsonNode? value)
    {
        var existing = await _w.Env.GetAsync(definition, scope);
        return existing is null ? World.CreateOp(definition, scope, value) : World.UpdateOp(definition, scope, value, existing.RowVersion);
    }

    private async Task<KeyDefinition> DefineAsync(string name, ValueType type = ValueType.Text, ValueType? element = null, ValidationRules? rules = null)
    {
        var created = await _w.Env.Definitions.CreateAsync(TestSupport.Env.Admin, Def(name, type, rules, element: element));
        Assert.True(created.Succeeded, string.Join(",", created.Errors.Select(e => e.Code)));
        return created.Value!;
    }

    // ------------------------------------------------------------------ check 1

    [Fact]
    public async Task Check1_a_healthy_startup_loads_fresh_settings()
    {
        var key = await DefineAsync("Billing.Greeting");
        await CommitAsync(await SetAsync(key, Pair11, "first"));
        await using (var one = new ClientHost(_router).AddHostPair())
        {
            Assert.Equal("first", one.Builder.Configuration["Billing:Greeting"]);   // loaded at registration, before Build
            await one.StartAsync();
            Assert.Equal(ConfigurationServicePairState.Healthy, one.Status().State);
            Assert.Equal(HealthStatus.Healthy, await one.HealthAsync());
        }

        await CommitAsync(await SetAsync(key, Pair11, "second"));
        await using var two = new ClientHost(_router).AddHostPair();
        Assert.Equal("second", two.Builder.Configuration["Billing:Greeting"]);      // always read fresh, nothing cached on disk
    }

    [Fact]
    public async Task Check1_startup_fails_during_an_outage_even_when_the_application_ran_before()
    {
        var key = await DefineAsync("Billing.Greeting");
        await CommitAsync(await SetAsync(key, Pair11, "value"));
        await using (var earlier = new ClientHost(_router).AddHostPair()) await earlier.StartAsync();

        await StopApiAsync();
        var watch = Stopwatch.StartNew();
        var later = new ClientHost(_router);
        var error = Assert.Throws<ConfigurationServiceClientException>(() => later.AddHostPair(more: o => o.StartupTimeout = TimeSpan.FromSeconds(4)));
        Assert.Equal(ConfigurationServiceErrorKind.Network, error.Kind);
        Assert.InRange(watch.Elapsed.TotalSeconds, 3.5, 12);
        Assert.Null(later.Builder.Configuration["Billing:Greeting"]);
    }

    [Fact]
    public async Task Check1_a_wrong_secret_or_an_unknown_account_fails_startup_at_once()
    {
        var watch = Stopwatch.StartNew();
        var wrong = Assert.Throws<ConfigurationServiceClientException>(() => new ClientHost(_router).AddHostPair(more: o => o.ClientSecret = "not-the-secret"));
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, wrong.Kind);

        await SetActiveAsync(_w.SaApp1Tenant1.Id, active: false);
        var inactive = Assert.Throws<ConfigurationServiceClientException>(() => new ClientHost(_router).AddHostPair());
        Assert.Equal(ConfigurationServiceErrorKind.AccessDenied, inactive.Kind);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"definite failures must not wait for the 30 s startup timeout ({watch.Elapsed})");
    }

    // ------------------------------------------------------------------ check 2

    private sealed class Billing
    {
        public string Text { get; set; } = "default";
        public string Empty { get; set; } = "default";
        public string Nothing { get; set; } = "default";
        public int Timeout { get; set; }
        public decimal Amount { get; set; }
        public bool Enabled { get; set; }
        public List<string> Domains { get; set; } = [];
        public int[] Ports { get; set; } = [];
        public List<bool> Flags { get; set; } = [];
        public List<string> NoItems { get; set; } = [];
        public QuotaPart Quota { get; set; } = new();
    }

    private sealed class QuotaPart
    {
        public Dictionary<string, int> Hosts { get; set; } = [];
        public List<Server> Servers { get; set; } = [];
        public double Huge { get; set; }
    }

    private sealed class Server
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 25;
    }

    [Fact]
    public async Task Check2_every_value_type_binds_to_typed_options()
    {
        var text = await DefineAsync("Billing.Text");
        var empty = await DefineAsync("Billing.Empty");
        var nothing = await DefineAsync("Billing.Nothing", rules: new ValidationRules { Nullable = true });
        var timeout = await DefineAsync("Billing.Timeout", ValueType.Number);
        var amount = await DefineAsync("Billing.Amount", ValueType.Number);
        var enabled = await DefineAsync("Billing.Enabled", ValueType.Boolean);
        var domains = await DefineAsync("Billing.Domains", ValueType.List, ValueType.Text);
        var ports = await DefineAsync("Billing.Ports", ValueType.List, ValueType.Number);
        var flags = await DefineAsync("Billing.Flags", ValueType.List, ValueType.Boolean);
        var none = await DefineAsync("Billing.NoItems", ValueType.List);
        var quota = await DefineAsync("Billing.Quota", ValueType.Json);
        await CommitAsync(
            await SetAsync(text, Pair11, "hello"), await SetAsync(empty, Pair11, ""), await SetAsync(nothing, Pair11, null),
            await SetAsync(timeout, ScopeRef.Global(), J("30.0")), await SetAsync(amount, Pair11, J("1234567890.0123456789")),
            await SetAsync(enabled, ScopeRef.Tenant(_w.T1.Id), J("true")), await SetAsync(domains, ScopeRef.Application(_w.A1.Id), J("""["a.example","b.example"]""")),
            await SetAsync(ports, Pair11, J("[25,587]")), await SetAsync(flags, Pair11, J("[true,false]")), await SetAsync(none, Pair11, J("[]")),
            await SetAsync(quota, Pair11, J("""{"Hosts":{"example.com":5},"Servers":[{"Host":"h1","Port":587},{"Host":"h2","Port":null}],"Huge":1e300}""")));

        await using var client = new ClientHost(_router).AddHostPair();
        client.Builder.Services.Configure<Billing>(client.Builder.Configuration.GetSection("Billing"));
        await client.StartAsync();
        var o = client.Services.GetRequiredService<IOptionsMonitor<Billing>>().CurrentValue;

        Assert.Equal(("hello", "", "default"), (o.Text, o.Empty, o.Nothing));
        Assert.Equal((30, 1234567890.0123456789m, true), (o.Timeout, o.Amount, o.Enabled));
        Assert.Equal(["a.example", "b.example"], o.Domains);
        Assert.Equal([25, 587], o.Ports);
        Assert.Equal([true, false], o.Flags);
        Assert.Empty(o.NoItems);
        Assert.False(client.Configuration.GetSection("Billing:NoItems").Exists());
        Assert.Equal(5, o.Quota.Hosts["example.com"]);
        Assert.Equal([("h1", 587), ("h2", 25)], o.Quota.Servers.Select(s => (s.Host, s.Port)));
        Assert.Equal(1e300, o.Quota.Huge);
        Assert.Equal("30", client.Configuration["Billing:Timeout"]);
    }

    [Fact]
    public async Task Check2_a_committed_change_reaches_OnChange_within_five_seconds_and_a_deleted_value_disappears()
    {
        var key = await DefineAsync("Billing.Greeting");
        var other = await DefineAsync("Billing.Extra");
        await CommitAsync(await SetAsync(key, Pair11, "before"), await SetAsync(other, Pair11, "extra"));

        await using var client = new ClientHost(_router).AddHostPair();
        client.Builder.Services.Configure<Dictionary<string, string>>(client.Builder.Configuration.GetSection("Billing"));
        await client.StartAsync();
        var monitor = client.Services.GetRequiredService<IOptionsMonitor<Dictionary<string, string>>>();
        var seen = new ConcurrentQueue<(TimeSpan At, Dictionary<string, string> Value)>();
        var clock = Stopwatch.StartNew();
        monitor.OnChange(v => seen.Enqueue((clock.Elapsed, new Dictionary<string, string>(v))));
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");

        var measured = new List<double>();
        for (var i = 1; i <= 3; i++)
        {
            var operation = await SetAsync(key, Pair11, "after-" + i);
            var started = clock.Elapsed;
            await CommitAsync(operation);
            await ClientHost.Until(() => seen.Any(s => s.Value["Greeting"] == "after-" + i), Soon, "OnChange with the new value");
            var took = seen.First(s => s.Value["Greeting"] == "after-" + i).At - started;
            measured.Add(took.TotalSeconds);
            Assert.True(took < Soon, $"OnChange took {took}");
        }
        output.WriteLine("commit to OnChange (seconds): " + string.Join(", ", measured.Select(m => m.ToString("0.000"))));
        Assert.Equal("after-3", client.Configuration["Billing:Greeting"]);

        var count = seen.Count;
        await CommitAsync(World.DeleteOp(other, Pair11, (await _w.Env.GetAsync(other, Pair11))!.RowVersion));
        await ClientHost.Until(() => seen.Count > count && !seen.Last().Value.ContainsKey("Extra"), Soon, "OnChange for the deleted value");
        Assert.Null(client.Configuration["Billing:Extra"]);

        // a commit that does not concern this pair is no change
        count = seen.Count;
        await CommitAsync(await SetAsync(key, Pair22, "elsewhere"));
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(count, seen.Count);
    }

    // ------------------------------------------------------------------ check 3

    [Fact]
    public async Task Check3_values_stay_during_an_outage_and_the_client_catches_up_after_the_api_restarts()
    {
        var key = await DefineAsync("Billing.Greeting");
        await CommitAsync(await SetAsync(key, Pair11, "before"));
        await using var client = await new ClientHost(_router).AddHostPair().StartAsync();
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");

        await StopApiAsync();
        await _w.Env.ApplyAsync(OperationRequest.Update(key.Id, Pair11, J("\"during-outage\""), (await _w.Env.GetAsync(key, Pair11))!.RowVersion));
        await ClientHost.Until(() => client.Status().State == ConfigurationServicePairState.Degraded, Recovery, "the degraded state");
        Assert.Equal("before", client.Configuration["Billing:Greeting"]);
        Assert.Equal(HealthStatus.Degraded, await client.HealthAsync());
        Assert.Equal(ConfigurationServiceErrorKind.Network, client.Status().LastError);

        var watch = Stopwatch.StartNew();
        StartApi();
        await ClientHost.Until(() => client.Configuration["Billing:Greeting"] == "during-outage", Recovery, "catching up");
        output.WriteLine($"API restart to caught up: {watch.Elapsed.TotalSeconds:0.000} s");
        await ClientHost.Until(() => client.Status() is { State: ConfigurationServicePairState.Healthy, SseConnected: true }, Recovery, "a healthy stream");
    }

    [Fact]
    public async Task Check3_malformed_and_older_snapshots_never_replace_valid_ones()
    {
        var key = await DefineAsync("Billing.Greeting");
        await CommitAsync(await SetAsync(key, Pair11, "one"));
        await using var client = await new ClientHost(_router).AddHostPair(more: o => o.FallbackPollInterval = TimeSpan.FromSeconds(1)).StartAsync();
        var older = _router.LastSnapshot!;
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");
        await CommitAsync(await SetAsync(key, Pair11, "two"));
        await ClientHost.Until(() => client.Configuration["Billing:Greeting"] == "two", Soon, "the second value");
        var revision = client.Status().Revision;

        _router.RewriteSnapshot = body => body[..(body.Length / 2)];
        await CommitAsync(await SetAsync(key, Pair11, "three"));
        await ClientHost.Until(() => client.Status().LastError == ConfigurationServiceErrorKind.InvalidSnapshot, Soon, "the rejection of a malformed snapshot");
        Assert.Equal(("two", revision, ConfigurationServicePairState.Degraded),
            (client.Configuration["Billing:Greeting"], client.Status().Revision, client.Status().State));

        _router.RewriteSnapshot = _ => older;
        await ClientHost.Until(() => client.Status().LastError == ConfigurationServiceErrorKind.OlderRevision, Soon, "the rejection of an older snapshot");
        Assert.Equal(("two", revision), (client.Configuration["Billing:Greeting"], client.Status().Revision));

        _router.RewriteSnapshot = null;
        await ClientHost.Until(() => client.Configuration["Billing:Greeting"] == "three", Soon, "the valid snapshot");
        Assert.Equal(ConfigurationServicePairState.Healthy, client.Status().State);
    }

    [Fact]
    public async Task Check3_data_that_breaks_the_path_rules_is_rejected_and_accepted_again_once_fixed()
    {
        var key = await DefineAsync("Mail");
        await CommitAsync(await SetAsync(key, Pair11, "good"));
        await using var client = await new ClientHost(_router).AddHostPair(more: o => o.FallbackPollInterval = TimeSpan.FromSeconds(1)).StartAsync();
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");

        // a server-side bug: a colliding key written past the API rule
        var below = Def("Mail.From");
        await using (var uow = await _w.Db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.AddDefinitionAsync(below);
            await uow.CommitAsync();
        }
        await _w.Env.ApplyAsync(OperationRequest.Create(below.Id, Pair11, J("\"bad\"")));
        await ClientHost.Until(() => client.Status().State == ConfigurationServicePairState.Degraded, Soon, "the rejection");
        Assert.Equal(("good", null), (client.Configuration["Mail"], client.Configuration["Mail:From"]));
        Assert.Contains(client.Logs.Lines, l => l.StartsWith("ConfigurationService.Client|Warning") && l.Contains("Mail.From") && !l.Contains("bad"));
        var fresh = Assert.Throws<ConfigurationServiceClientException>(() => new ClientHost(_router).AddHostPair());
        Assert.Equal(ConfigurationServiceErrorKind.InvalidSnapshot, fresh.Kind);
        Assert.Contains("Mail.From", fresh.Message);

        await _w.Env.ApplyAsync(OperationRequest.Delete(below.Id, Pair11, (await _w.Env.GetAsync(below, Pair11))!.RowVersion));
        await ClientHost.Until(() => client.Status().State == ConfigurationServicePairState.Healthy, Soon, "recovery");
    }

    [Fact]
    public async Task Check3_a_new_epoch_after_a_restore_is_accepted()
    {
        var key = await DefineAsync("Billing.Greeting");
        await CommitAsync(await SetAsync(key, Pair11, "before"));
        await using var client = await new ClientHost(_router).AddHostPair().StartAsync();
        await ClientHost.Until(() => client.Status().SseConnected, Soon, "the change stream");
        var oldRevision = client.Status().Revision!;

        var rotated = await EpochRotation.RotateAsync(_w.Db.Api);
        await ClientHost.Until(() => client.Status().Revision!.StartsWith(rotated.Epoch.ToString(), StringComparison.Ordinal), Soon, "the new epoch");
        Assert.False(oldRevision.StartsWith(rotated.Epoch.ToString(), StringComparison.Ordinal));
        Assert.Equal(("before", ConfigurationServicePairState.Healthy), (client.Configuration["Billing:Greeting"], client.Status().State));

        await CommitAsync(await SetAsync(key, Pair11, "after"));
        await ClientHost.Until(() => client.Configuration["Billing:Greeting"] == "after", Soon, "a change in the new epoch");
    }

    // ------------------------------------------------------------------ check 4

    private sealed class Two
    {
        public string A { get; set; } = "-";
        public string B { get; set; } = "-";
    }

    private async Task SetActiveAsync(Guid serviceAccountId, bool active)
    {
        var url = $"/v1/admin/registry/service-accounts/{serviceAccountId}";
        var current = (await (await Admin.GetAsync(url)).JsonAsync())!;
        var response = await Admin.PostJsonAsync(url + (active ? ":activate" : ":deactivate"), new JsonObject(), ("If-Match", $"\"{(long)current["version"]!}\""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Check4_two_pairs_are_isolated_and_group_saves_and_rollbacks_arrive_as_whole_snapshots()
    {
        var a = await DefineAsync("Group.A");
        var b = await DefineAsync("Group.B");
        await CommitAsync(await SetAsync(a, Pair11, "a1"), await SetAsync(b, Pair11, "b1"), await SetAsync(a, Pair22, "x1"), await SetAsync(b, Pair22, "y1"));

        await using var client = new ClientHost(_router);
        client.Builder.AddConfigurationServicePair("one", "One", client.Connect("sa-app1-t1")).BindOptions<Two>("Group");
        client.Builder.AddConfigurationServicePair("two", "Two", client.Connect("sa-app2-t2")).BindOptions<Two>("Group");
        await client.StartAsync();
        var monitor = client.Services.GetRequiredService<IOptionsMonitor<Two>>();
        var seen = new ConcurrentQueue<(string? Pair, string A, string B)>();
        monitor.OnChange((v, name) => seen.Enqueue((name, v.A, v.B)));
        await ClientHost.Until(() => client.Status("one").SseConnected && client.Status("two").SseConnected, Soon, "both change streams");

        // isolation: own values, own options, own credentials, nothing in the host configuration
        Assert.Equal(("a1", "b1", "x1", "y1"), (monitor.Get("one").A, monitor.Get("one").B, monitor.Get("two").A, monitor.Get("two").B));
        Assert.Null(client.Configuration["Group:A"]);
        Assert.Equal("x1", client.Services.GetRequiredKeyedService<IConfiguration>("two")["Group:A"]);
        var bearers = _router.Bearers.ToList();
        Assert.All(bearers, x => Assert.Equal(x.Owner, ClientOf(x.Bearer)));
        Assert.Equal(["sa-app1-t1", "sa-app2-t2"], bearers.Select(x => x.Owner).Distinct().Order());

        var saved = await CommitAsync(await SetAsync(a, Pair11, "a2"), await SetAsync(b, Pair11, "b2"));
        await ClientHost.Until(() => monitor.Get("one").A == "a2", Soon, "the group save");

        var changeSet = (string)saved["changeSetId"]!;
        var request = new JsonObject { ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = changeSet } };
        var plan = (await (await Admin.PostJsonAsync("/v1/admin/rollbacks", request)).JsonAsync())!;
        request["mode"] = "commit";
        request["expectedVersions"] = new JsonArray(plan["items"]!.AsArray().Select(i => (JsonNode)new JsonObject
        {
            ["definitionId"] = i!["definitionId"]!.DeepClone(), ["scope"] = i["scope"]!.DeepClone(), ["version"] = i["current"]!["version"]!.DeepClone(),
        }).ToArray());
        Assert.Equal(HttpStatusCode.OK, (await Admin.PostJsonAsync("/v1/admin/rollbacks", request)).StatusCode);
        await ClientHost.Until(() => monitor.Get("one").A == "a1", Soon, "the rollback");
        // The options cache is refreshed before the OnChange listeners run, so wait for the callback itself.
        await ClientHost.Until(() => seen.Any(x => x is ("one", "a1", "b1")), Soon, "the rollback callback");

        // every notification of pair "one" saw both values of one revision, never a mix; pair "two" saw nothing
        Assert.Equal([("a2", "b2"), ("a1", "b1")], seen.Where(s => s.Pair == "one").Select(s => (s.A, s.B)).Distinct());
        Assert.DoesNotContain(seen, s => s.Pair == "two");
        Assert.Equal(("x1", "y1"), (monitor.Get("two").A, monitor.Get("two").B));
    }

    private static string ClientOf(string jwt) => new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(jwt).GetClaim("client_id").Value;

    [Fact]
    public async Task Check4_deactivating_a_pair_revokes_only_that_pair_and_reactivating_recovers_it()
    {
        var key = await DefineAsync("Group.A");
        await CommitAsync(await SetAsync(key, Pair11, "one-1"), await SetAsync(key, Pair22, "two-1"));
        await using var client = new ClientHost(_router);
        client.Builder.AddConfigurationServicePair("one", "One", client.Connect("sa-app1-t1", o => o.RevokedRetryInterval = TimeSpan.FromSeconds(10)));
        client.Builder.AddConfigurationServicePair("two", "Two", client.Connect("sa-app2-t2"));
        await client.StartAsync();
        var pairs = client.Services.GetRequiredService<IConfigurationServicePairs>();
        await ClientHost.Until(() => client.Status("one").SseConnected && client.Status("two").SseConnected, Soon, "both change streams");

        var watch = Stopwatch.StartNew();
        await SetActiveAsync(_w.SaApp1Tenant1.Id, active: false);
        await ClientHost.Until(() => client.Status("one").State == ConfigurationServicePairState.Revoked, TimeSpan.FromSeconds(15), "revocation");
        output.WriteLine($"deactivation to revoked: {watch.Elapsed.TotalSeconds:0.000} s");
        Assert.Equal(ConfigurationServiceErrorKind.AccessDenied, client.Status("one").LastError);
        Assert.Equal(HealthStatus.Unhealthy, await client.HealthAsync("configuration-service:one"));

        await CommitAsync(await SetAsync(key, ScopeRef.Global(), "global"), await SetAsync(key, Pair11, "one-2"), await SetAsync(key, Pair22, "two-2"));
        await ClientHost.Until(() => pairs.GetConfiguration("two")["Group:A"] == "two-2", Soon, "the change of the other pair");
        Assert.Equal("one-1", pairs.GetConfiguration("one")["Group:A"]);           // revoked: last values, no updates
        Assert.Equal(HealthStatus.Healthy, await client.HealthAsync("configuration-service:two"));

        watch.Restart();
        await SetActiveAsync(_w.SaApp1Tenant1.Id, active: true);
        await ClientHost.Until(() => pairs.GetConfiguration("one")["Group:A"] == "one-2", Recovery, "recovery with the changes made meanwhile");
        output.WriteLine($"reactivation to recovered: {watch.Elapsed.TotalSeconds:0.000} s (revoked retry interval 10 s)");
        await ClientHost.Until(() => client.Status("one") is { State: ConfigurationServicePairState.Healthy, SseConnected: true }, Soon, "a healthy stream");
        Assert.Equal(HealthStatus.Healthy, await client.HealthAsync("configuration-service:one"));
    }
}
