using System.Net;
using System.Text;
using ConfigurationService.Api.Jobs;
using ConfigurationService.Domain.Registry;
using ConfigurationService.TestSupport;
using Xunit;

namespace ConfigurationService.UnitTests;

/// <summary>KeycloakRegistrySource against a fake HTTP handler shaped like Keycloak 26.8 (organizations list, clients with attributes, first/max paging).</summary>
public sealed class KeycloakRegistrySourceTests
{
    private const string Acme = "859bafe4-29a6-4a8e-865c-15556b0ca4fb";
    private const string Beta = "d10417f0-14ed-4bc5-83c1-ab7e82225127";

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string TestClientSecret = "test-sync-client-secret-7f3a";

    private static KeycloakSyncOptions Options(int pageSize = 100) => new()
    {
        Authority = "https://kc.test/auth/realms/configuration-dev", ClientId = "configuration-registry-sync", ClientSecret = TestClientSecret, PageSize = pageSize,
    };

    private static HttpResponseMessage Route(HttpRequestMessage r, string orgs, string clients)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/token")) return Json("""{"access_token":"t"}""");
        if (path.EndsWith("/organizations")) return Json(orgs);
        if (path.EndsWith("/clients")) return Json(clients);
        return Json("{}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reads_organizations_applications_and_service_accounts()
    {
        var orgs = """[{"id":"@ACME@","alias":"acme","name":"Acme","enabled":true,"attributes":{"x":["y"]}},{"id":"@BETA@","alias":"beta","name":"Beta"},{"id":"not-a-guid","alias":"bad"}]""".Replace("@ACME@", Acme).Replace("@BETA@", Beta);
        var clients = """
        [{"clientId":"billing","name":"Billing","attributes":{"configuration.application":"true"}},
         {"clientId":"billing-acme","serviceAccountsEnabled":true,"attributes":{"configuration.application-client-id":"billing","configuration.organization-id":"@ACME@"}},
         {"clientId":"no-attrs"},
         {"clientId":"not-a-service-account","serviceAccountsEnabled":false,"attributes":{"configuration.application-client-id":"billing","configuration.organization-id":"@ACME@"}}]
        """.Replace("@ACME@", Acme);
        var handler = new FakeHandler(r => Route(r, orgs, clients));
        var snap = await new KeycloakRegistrySource(new HttpClient(handler), Options()).ReadAsync();

        Assert.Equal(["acme", "beta"], snap.Tenants.Select(t => t.Alias).Order());
        Assert.Equal(Guid.Parse(Acme), snap.Tenants.Single(t => t.Alias == "acme").OrgId);
        Assert.Equal("billing", snap.Applications.Single().ClientId);
        var sa = snap.ServiceAccounts.Single();
        Assert.Equal(("billing-acme", "billing", Guid.Parse(Acme)), (sa.ClientId, sa.ApplicationClientId, sa.OrgId));
        Assert.Contains(handler.Urls, u => u.StartsWith("https://kc.test/auth/admin/realms/configuration-dev/organizations?first=0&max=100"));
    }

    [Fact]
    public async Task Pages_through_organizations_with_first_and_max()
    {
        string Org(int i) => "{\"id\":\"" + Guid.NewGuid() + "\",\"alias\":\"o" + i + "\",\"name\":\"O" + i + "\"}";
        var handler = new FakeHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token")) return Json("""{"access_token":"t"}""");
            if (r.RequestUri.AbsolutePath.EndsWith("/clients")) return Json("[]");
            var q = System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query);
            var first = int.Parse(q["first"]!); var max = int.Parse(q["max"]!);
            return Json("[" + string.Join(",", Enumerable.Range(first, 5).Where(i => i < first + max && i < 5).Select(Org)) + "]");
        });
        // 5 organizations, page size 2: pages at first=0,2,4.
        var snap = await new KeycloakRegistrySource(new HttpClient(handler), Options(2)).ReadAsync();
        Assert.Equal(5, snap.Tenants.Count);
        Assert.Contains(handler.Urls, u => u.Contains("/organizations?first=2&max=2"));
        Assert.Contains(handler.Urls, u => u.Contains("/organizations?first=4&max=2"));
    }

    [Fact]
    public async Task Server_ignoring_paging_fails_the_run_instead_of_returning_a_partial_list()
    {
        var orgs = """[{"id":"@ACME@","alias":"acme","name":"Acme"},{"id":"@BETA@","alias":"beta","name":"Beta"}]""".Replace("@ACME@", Acme).Replace("@BETA@", Beta);
        var handler = new FakeHandler(r => Route(r, orgs, "[]"));
        var ex = await Assert.ThrowsAsync<RegistrySourceException>(() => new KeycloakRegistrySource(new HttpClient(handler), Options(2)).ReadAsync());
        Assert.Contains("repeated page", ex.Message);
    }

    [Fact]
    public async Task Listing_that_never_ends_fails_at_the_page_cap()
    {
        var handler = new FakeHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token")) return Json("""{"access_token":"t"}""");
            var first = int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query)["first"]!);
            return Json("[{\"id\":\"" + Guid.NewGuid() + "\",\"alias\":\"o" + first + "\"}]");   // always a full page of 1, never a short one
        });
        var ex = await Assert.ThrowsAsync<RegistrySourceException>(() => new KeycloakRegistrySource(new HttpClient(handler), Options(1)).ReadAsync());
        Assert.Contains("did not end", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Page_size_below_one_is_rejected_before_any_request(int pageSize)
    {
        var handler = new FakeHandler(r => Json("[]"));
        var ex = await Assert.ThrowsAsync<RegistrySourceException>(() => new KeycloakRegistrySource(new HttpClient(handler), Options(pageSize)).ReadAsync());
        Assert.Equal($"KeycloakSync:PageSize must be at least 1 (configured: {pageSize}). Nothing was synced.", ex.Message);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task Bad_page_size_reaches_the_logged_detail_of_the_sync_result()
    {
        var store = new InMemoryStore();
        var result = await Sync(store, new FakeHandler(r => Json("[]")), Options(0)).RunAsync();
        Assert.Equal("source_unavailable", result.ErrorCode);
        Assert.Equal(nameof(RegistrySourceException), result.FailureType);
        Assert.Contains("KeycloakSync:PageSize must be at least 1 (configured: 0)", result.FailureDetail);
    }

    private const string SecretInBody = "body-with-secret-hint";

    private static RegistrySyncService Sync(InMemoryStore store, FakeHandler handler, KeycloakSyncOptions? options = null) =>
        new(store, new KeycloakRegistrySource(new HttpClient(handler), options ?? Options()), store, store, new FakeClock(DateTime.UtcNow));

    private static void AssertSafe(string? detail)
    {
        Assert.NotNull(detail);
        Assert.DoesNotContain(SecretInBody, detail);
        Assert.DoesNotContain("super-secret-token", detail);
        Assert.DoesNotContain("client_secret", detail);
        Assert.DoesNotContain(TestClientSecret, detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]   // Keycloak: invalid_client (wrong secret or unknown client id)
    [InlineData(HttpStatusCode.BadRequest)]     // Keycloak: unauthorized_client (service accounts disabled)
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Token_endpoint_failure_reaches_the_logged_detail_with_status_and_hint(HttpStatusCode code)
    {
        var handler = new FakeHandler(_ => Json("{\"error\":\"invalid_client\",\"error_description\":\"" + SecretInBody + "\"}", code));
        var store = new InMemoryStore();
        var result = await Sync(store, handler).RunAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("source_unavailable", result.ErrorCode);
        Assert.Equal(nameof(KeycloakTokenException), result.FailureType);
        Assert.Equal($"Keycloak token endpoint returned {(int)code}. {KeycloakTokenException.Hint}", result.FailureDetail);
        Assert.Contains("KeycloakSync:ClientId", result.FailureDetail);
        Assert.Contains("KeycloakSync:ClientSecret", result.FailureDetail);
        AssertSafe(result.FailureDetail);
        Assert.Single(handler.Urls);   // no admin call without a token
    }

    [Theory]
    [InlineData("""{"token_type":"Bearer"}""")]
    [InlineData("""{"access_token":""}""")]
    [InlineData("not json " + SecretInBody)]
    public async Task Token_response_without_access_token_is_a_safe_failure(string body)
    {
        var result = await Sync(new InMemoryStore(), new FakeHandler(_ => Json(body))).RunAsync();
        Assert.Equal(nameof(KeycloakTokenException), result.FailureType);
        Assert.StartsWith("Keycloak token endpoint failed: the response has no access_token.", result.FailureDetail);
        AssertSafe(result.FailureDetail);
    }

    [Fact]
    public async Task Token_endpoint_unreachable_is_a_safe_failure_without_the_url()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "https://kc.test/?detail=sensitive"));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal(nameof(KeycloakTokenException), result.FailureType);
        Assert.StartsWith("Keycloak token endpoint failed: no response (ConnectionError).", result.FailureDetail);
        Assert.DoesNotContain("sensitive", result.FailureDetail);
    }

    [Theory]
    [InlineData(true, "Keycloak token endpoint failed: timeout.", nameof(KeycloakTokenException))]
    [InlineData(false, "Keycloak Admin API timed out for /organizations. Nothing was synced.", nameof(RegistrySourceException))]
    public async Task HttpClient_timeout_is_a_safe_source_failure_not_a_cancellation(bool atToken, string expectedStart, string expectedType)
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token") && !atToken
            ? Json("""{"access_token":"t"}""") : throw new TaskCanceledException("timeout", new TimeoutException()));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal("source_unavailable", result.ErrorCode);
        Assert.Equal(expectedType, result.FailureType);
        Assert.StartsWith(expectedStart, result.FailureDetail);
        AssertSafe(result.FailureDetail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_still_stops_the_run(bool atToken)
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token") && !atToken) return Json("""{"access_token":"t"}""");
            cts.Cancel();
            throw new TaskCanceledException(null, null, cts.Token);
        });
        var store = new InMemoryStore();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sync(store, handler).RunAsync(cts.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Admin_api_401_and_403_reach_the_logged_detail_through_the_sync_service(HttpStatusCode code)
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token")
            ? Json("""{"access_token":"super-secret-token"}""") : Json("{\"error\":\"" + SecretInBody + "\"}", code));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal("source_unavailable", result.ErrorCode);
        Assert.Equal(nameof(KeycloakAdminAccessException), result.FailureType);
        Assert.Equal($"Keycloak Admin API returned {(int)code}. {KeycloakAdminAccessException.Hint}", result.FailureDetail);
        AssertSafe(result.FailureDetail);
    }

    [Fact]
    public async Task Admin_api_other_error_status_reaches_the_logged_detail_with_status_and_path()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token")
            ? Json("""{"access_token":"super-secret-token"}""") : Json("{\"error\":\"" + SecretInBody + "\"}", HttpStatusCode.ServiceUnavailable));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal(nameof(RegistrySourceException), result.FailureType);
        Assert.Equal("Keycloak Admin API returned 503 for /organizations. Nothing was synced.", result.FailureDetail);
        AssertSafe(result.FailureDetail);
    }

    [Fact]
    public async Task Bearer_is_set_per_request_not_on_the_shared_client()
    {
        var auth = new List<string?>();
        var handler = new FakeHandler(r => { if (!r.RequestUri!.AbsolutePath.EndsWith("/token")) auth.Add(r.Headers.Authorization?.ToString()); return Route(r, "[]", "[]"); });
        var http = new HttpClient(handler);
        await new KeycloakRegistrySource(http, Options()).ReadAsync();
        Assert.NotEmpty(auth);
        Assert.All(auth, a => Assert.Equal("Bearer t", a));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Admin_api_401_and_403_throw_a_hint_without_tokens(HttpStatusCode code)
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Json("""{"access_token":"super-secret-token"}""") : Json("""{"error":"x"}""", code));
        var ex = await Assert.ThrowsAsync<KeycloakAdminAccessException>(() => new KeycloakRegistrySource(new HttpClient(handler), Options()).ReadAsync());
        Assert.Equal((int)code, ex.StatusCode);
        Assert.Contains("kc-admin-api", ex.Message);
        Assert.Contains("realm-management", ex.Message);
        Assert.DoesNotContain("super-secret-token", ex.Message);
    }

    [Fact]
    public async Task Tolerates_array_and_boolean_attribute_values()
    {
        var clients = """[{"clientId":"billing","attributes":{"configuration.application":["TRUE"]}},{"clientId":"b-a","serviceAccountsEnabled":true,"attributes":{"configuration.application-client-id":["billing"],"configuration.organization-id":["@ACME@"]}}]""".Replace("@ACME@", Acme);
        var handler = new FakeHandler(r => Route(r, "[]", clients));
        var snap = await new KeycloakRegistrySource(new HttpClient(handler), Options()).ReadAsync();
        Assert.Empty(snap.Tenants);
        Assert.Single(snap.Applications);
        Assert.Single(snap.ServiceAccounts);
    }

    [Theory]
    [InlineData("/organizations", """{"unexpected":true}""")]
    [InlineData("/organizations", "null")]
    [InlineData("/clients", """{"error":"x"}""")]
    [InlineData("/clients", "\"text\"")]
    public async Task Non_array_first_page_fails_the_run(string path, string body)
    {
        var handler = new FakeHandler(r => path == "/organizations" ? Route(r, body, "[]") : Route(r, "[]", body));
        var ex = await Assert.ThrowsAsync<RegistrySourceException>(() => new KeycloakRegistrySource(new HttpClient(handler), Options()).ReadAsync());
        Assert.Equal($"Keycloak returned a non-array response for {path}. Nothing was synced.", ex.Message);
    }

    [Fact]
    public async Task Non_array_later_page_writes_nothing_and_reports_a_safe_failure()
    {
        string Org(string id, string alias) => "[{\"id\":\"" + id + "\",\"alias\":\"" + alias + "\"}]";
        var broken = false;
        var handler = new FakeHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/token")) return Json("""{"access_token":"super-secret-token"}""");
            if (r.RequestUri.AbsolutePath.EndsWith("/clients")) return Json("[]");
            var first = int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query)["first"]!);
            if (!broken) return Json(first == 0 ? Org(Acme, "acme") : first == 1 ? Org(Beta, "beta") : "[]");
            return Json(first == 0 ? Org(Acme, "acme") : """{"error":"body-detail"}""");
        });
        var store = new InMemoryStore();
        var sync = new RegistrySyncService(store, new KeycloakRegistrySource(new HttpClient(handler), Options(1)), store, store, new FakeClock(DateTime.UtcNow));
        Assert.True((await sync.RunAsync()).Succeeded);

        broken = true;
        var result = await sync.RunAsync(force: true);   // force skips the deactivation guard, never a broken listing
        Assert.False(result.Succeeded);
        Assert.Equal("source_unavailable", result.ErrorCode);
        Assert.Equal(nameof(RegistrySourceException), result.FailureType);
        Assert.Contains("non-array", result.FailureDetail);
        Assert.DoesNotContain("body-detail", result.FailureDetail);
        Assert.DoesNotContain("super-secret-token", result.FailureDetail);
        await using var read = await store.BeginReadAsync();
        Assert.Equal(2, (await read.Reader.ListTenantsAsync()).Count(t => t.Active));
    }

    [Fact]
    public async Task Admin_api_unreachable_is_a_safe_failure_without_the_url()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Json("""{"access_token":"t"}""")
            : throw new HttpRequestException(HttpRequestError.NameResolutionError, "https://kc.test/?detail=sensitive"));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal(nameof(RegistrySourceException), result.FailureType);
        Assert.Equal("Keycloak Admin API gave no response for /organizations (NameResolutionError). Check KeycloakSync:AdminBaseUrl. Nothing was synced.", result.FailureDetail);
        Assert.DoesNotContain("sensitive", result.FailureDetail);
    }

    [Fact]
    public async Task Admin_api_body_that_is_not_json_is_a_safe_failure_without_the_body()
    {
        var handler = new FakeHandler(r => Route(r, "<html>" + SecretInBody, "[]"));
        var result = await Sync(new InMemoryStore(), handler).RunAsync();
        Assert.Equal("Keycloak returned a response that is not JSON for /organizations. Nothing was synced.", result.FailureDetail);
        AssertSafe(result.FailureDetail);
    }

    [Fact]
    public async Task Failure_message_of_an_unknown_exception_type_is_withheld()
    {
        // Not a source exception (here: a bug-like failure inside the handler): only the type is logged.
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Json("""{"access_token":"t"}""") : throw new InvalidOperationException("https://kc.test/?detail=sensitive"));
        var store = new InMemoryStore();
        var result = await new RegistrySyncService(store, new KeycloakRegistrySource(new HttpClient(handler), Options()), store, store, new FakeClock(DateTime.UtcNow)).RunAsync();
        Assert.Equal(nameof(InvalidOperationException), result.FailureType);
        Assert.Null(result.FailureDetail);
    }
}
