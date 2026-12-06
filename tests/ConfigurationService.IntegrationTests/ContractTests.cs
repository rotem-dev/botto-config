using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using YamlDotNet.RepresentationModel;

namespace ConfigurationService.IntegrationTests;

/// <summary>Contract check: the implemented /v1 routes are exactly the operations declared in openapi/v1.yaml (the UI and client build from that file).</summary>
[Collection("postgres")]
public sealed class ContractTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    public async Task InitializeAsync() => _w = await World.CreateAsync(fx);
    public async Task DisposeAsync() => await _w.DisposeAsync();

    internal static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ConfigurationService.slnx"))) dir = dir.Parent;
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    private static YamlMappingNode LoadSpec()
    {
        var yaml = new YamlStream();
        using var reader = new StreamReader(RepoFile("openapi", "v1.yaml"));
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    private static readonly string[] Methods = ["get", "post", "put", "delete", "patch"];

    private static List<(string Method, string Path, YamlMappingNode Op)> SpecOperations(YamlMappingNode spec)
    {
        var list = new List<(string, string, YamlMappingNode)>();
        foreach (var (pathKey, pathNode) in (YamlMappingNode)spec.Children["paths"])
            foreach (var (m, op) in (YamlMappingNode)pathNode)
                if (Methods.Contains(m.ToString())) list.Add((m.ToString().ToUpperInvariant(), pathKey.ToString(), (YamlMappingNode)op));
        return list;
    }

    private static string Normalize(string pattern) => System.Text.RegularExpressions.Regex.Replace(pattern, @"\{(\w+)(:[^}]*)?\}", "{$1}");

    [Fact]
    public void Implemented_v1_routes_match_the_openapi_operations_exactly()
    {
        using var host = _w.StartHost();
        var implemented = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/v1/", StringComparison.Ordinal))
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {Normalize(e.RoutePattern.RawText!)}"))
            .OrderBy(x => x).ToList();
        var declared = SpecOperations(LoadSpec()).Select(o => $"{o.Method} {Normalize(o.Path)}").OrderBy(x => x).ToList();

        Assert.Equal(declared, implemented);
    }

    [Fact]
    public void Every_operation_has_a_unique_id_and_declares_authentication_and_permission_responses()
    {
        var ops = SpecOperations(LoadSpec());
        var ids = ops.Select(o => o.Op.Children["operationId"].ToString()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        foreach (var (method, path, op) in ops)
        {
            var codes = ((YamlMappingNode)op.Children["responses"]).Children.Keys.Select(k => k.ToString()).ToHashSet();
            Assert.True(codes.Contains("401") && codes.Contains("403"), $"{method} {path} must declare 401 and 403");
            Assert.True(codes.Any(c => c.StartsWith('2')), $"{method} {path} must declare a success response");
        }
    }

    [Fact]
    public void Mutations_declare_their_conflict_validation_and_precondition_responses()
    {
        var ops = SpecOperations(LoadSpec()).ToDictionary(o => o.Method + " " + o.Path, o => ((YamlMappingNode)o.Op.Children["responses"]).Children.Keys.Select(k => k.ToString()).ToHashSet());
        Assert.Superset(new HashSet<string> { "400", "409", "422" }, ops["POST /v1/admin/change-sets"]);
        Assert.Superset(new HashSet<string> { "404", "409", "422" }, ops["POST /v1/admin/rollbacks"]);
        Assert.Superset(new HashSet<string> { "409", "422", "428" }, ops["PUT /v1/admin/key-definitions/{id}"]);
        Assert.Superset(new HashSet<string> { "304" }, ops["GET /v1/runtime/configuration"]);
        Assert.Superset(new HashSet<string> { "404" }, ops["GET /v1/admin/key-definitions/{id}"]);
        foreach (var kind in new[] { "tenants", "applications", "service-accounts" })
        {
            Assert.Superset(new HashSet<string> { "400", "409", "422" }, ops[$"POST /v1/admin/registry/{kind}"]);
            Assert.Superset(new HashSet<string> { "404", "409", "422", "428" }, ops[$"PUT /v1/admin/registry/{kind}/{{id}}"]);
            Assert.Superset(new HashSet<string> { "404", "409", "428" }, ops[$"POST /v1/admin/registry/{kind}/{{id}}:deactivate"]);
            Assert.Superset(new HashSet<string> { "404", "409", "428" }, ops[$"POST /v1/admin/registry/{kind}/{{id}}:activate"]);
        }
    }

    [Fact]
    public void Example_fixtures_are_valid_json()
    {
        foreach (var f in Directory.GetFiles(RepoFile("openapi", "examples"), "*.json"))
            System.Text.Json.JsonDocument.Parse(File.ReadAllText(f)).Dispose();
    }
}
