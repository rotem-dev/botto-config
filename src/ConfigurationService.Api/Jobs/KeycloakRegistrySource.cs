using System.Net.Http.Headers;
using System.Text.Json;
using ConfigurationService.Domain.Registry;

namespace ConfigurationService.Api.Jobs;

/// <summary>
/// Keycloak admin client for the registry sync (ADR-0002 Q1 B). Read-only: it only issues GETs with a service-account token that needs
/// view-clients and view-realm (organizations) permissions. On Keycloak 26.8+ the sync client also needs the built-in client scope
/// <c>kc-admin-api</c> (Default scope) so its token carries scope kc-admin-api and aud https://host/auth/admin/realms/{realm}; roles alone give 401.
/// Verified against Keycloak 26.8.2 (organizations list: id, alias, name; clients with string attributes). See docs/keycloak/README.md.
/// Conventions (client attributes, set in Keycloak): a logical application client carries <c>MarkerAttribute=true</c>; a pair consumer client
/// carries <c>PairApplicationAttribute</c> (the application client id) and <c>PairOrganizationAttribute</c> (the organization id).
/// The client secret comes from configuration or the environment (Key Vault), never from this repository.
/// </summary>
public sealed class KeycloakSyncOptions
{
    public const string Section = "KeycloakSync";
    /// <summary>https://host/realms/{realm} (the same value as Authentication:Authority).</summary>
    public string Authority { get; set; } = "";
    /// <summary>https://host/admin/realms/{realm}; derived from Authority when empty.</summary>
    public string? AdminBaseUrl { get; set; }
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string MarkerAttribute { get; set; } = "configuration.application";
    public string PairApplicationAttribute { get; set; } = "configuration.application-client-id";
    public string PairOrganizationAttribute { get; set; } = "configuration.organization-id";
    public int PageSize { get; set; } = 100;
}

