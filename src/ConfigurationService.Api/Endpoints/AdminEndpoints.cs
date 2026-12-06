using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Auth;
using ConfigurationService.Api.Http;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ConfigurationService.Api.Endpoints;

/// <summary>
/// Admin routes (human principals). Every list, lookup, search, count and history read goes through the visibility-filtered repository
/// methods, so a caller can only ever see what the principal's <see cref="VisibilityFilter"/> allows; not visible and not existing are both 404.
/// </summary>
public static class AdminEndpoints
{
    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/v1/admin").RequireClass(RouteClass.Admin);
        admin.MapGet("/me", Me);
        admin.MapGet("/tenants", ListTenants);
        admin.MapGet("/applications", ListApplications);
        admin.MapGet("/settings", ListSettings);
        admin.MapPost("/change-sets", CreateChangeSet);
        admin.MapGet("/history", ListHistory);
        admin.MapPost("/rollbacks", Rollback);

        var adminOnly = app.MapGroup("/v1/admin").RequireClass(RouteClass.AdminOnly);
        adminOnly.MapGet("/registry/sync-status", SyncStatus);
        adminOnly.MapRegistryAdmin();
        adminOnly.MapGet("/key-definitions", ListDefinitions);
        adminOnly.MapPost("/key-definitions", CreateDefinition);
        adminOnly.MapGet("/key-definitions/{id:guid}", GetDefinition);
        adminOnly.MapPut("/key-definitions/{id:guid}", UpdateDefinition);
        adminOnly.MapPost("/key-definitions/{id:guid}:retire", RetireDefinition);
        adminOnly.MapGet("/shared-grants", ListGrants);
        adminOnly.MapPost("/shared-grants", CreateGrant);
        adminOnly.MapDelete("/shared-grants/{id:guid}", DeleteGrant);
    }

    // ------------------------------------------------------------------ helpers

    private static string? Cursor(string? name) => name is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? DecodeCursor(string? c)
    {
        if (string.IsNullOrEmpty(c)) return null;
        try
        {
            var s = c.Replace('-', '+').Replace('_', '/');
            return Encoding.UTF8.GetString(Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=')));
        }
        catch (FormatException) { return null; }
    }

    /// <summary>limit is 1..200 (default 50); an out-of-range value is a 400 invalid_limit, as in openapi/v1.yaml.</summary>
    private static bool TryLimit(int? limit, out int take, out IResult? error)
    {
        take = limit ?? 50;
        error = take is < 1 or > 200 ? Problems.BadRequest("invalid_limit", "limit must be between 1 and 200.", "/limit") : null;
        return error is null;
    }

    internal static long? ParseIfMatch(HttpContext http, out IResult? error)
    {
        error = null;
        var raw = http.Request.Headers.IfMatch.ToString().Trim();
        if (raw.Length == 0) { error = Problems.PreconditionRequired("An If-Match header with the current version is required."); return null; }
        if (raw.StartsWith("W/", StringComparison.Ordinal)) raw = raw[2..];
        if (long.TryParse(raw.Trim('"'), out var v)) return v;
        error = Problems.BadRequest("invalid_if_match", "If-Match must be the version of the resource.");
        return null;
    }

    private static string VersionTag(long v) => $"\"{v}\"";

    // ------------------------------------------------------------------ me, selectors

    private static IResult Me(HttpContext http, IOptions<ServiceOptions> service)
    {
        var p = http.GetPrincipal();
        var type = p.IsAdministrator ? "administrator" : p.Access.Pairs.Count > 0 ? "pairEditor" : "sharedEditor";
        return Results.Json(new JsonObject
        {
            ["principalType"] = type, ["environment"] = service.Value.EnvironmentName,
            ["capabilities"] = new JsonObject
            {
                ["manageDefinitions"] = p.IsAdministrator, ["manageSharedGrants"] = p.IsAdministrator, ["manageRegistry"] = p.IsAdministrator,
                ["editAnyScope"] = p.IsAdministrator, ["rollback"] = true,
            },
            // ADR-0005: exactly the pairs authorization resolved for this request. null = every combination (administrators); [] = no pair.
            ["pairs"] = p.IsAdministrator ? null : new JsonArray(p.Access.Pairs.OrderBy(x => x.TenantId).ThenBy(x => x.ApplicationId)
                .Select(x => (JsonNode)new JsonObject { ["tenantId"] = x.TenantId, ["applicationId"] = x.ApplicationId }).ToArray()),
        });
    }

    private static async Task<IResult> ListTenants(HttpContext http, IConfigurationStore store)
    {
        var p = http.GetPrincipal();
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var visible = p.Access.VisibleTenantIds().ToHashSet();
        var items = (await read.Reader.ListTenantsAsync(http.RequestAborted)).Where(t => p.IsAdministrator || (t.Active && visible.Contains(t.Id)));
        return Results.Json(new JsonObject
        {
            ["items"] = new JsonArray(items.Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["alias"] = t.Alias, ["displayName"] = t.DisplayName, ["active"] = t.Active }).ToArray()),
        });
    }

    private static async Task<IResult> ListApplications(HttpContext http, IConfigurationStore store)
    {
        var p = http.GetPrincipal();
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var visible = p.Access.VisibleApplicationIds().ToHashSet();
        // Only enrolled logical applications exist in the registry: UI, API-audience and consumer clients are never listed.
        var items = (await read.Reader.ListApplicationsAsync(http.RequestAborted)).Where(a => p.IsAdministrator || (a.Active && visible.Contains(a.Id)));
        return Results.Json(new JsonObject
        {
            ["items"] = new JsonArray(items.Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["name"] = a.KeycloakClientId, ["displayName"] = a.DisplayName, ["active"] = a.Active }).ToArray()),
        });
    }

    private static JsonNode? ConflictDetails(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new JsonArray();
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return new JsonArray(); }
    }

    private static async Task<IResult> SyncStatus(HttpContext http, IConfigurationStore store, IRegistrySyncLog log)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var tenants = await read.Reader.ListTenantsAsync(http.RequestAborted);
        var apps = await read.Reader.ListApplicationsAsync(http.RequestAborted);
        var accounts = await read.Reader.ListServiceAccountsAsync(http.RequestAborted);
        var last = await log.GetLastRunAsync(http.RequestAborted);
        return Results.Json(new JsonObject
        {
            ["source"] = "keycloak",
            ["lastRun"] = last is null ? null : new JsonObject
            {
                ["startedUtc"] = last.StartedUtc.ToString("O"), ["finishedUtc"] = last.FinishedUtc.ToString("O"), ["succeeded"] = last.Succeeded,
                ["tenants"] = last.Tenants, ["applications"] = last.Applications, ["serviceAccounts"] = last.ServiceAccounts,
                ["deactivated"] = last.Deactivated, ["errorCode"] = last.ErrorCode, ["conflicts"] = last.Conflicts,
                ["conflictDetails"] = ConflictDetails(last.ConflictDetails),
            },
            ["registry"] = new JsonObject
            {
                ["tenants"] = tenants.Count, ["applications"] = apps.Count, ["serviceAccounts"] = accounts.Count,
                ["inactiveTenants"] = tenants.Count(t => !t.Active), ["inactiveApplications"] = apps.Count(a => !a.Active),
                ["inactiveServiceAccounts"] = accounts.Count(a => !a.Active),
                ["manualTenants"] = tenants.Count(t => t.Source == RegistrySource.Manual), ["manualApplications"] = apps.Count(a => a.Source == RegistrySource.Manual),
                ["manualServiceAccounts"] = accounts.Count(a => a.Source == RegistrySource.Manual),
            },
        });
    }

    // ------------------------------------------------------------------ settings

    private const int MaxDefinitionIdFilter = 100;

    private static async Task<IResult> ListSettings(HttpContext http, IConfigurationStore store, Guid? tenantId, Guid? applicationId, Guid[]? definitionId,
        string? scope, string? search, int? limit, string? cursor)
    {
        var p = http.GetPrincipal();
        var filter = p.Access;
        ScopeKind? kind = null;
        if (scope is not null)
        {
            kind = Dto.ParseKind(scope);
            if (kind is null) return Problems.BadRequest("invalid_scope", "The scope filter is not valid.", "/scope");
        }
        if (!TryLimit(limit, out var take, out var limitError)) return limitError!;
        if (definitionId is { Length: > MaxDefinitionIdFilter })
            return Problems.BadRequest("invalid_parameter", $"At most {MaxDefinitionIdFilter} definitionId values are allowed.", "/definitionId");
        // A filter, not a lookup: it narrows the authorized set, so unknown, retired and hidden ids are simply absent.
        var only = definitionId is { Length: > 0 } ? definitionId : null;
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var r = read.Reader;
        if (p.IsAdministrator)
        {
            if (tenantId is { } t && await r.GetTenantAsync(t, http.RequestAborted) is null) return Problems.NotFound();
            if (applicationId is { } a && await r.GetApplicationAsync(a, http.RequestAborted) is null) return Problems.NotFound();
        }

        var defs = await r.ListVisibleDefinitionsAsync(filter, new DefinitionQuery(false, search, DecodeCursor(cursor), take + 1, only), http.RequestAborted);
        var page = defs.Take(take).ToList();
        var pageIds = page.Select(d => d.Id).ToList();
        // All visible values of the page's keys in this context: the scope filter narrows `scopes` only (below), because whether a value already
        // exists at a scope (creatableScopes) must not depend on it.
        var values = await r.ListVisibleValuesAsync(filter, pageIds, tenantId, applicationId, http.RequestAborted);
        // actions and creatableScopes offer only what a change set would accept: scopes of active tenants and applications.
        var registry = ActiveRegistry.Of(await r.ListTenantsAsync(http.RequestAborted), await r.ListApplicationsAsync(http.RequestAborted));

        var context = tenantId is { } ten && applicationId is { } app ? (Pair: new PairRef(app, ten), Has: true) : default;
        // effective (Q5 A) and fallback (ADR-0005) share one disclosure rule: a pair context whose effective value the caller may see.
        var seesPair = context.Has && filter.CanSeeEffective(context.Pair.ApplicationId, context.Pair.TenantId);
        Dictionary<Guid, EffectiveValue> effective = [], fallback = [];
        if (seesPair)
        {
            effective = (await r.GetVisibleEffectiveValuesAsync(context.Pair.ApplicationId, context.Pair.TenantId, filter, pageIds, http.RequestAborted)).ToDictionary(e => e.DefinitionId);
            fallback = (await r.GetVisibleFallbackValuesAsync(context.Pair.ApplicationId, context.Pair.TenantId, filter, pageIds, http.RequestAborted)).ToDictionary(e => e.DefinitionId);
        }

        var items = page.Select(d =>
        {
            var all = values.Where(v => v.DefinitionId == d.Id).ToList();
            var mine = all.Where(v => kind is null || v.Scope.Kind == kind);
            var o = Dto.Definition(d);
            o.Remove("retired"); o.Remove("version");
            o["definitionId"] = d.Id; o.Remove("id");
            o["effective"] = effective.TryGetValue(d.Id, out var e) ? SourcedValue(e) : null;
            // Omitted (not null) when the caller may not see the pair: null already means "no lower scope has a value".
            if (seesPair) o["fallback"] = fallback.TryGetValue(d.Id, out var f) ? SourcedValue(f) : null;
            o["scopes"] = new JsonArray(mine.Select(v => (JsonNode)new JsonObject
            {
                ["scope"] = Dto.Scope(v.Scope), ["value"] = v.Value?.DeepClone(), ["version"] = v.RowVersion,
                ["actions"] = ValueActions.CanChange(filter, d, v.Scope, registry) ? new JsonArray("update", "delete") : new JsonArray(),
            }).ToArray());
            o["creatableScopes"] = new JsonArray(CreatableScopes.For(filter, d, tenantId, applicationId, all.Select(v => v.Scope).ToList(), registry)
                .Select(c => (JsonNode)Dto.Scope(c)).ToArray());
            return (JsonNode)o;
        }).ToArray();

        var result = new JsonObject { ["items"] = new JsonArray(items), ["nextCursor"] = defs.Count > take ? Cursor(page[^1].Name) : null };
        // Totals only for administrators: a total for anyone else would let hidden keys be inferred from the count.
        if (p.IsAdministrator) result["total"] = await r.CountVisibleDefinitionsAsync(filter, new DefinitionQuery(false, search, Ids: only), http.RequestAborted);
        return Results.Json(result);
    }

    private static JsonObject SourcedValue(EffectiveValue v) => new() { ["value"] = v.Value?.DeepClone(), ["sourceScope"] = Dto.Kind(v.SourceScope) };

    // ------------------------------------------------------------------ change sets

    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromMinutes(10);

    private sealed record IdempotentResponse(string BodyHash, JsonNode Response);

    private static string? IdempotencyKey(HttpContext http) =>
        http.Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 and <= 200 } key ? key : null;

    /// <summary>
    /// Optional retry safety (per replica, in memory): a successful commit replays its response for the same principal and key. The key is bound to the
    /// request body: reusing it with a different body is a client error (422), never a replay of an unrelated response.
    /// </summary>
    private static IResult? TryReplay(HttpContext http, IMemoryCache cache, string bodyHash)
    {
        if (IdempotencyKey(http) is not { } key || !cache.TryGetValue(("idem", http.GetPrincipal().Sub, key), out IdempotentResponse? stored) || stored is null) return null;
        return stored.BodyHash == bodyHash
            ? Results.Json(stored.Response.DeepClone(), statusCode: StatusCodes.Status201Created)
            : Problems.Problem(422, "validation", "Validation failed.", errors: [new("", "idempotency_key_reuse", "This Idempotency-Key was already used with a different request body.")]);
    }

    private static void Remember(HttpContext http, IMemoryCache cache, string bodyHash, JsonNode body)
    {
        if (IdempotencyKey(http) is { } key)
            cache.Set(("idem", http.GetPrincipal().Sub, key), new IdempotentResponse(bodyHash, body.DeepClone()), IdempotencyTtl);
    }

    private static async Task<IResult> CreateChangeSet(HttpContext http, ChangeSetEngine engine, IMemoryCache cache)
    {
        var (body, error, bodyHash) = await BodyReader.ReadWithHashAsync(http);
        if (error is not null) return error;
        if (TryReplay(http, cache, bodyHash) is { } replay) return replay;
        if (body is not JsonObject root || root["operations"] is not JsonArray ops) return Problems.BadRequest("invalid_body", "An operations array is required.", "/operations");

        var requests = new List<OperationRequest>();
        for (var i = 0; i < ops.Count; i++)
        {
            var ptr = $"/operations/{i}";
            if (ops[i] is not JsonObject o) return Problems.BadRequest("invalid_operation", "An operation must be an object.", ptr);
            var op = Dto.Str(o, "op")?.ToLowerInvariant() switch { "create" => OperationKind.Create, "update" => OperationKind.Update, "delete" => OperationKind.Delete, _ => (OperationKind?)null };
            if (op is null) return Problems.BadRequest("invalid_operation", "op must be create, update or delete.", ptr + "/op");
            if (Dto.Guid(o, "definitionId") is not { } defId) return Problems.BadRequest("invalid_definition", "definitionId must be a uuid.", ptr + "/definitionId");
            if (Dto.ParseScope(o["scope"]) is not { } scope) return Problems.BadRequest("invalid_scope", "The scope is not valid.", ptr + "/scope");
            long? expected = null;
            if (o["expectedVersion"] is JsonNode ev)
            {
                if (ev is JsonValue jv && jv.TryGetValue<long>(out var l)) expected = l;
                else return Problems.BadRequest("invalid_version", "expectedVersion must be an integer or null.", ptr + "/expectedVersion");
            }
            requests.Add(new OperationRequest(op.Value, defId, scope, o["value"]?.DeepClone(), o.ContainsKey("value"), expected));
        }

        var principal = http.GetPrincipal();
        var result = await engine.ApplyAsync(principal, new ChangeSetRequest(Dto.Str(root, "note"), requests), http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);

        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "edit"));
        var cs = result.Value!;
        var response = new JsonObject
        {
            ["changeSetId"] = cs.Id, ["revision"] = cs.Revision,
            ["operations"] = new JsonArray(cs.Operations.Select(o => (JsonNode)new JsonObject
            {
                ["definitionId"] = o.DefinitionId, ["scope"] = Dto.Scope(o.Scope!.Value), ["op"] = o.Op.ToString().ToLowerInvariant(),
                ["version"] = o.Op == OperationKind.Delete ? null : cs.Revision,
            }).ToArray()),
        };
        Remember(http, cache, bodyHash, response);
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    // ------------------------------------------------------------------ history

    private static async Task<IResult> ListHistory(HttpContext http, IConfigurationStore store, RollbackService rollbacks, Guid? definitionId, string? scope,
        Guid? tenantId, Guid? applicationId, string? cursor, int? limit)
    {
        var p = http.GetPrincipal();
        ScopeKind? kind = null;
        if (scope is not null && (kind = Dto.ParseKind(scope)) is null) return Problems.BadRequest("invalid_scope", "The scope filter is not valid.", "/scope");
        long? before = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!long.TryParse(DecodeCursor(cursor), out var b)) return Problems.BadRequest("invalid_cursor", "The cursor is not valid.", "/cursor");
            before = b;
        }
        if (!TryLimit(limit, out var take, out var limitError)) return limitError!;

        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var views = await read.Reader.ListVisibleHistoryAsync(p.Access, new HistoryQuery(definitionId, kind, before, take + 1, tenantId, applicationId), http.RequestAborted);
        var page = views.Take(take).ToList();
        // Key names and current types of the visible operations only, read through the same visibility filter (ADR-0005). Retired keys keep their name
        // for administrators only: the filter hides a retired key, with its operations, from everyone else.
        var ids = page.SelectMany(v => v.Set.Operations).Select(o => o.DefinitionId).Distinct().ToList();
        var keys = (await read.Reader.ListVisibleDefinitionsAsync(p.Access, new DefinitionQuery(true, Limit: ids.Count, Ids: ids), http.RequestAborted))
            .ToDictionary(d => d.Id);

        var items = new List<JsonNode>();
        foreach (var v in page)
        {
            var (eligible, reason) = await EligibilityAsync(p, v, rollbacks, http.RequestAborted);
            var o = Dto.ChangeSet(v.Set);
            // A partially visible change set was made together with changes the caller may not see: its free-text note (which may describe the whole
            // set) and its actor (who also touched hidden keys) are withheld; only the visible operations and the timestamp are shown.
            if (!v.PartiallyVisible)
            {
                o["actor"] = v.Set.ActorDisplay.Length > 0 ? v.Set.ActorDisplay : v.Set.ActorSub;
                if (v.Set.Note is { } note) o["note"] = note;
            }
            if (v.Set.RollbackOfChangeSetId is { } rb) o["rollbackOfChangeSetId"] = rb;
            o["partiallyVisible"] = v.PartiallyVisible;
            o["operations"] = new JsonArray(v.Set.Operations.Select(op =>
            {
                var j = new JsonObject { ["target"] = op.Target.ToString().ToLowerInvariant(), ["definitionId"] = op.DefinitionId, ["op"] = op.Op.ToString().ToLowerInvariant() };
                if (keys.TryGetValue(op.DefinitionId, out var key))
                {
                    j["name"] = key.Name;
                    j["type"] = ModelJson.TypeName(key.ValueType);
                }
                if (op.Scope is { } s) j["scope"] = Dto.Scope(s);
                if (op.BeforeExists) j["before"] = op.Before?.DeepClone();
                if (op.AfterExists) j["after"] = op.After?.DeepClone();
                return (JsonNode)j;
            }).ToArray());
            o["rollbackEligible"] = eligible;
            o["ineligibleReason"] = reason;
            items.Add(o);
        }
        return Results.Json(new JsonObject
        {
            ["items"] = new JsonArray(items.ToArray()),
            ["nextCursor"] = views.Count > take ? Cursor(page[^1].Set.Revision.ToString()) : null,
        });
    }

    /// <summary>Q6 A: a partially visible change set is listed with its visible operations and is not eligible, with a generic reason.</summary>
    private static async Task<(bool, string?)> EligibilityAsync(Principal p, ChangeSetView v, RollbackService rollbacks, CancellationToken ct)
    {
        if (v.PartiallyVisible) return (false, "not_permitted");
        if (!v.Set.Operations.Any(o => o.Target == OperationTarget.Value)) return (false, "not_eligible");
        var plan = await rollbacks.CheckEligibilityAsync(p, new RollbackRequest(v.Set.Id, null, null, null), ct);   // cheap: no schema evaluation per item
        if (plan.Succeeded) return (true, null);
        return (false, plan.Failure == FailureKind.Forbidden ? "not_permitted" : "not_eligible");
    }

    // ------------------------------------------------------------------ rollbacks

    private static async Task<IResult> Rollback(HttpContext http, IConfigurationStore store, RollbackService rollbacks, IMemoryCache cache)
    {
        var (body, error) = await BodyReader.ReadAsync(http);
        if (error is not null) return error;
        if (body is not JsonObject root || root["source"] is not JsonObject source) return Problems.BadRequest("invalid_body", "A source is required.", "/source");
        var mode = Dto.Str(root, "mode")?.ToLowerInvariant();
        if (mode is not ("preview" or "commit")) return Problems.BadRequest("invalid_mode", "mode must be preview or commit.", "/mode");
        if (Dto.Guid(source, "changeSetId") is not { } csId) return Problems.BadRequest("invalid_source", "source.changeSetId must be a uuid.", "/source/changeSetId");
        Guid? defId = null;
        if (source.ContainsKey("definitionId") && (defId = Dto.Guid(source, "definitionId")) is null) return Problems.BadRequest("invalid_source", "source.definitionId must be a uuid.", "/source/definitionId");
        ScopeRef? scope = null;
        if (source.ContainsKey("scope") && (scope = Dto.ParseScope(source["scope"])) is null) return Problems.BadRequest("invalid_scope", "The scope is not valid.", "/source/scope");

        List<ExpectedVersion>? expected = null;
        if (root["expectedVersions"] is JsonArray arr)
        {
            expected = [];
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject e || Dto.Guid(e, "definitionId") is not { } d || Dto.ParseScope(e["scope"]) is not { } s)
                    return Problems.BadRequest("invalid_expected_version", "Each expected version needs definitionId and scope.", $"/expectedVersions/{i}");
                expected.Add(new ExpectedVersion(d, s, Dto.Long(e, "version")));
            }
        }

        var p = http.GetPrincipal();
        // Hidden and missing change sets are indistinguishable (404); a visible-but-partial set is handled by the domain (generic ineligible).
        await using (var read = await store.BeginReadAsync(http.RequestAborted))
        {
            var view = await read.Reader.GetVisibleChangeSetAsync(csId, p.Access, http.RequestAborted);
            if (view is null || (defId is { } wanted && view.Set.Operations.All(o => o.DefinitionId != wanted))) return Problems.NotFound();
        }

        var request = new RollbackRequest(csId, defId, scope, expected);
        if (mode == "preview")
        {
            var plan = await rollbacks.PreviewAsync(p, request, http.RequestAborted);
            if (!plan.Succeeded) return RollbackFailure(p, plan.Failure!.Value, plan.Errors);
            var pl = plan.Value!;
            return Results.Json(new JsonObject
            {
                ["mode"] = "preview", ["sourceChangeSetId"] = pl.SourceChangeSetId, ["rollbackMode"] = pl.Mode.ToString().ToLowerInvariant(), ["eligible"] = true,
                ["items"] = new JsonArray(pl.Items.Select(i => (JsonNode)new JsonObject
                {
                    ["definitionId"] = i.DefinitionId, ["name"] = i.Name, ["type"] = ModelJson.TypeName(i.Type),
                    ["scope"] = Dto.Scope(i.Scope), ["action"] = i.Action.ToString().ToLowerInvariant(),
                    ["current"] = new JsonObject { ["exists"] = i.CurrentExists, ["value"] = i.CurrentValue?.DeepClone(), ["version"] = i.CurrentVersion },
                    ["restored"] = new JsonObject { ["exists"] = i.RestoredExists, ["value"] = i.RestoredValue?.DeepClone() },
                }).ToArray()),
            });
        }

        var result = await rollbacks.CommitAsync(p, request, http.RequestAborted);
        if (!result.Succeeded) return RollbackFailure(p, result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "rollback"));
        var cs = result.Value!;
        return Results.Json(new JsonObject
        {
            ["mode"] = "commit", ["changeSetId"] = cs.Id, ["revision"] = cs.Revision, ["rollbackOfChangeSetId"] = csId,
            ["operations"] = new JsonArray(cs.Operations.Select(o => (JsonNode)new JsonObject
            {
                ["definitionId"] = o.DefinitionId, ["scope"] = Dto.Scope(o.Scope!.Value), ["op"] = o.Op.ToString().ToLowerInvariant(),
                ["version"] = o.Op == OperationKind.Delete ? null : cs.Revision,
            }).ToArray()),
        });
    }

    /// <summary>
    /// Q6 A: for non-administrators a forbidden member (some operation of the set is hidden or not editable) and any ineligibility look the same:
    /// 422 with one generic error, no indexes, counts, names or values.
    /// </summary>
    private static IResult RollbackFailure(Principal p, FailureKind kind, IReadOnlyList<OperationError> errors)
    {
        if (p.IsAdministrator) return Problems.From(kind, errors);
        return kind switch
        {
            // Invalid here is only a timed-out schema evaluation of a restored value: the same generic answer for non-administrators.
            FailureKind.Forbidden or FailureKind.Ineligible or FailureKind.Invalid => Problems.Problem(422, "ineligible", "The change set cannot be rolled back.",
                errors: [new("", "ineligible", "The change set cannot be rolled back.")]),
            _ => Problems.From(kind, errors),
        };
    }

    // ------------------------------------------------------------------ key definitions (administrators)

    private static async Task<IResult> ListDefinitions(HttpContext http, IConfigurationStore store, bool? includeRetired, string? search, int? limit, string? cursor)
    {
        if (!TryLimit(limit, out var take, out var limitError)) return limitError!;
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var defs = await read.Reader.ListVisibleDefinitionsAsync(VisibilityFilter.All, new DefinitionQuery(includeRetired ?? false, search, DecodeCursor(cursor), take + 1), http.RequestAborted);
        var page = defs.Take(take).ToList();
        return Results.Json(new JsonObject
        {
            ["items"] = new JsonArray(page.Select(d => (JsonNode)Dto.Definition(d)).ToArray()),
            ["nextCursor"] = defs.Count > take ? Cursor(page[^1].Name) : null,
        });
    }

    private static async Task<IResult> GetDefinition(HttpContext http, IConfigurationStore store, Guid id)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var d = await read.Reader.GetVisibleDefinitionAsync(id, VisibilityFilter.All, http.RequestAborted);
        if (d is null) return Problems.NotFound();
        http.Response.Headers.ETag = VersionTag(d.RowVersion);
        return Results.Json(Dto.Definition(d));
    }

    private static async Task<IResult> CreateDefinition(HttpContext http, DefinitionService service)
    {
        var (body, error) = await BodyReader.ReadAsync(http);
        if (error is not null) return error;
        var def = Dto.ParseDefinition(body, Guid.Empty, out var perr);
        if (def is null) return Problems.BadRequest(perr!.Code, perr.Message, perr.Pointer);
        var result = await service.CreateAsync(http.GetPrincipal(), def, http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "definition"));
        http.Response.Headers.ETag = VersionTag(result.Value!.RowVersion);
        http.Response.Headers.Location = $"/v1/admin/key-definitions/{result.Value.Id}";
        return Results.Json(Dto.Definition(result.Value), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateDefinition(HttpContext http, DefinitionService service, Guid id)
    {
        var version = ParseIfMatch(http, out var err);
        if (err is not null) return err;
        var (body, error) = await BodyReader.ReadAsync(http);
        if (error is not null) return error;
        var def = Dto.ParseDefinition(body, id, out var perr);
        if (def is null) return Problems.BadRequest(perr!.Code, perr.Message, perr.Pointer);
        var result = await service.UpdateAsync(http.GetPrincipal(), def, version!.Value, http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "definition"));
        http.Response.Headers.ETag = VersionTag(result.Value!.RowVersion);
        return Results.Json(Dto.Definition(result.Value));
    }

    private static async Task<IResult> RetireDefinition(HttpContext http, DefinitionService service, Guid id)
    {
        var version = ParseIfMatch(http, out var err);
        if (err is not null) return err;
        var result = await service.RetireAsync(http.GetPrincipal(), id, version!.Value, http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "definition"));
        http.Response.Headers.ETag = VersionTag(result.Value!.RowVersion);
        return Results.Json(Dto.Definition(result.Value));
    }

    // ------------------------------------------------------------------ shared grants (administrators)

    private static async Task<IResult> ListGrants(HttpContext http, IConfigurationStore store, Guid? definitionId)
    {
        await using var read = await store.BeginReadAsync(http.RequestAborted);
        var grants = await read.Reader.ListGrantsAsync(definitionId, http.RequestAborted);
        return Results.Json(new JsonObject { ["items"] = new JsonArray(grants.Select(g => (JsonNode)Dto.Grant(g)).ToArray()) });
    }

    private static async Task<IResult> CreateGrant(HttpContext http, SharedGrantService service)
    {
        var (body, error) = await BodyReader.ReadAsync(http);
        if (error is not null) return error;
        if (body is not JsonObject o) return Problems.BadRequest("invalid_body", "A JSON object is required.");
        if (Dto.Guid(o, "definitionId") is not { } defId) return Problems.BadRequest("invalid_definition", "definitionId must be a uuid.", "/definitionId");
        if (Dto.ParseScope(o["scope"]) is not { } scope) return Problems.BadRequest("invalid_scope", "The scope is not valid.", "/scope");
        if (o["role"] is not JsonObject role) return Problems.BadRequest("invalid_role", "A role is required.", "/role");
        var type = Dto.Str(role, "type")?.ToLowerInvariant() switch { "realm" => GrantRoleType.Realm, "client" => GrantRoleType.Client, _ => (GrantRoleType?)null };
        if (type is null) return Problems.BadRequest("invalid_role", "role.type must be realm or client.", "/role/type");

        var grant = new SharedGrant { Id = Guid.Empty, DefinitionId = defId, Scope = scope, RoleType = type.Value, RoleClientId = Dto.Str(role, "clientId"), RoleName = Dto.Str(role, "name") ?? "" };
        var result = await service.CreateAsync(http.GetPrincipal(), grant, http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "grant"));
        return Results.Json(Dto.Grant(result.Value!), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> DeleteGrant(HttpContext http, SharedGrantService service, Guid id)
    {
        var result = await service.DeleteAsync(http.GetPrincipal(), id, http.RequestAborted);
        if (!result.Succeeded) return Problems.From(result.Failure!.Value, result.Errors);
        ApiMetrics.Commits.Add(1, new KeyValuePair<string, object?>("kind", "grant"));
        return Results.NoContent();
    }
}
