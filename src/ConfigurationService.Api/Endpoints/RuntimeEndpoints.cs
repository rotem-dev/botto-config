using System.Text;
using System.Text.Json.Nodes;
using ConfigurationService.Api.Auth;
using ConfigurationService.Api.Http;
using ConfigurationService.Api.Observability;
using ConfigurationService.Api.Runtime;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Resolution;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ConfigurationService.Api.Endpoints;

/// <summary>Runtime routes: consumer principal only, scope derived from the service account, never from the request (ADR-0002, ADR-0003).</summary>
public static class RuntimeEndpoints
{
    public static void MapRuntime(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/runtime").RequireClass(RouteClass.Runtime);
        g.MapGet("/configuration", GetConfiguration);
        g.MapGet("/changes", StreamChanges);
    }

    internal static string ETagOf(Revision r) => $"W/\"{r.Epoch}.{r.Number}\"";

    private static bool Matches(string? header, string etag)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;
        var weak = (string s) => s.Trim().StartsWith("W/", StringComparison.Ordinal) ? s.Trim()[2..] : s.Trim();
        return header.Split(',').Any(c => c.Trim() == "*" || weak(c) == weak(etag));
    }

    private static async Task<IResult> GetConfiguration(HttpContext http, EffectiveConfigurationService effective, IRevisionSource source, IMemoryCache cache)
    {
        var pair = http.GetPrincipal().ConsumerPair!.Value;
        try
        {
            // Cheap read first: when the pair's snapshot at the current revision is cached, no content query is needed.
            var current = await source.GetCurrentRevisionAsync(http.RequestAborted);
            if (!cache.TryGetValue((pair, current), out Snapshot? snap) || snap is null)
            {
                snap = await effective.GetSnapshotAsync(pair.ApplicationId, pair.TenantId, http.RequestAborted);   // revision and values from one read scope
                cache.Set((pair, snap.Revision), snap, TimeSpan.FromSeconds(30));
            }

            var etag = ETagOf(snap.Revision);
            http.Response.Headers.ETag = etag;
            http.Response.Headers.CacheControl = "private, no-cache";
            if (Matches(http.Request.Headers.IfNoneMatch.ToString(), etag)) return Results.StatusCode(StatusCodes.Status304NotModified);

            return Results.Json(new JsonObject
            {
                ["revision"] = Dto.RevisionJson(snap.Revision),
                ["values"] = new JsonArray(snap.Values.Select(v => (JsonNode)new JsonObject
                {
                    ["key"] = v.Name, ["type"] = ModelJson.TypeName(v.ValueType), ["value"] = v.Value?.DeepClone(),
                }).ToArray()),
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ApiMetrics.RefreshFailures.Add(1, new KeyValuePair<string, object?>("stage", "snapshot"));
            throw;
        }
    }

    private static string Frame(string? id, string @event, string data) => $"id: {id}\nevent: {@event}\ndata: {data}\n\n";

    private static async Task StreamChanges(HttpContext http, SseHub hub, IRevisionSource source, PrincipalFactory factory, TokenRecheck recheck,
        IOptions<NotificationOptions> options, IHostApplicationLifetime lifetime, IClock clock)
    {
        var principal = http.GetPrincipal();
        var pair = principal.ConsumerPair!.Value;
        var opt = options.Value;
        using var sub = hub.Subscribe(pair);   // subscribe BEFORE reading the revision so no change slips between the two
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        var ct = stopping.Token;

        http.Response.StatusCode = 200;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";   // proxies must not buffer the stream
        await http.Response.StartAsync(ct);
        ApiMetrics.SseConnections.Add(1);

        async Task Send(string text) { await http.Response.WriteAsync(text, Encoding.UTF8, ct); await http.Response.Body.FlushAsync(ct); }
        async Task SendRevision(Revision r) => await Send(Frame(Dto.Revision(r), "revision", Dto.RevisionJson(r).ToJsonString()));

        try
        {
            // hello: the current revision on connect, so a client that missed events during a gap needs no replay log.
            var hello = await source.GetCurrentRevisionAsync(ct);
            sub.HelloRevision = hello;
            await SendRevision(hello);

            var expiry = http.TokenExpiry();
            var nextRecheck = clock.UtcNow.AddSeconds(opt.RegistryRecheckSeconds);
            while (!ct.IsCancellationRequested)
            {
                var now = clock.UtcNow;
                if (expiry is { } exp && DateTimeOffset.UtcNow >= exp) break;   // token expired: the client reconnects with a fresh one
                var wait = TimeSpan.FromSeconds(opt.HeartbeatSeconds);
                var untilRecheck = nextRecheck - now;
                if (untilRecheck < wait) wait = untilRecheck > TimeSpan.Zero ? untilRecheck : TimeSpan.Zero;
                if (expiry is { } e2 && e2 - DateTimeOffset.UtcNow < wait) wait = e2 - DateTimeOffset.UtcNow > TimeSpan.Zero ? e2 - DateTimeOffset.UtcNow : TimeSpan.Zero;

                bool? got = null;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(wait);
                    try { got = await sub.Channel.Reader.WaitToReadAsync(timeout.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }

                if (got == true)
                {
                    Revision? latest = null;
                    while (sub.Channel.Reader.TryRead(out var r)) latest = r;
                    if (sub.TakeRecheck())
                    {
                        // A registry change was committed: re-check this stream's service account now (deactivation, rebinding) instead of waiting for the interval.
                        if (!await recheck.StillConsumerOfAsync(http, pair, ct)) break;
                        nextRecheck = clock.UtcNow.AddSeconds(opt.RegistryRecheckSeconds);
                    }
                    if (latest is { } rev) await SendRevision(rev);
                }
                else if (got == false) break;
                else if (clock.UtcNow >= nextRecheck)
                {
                    // Registry deactivation closes open streams within the recheck interval (ADR-0002 Q12).
                    if (!await recheck.StillConsumerOfAsync(http, pair, ct)) break;
                    nextRecheck = clock.UtcNow.AddSeconds(opt.RegistryRecheckSeconds);
                }
                else await Send(": heartbeat\n\n");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { ApiMetrics.SseConnections.Add(-1); }
    }
}

/// <summary>Re-evaluates the token of an open stream against the registry (never trusts the earlier decision).</summary>
public sealed class TokenRecheck(PrincipalFactory factory, AuthOptions options)
{
    public async Task<bool> StillConsumerOfAsync(HttpContext http, PairRef pair, CancellationToken ct)
    {
        if (http.Items["cs.token.payload"] is not string payload) return false;
        var result = await factory.BuildAsync(TokenParser.Parse(payload, options), ct);
        return result.Principal is { Kind: PrincipalKind.Consumer, ConsumerPair: { } p } && p == pair;
    }
}
