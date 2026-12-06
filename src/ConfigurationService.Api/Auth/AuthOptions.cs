using ConfigurationService.Domain.Model;

namespace ConfigurationService.Api.Auth;

/// <summary>A role reference: realm role, or client role of <see cref="ClientId"/> (ADR-0002 Q11: names are configuration, defaults below).</summary>
public sealed class RoleOption
{
    public string Type { get; set; } = "client";
    /// <summary>For client roles; null means "the API audience client".</summary>
    public string? ClientId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
/// Token validation and claim names. Everything that Q11 leaves open (role names, scope name, claim locations) is configuration with the
/// ADR defaults, so the owner can confirm against real Keycloak tokens without a code change.
/// </summary>
public sealed class AuthOptions
{
    public const string Section = "Authentication";

    /// <summary>Realm URL (deploy config key). Used as the issuer and as the base of the OIDC metadata unless overridden.</summary>
    public string Authority { get; set; } = "";
    /// <summary>Must equal the token issuer (the realm URL differs per environment, which also rejects wrong-environment tokens). Defaults to <see cref="Authority"/>.</summary>
    public string Issuer { get; set; } = "";
    public string EffectiveIssuer => string.IsNullOrWhiteSpace(Issuer) ? Authority : Issuer;
    public string Audience { get; set; } = "";
    /// <summary>OIDC metadata (JWKS source). Defaults to {Issuer}/.well-known/openid-configuration.</summary>
    public string? MetadataAddress { get; set; }
    public bool RequireHttpsMetadata { get; set; } = true;
    public string[] AllowedAlgorithms { get; set; } = ["RS256", "ES256"];
    /// <summary>Clock skew for exp/nbf; capped at 60 seconds.</summary>
    public int ClockSkewSeconds { get; set; } = 60;

    public string ScopeClaim { get; set; } = "scope";
    public string RequiredScope { get; set; } = "configuration-api";

    public string SubjectClaim { get; set; } = "sub";
    public string DisplayNameClaim { get; set; } = "preferred_username";
    public string[] ClientIdClaims { get; set; } = ["azp", "client_id"];
    /// <summary>A token carrying any of these claims belongs to a human session and can never be a consumer principal.</summary>
    public string[] HumanIndicatorClaims { get; set; } = ["sid"];
    public string OrganizationClaim { get; set; } = "organization";
    public string ResourceAccessClaim { get; set; } = "resource_access";
    public string RealmAccessClaim { get; set; } = "realm_access";

    /// <summary>Platform administrator: client role on the API audience client by default (ADR-0002 Q11 recommended default).</summary>
    public RoleOption PlatformAdminRole { get; set; } = new() { Type = "client", ClientId = null, Name = "platform-admin" };
    /// <summary>Role name (client role of the application client, nested in the organization entry) that makes a pair editor.</summary>
    public string PairEditorRole { get; set; } = "configuration-editor";


    public RoleRef AdminRoleRef() => new(PlatformAdminRole.Type.Equals("realm", StringComparison.OrdinalIgnoreCase) ? GrantRoleType.Realm : GrantRoleType.Client,
        PlatformAdminRole.Type.Equals("realm", StringComparison.OrdinalIgnoreCase) ? null : PlatformAdminRole.ClientId ?? Audience, PlatformAdminRole.Name);
}

/// <summary>An unambiguous Keycloak role reference (type, client id, name).</summary>
public readonly record struct RoleRef(GrantRoleType Type, string? ClientId, string Name);

public sealed class AuthorizationOptions
{
    public const string Section = "Authorization";
    /// <summary>
    /// Organization-derived authorization (pair editors). OFF by default in every environment until acceptance check 6 evidence is attached
    /// (docs/04-keycloak-setup.md). Platform administrator, shared-grant and consumer paths do not depend on it.
    /// </summary>
    public bool OrganizationClaimsEnabled { get; set; }
}

public sealed class ServiceOptions
{
    public const string Section = "Service";
    /// <summary>Environment label shown by /v1/admin/me (dev, test, prod).</summary>
    public string EnvironmentName { get; set; } = "dev";
    /// <summary>
    /// When set, /health/* (and the /healthz, /readyz aliases) and /metrics answer only on connections that reached this local port and are 404 on every
    /// other listener. Kestrel must also listen on it (for example <c>ASPNETCORE_HTTP_PORTS=8080;9090</c>); expose it to the cluster only, never through
    /// the ingress. Unset (default): they stay on the main listener as before.
    /// </summary>
    public int? OperationsPort { get; set; }
}
