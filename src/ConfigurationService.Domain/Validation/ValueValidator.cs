using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConfigurationService.Domain.Model;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.Domain.Validation;

/// <summary>Validates a stored value against its key definition: type, required, range, choices, JSON property names, JSON Schema, size limits.</summary>
public sealed class ValueValidator(IJsonSchemaEvaluator schemas, ConfigurationLimits? limits = null)
{
    private readonly ConfigurationLimits _limits = limits ?? new ConfigurationLimits();

    /// <param name="budget">Optional per-request cap on total JSON Schema evaluation time (M1).</param>
    public IReadOnlyList<ValidationError> Validate(KeyDefinition def, JsonNode? value, string pointer = "/value", ValidationBudget? budget = null)
    {
        var rules = def.Validation;
        if (value is null) // JSON null
        {
            if (rules.Required) return [new("required", "A value is required.", pointer)];
            return rules.Nullable ? [] : [new("null_not_allowed", "Null is not allowed for this key.", pointer)];
        }

        var errors = new List<ValidationError>();
        switch (def.ValueType)
        {
            case ValueType.Text: ValidateText(value, rules, errors, pointer); break;
            case ValueType.Number: ValidateNumber(value, rules, errors, pointer); break;
            case ValueType.Boolean: ValidateBool(value, rules, errors, pointer); break;
            case ValueType.List: ValidateList(def, value, rules, errors, pointer); break;
            case ValueType.Json: ValidateJson(value, rules, errors, pointer, budget); break;
        }
        return errors;
    }

    private static bool IsKind(JsonNode n, JsonValueKind k) => n is JsonValue v && v.GetValueKind() == k;

    private static bool TryNumber(JsonNode n, out decimal d)
    {
        d = 0;
        return IsKind(n, JsonValueKind.Number) && decimal.TryParse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
    }

    private void ValidateText(JsonNode v, ValidationRules r, List<ValidationError> e, string p)
    {
        if (!IsKind(v, JsonValueKind.String)) { e.Add(new("type_mismatch", "Expected a text value.", p)); return; }
        var s = v.GetValue<string>();
        if (Encoding.UTF8.GetByteCount(s) > _limits.MaxTextBytes) { e.Add(new("limit_exceeded", "The text exceeds the maximum size.", p)); return; }
        if (r.Required && s.Length == 0) e.Add(new("required", "A non-empty value is required.", p));
        if (r.MinLength is { } min && s.Length < min) e.Add(new("too_short", $"The text must have at least {min} characters.", p));
        if (r.MaxLength is { } max && s.Length > max) e.Add(new("too_long", $"The text must have at most {max} characters.", p));
        CheckChoices(v, r, e, p);
    }

    private void ValidateNumber(JsonNode v, ValidationRules r, List<ValidationError> e, string p)
    {
        if (!TryNumber(v, out var d)) { e.Add(new("type_mismatch", "Expected a number.", p)); return; }
        CheckRange(d, r, e, p);
        CheckChoices(v, r, e, p);
    }

    private static void CheckRange(decimal d, ValidationRules r, List<ValidationError> e, string p)
    {
        if ((r.Min is { } min && d < min) || (r.Max is { } max && d > max))
            e.Add(new("out_of_range", $"The value must be between {r.Min?.ToString(CultureInfo.InvariantCulture) ?? "-infinity"} and {r.Max?.ToString(CultureInfo.InvariantCulture) ?? "infinity"}.", p));
    }

    private static void ValidateBool(JsonNode v, ValidationRules r, List<ValidationError> e, string p)
    {
        if (!IsKind(v, JsonValueKind.True) && !IsKind(v, JsonValueKind.False)) { e.Add(new("type_mismatch", "Expected true or false.", p)); return; }
        CheckChoices(v, r, e, p);
    }

