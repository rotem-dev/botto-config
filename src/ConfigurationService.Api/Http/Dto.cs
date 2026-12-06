using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.Api.Http;

/// <summary>JSON shapes of the contract (openapi/v1.yaml). Parsing never throws: problems come back as caller-safe error lists.</summary>
internal static class Dto
{
    public const int MaxBodyBytes = 1024 * 1024;

    public static string Kind(ScopeKind k) => k.ToString().ToLowerInvariant();

    public static ScopeKind? ParseKind(string? s) => s is not null && Enum.TryParse<ScopeKind>(s, true, out var k) && Enum.IsDefined(k) ? k : null;

    public static JsonObject Scope(ScopeRef s)
    {
        var o = new JsonObject { ["kind"] = Kind(s.Kind) };
        if (s.TenantId is { } t) o["tenantId"] = t;
        if (s.ApplicationId is { } a) o["applicationId"] = a;
        return o;
    }

    public static ScopeRef? ParseScope(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var kind = ParseKind(Str(o, "kind"));
        if (kind is null) return null;
        return ScopeRef.TryCreate(kind.Value, Guid(o, "tenantId"), Guid(o, "applicationId"));
    }

    public static string? Str(JsonObject o, string name) => o.TryGetPropertyValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    public static Guid? Guid(JsonObject o, string name) => Str(o, name) is { } s && System.Guid.TryParse(s, out var g) ? g : null;

    public static long? Long(JsonObject o, string name) => o.TryGetPropertyValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<long>(out var l) ? l : null;

    public static JsonObject Definition(KeyDefinition d)
    {
        var o = new JsonObject
        {
            ["id"] = d.Id, ["name"] = d.Name, ["type"] = ModelJson.TypeName(d.ValueType),
            ["validation"] = ModelJson.ToJson(d.Validation), ["userEditable"] = d.UserEditable, ["retired"] = d.IsRetired, ["version"] = d.RowVersion,
        };
        if (d.ElementType is { } e) o["elementType"] = ModelJson.TypeName(e);
        return o;
    }

    /// <summary>Parses a definition body; <paramref name="error"/> is a caller-safe message when null is returned.</summary>
    public static KeyDefinition? ParseDefinition(JsonNode? body, Guid id, out ProblemError? error)
    {
        error = null;
        if (body is not JsonObject o) { error = new("", "invalid_body", "A JSON object is required."); return null; }
        var name = Str(o, "name");
        var type = Str(o, "type");
        if (type is null) { error = new("/type", "required", "A type is required."); return null; }
        try
        {
            var vt = ModelJson.ParseType(type);
            ValueType? et = Str(o, "elementType") is { } e ? ModelJson.ParseType(e) : null;
            var rules = o["validation"] is JsonObject v ? ModelJson.RulesFromJson(v) : new ValidationRules();
            return new KeyDefinition
            {
                Id = id, Name = name ?? "", ValueType = vt, ElementType = et, Validation = rules,
                UserEditable = o["userEditable"] is JsonValue ue && ue.TryGetValue<bool>(out var b) && b,
            };
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or ArgumentException)
        {
            error = new("/validation", "invalid_body", "The type or validation rules are malformed.");
            return null;
        }
    }

    public static JsonObject Grant(SharedGrant g) => new()
    {
        ["id"] = g.Id, ["definitionId"] = g.DefinitionId, ["scope"] = Scope(g.Scope),
        ["role"] = new JsonObject
        {
            ["type"] = g.RoleType == GrantRoleType.Realm ? "realm" : "client", ["clientId"] = g.RoleClientId, ["name"] = g.RoleName,
        },
    };

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();

    public static string Revision(Revision r) => $"{r.Epoch}.{r.Number}";

    public static JsonObject RevisionJson(Revision r) => new() { ["epoch"] = r.Epoch, ["number"] = r.Number };

    public static JsonObject ChangeSet(ChangeSet cs) => new()
    {
        ["changeSetId"] = cs.Id, ["revision"] = cs.Revision, ["createdUtc"] = cs.CreatedUtc.ToString("O"), ["kind"] = cs.Kind.ToString().ToLowerInvariant(),
    };
}

internal static class BodyReader
{
    /// <summary>Duplicate keys are ambiguous input (last-wins vs first-wins): refuse them with 400 instead of letting them throw lazily when a handler touches the object.</summary>
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false, MaxDepth = 64 };

    /// <summary>Reads a bounded JSON body. Returns an error result for oversize (422 limit_exceeded) or malformed (400) bodies.</summary>
    public static async Task<(JsonNode? Body, IResult? Error)> ReadAsync(HttpContext http)
    {
        var (body, error, _) = await ReadWithHashAsync(http);
        return (body, error);
    }

    /// <summary>As <see cref="ReadAsync"/>, plus the SHA-256 (hex) of the raw request bytes, used to bind an Idempotency-Key to its body.</summary>
    public static async Task<(JsonNode? Body, IResult? Error, string Hash)> ReadWithHashAsync(HttpContext http)
    {
        if (http.Request.ContentLength > Dto.MaxBodyBytes) return (null, Problems.LimitExceeded("The request body is too large."), "");
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            ms.Write(buffer, 0, n);
            if (ms.Length > Dto.MaxBodyBytes) return (null, Problems.LimitExceeded("The request body is too large."), "");
        }
        if (ms.Length == 0) return (null, Problems.BadRequest("invalid_body", "A JSON body is required."), "");
        var bytes = ms.ToArray();
        try { return (JsonNode.Parse(bytes, documentOptions: StrictJson) ?? JsonValue.Create<string?>(null), null, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))); }
        // Duplicate property names are rejected at parse time by StrictJson; the ArgumentException guard covers anything that would otherwise surface later as a 500.
        catch (Exception e) when (e is JsonException or ArgumentException)
        { return (null, Problems.BadRequest("invalid_json", "The body is not valid JSON (duplicate keys are not allowed)."), ""); }
    }
}
