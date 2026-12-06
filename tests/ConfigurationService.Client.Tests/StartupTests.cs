using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using static ConfigurationService.Client.Tests.Snapshots;

namespace ConfigurationService.Client.Tests;

public sealed class GreetingOptions
{
    public string Greeting { get; set; } = "default";
    public int Retries { get; set; } = 3;
}

/// <summary>Registration and the first snapshot (ADR-0004 (d), (f) and owner decisions 8 and 10).</summary>
public sealed class StartupTests
{
    [Fact]
    public async Task The_host_configuration_holds_the_values_before_build_and_options_bind()
    {
        await using var h = new Harness();
        h.Server.Publish(7, Text("App.Greeting", "hi"), Entry("App.Retries", "number", "5"));
        h.Builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Local"] = "kept", ["App:Greeting"] = "local" });
        h.Add();
        Assert.Equal("hi", h.Builder.Configuration["App:Greeting"]);   // before Build, and over earlier sources
        Assert.Equal("kept", h.Builder.Configuration["Local"]);
        h.Builder.Services.Configure<GreetingOptions>(h.Builder.Configuration.GetSection("App"));
        await h.StartAsync();

        var options = h.Host.Services.GetRequiredService<IOptionsMonitor<GreetingOptions>>().CurrentValue;
        Assert.Equal(("hi", 5), (options.Greeting, options.Retries));
        Assert.Equal([""], h.Pairs.Names);
        Assert.Equal("hi", h.Pairs.GetConfiguration("")["App:Greeting"]);
        Assert.Null(h.Pairs.GetConfiguration("")["Local"]);            // the pair's settings only
        Assert.Equal($"{Epoch}.7", h.Status().Revision);
        Assert.Throws<KeyNotFoundException>(() => h.Pairs.GetStatus("nope"));

        var get = h.Server.Calls(Route.Snapshot)[0];
        Assert.Equal(("token-1", null), (get.Bearer, get.IfNoneMatch));
        Assert.Contains($"client_secret={Harness.Secret}", h.Server.Calls(Route.Token)[0].Form);
    }

    [Theory]
    [InlineData("""["remote"]""", "remote", "local1")]
    [InlineData("[]", "local0", "local1")]
    public void A_list_in_the_service_is_merged_entry_by_entry_with_a_local_one(string value, string first, string second)
    {
        var h = new Harness();
        h.Server.Publish(1, Entry("Mail.Allow", "list", value));
        h.Builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Mail:Allow:0"] = "local0", ["Mail:Allow:1"] = "local1" });
        h.Add();
        Assert.Equal((first, second), (h.Builder.Configuration["Mail:Allow:0"], h.Builder.Configuration["Mail:Allow:1"]));
    }

    [Fact]
    public async Task Pair_lookups_ignore_case_while_keyed_services_need_the_exact_name()
    {
        await using var h = new Harness();
        h.Builder.AddConfigurationServicePair("Acme", "Acme", h.Configure());
        await h.StartAsync();
        Assert.Equal(["Acme"], h.Pairs.Names);
        Assert.Equal("Acme", h.Pairs.GetStatus("ACME").PairName);
        Assert.Equal("hello", h.Pairs.GetConfiguration("acme")["Greeting"]);
        Assert.NotNull(h.Host.Services.GetKeyedService<IConfiguration>("Acme"));
        Assert.Null(h.Host.Services.GetKeyedService<IConfiguration>("acme"));
    }

