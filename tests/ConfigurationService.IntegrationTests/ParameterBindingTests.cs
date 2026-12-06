using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.TestSupport;

namespace ConfigurationService.IntegrationTests;

/// <summary>Malformed query/route parameters are the caller's mistake: 400 problem+json (invalid_parameter), never a 500. An empty value for an optional GUID is malformed, not "absent".</summary>
[Collection("postgres")]
public sealed class ParameterBindingTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private ApiHost _api = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _api = _w.StartHost(organizationAuthorization: true, pollIntervalMs: 200);
        _admin = _api.Client(_w.Identity.Admin());
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    [Theory]
    [InlineData("/v1/admin/settings?tenantId=")]
    [InlineData("/v1/admin/settings?tenantId=&applicationId=")]
    [InlineData("/v1/admin/settings?tenantId=not-a-guid")]
    [InlineData("/v1/admin/settings?limit=abc")]
    [InlineData("/v1/admin/settings?definitionId=")]
    [InlineData("/v1/admin/settings?definitionId=not-a-guid")]
    [InlineData("/v1/admin/settings?definitionId=00000000-0000-4000-8000-000000000000&definitionId=not-a-guid")]
    [InlineData("/v1/admin/history?definitionId=null")]
    [InlineData("/v1/admin/history?definitionId=")]
    [InlineData("/v1/admin/history?tenantId=")]
    [InlineData("/v1/admin/history?tenantId=not-a-guid")]
    [InlineData("/v1/admin/history?applicationId=null")]
    [InlineData("/v1/admin/shared-grants?definitionId=null")]
    [InlineData("/v1/admin/registry/service-accounts?tenantId=")]
    [InlineData("/v1/admin/registry/service-accounts?applicationId=x")]
    [InlineData("/v1/admin/registry/changes?entityId=")]
    [InlineData("/v1/admin/registry/changes?limit=abc")]
    public async Task Malformed_parameters_are_400_problem_json_invalid_parameter(string url)
    {
        var r = await _admin.GetAsync(url);
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.BadRequest, $"{url}: expected 400 but was {(int)r.StatusCode}: {text}");
        Assert.Contains("problem+json", r.Content.Headers.ContentType?.ToString());
        var problem = JsonNode.Parse(text)!;
        Assert.Equal("invalid_parameter", (string)problem["errors"]![0]!["code"]!);
        Assert.DoesNotContain("not-a-guid", text);   // the raw value is not echoed
    }

    [Theory]
    [InlineData("/v1/admin/key-definitions/not-a-guid")]
    [InlineData("/v1/admin/registry/tenants/not-a-guid")]
    public async Task Route_ids_that_are_not_guids_do_not_match_a_route_and_are_404(string url) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync(url)).StatusCode);

    [Fact]
    public async Task Malformed_parameters_do_not_bypass_authentication()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client().GetAsync("/v1/admin/settings?tenantId=")).StatusCode);
    }
}
