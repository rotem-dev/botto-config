using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Resolution;

/// <summary>
/// Provider-neutral statement of the four-scope rule: per key, independently, the stored row with the lowest scope kind among
/// pair(A,T), tenant(T), application(A), global wins. Providers implement the same rule set-based; this is the reference and the
/// fallback for fakes.
/// </summary>
public static class ScopeResolver
{
    public static bool AppliesTo(ScopeRef scope, Guid applicationId, Guid tenantId) => scope.Kind switch
    {
        ScopeKind.Pair => scope.TenantId == tenantId && scope.ApplicationId == applicationId,
        ScopeKind.Tenant => scope.TenantId == tenantId,
        ScopeKind.Application => scope.ApplicationId == applicationId,
        ScopeKind.Global => true,
        _ => false,
    };

    public static IReadOnlyList<EffectiveValue> Resolve(IEnumerable<ScopedValue> values, IEnumerable<KeyDefinition> definitions,
        Guid applicationId, Guid tenantId)
    {
        var defs = definitions.Where(d => !d.IsRetired).ToDictionary(d => d.Id);
        return values
            .Where(v => defs.ContainsKey(v.DefinitionId) && AppliesTo(v.Scope, applicationId, tenantId))
            .GroupBy(v => v.DefinitionId)
            .Select(g => g.OrderBy(v => (int)v.Scope.Kind).First())
            .Select(v => new EffectiveValue(v.DefinitionId, defs[v.DefinitionId].Name, defs[v.DefinitionId].ValueType, v.Value, v.Scope.Kind, v.RowVersion))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class EffectiveConfigurationService(IConfigurationStore store)
{
    /// <summary>The complete effective snapshot for one pair, with its revision, from one consistent read.</summary>
    public async Task<Snapshot> GetSnapshotAsync(Guid applicationId, Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        var revision = await scope.GetRevisionAsync(ct);
        var values = await scope.Reader.GetEffectiveValuesAsync(applicationId, tenantId, ct);
        return new Snapshot(revision, values);
    }
}