    [Fact]
    public void A_second_host_pair_or_a_mix_with_named_pairs_is_refused_at_registration()
    {
        var h = new Harness().Add();
        Assert.Throws<InvalidOperationException>(() => h.Add());
        Assert.Throws<InvalidOperationException>(() => h.Builder.AddConfigurationServicePair("acme", "Acme", h.Configure()));

        var named = new Harness();
        named.Builder.AddConfigurationServicePair("acme", "Acme", named.Configure());
        Assert.Throws<InvalidOperationException>(() => named.Add());
        Assert.Throws<InvalidOperationException>(() => named.Builder.AddConfigurationServicePair("ACME", "Acme", named.Configure()));
        foreach (var bad in new[] { "", "a b", "a:b", "ä", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => named.Builder.AddConfigurationServicePair(bad, "Acme", named.Configure()));
        named.Builder.AddConfigurationServicePair(new string('a', 64), "Acme", named.Configure());
        Assert.Equal(2, named.Server.Calls(Route.Snapshot).Count);     // refused registrations load nothing
    }

    private static async Task<(ConfigurationServiceClientException Error, TimeSpan Took)> FailStartup(Harness h, TimeSpan limit)
    {
        var start = h.Time.GetUtcNow();
        var registration = Task.Run(() => h.Add());
        await h.AdvanceUntil(() => registration.IsCompleted, limit, "the startup failure", stepMs: 250);
        var error = await Assert.ThrowsAsync<ConfigurationServiceClientException>(() => registration);
        return (error, h.Time.GetUtcNow() - start);
    }

    [Fact]
    public async Task Transient_failures_are_retried_with_backoff_until_the_startup_timeout()
    {
        var h = new Harness();
        h.Server.OnSnapshot = _ => throw new HttpRequestException(HttpRequestError.ConnectionError);
        var (error, took) = await FailStartup(h, TimeSpan.FromSeconds(40));
        Assert.Equal((ConfigurationServiceErrorKind.Network, ""), (error.Kind, error.PairName));
        Assert.InRange(took.TotalSeconds, 30, 32);
        var calls = h.Server.Calls(Route.Snapshot);
        var gaps = calls.Zip(calls.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).ToList();
        double[] expected = [1, 2, 4, 5, 5, 5, 5];
        Assert.Equal(expected.Length, gaps.Count);
        foreach (var (gap, want) in gaps.Zip(expected)) Assert.InRange(gap, want, want + 0.5);
        Assert.Null(h.Builder.Configuration["Greeting"]);
    }

    [Fact]
    public async Task Startup_succeeds_when_the_service_comes_back_in_time()
    {
        var h = new Harness();
        var failures = 3;
        h.Server.OnToken = () => failures-- > 0 ? FakeServer.Status(HttpStatusCode.BadGateway) : null;
        var registration = Task.Run(() => h.Add());
        await h.AdvanceUntil(() => registration.IsCompleted, TimeSpan.FromSeconds(20), stepMs: 250);
        await registration;
        Assert.Equal("hello", h.Builder.Configuration["Greeting"]);
    }

    [Fact]
    public async Task Retry_after_delays_the_next_startup_attempt()
    {
        var h = new Harness();
        var first = true;
        h.Server.OnSnapshot = _ =>
        {
            if (!first) return null;
            first = false;
            return FakeServer.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(12));
        };
        var registration = Task.Run(() => h.Add());
        await h.AdvanceUntil(() => registration.IsCompleted, TimeSpan.FromSeconds(20), stepMs: 250);
        await registration;
        var calls = h.Server.Calls(Route.Snapshot);
        Assert.InRange((calls[1].At - calls[0].At).TotalSeconds, 12, 13);
    }

