using System.Text.Json;
using ConfigurationService.Domain.Model;

namespace ConfigurationService.Api.Auth;

/// <summary>One entry of the token's <c>organization</c> claim: the stable organization id, the alias key, and the client roles nested in it.</summary>
public sealed record OrgEntry(string Alias, Guid Id, IReadOnlyDictionary<string, IReadOnlySet<string>> ClientRoles);

/// <summary>
/// The result of reading a validated token's payload. It never throws: anything missing, ambiguous, duplicated or of the wrong shape is
/// reported as a denial or simply yields no privileges (ADR-0002 deny rules). Raw claims never leave this type.
/// </summary>
public sealed record ParsedToken
{
    /// <summary>Non-null: the whole token is unusable (coarse reason code, safe to log).</summary>
    public string? Denial { get; init; }
    public string Subject { get; init; } = "";
    public string Display { get; init; } = "";
    public string? ClientId { get; init; }
    public bool HumanSession { get; init; }
    public bool HasRequiredScope { get; init; }
    /// <summary>Realm and client roles from the trusted top-level locations (never organization-nested).</summary>
    public IReadOnlyList<RoleRef> TopLevelRoles { get; init; } = [];
    /// <summary>Valid, unambiguous organization entries (empty when the claim is absent, malformed, or ambiguous).</summary>
    public IReadOnlyList<OrgEntry> Organizations { get; init; } = [];
    public DateTimeOffset? Expires { get; init; }
}

public static class TokenParser
{
    public static ParsedToken Parse(string payloadJson, AuthOptions o)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return Parse(doc.RootElement, o);
        }
        catch (JsonException) { return new ParsedToken { Denial = "malformed_token" }; }
    }

    public static ParsedToken Parse(JsonElement root, AuthOptions o)
    {
        if (root.ValueKind != JsonValueKind.Object) return new ParsedToken { Denial = "malformed_token" };

        // Duplicate property names are ambiguous: parsers disagree on which one wins, so every claim we rely on must be unique.
        var used = new[] { o.SubjectClaim, o.DisplayNameClaim, o.ScopeClaim, o.OrganizationClaim, o.ResourceAccessClaim, o.RealmAccessClaim, "exp" }
            .Concat(o.ClientIdClaims).Concat(o.HumanIndicatorClaims);
        if (used.Any(n => Count(root, n) > 1)) return new ParsedToken { Denial = "duplicate_claim" };

        if (!TryString(root, o.SubjectClaim, out var sub) || string.IsNullOrWhiteSpace(sub)) return new ParsedToken { Denial = "missing_subject" };

        // Client identity: azp and client_id must agree when both are present.
        var clientIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in o.ClientIdClaims)
        {
            if (!root.TryGetProperty(name, out var v)) continue;
            if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) return new ParsedToken { Denial = "malformed_client_id" };
            clientIds.Add(v.GetString()!);
        }
        if (clientIds.Count > 1) return new ParsedToken { Denial = "ambiguous_client_id" };

        var top = new List<RoleRef>();
        ReadTopLevelRoles(root, o, top);

        DateTimeOffset? exp = root.TryGetProperty("exp", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var secs)
            ? DateTimeOffset.FromUnixTimeSeconds(secs) : null;

        return new ParsedToken
        {
            Subject = sub!,
            Display = TryString(root, o.DisplayNameClaim, out var disp) && !string.IsNullOrWhiteSpace(disp) ? disp! : sub!,
            ClientId = clientIds.FirstOrDefault(),
            HumanSession = o.HumanIndicatorClaims.Any(n => root.TryGetProperty(n, out _)),
            HasRequiredScope = HasScope(root, o),
            TopLevelRoles = top,
            Organizations = ReadOrganizations(root, o),
            Expires = exp,
        };
    }

    private static int Count(JsonElement obj, string name) => obj.EnumerateObject().Count(p => p.NameEquals(name));

    private static bool TryString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString();
        return true;
    }

    private static bool HasScope(JsonElement root, AuthOptions o)
    {
        if (!root.TryGetProperty(o.ScopeClaim, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(o.RequiredScope, StringComparer.Ordinal),
            JsonValueKind.Array => v.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == o.RequiredScope),
            _ => false,
        };
    }

    /// <summary>A roles array of strings; null when the shape is wrong (then the whole container grants nothing).</summary>
    private static List<string>? Roles(JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object || Count(container, "roles") != 1) return null;
        var roles = container.GetProperty("roles");
        if (roles.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var r in roles.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(r.GetString())) return null;
            list.Add(r.GetString()!);
        }
        return list;
    }

    private static void ReadTopLevelRoles(JsonElement root, AuthOptions o, List<RoleRef> into)
    {
        if (root.TryGetProperty(o.RealmAccessClaim, out var realm) && Roles(realm) is { } realmRoles)
            into.AddRange(realmRoles.Select(n => new RoleRef(GrantRoleType.Realm, null, n)));

        if (root.TryGetProperty(o.ResourceAccessClaim, out var ra) && ra.ValueKind == JsonValueKind.Object)
        {
            var names = ra.EnumerateObject().Select(p => p.Name).ToList();
            if (names.Count != names.Distinct(StringComparer.Ordinal).Count()) return;   // duplicate client keys: ambiguous, grant nothing
            foreach (var p in ra.EnumerateObject())
                if (Roles(p.Value) is { } clientRoles)
                    into.AddRange(clientRoles.Select(n => new RoleRef(GrantRoleType.Client, p.Name, n)));
        }
    }

    private static List<OrgEntry> ReadOrganizations(JsonElement root, AuthOptions o)
    {
        var result = new List<OrgEntry>();
        if (!root.TryGetProperty(o.OrganizationClaim, out var org) || org.ValueKind != JsonValueKind.Object) return result;
        var aliases = org.EnumerateObject().Select(p => p.Name).ToList();
        if (aliases.Count != aliases.Distinct(StringComparer.Ordinal).Count()) return [];   // duplicate alias keys

        foreach (var entry in org.EnumerateObject())
        {
            var v = entry.Value;
            if (v.ValueKind != JsonValueKind.Object || Count(v, "id") != 1) continue;
            if (v.GetProperty("id").ValueKind != JsonValueKind.String || !Guid.TryParse(v.GetProperty("id").GetString(), out var id)) continue;

            var clientRoles = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
            if (Count(v, o.ResourceAccessClaim) == 1 && v.GetProperty(o.ResourceAccessClaim) is { ValueKind: JsonValueKind.Object } nested)
            {
                var clients = nested.EnumerateObject().Select(p => p.Name).ToList();
                if (clients.Count == clients.Distinct(StringComparer.Ordinal).Count())
                    foreach (var c in nested.EnumerateObject())
                        if (Roles(c.Value) is { } roles) clientRoles[c.Name] = roles.ToHashSet(StringComparer.Ordinal);
            }
            result.Add(new OrgEntry(entry.Name, id, clientRoles));
        }
        // Two entries claiming the same organization id are ambiguous: no tenant privileges from any organization.
        return result.Select(r => r.Id).Distinct().Count() == result.Count ? result : [];
    }
}
