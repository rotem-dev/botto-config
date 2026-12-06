using System.Net;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Jobs;
using ConfigurationService.Domain.Model;
using ConfigurationService.Persistence.PostgreSql;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.IntegrationTests;

/// <summary>ADR-0004 client path rules through the HTTP API.</summary>
[Collection("postgres")]
public sealed class ClientPathRuleApiTests(PostgresFixture fx) : IAsyncLifetime
{
    private World _w = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _w = await World.CreateAsync(fx);
        _admin = _w.StartHost().Client(_w.Identity.Admin());
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    private Task<HttpResponseMessage> Create(string name, string type = "text") =>
        _admin.PostJsonAsync("/v1/admin/key-definitions", new JsonObject { ["name"] = name, ["type"] = type });

    private static async Task<(string Code, string Pointer)> FirstError(HttpResponseMessage r)
    {
        var e = (await r.JsonAsync())!["errors"]![0]!;
        return ((string)e["code"]!, (string)e["pointer"]!);
    }

    [Fact]
    public async Task Creating_a_key_reports_collision_name_taken_and_invalid_name()
    {
        Assert.Equal(HttpStatusCode.Created, (await Create("Mail")).StatusCode);

        var collision = await Create("mail.From");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, collision.StatusCode);
        Assert.Equal(("name_collision", "/name"), await FirstError(collision));

        var taken = await Create("MAIL");
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(("name_taken", "/name"), await FirstError(taken));

        var invalid = await Create("Smtp..Host");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(("invalid_name", "/name"), await FirstError(invalid));
    }

    [Fact]
    public async Task Concurrent_creates_of_colliding_names_let_exactly_one_through()
    {
        for (var i = 0; i < 5; i++)
        {
            var results = await Task.WhenAll(Create($"Race{i}"), Create($"race{i}.Child"));
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.UnprocessableEntity], results.Select(r => r.StatusCode).Order());
        }
    }

    [Fact]
    public async Task A_change_set_with_an_unusable_json_property_name_is_422_with_the_pointer_to_the_object()
    {
        var created = await Create("Doc", "json");
        var def = Def("Doc", ValueType.Json) with { Id = Guid.Parse((string)(await created.JsonAsync())!["id"]!) };
        var r = await _admin.PostJsonAsync("/v1/admin/change-sets",
            World.ChangeSet(World.CreateOp(def, ScopeRef.Global(), J("""{"servers":[{"Port":1,"port":2}]}"""))));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal(("invalid_property_name", "/operations/0/value/servers/0"), await FirstError(r));
    }
}

/// <summary>Migration 005 is a data check: it passes on a clean database and stops, naming keys but never values, on data the client cannot use.</summary>
[Collection("postgres")]
public sealed class ClientPathRuleMigrationTests(PostgresFixture fx) : IAsyncLifetime
{
    private const string Migration = "005_client_path_rules.sql";
    private const string Sentinel = "sentinel-value-must-not-appear";
    private TestDatabase _db = null!;

    public async Task InitializeAsync() => _db = await fx.CreateDatabaseAsync();
    public async Task DisposeAsync() => await _db.DisposeAsync();

    private Task<long> Applied() => _db.ScalarAsync(_db.Admin, $"SELECT count(*) FROM public.schema_migrations WHERE name = '{Migration}'");

    private async Task ForgetAsync()
    {
        await using var c = _db.Admin.CreateCommand($"DELETE FROM public.schema_migrations WHERE name = '{Migration}'");
        Assert.Equal(1, await c.ExecuteNonQueryAsync());
    }

    private async Task<KeyDefinition> SeedAsync(string name, ValueType type = ValueType.Text, bool retired = false, params string[] globalAndTenantValues)
    {
        var d = Def(name, type) with { RetiredUtc = retired ? DateTime.UtcNow : null };
        await using var uow = await _db.ApiStore.BeginWriteAsync();
        await uow.Repository.AddDefinitionAsync(d);
        for (var i = 0; i < globalAndTenantValues.Length; i++)
        {
            var scope = ScopeRef.Global();
            if (i > 0)
            {
                var tenant = NewTenant($"{name}-{i}");
                await uow.Repository.UpsertTenantAsync(tenant);
                scope = ScopeRef.Tenant(tenant.Id);
            }
            await uow.Repository.AddValueAsync(Val(d.Id, scope, J(globalAndTenantValues[i])));
        }
        await uow.CommitAsync();
        return d;
    }

