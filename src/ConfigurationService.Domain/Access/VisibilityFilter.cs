using ConfigurationService.Domain.Model;

namespace ConfigurationService.Domain.Access;

/// <summary>An application-tenant pair (registry ids).</summary>
public readonly record struct PairRef(Guid ApplicationId, Guid TenantId);

/// <summary>An explicit edit/view authority on one key at exactly one shared scope (from a shared grant).</summary>
public sealed record ScopeGrant(Guid DefinitionId, ScopeRef Scope);

/// <summary>
/// The allowed (definition, scope) set of a caller (ADR-0002 "Visibility enforcement"). It is handed to the repository ports, which turn it
/// into native query predicates, so hidden keys never leave the store. One rule serves view and edit:
/// a non-administrator sees/edits a key only when it is active and flagged user-editable (Q2 B: the marker is a kill switch for every
/// non-admin edit) and either (a) the scope is a pair-scope value of one of the caller's pairs (Q3 B), or (b) a shared grant names exactly
/// this key at exactly this scope. This class is the provider-neutral reference; providers must reproduce it.
/// </summary>
public sealed record VisibilityFilter
{
    public bool Unrestricted { get; init; }
    public IReadOnlyList<PairRef> Pairs { get; init; } = [];
    public IReadOnlyList<ScopeGrant> Grants { get; init; } = [];

    public static VisibilityFilter All { get; } = new() { Unrestricted = true };
    public static VisibilityFilter None { get; } = new();

    public bool IsEmpty => !Unrestricted && Pairs.Count == 0 && Grants.Count == 0;

    /// <summary>Is the key visible at all (it has at least one scope the caller may see)?</summary>
    public bool CanViewDefinition(KeyDefinition d) =>
        Unrestricted || (d.UserEditable && !d.IsRetired && (Pairs.Count > 0 || Grants.Any(g => g.DefinitionId == d.Id)));

    public bool CanViewValue(KeyDefinition? d, ScopeRef scope)
    {
        if (Unrestricted) return true;
        if (d is null || !d.UserEditable || d.IsRetired) return false;
        if (scope.Kind == ScopeKind.Pair && Pairs.Contains(new PairRef(scope.ApplicationId!.Value, scope.TenantId!.Value))) return true;
        return Grants.Any(g => g.DefinitionId == d.Id && g.Scope == scope);
    }

    /// <summary>Editing is exactly viewing (ADR-0002 capability matrix).</summary>
    public bool CanEdit(KeyDefinition? d, ScopeRef scope) => CanViewValue(d, scope);

    /// <summary>May the caller see the effective value of the pair (Q5 A: effective value and source label for editable keys)?</summary>
    public bool CanSeeEffective(Guid applicationId, Guid tenantId) => Unrestricted || Pairs.Contains(new PairRef(applicationId, tenantId));

    public IEnumerable<Guid> VisibleTenantIds() =>
        Pairs.Select(p => p.TenantId).Concat(Grants.Where(g => g.Scope.TenantId is not null).Select(g => g.Scope.TenantId!.Value)).Distinct();

    public IEnumerable<Guid> VisibleApplicationIds() =>
        Pairs.Select(p => p.ApplicationId).Concat(Grants.Where(g => g.Scope.ApplicationId is not null).Select(g => g.Scope.ApplicationId!.Value)).Distinct();
}

public enum PrincipalKind { None, Administrator, Editor, Consumer }
