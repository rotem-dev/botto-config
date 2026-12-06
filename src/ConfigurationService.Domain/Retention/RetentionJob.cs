using System.Diagnostics;
using System.Diagnostics.Metrics;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Retention;

public sealed record RetentionOptions
{
    /// <summary>The product requirement: history is kept at least this long. A shorter configured window makes the job fail without deleting anything.</summary>
    public const int MinimumRetentionYears = 2;
    public int RetentionYears { get; init; } = MinimumRetentionYears;
    public int BatchSize { get; init; } = 100;
}

public sealed record RetentionResult(bool Ran, int DeletedChangeSets, TimeSpan Duration);

/// <summary>
/// Prunes change sets older than the retention window, one whole change set per transaction (a group is never half-pruned).
/// Live values are never touched (they have no link to history). Single run guarded by <see cref="IJobLock"/>. Metrics carry counts only.
/// </summary>
public sealed class RetentionJob(IHistoryRetentionStore store, IJobLock jobLock, IClock clock, RetentionOptions? options = null)
{
    public const string MeterName = "ConfigurationService.Retention";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Deleted = Meter.CreateCounter<long>("configuration.retention.deleted_change_sets");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("configuration.retention.failures");
    private static readonly Histogram<double> DurationMs = Meter.CreateHistogram<double>("configuration.retention.duration", "ms");

    private readonly RetentionOptions _options = options ?? new RetentionOptions();

    public async Task<RetentionResult> RunAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (_options.RetentionYears < RetentionOptions.MinimumRetentionYears)
        {
            Failures.Add(1);
            throw new InvalidOperationException($"Retention must be at least {RetentionOptions.MinimumRetentionYears} years; refusing to prune.");
        }
        await using var handle = await jobLock.TryAcquireAsync("retention", ct);
        if (handle is null) return new RetentionResult(false, 0, sw.Elapsed);

        var cutoff = clock.UtcNow.AddYears(-_options.RetentionYears);
        var deleted = 0;
        try
        {
            while (true)
            {
                var batch = await store.ListExpiredChangeSetIdsAsync(cutoff, _options.BatchSize, ct);
                if (batch.Count == 0) break;
                var progress = 0;
                foreach (var id in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await store.DeleteChangeSetAsync(id, ct)) { deleted++; progress++; }
                }
                if (progress == 0) break;   // nothing deletable (concurrent pruning); avoid spinning
            }
            return new RetentionResult(true, deleted, sw.Elapsed);
        }
        catch (Exception) when (Count(Failures))
        {
            throw;
        }
        finally
        {
            Deleted.Add(deleted);
            DurationMs.Record(sw.Elapsed.TotalMilliseconds);
        }
    }

    private static bool Count(Counter<long> c) { c.Add(1); return false; }
}
