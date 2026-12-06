using ConfigurationService.Api.Auth;
using ConfigurationService.Api.Endpoints;
using ConfigurationService.Api.Http;
using ConfigurationService.Api.Observability;
using ConfigurationService.Api.Runtime;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Domain.Resolution;
using ConfigurationService.Domain.Validation;
using ConfigurationService.Persistence.PostgreSql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ConfigurationService.Api;

public static class ServiceRegistration
{
    /// <summary>Everything is resolved lazily from <see cref="IConfiguration"/> so hosts (and tests) can override settings before the first request.</summary>
    public static IServiceCollection AddConfigurationService(this IServiceCollection s)
    {
        s.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.Section)
            .Validate(a => !string.IsNullOrWhiteSpace(a.EffectiveIssuer) && !string.IsNullOrWhiteSpace(a.Audience), "Authentication:Authority (or Issuer) and Audience are required.")
            .ValidateOnStart();
        s.AddOptions<AuthorizationOptions>().BindConfiguration(AuthorizationOptions.Section);
        s.AddOptions<NotificationOptions>().BindConfiguration(NotificationOptions.Section);
        s.AddOptions<ServiceOptions>().BindConfiguration(ServiceOptions.Section);
        s.AddSingleton(sp => sp.GetRequiredService<IOptions<AuthOptions>>().Value);
        s.AddSingleton(sp => sp.GetRequiredService<IOptions<AuthorizationOptions>>().Value);

        // Persistence: one data source per process (API role), behind the domain ports.
        s.AddSingleton(sp => NpgsqlDataSource.Create(sp.GetRequiredService<IConfiguration>().GetConnectionString("Configuration")
            ?? throw new InvalidOperationException("ConnectionStrings:Configuration is required.")));
        s.AddSingleton<PostgreSqlStore>();
        s.AddSingleton<IConfigurationStore>(sp => sp.GetRequiredService<PostgreSqlStore>());
        s.AddSingleton<IRegistrySyncLog>(sp => sp.GetRequiredService<PostgreSqlStore>());

