using System.Text.Json;
using System.Text.Json.Nodes;
using ConfigurationService.Domain.Changes;

namespace ConfigurationService.Api.Http;

/// <summary>
/// RFC 9457 problem details plus <c>errors[]</c> (openapi-outline). Bodies describe only the caller's own input and visible constraints:
/// never hidden key names, other tenants, other values, stack traces or tokens.
/// </summary>
public static class Problems
{
    public const string ContentType = "application/problem+json";
    private const string TypeBase = "https://configuration.example/problems/";

    public static IResult Problem(int status, string type, string title, string? detail = null, IEnumerable<ProblemError>? errors = null, IDictionary<string, string>? headers = null)
    {
        var body = new JsonObject { ["type"] = TypeBase + type, ["title"] = title, ["status"] = status };
        if (detail is not null) body["detail"] = detail;
        if (errors is not null)
            body["errors"] = new JsonArray(errors.Select(e =>
            {
                var o = new JsonObject { ["pointer"] = e.Pointer, ["code"] = e.Code, ["message"] = e.Message };
                if (e.Index is { } i) o["index"] = i;
                if (e.CurrentVersion is { } v) o["currentVersion"] = v;
                return (JsonNode)o;
            }).ToArray());
        return new ProblemResult(status, body, headers);
    }

    public static IResult Unauthorized() => Problem(401, "unauthorized", "Authentication is required or the token is not valid.",
        headers: new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" });

    public static IResult Forbidden() => Problem(403, "forbidden", "The operation is not permitted.");
    public static IResult NotFound() => Problem(404, "not-found", "The resource was not found.");
    public static IResult BadRequest(string code, string message, string pointer = "") => Problem(400, "bad-request", "The request is malformed.", errors: [new(pointer, code, message)]);
    public static IResult PreconditionRequired(string message) => Problem(428, "precondition-required", "A precondition header is required.", message);
    public static IResult LimitExceeded(string message, string pointer = "") => Problem(422, "validation", "Validation failed.", errors: [new(pointer, "limit_exceeded", message)]);

    /// <summary>Maps a domain failure. Forbidden carries operation indexes only; the same answer for "forbidden" and "unknown to a non-admin".</summary>
    public static IResult From(FailureKind kind, IReadOnlyList<OperationError> errors, bool generic = false)
    {
        if (generic) errors = errors.Select(e => new OperationError(null, e.Code, "The operation is not permitted.")).Take(1).ToList();
        var list = errors.Select(e => new ProblemError(e.Pointer, e.Code, e.Message, e.Index, e.CurrentVersion)).ToList();
        return kind switch
        {
            FailureKind.Forbidden => Problem(403, "forbidden", "The operation is not permitted.",
                errors: errors.Select(e => new ProblemError(e.Index is { } i ? $"/operations/{i}" : "", "forbidden", "This operation is not permitted.", e.Index)).ToList()),
            FailureKind.BadRequest => Problem(400, "bad-request", "The request is malformed.", errors: list),
            FailureKind.Conflict => Problem(409, "conflict", "The state changed since it was read.", errors: list),
            FailureKind.Invalid => Problem(422, "validation", "Validation failed.", errors: list),
            FailureKind.Ineligible => Problem(422, "ineligible", "The change set cannot be rolled back.", errors: list.Take(1)),
            FailureKind.NotFound => NotFound(),
            _ => Problem(500, "internal", "The request could not be processed."),
        };
    }
}

public sealed record ProblemError(string Pointer, string Code, string Message, int? Index = null, long? CurrentVersion = null);

internal sealed class ProblemResult(int status, JsonObject body, IDictionary<string, string>? headers) : IResult
{
    public async Task ExecuteAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = Problems.ContentType;
        if (headers is not null) foreach (var (k, v) in headers) ctx.Response.Headers[k] = v;
        await ctx.Response.WriteAsync(body.ToJsonString(), ctx.RequestAborted);
    }
}
