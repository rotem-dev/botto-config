using ConfigurationService.Api.Http;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Changes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ConfigurationService.Api.Auth;

/// <summary>Where the validated token payload is kept for the policy component (never logged).</summary>
internal static class ItemKeys
{
    public const string Payload = "cs.token.payload";
    public const string Principal = "cs.principal";
    public const string Denial = "cs.denial";
}

/// <summary>JWT validation per ADR-0002: issuer, signature (JWKS), exp/nbf (skew at most 60 s), audience, algorithm allow-list.</summary>
internal sealed class JwtBearerSetup(IOptions<AuthOptions> options) : IConfigureNamedOptions<JwtBearerOptions>
{
    public void Configure(JwtBearerOptions o) => Configure(JwtBearerDefaults.AuthenticationScheme, o);

    public void Configure(string? name, JwtBearerOptions o)
    {
        if (name != JwtBearerDefaults.AuthenticationScheme) return;
        var a = options.Value;
        o.MapInboundClaims = false;
        o.SaveToken = false;
        o.RequireHttpsMetadata = a.RequireHttpsMetadata;
        o.MetadataAddress = a.MetadataAddress ?? a.EffectiveIssuer.TrimEnd('/') + "/.well-known/openid-configuration";
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = a.EffectiveIssuer,
            ValidateAudience = true, ValidAudience = a.Audience,
            ValidateLifetime = true, RequireExpirationTime = true,
            ValidateIssuerSigningKey = true, RequireSignedTokens = true,
            ClockSkew = TimeSpan.FromSeconds(Math.Clamp(a.ClockSkewSeconds, 0, 60)),
            ValidAlgorithms = a.AllowedAlgorithms,
        };
        o.Events = new JwtBearerEvents
        {
            OnTokenValidated = ctx =>
            {
                if (ctx.SecurityToken is JsonWebToken jwt)
                    ctx.HttpContext.Items[ItemKeys.Payload] = Base64UrlEncoder.Decode(jwt.EncodedPayload);
                else ctx.Fail("unsupported_token");
                return Task.CompletedTask;
            },
            OnChallenge = async ctx =>
            {
                ctx.HandleResponse();
                ApiMetrics.AuthzFailures.Add(1, new KeyValuePair<string, object?>("reason", "unauthenticated"));
                await Problems.Unauthorized().ExecuteAsync(ctx.HttpContext);
            },
        };
    }
}

/// <summary>Builds the principal once per request from the validated token and the registry.</summary>
public sealed class PrincipalAccessor(PrincipalFactory factory, AuthOptions options)
{
    public async Task<AuthResult> ResolveAsync(HttpContext http)
    {
        if (http.Items[ItemKeys.Principal] is AuthResult cached) return cached;
        var result = http.Items[ItemKeys.Payload] is string payload
            ? await factory.BuildAsync(TokenParser.Parse(payload, options), http.RequestAborted)
            : AuthResult.Deny("no_token");
        http.Items[ItemKeys.Principal] = result;
        return result;
    }
}

public enum RouteClass { Runtime, Admin, AdminOnly }

internal sealed record RouteClassMetadata(RouteClass Class);

public static class RouteClassExtensions
{
    /// <summary>
    /// Deny by default: every protected route declares its class, authentication is required, and the principal must hold a permission for
    /// that class (403 otherwise, before any handler or validation runs). Routes without a class are denied by <see cref="RequireExplicitPolicyMiddleware"/>.
    /// </summary>
    public static TBuilder RequireClass<TBuilder>(this TBuilder builder, RouteClass routeClass) where TBuilder : IEndpointConventionBuilder
    {
        builder.RequireAuthorization();
        builder.WithMetadata(new RouteClassMetadata(routeClass));
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var result = await http.RequestServices.GetRequiredService<PrincipalAccessor>().ResolveAsync(http);
            var allowed = result.Principal is { } p && routeClass switch
            {
                RouteClass.Runtime => p.Kind == Domain.Access.PrincipalKind.Consumer,
                RouteClass.Admin => p.Kind is Domain.Access.PrincipalKind.Administrator or Domain.Access.PrincipalKind.Editor,
                RouteClass.AdminOnly => p.Kind == Domain.Access.PrincipalKind.Administrator,
                _ => false,
            };
            if (!allowed)
            {
                ApiMetrics.AuthzFailures.Add(1, new KeyValuePair<string, object?>("reason", result.Denial ?? "no_permission"));
                return Problems.Forbidden();
            }
            return await next(ctx);
        });
        return builder;
    }

    public static Principal GetPrincipal(this HttpContext http) =>
        (http.Items[ItemKeys.Principal] as AuthResult)?.Principal ?? throw new InvalidOperationException("Principal was not resolved.");

    public static DateTimeOffset? TokenExpiry(this HttpContext http) =>
        http.Items[ItemKeys.Payload] is string p ? TokenParser.Parse(p, http.RequestServices.GetRequiredService<AuthOptions>()).Expires : null;
}

/// <summary>Any endpoint that matched without declaring a route class (and is not explicitly public) is denied: paths with no policy rule resolve to deny.</summary>
public sealed class RequireExplicitPolicyMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var endpoint = ctx.GetEndpoint();
        if (endpoint is not null && endpoint.Metadata.GetMetadata<RouteClassMetadata>() is null
            && endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
        {
            ApiMetrics.AuthzFailures.Add(1, new KeyValuePair<string, object?>("reason", "no_policy"));
            await Problems.Forbidden().ExecuteAsync(ctx);
            return;
        }
        await next(ctx);
    }
}
