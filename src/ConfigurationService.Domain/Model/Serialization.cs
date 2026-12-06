using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConfigurationService.Domain.Model;

/// <summary>Stable JSON forms used for the jsonb columns and for history before/after states.</summary>
public static class ModelJson
{
    public static string ToText(JsonNode? node) => node is null ? "null" : node.ToJsonString();

    public static JsonNode? Parse(string text) => JsonNode.Parse(text);

    public static string TypeName(ValueType t) => t switch
    {
        ValueType.Text => "text", ValueType.Number => "number", ValueType.Boolean => "boolean",
        ValueType.List => "list", ValueType.Json => "json", _ => throw new ArgumentOutOfRangeException(nameof(t)),
    };

    public static ValueType ParseType(string s) => s switch
    {
        "text" => ValueType.Text, "number" => ValueType.Number, "boolean" => ValueType.Boolean,
        "list" => ValueType.List, "json" => ValueType.Json, _ => throw new FormatException($"Unknown value type '{s}'."),
    };

    public static JsonObject ToJson(ValidationRules r)
    {
        var o = new JsonObject();
        if (r.Required) o["required"] = true;
        if (r.Nullable) o["nullable"] = true;
        if (r.Min is { } min) o["min"] = min;
        if (r.Max is { } max) o["max"] = max;
        if (r.MinLength is { } minL) o["minLength"] = minL;
        if (r.MaxLength is { } maxL) o["maxLength"] = maxL;
        if (r.AllowedChoices is { } c) o["allowedChoices"] = new JsonArray(c.Select(x => x?.DeepClone()).ToArray());
        if (r.JsonSchema is { } s) o["jsonSchema"] = s;
        return o;
    }

    public static ValidationRules RulesFromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return new ValidationRules();
        return new ValidationRules
        {
            Required = o["required"]?.GetValue<bool>() ?? false,
            Nullable = o["nullable"]?.GetValue<bool>() ?? false,
            Min = o["min"]?.GetValue<decimal>(),
            Max = o["max"]?.GetValue<decimal>(),
            MinLength = o["minLength"]?.GetValue<int>(),
            MaxLength = o["maxLength"]?.GetValue<int>(),
            AllowedChoices = o["allowedChoices"] is JsonArray a ? a.Select(x => x?.DeepClone()!).ToList() : null,
            JsonSchema = o["jsonSchema"]?.GetValue<string>(),
        };
    }

    /// <summary>History snapshot of a definition (audit only; not rollback-able in v1).</summary>
    public static JsonObject ToJson(KeyDefinition d) => new()
    {
        ["id"] = d.Id,
        ["name"] = d.Name,
        ["valueType"] = TypeName(d.ValueType),
        ["elementType"] = d.ElementType is { } e ? TypeName(e) : null,
        ["validation"] = ToJson(d.Validation),
        ["userEditable"] = d.UserEditable,
        ["retired"] = d.IsRetired,
    };

    public static bool JsonEquals(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);
}

public static class GrantJson
{
    /// <summary>History snapshot of a shared grant (audit).</summary>
    public static System.Text.Json.Nodes.JsonObject ToJson(SharedGrant g) => new()
    {
        ["id"] = g.Id,
        ["definitionId"] = g.DefinitionId,
        ["scope"] = g.Scope.Kind.ToString().ToLowerInvariant(),
        ["tenantId"] = g.Scope.TenantId,
        ["applicationId"] = g.Scope.ApplicationId,
        ["roleType"] = g.RoleType == GrantRoleType.Realm ? "realm" : "client",
        ["roleClientId"] = g.RoleClientId,
        ["roleName"] = g.RoleName,
    };
}
