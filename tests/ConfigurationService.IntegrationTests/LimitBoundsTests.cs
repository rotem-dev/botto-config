using System.Net;
using ConfigurationService.TestSupport;

namespace ConfigurationService.IntegrationTests;

/// <summary>limit is 1..200 (openapi/v1.yaml). An out-of-range value is a 400 problem+json on every paged admin list, not silently clamped.</summary>
[Collection("postgres")]
public sealed class LimitBoundsTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _admin = _w.StartHost(organizationAuthorization: true, pollIntervalMs: 200).Client(_w.Identity.Admin());
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    [Theory]
    [InlineData("/v1/admin/settings?limit=0")]
    [InlineData("/v1/admin/settings?limit=201")]
    [InlineData("/v1/admin/history?limit=-1")]
    [InlineData("/v1/admin/history?limit=1000")]
    [InlineData("/v1/admin/key-definitions?limit=0")]
    [InlineData("/v1/admin/key-definitions?limit=201")]
    public async Task Out_of_range_limit_is_400_problem_json(string url)
    {
        var r = await _admin.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("problem+json", r.Content.Headers.ContentType?.ToString());
    }

    [Theory]
    [InlineData("/v1/admin/settings?limit=1")]
    [InlineData("/v1/admin/history?limit=200")]
    [InlineData("/v1/admin/key-definitions?limit=200")]
    public async Task Boundary_limits_are_accepted(string url) =>
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync(url)).StatusCode);
}
