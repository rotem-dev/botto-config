using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace ConfigurationService.IntegrationTests;

/// <summary>The admin UI additions of ADR-0005 (openapi/v1.yaml): response headers, pairs, key names, filters, creatable scopes and fallback.</summary>
[Collection("postgres")]
public sealed class AdminUiTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private ApiHost _api = null!;
    private HttpClient _admin = null!;
    private HttpClient _editor = null!;        // pair editor of (app1, tenant1) through organization claims
    private const string SharedClient = "shared-editors";

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _api = _w.StartHost(organizationAuthorization: true);
        _admin = _api.Client(_w.Identity.Admin());
        _editor = _api.Client(_w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))));
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    private HttpClient Shared(string role = "shared-role") => _api.Client(_w.Identity.Human("shared-" + role,
        resourceAccess: new() { [SharedClient] = new Dictionary<string, object> { ["roles"] = new[] { role } } }));

    private static async Task<JsonNode> GetJson(HttpClient c, string url)
    {
        var r = await c.GetAsync(url);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{url}: {(int)r.StatusCode}");
        return (await r.JsonAsync())!;
    }

    private async Task Grant(KeyDefinition d, ScopeRef scope, string role = "shared-role")
    {
        var r = await _admin.PostJsonAsync("/v1/admin/shared-grants", new JsonObject
        {
            ["definitionId"] = d.Id, ["scope"] = World.ScopeJson(scope),
            ["role"] = new JsonObject { ["type"] = "client", ["clientId"] = SharedClient, ["name"] = role },
        });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
    }

    // ------------------------------------------------------------------ pairs on /me

    private static (Guid Tenant, Guid Application)[] Pairs(JsonNode me) =>
        me["pairs"]!.AsArray().Select(p => (Guid.Parse((string)p!["tenantId"]!), Guid.Parse((string)p["applicationId"]!))).ToArray();

    [Fact]
    public async Task Me_lists_the_callers_pairs_exactly_as_authorization_resolves_them()
    {
        var admin = await GetJson(_admin, "/v1/admin/me");
        Assert.True(admin.AsObject().ContainsKey("pairs"));
        Assert.Null(admin["pairs"]);                                                     // null = every combination

        Assert.Equal([(_w.T1.Id, _w.A1.Id)], Pairs(await GetJson(_editor, "/v1/admin/me")));

        // a member of both organizations with rights in both: both pairs, ordered by tenant id then application id
        var organizations = TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"));
        foreach (var (k, v) in TestIdentity.Org(_w.T2, (_w.A2.KeycloakClientId, "configuration-editor"), (_w.A1.KeycloakClientId, "configuration-editor"))) organizations[k] = v;
        var both = _api.Client(_w.Identity.Human("editor-both", organization: organizations));
        // (app1, tenant2) has no consumer service account, so authorization does not resolve it and /me does not list it
        var expected = new[] { (_w.T1.Id, _w.A1.Id), (_w.T2.Id, _w.A2.Id) }.OrderBy(p => p.Item1).ThenBy(p => p.Item2).ToArray();
        Assert.Equal(expected, Pairs(await GetJson(both, "/v1/admin/me")));

        // shared grants only: an empty array, whatever the grant scopes are
        var key = await _w.Env.DefineAsync("Pairs.Shared");
        await Grant(key, ScopeRef.Tenant(_w.T1.Id));
        var shared = await GetJson(Shared(), "/v1/admin/me");
        Assert.Equal("sharedEditor", (string)shared["principalType"]!);
        Assert.Empty(shared["pairs"]!.AsArray());

        // a deactivated consumer service account removes the pair on the next request
        await using (var uow = await _w.Db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.UpsertServiceAccountAsync(_w.SaApp1Tenant1 with { Active = false });
            await uow.CommitAsync();
        }
        Assert.Equal([(_w.T2.Id, _w.A2.Id)], Pairs(await GetJson(both, "/v1/admin/me")));
        Assert.Equal(HttpStatusCode.Forbidden, (await _editor.GetAsync("/v1/admin/me")).StatusCode);   // no pair and no grant left
    }

    // ------------------------------------------------------------------ key names in history and rollback preview

    private async Task<string> Commit(HttpClient c, params JsonObject[] ops)
    {
        var r = await c.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(ops));
        Assert.True(r.StatusCode == HttpStatusCode.Created, $"change set: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return (string)(await r.JsonAsync())!["changeSetId"]!;
    }

    private Task<HttpResponseMessage> Preview(HttpClient c, string changeSetId, Guid? definitionId = null)
    {
        var source = new JsonObject { ["changeSetId"] = changeSetId };
        if (definitionId is { } d) source["definitionId"] = d;
        return c.PostJsonAsync("/v1/admin/rollbacks", new JsonObject { ["mode"] = "preview", ["source"] = source });
    }

    private static (string?, string?)[] Named(JsonNode items) => items.AsArray().Select(o => ((string?)o!["name"], (string?)o["type"])).ToArray();

    [Fact]
    public async Task History_and_rollback_preview_name_the_visible_keys_only()
    {
        var visible = await _w.Env.DefineAsync("Names.Visible", Domain.Model.ValueType.Number);
        var second = await _w.Env.DefineAsync("Names.Second");
        var hidden = await _w.Env.DefineAsync("Hush.Internal", userEditable: false);
        var pair = ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
        var mixed = await Commit(_admin, World.CreateOp(visible, pair, 1), World.CreateOp(hidden, pair, "h"));
        await Commit(_editor, World.CreateOp(second, pair, "s"));
        var v = (await _w.Env.GetAsync(visible, pair))!;
        var pairGroup = await Commit(_admin, World.UpdateOp(visible, pair, 2, v.RowVersion), World.UpdateOp(second, pair, "s2", (await _w.Env.GetAsync(second, pair))!.RowVersion));

        // the editor: only visible operations, each named; nothing about the hidden key anywhere
        var history = await GetJson(_editor, "/v1/admin/history");
        var entry = history["items"]!.AsArray().Single(h => (string)h!["changeSetId"]! == mixed)!;
        Assert.True((bool)entry["partiallyVisible"]!);
        Assert.Equal([("Names.Visible", "number")], Named(entry["operations"]!));
        Assert.All(history["items"]!.AsArray().SelectMany(h => h!["operations"]!.AsArray()), o => Assert.NotNull(o!["name"]));
        Assert.DoesNotContain("Hush", history.ToJsonString());

        // the administrator: definition operations carry names too
        var all = await GetJson(_admin, "/v1/admin/history?limit=200");
        var operations = all["items"]!.AsArray().SelectMany(h => h!["operations"]!.AsArray()).ToList();
        Assert.All(operations, o => { Assert.NotNull(o!["name"]); Assert.NotNull(o["type"]); });
        Assert.Contains(operations, o => (string)o!["target"]! == "definition" && (string)o["name"]! == "Hush.Internal");

        // preview: group rollback and key rollback
        var plan = (await (await Preview(_editor, pairGroup)).JsonAsync())!;
        Assert.Equal([("Names.Second", "text"), ("Names.Visible", "number")], Named(plan["items"]!).Order().ToArray());
        var one = (await (await Preview(_admin, pairGroup, visible.Id)).JsonAsync())!;
        Assert.Equal([("Names.Visible", "number")], Named(one["items"]!));
        // a refused preview of a mixed change set names nothing
        var refused = await Preview(_editor, mixed);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.DoesNotContain("Hush", await refused.Content.ReadAsStringAsync());

        // a retired key keeps its name for the administrator and disappears (with its name) for the editor
        var retired = await _admin.PostJsonAsync($"/v1/admin/key-definitions/{second.Id}:retire", new JsonObject(), ("If-Match", $"\"{second.RowVersion}\""));
        Assert.Equal(HttpStatusCode.OK, retired.StatusCode);
        var after = await GetJson(_admin, $"/v1/admin/history?definitionId={second.Id}");
        Assert.All(after["items"]!.AsArray().SelectMany(h => h!["operations"]!.AsArray()).Where(o => (string)o!["definitionId"]! == second.Id.ToString()),
            o => Assert.Equal("Names.Second", (string)o!["name"]!));
        Assert.DoesNotContain("Names.Second", (await GetJson(_editor, "/v1/admin/history")).ToJsonString());
    }

    // ------------------------------------------------------------------ definitionId filter on /settings

    private static string[] Names(JsonNode settings) => settings["items"]!.AsArray().Select(i => (string)i!["name"]!).ToArray();

    [Fact]
    public async Task Settings_definition_id_filter_keeps_only_authorized_keys_and_combines_with_the_other_filters()
    {
        var a = await _w.Env.DefineAsync("Filter.A");
        var b = await _w.Env.DefineAsync("Filter.B");
        await _w.Env.DefineAsync("Filter.C");
        var hidden = await _w.Env.DefineAsync("Filter.Hidden", userEditable: false);
        var retired = await _w.Env.DefineAsync("Filter.Retired");
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostJsonAsync($"/v1/admin/key-definitions/{retired.Id}:retire", new JsonObject(), ("If-Match", $"\"{retired.RowVersion}\""))).StatusCode);
        var ids = string.Join('&', new[] { a.Id, b.Id, hidden.Id, retired.Id, Guid.NewGuid() }.Select(i => "definitionId=" + i));

        var admin = await GetJson(_admin, "/v1/admin/settings?" + ids);
        Assert.Equal(["Filter.A", "Filter.B", "Filter.Hidden"], Names(admin));            // retired and unknown ids are absent
        Assert.Equal(3, (int)admin["total"]!);                                            // the total follows the filter

        var editor = await GetJson(_editor, "/v1/admin/settings?" + ids);
        Assert.Equal(["Filter.A", "Filter.B"], Names(editor));                            // hidden ids are absent, no 404
        Assert.Null(editor["total"]);
        Assert.Empty(Names(await GetJson(_editor, $"/v1/admin/settings?definitionId={hidden.Id}")));
        Assert.Empty(Names(await GetJson(_admin, $"/v1/admin/settings?definitionId={Guid.NewGuid()}")));

        Assert.Equal(["Filter.B"], Names(await GetJson(_editor, $"/v1/admin/settings?{ids}&search=.b")));
        var first = await GetJson(_editor, $"/v1/admin/settings?{ids}&limit=1");
        Assert.Equal(["Filter.A"], Names(first));
        var second = await GetJson(_editor, $"/v1/admin/settings?{ids}&limit=1&cursor={Uri.EscapeDataString((string)first["nextCursor"]!)}");
        Assert.Equal(["Filter.B"], Names(second));
        Assert.Null(second["nextCursor"]);

        // at most 100 ids
        string Many(int count) => string.Join('&', Enumerable.Range(0, count).Select(_ => "definitionId=" + Guid.NewGuid()).Skip(1).Prepend("definitionId=" + a.Id));
        Assert.Equal(["Filter.A"], Names(await GetJson(_admin, "/v1/admin/settings?" + Many(100))));
        foreach (var client in new[] { _admin, _editor })
        {
            var tooMany = await client.GetAsync("/v1/admin/settings?" + Many(101));
            Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            Assert.Equal("invalid_parameter", (string)(await tooMany.JsonAsync())!["errors"]![0]!["code"]!);
        }
    }

    // ------------------------------------------------------------------ creatable scopes in every context

    private static string[] Creatable(JsonNode settings, string name) => settings["items"]!.AsArray().Single(i => (string)i!["name"]! == name)!["creatableScopes"]!.AsArray()
        .Select(s => (string)s!["kind"]! + "|" + (string?)s["tenantId"] + "|" + (string?)s["applicationId"]).ToArray();

    private static string[] Scopes(params ScopeRef[] scopes) => scopes.Select(s => s.Kind.ToString().ToLowerInvariant() + "|" + s.TenantId + "|" + s.ApplicationId).ToArray();

    [Fact]
    public async Task Creatable_scopes_are_returned_for_every_context_and_per_persona()
    {
        var key = await _w.Env.DefineAsync("Create.Key");
        var (t1, t2, a1) = (_w.T1.Id, _w.T2.Id, _w.A1.Id);
        var pair = ScopeRef.Pair(a1, t1);
        await Grant(key, ScopeRef.Tenant(t2));
        await Grant(key, ScopeRef.Application(a1));
        var shared = Shared();
        var both = $"tenantId={t1}&applicationId={a1}";

        Assert.Equal(Scopes(pair, ScopeRef.Tenant(t1), ScopeRef.Application(a1), ScopeRef.Global()), Creatable(await GetJson(_admin, "/v1/admin/settings?" + both), key.Name));
        Assert.Equal(Scopes(ScopeRef.Tenant(t1), ScopeRef.Global()), Creatable(await GetJson(_admin, $"/v1/admin/settings?tenantId={t1}"), key.Name));
        Assert.Equal(Scopes(ScopeRef.Application(a1), ScopeRef.Global()), Creatable(await GetJson(_admin, $"/v1/admin/settings?applicationId={a1}"), key.Name));
        Assert.Equal(Scopes(ScopeRef.Global()), Creatable(await GetJson(_admin, "/v1/admin/settings"), key.Name));

        Assert.Equal(Scopes(pair), Creatable(await GetJson(_editor, "/v1/admin/settings?" + both), key.Name));
        foreach (var context in new[] { "", $"tenantId={t1}", $"applicationId={a1}", $"tenantId={t2}&applicationId={a1}" })
            Assert.Empty(Creatable(await GetJson(_editor, "/v1/admin/settings?" + context), key.Name));

        Assert.Equal(Scopes(ScopeRef.Tenant(t2), ScopeRef.Application(a1)), Creatable(await GetJson(shared, "/v1/admin/settings"), key.Name));
        Assert.Equal(Scopes(ScopeRef.Application(a1)), Creatable(await GetJson(shared, "/v1/admin/settings?" + both), key.Name));
        Assert.Equal(Scopes(ScopeRef.Application(a1)), Creatable(await GetJson(shared, $"/v1/admin/settings?tenantId={Guid.NewGuid()}&applicationId={a1}"), key.Name));
        Assert.Equal(Scopes(ScopeRef.Tenant(t2)), Creatable(await GetJson(shared, $"/v1/admin/settings?tenantId={t2}"), key.Name));
        Assert.Empty(Creatable(await GetJson(shared, $"/v1/admin/settings?tenantId={t1}"), key.Name));

        // an occupied scope is not offered, also when the scope filter hides that value from `scopes`
        await Commit(_admin, World.CreateOp(key, pair, "p"), World.CreateOp(key, ScopeRef.Application(a1), "a"));
        var filtered = await GetJson(_admin, $"/v1/admin/settings?{both}&scope=global");
        Assert.Empty(filtered["items"]![0]!["scopes"]!.AsArray());
        Assert.Equal(Scopes(ScopeRef.Tenant(t1), ScopeRef.Global()), Creatable(filtered, key.Name));
        Assert.Equal(Scopes(ScopeRef.Tenant(t2)), Creatable(await GetJson(shared, "/v1/admin/settings?scope=tenant"), key.Name));
        Assert.Empty(Creatable(await GetJson(_editor, "/v1/admin/settings?" + both), key.Name));
    }

    [Fact]
    public async Task Creatable_scopes_of_an_inactive_tenant_or_application_are_not_offered()
    {
        var key = await _w.Env.DefineAsync("Create.Inactive");
        var (t1, t2, a1, a2) = (_w.T1.Id, _w.T2.Id, _w.A1.Id, _w.A2.Id);
        await Grant(key, ScopeRef.Tenant(t2));
        await Grant(key, ScopeRef.Application(a2));
        await Grant(key, ScopeRef.Global());
        var shared = Shared();

        async Task SetActive(bool tenant2, bool application2)
        {
            await using var uow = await _w.Db.ApiStore.BeginWriteAsync();
            await uow.Repository.UpsertTenantAsync(_w.T2 with { Active = tenant2 });
            await uow.Repository.UpsertApplicationAsync(_w.A2 with { Active = application2 });
            await uow.CommitAsync();
        }
        async Task<string[]> Offered(HttpClient c, string context) => Creatable(await GetJson(c, "/v1/admin/settings?" + context), key.Name);

        await SetActive(tenant2: false, application2: true);
        // administrator: the inactive tenant is still a known id (200, not 404), but nothing that names it is creatable
        Assert.Equal(Scopes(ScopeRef.Application(a2), ScopeRef.Global()), await Offered(_admin, $"tenantId={t2}&applicationId={a2}"));
        Assert.Equal(Scopes(ScopeRef.Global()), await Offered(_admin, $"tenantId={t2}"));
        // shared editor, without and with context
        Assert.Equal(Scopes(ScopeRef.Application(a2), ScopeRef.Global()), await Offered(shared, ""));
        Assert.Equal(Scopes(ScopeRef.Global()), await Offered(shared, $"tenantId={t2}"));
        Assert.Equal(Scopes(ScopeRef.Application(a2), ScopeRef.Global()), await Offered(shared, $"tenantId={t2}&applicationId={a2}"));
        var refused = await _admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(key, ScopeRef.Tenant(t2), "x")));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("unknown_scope", (string)(await refused.JsonAsync())!["errors"]![0]!["code"]!);

        await SetActive(tenant2: true, application2: false);
        Assert.Equal(Scopes(ScopeRef.Tenant(t2), ScopeRef.Global()), await Offered(_admin, $"tenantId={t2}&applicationId={a2}"));
        Assert.Equal(Scopes(ScopeRef.Global()), await Offered(_admin, $"applicationId={a2}"));
        Assert.Equal(Scopes(ScopeRef.Tenant(t2), ScopeRef.Global()), await Offered(shared, ""));
        Assert.Equal(Scopes(ScopeRef.Global()), await Offered(shared, $"applicationId={a2}"));
        Assert.Equal(Scopes(ScopeRef.Tenant(t2), ScopeRef.Global()), await Offered(shared, $"tenantId={t2}&applicationId={a2}"));

        // pair context of another pair stays complete
        Assert.Equal(Scopes(ScopeRef.Pair(a1, t1), ScopeRef.Tenant(t1), ScopeRef.Application(a1), ScopeRef.Global()), await Offered(_admin, $"tenantId={t1}&applicationId={a1}"));
        Assert.Equal(Scopes(ScopeRef.Pair(a1, t1)), await Offered(_editor, $"tenantId={t1}&applicationId={a1}"));

        await SetActive(tenant2: true, application2: true);
        Assert.Equal(Scopes(ScopeRef.Tenant(t2), ScopeRef.Application(a2), ScopeRef.Global()), await Offered(shared, ""));
        Assert.Equal(Scopes(ScopeRef.Pair(a2, t2), ScopeRef.Tenant(t2), ScopeRef.Application(a2), ScopeRef.Global()), await Offered(_admin, $"tenantId={t2}&applicationId={a2}"));
    }

    // ------------------------------------------------------------------ actions on stored values

    /// <summary>The listed values of a key as "kind|tenant|application=actions".</summary>
    private static string[] Actions(JsonNode settings, string name) => settings["items"]!.AsArray().Single(i => (string)i!["name"]! == name)!["scopes"]!.AsArray()
        .Select(v => (string)v!["scope"]!["kind"]! + "|" + (string?)v["scope"]!["tenantId"] + "|" + (string?)v["scope"]!["applicationId"] + "=" +
            string.Join(',', v["actions"]!.AsArray().Select(a => (string)a!)))
        .Order().ToArray();

    [Fact]
    public async Task Values_of_an_inactive_tenant_or_application_are_listed_without_actions()
    {
        var key = await _w.Env.DefineAsync("Actions.Inactive");
        var (t2, a2) = (_w.T2.Id, _w.A2.Id);
        ScopeRef pair = ScopeRef.Pair(a2, t2), tenant = ScopeRef.Tenant(t2), application = ScopeRef.Application(a2), global = ScopeRef.Global();
        await Commit(_admin, World.CreateOp(key, pair, "p"), World.CreateOp(key, tenant, "t"), World.CreateOp(key, application, "a"), World.CreateOp(key, global, "g"));
        await Grant(key, tenant);
        await Grant(key, application);
        await Grant(key, global);
        var shared = Shared();
        var context = $"tenantId={t2}&applicationId={a2}";

        async Task SetActive(bool tenant2, bool application2)
        {
            await using var uow = await _w.Db.ApiStore.BeginWriteAsync();
            await uow.Repository.UpsertTenantAsync(_w.T2 with { Active = tenant2 });
            await uow.Repository.UpsertApplicationAsync(_w.A2 with { Active = application2 });
            await uow.CommitAsync();
        }

        static string[] Expected(params (ScopeRef Scope, bool Changeable)[] values) =>
            values.Select(v => Scopes(v.Scope)[0] + "=" + (v.Changeable ? "update,delete" : "")).Order().ToArray();

        async Task AssertActions(bool pairOpen, bool tenantOpen, bool applicationOpen)
        {
            Assert.Equal(Expected((pair, pairOpen), (tenant, tenantOpen), (application, applicationOpen), (global, true)),
                Actions(await GetJson(_admin, "/v1/admin/settings?" + context), key.Name));
            // the shared editor has no pair grant
            var expected = Expected((tenant, tenantOpen), (application, applicationOpen), (global, true));
            Assert.Equal(expected, Actions(await GetJson(shared, "/v1/admin/settings?" + context), key.Name));
        }

        await AssertActions(true, true, true);

        await SetActive(tenant2: false, application2: true);
        await AssertActions(pairOpen: false, tenantOpen: false, applicationOpen: true);
        var version = (await _w.Env.GetAsync(key, tenant))!.RowVersion;
        foreach (var client in new[] { _admin, shared })
        {
            var refused = await client.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.UpdateOp(key, tenant, "t2", version)));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("unknown_scope", (string)(await refused.JsonAsync())!["errors"]![0]!["code"]!);
        }

        await SetActive(tenant2: true, application2: false);
        await AssertActions(pairOpen: false, tenantOpen: true, applicationOpen: false);

        await SetActive(tenant2: false, application2: false);
        await AssertActions(pairOpen: false, tenantOpen: false, applicationOpen: false);

        // active again: the actions come back and a change set accepts them
        await SetActive(tenant2: true, application2: true);
        await AssertActions(true, true, true);
        await Commit(shared, World.UpdateOp(key, tenant, "t2", version));
    }

    // ------------------------------------------------------------------ fallback

    private static JsonObject Item(JsonNode settings, string name) => settings["items"]!.AsArray().Single(i => (string)i!["name"]! == name)!.AsObject();

    [Fact]
    public async Task Fallback_follows_the_disclosure_rule_of_the_effective_value()
    {
        var key = await _w.Env.DefineAsync("Back.Key", Domain.Model.ValueType.Number);
        var pairOnly = await _w.Env.DefineAsync("Back.PairOnly");
        var nullable = await _w.Env.DefineAsync("Back.Null", rules: new Domain.Model.ValidationRules { Nullable = true });
        var hidden = await _w.Env.DefineAsync("Back.Hidden", userEditable: false);
        var (t1, t2, a1) = (_w.T1.Id, _w.T2.Id, _w.A1.Id);
        var pair = ScopeRef.Pair(a1, t1);
        await Commit(_admin,
            World.CreateOp(key, pair, 1), World.CreateOp(key, ScopeRef.Tenant(t1), 30), World.CreateOp(key, ScopeRef.Global(), 10),
            World.CreateOp(key, ScopeRef.Tenant(t2), 777),
            World.CreateOp(pairOnly, pair, "p"),
            World.CreateOp(nullable, pair, "p"), World.CreateOp(nullable, ScopeRef.Global(), null),
            World.CreateOp(hidden, ScopeRef.Global(), "hush"));
        await Grant(key, ScopeRef.Tenant(t1));
        var url = $"/v1/admin/settings?tenantId={t1}&applicationId={a1}";

        foreach (var client in new[] { _admin, _editor })
        {
            var settings = await GetJson(client, url);
            var item = Item(settings, "Back.Key");
            Assert.Equal(30, (int)item["fallback"]!["value"]!);
            Assert.Equal("tenant", (string)item["fallback"]!["sourceScope"]!);
            Assert.Equal(1, (int)item["effective"]!["value"]!);
            var none = Item(settings, "Back.PairOnly");
            Assert.True(none.ContainsKey("fallback"));
            Assert.Null(none["fallback"]);                                               // no lower scope has a value
            var stored = Item(settings, "Back.Null")["fallback"]!.AsObject();
            Assert.True(stored.ContainsKey("value"));
            Assert.Null(stored["value"]);                                                // a stored JSON null
            Assert.Equal("global", (string)stored["sourceScope"]!);
            // the scope filter narrows `scopes` only
            Assert.Equal(30, (int)Item(await GetJson(client, url + "&scope=pair"), "Back.Key")["fallback"]!["value"]!);
        }
        var editorView = (await GetJson(_editor, url)).ToJsonString();
        Assert.DoesNotContain("hush", editorView);
        Assert.DoesNotContain("777", editorView);

        // without a pair value the fallback equals the effective value
        var tenant2 = Item(await GetJson(_admin, $"/v1/admin/settings?tenantId={t2}&applicationId={a1}"), "Back.Key");
        Assert.Equal(tenant2["effective"]!.ToJsonString(), tenant2["fallback"]!.ToJsonString());

        // absent (not null): no full context, a shared editor, a pair editor on a foreign or unknown pair
        void NoFallback(JsonNode settings)
        {
            Assert.All(settings["items"]!.AsArray(), i => Assert.False(i!.AsObject().ContainsKey("fallback")));
            Assert.All(settings["items"]!.AsArray(), i => Assert.Null(i!["effective"]));
        }
        foreach (var context in new[] { "", $"?tenantId={t1}", $"?applicationId={a1}" })
        {
            NoFallback(await GetJson(_admin, "/v1/admin/settings" + context));
            NoFallback(await GetJson(_editor, "/v1/admin/settings" + context));
        }
        var shared = await GetJson(Shared(), url);
        Assert.Equal(["Back.Key"], Names(shared));
        NoFallback(shared);
        foreach (var foreign in new[] { $"tenantId={t2}&applicationId={a1}", $"tenantId={t1}&applicationId={_w.A2.Id}", $"tenantId={Guid.NewGuid()}&applicationId={a1}" })
        {
            var view = await GetJson(_editor, "/v1/admin/settings?" + foreign);
            Assert.NotEmpty(view["items"]!.AsArray());
            NoFallback(view);
            Assert.DoesNotContain("777", view.ToJsonString());
        }
    }

    // ------------------------------------------------------------------ history filters

    private static string[] ChangeSets(JsonNode history) => history["items"]!.AsArray().Select(h => (string)h!["changeSetId"]!).ToArray();

    [Fact]
    public async Task History_tenant_and_application_filters_are_filters_not_lookups_and_reveal_nothing()
    {
        var key = await _w.Env.DefineAsync("Past.Key");
        var hidden = await _w.Env.DefineAsync("Past.Hidden", userEditable: false);
        var (t1, t2, a1, a2) = (_w.T1.Id, _w.T2.Id, _w.A1.Id, _w.A2.Id);
        var pair = ScopeRef.Pair(a1, t1);
        var mine = await Commit(_admin, World.CreateOp(key, pair, "p"), World.CreateOp(hidden, ScopeRef.Tenant(t2), "hush"));
        var beta = await Commit(_admin, World.CreateOp(key, ScopeRef.Tenant(t2), "beta"));
        var global = await Commit(_admin, World.CreateOp(key, ScopeRef.Global(), "g"));
        await Grant(key, ScopeRef.Tenant(t2));                                              // a grant operation on tenant 2: never matches

        Assert.Equal([global, beta, mine], ChangeSets(await GetJson(_admin, $"/v1/admin/history?tenantId={t2}")));
        Assert.Equal([global, mine], ChangeSets(await GetJson(_admin, $"/v1/admin/history?tenantId={t1}&applicationId={a1}")));
        Assert.Equal([global, beta, mine], ChangeSets(await GetJson(_admin, $"/v1/admin/history?applicationId={a2}")));
        Assert.Equal([beta], ChangeSets(await GetJson(_admin, $"/v1/admin/history?tenantId={t2}&scope=tenant&definitionId={key.Id}")));
        Assert.Equal([global], ChangeSets(await GetJson(_admin, $"/v1/admin/history?tenantId={Guid.NewGuid()}&applicationId={Guid.NewGuid()}")));

        var first = await GetJson(_admin, $"/v1/admin/history?tenantId={t2}&limit=2");
        Assert.Equal([global, beta], ChangeSets(first));
        var rest = await GetJson(_admin, $"/v1/admin/history?tenantId={t2}&limit=2&cursor={Uri.EscapeDataString((string)first["nextCursor"]!)}");
        Assert.Equal([mine], ChangeSets(rest));
        Assert.Null(rest["nextCursor"]);

        Assert.Equal([mine], ChangeSets(await GetJson(_editor, $"/v1/admin/history?tenantId={t1}&applicationId={a1}")));
        foreach (var query in new[] { $"tenantId={t2}", $"applicationId={a2}", $"tenantId={Guid.NewGuid()}" })
        {
            var foreign = await GetJson(_editor, "/v1/admin/history?" + query);           // 200 and empty, never 404
            Assert.Empty(foreign["items"]!.AsArray());
            Assert.Null(foreign["nextCursor"]);
        }
        var sharedView = await GetJson(Shared(), $"/v1/admin/history?tenantId={t2}");
        Assert.Equal([beta], ChangeSets(sharedView));
        Assert.DoesNotContain("hush", sharedView.ToJsonString());
        Assert.DoesNotContain(hidden.Id.ToString(), sharedView.ToJsonString());
        Assert.Empty(ChangeSets(await GetJson(Shared(), $"/v1/admin/history?tenantId={t1}")));

        // a malformed id is not "an unknown id": 400 for every caller
        foreach (var client in new[] { _admin, _editor, Shared() })
        {
            var malformed = await client.GetAsync("/v1/admin/history?tenantId=nope");
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal("invalid_parameter", (string)(await malformed.JsonAsync())!["errors"]![0]!["code"]!);
        }
    }

    // ------------------------------------------------------------------ response headers

    private static void AssertAdminHeaders(HttpResponseMessage r, string what)
    {
        Assert.True(r.Headers.TryGetValues("Cache-Control", out var cache), $"{what}: Cache-Control is missing");
        Assert.Equal("no-store", string.Join(",", cache!));
        Assert.True(r.Headers.TryGetValues("X-Content-Type-Options", out var sniff), $"{what}: X-Content-Type-Options is missing");
        Assert.Equal("nosniff", string.Join(",", sniff!));
    }

    [Fact]
    public async Task Every_admin_response_carries_no_store_and_nosniff_whatever_the_status()
    {
        var consumer = _api.Client(_w.Identity.Consumer("sa-app1-t1"));
        var cases = new (string What, HttpStatusCode Expected, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("200 me", HttpStatusCode.OK, () => _admin.GetAsync("/v1/admin/me")),
            ("200 settings as editor", HttpStatusCode.OK, () => _editor.GetAsync("/v1/admin/settings")),
            ("200 history", HttpStatusCode.OK, () => _admin.GetAsync("/v1/admin/history")),
            ("200 upper-case path", HttpStatusCode.OK, () => _admin.GetAsync("/V1/Admin/me")),
            ("400 bad limit", HttpStatusCode.BadRequest, () => _admin.GetAsync("/v1/admin/settings?limit=0")),
            ("400 unbindable parameter", HttpStatusCode.BadRequest, () => _admin.GetAsync("/v1/admin/history?definitionId=nope")),
            ("401 no token", HttpStatusCode.Unauthorized, () => _api.Client().GetAsync("/v1/admin/me")),
            ("401 garbage token", HttpStatusCode.Unauthorized, () => _api.Client("garbage").GetAsync("/v1/admin/settings")),
            ("401 unknown route", HttpStatusCode.Unauthorized, () => _api.Client().GetAsync("/v1/admin/nothing-here")),
            ("403 consumer", HttpStatusCode.Forbidden, () => consumer.GetAsync("/v1/admin/me")),
            ("403 editor on an administrator route", HttpStatusCode.Forbidden, () => _editor.GetAsync("/v1/admin/key-definitions")),
            ("404 unknown id", HttpStatusCode.NotFound, () => _admin.GetAsync($"/v1/admin/key-definitions/{Guid.NewGuid()}")),
            ("404 unknown route", HttpStatusCode.NotFound, () => _admin.GetAsync("/v1/admin/nothing-here")),
            ("409 duplicate", HttpStatusCode.Conflict, async () =>
            {
                await _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "Dup", ["type"] = "text" });
                return await _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "Dup", ["type"] = "text" });
            }),
            ("201 created", HttpStatusCode.Created, () => _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "Fresh", ["type"] = "text" })),
            ("422 validation", HttpStatusCode.UnprocessableEntity, () => _admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(new JsonObject
            {
                ["op"] = "create", ["definitionId"] = Guid.NewGuid(), ["scope"] = World.ScopeJson(ScopeRef.Global()), ["value"] = "x", ["expectedVersion"] = null,
            }))),
        };
        foreach (var (what, expected, send) in cases)
        {
            var r = await send();
            Assert.True(r.StatusCode == expected, $"{what}: expected {(int)expected} but was {(int)r.StatusCode}");
            AssertAdminHeaders(r, what);
        }
    }

    private sealed class BrokenStore(Exception error) : IConfigurationStore
    {
        public Task<IUnitOfWork> BeginWriteAsync(CancellationToken ct = default) => throw error;
        public Task<IReadScope> BeginReadAsync(CancellationToken ct = default) => throw error;
    }

    [Theory]
    [InlineData(true, 503)]
    [InlineData(false, 500)]
    public async Task Admin_error_responses_of_the_exception_handler_keep_the_headers(bool dependency, int status)
    {
        Exception error = dependency ? new TimeoutException() : new InvalidOperationException();
        var broken = _w.StartHost(services: s => s.AddSingleton<IConfigurationStore>(new BrokenStore(error)));
        var r = await broken.Client(_w.Identity.Admin()).GetAsync("/v1/admin/me");
        Assert.Equal(status, (int)r.StatusCode);
        AssertAdminHeaders(r, "exception handler");
    }

    [Fact]
    public async Task Runtime_and_health_responses_are_unchanged()
    {
        var consumer = _api.Client(_w.Identity.Consumer("sa-app1-t1"));
        var snapshot = await consumer.GetAsync("/v1/runtime/configuration");
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        Assert.True(snapshot.Headers.CacheControl!.Private);
        Assert.False(snapshot.Headers.CacheControl.NoStore);
        foreach (var r in new[] { snapshot, await _api.Client().GetAsync("/v1/runtime/configuration"), await _api.Client().GetAsync("/health/live") })
            Assert.False(r.Headers.Contains("X-Content-Type-Options"));
        Assert.Null((await _api.Client().GetAsync("/health/live")).Headers.CacheControl);
    }
}
