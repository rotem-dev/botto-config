using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Api.Auth;

public sealed record AuthResult(Principal? Principal, string? Denial)
{
    public bool Allowed => Principal is not null;
    public static AuthResult Deny(string reason) => new(null, reason);
}

/// <summary>
/// The single policy component (ADR-0002): turns a parsed, already signature-validated token plus the registry into an immutable
/// <see cref="Principal"/>. Endpoints never read raw claims.
/// </summary>
public sealed class PrincipalFactory(IConfigurationStore store, AuthOptions options, AuthorizationOptions authorization)
{
    public async Task<AuthResult> BuildAsync(ParsedToken token, CancellationToken ct = default)
    {
        if (token.Denial is not null) return AuthResult.Deny(token.Denial);
        if (!token.HasRequiredScope) return AuthResult.Deny("missing_scope");

        await using var scope = await store.BeginReadAsync(ct);
        var reader = scope.Reader;

        // 1. Consumer: client identity matches a registered service account. Never combined with a human session.
        if (token.ClientId is { } clientId && await reader.GetServiceAccountByClientAsync(clientId, ct) is { } account)
        {
            if (token.HumanSession) return AuthResult.Deny("ambiguous_subject");
            if (!account.Active) return AuthResult.Deny("inactive_service_account");
            var tenant = await reader.GetTenantAsync(account.TenantId, ct);
            var app = await reader.GetApplicationAsync(account.ApplicationId, ct);
            if (tenant is not { Active: true } || app is not { Active: true }) return AuthResult.Deny("inactive_pair");
            return new AuthResult(new Principal(token.Subject, token.Display)
            {
                Kind = PrincipalKind.Consumer, ConsumerPair = new PairRef(app.Id, tenant.Id),
            }, null);
        }

        // 2. Platform administrator: the dedicated role in the trusted top-level location only. Everything else is irrelevant.
        if (token.TopLevelRoles.Contains(options.AdminRoleRef()))
            return new AuthResult(new Principal(token.Subject, token.Display) { Kind = PrincipalKind.Administrator, Access = VisibilityFilter.All }, null);

        // 3. Pair editor: per organization, resolved by stable id; roles nested inside that same entry only (switch, off by default).
        var pairs = new List<PairRef>();
        if (authorization.OrganizationClaimsEnabled && token.Organizations.Count > 0)
        {
            var apps = (await reader.ListApplicationsAsync(ct)).Where(a => a.Active).ToList();
            var accounts = (await reader.ListServiceAccountsAsync(ct)).Where(a => a.Active).ToList();
            foreach (var org in token.Organizations)
            {
                var tenant = await reader.GetTenantByOrgIdAsync(org.Id, ct);
                if (tenant is not { Active: true } || !string.Equals(tenant.Alias, org.Alias, StringComparison.Ordinal)) continue;
                foreach (var app in apps)
                {
                    if (!org.ClientRoles.TryGetValue(app.KeycloakClientId, out var roles) || !roles.Contains(options.PairEditorRole)) continue;
                    if (accounts.Any(a => a.ApplicationId == app.Id && a.TenantId == tenant.Id)) pairs.Add(new PairRef(app.Id, tenant.Id));
                }
            }
        }

        // 4. Shared editor: role references from the top-level location matched against shared grants (independent of pair assignment).
        var grants = new List<ScopeGrant>();
        if (token.TopLevelRoles.Count > 0)
            foreach (var g in await reader.ListGrantsAsync(null, ct))
                if (token.TopLevelRoles.Contains(new RoleRef(g.RoleType, g.RoleType == GrantRoleType.Client ? g.RoleClientId : null, g.RoleName)))
                    grants.Add(new ScopeGrant(g.DefinitionId, g.Scope));

        if (pairs.Count == 0 && grants.Count == 0) return new AuthResult(new Principal(token.Subject, token.Display), null);
        return new AuthResult(new Principal(token.Subject, token.Display)
        {
            Kind = PrincipalKind.Editor,
            Access = new VisibilityFilter { Pairs = pairs.Distinct().ToList(), Grants = grants.Distinct().ToList() },
        }, null);
    }
}