    private async Task RetireAsync(params KeyDefinition[] definitions)
    {
        await using var uow = await _db.ApiStore.BeginWriteAsync();
        foreach (var d in definitions) await uow.Repository.UpdateDefinitionAsync(d with { RetiredUtc = DateTime.UtcNow });
        await uow.CommitAsync();
    }

    [Fact]
    public async Task Passes_on_a_clean_database_and_ignores_data_that_does_not_reach_clients()
    {
        Assert.Equal(1, await Applied());   // the fixture migrated an empty database

        await SeedAsync("Old", retired: true);
        await SeedAsync("Old.Sub");                      // collides with a retired key only
        await SeedAsync("Empty..Segment.");              // older name format, collides with nothing
        await SeedAsync("Mail.From");
        await SeedAsync("Mail.FromName");
        await SeedAsync("Gone", ValueType.Json, retired: true, """{"a:b":1}""");
        await SeedAsync("Text", ValueType.Text, false, "\"a:b\"");
        await SeedAsync("Good", ValueType.Json, false, """{"example.com":{"id":1},"other":[{"ID":2}],"v":":"}""", "[]", "\"x\"", "null", "5");
        await ForgetAsync();

        Assert.Equal(1, await MigrationRunner.MigrateAsync(_db.Admin));
        Assert.Equal(1, await Applied());
    }

    [Fact]
    public async Task Fails_with_the_names_and_counts_changes_nothing_and_passes_after_the_data_is_fixed()
    {
        var timeout = await SeedAsync("Http.Timeout", ValueType.Text, false, $"\"{Sentinel}\"");
        await SeedAsync("http:timeout");
        var mail = await SeedAsync("Mail");
        await SeedAsync("mail.From.Address");
        var empty = await SeedAsync("Doc.Empty", ValueType.Json, false, """{"a":[{"":1}]}""");
        var colon = await SeedAsync("Doc.Colon", ValueType.Json, false, $$"""{"x:y":"{{Sentinel}}"}""", """{"ok":1}""", """{"deep":{"er":{"p:q":1}}}""");
        var casing = await SeedAsync("Doc.Case", ValueType.Json, false, """[[{"Id":1,"id":2}]]""");
        await ForgetAsync();
        const string countRows = "SELECT (SELECT count(*) FROM config.scoped_value) * 1000 + (SELECT count(*) FROM config.key_definition WHERE retired_utc IS NULL)";
        var rows = await _db.ScalarAsync(_db.Admin, countRows);

        var failure = await Assert.ThrowsAsync<MigrationCheckException>(() => MigrationRunner.MigrateAsync(_db.Admin));

        Assert.Contains("2 pair(s)", failure.Message);
        Assert.Contains("'Http.Timeout' and 'http:timeout'", failure.Message);
        Assert.Contains("'Mail' and 'mail.From.Address'", failure.Message);
        Assert.Contains("Retire one key of each pair, then run the migration again.", failure.Message);
        Assert.Contains("3 active json key(s)", failure.Message);
        Assert.Contains("'Doc.Case' (1 failing scope(s))", failure.Message);
        Assert.Contains("'Doc.Colon' (2 failing scope(s))", failure.Message);
        Assert.Contains("'Doc.Empty' (1 failing scope(s))", failure.Message);
        Assert.DoesNotContain(Sentinel, failure.Message);
        Assert.DoesNotContain("x:y", failure.Message);
        Assert.Equal(0, await Applied());
        Assert.Equal(rows, await _db.ScalarAsync(_db.Admin, countRows));
        Assert.Equal(1, await JobRunner.RunAsync(["--job", "migrate", $"--ConnectionStrings:Migrations={_db.AdminConnectionString}"]));

        await RetireAsync(timeout, mail, empty, colon, casing);
        Assert.Equal(1, await MigrationRunner.MigrateAsync(_db.Admin));
        Assert.Equal(1, await Applied());
    }
}
