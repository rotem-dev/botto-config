using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Jobs;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Validation;
using ConfigurationService.Persistence.PostgreSql;
using ConfigurationService.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.IntegrationTests;

/// <summary>Review/QA hardening over the real API and PostgreSQL: history redaction (M6), idempotency binding (M10), duplicate keys (M12),
/// schema errors (M8), busy mapping (M1), epoch rotation (M4), internal operations port (M14), retention floor (M7).</summary>
[Collection("postgres")]
public sealed class HardeningApiTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    public async Task InitializeAsync() => _w = await World.CreateAsync(fx);
    public async Task DisposeAsync() => await _w.DisposeAsync();

    private async Task<KeyDefinition> DefineAsync(HttpClient admin, string name, bool userEditable, string type = "text", JsonObject? validation = null)
    {
        var r = await admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = name, ["type"] = type, ["userEditable"] = userEditable, ["validation"] = validation ?? new JsonObject() });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = (await r.JsonAsync())!;
        return Def(name, ModelJson.ParseType(type), userEditable: userEditable) with { Id = Guid.Parse((string)j["id"]!), RowVersion = (long)j["version"]! };
    }

    private static Task<HttpResponseMessage> PostRaw(HttpClient c, string url, string json) =>
        c.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

    private static HashSet<string> Codes(JsonNode? problem) => problem!["errors"]?.AsArray().Select(e => (string)e!["code"]!).ToHashSet() ?? [];

    // ------------------------------------------------------------------ M6

    [Fact]
    public async Task Partially_visible_history_withholds_the_note_and_the_actor()
    {
        var host = _w.StartHost(organizationAuthorization: true);
        var admin = host.Client(_w.Identity.Admin("admin-secret-actor"));
        var editor = host.Client(_w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))));
        var visible = await DefineAsync(admin, "Feature.Visible", true);
        var hidden = await DefineAsync(admin, "Secret.Internal", false);
        var pair = ScopeRef.Pair(_w.A1.Id, _w.T1.Id);

        var mixed = World.ChangeSet(World.CreateOp(visible, pair, "v"), World.CreateOp(hidden, pair, "h"));
        mixed["note"] = "rotating the internal credentials for Secret.Internal";
        Assert.Equal(HttpStatusCode.Created, (await admin.PostJsonAsync("/v1/admin/change-sets", mixed)).StatusCode);

        var asEditor = (await (await editor.GetAsync("/v1/admin/history")).JsonAsync())!;
        var entry = Assert.Single(asEditor["items"]!.AsArray())!;
        Assert.True((bool)entry["partiallyVisible"]!);
        Assert.Null(entry["note"]);
        Assert.Null(entry["actor"]);
        Assert.DoesNotContain("credentials", asEditor.ToJsonString());
        Assert.DoesNotContain("admin", asEditor.ToJsonString());   // the actor display name of the administrator
        Assert.NotNull(entry["createdUtc"]);   // the timestamp and the visible operation stay

        // a change set that is entirely visible keeps both
        var own = World.ChangeSet(World.UpdateOp(visible, pair, "v2", (await _w.Env.GetAsync(visible, pair))!.RowVersion));
        own["note"] = "bump";
        Assert.Equal(HttpStatusCode.Created, (await editor.PostJsonAsync("/v1/admin/change-sets", own)).StatusCode);
        var after = (await (await editor.GetAsync("/v1/admin/history")).JsonAsync())!;
        var full = after["items"]!.AsArray().First(i => !(bool)i!["partiallyVisible"]!)!;
        Assert.Equal("bump", (string)full["note"]!);
        Assert.NotNull(full["actor"]);

        // administrators see everything, including the note and the actor of the mixed set
        var adminView = (await (await admin.GetAsync("/v1/admin/history")).JsonAsync())!;
        Assert.Contains("credentials", adminView.ToJsonString());
        Assert.Contains("admin", adminView.ToJsonString());
    }

    // ------------------------------------------------------------------ M10

    [Fact]
    public async Task An_idempotency_key_is_bound_to_its_request_body()
    {
        var host = _w.StartHost();
        var admin = host.Client(_w.Identity.Admin());
        var key = await DefineAsync(admin, "Idem", true);
        var body = World.ChangeSet(World.CreateOp(key, ScopeRef.Global(), "once"));
        var first = await admin.PostJsonAsync("/v1/admin/change-sets", body, ("Idempotency-Key", "k-1"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var revisionAfterFirst = await _w.Env.FingerprintAsync();

        // same key, identical body: replay
        var replay = await admin.PostJsonAsync("/v1/admin/change-sets", body, ("Idempotency-Key", "k-1"));
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal((string)(await first.JsonAsync())!["changeSetId"]!, (string)(await replay.JsonAsync())!["changeSetId"]!);

        // same key, different body: never an unrelated response, and nothing is committed
        var other = World.ChangeSet(World.CreateOp(key, ScopeRef.Tenant(_w.T1.Id), "something else"));
        var reuse = await admin.PostJsonAsync("/v1/admin/change-sets", other, ("Idempotency-Key", "k-1"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reuse.StatusCode);
        Assert.Contains("idempotency_key_reuse", Codes(await reuse.JsonAsync()));
        Assert.Equal(revisionAfterFirst, await _w.Env.FingerprintAsync());

        // another principal's use of the same key is independent
        var otherAdmin = host.Client(_w.Identity.Admin("admin-2"));
        Assert.Equal(HttpStatusCode.Created, (await otherAdmin.PostJsonAsync("/v1/admin/change-sets", other, ("Idempotency-Key", "k-1"))).StatusCode);
    }

    // ------------------------------------------------------------------ M12, M8

    [Fact]
    public async Task Duplicate_json_keys_are_400_never_500()
    {
        var host = _w.StartHost();
        var admin = host.Client(_w.Identity.Admin());
        var key = await DefineAsync(admin, "Dup", true);

        foreach (var (url, json) in new[]
        {
            ("/v1/admin/change-sets", """{"operations":[],"operations":[]}"""),
            ("/v1/admin/change-sets", $$"""{"operations":[{"op":"create","op":"update","definitionId":"{{key.Id}}","scope":{"kind":"global"},"value":"x"}]}"""),
            ("/v1/admin/key-definitions", """{"name":"A","name":"B","type":"text"}"""),
            ("/v1/admin/shared-grants", """{"definitionId":"00000000-0000-0000-0000-000000000000","scope":{"kind":"global"},"role":{"type":"realm","name":"a","name":"b"}}"""),
            ("/v1/admin/rollbacks", """{"mode":"preview","mode":"commit","source":{"changeSetId":"00000000-0000-0000-0000-000000000000"}}"""),
        })
        {
            var r = await PostRaw(admin, url, json);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("invalid_json", Codes(await r.JsonAsync()));
        }

        // duplicate keys inside a stored JSON value are rejected too
        var put = await admin.PutAsync($"/v1/admin/key-definitions/{key.Id}", new StringContent("""{"type":"text","type":"json"}""", Encoding.UTF8, "application/json"));
        Assert.True(put.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.PreconditionRequired, put.StatusCode.ToString());   // 428 when If-Match is missing is checked first
    }

    [Fact]
    public async Task Json_schema_text_with_duplicate_keys_or_dangling_references_is_a_422_at_definition_time()
    {
        var admin = _w.StartHost().Client(_w.Identity.Admin());
        foreach (var schema in new[] { """{"type":"object","type":"string"}""", """{"properties":{"a":{"$ref":"#/$defs/missing"}}}""", """{"$ref":"#"}""" })
        {
            var r = await admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject
            {
                ["name"] = "Schema." + Guid.NewGuid().ToString("N")[..6], ["type"] = "json", ["validation"] = new JsonObject { ["jsonSchema"] = schema },
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.Contains("invalid_schema", Codes(await r.JsonAsync()));
        }
    }

    // ------------------------------------------------------------------ M1: busy evaluator is a retryable 503

    private sealed class BusyEvaluator : IJsonSchemaEvaluator
    {
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => [];
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null) => throw new SchemaEvaluationBusyException();
    }

    [Fact]
    public async Task A_busy_schema_evaluator_answers_503_with_retry_after_and_commits_nothing()
    {
        var key = await _w.Env.DefineAsync("Doc", ConfigurationService.Domain.Model.ValueType.Json, new ValidationRules { JsonSchema = """{"type":"object"}""" });
        var host = _w.StartHost(services: s => s.Replace(ServiceDescriptor.Singleton<IJsonSchemaEvaluator>(new BusyEvaluator())));
        var before = await _w.Env.FingerprintAsync();
        var r = await host.Client(_w.Identity.Admin()).PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(key, ScopeRef.Global(), new JsonObject())));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.True(r.Headers.Contains("Retry-After"));
        Assert.Equal(before, await _w.Env.FingerprintAsync());
    }

    // ------------------------------------------------------------------ M4: epoch rotation

    [Fact]
    public async Task Rotating_the_epoch_changes_it_keeps_the_revision_number_and_clients_see_a_new_etag()
    {
        var key = await _w.Env.DefineAsync("E");
        await _w.Env.ApplyAsync(ConfigurationService.Domain.Changes.OperationRequest.Create(key.Id, ScopeRef.Global(), J("\"x\"")));
        var host = _w.StartHost();
        var consumer = host.Client(_w.Identity.Consumer("sa-app1-t1"));
        var before = await consumer.GetAsync("/v1/runtime/configuration");
        var etagBefore = before.Headers.ETag!.Tag;
        Revision revBefore;
        await using (var read = await _w.Db.ApiStore.BeginReadAsync()) revBefore = await read.GetRevisionAsync();

        var exit = await JobRunner.RunAsync(["--job", "rotate-epoch", $"--ConnectionStrings:Configuration={_w.Db.ApiConnectionString}"]);
        Assert.Equal(0, exit);

        Revision revAfter;
        await using (var read = await _w.Db.ApiStore.BeginReadAsync()) revAfter = await read.GetRevisionAsync();
        Assert.NotEqual(revBefore.Epoch, revAfter.Epoch);
        Assert.Equal(revBefore.Number, revAfter.Number);
        var after = await consumer.GetAsync("/v1/runtime/configuration");
        Assert.NotEqual(etagBefore, after.Headers.ETag!.Tag);
        // a client holding the old ETag no longer gets 304: it must refetch
        var conditional = new HttpRequestMessage(HttpMethod.Get, "/v1/runtime/configuration");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", etagBefore);
        conditional.Headers.Authorization = consumer.DefaultRequestHeaders.Authorization;
        Assert.Equal(HttpStatusCode.OK, (await host.CreateClient().SendAsync(conditional)).StatusCode);

        // writers keep working after the rotation
        await _w.Env.ApplyAsync(ConfigurationService.Domain.Changes.OperationRequest.Create(key.Id, ScopeRef.Tenant(_w.T1.Id), J("\"y\"")));
    }

    // ------------------------------------------------------------------ M14: internal operations port

    internal sealed class LocalPortFilter : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            // TestServer has no real listener: let a test header stand in for the port the connection arrived on.
            app.Use((ctx, n) =>
            {
                if (int.TryParse(ctx.Request.Headers["X-Test-Local-Port"], out var port)) ctx.Connection.LocalPort = port;
                return n(ctx);
            });
            next(app);
        };
    }

    [Fact]
    public async Task Health_and_metrics_stay_on_the_main_listener_by_default_and_move_to_the_internal_port_when_configured()
    {
        var plain = _w.StartHost();
        foreach (var path in new[] { "/healthz", "/health/live", "/metrics" })
            Assert.Equal(HttpStatusCode.OK, (await plain.Client().GetAsync(path)).StatusCode);

        var split = _w.StartHost(settings: new() { ["Service:OperationsPort"] = "9090" }, services: s => s.AddTransient<IStartupFilter, LocalPortFilter>());
        foreach (var path in new[] { "/healthz", "/health/live", "/readyz", "/health/ready", "/metrics" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await split.Client().GetAsync(path)).StatusCode);   // the public listener does not serve them
            var internalRequest = new HttpRequestMessage(HttpMethod.Get, path);
            internalRequest.Headers.Add("X-Test-Local-Port", "9090");
            Assert.True((await split.CreateClient().SendAsync(internalRequest)).StatusCode is HttpStatusCode.OK, path);
        }
        // the API itself is unaffected
        Assert.Equal(HttpStatusCode.OK, (await split.Client(_w.Identity.Admin()).GetAsync("/v1/admin/me")).StatusCode);
    }

    // ------------------------------------------------------------------ M7: retention floor through the job entry point

    [Fact]
    public async Task The_retention_job_refuses_a_window_below_two_years_and_prunes_nothing()
    {
        var key = await _w.Env.DefineAsync("Old");
        _w.Env.Clock.UtcNow = DateTime.UtcNow.AddYears(-3);
        var old = await _w.Env.ApplyAsync(ConfigurationService.Domain.Changes.OperationRequest.Create(key.Id, ScopeRef.Global(), J("\"x\"")));
        _w.Env.Clock.UtcNow = DateTime.UtcNow;

        var exit = await JobRunner.RunAsync(["--job", "retention", $"--ConnectionStrings:Retention={_w.Db.RetentionConnectionString}", "--Retention:RetentionYears=1"]);
        Assert.Equal(1, exit);
        await using (var read = await _w.Db.ApiStore.BeginReadAsync()) Assert.NotNull(await read.Reader.GetChangeSetAsync(old.Id));

        Assert.Equal(0, await JobRunner.RunAsync(["--job", "retention", $"--ConnectionStrings:Retention={_w.Db.RetentionConnectionString}", "--Retention:RetentionYears=2"]));
        await using (var read = await _w.Db.ApiStore.BeginReadAsync()) Assert.Null(await read.Reader.GetChangeSetAsync(old.Id));
    }
}