/// <summary>The Keycloak Admin API refused the sync token (401/403). The message is a fixed hint and never carries tokens or response bodies.</summary>
public sealed class KeycloakAdminAccessException(int statusCode)
    : RegistrySourceException($"Keycloak Admin API returned {statusCode}. {KeycloakAdminAccessException.Hint}")
{
    public const string Hint = "Keycloak Admin API refused the registry-sync token: check the kc-admin-api client scope (Default scope) on Keycloak 26.8+ and the realm-management roles (view-clients, view-realm / view-organizations) of the sync client.";
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// The Keycloak token endpoint refused or failed the client-credentials request of the sync client. The message is fixed text with the HTTP
/// status (or the transport error kind) and a hint; it never carries the client secret, tokens or response bodies.
/// </summary>
public sealed class KeycloakTokenException : RegistrySourceException
{
    public const string Hint = "Check KeycloakSync:ClientId and KeycloakSync:ClientSecret (the registry-sync client, client authentication and service accounts enabled) and KeycloakSync:Authority.";

    public KeycloakTokenException(int statusCode) : base($"Keycloak token endpoint returned {statusCode}. {Hint}") => StatusCode = statusCode;
    public KeycloakTokenException(string reason) : base($"Keycloak token endpoint failed: {reason}. {Hint}") { }

    /// <summary>The HTTP status of the token response; null when there was no usable response.</summary>
    public int? StatusCode { get; }
}

public sealed class KeycloakRegistrySource(HttpClient http, KeycloakSyncOptions options) : IRegistrySource
{
    private string AdminBase => (options.AdminBaseUrl ?? options.Authority.Replace("/realms/", "/admin/realms/", StringComparison.Ordinal)).TrimEnd('/');

    public async Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default)
    {
        if (options.PageSize < 1) throw new RegistrySourceException($"KeycloakSync:PageSize must be at least 1 (configured: {options.PageSize}). Nothing was synced.");
        var token = await GetTokenAsync(ct);

        var tenants = new List<RegistryTenant>();
        foreach (var o in await PagedAsync("/organizations", token, ct))
            if (Str(o, "id") is { } id && Guid.TryParse(id, out var orgId) && Str(o, "alias") is { } alias)
                tenants.Add(new RegistryTenant(orgId, alias, Str(o, "name") ?? alias));

        var apps = new List<RegistryApplication>();
        var accounts = new List<RegistryServiceAccount>();
        foreach (var c in await PagedAsync("/clients", token, ct))
        {
            if (Str(c, "clientId") is not { } clientId) continue;
            var attrs = c.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
            string? Attr(string n) => attrs.ValueKind == JsonValueKind.Object && attrs.TryGetProperty(n, out var v) ? AttrValue(v) : null;

            if (string.Equals(Attr(options.MarkerAttribute), "true", StringComparison.OrdinalIgnoreCase)) apps.Add(new RegistryApplication(clientId, Str(c, "name") ?? clientId));
            if (Attr(options.PairApplicationAttribute) is { } appClient && Guid.TryParse(Attr(options.PairOrganizationAttribute), out var org)
                && c.TryGetProperty("serviceAccountsEnabled", out var sa) && sa.ValueKind == JsonValueKind.True)
                accounts.Add(new RegistryServiceAccount(clientId, appClient, org));
        }
        return new RegistrySnapshot(tenants, apps, accounts);
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, options.Authority.TrimEnd('/') + "/protocol/openid-connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = options.ClientId, ["client_secret"] = options.ClientSecret,
            }),
        };
        HttpResponseMessage res;
        try { res = await http.SendAsync(req, ct); }
        catch (HttpRequestException e) { throw new KeycloakTokenException($"no response ({e.HttpRequestError})"); }   // e.Message may carry the URL: not logged
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new KeycloakTokenException("timeout"); }
        using (res)
        {
            // Bad client id or secret: 401 (invalid_client) or 400 (unauthorized_client). The body is never read into the message.
            if (!res.IsSuccessStatusCode) throw new KeycloakTokenException((int)res.StatusCode);
            try
            {
                using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("access_token", out var t)
                    && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } token)
                    return token;
            }
            catch (JsonException) { }
            throw new KeycloakTokenException("the response has no access_token");
        }
    }

    private async Task<List<JsonElement>> PagedAsync(string path, string token, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        var seen = new HashSet<string>();
        var pages = 0;
        for (var first = 0; ; first += options.PageSize)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{AdminBase}{path}?first={first}&max={options.PageSize}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage sent;
            // An HttpClient timeout is a TaskCanceledException; the sync service rethrows cancellations, so report it as a source failure instead.
            try { sent = await http.SendAsync(req, ct); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new RegistrySourceException($"Keycloak Admin API timed out for {path}. Nothing was synced."); }
            catch (HttpRequestException e) { throw new RegistrySourceException($"Keycloak Admin API gave no response for {path} ({e.HttpRequestError}). Check KeycloakSync:AdminBaseUrl. Nothing was synced."); }   // e.Message may carry the URL: not used
            using var res = sent;
            if (res.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new KeycloakAdminAccessException((int)res.StatusCode);
            if (!res.IsSuccessStatusCode) throw new RegistrySourceException($"Keycloak Admin API returned {(int)res.StatusCode} for {path}. Nothing was synced.");
            JsonDocument parsed;
            try { parsed = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct); }
            catch (JsonException) { throw new RegistrySourceException($"Keycloak returned a response that is not JSON for {path}. Nothing was synced."); }   // the body is never quoted
            using var doc = parsed;
            // Anything but an array (on any page, the first included) is not a listing: reading it as an empty or last page would sync a partial list.
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new RegistrySourceException($"Keycloak returned a non-array response for {path}. Nothing was synced.");
            var page = doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList();
            var rawCount = doc.RootElement.GetArrayLength();
            // A server that ignores first/max returns the same full page again: a partial list must never be synced (it would deactivate the rest), so fail the run.
            var firstId = page.Count > 0 ? page[0].GetRawText() : null;
            if (firstId is not null && !seen.Add(firstId)) throw new RegistrySourceException($"Keycloak returned a repeated page for {path}; the server ignores paging. Nothing was synced.");
            all.AddRange(page);
            if (rawCount < options.PageSize) return all;
            if (++pages >= MaxPages) throw new RegistrySourceException($"Keycloak listing {path} did not end after {MaxPages} pages. Nothing was synced.");
        }
    }

    // Client attributes are strings; organization-style attributes are string arrays: take the first element. Booleans are tolerated.
    private static string? AttrValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array when v.GetArrayLength() > 0 => AttrValue(v[0]),
        _ => null,
    };

    private const int MaxPages = 1000;

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