    private void ValidateList(KeyDefinition def, JsonNode v, ValidationRules r, List<ValidationError> e, string p)
    {
        if (v is not JsonArray arr) { e.Add(new("type_mismatch", "Expected a list.", p)); return; }
        if (arr.Count > _limits.MaxListItems) { e.Add(new("limit_exceeded", $"A list may have at most {_limits.MaxListItems} items.", p)); return; }
        if (r.Required && arr.Count == 0) e.Add(new("required", "A non-empty list is required.", p));
        if (r.MinLength is { } min && arr.Count < min) e.Add(new("too_short", $"The list must have at least {min} items.", p));
        if (r.MaxLength is { } max && arr.Count > max) e.Add(new("too_long", $"The list must have at most {max} items.", p));
        for (var i = 0; i < arr.Count; i++)
        {
            var item = arr[i]; var ip = $"{p}/{i}";
            if (item is null) { e.Add(new("null_not_allowed", "List items cannot be null.", ip)); continue; }
            switch (def.ElementType)
            {
                case ValueType.Text:
                    if (!IsKind(item, JsonValueKind.String)) e.Add(new("type_mismatch", "Expected a text item.", ip));
                    else if (Encoding.UTF8.GetByteCount(item.GetValue<string>()) > _limits.MaxTextBytes) e.Add(new("limit_exceeded", "The item exceeds the maximum size.", ip));
                    else CheckChoices(item, r, e, ip);
                    break;
                case ValueType.Number:
                    if (!TryNumber(item, out var d)) e.Add(new("type_mismatch", "Expected a number item.", ip));
                    else { CheckRange(d, r, e, ip); CheckChoices(item, r, e, ip); }
                    break;
                case ValueType.Boolean:
                    if (!IsKind(item, JsonValueKind.True) && !IsKind(item, JsonValueKind.False)) e.Add(new("type_mismatch", "Expected a boolean item.", ip));
                    else CheckChoices(item, r, e, ip);
                    break;
                default:
                    e.Add(new("type_mismatch", "The list element type is not supported.", ip));
                    break;
            }
        }
    }

    private void ValidateJson(JsonNode v, ValidationRules r, List<ValidationError> e, string p, ValidationBudget? budget)
    {
        var text = v.ToJsonString();
        if (Encoding.UTF8.GetByteCount(text) > _limits.MaxJsonValueBytes) { e.Add(new("limit_exceeded", "The JSON value exceeds the maximum size.", p)); return; }
        if (Depth(v) > _limits.MaxNestingDepth) { e.Add(new("limit_exceeded", $"The JSON value is nested deeper than {_limits.MaxNestingDepth} levels.", p)); return; }
        if (FindUnusablePropertyNames(v, p) is { } badObject)
            e.Add(new("invalid_property_name", "Property names must not be empty or contain ':', and no two names in one object may differ only by case.", badObject));
        if (r.Required && IsEmptyJson(v)) { e.Add(new("required", "A non-empty value is required.", p)); return; }
        if (r.JsonSchema is { } schema) e.AddRange(schemas.Evaluate(schema, v, budget).Select(x => x with { Pointer = p }));
    }

    /// <summary>
    /// ADR-0004 (b): the JSON pointer of the first object (depth-first, any depth) whose property names cannot be used as .NET configuration
    /// paths (empty, containing ':', or equal ignoring case), or null. Recursion is bounded: the depth limit is checked first.
    /// </summary>
    private static string? FindUnusablePropertyNames(JsonNode? n, string pointer)
    {
        if (n is JsonObject o)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (o.Any(kv => kv.Key.Length == 0 || kv.Key.Contains(':') || !seen.Add(kv.Key))) return pointer;
            foreach (var (name, child) in o)
                if (FindUnusablePropertyNames(child, $"{pointer}/{name.Replace("~", "~0").Replace("/", "~1")}") is { } found) return found;
        }
        else if (n is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
                if (FindUnusablePropertyNames(a[i], $"{pointer}/{i}") is { } found) return found;
        }
        return null;
    }

    private static bool IsEmptyJson(JsonNode v) => v switch
    {
        JsonObject o => o.Count == 0,
        JsonArray a => a.Count == 0,
        JsonValue s when s.GetValueKind() == JsonValueKind.String => s.GetValue<string>().Length == 0,
        _ => false,
    };

    private static int Depth(JsonNode? n) => n switch
    {
        JsonObject o => 1 + (o.Count == 0 ? 0 : o.Max(kv => Depth(kv.Value))),
        JsonArray a => 1 + (a.Count == 0 ? 0 : a.Max(Depth)),
        _ => 0,
    };

    private static void CheckChoices(JsonNode v, ValidationRules r, List<ValidationError> e, string p)
    {
        if (r.AllowedChoices is not { Count: > 0 } choices) return;
        if (!choices.Any(c => ChoiceEquals(c, v))) e.Add(new("not_allowed", "The value is not one of the allowed choices.", p));
    }

    internal static bool ChoiceEquals(JsonNode? choice, JsonNode v) =>
        choice is not null && TryNumber(choice, out var a) && TryNumber(v, out var b) ? a == b : JsonNode.DeepEquals(choice, v);
}

