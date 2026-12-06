using System.Diagnostics;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Validation;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.UnitTests;

public sealed class ValidationTests
{
    private static readonly ConfigurationLimits Limits = new() { SchemaEvaluationTimeout = TimeSpan.FromMilliseconds(300) };
    private readonly JsonSchemaNetEvaluator _schemas = new(Limits);
    private ValueValidator V => new(_schemas, Limits);

    private string[] Codes(KeyDefinition d, string json) => V.Validate(d, J(json)).Select(e => e.Code).ToArray();

    [Theory]
    [InlineData("\"hello\"", new string[0])]
    [InlineData("5", new[] { "type_mismatch" })]
    [InlineData("true", new[] { "type_mismatch" })]
    public void Text_type(string json, string[] codes) => Assert.Equal(codes, Codes(Def("t"), json));

    [Fact]
    public void Text_required_length_and_choices()
    {
        var d = Def("t", rules: new ValidationRules { Required = true, MinLength = 2, MaxLength = 4, AllowedChoices = [J("\"abc\""), J("\"abcd\"")] });
        Assert.Contains("required", Codes(d, "\"\""));
        Assert.Contains("too_short", Codes(d, "\"a\""));
        Assert.Contains("too_long", Codes(d, "\"abcde\""));
        Assert.Contains("not_allowed", Codes(d, "\"zzz\""));
        Assert.Empty(Codes(d, "\"abc\""));
    }

    [Fact]
    public void Number_range_choices_and_type()
    {
        var d = Def("n", ValueType.Number, new ValidationRules { Min = 1, Max = 10 });
        Assert.Empty(Codes(d, "5")); Assert.Empty(Codes(d, "1")); Assert.Empty(Codes(d, "10.0"));
        Assert.Equal(["out_of_range"], Codes(d, "0.5"));
        Assert.Equal(["out_of_range"], Codes(d, "11"));
        Assert.Equal(["type_mismatch"], Codes(d, "\"5\""));
        var c = Def("c", ValueType.Number, new ValidationRules { AllowedChoices = [J("1"), J("2.5")] });
        Assert.Empty(Codes(c, "2.50")); Assert.Equal(["not_allowed"], Codes(c, "3"));
    }

    [Fact]
    public void Boolean_type_and_choices()
    {
        var d = Def("b", ValueType.Boolean);
        Assert.Empty(Codes(d, "true")); Assert.Empty(Codes(d, "false")); Assert.Equal(["type_mismatch"], Codes(d, "\"true\""));
        Assert.Equal(["not_allowed"], Codes(Def("b2", ValueType.Boolean, new ValidationRules { AllowedChoices = [J("true")] }), "false"));
    }

    [Fact]
    public void List_element_type_choices_and_counts()
    {
        var d = Def("l", ValueType.List, new ValidationRules { MinLength = 1, MaxLength = 2, AllowedChoices = [J("\"a\""), J("\"b\"")] }, element: ValueType.Text);
        Assert.Empty(Codes(d, "[\"a\",\"b\"]"));
        Assert.Contains("too_short", Codes(d, "[]"));
        Assert.Contains("too_long", Codes(d, "[\"a\",\"a\",\"b\"]"));
        Assert.Contains("not_allowed", Codes(d, "[\"z\"]"));
        Assert.Contains("type_mismatch", Codes(d, "[1]"));
        Assert.Equal(["type_mismatch"], Codes(d, "\"a\""));
        var n = Def("ln", ValueType.List, new ValidationRules { Min = 0, Max = 5 }, element: ValueType.Number);
        Assert.Equal("/value/1", V.Validate(n, J("[1,9]")).Single().Pointer);
    }

    [Fact]
    public void Null_is_allowed_only_when_nullable_and_not_required()
    {
        Assert.Equal(["null_not_allowed"], V.Validate(Def("t"), null).Select(e => e.Code));
        Assert.Empty(V.Validate(Def("t", rules: new ValidationRules { Nullable = true }), null));
        Assert.Equal(["required"], V.Validate(Def("t", rules: new ValidationRules { Nullable = true, Required = true }), null).Select(e => e.Code));
    }

    [Fact]
    public void Json_values_validate_against_a_json_schema_2020_12()
    {
        var schema = """{"type":"object","required":["port"],"properties":{"port":{"type":"integer","minimum":1},"tags":{"$ref":"#/$defs/tags"}},"$defs":{"tags":{"type":"array","items":{"type":"string"}}}}""";
        var d = Def("j", ValueType.Json, new ValidationRules { JsonSchema = schema });
        Assert.Empty(Codes(d, """{"port":80,"tags":["a"]}"""));
        Assert.Contains("schema_violation", Codes(d, """{"port":0}"""));
        Assert.Contains("schema_violation", Codes(d, """{"port":80,"tags":[1]}"""));
        Assert.Contains("schema_violation", Codes(d, "[]"));
    }

