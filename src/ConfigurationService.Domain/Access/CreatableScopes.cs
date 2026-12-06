using ConfigurationService.Domain.Model;

namespace ConfigurationService.Domain.Access;

/// <summary>
/// The tenants and applications a change set accepts now: the active ones. ChangeSetEngine refuses every operation whose scope names a tenant
/// or application that is unknown or not active (400 unknown_scope).
/// </summary>
public sealed record ActiveRegistry(IReadOnlySet<Guid> TenantIds, IReadOnlySet<Guid> ApplicationIds)
{
    public static ActiveRegistry Of(IEnumerable<Tenant> tenants, IEnumerable<Application> applications) =>
        new(tenants.Where(t => t.Active).Select(t => t.Id).ToHashSet(), applications.Where(a => a.Active).Select(a => a.Id).ToHashSet());

    /// <summary>Is every tenant and application the scope names active? A global scope names none.</summary>
    public bool Accepts(ScopeRef scope) =>
        (scope.TenantId is not { } t || TenantIds.Contains(t)) && (scope.ApplicationId is not { } a || ApplicationIds.Contains(a));
}

/// <summary>Whether a caller may update or delete a stored value now (`scopes[].actions` on /v1/admin/settings).</summary>
public static class ValueActions
{
    /// <summary>The caller may edit at the value's scope, and a change set accepts that scope: every tenant and application it names is active.</summary>
    public static bool CanChange(VisibilityFilter filter, KeyDefinition definition, ScopeRef scope, ActiveRegistry registry) =>
        filter.CanEdit(definition, scope) && registry.Accepts(scope);
}

/// <summary>ADR-0005: the scopes where a caller may create a value of a key now, for any settings context.</summary>
public static class CreatableScopes
{
    /// <summary>
    /// Candidates by context: both ids: pair, tenant, application, global; tenant only: tenant, global; application only: application, global;
    /// neither: global plus every scope of the caller's own shared grants on this key. A candidate is kept only when the caller may edit there,
    /// every tenant and application it names is active, and no value exists there. Ordered most specific first (then by tenant and application id).
    /// </summary>
    /// <param name="existing">The scopes of ALL visible values of the key in this context, never narrowed by a scope-kind filter.</param>
    public static IReadOnlyList<ScopeRef> For(VisibilityFilter filter, KeyDefinition definition, Guid? tenantId, Guid? applicationId, IReadOnlyCollection<ScopeRef> existing,
        ActiveRegistry registry)
    {
        List<ScopeRef> candidates = [];
        if (tenantId is { } t && applicationId is { } a) candidates.Add(ScopeRef.Pair(a, t));
        if (tenantId is { } tenant) candidates.Add(ScopeRef.Tenant(tenant));
        if (applicationId is { } application) candidates.Add(ScopeRef.Application(application));
        if (tenantId is null && applicationId is null) candidates.AddRange(filter.Grants.Where(g => g.DefinitionId == definition.Id).Select(g => g.Scope));
        candidates.Add(ScopeRef.Global());
        return candidates.Distinct()
            .Where(c => filter.CanEdit(definition, c) && registry.Accepts(c) && !existing.Contains(c))
            .OrderBy(c => c.Kind).ThenBy(c => c.TenantId).ThenBy(c => c.ApplicationId)
            .ToList();
    }
}
