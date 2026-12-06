using System.Diagnostics.Metrics;
using System.Text.Json;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Registry;

public sealed record RegistryTenant(Guid OrgId, string Alias, string DisplayName);
public sealed record RegistryApplication(string ClientId, string DisplayName);
/// <summary>The consumer client of one application-tenant pair, as described by Keycloak client attributes.</summary>
public sealed record RegistryServiceAccount(string ClientId, string ApplicationClientId, Guid OrgId);
public sealed record RegistrySnapshot(IReadOnlyList<RegistryTenant> Tenants, IReadOnlyList<RegistryApplication> Applications, IReadOnlyList<RegistryServiceAccount> ServiceAccounts);

/// <summary>Port to the identity provider (ADR-0002 Q1 B). The Keycloak admin client is an adapter behind it; tests use a fake.</summary>
public interface IRegistrySource
{
    Task<RegistrySnapshot> ReadAsync(CancellationToken ct = default);
}

/// <summary>
/// A source failure whose message may be logged: fixed text plus at most the listing path and an HTTP status, never tokens, secrets or response bodies.
/// </summary>
public class RegistrySourceException(string safeMessage) : Exception(safeMessage);

/// <param name="FailureType">For <c>source_unavailable</c>: the type name of the exception, for the job log.</param>
/// <param name="FailureDetail">Its message, only when it is a <see cref="RegistrySourceException"/> (safe to log); otherwise null.</param>
/// <param name="BlockedEntityTypes">For <c>mass_deactivation_blocked</c>: the entity types (<c>tenants</c>, <c>applications</c>, <c>service_accounts</c>) whose threshold was exceeded.</param>
public sealed record RegistrySyncResult(bool Ran, bool Succeeded, int Tenants, int Applications, int ServiceAccounts, int Deactivated, string? ErrorCode,
    IReadOnlyList<string>? BlockedEntityTypes = null, IReadOnlyList<RegistrySyncConflict>? Conflicts = null,
    string? FailureType = null, string? FailureDetail = null);

/// <summary>Thresholds of one entity type; a null member falls back to the shared default of <see cref="RegistrySyncOptions"/>.</summary>
public sealed record DeactivationLimit
{
    public int? MaxPercent { get; init; }
    public int? MaxCount { get; init; }
}

/// <summary>
/// Guard against a misleading source (M3, N4), applied per entity type: a run that would deactivate more than the type's percentage of its active
/// entries or more than its absolute count (tenants, applications and service accounts each have their own pair of thresholds), or that reads an
/// empty registry while entries are active, is aborted with nothing written unless the run is forced (<c>--job registry-sync --force</c>).
/// <see cref="MaxDeactivationPercent"/> and <see cref="MaxDeactivationCount"/> are the defaults for all three; <see cref="Tenants"/>,
/// <see cref="Applications"/> and <see cref="ServiceAccounts"/> override them individually.
/// </summary>
public sealed record RegistrySyncOptions
{
    public int MaxDeactivationPercent { get; init; } = 50;
    public int MaxDeactivationCount { get; init; } = 50;
    public DeactivationLimit? Tenants { get; init; }
    public DeactivationLimit? Applications { get; init; }
    public DeactivationLimit? ServiceAccounts { get; init; }

    internal (int Percent, int Count) For(DeactivationLimit? specific) => (specific?.MaxPercent ?? MaxDeactivationPercent, specific?.MaxCount ?? MaxDeactivationCount);
}

/// <summary>
/// Q1 B: caches Keycloak's view of tenants, applications and pair service accounts in the registry tables. Keycloak stays the source of truth;
/// the registry keeps stable ids across runs; items that disappeared are deactivated, never deleted; a Keycloak outage or an ambiguous source
/// leaves the existing mappings untouched (nothing is written).
/// </summary>
public sealed partial class RegistrySyncService(IConfigurationStore store, IRegistrySource source, IRegistrySyncLog log, IJobLock jobLock, IClock clock,
    RegistrySyncOptions? options = null)
{
    private readonly RegistrySyncOptions _options = options ?? new RegistrySyncOptions();

    public const string MeterName = "ConfigurationService.RegistrySync";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("configuration.registry_sync.runs");
    private static readonly Counter<long> DeactivatedCount = Meter.CreateCounter<long>("configuration.registry_sync.deactivated");
    private static readonly Counter<long> Blocked = Meter.CreateCounter<long>("configuration.registry_sync.blocked", description: "Runs refused by the deactivation guard, by entity type (source = empty source)");
    private static readonly Counter<long> ConflictCount = Meter.CreateCounter<long>("configuration.registry_sync.conflicts", description: "Sync entries not applied because a manual registry entry takes precedence");

    public Task<RegistrySyncResult> RunAsync(CancellationToken ct = default) => RunAsync(false, ct);

    /// <param name="force">Skip the mass-deactivation guard (an operator confirmed that the source really lost that many entries).</param>
    public async Task<RegistrySyncResult> RunAsync(bool force, CancellationToken ct = default)
    {
        await using var handle = await jobLock.TryAcquireAsync("registry-sync", ct);
        if (handle is null) return new RegistrySyncResult(false, false, 0, 0, 0, 0, "already_running");

        var started = clock.UtcNow;
        RegistrySyncResult result;
        try
        {
            var snapshot = await source.ReadAsync(ct);
            result = await ApplyAsync(snapshot, force, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            // The Domain has no logger: type and safe message travel in the result and the job layer logs them.
            result = new RegistrySyncResult(true, false, 0, 0, 0, 0, "source_unavailable",
                FailureType: e.GetType().Name, FailureDetail: (e as RegistrySourceException)?.Message);
        }

        Runs.Add(1, new KeyValuePair<string, object?>("outcome", result.Succeeded ? "success" : "failure"));
        if (result.Succeeded) DeactivatedCount.Add(result.Deactivated);   // a blocked run only reports what it would have deactivated
        else if (result.ErrorCode == "empty_source") Blocked.Add(1, new KeyValuePair<string, object?>("entity_type", "source"));
        else if (result.BlockedEntityTypes is { } types) foreach (var t in types) Blocked.Add(1, new KeyValuePair<string, object?>("entity_type", t));
        var conflictList = result.Conflicts ?? [];
        if (conflictList.Count > 0) ConflictCount.Add(conflictList.Count);
        await log.RecordRunAsync(new SyncRun(started, clock.UtcNow, result.Succeeded, result.Tenants, result.Applications, result.ServiceAccounts, result.Deactivated, result.ErrorCode, conflictList.Count, conflictList.Count == 0 ? null : JsonSerializer.Serialize(conflictList.Take(100), JsonSerializerOptions.Web)), ct);
        return result;
    }

}
