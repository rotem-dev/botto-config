using System.Text.Json.Nodes;
using ConfigurationService.Api.Auth;
using ConfigurationService.Api.Http;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;

namespace ConfigurationService.Api.Endpoints;

/// <summary>
/// Admin-managed registry routes (ADR-0002 Q1, the Keycloak sync is the primary source, this admin registry is the supported manual fallback). All routes are administrator-only (route class AdminOnly; the domain
/// service asserts it again). Mutations use <c>If-Match</c> with the row version (the configuration revision of the last change), return 428 without it,
/// 409 on a stale version or a duplicate, and 422 with field-level errors. Responses carry identifiers and labels only.
/// </summary>
internal static class RegistryEndpoints
{
    private const string Base = "/registry";

    public static void MapRegistryAdmin(this RouteGroupBuilder g)
    {
        g.MapGet(Base + "/tenants", ListTenants);
        g.MapPost(Base + "/tenants", CreateTenant);
        g.MapGet(Base + "/tenants/{id:guid}", GetTenant);
        g.MapPut(Base + "/tenants/{id:guid}", UpdateTenant);
        g.MapPost(Base + "/tenants/{id:guid}:deactivate", (HttpContext h, RegistryAdminService s, Guid id) => SetTenantActive(h, s, id, false));
        g.MapPost(Base + "/tenants/{id:guid}:activate", (HttpContext h, RegistryAdminService s, Guid id) => SetTenantActive(h, s, id, true));

        g.MapGet(Base + "/applications", ListApplications);
        g.MapPost(Base + "/applications", CreateApplication);
        g.MapGet(Base + "/applications/{id:guid}", GetApplication);
        g.MapPut(Base + "/applications/{id:guid}", UpdateApplication);
        g.MapPost(Base + "/applications/{id:guid}:deactivate", (HttpContext h, RegistryAdminService s, Guid id) => SetApplicationActive(h, s, id, false));
        g.MapPost(Base + "/applications/{id:guid}:activate", (HttpContext h, RegistryAdminService s, Guid id) => SetApplicationActive(h, s, id, true));

        g.MapGet(Base + "/service-accounts", ListServiceAccounts);
        g.MapPost(Base + "/service-accounts", CreateServiceAccount);
        g.MapGet(Base + "/service-accounts/{id:guid}", GetServiceAccount);
        g.MapPut(Base + "/service-accounts/{id:guid}", UpdateServiceAccount);
        g.MapPost(Base + "/service-accounts/{id:guid}:deactivate", (HttpContext h, RegistryAdminService s, Guid id) => SetServiceAccountActive(h, s, id, false));
        g.MapPost(Base + "/service-accounts/{id:guid}:activate", (HttpContext h, RegistryAdminService s, Guid id) => SetServiceAccountActive(h, s, id, true));

        g.MapGet(Base + "/changes", ListChanges);
    }

    // ------------------------------------------------------------------ shapes

    internal static JsonObject Json(Tenant t) => new()
    {
        ["id"] = t.Id, ["keycloakOrgId"] = t.KeycloakOrgId, ["alias"] = t.Alias, ["displayName"] = t.DisplayName,
        ["active"] = t.Active, ["source"] = RegistryJson.SourceName(t.Source), ["version"] = t.RowVersion,
    };

    internal static JsonObject Json(Application a) => new()
    {
        ["id"] = a.Id, ["clientId"] = a.KeycloakClientId, ["displayName"] = a.DisplayName,
        ["active"] = a.Active, ["source"] = RegistryJson.SourceName(a.Source), ["version"] = a.RowVersion,
    };

    internal static JsonObject Json(ServiceAccount s) => new()
    {
        ["id"] = s.Id, ["clientId"] = s.KeycloakClientId, ["applicationId"] = s.ApplicationId, ["tenantId"] = s.TenantId,
        ["active"] = s.Active, ["source"] = RegistryJson.SourceName(s.Source), ["version"] = s.RowVersion,
    };

    private static string EntityName(RegistryEntity e) => e switch { RegistryEntity.Tenant => "tenant", RegistryEntity.Application => "application", _ => "serviceAccount" };

    private static JsonObject Json(RegistryChange c) => new()
    {
        ["id"] = c.Id, ["revision"] = c.Revision, ["entityType"] = EntityName(c.Entity), ["entityId"] = c.EntityId,
        ["op"] = c.Op.ToString().ToLowerInvariant(), ["actor"] = new JsonObject { ["sub"] = c.ActorSub, ["display"] = c.ActorDisplay },
        ["createdUtc"] = c.CreatedUtc.ToString("O"), ["source"] = RegistryJson.SourceName(c.Source),
        ["before"] = c.Before?.DeepClone(), ["after"] = c.After?.DeepClone(),
    };

    // ------------------------------------------------------------------ helpers

    private static IResult Failed<T>(Outcome<T> r) => Problems.From(r.Failure!.Value, r.Errors);

