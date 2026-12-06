using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.TestSupport;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.IntegrationTests;

/// <summary>Admin API behavior end to end: definitions, change sets, settings, history, rollbacks, grants, visibility (acceptance checks 1 to 4).</summary>
[Collection("postgres")]
public sealed class AdminTests(PostgresFixture fx) : IAsyncLifetime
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

    private ScopeRef Pair11 => ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
    private ScopeRef Pair12 => ScopeRef.Pair(_w.A1.Id, _w.T2.Id);

    private HttpClient Shared(string role) => _api.Client(_w.Identity.Human("shared-" + role, resourceAccess: new() { [SharedClient] = new Dictionary<string, object> { ["roles"] = new[] { role } } }));

    private async Task<KeyDefinition> DefineViaApiAsync(string name, bool userEditable, string type = "text", JsonObject? validation = null)
    {
        var body = new JsonObject { ["name"] = name, ["type"] = type, ["userEditable"] = userEditable, ["validation"] = validation ?? new JsonObject() };
        var r = await _admin.PostJsonAsync("/v1/admin/key-definitions", body);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = (await r.JsonAsync())!;
        return Builders.Def(name, ModelJson.ParseType(type), userEditable: userEditable) with { Id = Guid.Parse((string)j["id"]!), RowVersion = (long)j["version"]! };
    }

    private async Task<(HttpStatusCode, JsonNode?)> Apply(HttpClient c, params JsonObject[] ops)
    {
        var r = await c.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(ops));
        return (r.StatusCode, await r.JsonAsync());
    }

    private static HashSet<string> ErrorCodes(JsonNode? problem) => problem!["errors"]?.AsArray().Select(e => (string)e!["code"]!).ToHashSet() ?? [];

    // ------------------------------------------------------------------ definitions

    [Fact]
    public async Task Definitions_lifecycle_uses_if_match_and_rejects_changes_that_invalidate_stored_values()
    {
        var def = await DefineViaApiAsync("Http.Timeout", true, "number", new JsonObject { ["min"] = 1, ["max"] = 120 });
        var get = await _admin.GetAsync($"/v1/admin/key-definitions/{def.Id}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var etag = get.Headers.ETag!.Tag;

        var dup = await _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "http.timeout", ["type"] = "number" });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);   // names are unique, case-insensitively, and never reused

        var update = new JsonObject { ["name"] = "Http.Timeout", ["type"] = "number", ["userEditable"] = true, ["validation"] = new JsonObject { ["min"] = 1, ["max"] = 60 } };
        var noHeader = await _admin.PutJsonAsync($"/v1/admin/key-definitions/{def.Id}", update);
        Assert.Equal((HttpStatusCode)428, noHeader.StatusCode);
        var stale = await _admin.PutJsonAsync($"/v1/admin/key-definitions/{def.Id}", update, ("If-Match", "\"9999\""));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        await Apply(_admin, World.CreateOp(def, ScopeRef.Global(), 90));
        var tighten = await _admin.PutJsonAsync($"/v1/admin/key-definitions/{def.Id}", update, ("If-Match", etag));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tighten.StatusCode);   // Q8 A: 90 would no longer pass
        Assert.Contains("values_invalid", ErrorCodes(await tighten.JsonAsync()));

        var relaxed = new JsonObject { ["name"] = "Http.Timeout", ["type"] = "number", ["userEditable"] = false, ["validation"] = new JsonObject { ["min"] = 1, ["max"] = 200 } };
        var ok = await _admin.PutJsonAsync($"/v1/admin/key-definitions/{def.Id}", relaxed, ("If-Match", etag));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var newTag = ok.Headers.ETag!.Tag;

        var retire = await _admin.PostJsonAsync($"/v1/admin/key-definitions/{def.Id}:retire", new JsonObject(), ("If-Match", newTag));
        Assert.Equal(HttpStatusCode.OK, retire.StatusCode);
        Assert.True((bool)(await retire.JsonAsync())!["retired"]!);
        var list = (await (await _admin.GetAsync("/v1/admin/key-definitions")).JsonAsync())!["items"]!.AsArray();
        Assert.DoesNotContain(list, d => (string)d!["name"]! == "Http.Timeout");
        var withRetired = (await (await _admin.GetAsync("/v1/admin/key-definitions?includeRetired=true")).JsonAsync())!["items"]!.AsArray();
        Assert.Contains(withRetired, d => (string)d!["name"]! == "Http.Timeout");

        // retired keys no longer accept values
        var (status, _) = await Apply(_admin, World.UpdateOp(def, ScopeRef.Global(), 5, 0));
        Assert.NotEqual(HttpStatusCode.Created, status);
    }

    [Fact]
    public async Task Definition_endpoints_are_admin_only()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _editor.GetAsync("/v1/admin/key-definitions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _editor.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "X", ["type"] = "text" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _editor.GetAsync("/v1/admin/shared-grants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _editor.GetAsync("/v1/admin/registry/sync-status")).StatusCode);
    }

    [Fact]
    public async Task Invalid_definition_bodies_are_400_or_422_with_pointers()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "X", ["type"] = "nope" })).StatusCode);
        var bad = await _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = "Bad", ["type"] = "number", ["validation"] = new JsonObject { ["min"] = 10, ["max"] = 1 } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.NotEmpty((await bad.JsonAsync())!["errors"]!.AsArray());
    }

    // ------------------------------------------------------------------ change sets (AC4 API part)

    [Fact]
    public async Task AC4_valid_batch_commits_atomically_with_one_revision_and_new_versions()
    {
        var a = await DefineViaApiAsync("A", true); var b = await DefineViaApiAsync("B", true);
        var (status, body) = await Apply(_admin, World.CreateOp(a, ScopeRef.Global(), "1"), World.CreateOp(b, Pair11, "2"));
        Assert.Equal(HttpStatusCode.Created, status);
        var rev = (long)body!["revision"]!;
        Assert.All(body["operations"]!.AsArray(), o => Assert.Equal(rev, (long)o!["version"]!));
        var snap = await _api.Client(_w.Identity.Consumer("sa-app1-t1")).GetAsync("/v1/runtime/configuration");
        Assert.Equal(rev, (long)(await snap.JsonAsync())!["revision"]!["number"]!);
    }

    [Fact]
    public async Task AC4_stale_and_invalid_batches_make_zero_changes_and_report_only_the_callers_own_data()
    {
        var a = await DefineViaApiAsync("A", true, "number", new JsonObject { ["min"] = 1, ["max"] = 10 });
        var b = await DefineViaApiAsync("B", true);
        await Apply(_admin, World.CreateOp(a, ScopeRef.Global(), 5));
        var current = (await _w.Env.GetAsync(a, ScopeRef.Global()))!;
        var before = await _w.Env.FingerprintAsync();

        // stale second operation: 409 with the index and the current version, first operation not applied
        var (s409, p409) = await Apply(_admin, World.CreateOp(b, ScopeRef.Global(), "x"), World.UpdateOp(a, ScopeRef.Global(), 6, current.RowVersion - 1));
        Assert.Equal(HttpStatusCode.Conflict, s409);
        var e = p409!["errors"]![0]!;
        Assert.Equal("/operations/1/expectedVersion", (string)e["pointer"]!);
        Assert.Equal("stale_version", (string)e["code"]!);
        Assert.Equal(current.RowVersion, (long)e["currentVersion"]!);
        Assert.Equal(409, (int)p409["status"]!);

        // out of range: 422 with a pointer into the offending value
        var (s422, p422) = await Apply(_admin, World.CreateOp(b, ScopeRef.Global(), "ok"), World.UpdateOp(a, ScopeRef.Global(), 99, current.RowVersion));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, s422);
        Assert.Equal("/operations/1/value", (string)p422!["errors"]![0]!["pointer"]!);

        // malformed: 400; unknown key as administrator: 422
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostJsonAsync("/v1/admin/change-sets", new JsonObject { ["operations"] = new JsonArray(new JsonObject { ["op"] = "explode" }) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync("/v1/admin/change-sets", new StringContent("{not json", Encoding.UTF8, "application/json"))).StatusCode);
        var ghost = new JsonObject { ["op"] = "create", ["definitionId"] = Guid.NewGuid(), ["scope"] = World.ScopeJson(ScopeRef.Global()), ["value"] = "x", ["expectedVersion"] = null };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Apply(_admin, ghost)).Item1);

        Assert.Equal(before, await _w.Env.FingerprintAsync());   // nothing changed, no revision consumed
    }

    [Fact]
    public async Task Request_body_limit_is_enforced_as_limit_exceeded()
    {
        var huge = new string('x', 1024 * 1024 + 10);
        var r = await _admin.PostAsync("/v1/admin/change-sets", new StringContent("{\"note\":\"" + huge + "\",\"operations\":[]}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Contains("limit_exceeded", ErrorCodes(await r.JsonAsync()));
    }

    [Fact]
    public async Task Idempotency_key_replays_the_committed_response_instead_of_committing_twice()
    {
        var a = await DefineViaApiAsync("Idem", true);
        var body = World.ChangeSet(World.CreateOp(a, ScopeRef.Global(), "once"));
        var first = await _admin.PostJsonAsync("/v1/admin/change-sets", body, ("Idempotency-Key", "retry-1"));
        var second = await _admin.PostJsonAsync("/v1/admin/change-sets", body, ("Idempotency-Key", "retry-1"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal((string)(await first.JsonAsync())!["changeSetId"]!, (string)(await second.JsonAsync())!["changeSetId"]!);
        var third = await _admin.PostJsonAsync("/v1/admin/change-sets", body, ("Idempotency-Key", "other"));
        Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);   // a different key is a different request: the value already exists
    }

    // ------------------------------------------------------------------ AC3: hidden keys

    [Fact]
    public async Task AC3_hidden_keys_cannot_be_retrieved_directly_or_inferred_from_settings_search_totals_or_history()
    {
        var visible = await DefineViaApiAsync("Feature.Visible", true);
        var hidden = await DefineViaApiAsync("Secret.Internal", false);
        await Apply(_admin, World.CreateOp(visible, Pair11, "v"), World.CreateOp(hidden, Pair11, "topsecret-value"), World.CreateOp(hidden, ScopeRef.Global(), "topsecret-global"));

        // settings: the editor sees the editable key only, with the inherited effective value and no totals
        var s = (await (await _editor.GetAsync($"/v1/admin/settings?tenantId={_w.T1.Id}&applicationId={_w.A1.Id}")).JsonAsync())!;
        Assert.Equal(["Feature.Visible"], s["items"]!.AsArray().Select(i => (string)i!["name"]!).ToArray());
        Assert.Null(s["total"]);
        var item = s["items"]![0]!;
        Assert.Equal("v", (string)item["effective"]!["value"]!);
        Assert.Equal("pair", (string)item["effective"]!["sourceScope"]!);
        Assert.Contains("update", item["scopes"]![0]!["actions"]!.AsArray().Select(a => (string)a!));
        Assert.DoesNotContain("topsecret", s.ToJsonString());

        var admin = (await (await _admin.GetAsync($"/v1/admin/settings?tenantId={_w.T1.Id}&applicationId={_w.A1.Id}")).JsonAsync())!;
        Assert.Equal(2, (int)admin["total"]!);
        Assert.Equal(2, admin["items"]!.AsArray().Count);

        // search never finds a hidden key, by name or by part of it
        foreach (var q in new[] { "Secret", "secret", "Internal", "Sec" })
        {
            var found = (await (await _editor.GetAsync($"/v1/admin/settings?search={q}")).JsonAsync())!;
            Assert.Empty(found["items"]!.AsArray());
        }

        // the scope filter and other-tenant context reveal nothing either
        var otherTenant = (await (await _editor.GetAsync($"/v1/admin/settings?tenantId={_w.T2.Id}&applicationId={_w.A1.Id}")).JsonAsync())!;
        Assert.DoesNotContain("topsecret", otherTenant.ToJsonString());
        Assert.All(otherTenant["items"]!.AsArray(), i => Assert.Null(i!["effective"]) );

        // history: only the visible operation of the mixed change set, flagged partial, with no counts or names of hidden operations
        var history = (await (await _editor.GetAsync("/v1/admin/history")).JsonAsync())!;
        var entry = Assert.Single(history["items"]!.AsArray())!;
        Assert.True((bool)entry["partiallyVisible"]!);
        Assert.False((bool)entry["rollbackEligible"]!);
        Assert.Equal("not_permitted", (string)entry["ineligibleReason"]!);
        Assert.Single(entry["operations"]!.AsArray());
        Assert.DoesNotContain("topsecret", history.ToJsonString());
        Assert.DoesNotContain(hidden.Id.ToString(), history.ToJsonString());
        var byHiddenKey = (await (await _editor.GetAsync($"/v1/admin/history?definitionId={hidden.Id}")).JsonAsync())!;
        Assert.Empty(byHiddenKey["items"]!.AsArray());

        // direct lookups: a change set containing only hidden data is a 404, indistinguishable from a missing one
        var (_, hiddenOnly) = await Apply(_admin, World.UpdateOp(hidden, ScopeRef.Global(), "changed", (await _w.Env.GetAsync(hidden, ScopeRef.Global()))!.RowVersion));
        var hiddenCs = (string)hiddenOnly!["changeSetId"]!;
        foreach (var id in new[] { hiddenCs, Guid.NewGuid().ToString() })
        {
            var r = await _editor.PostJsonAsync("/v1/admin/rollbacks", new JsonObject { ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = id } });
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
    }

    [Fact]
    public async Task AC3_mixed_permission_rollback_makes_zero_changes_and_looks_like_any_other_ineligible_request()
    {
        var visible = await DefineViaApiAsync("Feature.Visible", true);
        var hidden = await DefineViaApiAsync("Secret.Internal", false);
        var (_, created) = await Apply(_admin, World.CreateOp(visible, Pair11, "v"), World.CreateOp(hidden, Pair11, "h"));
        var csId = (string)created!["changeSetId"]!;
        var before = await _w.Env.FingerprintAsync();

        foreach (var mode in new[] { "preview", "commit" })
        {
            var r = await _editor.PostJsonAsync("/v1/admin/rollbacks", new JsonObject { ["mode"] = mode, ["source"] = new JsonObject { ["changeSetId"] = csId }, ["expectedVersions"] = new JsonArray() });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var body = (await r.JsonAsync())!;
            Assert.Equal("ineligible", (string)body["errors"]![0]!["code"]!);
            Assert.Null(body["errors"]![0]!["index"]);                        // no operation index: the number of hidden operations is not disclosed
            Assert.Single(body["errors"]!.AsArray());
            Assert.DoesNotContain(hidden.Id.ToString(), body.ToJsonString());
        }
        Assert.Equal(before, await _w.Env.FingerprintAsync());

        // the administrator can roll the same change set back
        var preview = await _admin.PostJsonAsync("/v1/admin/rollbacks", new JsonObject { ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = csId } });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
    }

    [Fact]
    public async Task Forbidden_and_unknown_keys_get_the_identical_403_for_non_administrators()
    {
        var hidden = await DefineViaApiAsync("Secret.Internal", false);
        var visible = await DefineViaApiAsync("Feature.Visible", true);
        async Task<string> BodyOf(JsonObject op) { var r = await _editor.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(op)); Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode); return (await r.JsonAsync())!.ToJsonString(); }

        var forbidden = await BodyOf(World.CreateOp(hidden, Pair11, "x"));
        var unknown = await BodyOf(new JsonObject { ["op"] = "create", ["definitionId"] = Guid.NewGuid(), ["scope"] = World.ScopeJson(Pair11), ["value"] = "x", ["expectedVersion"] = null });
        Assert.Equal(forbidden, unknown);
        var wrongTenant = await BodyOf(World.CreateOp(visible, Pair12, "x"));          // grant in tenant A is useless in tenant B (AC2)
        Assert.Equal(forbidden, wrongTenant);
        var sharedScope = await BodyOf(World.CreateOp(visible, ScopeRef.Global(), "x")); // pair editors cannot touch shared scopes
        Assert.Equal(forbidden, sharedScope);
        Assert.Contains("/operations/0", forbidden);
        Assert.DoesNotContain("Secret", forbidden);
    }

    [Fact]
    public async Task Editors_create_edit_and_remove_pair_overrides_on_editable_keys_and_the_marker_is_a_kill_switch()
    {
        var def = await DefineViaApiAsync("Feature.Toggle", true);
        await Apply(_admin, World.CreateOp(def, ScopeRef.Global(), "global"));
        var (c, _) = await Apply(_editor, World.CreateOp(def, Pair11, "mine"));
        Assert.Equal(HttpStatusCode.Created, c);                                         // Q3 B: create an override
        var v = (await _w.Env.GetAsync(def, Pair11))!;
        var (u, _) = await Apply(_editor, World.UpdateOp(def, Pair11, "edited", v.RowVersion));
        Assert.Equal(HttpStatusCode.Created, u);
        v = (await _w.Env.GetAsync(def, Pair11))!;
        var (d, _) = await Apply(_editor, World.DeleteOp(def, Pair11, v.RowVersion));
        Assert.Equal(HttpStatusCode.Created, d);                                         // remove = revert to inherited
        Assert.Equal("global", (string)(await (await _api.Client(_w.Identity.Consumer("sa-app1-t1")).GetAsync("/v1/runtime/configuration")).JsonAsync())!["values"]![0]!["value"]!);

        // admin clears the marker: every non-admin edit stops
        var get = await _admin.GetAsync($"/v1/admin/key-definitions/{def.Id}");
        var off = await _admin.PutJsonAsync($"/v1/admin/key-definitions/{def.Id}", new JsonObject { ["name"] = "Feature.Toggle", ["type"] = "text", ["userEditable"] = false }, ("If-Match", get.Headers.ETag!.Tag));
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(_editor, World.CreateOp(def, Pair11, "again"))).Item1);
    }

    // ------------------------------------------------------------------ history and rollback

    [Fact]
    public async Task Rollbacks_preview_without_side_effects_commit_with_expected_versions_and_create_new_history()
    {
        var k = await DefineViaApiAsync("Roll.Key", true);
        var other = await DefineViaApiAsync("Roll.Other", true);
        var (_, c1) = await Apply(_admin, World.CreateOp(k, ScopeRef.Global(), "v1"), World.CreateOp(other, ScopeRef.Global(), "o1"));
        var v1 = (await _w.Env.GetAsync(k, ScopeRef.Global()))!;
        var (_, c2) = await Apply(_admin, World.UpdateOp(k, ScopeRef.Global(), "v2", v1.RowVersion));
        var v2 = (await _w.Env.GetAsync(k, ScopeRef.Global()))!;
        var (_, c3) = await Apply(_admin, World.UpdateOp(k, ScopeRef.Global(), "v3", v2.RowVersion));   // a LATER edit (Q7 B: still allowed)
        var cs2 = (string)c2!["changeSetId"]!;
        var before = await _w.Env.FingerprintAsync();

        var request = new JsonObject { ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = cs2 } };
        var preview = await _admin.PostJsonAsync("/v1/admin/rollbacks", request);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var plan = (await preview.JsonAsync())!;
        var item = plan["items"]![0]!;
        Assert.Equal("v3", (string)item["current"]!["value"]!);
        Assert.Equal("v1", (string)item["restored"]!["value"]!);
        var currentVersion = (long)item["current"]!["version"]!;
        Assert.Equal(before, await _w.Env.FingerprintAsync());                           // preview has zero side effects

        request["mode"] = "commit";
        var missing = await _admin.PostJsonAsync("/v1/admin/rollbacks", request);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);                     // commit needs the preview's versions
        request["expectedVersions"] = new JsonArray(new JsonObject { ["definitionId"] = k.Id, ["scope"] = World.ScopeJson(ScopeRef.Global()), ["version"] = currentVersion - 1 });
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostJsonAsync("/v1/admin/rollbacks", request)).StatusCode);
        Assert.Equal(before, await _w.Env.FingerprintAsync());

        request["expectedVersions"] = new JsonArray(new JsonObject { ["definitionId"] = k.Id, ["scope"] = World.ScopeJson(ScopeRef.Global()), ["version"] = currentVersion });
        var commit = await _admin.PostJsonAsync("/v1/admin/rollbacks", request);
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        Assert.Equal("v1", (string)(await _w.Env.GetAsync(k, ScopeRef.Global()))!.Value!);

        var history = (await (await _admin.GetAsync("/v1/admin/history")).JsonAsync())!["items"]!.AsArray();
        var newest = history[0]!;
        Assert.Equal("rollback", (string)newest["kind"]!);
        Assert.Equal(cs2, (string)newest["rollbackOfChangeSetId"]!);
        Assert.Contains(history, h => (string)h!["changeSetId"]! == cs2);               // the original stays; history is immutable
        Assert.True((bool)history.Single(h => (string)h!["changeSetId"]! == (string)c1!["changeSetId"]!)!["rollbackEligible"]!);

        // key-mode rollback of one key from a group change set
        var key = await _admin.PostJsonAsync("/v1/admin/rollbacks", new JsonObject
        {
            ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = (string)c1!["changeSetId"]!, ["definitionId"] = other.Id },
        });
        Assert.Equal(HttpStatusCode.OK, key.StatusCode);
        Assert.Single((await key.JsonAsync())!["items"]!.AsArray());
    }

    [Fact]
    public async Task History_paginates_with_a_cursor_and_filters_by_key_and_scope()
    {
        var k = await DefineViaApiAsync("Page.Key", true);
        await Apply(_admin, World.CreateOp(k, ScopeRef.Global(), "1"));
        await Apply(_admin, World.CreateOp(k, Pair11, "2"));
        var p1 = (await (await _admin.GetAsync("/v1/admin/history?limit=2")).JsonAsync())!;
        Assert.Equal(2, p1["items"]!.AsArray().Count);
        var cursor = (string)p1["nextCursor"]!;
        var p2 = (await (await _admin.GetAsync("/v1/admin/history?limit=2&cursor=" + Uri.EscapeDataString(cursor))).JsonAsync())!;
        Assert.NotEmpty(p2["items"]!.AsArray());
        Assert.True((long)p2["items"]![0]!["revision"]! < (long)p1["items"]![1]!["revision"]!);

        var byScope = (await (await _admin.GetAsync($"/v1/admin/history?definitionId={k.Id}&scope=pair")).JsonAsync())!["items"]!.AsArray();
        Assert.Single(byScope);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/v1/admin/history?scope=galaxy")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/v1/admin/history?cursor=%%%")).StatusCode);
    }

    // ------------------------------------------------------------------ shared grants (AC2)

    [Fact]
    public async Task AC2_shared_grant_works_independently_of_pair_assignment_and_is_confined_to_its_key_and_scope()
    {
        var granted = await DefineViaApiAsync("Shared.Granted", true);
        var other = await DefineViaApiAsync("Shared.Other", true);
        var noMarker = await DefineViaApiAsync("Shared.NoMarker", false);
        var tenantScope = ScopeRef.Tenant(_w.T1.Id);

        async Task<HttpResponseMessage> Grant(KeyDefinition d, ScopeRef s, string role) => await _admin.PostJsonAsync("/v1/admin/shared-grants", new JsonObject
        {
            ["definitionId"] = d.Id, ["scope"] = World.ScopeJson(s),
            ["role"] = new JsonObject { ["type"] = "client", ["clientId"] = SharedClient, ["name"] = role },
        });
        var g1 = await Grant(granted, tenantScope, "tenant-config-editor");
        Assert.Equal(HttpStatusCode.Created, g1.StatusCode);
        var grantId = (string)(await g1.JsonAsync())!["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await Grant(granted, tenantScope, "tenant-config-editor")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Grant(noMarker, tenantScope, "tenant-config-editor")).StatusCode);

        var shared = Shared("tenant-config-editor");
        // no pair assignment at all, yet the granted key at the granted scope can be created, edited and removed
        Assert.Equal(HttpStatusCode.Created, (await Apply(shared, World.CreateOp(granted, tenantScope, "t"))).Item1);
        var row = (await _w.Env.GetAsync(granted, tenantScope))!;
        Assert.Equal(HttpStatusCode.Created, (await Apply(shared, World.UpdateOp(granted, tenantScope, "t2", row.RowVersion))).Item1);

        // confined: another scope, another tenant, another key, a key without the marker (Q2 B) - all the same 403
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.CreateOp(granted, ScopeRef.Global(), "g"))).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.CreateOp(granted, ScopeRef.Tenant(_w.T2.Id), "g"))).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.CreateOp(granted, Pair11, "g"))).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.CreateOp(other, tenantScope, "g"))).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.CreateOp(noMarker, tenantScope, "g"))).Item1);
        // a different role name gets nothing, and a realm role of the same name is not the same reference
        Assert.Equal(HttpStatusCode.Forbidden, (await Shared("another-role").GetAsync("/v1/admin/me")).StatusCode);
        var realmToken = _api.Client(_w.Identity.Human("realm-user", realmRoles: ["tenant-config-editor"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await realmToken.GetAsync("/v1/admin/me")).StatusCode);

        // they see exactly their key and scope, and no effective view of any pair
        var settings = (await (await shared.GetAsync("/v1/admin/settings")).JsonAsync())!;
        Assert.Equal(["Shared.Granted"], settings["items"]!.AsArray().Select(i => (string)i!["name"]!).ToArray());
        Assert.Equal("sharedEditor", (string)(await (await shared.GetAsync("/v1/admin/me")).JsonAsync())!["principalType"]!);
        var ctx = (await (await shared.GetAsync($"/v1/admin/settings?tenantId={_w.T1.Id}&applicationId={_w.A1.Id}")).JsonAsync())!;
        Assert.Null(ctx["items"]![0]!["effective"]);

        // grants are audited and removable; removal takes effect immediately for the next request
        var history = (await (await _admin.GetAsync($"/v1/admin/history?definitionId={granted.Id}")).JsonAsync())!["items"]!.AsArray();
        Assert.Contains(history, h => h!["operations"]!.AsArray().Any(o => (string)o!["target"]! == "grant" && (string)o["op"]! == "create"));
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/v1/admin/shared-grants/{grantId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.DeleteAsync($"/v1/admin/shared-grants/{grantId}")).StatusCode);
        row = (await _w.Env.GetAsync(granted, tenantScope))!;
        Assert.Equal(HttpStatusCode.Forbidden, (await Apply(shared, World.UpdateOp(granted, tenantScope, "t3", row.RowVersion))).Item1);
        var list = (await (await _admin.GetAsync($"/v1/admin/shared-grants?definitionId={granted.Id}")).JsonAsync())!["items"]!.AsArray();
        Assert.Empty(list);
    }

    [Fact]
    public async Task Shared_grant_validation_rejects_pair_scope_and_bad_roles()
    {
        var d = await DefineViaApiAsync("G", true);
        Task<HttpResponseMessage> Post(JsonObject scope, JsonObject role) => _admin.PostJsonAsync("/v1/admin/shared-grants", new JsonObject { ["definitionId"] = d.Id, ["scope"] = scope, ["role"] = role });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(World.ScopeJson(Pair11), new JsonObject { ["type"] = "realm", ["name"] = "r" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(World.ScopeJson(ScopeRef.Global()), new JsonObject { ["type"] = "client", ["name"] = "r" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(World.ScopeJson(ScopeRef.Global()), new JsonObject { ["type"] = "weird", ["name"] = "r" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Post(World.ScopeJson(ScopeRef.Global()), new JsonObject { ["type"] = "realm", ["name"] = "r" })).StatusCode);
    }

    // ------------------------------------------------------------------ selectors and registry

    [Fact]
    public async Task Selectors_list_only_authorized_tenants_and_enrolled_applications_and_sync_status_is_read_only()
    {
        var all = (await (await _admin.GetAsync("/v1/admin/tenants")).JsonAsync())!["items"]!.AsArray();
        Assert.Equal(2, all.Count);
        var mine = (await (await _editor.GetAsync("/v1/admin/tenants")).JsonAsync())!["items"]!.AsArray();
        Assert.Equal([_w.T1.Alias], mine.Select(t => (string)t!["alias"]!).ToArray());
        var apps = (await (await _editor.GetAsync("/v1/admin/applications")).JsonAsync())!["items"]!.AsArray();
        Assert.Equal([_w.A1.KeycloakClientId], apps.Select(a => (string)a!["name"]!).ToArray());
        Assert.DoesNotContain("sa-app1-t1", (await (await _admin.GetAsync("/v1/admin/applications")).Content.ReadAsStringAsync()));   // consumer clients are not applications

        var status = (await (await _admin.GetAsync("/v1/admin/registry/sync-status")).JsonAsync())!;
        Assert.Null(status["lastRun"]);
        Assert.Equal(2, (int)status["registry"]!["tenants"]!);
        Assert.False((await _admin.PostJsonAsync("/v1/admin/registry/sync-status", new JsonObject())).IsSuccessStatusCode);   // read-only: no write route exists (Q1 B)
    }

    [Fact]
    public async Task Settings_context_filters_and_pagination_work_for_administrators()
    {
        var keys = new List<KeyDefinition>();
        for (var i = 0; i < 3; i++) keys.Add(await DefineViaApiAsync($"List.K{i}", true));
        await Apply(_admin, World.CreateOp(keys[0], ScopeRef.Global(), "g"), World.CreateOp(keys[0], Pair11, "p"), World.CreateOp(keys[0], Pair12, "other"));

        var page = (await (await _admin.GetAsync("/v1/admin/settings?limit=2")).JsonAsync())!;
        Assert.Equal(2, page["items"]!.AsArray().Count);
        Assert.Equal(3, (int)page["total"]!);
        var next = (await (await _admin.GetAsync("/v1/admin/settings?limit=2&cursor=" + Uri.EscapeDataString((string)page["nextCursor"]!))).JsonAsync())!;
        Assert.Single(next["items"]!.AsArray());
        Assert.Null(next["nextCursor"]);

        var ctx = (await (await _admin.GetAsync($"/v1/admin/settings?search=K0&tenantId={_w.T1.Id}&applicationId={_w.A1.Id}")).JsonAsync())!["items"]![0]!;
        Assert.Equal("p", (string)ctx["effective"]!["value"]!);
        Assert.Equal(2, ctx["scopes"]!.AsArray().Count);                                  // pair and global apply to this context; tenant 2's pair does not
        Assert.Equal(["tenant", "application"], ctx["creatableScopes"]!.AsArray().Select(s => (string)s!["kind"]!).ToArray());

        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/v1/admin/settings?tenantId={Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/v1/admin/settings?scope=galaxy")).StatusCode);
    }
}
