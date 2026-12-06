using ConfigurationService.Domain.Validation;

namespace ConfigurationService.Api.Observability;

/// <summary>Applies the regex match timeout to JSON Schema patterns; a seam so tests can simulate a library upgrade that broke the rewrite.</summary>
public interface IRegexGuardApplier
{
    bool Apply(TimeSpan timeout);
}

public sealed class RegexGuardApplier : IRegexGuardApplier
{
    public bool Apply(TimeSpan timeout) => RegexGuard.Apply(timeout);
}

/// <summary>Outcome of the startup check of <see cref="RegexGuard"/>; read by readiness.</summary>
public sealed class RegexGuardStatus
{
    /// <summary>False until the startup check has run.</summary>
    public volatile bool Checked;
    public volatile bool Effective;
    public bool Required { get; init; } = true;
    /// <summary>Readiness verdict: fails closed only when the guard is required and did not take effect.</summary>
    public bool Healthy => !Checked ? !Required : Effective || !Required;
}

/// <summary>
/// Startup check (N2): if the regex timeout rewrite did not take effect (JsonSchema.Net upgrade), a catastrophic pattern could run for the library's
/// 5 s default. Logs a warning, counts the failure (<c>configuration_regex_guard_failures</c>) and, unless <c>Limits:RequireEffectiveRegexGuard=false</c>,
/// readiness fails closed. The per-evaluation timeout and the slot cap still hold.
/// </summary>
public sealed class RegexGuardStartup(ConfigurationLimits limits, IRegexGuardApplier applier, RegexGuardStatus status, ILogger<RegexGuardStartup> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        bool effective;
        try { effective = applier.Apply(limits.RegexMatchTimeout); }
        catch (Exception e) when (e is not OutOfMemoryException) { effective = false; }
        status.Effective = effective;
        status.Checked = true;
        if (!effective)
        {
            ApiMetrics.RegexGuardFailures.Add(1);
            log.LogWarning("The JSON Schema regex match timeout could not be applied (JsonSchema.Net changed?). Patterns may run up to the library default. Readiness {Readiness}; set Limits:RequireEffectiveRegexGuard=false to accept this.",
                status.Required ? "fails (fail closed)" : "is unaffected (not required)");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
