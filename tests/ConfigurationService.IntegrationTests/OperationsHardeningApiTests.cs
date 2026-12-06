using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Validation;
using ConfigurationService.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ConfigurationService.IntegrationTests;

/// <summary>Second hardening round over the real API: operations-port isolation (N5), readiness on a broken regex guard (N2) and stuck evaluation slots (N1), rollback timeout reporting (N6).</summary>
[Collection("postgres")]
public sealed class OperationsHardeningApiTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    public async Task InitializeAsync() => _w = await World.CreateAsync(fx);
    public async Task DisposeAsync() => await _w.DisposeAsync();

    private static HttpRequestMessage OnPort(string path, int port, string? token = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, path);
        r.Headers.Add("X-Test-Local-Port", port.ToString());
        if (token is not null) r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return r;
    }

    private static async Task<HttpStatusCode> WaitForReadinessAsync(HttpClient c, bool expectReady)
    {
        HttpStatusCode last = default;
        for (var i = 0; i < 100; i++)
        {
            last = (await c.GetAsync("/readyz")).StatusCode;
            if (expectReady ? last == HttpStatusCode.OK : last == HttpStatusCode.ServiceUnavailable) return last;
            await Task.Delay(100);
        }
        return last;
    }

    // ------------------------------------------------------------------ N5

    [Fact]
    public async Task The_operations_port_serves_only_operations_routes_and_the_main_listener_never_serves_them()
    {
        var host = _w.StartHost(settings: new() { ["Service:OperationsPort"] = "9090" }, services: s => s.AddTransient<IStartupFilter, HardeningApiTests.LocalPortFilter>());
        var admin = _w.Identity.Admin();
        var consumer = _w.Identity.Consumer("sa-app1-t1");

        foreach (var path in new[] { "/v1/admin/me", "/v1/runtime/configuration", "/v1/admin/history", "/nope" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await host.CreateClient().SendAsync(OnPort(path, 9090, admin))).StatusCode);   // authenticated
            Assert.Equal(HttpStatusCode.NotFound, (await host.CreateClient().SendAsync(OnPort(path, 9090))).StatusCode);          // anonymous: 404, never 401
        }
        Assert.Equal(HttpStatusCode.NotFound, (await host.CreateClient().SendAsync(OnPort("/v1/runtime/configuration", 9090, consumer))).StatusCode);
        foreach (var path in new[] { "/healthz", "/health/live", "/metrics" })
            Assert.Equal(HttpStatusCode.OK, (await host.CreateClient().SendAsync(OnPort(path, 9090))).StatusCode);

        // the public listener: API as before, no operations routes
        Assert.Equal(HttpStatusCode.OK, (await host.Client(admin).GetAsync("/v1/admin/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client(consumer).GetAsync("/v1/runtime/configuration")).StatusCode);
        foreach (var path in new[] { "/healthz", "/health/live", "/readyz", "/metrics" })
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client().GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Without_an_operations_port_nothing_is_hidden_and_the_documented_default_holds()
    {
        var host = _w.StartHost(services: s => s.AddTransient<IStartupFilter, HardeningApiTests.LocalPortFilter>());
        Assert.Equal(HttpStatusCode.OK, (await host.CreateClient().SendAsync(OnPort("/healthz", 9090))).StatusCode);   // any port: the main listener serves them
        Assert.Equal(HttpStatusCode.OK, (await host.CreateClient().SendAsync(OnPort("/v1/admin/me", 9090, _w.Identity.Admin()))).StatusCode);
    }

    // ------------------------------------------------------------------ N2

    private sealed class FailingApplier : IRegexGuardApplier { public bool Apply(TimeSpan timeout) => false; }

    [Fact]
    public async Task A_regex_guard_that_did_not_apply_fails_readiness_by_default_and_is_visible_in_logs_and_metrics()
    {
        var host = _w.StartHost(services: s => s.Replace(ServiceDescriptor.Singleton<IRegexGuardApplier, FailingApplier>()));
        var client = host.Client();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await WaitForReadinessAsync(client, expectReady: false));
        Assert.Equal("regex timeout guard not in effect", await (await client.GetAsync("/readyz")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);   // liveness is unaffected: a restart would not help
        Assert.Contains(host.Logs.Lines, l => l.Contains("|Warning|") && l.Contains("regex match timeout could not be applied"));
        var metrics = await (await client.GetAsync("/metrics")).Content.ReadAsStringAsync();
        Assert.Matches(@"(?m)^configuration_regex_guard_failures \d+$", metrics);
        Assert.Contains("configuration_readiness_failures{reason=\"regex_guard\"}", metrics);
    }

    [Fact]
    public async Task The_regex_guard_requirement_can_be_relaxed_to_a_warning()
    {
        var host = _w.StartHost(settings: new() { ["Limits:RequireEffectiveRegexGuard"] = "false" }, services: s => s.Replace(ServiceDescriptor.Singleton<IRegexGuardApplier, FailingApplier>()));
        Assert.Equal(HttpStatusCode.OK, await WaitForReadinessAsync(host.Client(), expectReady: true));
        Assert.Contains(host.Logs.Lines, l => l.Contains("|Warning|") && l.Contains("regex match timeout could not be applied"));
    }

    // ------------------------------------------------------------------ N1

    private sealed class StuckEvaluator(SchemaSlotStatus status) : IJsonSchemaEvaluator, ISchemaEvaluationMonitor
    {
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => [];
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null) => [];
        public SchemaSlotStatus GetSlotStatus() => status;
    }

    [Fact]
    public async Task Readiness_fails_when_every_schema_evaluation_slot_is_stuck_and_degrades_gracefully_otherwise()
    {
        var exhausted = _w.StartHost(services: s => s.Replace(ServiceDescriptor.Singleton<IJsonSchemaEvaluator>(new StuckEvaluator(new SchemaSlotStatus(2, 2, 2)))));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await WaitForReadinessAsync(exhausted.Client(), expectReady: false));
        Assert.Equal("schema evaluation slots exhausted", await (await exhausted.Client().GetAsync("/readyz")).Content.ReadAsStringAsync());

        var partial = _w.StartHost(services: s => s.Replace(ServiceDescriptor.Singleton<IJsonSchemaEvaluator>(new StuckEvaluator(new SchemaSlotStatus(2, 2, 1)))));
        Assert.Equal(HttpStatusCode.OK, await WaitForReadinessAsync(partial.Client(), expectReady: true));   // one stuck slot: metric only

        var relaxed = _w.StartHost(settings: new() { ["Limits:FailReadinessOnStuckSlots"] = "false" },
            services: s => s.Replace(ServiceDescriptor.Singleton<IJsonSchemaEvaluator>(new StuckEvaluator(new SchemaSlotStatus(2, 2, 2)))));
        Assert.Equal(HttpStatusCode.OK, await WaitForReadinessAsync(relaxed.Client(), expectReady: true));
    }

    [Fact]
    public async Task The_real_evaluator_exports_the_stuck_slot_gauge()
    {
        var host = _w.StartHost();
        _ = host.Services.GetRequiredService<IJsonSchemaEvaluator>();
        var metrics = await (await host.Client().GetAsync("/metrics")).Content.ReadAsStringAsync();
        Assert.Matches(@"(?m)^configuration_schema_evaluation_stuck_slots \d+$", metrics);
        Assert.Matches(@"(?m)^configuration_schema_evaluation_slots \d+$", metrics);
    }

    // ------------------------------------------------------------------ N6

    private sealed class SwitchEvaluator(IJsonSchemaEvaluator inner) : IJsonSchemaEvaluator
    {
        public volatile bool TimeOut;
        public IReadOnlyList<ValidationError> CheckSchema(string schemaText) => inner.CheckSchema(schemaText);
        public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null) =>
            TimeOut ? [new("validation_timeout", "Validation took too long.", "/value")] : inner.Evaluate(schemaText, instance, budget);
    }

    private static HashSet<string> Codes(JsonNode? problem) => problem!["errors"]?.AsArray().Select(e => (string)e!["code"]!).ToHashSet() ?? [];

    [Fact]
    public async Task A_rollback_whose_schema_evaluation_times_out_is_a_422_validation_timeout_for_administrators_and_stays_generic_for_others()
    {
        var evaluator = new SwitchEvaluator(new JsonSchemaNetEvaluator());
        var host = _w.StartHost(organizationAuthorization: true, services: s => s.Replace(ServiceDescriptor.Singleton<IJsonSchemaEvaluator>(evaluator)));
        var admin = host.Client(_w.Identity.Admin());
        var editor = host.Client(_w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))));
        var created = await admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject
        {
            ["name"] = "Doc.Rollback", ["type"] = "json", ["userEditable"] = true, ["validation"] = new JsonObject { ["jsonSchema"] = """{"type":"object"}""" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = Builders.Def("Doc.Rollback", ConfigurationService.Domain.Model.ValueType.Json, userEditable: true) with { Id = Guid.Parse((string)(await created.JsonAsync())!["id"]!) };
        var pair = ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
        Assert.Equal(HttpStatusCode.Created, (await admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(key, pair, new JsonObject { ["a"] = 1 })))).StatusCode);
        var version = (await _w.Env.GetAsync(key, pair))!.RowVersion;
        var second = await admin.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.UpdateOp(key, pair, new JsonObject { ["b"] = 2 }, version)));
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var csId = (string)(await second.JsonAsync())!["changeSetId"]!;
        evaluator.TimeOut = true;

        foreach (var mode in new[] { "preview", "commit" })
        {
            JsonObject Body() => new() { ["mode"] = mode, ["source"] = new JsonObject { ["changeSetId"] = csId } };
            var asAdmin = await admin.PostJsonAsync("/v1/admin/rollbacks", Body());
            Assert.Equal(HttpStatusCode.UnprocessableEntity, asAdmin.StatusCode);
            Assert.Contains("validation_timeout", Codes(await asAdmin.JsonAsync()));

            var asEditor = await editor.PostJsonAsync("/v1/admin/rollbacks", Body());
            Assert.Equal(HttpStatusCode.UnprocessableEntity, asEditor.StatusCode);
            Assert.Equal(["ineligible"], Codes(await asEditor.JsonAsync()));   // Q6 A: generic for non-administrators
        }

        // once the evaluator is healthy again the same rollback is possible
        evaluator.TimeOut = false;
        var preview = await admin.PostJsonAsync("/v1/admin/rollbacks", new JsonObject { ["mode"] = "preview", ["source"] = new JsonObject { ["changeSetId"] = csId } });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
    }
}