        // Domain services.
        s.AddSingleton<IClock, SystemClock>();
        s.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection("Limits").Get<ConfigurationLimits>() ?? new ConfigurationLimits());
        s.AddSingleton<IJsonSchemaEvaluator>(sp => new JsonSchemaNetEvaluator(sp.GetRequiredService<ConfigurationLimits>()));
        s.AddSingleton<IRegexGuardApplier, RegexGuardApplier>();
        s.AddSingleton(sp => new RegexGuardStatus { Required = sp.GetRequiredService<ConfigurationLimits>().RequireEffectiveRegexGuard });
        s.AddHostedService<RegexGuardStartup>();
        s.AddSingleton(sp => new ValueValidator(sp.GetRequiredService<IJsonSchemaEvaluator>(), sp.GetRequiredService<ConfigurationLimits>()));
        s.AddSingleton(sp => new DefinitionValidator(sp.GetRequiredService<IJsonSchemaEvaluator>(), sp.GetRequiredService<ConfigurationLimits>()));
        s.AddSingleton<IAccessPolicy, PrincipalAccessPolicy>();
        s.AddSingleton(sp => new ChangeSetEngine(sp.GetRequiredService<IConfigurationStore>(), sp.GetRequiredService<ValueValidator>(),
            sp.GetRequiredService<IAccessPolicy>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<ConfigurationLimits>()));
        s.AddSingleton<RollbackService>();
        s.AddSingleton<DefinitionService>();
        s.AddSingleton<SharedGrantService>();
        s.AddSingleton<RegistryAdminService>();
        s.AddSingleton<EffectiveConfigurationService>();
        s.AddMemoryCache();

        // ADR-0003: revision polling over the repository + SSE, behind technology-neutral abstractions.
        s.AddSingleton<IRevisionSource, PollingRevisionSource>();
        s.AddSingleton<IChangeFeed, StoreChangeFeed>();
        s.AddSingleton<IChangeNotifier, IntervalChangeNotifier>();
        s.AddSingleton<SseHub>();
        s.AddSingleton<DispatcherHealth>();
        s.AddHostedService<ChangeDispatcher>();
        s.AddSingleton<TokenRecheck>();

        // Authentication and the single policy component.
        s.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        s.ConfigureOptions<JwtBearerSetup>();
        s.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        s.AddSingleton<PrincipalFactory>();
        s.AddSingleton<PrincipalAccessor>();

        // Binding failures must always reach the exception handler above (default: only in Development) so they become problem+json in every environment.
        s.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        s.AddSingleton<MetricsExporter>();
        return s;
    }

    public static WebApplication UseConfigurationService(this WebApplication app)
    {
        _ = app.Services.GetRequiredService<MetricsExporter>();   // start listening before the first measurement
        app.UseAdminResponseHeaders();   // first, so every later answer (also 401, 403, 404, exception problems) carries them
        // Operations port (N5): when configured, that listener serves only the operations routes; everything else (every /v1 route, before
        // authentication, so also no 401 oracle) is 404 there. The main listener never serves the operations routes (see MapOperations).
        app.Use(async (ctx, next) =>
        {
            var port = ctx.RequestServices.GetRequiredService<IOptions<ServiceOptions>>().Value.OperationsPort;
            if (port is { } p && ctx.Connection.LocalPort == p && !OperationsPaths.Contains(ctx.Request.Path.Value ?? ""))
            {
                await Problems.NotFound().ExecuteAsync(ctx);
                return;
            }
            await next(ctx);
        });
        app.UseExceptionHandler(b => b.Run(WriteExceptionProblemAsync));
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<RequireExplicitPolicyMiddleware>();

        app.MapRuntime();
        app.MapAdmin();
        app.MapOperations();
        return app;
    }

    /// <summary>
    /// ADR-0005: every /v1/admin/* answer, success and error alike, carries Cache-Control: no-store and X-Content-Type-Options: nosniff
    /// (admin responses carry configuration values). Set when the response starts, because the exception handler clears the headers and writes
    /// its own cache headers; callbacks registered first run last, so these values win.
    /// </summary>
    private static void UseAdminResponseHeaders(this IApplicationBuilder app) => app.Use((ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/v1/admin"))
            ctx.Response.OnStarting(static state =>
            {
                var headers = ((HttpContext)state).Response.Headers;
                headers.CacheControl = "no-store";
                headers.XContentTypeOptions = "nosniff";
                return Task.CompletedTask;
            }, ctx);
        return next(ctx);
    });

    /// <summary>
    /// Health and metrics (outside /v1). With <c>Service:OperationsPort</c> set they are served only on that listener port (internal); otherwise they
    /// share the main listener and must be restricted at the network layer.
    /// </summary>
    private static readonly HashSet<string> OperationsPaths = new(["/health/live", "/healthz", "/health/ready", "/readyz", "/metrics"], StringComparer.OrdinalIgnoreCase);

    private static void MapOperations(this IEndpointRouteBuilder root)
    {
        var app = root.MapGroup("").AddEndpointFilter(async (ctx, next) =>
        {
            var port = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<ServiceOptions>>().Value.OperationsPort;
            return port is { } p && ctx.HttpContext.Connection.LocalPort != p ? Results.NotFound() : await next(ctx);
        });
        IResult Live() => Results.Text("ok");
        IResult NotReady(string reason, string text)
        {
            ApiMetrics.ReadinessFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));
            return Results.Text(text, statusCode: 503);
        }
        async Task<IResult> Ready(IConfigurationStore store, DispatcherHealth health, IOptions<NotificationOptions> n, IClock clock,
            RegexGuardStatus regexGuard, IJsonSchemaEvaluator evaluator, ConfigurationLimits limits, CancellationToken ct)
        {
            try
            {
                await using var scope = await store.BeginReadAsync(ct);
                await scope.GetRevisionAsync(ct);
            }
            catch (Exception) { return NotReady("repository", "repository unavailable"); }
            var last = health.LastPollUtc;
            if (last is null || (clock.UtcNow - last.Value).TotalSeconds > n.Value.ReadinessMaxPollAgeSeconds)
                return NotReady("dispatcher", "dispatcher not polling");
            if (!regexGuard.Healthy) return NotReady("regex_guard", "regex timeout guard not in effect");
            // Evaluations cannot be cancelled: when every slot is held by one that overran its limit by the grace period, this replica cannot validate.
            if (limits.FailReadinessOnStuckSlots && evaluator is ISchemaEvaluationMonitor monitor && monitor.GetSlotStatus().Exhausted)
                return NotReady("schema_slots_stuck", "schema evaluation slots exhausted");
            return Results.Text("ready");
        }
        foreach (var path in new[] { "/health/live", "/healthz" }) app.MapGet(path, Live).AllowAnonymous();
        foreach (var path in new[] { "/health/ready", "/readyz" }) app.MapGet(path, Ready).AllowAnonymous();
        app.MapGet("/metrics", (MetricsExporter m) => Results.Text(m.Render(), "text/plain; version=0.0.4")).AllowAnonymous();
    }

    /// <summary>Last-resort exception handler: problem+json for unbindable parameters (400), preserved 4xx of the HTTP layer (413/408) and 503/500 otherwise.</summary>
    public static async Task WriteExceptionProblemAsync(HttpContext ctx)
    {
        if (ctx.Response.HasStarted) return;   // nothing can be rewritten once the response began
        var error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
        // A query/route/header parameter that cannot be bound (not a GUID, not a number, "" for an optional GUID, the text "null") is the caller's
        // mistake: 400 problem+json with code invalid_parameter, never a 500. The message is not echoed (it can carry the raw value).
        if (error is BadHttpRequestException bad)
        {
            if (bad.StatusCode != StatusCodes.Status400BadRequest)
            {
                // 413 (body too large), 408 (request timeout) and the like keep their status.
                await Problems.Problem(bad.StatusCode, bad.StatusCode == 413 ? "payload-too-large" : "bad-request", "The request could not be read.").ExecuteAsync(ctx);
                return;
            }
            await Problems.BadRequest("invalid_parameter", "A query, route or header parameter is malformed (for example a value that is not a valid GUID or number, or an empty value).").ExecuteAsync(ctx);
            return;
        }
        // Only the exception type is logged: messages can carry provider details; never values or tokens.
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Errors").LogError("Unhandled {ErrorType}", error?.GetType().Name);
        var unavailable = error is NpgsqlException or TimeoutException;
        await (unavailable
            ? Problems.Problem(503, "unavailable", "A dependency is unavailable.", headers: new Dictionary<string, string> { ["Retry-After"] = "5" })
            : Problems.Problem(500, "internal", "The request could not be processed.")).ExecuteAsync(ctx);
    }
}
