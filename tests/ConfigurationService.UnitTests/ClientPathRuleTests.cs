using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Validation;
using ConfigurationService.TestSupport;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.UnitTests;

/// <summary>ADR-0004 (a) and (b): the API rules that keep snapshots usable as .NET configuration.</summary>
public sealed class ClientPathRuleTests
{
    private static readonly JsonSchemaNetEvaluator Schemas = new(new ConfigurationLimits());

    [Theory]
    [InlineData("Http.Timeout", "http:timeout")]      // same path
    [InlineData("Http:Timeout", "Http.Timeout")]
    [InlineData("Mail", "Mail.From")]                 // new name is a section above an existing key
    [InlineData("MAIL", "mail:from.address")]
    [InlineData("Mail.From", "Mail")]                 // new name sits below an existing key
    [InlineData("a:b.c", "A.B")]
    [InlineData("Mail", "Mail.")]                     // older name with an empty segment
    public void Colliding_paths_are_found(string name, string existing)
    {
        var conflict = NameCollisionRule.FindConflict(name, ["Other", existing]);
        Assert.Equal(new NameConflict(existing, false), conflict);
    }

    [Theory]
    [InlineData("Mail", "Mailer")]
    [InlineData("Mail.From", "Mail.FromName")]
    [InlineData("Mail.From", "Mail.To")]
    [InlineData("Mail-From", "Mail.From")]
    [InlineData("Mail_From", "Mail.From")]
    [InlineData("From", "Mail.From")]
    public void Distinct_paths_do_not_collide(string name, string existing) => Assert.Null(NameCollisionRule.FindConflict(name, [existing]));

    [Fact]
    public void The_same_name_wins_over_a_path_collision() =>
        Assert.Equal(new NameConflict("mail.from", true), NameCollisionRule.FindConflict("Mail.From", ["Mail", "mail.from"]));

    [Theory]
    [InlineData("A")]
    [InlineData("1")]
    [InlineData("Good.Name-1")]
    [InlineData("a:b.c_d-e")]
    [InlineData("a._b.-c")]
    [InlineData("a-")]
    public void Names_with_non_empty_segments_are_accepted(string name) => Assert.Empty(new DefinitionValidator(Schemas).Validate(Def(name)));

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("a.:b")]
    [InlineData("a:.b")]
    [InlineData("a::b")]
    [InlineData("a.")]
    [InlineData("a:")]
    [InlineData(".a")]
    [InlineData("_a")]
    [InlineData("a b")]
    [InlineData("a\n")]
    public void Names_with_empty_segments_or_other_characters_are_invalid(string name)
    {
        var error = Assert.Single(new DefinitionValidator(Schemas).Validate(Def(name)));
        Assert.Equal(("invalid_name", "/name"), (error.Code, error.Pointer));
    }

    [Fact]
    public void Names_are_at_most_200_characters()
    {
        var v = new DefinitionValidator(Schemas);
        Assert.Empty(v.Validate(Def(new string('a', 200))));
        Assert.Equal("invalid_name", Assert.Single(v.Validate(Def(new string('a', 201)))).Code);
    }

    [Theory]
    [InlineData("""{"":1}""", "/value")]
    [InlineData("""{"a:b":1}""", "/value")]
    [InlineData("""{"Host":1,"host":2}""", "/value")]
    [InlineData("""{"outer":{"ok":1,"x:y":2}}""", "/value/outer")]
    [InlineData("""[1,[{"ok":{"A":1,"a":2}}]]""", "/value/1/0/ok")]
    [InlineData("""{"a/b~c":[{"":null}]}""", "/value/a~1b~0c/0")]
    public void Json_property_names_that_cannot_be_configuration_paths_are_rejected_at_any_depth(string json, string pointer)
    {
        var error = Assert.Single(new ValueValidator(Schemas).Validate(Def("j", ValueType.Json), J(json)));
        Assert.Equal(("invalid_property_name", pointer), (error.Code, error.Pointer));
    }

    [Theory]
    [InlineData("""{"example.com":5,"example_com":6}""")]
    [InlineData("""{"a":{"id":1},"b":{"ID":2}}""")]       // case only matters within one object
    [InlineData("""[{"id":1},{"Id":2}]""")]
    [InlineData("""{" ":"a:b","list":[":",""]}""")]       // values are free
    [InlineData("\"a:b\"")]
    public void Other_json_property_names_are_accepted(string json) => Assert.Empty(new ValueValidator(Schemas).Validate(Def("j", ValueType.Json), J(json)));

    [Fact]
    public void The_property_name_rule_applies_next_to_a_json_schema_and_only_to_json_keys()
    {
        var schema = Def("j", ValueType.Json, new ValidationRules { JsonSchema = """{"type":"array"}""" });
        var codes = new ValueValidator(Schemas).Validate(schema, J("""{"a:b":1}""")).Select(e => e.Code).ToList();
        Assert.Contains("invalid_property_name", codes);
        Assert.Contains("schema_violation", codes);
        Assert.Equal(["type_mismatch"], new ValueValidator(Schemas).Validate(Def("t"), J("""{"a:b":1}""")).Select(e => e.Code));
    }

    [Fact]
    public async Task A_key_with_an_older_empty_segment_name_can_still_be_updated()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        var legacy = Def("Old..Name.");
        await using (var uow = await store.BeginWriteAsync())
        {
            await uow.Repository.AddDefinitionAsync(legacy);
            await uow.CommitAsync();
        }
        var updated = await env.Definitions.UpdateAsync(Env.Admin, legacy with { UserEditable = false }, legacy.RowVersion);
        Assert.True(updated.Succeeded);
        Assert.Equal("Old..Name.", updated.Value!.Name);
    }
}
