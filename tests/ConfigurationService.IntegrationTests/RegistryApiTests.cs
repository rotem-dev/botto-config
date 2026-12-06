using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Persistence.PostgreSql;
using ConfigurationService.TestSupport;
using Npgsql;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.IntegrationTests;

/// <summary>Admin-managed registry (ADR-0002 Q1, fallback A) end to end over PostgreSQL: permissions, lifecycle, concurrency, audit, immediate effect, sync precedence.</summary>
[Collection("postgres")]
public sealed class RegistryApiTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private ApiHost _api = null!;
    private HttpClient _admin = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _api = _w.StartHost(organizationAuthorization: true, pollIntervalMs: 200, settings: new() { ["Notifications:RegistryRecheckSeconds"] = "300" });   // the periodic re-check is out of the picture
        _adminToken = _w.Identity.Admin();
        _admin = _api.Client(_adminToken);
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    // ------------------------------------------------------------------ helpers

    private async Task<JsonNode> Ok(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var r = await call;
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(expected == r.StatusCode, $"expected {expected} but was {r.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private Task<JsonNode> CreateTenant(string alias, Guid? org = null) =>
        Ok(_admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonObject { ["keycloakOrgId"] = (org ?? Guid.NewGuid()).ToString(), ["alias"] = alias, ["displayName"] = alias.ToUpperInvariant() }), HttpStatusCode.Created);

    private Task<JsonNode> CreateApplication(string clientId) =>
        Ok(_admin.PostJsonAsync("/v1/admin/registry/applications", new JsonObject { ["clientId"] = clientId, ["displayName"] = clientId }), HttpStatusCode.Created);

    private Task<JsonNode> CreateAccount(string clientId, JsonNode app, JsonNode tenant) =>
        Ok(_admin.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject { ["clientId"] = clientId, ["applicationId"] = (string)app["id"]!, ["tenantId"] = (string)tenant["id"]! }), HttpStatusCode.Created);

    private static (string, string) IfMatch(JsonNode entity) => ("If-Match", $"\"{(long)entity["version"]!}\"");

    private Task<HttpResponseMessage> Post(string url, JsonNode entity) => _admin.PostJsonAsync(url, new JsonObject(), IfMatch(entity));

    private static HashSet<string> Codes(JsonNode? problem) => problem!["errors"]?.AsArray().Select(e => (string)e!["code"]!).ToHashSet() ?? [];

    // ------------------------------------------------------------------ permissions

    [Fact]
    public async Task Only_platform_administrators_can_use_the_registry_routes()
    {
        var tenant = await CreateTenant("perm");
        var editor = _api.Client(_w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))));
        var shared = _api.Client(_w.Identity.Human("shared-1", resourceAccess: new() { ["shared-editors"] = new Dictionary<string, object> { ["roles"] = new[] { "editor" } } }));
        var consumer = _api.Client(_w.Identity.Consumer(_w.SaApp1Tenant1.KeycloakClientId));
        var anonymous = _api.Client();
        var id = (string)tenant["id"]!;
        var body = new JsonObject { ["keycloakOrgId"] = Guid.NewGuid().ToString(), ["alias"] = "denied" };

        foreach (var (name, client, expected) in new[] { ("editor", editor, HttpStatusCode.Forbidden), ("shared", shared, HttpStatusCode.Forbidden),
                     ("consumer", consumer, HttpStatusCode.Forbidden), ("anonymous", anonymous, HttpStatusCode.Unauthorized) })
        {
            Assert.True(expected == (await client.GetAsync("/v1/admin/registry/tenants")).StatusCode, name + " list tenants");
            Assert.True(expected == (await client.GetAsync($"/v1/admin/registry/tenants/{id}")).StatusCode, name + " get tenant");
            Assert.True(expected == (await client.GetAsync("/v1/admin/registry/service-accounts")).StatusCode, name + " list accounts");
            Assert.True(expected == (await client.GetAsync("/v1/admin/registry/changes")).StatusCode, name + " changes");
            Assert.True(expected == (await client.PostJsonAsync("/v1/admin/registry/tenants", body)).StatusCode, name + " create tenant");
            Assert.True(expected == (await client.PutJsonAsync($"/v1/admin/registry/tenants/{id}", body, IfMatch(tenant))).StatusCode, name + " update tenant");
            Assert.True(expected == (await client.PostJsonAsync($"/v1/admin/registry/tenants/{id}:deactivate", new JsonObject(), IfMatch(tenant))).StatusCode, name + " deactivate tenant");
            Assert.True(expected == (await client.PostJsonAsync("/v1/admin/registry/applications", new JsonObject { ["clientId"] = "denied" })).StatusCode, name + " create application");
            Assert.True(expected == (await client.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject())).StatusCode, name + " create account");
        }

        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/v1/admin/registry/tenants")).StatusCode);
        var again = await Ok(_admin.GetAsync($"/v1/admin/registry/tenants/{id}"));
        Assert.True((bool)again["active"]!);
        Assert.Equal((long)tenant["version"]!, (long)again["version"]!);   // the denied calls changed nothing
        Assert.Equal(0, await _w.Db.ScalarAsync(_w.Db.Admin, "SELECT count(*) FROM config.tenant WHERE alias = 'denied'"));
    }

    [Fact]
    public async Task Me_advertises_the_registry_capability_to_administrators_only()
    {
        Assert.True((bool)(await Ok(_admin.GetAsync("/v1/admin/me")))["capabilities"]!["manageRegistry"]!);
        var editor = _api.Client(_w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))));
        Assert.False((bool)(await Ok(editor.GetAsync("/v1/admin/me")))["capabilities"]!["manageRegistry"]!);
    }

    // ------------------------------------------------------------------ bootstrap scenario

    [Fact]
    public async Task Bootstrap_register_tenants_application_and_consumer_then_the_consumer_sees_only_its_pair()
    {
        var acme = await CreateTenant("acme");
        var beta = await CreateTenant("beta");
        var billing = await CreateApplication("billing");
        var account = await CreateAccount("billing-acme", billing, acme);
        Assert.Equal("manual", (string)account["source"]!);

        // a registered consumer for another pair does not exist yet: the pair has no account, the client is simply unknown
        var consumer = _api.Client(_w.Identity.Consumer("billing-acme"));
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(_w.Identity.Consumer("billing-beta")).GetAsync("/v1/runtime/configuration")).StatusCode);

        var key = await _w.Env.DefineAsync("Billing.Endpoint");
        var acmePair = ScopeRef.Pair(Guid.Parse((string)billing["id"]!), Guid.Parse((string)acme["id"]!));
        var betaPair = ScopeRef.Pair(Guid.Parse((string)billing["id"]!), Guid.Parse((string)beta["id"]!));
        await _w.Env.ApplyAsync(
            OperationRequest.Create(key.Id, ScopeRef.Global(), J("\"https://default.example\"")),
            OperationRequest.Create(key.Id, acmePair, J("\"https://acme.example\"")),
            OperationRequest.Create(key.Id, betaPair, J("\"https://beta.example\"")));

        var snapshot = await consumer.GetAsync("/v1/runtime/configuration");
        var text = await snapshot.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        var values = JsonNode.Parse(text)!["values"]!.AsArray();
        Assert.Equal("https://acme.example", (string)values.Single(v => (string)v!["key"]! == "Billing.Endpoint")!["value"]!);
        Assert.DoesNotContain("beta.example", text);      // only the billing/acme pair
        Assert.DoesNotContain("default.example", text);   // the pair value wins over the global one

        // the beta pair gets its own consumer afterwards and sees its own value
        await CreateAccount("billing-beta", billing, beta);
        var betaText = await (await _api.Client(_w.Identity.Consumer("billing-beta")).GetAsync("/v1/runtime/configuration")).Content.ReadAsStringAsync();
        Assert.Contains("beta.example", betaText);
        Assert.DoesNotContain("acme.example", betaText);
    }

    // ------------------------------------------------------------------ lifecycle, concurrency, validation

    [Fact]
    public async Task Create_update_deactivate_and_reactivate_with_etags_and_if_match()
    {
        var created = await CreateTenant("life");
        var url = $"/v1/admin/registry/tenants/{(string)created["id"]!}";
        var get = await _admin.GetAsync(url);
        Assert.Equal($"\"{(long)created["version"]!}\"", get.Headers.ETag!.Tag);

        var updated = await Ok(_admin.PutJsonAsync(url, new JsonObject { ["alias"] = "life", ["displayName"] = "Lifecycle" }, IfMatch(created)));
        Assert.Equal("Lifecycle", (string)updated["displayName"]!);
        Assert.True((long)updated["version"]! > (long)created["version"]!);

        var off = await Ok(Post(url + ":deactivate", updated));
        Assert.False((bool)off["active"]!);
        var on = await Ok(Post(url + ":activate", off));
        Assert.True((bool)on["active"]!);

        var list = await Ok(_admin.GetAsync("/v1/admin/registry/tenants?active=true"));
        Assert.Contains(list["items"]!.AsArray(), t => (string)t!["alias"]! == "life");
        var apps = await Ok(_admin.GetAsync("/v1/admin/registry/applications"));
        Assert.NotNull(apps["items"]);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/v1/admin/registry/tenants/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Missing_if_match_is_428_stale_is_409_with_the_current_version_and_nothing_changes()
    {
        var tenant = await CreateTenant("occ");
        var url = $"/v1/admin/registry/tenants/{(string)tenant["id"]!}";
        var put = new JsonObject { ["alias"] = "occ", ["displayName"] = "Changed" };

        Assert.Equal((HttpStatusCode)428, (await _admin.PutJsonAsync(url, put)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await _admin.PostJsonAsync(url + ":deactivate", new JsonObject())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutJsonAsync(url, put, ("If-Match", "\"abc\""))).StatusCode);

        var stale = await _admin.PutJsonAsync(url, put, ("If-Match", "\"987654\""));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var problem = (await stale.JsonAsync())!;
        Assert.Contains("stale_version", Codes(problem));
        Assert.Equal((long)tenant["version"]!, (long)problem["errors"]![0]!["currentVersion"]!);

        var first = await Ok(_admin.PutJsonAsync(url, put, IfMatch(tenant)));
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PutJsonAsync(url, new JsonObject { ["alias"] = "occ", ["displayName"] = "Changed again" }, IfMatch(tenant))).StatusCode);   // the old version is stale now
        Assert.Equal(HttpStatusCode.Conflict, (await Post(url + ":deactivate", tenant)).StatusCode);
        Assert.Equal("Changed", (string)(await Ok(_admin.GetAsync(url)))["displayName"]!);
        Assert.Equal((long)first["version"]!, (long)(await Ok(_admin.GetAsync(url)))["version"]!);
    }

    [Fact]
    public async Task Duplicates_and_invalid_input_give_409_and_field_level_422_without_leaking_other_entries()
    {
        var acme = await CreateTenant("dup-acme");
        var billing = await CreateApplication("dup-billing");
        var account = await CreateAccount("dup-billing-acme", billing, acme);

        var sameOrg = await _admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonObject { ["keycloakOrgId"] = (string)acme["keycloakOrgId"]!, ["alias"] = "another" });
        Assert.Equal(HttpStatusCode.Conflict, sameOrg.StatusCode);
        Assert.Contains("org_id_taken", Codes(await sameOrg.JsonAsync()));
        var sameClient = await _admin.PostJsonAsync("/v1/admin/registry/applications", new JsonObject { ["clientId"] = "dup-billing" });
        Assert.Equal(HttpStatusCode.Conflict, sameClient.StatusCode);

        var otherTenant = await CreateTenant("dup-other");
        // a second client for the same pair is rejected; the body names neither the existing account nor its client id
        var pair = await _admin.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject { ["clientId"] = "dup-second", ["applicationId"] = (string)billing["id"]!, ["tenantId"] = (string)acme["id"]! });
        Assert.Equal(HttpStatusCode.Conflict, pair.StatusCode);
        var pairText = await pair.Content.ReadAsStringAsync();
        Assert.Contains("pair_taken", pairText);
        Assert.DoesNotContain((string)account["id"]!, pairText);
        Assert.DoesNotContain("dup-billing-acme", pairText);
        var dupClient = await _admin.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject { ["clientId"] = "dup-billing-acme", ["applicationId"] = (string)billing["id"]!, ["tenantId"] = (string)otherTenant["id"]! });
        Assert.Equal(HttpStatusCode.Conflict, dupClient.StatusCode);

        // invalid organization id: not a uuid, empty uuid, missing; all at /keycloakOrgId with 422
        foreach (var org in new JsonNode?[] { "not-a-uuid", Guid.Empty.ToString(), null })
        {
            var r = await _admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonObject { ["keycloakOrgId"] = org, ["alias"] = "bad-org" });
            Assert.Equal((HttpStatusCode)422, r.StatusCode);
            var errors = (await r.JsonAsync())!["errors"]!.AsArray();
            Assert.Equal("/keycloakOrgId", (string)errors[0]!["pointer"]!);
            Assert.Equal("invalid_org_id", (string)errors[0]!["code"]!);
        }
        var multi = await _admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonObject { ["keycloakOrgId"] = "x", ["alias"] = "has space" });
        Assert.Equal((HttpStatusCode)422, multi.StatusCode);
        Assert.Equal(["/keycloakOrgId"], (await multi.JsonAsync())!["errors"]!.AsArray().Select(e => (string)e!["pointer"]!));   // type errors are reported first, field by field

        var unknown = await _admin.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject { ["clientId"] = "orphan", ["applicationId"] = Guid.NewGuid().ToString(), ["tenantId"] = (string)acme["id"]! });
        Assert.Equal((HttpStatusCode)422, unknown.StatusCode);
        Assert.Contains("unknown_application", Codes(await unknown.JsonAsync()));
        Assert.Equal((HttpStatusCode)422, (await _admin.PostJsonAsync("/v1/admin/registry/service-accounts", new JsonObject { ["clientId"] = "orphan", ["applicationId"] = "nope", ["tenantId"] = (string)acme["id"]! })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonArray())).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await _admin.PutJsonAsync($"/v1/admin/registry/tenants/{(string)acme["id"]!}", new JsonObject { ["keycloakOrgId"] = Guid.NewGuid().ToString(), ["alias"] = "dup-acme" }, IfMatch(acme))).StatusCode);   // immutable identity
    }

    [Fact]
    public async Task Registry_responses_and_logs_carry_no_tokens_or_configuration_values()
    {
        var key = await _w.Env.DefineAsync("Hidden.Key");
        await _w.Env.ApplyAsync(OperationRequest.Create(key.Id, ScopeRef.Global(), J("\"top-secret-value\"")));
        var tenant = await CreateTenant("quiet");
        var texts = new List<string>
        {
            await (await _admin.GetAsync("/v1/admin/registry/tenants")).Content.ReadAsStringAsync(),
            await (await _admin.GetAsync("/v1/admin/registry/changes")).Content.ReadAsStringAsync(),
            await (await _admin.PutJsonAsync($"/v1/admin/registry/tenants/{(string)tenant["id"]!}", new JsonObject(), ("If-Match", "\"987654\""))).Content.ReadAsStringAsync(),
        };
        Assert.All(texts, t => { Assert.DoesNotContain("top-secret-value", t); Assert.DoesNotContain("Hidden.Key", t); Assert.DoesNotContain(_adminToken, t); });
        Assert.DoesNotContain(_api.Logs.Lines, l => l.Contains(_adminToken) || l.Contains("top-secret-value"));
    }

    // ------------------------------------------------------------------ immediate effect

    [Fact]
    public async Task Deactivating_a_service_account_denies_the_consumer_at_once_and_ends_its_open_stream_promptly()
    {
        var acme = await CreateTenant("live");
        var app = await CreateApplication("live-app");
        var account = await CreateAccount("live-app-acme", app, acme);
        var consumer = _api.Client(_w.Identity.Consumer("live-app-acme"));
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);

        await using var stream = await SseClient.ConnectAsync(consumer);
        Assert.NotNull(await stream.NextAsync(TimeSpan.FromSeconds(5)));   // hello

        Assert.Equal(HttpStatusCode.OK, (await Post($"/v1/admin/registry/service-accounts/{(string)account["id"]!}:deactivate", account)).StatusCode);
        // the next request is denied, with no waiting for caches or intervals
        Assert.Equal(HttpStatusCode.Forbidden, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        // the stream ends within a few poll intervals even though the periodic re-check is set to 300 s in this host
        Assert.True(await stream.EndsWithinAsync(TimeSpan.FromSeconds(8)), "the stream must end after the registry change, not after the periodic re-check");
    }

    [Fact]
    public async Task Deactivating_the_tenant_or_application_denies_the_consumer_and_reactivation_restores_it()
    {
        var acme = await CreateTenant("flip");
        var app = await CreateApplication("flip-app");
        await CreateAccount("flip-app-acme", app, acme);
        var consumer = _api.Client(_w.Identity.Consumer("flip-app-acme"));
        var tenantUrl = $"/v1/admin/registry/tenants/{(string)acme["id"]!}";

        var off = await Ok(Post(tenantUrl + ":deactivate", acme));
        Assert.Equal(HttpStatusCode.Forbidden, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        var on = await Ok(Post(tenantUrl + ":activate", off));
        Assert.Equal(HttpStatusCode.OK, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);

        var appUrl = $"/v1/admin/registry/applications/{(string)app["id"]!}";
        await Ok(Post(appUrl + ":deactivate", app));
        Assert.Equal(HttpStatusCode.Forbidden, (await consumer.GetAsync("/v1/runtime/configuration")).StatusCode);
        Assert.NotNull(on);
    }

    [Fact]
    public async Task Rebinding_a_service_account_moves_the_consumer_to_the_new_pair()
    {
        var acme = await CreateTenant("move-a");
        var beta = await CreateTenant("move-b");
        var app = await CreateApplication("move-app");
        var account = await CreateAccount("move-app-a", app, acme);
        var consumer = _api.Client(_w.Identity.Consumer("move-app-a"));
        var key = await _w.Env.DefineAsync("Move.Key");
        await _w.Env.ApplyAsync(
            OperationRequest.Create(key.Id, ScopeRef.Pair(Guid.Parse((string)app["id"]!), Guid.Parse((string)acme["id"]!)), J("\"a\"")),
            OperationRequest.Create(key.Id, ScopeRef.Pair(Guid.Parse((string)app["id"]!), Guid.Parse((string)beta["id"]!)), J("\"b\"")));
        Assert.Contains("\"a\"", await (await consumer.GetAsync("/v1/runtime/configuration")).Content.ReadAsStringAsync());

        await Ok(_admin.PutJsonAsync($"/v1/admin/registry/service-accounts/{(string)account["id"]!}", new JsonObject { ["tenantId"] = (string)beta["id"]! }, IfMatch(account)));
        var text = await (await consumer.GetAsync("/v1/runtime/configuration")).Content.ReadAsStringAsync();
        Assert.Contains("\"b\"", text);
        Assert.DoesNotContain("\"a\"", text);
    }

    // ------------------------------------------------------------------ audit

    [Fact]
    public async Task Changes_are_audited_with_actor_time_before_and_after_and_the_audit_table_is_append_only()
    {
        var tenant = await CreateTenant("audit");
        var url = $"/v1/admin/registry/tenants/{(string)tenant["id"]!}";
        var updated = await Ok(_admin.PutJsonAsync(url, new JsonObject { ["alias"] = "audit", ["displayName"] = "Audited" }, IfMatch(tenant)));
        await Ok(Post(url + ":deactivate", updated));

        var page = await Ok(_admin.GetAsync($"/v1/admin/registry/changes?entityType=tenant&entityId={(string)tenant["id"]!}"));
        var items = page["items"]!.AsArray();
        Assert.Equal(["deactivate", "update", "create"], items.Select(i => (string)i!["op"]!));
        var upd = items[1]!;
        Assert.Equal("admin-1", (string)upd["actor"]!["sub"]!);
        Assert.Equal("manual", (string)upd["source"]!);
        Assert.Equal("AUDIT", (string)upd["before"]!["displayName"]!);
        Assert.Equal("Audited", (string)upd["after"]!["displayName"]!);
        Assert.True(DateTime.TryParse((string)upd["createdUtc"]!, out var at) && Math.Abs((DateTime.UtcNow - at.ToUniversalTime()).TotalMinutes) < 5);
        Assert.Null(items[2]!["before"]);

        var paged = await Ok(_admin.GetAsync("/v1/admin/registry/changes?limit=1"));
        Assert.Single(paged["items"]!.AsArray());
        Assert.NotNull(paged["nextCursor"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/v1/admin/registry/changes?entityType=bogus")).StatusCode);
        foreach (var bad in new[] { "/v1/admin/registry/tenants?active=maybe", "/v1/admin/registry/applications?active=1x", "/v1/admin/registry/service-accounts?active=yes",
                                    "/v1/admin/registry/changes?limit=0", "/v1/admin/registry/changes?limit=201", "/v1/admin/registry/changes?limit=-5" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(bad)).StatusCode);

        // the API role can append and read, never rewrite history
        await using var conn = await _w.Db.Api.OpenConnectionAsync();
        foreach (var sql in new[] { "UPDATE config.registry_change SET actor_sub = 'x'", "DELETE FROM config.registry_change" })
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
        }
    }

    [Fact]
    public async Task Registry_changes_bump_the_configuration_revision_and_are_counted_in_metrics()
    {
        var before = await _w.Db.ScalarAsync(_w.Db.Admin, "SELECT revision FROM config.config_revision");
        var t = await CreateTenant("metrics");
        Assert.Equal(before + 1, await _w.Db.ScalarAsync(_w.Db.Admin, "SELECT revision FROM config.config_revision"));
        Assert.Equal(before + 1, (long)t["version"]!);
        await Post($"/v1/admin/registry/tenants/{(string)t["id"]!}:deactivate", t);
        await _admin.PostJsonAsync("/v1/admin/registry/tenants", new JsonObject());   // a rejected change
        var metrics = await (await _api.Client().GetAsync("/metrics")).Content.ReadAsStringAsync();
        Assert.Contains("configuration_registry_changes{entity=\"tenant\",op=\"create\"}", metrics);
        Assert.Contains("configuration_registry_changes{entity=\"tenant\",op=\"deactivate\"}", metrics);
        Assert.Contains("configuration_registry_rejected", metrics);
    }

    // ------------------------------------------------------------------ manual vs sync

    private sealed class FakeSource : IRegistrySource
    {
        public RegistrySnapshot Snapshot { get; set; } = new([], [], []);
        public Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
    }

    [Fact]
    public async Task Sync_leaves_manual_entries_alone_reports_conflicts_and_can_run_next_to_the_admin_registry()
    {
        var acme = await CreateTenant("sync-acme");
        var billing = await CreateApplication("sync-billing");
        var account = await CreateAccount("sync-billing-acme", billing, acme);
        var otherOrg = Guid.NewGuid();
        var source = new FakeSource
        {
            Snapshot = new RegistrySnapshot(
                [new(Guid.Parse((string)acme["keycloakOrgId"]!), "sync-acme-renamed", "From Keycloak"), new(otherOrg, "sync-beta", "Beta")],
                [new("sync-billing", "From Keycloak"), new("sync-reports", "Reports")],
                [new("sync-billing-acme", "sync-reports", otherOrg)]),
        };
        var sync = new RegistrySyncService(_w.Db.ApiStore, source, _w.Db.ApiStore, new PostgreSqlJobLock(_w.Db.Api), new SystemClock());
        // the world holds sync-sourced fixture rows that this source does not list; the first run is forced like in the sync test
        var run = await sync.RunAsync(force: true);
        Assert.True(run.Succeeded);
        Assert.Equal(2, run.Conflicts!.Count);   // renamed alias of a manual tenant; same client id bound elsewhere

        await using (var read = await _w.Db.ApiStore.BeginReadAsync())
        {
            var t = (await read.Reader.GetTenantAsync(Guid.Parse((string)acme["id"]!)))!;
            Assert.Equal(("sync-acme", "SYNC-ACME", RegistrySource.Manual), (t.Alias, t.DisplayName, t.Source));
            var a = (await read.Reader.GetServiceAccountAsync(Guid.Parse((string)account["id"]!)))!;
            Assert.Equal((Guid.Parse((string)billing["id"]!), Guid.Parse((string)acme["id"]!), true), (a.ApplicationId, a.TenantId, a.Active));
            Assert.Equal(RegistrySource.Sync, (await read.Reader.GetTenantByOrgIdAsync(otherOrg))!.Source);
        }

        var status = (await Ok(_admin.GetAsync("/v1/admin/registry/sync-status")))!;
        Assert.Equal(2, (int)status["lastRun"]!["conflicts"]!);
        Assert.Contains(status["lastRun"]!["conflictDetails"]!.AsArray(), c => (string)c!["identifier"]! == "sync-billing-acme" && (string)c["reason"]! == "binding_differs_from_manual_entry");
        Assert.True((int)status["registry"]!["manualTenants"]! >= 1);

        // a later run in which Keycloak no longer lists the manual rows does not deactivate them
        source.Snapshot = new RegistrySnapshot([new(otherOrg, "sync-beta", "Beta")], [new("sync-reports", "Reports")], []);
        var second = await sync.RunAsync();
        Assert.True(second.Succeeded);
        Assert.Equal(0, second.Deactivated);
        Assert.Equal(HttpStatusCode.OK, (await _api.Client(_w.Identity.Consumer("sync-billing-acme")).GetAsync("/v1/runtime/configuration")).StatusCode);

        // sync writes are audited under the system actor
        var changes = await Ok(_admin.GetAsync("/v1/admin/registry/changes?limit=200"));
        Assert.Contains(changes["items"]!.AsArray(), c => (string)c!["actor"]!["sub"]! == "system:registry-sync" && (string)c["source"]! == "sync");
    }
}