    private static IResult Ok<T>(HttpContext http, Outcome<T> r, long version, JsonObject body, int status = StatusCodes.Status200OK, string? location = null)
    {
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "registry"));
        http.Response.Headers.ETag = $"\"{version}\"";
        if (location is not null) http.Response.Headers.Location = location;
        return Results.Json(body, statusCode: status);
    }

    private static async Task<(JsonObject? Body, IResult? Error)> ReadObject(HttpContext http)
    {
        var (body, error) = await BodyReader.ReadAsync(http);
        if (error is not null) return (null, error);
        return body is JsonObject o ? (o, null) : (null, Problems.BadRequest("invalid_body", "A JSON object is required."));
    }

    /// <summary>Optional uuid property: absent or null gives null; present but not a uuid is a field error.</summary>
    private static Guid? OptionalGuid(JsonObject o, string name, string code, string message, List<OperationError> errors)
    {
        if (!o.TryGetPropertyValue(name, out var n) || n is null) return null;
        if (Dto.Guid(o, name) is { } g) return g;
        errors.Add(new(null, code, message, "/" + name));
        return Guid.Empty;
    }

    private static IResult? InvalidInput(List<OperationError> errors) => errors.Count == 0 ? null : Problems.From(FailureKind.Invalid, errors);

    private static (long Version, IResult? Error) Version(HttpContext http)
    {
        var v = AdminEndpoints.ParseIfMatch(http, out var err);
        return (v ?? 0, err);
    }

    /// <summary>Absent: no filter. "true"/"false": that filter. Anything else is a 400 (an unparseable filter must not silently list everything).</summary>
    private static bool TryActiveFilter(string? active, out bool? filter, out IResult? bad)
    {
        filter = null; bad = null;
        if (active is null) return true;
        if (bool.TryParse(active, out var b)) { filter = b; return true; }
        bad = Problems.BadRequest("invalid_active", "active must be true or false.", "/active");
        return false;
    }

    // ------------------------------------------------------------------ tenants

    private static async Task<IResult> ListTenants(HttpContext http, IConfigurationStore store, string? active)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (!TryActiveFilter(active, out var f, out var badActive)) return badActive!;
        var items = (await read.Reader.ListTenantsAsync(http.RequestAborted)).Where(t => f is null || t.Active == f);
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items.Select(t => (JsonNode)Json(t)).ToArray()) });
    }

    private static async Task<IResult> GetTenant(HttpContext http, IConfigurationStore store, Guid id)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (await read.Reader.GetTenantAsync(id, http.RequestAborted) is not { } t) return Problems.NotFound();
        http.Response.Headers.ETag = $"\"{t.RowVersion}\"";
        return Results.Json(Json(t));
    }

    private static async Task<IResult> CreateTenant(HttpContext http, RegistryAdminService service)
    {
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        var errors = new List<OperationError>();
        var org = OptionalGuid(o!, "keycloakOrgId", "invalid_org_id", "keycloakOrgId must be the Keycloak organization id (a uuid).", errors);
        if (InvalidInput(errors) is { } bad) return bad;
        var r = await service.CreateTenantAsync(http.GetPrincipal(), new TenantInput(org, Dto.Str(o!, "alias"), Dto.Str(o!, "displayName")), http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value), 201, $"/v1/admin/registry/tenants/{r.Value.Id}") : Failed(r);
    }

    private static async Task<IResult> UpdateTenant(HttpContext http, RegistryAdminService service, Guid id)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        var errors = new List<OperationError>();
        var org = OptionalGuid(o!, "keycloakOrgId", "invalid_org_id", "keycloakOrgId must be the Keycloak organization id (a uuid).", errors);
        if (InvalidInput(errors) is { } bad) return bad;
        var r = await service.UpdateTenantAsync(http.GetPrincipal(), id, new TenantInput(org, Dto.Str(o!, "alias"), Dto.Str(o!, "displayName")), version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    private static async Task<IResult> SetTenantActive(HttpContext http, RegistryAdminService service, Guid id, bool active)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var r = await service.SetTenantActiveAsync(http.GetPrincipal(), id, active, version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    // ------------------------------------------------------------------ applications

    private static async Task<IResult> ListApplications(HttpContext http, IConfigurationStore store, string? active)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (!TryActiveFilter(active, out var f, out var badActive)) return badActive!;
        var items = (await read.Reader.ListApplicationsAsync(http.RequestAborted)).Where(a => f is null || a.Active == f);
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items.Select(a => (JsonNode)Json(a)).ToArray()) });
    }

    private static async Task<IResult> GetApplication(HttpContext http, IConfigurationStore store, Guid id)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (await read.Reader.GetApplicationAsync(id, http.RequestAborted) is not { } a) return Problems.NotFound();
        http.Response.Headers.ETag = $"\"{a.RowVersion}\"";
        return Results.Json(Json(a));
    }

    private static async Task<IResult> CreateApplication(HttpContext http, RegistryAdminService service)
    {
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        var r = await service.CreateApplicationAsync(http.GetPrincipal(), new ApplicationInput(Dto.Str(o!, "clientId"), Dto.Str(o!, "displayName")), http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value), 201, $"/v1/admin/registry/applications/{r.Value.Id}") : Failed(r);
    }

    private static async Task<IResult> UpdateApplication(HttpContext http, RegistryAdminService service, Guid id)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        var r = await service.UpdateApplicationAsync(http.GetPrincipal(), id, new ApplicationInput(Dto.Str(o!, "clientId"), Dto.Str(o!, "displayName")), version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    private static async Task<IResult> SetApplicationActive(HttpContext http, RegistryAdminService service, Guid id, bool active)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var r = await service.SetApplicationActiveAsync(http.GetPrincipal(), id, active, version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    // ------------------------------------------------------------------ consumer service accounts

    private static async Task<IResult> ListServiceAccounts(HttpContext http, IConfigurationStore store, string? active, Guid? applicationId, Guid? tenantId)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (!TryActiveFilter(active, out var f, out var badActive)) return badActive!;
        var items = (await read.Reader.ListServiceAccountsAsync(http.RequestAborted))
            .Where(s => (f is null || s.Active == f) && (applicationId is null || s.ApplicationId == applicationId) && (tenantId is null || s.TenantId == tenantId));
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items.Select(s => (JsonNode)Json(s)).ToArray()) });
    }

    private static async Task<IResult> GetServiceAccount(HttpContext http, IConfigurationStore store, Guid id)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        if (await read.Reader.GetServiceAccountAsync(id, http.RequestAborted) is not { } s) return Problems.NotFound();
        http.Response.Headers.ETag = $"\"{s.RowVersion}\"";
        return Results.Json(Json(s));
    }

    private static ServiceAccountInput? ParseAccount(JsonObject o, out IResult? bad)
    {
        var errors = new List<OperationError>();
        var app = OptionalGuid(o, "applicationId", "invalid_application_id", "applicationId must be the id of a registered application (a uuid).", errors);
        var tenant = OptionalGuid(o, "tenantId", "invalid_tenant_id", "tenantId must be the id of a registered tenant (a uuid).", errors);
        bad = InvalidInput(errors);
        return bad is null ? new ServiceAccountInput(Dto.Str(o, "clientId"), app, tenant) : null;
    }

    private static async Task<IResult> CreateServiceAccount(HttpContext http, RegistryAdminService service)
    {
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        if (ParseAccount(o!, out var bad) is not { } input) return bad!;
        var r = await service.CreateServiceAccountAsync(http.GetPrincipal(), input, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value), 201, $"/v1/admin/registry/service-accounts/{r.Value.Id}") : Failed(r);
    }

    private static async Task<IResult> UpdateServiceAccount(HttpContext http, RegistryAdminService service, Guid id)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var (o, error) = await ReadObject(http);
        if (error is not null) return error;
        if (ParseAccount(o!, out var bad) is not { } input) return bad!;
        var r = await service.UpdateServiceAccountAsync(http.GetPrincipal(), id, input, version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    private static async Task<IResult> SetServiceAccountActive(HttpContext http, RegistryAdminService service, Guid id, bool active)
    {
        var (version, vErr) = Version(http);
        if (vErr is not null) return vErr;
        var r = await service.SetServiceAccountActiveAsync(http.GetPrincipal(), id, active, version, http.RequestAborted);
        return r.Succeeded ? Ok(http, r, r.Value!.RowVersion, Json(r.Value)) : Failed(r);
    }

    // ------------------------------------------------------------------ audit

    private static async Task<IResult> ListChanges(HttpContext http, IConfigurationStore store, string? entityType, Guid? entityId, string? cursor, int? limit)
    {
        RegistryEntity? entity = entityType switch
        {
            null => null, "tenant" => RegistryEntity.Tenant, "application" => RegistryEntity.Application, "serviceAccount" => RegistryEntity.ServiceAccount,
            _ => (RegistryEntity?)(-1),
        };
        if (entity is { } e && !Enum.IsDefined(e)) return Problems.BadRequest("invalid_entity_type", "entityType must be tenant, application or serviceAccount.", "/entityType");
        long? before = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!long.TryParse(cursor, out var b) || b < 1) return Problems.BadRequest("invalid_cursor", "The cursor is not valid.", "/cursor");
            before = b;
        }
        if (limit is < 1 or > 200) return Problems.BadRequest("invalid_limit", "limit must be between 1 and 200.", "/limit");
        var take = limit ?? 50;
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var rows = await read.Reader.ListRegistryChangesAsync(entity, entityId, before, take + 1, http.RequestAborted);
        var page = rows.Take(take).ToList();
        return Results.Json(new JsonObject
        {
            ["items"] = new JsonArray(page.Select(c => (JsonNode)Json(c)).ToArray()),
            ["nextCursor"] = rows.Count > take ? page[^1].Id.ToString() : null,
        });
    }
}