    [Fact]
    public void Json_schema_checks_reject_remote_refs_ids_other_dialects_and_oversized_schemas()
    {
        Assert.Empty(_schemas.CheckSchema("""{"type":"string"}"""));
        Assert.Equal("remote_ref", _schemas.CheckSchema("""{"$ref":"https://example.com/s.json"}""").First().Code);
        Assert.Equal("remote_ref", _schemas.CheckSchema("""{"properties":{"a":{"$ref":"other.json"}}}""").First().Code);
        Assert.Equal("remote_ref", _schemas.CheckSchema("""{"$dynamicRef":"http://x/y"}""").First().Code);
        Assert.NotEmpty(_schemas.CheckSchema("""{"$id":"https://example.com/s"}"""));
        Assert.NotEmpty(_schemas.CheckSchema("""{"$schema":"http://json-schema.org/draft-07/schema#"}"""));
        Assert.NotEmpty(_schemas.CheckSchema("not json"));
        Assert.Equal("limit_exceeded", new JsonSchemaNetEvaluator(new ConfigurationLimits { MaxSchemaBytes = 20 }).CheckSchema("""{"type":"string","description":"long enough"}""").First().Code);
    }

    [Fact]
    public void Property_named_ref_is_not_mistaken_for_a_reference()
    {
        Assert.Empty(_schemas.CheckSchema("""{"properties":{"$ref":{"type":"string"}}}"""));
    }

    [Fact]
    public void Schema_evaluation_is_time_bounded()
    {
        var d = Def("j", ValueType.Json, new ValidationRules { JsonSchema = """{"type":"string","pattern":"^(a+)+$"}""" });
        var sw = Stopwatch.StartNew();
        var errors = V.Validate(d, J("\"" + new string('a', 40) + "b\""));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(["validation_timeout"], errors.Select(e => e.Code));
    }

    [Fact]
    public void Size_and_depth_limits_return_limit_exceeded()
    {
        var small = new ConfigurationLimits { MaxTextBytes = 10, MaxListItems = 2, MaxJsonValueBytes = 30, MaxNestingDepth = 3 };
        var v = new ValueValidator(_schemas, small);
        Assert.Equal("limit_exceeded", v.Validate(Def("t"), J("\"0123456789ab\"")).Single().Code);
        Assert.Equal("limit_exceeded", v.Validate(Def("l", ValueType.List), J("[\"a\",\"b\",\"c\"]")).Single().Code);
        Assert.Equal("limit_exceeded", v.Validate(Def("j", ValueType.Json), J("{\"a\":\"0123456789012345678901234567890\"}")).Single().Code);
        Assert.Equal("limit_exceeded", v.Validate(Def("j", ValueType.Json), J("[[[[1]]]]")).Single().Code);
        Assert.Empty(v.Validate(Def("j", ValueType.Json), J("[[[1]]]")));
    }

    [Fact]
    public void Default_limits_match_the_adr()
    {
        var l = new ConfigurationLimits();
        Assert.Equal(64 * 1024, l.MaxSchemaBytes); Assert.Equal(256 * 1024, l.MaxJsonValueBytes); Assert.Equal(64 * 1024, l.MaxTextBytes);
        Assert.Equal(1000, l.MaxListItems); Assert.Equal(32, l.MaxNestingDepth); Assert.Equal(100, l.MaxOperationsPerChangeSet);
    }

    [Fact]
    public void Definition_validator_checks_coherence()
    {
        var dv = new DefinitionValidator(_schemas, Limits);
        Assert.Empty(dv.Validate(Def("Good.Name-1")));
        Assert.Contains(dv.Validate(Def("bad name")), e => e.Code == "invalid_name");
        Assert.Contains(dv.Validate(Def("t", rules: new ValidationRules { Min = 1 })), e => e.Code == "invalid_rule");
        Assert.Contains(dv.Validate(Def("n", ValueType.Number, new ValidationRules { Min = 5, Max = 1 })), e => e.Code == "invalid_rule");
        Assert.Contains(dv.Validate(Def("t", rules: new ValidationRules { JsonSchema = "{}" })), e => e.Code == "invalid_rule");
        Assert.Contains(dv.Validate(Def("n", ValueType.Number, new ValidationRules { AllowedChoices = [J("\"x\"")] })), e => e.Code == "invalid_rule");
        Assert.Contains(dv.Validate(Def("j", ValueType.Json, new ValidationRules { JsonSchema = """{"$ref":"http://x"}""" })), e => e.Code == "remote_ref");
        Assert.Contains(dv.Validate(Def("l", ValueType.List) with { ElementType = ValueType.Json }), e => e.Code == "invalid_element_type");
    }
}
