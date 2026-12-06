using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using Microsoft.IdentityModel.Tokens;

namespace ConfigurationService.IntegrationTests;

/// <summary>JWT validation, principal construction and problem-details mapping through the real HTTP pipeline (ADR-0002).</summary>
[Collection("postgres")]
public sealed class AuthTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private ApiHost _api = null!;
    public async Task InitializeAsync() { _w = await World.CreateAsync(fx); _api = _w.StartHost(); }
    public async Task DisposeAsync() => await _w.DisposeAsync();

    private Task<HttpResponseMessage> Me(string? token) => _api.Client(token).GetAsync("/v1/admin/me");

    [Fact]
    public async Task Missing_token_is_401_with_challenge_and_problem_details()
    {
        var r = await Me(null);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("Bearer", r.Headers.WwwAuthenticate.ToString());
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType!.MediaType);
        var body = (await r.JsonAsync())!;
        Assert.Equal(401, (int)body["status"]!);
    }

    [Fact]
    public async Task Invalid_tokens_are_rejected_with_401_and_no_detail()
    {
        var id = _w.Identity;
        var tokens = new Dictionary<string, string>
        {
            ["wrong issuer"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, issuer: "https://other.test/realms/prod"),
            ["wrong audience"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, audience: "someone-else"),
            ["expired"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, expires: DateTime.UtcNow.AddMinutes(-10), notBefore: DateTime.UtcNow.AddMinutes(-20)),
            ["not yet valid"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, notBefore: DateTime.UtcNow.AddMinutes(10), expires: DateTime.UtcNow.AddMinutes(20)),
            ["foreign signature (same kid)"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, key: id.OtherKey),
            ["symmetric HS256"] = id.Mint(new() { ["resource_access"] = AdminRoles() }, key: new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))), algorithm: SecurityAlgorithms.HmacSha256),
            ["alg none"] = UnsignedToken(),
            ["garbage"] = "not.a.jwt",
        };
        foreach (var (name, token) in tokens)
        {
            var r = await Me(token);
            Assert.True(r.StatusCode == HttpStatusCode.Unauthorized, $"{name} should be 401 but was {(int)r.StatusCode}");
            Assert.DoesNotContain("IDX", await r.Content.ReadAsStringAsync());   // no validator internals in the response
        }
    }

    [Fact]
    public async Task Skew_within_60_seconds_is_tolerated_beyond_it_is_not()
    {
        var id = _w.Identity;
        var justExpired = id.Mint(new() { ["resource_access"] = AdminRoles() }, expires: DateTime.UtcNow.AddSeconds(-30), notBefore: DateTime.UtcNow.AddMinutes(-10));
        var longExpired = id.Mint(new() { ["resource_access"] = AdminRoles() }, expires: DateTime.UtcNow.AddSeconds(-120), notBefore: DateTime.UtcNow.AddMinutes(-10));
        Assert.Equal(HttpStatusCode.OK, (await Me(justExpired)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(longExpired)).StatusCode);
    }

    [Fact]
    public async Task Valid_token_without_the_api_scope_is_403()
    {
        var token = _w.Identity.Mint(new() { ["scope"] = "openid profile", ["resource_access"] = AdminRoles() });
        Assert.Equal(HttpStatusCode.Forbidden, (await Me(token)).StatusCode);
        var none = _w.Identity.Mint(new() { ["scope"] = null, ["resource_access"] = AdminRoles() });
        Assert.Equal(HttpStatusCode.Forbidden, (await Me(none)).StatusCode);
    }

    [Fact]
    public async Task Administrator_role_on_the_api_audience_client_is_accepted_and_describes_capabilities()
    {
        var r = await Me(_w.Identity.Admin());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var me = (await r.JsonAsync())!;
        Assert.Equal("administrator", (string)me["principalType"]!);
        Assert.Equal("test", (string)me["environment"]!);
        Assert.True((bool)me["capabilities"]!["manageDefinitions"]!);
    }

    [Fact]
    public async Task Admin_role_in_the_wrong_place_or_shape_grants_nothing()
    {
        var id = _w.Identity;
        var cases = new Dictionary<string, string>
        {
            ["role on another client"] = id.Human("u1", resourceAccess: new() { ["other-client"] = new Dictionary<string, object> { ["roles"] = new[] { "platform-admin" } } }),
            ["realm role of that name"] = id.Human("u2", realmRoles: ["platform-admin"]),
            ["nested in an organization"] = id.Human("u3", organization: new() { ["t1"] = new Dictionary<string, object>
                { ["id"] = _w.T1.KeycloakOrgId.ToString(), ["resource_access"] = new Dictionary<string, object> { [TestIdentity.Audience] = new Dictionary<string, object> { ["roles"] = new[] { "platform-admin" } } } } }),
            ["roles not an array"] = id.Mint(new() { ["resource_access"] = new Dictionary<string, object> { [TestIdentity.Audience] = new Dictionary<string, object> { ["roles"] = "platform-admin" } } }),
        };
        foreach (var (name, token) in cases)
            Assert.True((await Me(token)).StatusCode == HttpStatusCode.Forbidden, name);
    }

    [Fact]
    public async Task Consumer_tokens_reach_runtime_only_and_unregistered_or_inactive_clients_are_denied()
    {
        var consumer = _w.Identity.Consumer("sa-app1-t1");
        Assert.Equal(HttpStatusCode.Forbidden, (await Me(consumer)).StatusCode);                        // consumer denied admin
        Assert.Equal(HttpStatusCode.OK, (await _api.Client(consumer).GetAsync("/v1/runtime/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(_w.Identity.Admin()).GetAsync("/v1/runtime/configuration")).StatusCode);   // admin is not a consumer
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(_w.Identity.Consumer("not-in-registry")).GetAsync("/v1/runtime/configuration")).StatusCode);

        // registry deactivation is checked per request
        await using (var uow = await _w.Db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.UpsertServiceAccountAsync(_w.SaApp1Tenant1 with { Active = false });
            await uow.CommitAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(consumer).GetAsync("/v1/runtime/configuration")).StatusCode);
    }

    [Fact]
    public async Task A_service_account_token_that_also_looks_like_a_human_session_is_ambiguous_and_denied()
    {
        var token = _w.Identity.Mint(new() { ["azp"] = "sa-app1-t1", ["sid"] = "session-1" });
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(token).GetAsync("/v1/runtime/configuration")).StatusCode);
        var disagreeing = _w.Identity.Mint(new() { ["azp"] = "sa-app1-t1", ["client_id"] = "sa-app2-t2" });
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(disagreeing).GetAsync("/v1/runtime/configuration")).StatusCode);
    }

    [Fact]
    public async Task Organization_derived_authorization_is_off_by_default_even_with_perfect_organization_claims()
    {
        var token = _w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor")));
        Assert.Equal(HttpStatusCode.Forbidden, (await Me(token)).StatusCode);   // default host: switch off

        using var enabled = _w.StartHost(organizationAuthorization: true);
        var r = await enabled.Client(token).GetAsync("/v1/admin/me");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("pairEditor", (string)(await r.JsonAsync())!["principalType"]!);
    }

    [Fact]
    public async Task Tenant_privileges_are_evaluated_per_organization_by_stable_id()
    {
        // The editor holds the role in Tenant A only; the same role name in Tenant B must not exist for them.
        using var api = _w.StartHost(organizationAuthorization: true);
        var def = await _w.Env.DefineAsync("Edit.Me");
        var pairB = ScopeRef.Pair(_w.A1.Id, _w.T2.Id);
        var pairA = ScopeRef.Pair(_w.A1.Id, _w.T1.Id);
        // service accounts make the pairs "active" in the registry
        await using (var uow = await _w.Db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.UpsertServiceAccountAsync(new ServiceAccount(Guid.NewGuid(), "sa-app1-t2", _w.A1.Id, _w.T2.Id, true));
            await uow.CommitAsync();
        }
        var token = _w.Identity.Human("editor-a", organization: TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor")));
        var client = api.Client(token);

        var inA = await client.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(def, pairA, "a")));
        Assert.Equal(HttpStatusCode.Created, inA.StatusCode);
        var inB = await client.PostJsonAsync("/v1/admin/change-sets", World.ChangeSet(World.CreateOp(def, pairB, "b")));
        Assert.Equal(HttpStatusCode.Forbidden, inB.StatusCode);   // acceptance check 2

        // an organization entry whose alias does not match the registry, or an id that is unknown, grants nothing
        var wrongAlias = _w.Identity.Human("editor-x", organization: new() { ["not-t1"] = ((Dictionary<string, object>)TestIdentity.Org(_w.T1, (_w.A1.KeycloakClientId, "configuration-editor"))["t1"]) });
        Assert.Equal(HttpStatusCode.Forbidden, (await api.Client(wrongAlias).GetAsync("/v1/admin/me")).StatusCode);
        var unknownId = _w.Identity.Human("editor-y", organization: new() { ["t1"] = new Dictionary<string, object> { ["id"] = Guid.NewGuid().ToString(),
            ["resource_access"] = new Dictionary<string, object> { [_w.A1.KeycloakClientId] = new Dictionary<string, object> { ["roles"] = new[] { "configuration-editor" } } } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await api.Client(unknownId).GetAsync("/v1/admin/me")).StatusCode);
        // a top-level role never grants a tenant privilege
        var flattened = _w.Identity.Human("editor-z", resourceAccess: new() { [_w.A1.KeycloakClientId] = new Dictionary<string, object> { ["roles"] = new[] { "configuration-editor" } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await api.Client(flattened).GetAsync("/v1/admin/me")).StatusCode);
    }

    [Fact]
    public async Task Unknown_paths_and_unmapped_methods_never_leak_and_anonymous_operations_endpoints_work()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client().GetAsync("/v1/nothing")).StatusCode);   // deny by default
        Assert.Equal(HttpStatusCode.OK, (await _api.Client().GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _api.Client().GetAsync("/metrics")).StatusCode);
        // readiness needs the dispatcher to have polled
        HttpStatusCode ready = default;
        for (var i = 0; i < 30 && ready != HttpStatusCode.OK; i++) { ready = (await _api.Client().GetAsync("/health/ready")).StatusCode; if (ready != HttpStatusCode.OK) await Task.Delay(100); }
        Assert.Equal(HttpStatusCode.OK, ready);
    }

    private static Dictionary<string, object> AdminRoles() => new() { [TestIdentity.Audience] = new Dictionary<string, object> { ["roles"] = new[] { "platform-admin" } } };

    private static string UnsignedToken()
    {
        static string B64(string s) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(s));
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        return $"{B64("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64($"{{\"iss\":\"{TestIdentity.Issuer}\",\"aud\":\"{TestIdentity.Audience}\",\"sub\":\"x\",\"exp\":{exp},\"scope\":\"configuration-api\"}}")}.";
    }
}
