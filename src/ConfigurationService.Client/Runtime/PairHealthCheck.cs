using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ConfigurationService.Client.Runtime;

/// <summary>ADR-0004 (d): the health of one pair. The data never holds values, key names, tokens, secrets or client ids.</summary>
internal sealed class PairHealthCheck(PairRuntime pair) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = pair.Status;
        var data = new Dictionary<string, object>
        {
            ["state"] = status.State.ToString(),
            ["revision"] = status.Revision ?? "",
            ["cacheAgeSeconds"] = Math.Round(status.CacheAge?.TotalSeconds ?? 0, 1),
            ["lastError"] = status.LastError.ToString(),
            ["sseConnected"] = status.SseConnected,
        };
        var result = status.State switch
        {
            ConfigurationServicePairState.Healthy => HealthCheckResult.Healthy("The configuration is current.", data),
            ConfigurationServicePairState.Revoked => HealthCheckResult.Unhealthy("Access to the configuration service was refused; the last values are in use.", data: data),
            ConfigurationServicePairState.Starting => HealthCheckResult.Degraded("The first snapshot is not loaded yet.", data: data),
            _ => HealthCheckResult.Degraded("The last refresh failed; the last valid values are in use.", data: data),
        };
        return Task.FromResult(result);
    }
}