/// <summary>Checks that a key definition itself is coherent (used on create/update; the stored-values check lives in DefinitionService).</summary>
public sealed partial class DefinitionValidator(IJsonSchemaEvaluator schemas, ConfigurationLimits? limits = null)
{
    private readonly ConfigurationLimits _limits = limits ?? new ConfigurationLimits();

    private const int MaxNameLength = 200;

    // Segments between '.' or ':' are not empty (ADR-0004); \z, so that a trailing newline does not pass.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-]*([.:][A-Za-z0-9_\-]+)*\z")]
    private static partial Regex NamePattern();

    /// <param name="newName">False on update: the name is immutable and was accepted at creation, possibly under the older, wider pattern.</param>
    public IReadOnlyList<ValidationError> Validate(KeyDefinition d, bool newName = true)
    {
        var e = new List<ValidationError>();
        var r = d.Validation;
        if (newName && (d.Name is not { Length: <= MaxNameLength } name || !NamePattern().IsMatch(name)))
            e.Add(new("invalid_name", "The name must be 1-200 characters: letters, digits, '_' or '-', in segments separated by a single '.' or ':'. It starts with a letter or digit and does not end with '.' or ':'.", "/name"));

        if (d.ValueType == ValueType.List)
        {
            if (d.ElementType is not (ValueType.Text or ValueType.Number or ValueType.Boolean))
                e.Add(new("invalid_element_type", "A list needs an element type of text, number or boolean.", "/elementType"));
        }
        else if (d.ElementType is not null) e.Add(new("invalid_element_type", "Only lists have an element type.", "/elementType"));

        var numeric = d.ValueType == ValueType.Number || (d.ValueType == ValueType.List && d.ElementType == ValueType.Number);
        if ((r.Min is not null || r.Max is not null) && !numeric) e.Add(new("invalid_rule", "Min and max apply only to numbers.", "/validation"));
        if (r.Min is { } min && r.Max is { } max && min > max) e.Add(new("invalid_rule", "Min must not exceed max.", "/validation"));
        var lengthy = d.ValueType is ValueType.Text or ValueType.List;
        if ((r.MinLength is not null || r.MaxLength is not null) && !lengthy) e.Add(new("invalid_rule", "Length limits apply only to text and lists.", "/validation"));
        if (r.MinLength < 0 || r.MaxLength < 0 || (r.MinLength > r.MaxLength)) e.Add(new("invalid_rule", "Length limits are inconsistent.", "/validation"));
        if (r.JsonSchema is not null && d.ValueType != ValueType.Json) e.Add(new("invalid_rule", "A JSON Schema applies only to json keys.", "/validation/jsonSchema"));
        if (r.AllowedChoices is { Count: > 0 } && d.ValueType == ValueType.Json) e.Add(new("invalid_rule", "Allowed choices do not apply to json keys.", "/validation"));
        if (r.JsonSchema is { } schema) e.AddRange(schemas.CheckSchema(schema));

        if (r.AllowedChoices is { Count: > 0 } choices)
        {
            // Every choice must itself be a valid element of the key's type.
            var probe = new ValueValidator(schemas, _limits);
            var elementDef = d with
            {
                ValueType = d.ValueType == ValueType.List ? d.ElementType ?? ValueType.Text : d.ValueType,
                Validation = r with { AllowedChoices = null, Required = false, Nullable = false },
            };
            foreach (var (c, i) in choices.Select((c, i) => (c, i)))
                if (c is null || probe.Validate(elementDef, c).Count > 0)
                    e.Add(new("invalid_rule", "An allowed choice does not fit the key's type or rules.", $"/validation/allowedChoices/{i}"));
        }
        return e;
    }
}
