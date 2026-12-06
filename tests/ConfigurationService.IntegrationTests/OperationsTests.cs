using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Jobs;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Persistence.PostgreSql;
using static ConfigurationService.TestSupport.Builders;
using ConfigurationService.TestSupport;

namespace ConfigurationService.IntegrationTests;

/// <summary>Logging hygiene, metrics, the job host and the registry sync (M7).</summary>
[Collection("postgres")]
public sealed class OperationsTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    public async Task InitializeAsync() => _w = await World.CreateAsync(fx);
    public async Task DisposeAsync() => await _w.DisposeAsync();

    // ------------------------------------------------------------------ logs never contain values or tokens

    [Fact]
    public async Task Logs_never_contain_setting_values_or_tokens_across_success_failure_denial_and_streaming()
    {
        const string Secret = "SENTINEL-VALUE-7d2f91c4";
        var host = _w.StartHost(organizationAuthorization: true);
        var admin = _w.Identity.Admin();
        var editorToken = _w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor")));
        var consumerToken = _w.Identity.Consumer("sa-app1-t1");
        var expired = _w.Identity.Mint(new() { ["resource_access"] = new Dictionary<string, object> { [TestIdentity.Audience] = new Dictionary<string, object> { ["roles"] = new[] { "platform-admin" } } } },
            expires: DateTime.UtcNow.AddMinutes(-30), notBefore: DateTime.UtcNow.AddMinutes(-40));
        var tokens = new[] { admin, editorToken, consumerToken, expired };

        var a = host.Client(admin);
        var def = await a.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "Log.Key", ["type"] = "text", ["userEditable"] = true, ["validation"] = new JsonObject { ["maxLength"] = 40 } });
        var defJson = (await def.JsonAsync())!;
        var k = Builders.Def("Log.Key") with { Id = Guid.Parse((string)defJson["id"]!) };
        var ok = await a.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(k, ScopeRef.Global(), Secret)));
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var tooLong = await a.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.UpdateOp(k, ScopeRef.Global(), Secret + new string('x', 60), (await _w.Env.GetAsync(k, ScopeRef.Global()))!.RowVersion)));   // 422 containing the value in the request
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        var stale = await a.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.UpdateOp(k, ScopeRef.Global(), Secret, 999)));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await host.Client(editorToken).PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(k, ScopeRef.Global(), Secret)));          // forbidden
        await host.Client(expired).GetAsync("/v1/admin/me");                                                                                         // 401
        await host.Client("garbage").GetAsync("/v1/admin/me");
        await a.PostAsync("/v1/admin/change-sets", new StringContent("{ \"note\": \"" + Secret + "\" ", System.Text.Encoding.UTF8, "application/json"));  // malformed JSON containing the value
        await a.GetAsync("/v1/admin/settings?search=" + Secret);
        await host.Client(consumerToken).GetAsync("/v1/runtime/configuration");
        await using (var sse = await SseClient.ConnectAsync(host.Client(consumerToken))) await sse.NextAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(1500);   // let the dispatcher log a few polls

        var lines = host.Logs.Lines.ToArray();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            Assert.DoesNotContain(Secret, line);
            foreach (var t in tokens)
            {
                Assert.DoesNotContain(t, line);
                Assert.DoesNotContain(t.Split('.')[1], line);   // not even the payload part
                Assert.DoesNotContain(t.Split('.')[2], line);   // nor the signature
            }
            Assert.DoesNotContain("Bearer ey", line);
        }
    }

    // ------------------------------------------------------------------ metrics

    [Fact]
    public async Task Metrics_expose_commits_authorization_failures_and_delivery_latency_without_values()
    {
        var key = await _w.Env.DefineAsync("Metric.Key");
        var host = _w.StartHost(pollIntervalMs: 200);
        await using var sse = await SseClient.ConnectAsync(host.Client(_w.Identity.Consumer("sa-app1-t1")));
        await sse.NextAsync(TimeSpan.FromSeconds(3));
        var admin = host.Client(_w.Identity.Admin());
        const string Secret = "METRIC-SENTINEL-55aa";
        await admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(key, ScopeRef.Pair(_w.A1.Id, _w.T1.Id), Secret)));
        await host.Client(_w.Identity.Consumer("sa-app1-t1")).GetAsync("/v1/admin/me");   // 403
        await host.Client().GetAsync("/v1/admin/me");                                     // 401
        await sse.NextAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(300);

        var text = await (await host.Client().GetAsync("/metrics")).Content.ReadAsStringAsync();
        Assert.Contains("configuration_commits{kind=\"edit\"}", text);
        Assert.Contains("configuration_authz_failures{reason=\"unauthenticated\"}", text);
        Assert.Contains("configuration_authz_failures{reason=\"no_permission\"}", text);
        Assert.Contains("configuration_delivery_latency_count", text);
        Assert.Contains("configuration_revision_polls", text);
        Assert.DoesNotContain(Secret, text);
    }

    // ------------------------------------------------------------------ job host

    [Fact]
    public async Task Retention_job_entry_point_prunes_old_history_and_keeps_live_values_and_recent_history()
    {
        var k = await _w.Env.DefineAsync("Old.Key");
        _w.Env.Clock.UtcNow = DateTime.UtcNow.AddYears(-3);
        var old = await _w.Env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"old\"")));
        _w.Env.Clock.UtcNow = DateTime.UtcNow;
        var row = (await _w.Env.GetAsync(k, ScopeRef.Global()))!;
        var recent = await _w.Env.ApplyAsync(OperationRequest.Update(k.Id, ScopeRef.Global(), J("\"new\""), row.RowVersion));

        var exit = await JobRunner.RunAsync(["--job", "retention", $"--ConnectionStrings:Retention={_w.Db.RetentionConnectionString}"]);
        Assert.Equal(0, exit);

        await using var read = await _w.Db.ApiStore.BeginReadAsync();
        Assert.Null(await read.Reader.GetChangeSetAsync(old.Id));
        Assert.NotNull(await read.Reader.GetChangeSetAsync(recent.Id));
        Assert.Equal("new", (string)(await read.Reader.GetValueAsync(k.Id, ScopeRef.Global()))!.Value!);   // live value untouched
    }

    [Fact]
    public async Task Job_host_rejects_unknown_jobs_and_missing_connection_strings()
    {
        Assert.Equal(2, await JobRunner.RunAsync(["--job", "explode"]));
        Assert.Equal(1, await JobRunner.RunAsync(["--job", "retention"]));   // no connection string: fails, exit code 1
    }

    // ------------------------------------------------------------------ registry sync (Q1 B)

    private sealed class FakeSource : IRegistrySource
    {
        public RegistrySnapshot? Snapshot { get; set; }
        public bool Fail { get; set; }
        public Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default) => Fail ? throw new HttpRequestException("keycloak down") : Task.FromResult(Snapshot!);
    }

    private RegistrySyncService Sync(FakeSource source) => new(_w.Db.ApiStore, source, _w.Db.ApiStore, new PostgreSqlJobLock(_w.Db.Api), new SystemClock());

    [Fact]
    public async Task Registry_sync_keeps_ids_stable_deactivates_removed_items_and_survives_a_keycloak_outage()
    {
        var org = Guid.NewGuid();
        var source = new FakeSource
        {
            Snapshot = new RegistrySnapshot([new(org, "acme", "Acme")], [new("billing", "Billing")], [new("billing-acme", "billing", org)]),
        };
        var sync = Sync(source);
        // the world is pre-seeded with fixture registry rows that Keycloak does not list: that is a mass deactivation, so the first run is forced (M3)
        var first = await sync.RunAsync(force: true);
        Assert.True(first.Succeeded);
        Assert.Equal((1, 1, 1), (first.Tenants, first.Applications, first.ServiceAccounts));

        var host = _w.StartHost();
        // the synced service account is immediately a working consumer; the pair resolves to the synced tenant and application
        var consumer = host.Client(_w.Identity.Consumer("billing-acme"));
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);

        await using (var read = await _w.Db.ApiStore.BeginReadAsync())
        {
            var t = (await read.Reader.GetTenantByOrgIdAsync(org))!;
            var again = await sync.RunAsync();
            Assert.True(again.Succeeded);
            Assert.Equal(t.Id, (await (await _w.Db.ApiStore.BeginReadAsync()).Reader.GetTenantByOrgIdAsync(org))!.Id);   // ids are stable across runs
        }

        // Keycloak outage: nothing changes, the failure is recorded, existing mappings keep working
        source.Fail = true;
        var failed = await sync.RunAsync();
        Assert.False(failed.Succeeded);
        Assert.Equal("source_unavailable", failed.ErrorCode);
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        var admin = host.Client(_w.Identity.Admin());
        var status = (await (await admin.GetAsync("/v1/admin/registry/sync-status")).JsonAsync())!;
        Assert.False((bool)status["lastRun"]!["succeeded"]!);
        Assert.Equal("source_unavailable", (string)status["lastRun"]!["errorCode"]!);

        // an ambiguous source (two clients for one pair) never half-applies
        source.Fail = false;
        source.Snapshot = new RegistrySnapshot([new(org, "acme", "Acme")], [new("billing", "Billing")], [new("billing-acme", "billing", org), new("billing-acme-2", "billing", org)]);
        Assert.Equal("ambiguous_source", (await sync.RunAsync()).ErrorCode);
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);

        // removal in Keycloak deactivates (never deletes); the consumer is denied from the next request
        source.Snapshot = new RegistrySnapshot([new(org, "acme", "Acme")], [new("billing", "Billing")], []);
        // losing the only pair client is 100% of its entity type: the per-type guard blocks it until an operator confirms (N4)
        var blocked = await sync.RunAsync();
        Assert.Equal("mass_deactivation_blocked", blocked.ErrorCode);
        Assert.Equal(["service_accounts"], blocked.BlockedEntityTypes);
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        var removed = await sync.RunAsync(force: true);
        Assert.True(removed.Succeeded);
        Assert.Equal(1, removed.Deactivated);
        Assert.Equal(HttpStatusCode.Forbidden, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        await using var check = await _w.Db.ApiStore.BeginReadAsync();
        var account = (await check.Reader.GetServiceAccountByClientAsync("billing-acme"))!;
        Assert.False(account.Active);
        Assert.True((await check.Reader.GetTenantByOrgIdAsync(org))!.Active);
    }

    [Fact]
    public async Task Registry_sync_does_not_run_concurrently()
    {
        var source = new FakeSource { Snapshot = new RegistrySnapshot([], [], []) };
        await using var held = await new PostgreSqlJobLock(_w.Db.Api).TryAcquireAsync("registry-sync");
        var run = await Sync(source).RunAsync();
        Assert.False(run.Ran);
    }
}