    [Fact]
    public async Task A_hanging_request_is_a_timeout()
    {
        var h = new Harness();
        h.Server.SnapshotDelay = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct);
        var (error, took) = await FailStartup(h, TimeSpan.FromSeconds(40));
        Assert.Equal(ConfigurationServiceErrorKind.Timeout, error.Kind);
        Assert.InRange(took.TotalSeconds, 30, 32);
        var calls = h.Server.Calls(Route.Snapshot);
        Assert.InRange((calls[1].At - calls[0].At).TotalSeconds, 11, 11.5);   // 10 s request timeout, then 1 s backoff
    }

    /// <summary>The failure of a registration that must not wait: the fake clock never moves.</summary>
    private static async Task<ConfigurationServiceClientException> FailAtOnce(Harness h) =>
        await Assert.ThrowsAsync<ConfigurationServiceClientException>(() => Task.Run(() => h.Add()).WaitAsync(TimeSpan.FromSeconds(10)));

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_refused_token_request_fails_startup_at_once(int status)
    {
        var h = new Harness();
        h.Server.OnToken = () => FakeServer.Status((HttpStatusCode)status);
        var error = await FailAtOnce(h);
        Assert.Equal(ConfigurationServiceErrorKind.TokenRefused, error.Kind);
        Assert.Single(h.Server.Calls(Route.Token));
        Assert.Empty(h.Server.Calls(Route.Snapshot));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task An_api_refusal_is_retried_once_with_a_fresh_token_then_is_definite(int status)
    {
        var h = new Harness();
        h.Server.OnSnapshot = _ => FakeServer.Status((HttpStatusCode)status);
        var error = await FailAtOnce(h);
        Assert.Equal(ConfigurationServiceErrorKind.AccessDenied, error.Kind);
        Assert.Equal(["token-1", "token-2"], h.Server.Calls(Route.Snapshot).Select(c => c.Bearer));
        Assert.Equal(2, h.Server.Calls(Route.Token).Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void A_single_api_refusal_recovers_with_the_fresh_token(int status)
    {
        var h = new Harness();
        h.Server.OnSnapshot = c => c.Bearer == "token-1" ? FakeServer.Status((HttpStatusCode)status) : null;
        h.Add();
        Assert.Equal("hello", h.Builder.Configuration["Greeting"]);
    }

    [Fact]
    public async Task A_snapshot_that_breaks_the_path_rules_fails_startup_at_once_naming_the_keys()
    {
        var h = new Harness();
        h.Server.Publish(2, Text("Mail", "v1"), Text("Mail.From", "v2"));
        var error = await FailAtOnce(h);
        Assert.Equal(ConfigurationServiceErrorKind.InvalidSnapshot, error.Kind);
        Assert.Contains("Mail.From", error.Message);
    }

    [Theory]
    [InlineData(404, null)]
    [InlineData(200, "<html>")]
    public async Task An_unusable_answer_is_retried_until_the_startup_timeout(int status, string? body)
    {
        var h = new Harness();
        h.Server.OnSnapshot = _ => FakeServer.Json((HttpStatusCode)status, body ?? "{}");
        var (error, took) = await FailStartup(h, TimeSpan.FromSeconds(40));
        Assert.Equal(ConfigurationServiceErrorKind.InvalidSnapshot, error.Kind);
        Assert.InRange(took.TotalSeconds, 30, 32);
        Assert.True(h.Server.Calls(Route.Snapshot).Count > 5);
    }

    [Fact]
    public async Task The_startup_timeout_is_configurable()
    {
        var h = new Harness();
        h.Server.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.ServiceUnavailable);
        var start = h.Time.GetUtcNow();
        var registration = Task.Run(() => h.Add(o => o.StartupTimeout = TimeSpan.FromSeconds(4)));
        await h.AdvanceUntil(() => registration.IsCompleted, TimeSpan.FromSeconds(10), stepMs: 250);
        var error = await Assert.ThrowsAsync<ConfigurationServiceClientException>(() => registration);
        Assert.Equal(ConfigurationServiceErrorKind.ServerError, error.Kind);
        Assert.InRange((h.Time.GetUtcNow() - start).TotalSeconds, 4, 5);
    }

    [Fact]
    public async Task Two_pairs_share_nothing()
    {
        var h = new Harness("token-acme-");
        var other = new FakeServer(h.Time) { TokenPrefix = "token-beta-" };
        h.Server.Publish(3, Text("Greeting", "for-acme"));
        other.Publish(OtherEpoch, 3, Text("Greeting", "for-beta"), Text("OnlyBeta", "x"));
        h.Builder.AddConfigurationServicePair("acme", "Acme", h.Configure(clientId: "billing-acme", secret: "secret-acme")).BindOptions<GreetingOptions>();
        h.Builder.AddConfigurationServicePair("beta", "Beta", h.Configure(other, "billing-beta", "secret-beta")).BindOptions<GreetingOptions>();
        await h.StartAsync();
        await using var _ = h;
        await Wait.For(() => h.Status("acme").SseConnected && h.Status("beta").SseConnected);

        Assert.Equal(["acme", "beta"], h.Pairs.Names.Order());
        Assert.Null(h.Configuration["Greeting"]);   // the host configuration receives nothing
        var acme = h.Host.Services.GetRequiredKeyedService<IConfiguration>("acme");
        var beta = h.Host.Services.GetRequiredKeyedService<IConfiguration>("beta");
        Assert.Equal(("for-acme", "for-beta", null, "x"), (acme["Greeting"], beta["Greeting"], acme["OnlyBeta"], beta["OnlyBeta"]));

        var monitor = h.Host.Services.GetRequiredService<IOptionsMonitor<GreetingOptions>>();
        Assert.Equal(("for-acme", "for-beta"), (monitor.Get("acme").Greeting, monitor.Get("beta").Greeting));
        Assert.Equal("default", monitor.CurrentValue.Greeting);
        var changes = new List<(string? Name, string Greeting)>();
        monitor.OnChange((value, name) => { lock (changes) changes.Add((name, value.Greeting)); });
        h.Server.Publish(4, Text("Greeting", "acme-2"));
        h.Server.Announce();
        await Wait.For(() => monitor.Get("acme").Greeting == "acme-2");
        // The options cache is refreshed before the OnChange listeners run, so wait for the callback itself.
        await Wait.For(() => { lock (changes) return changes.Count > 0; });
        lock (changes) Assert.Equal([("acme", "acme-2")], changes);
        Assert.Equal("for-beta", monitor.Get("beta").Greeting);

        Assert.All(h.Server.Calls(Route.Snapshot).Concat(h.Server.Calls(Route.Stream)), c => Assert.StartsWith("token-acme-", c.Bearer));
        Assert.All(other.Calls(Route.Snapshot).Concat(other.Calls(Route.Stream)), c => Assert.StartsWith("token-beta-", c.Bearer));
        Assert.All(h.Server.Calls(Route.Token), c => Assert.Contains("client_id=billing-acme&client_secret=secret-acme", c.Form));
        Assert.All(other.Calls(Route.Token), c => Assert.Contains("client_id=billing-beta&client_secret=secret-beta", c.Form));

        // one pair's trouble stays with that pair
        other.OnSnapshot = _ => FakeServer.Status(HttpStatusCode.Forbidden);
        other.Announce();
        other.Publish(5, Text("Greeting", "never"));
        other.Announce();
        await Wait.For(() => h.Status("beta").State == ConfigurationServicePairState.Revoked);
        Assert.Equal(ConfigurationServicePairState.Healthy, h.Status("acme").State);
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, (await h.HealthAsync("configuration-service:acme")).Status);
        var sick = await h.HealthAsync("configuration-service:beta");
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, sick.Status);
        Assert.Contains("configuration-service", sick.Tags);
    }
}
