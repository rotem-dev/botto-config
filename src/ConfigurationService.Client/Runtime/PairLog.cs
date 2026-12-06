using ConfigurationService.Client.Core;
using Microsoft.Extensions.Logging;

namespace ConfigurationService.Client.Runtime;

/// <summary>
/// The log lines of one pair (ADR-0004 (f)). Nothing here ever receives values, tokens, secrets or response bodies, and no exception object
/// is passed to the logger. Repeating failures are written once, then at most once a minute (a refused change stream: every ten minutes).
/// </summary>
internal sealed class PairLog(string pair, TimeProvider time)
{
    public const string Category = "ConfigurationService.Client";
    private static readonly TimeSpan Repeat = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StreamRefusalRepeat = TimeSpan.FromMinutes(10);

    private readonly string _pair = pair.Length == 0 ? "(host)" : pair;   // metric tags keep the empty name

    private ILogger? _logger;
    private string? _lastRejection;
    private long? _transientAt;
    private long _rejectedAt;
    private long? _olderAt;
    private long? _streamRefusedAt;

    /// <summary>The logger exists only once the host starts.</summary>
    public void Attach(ILogger logger) => _logger = logger;

    public void Applied(SnapshotRevision revision, int changedPaths) =>
        _logger?.LogInformation("Configuration pair '{Pair}': snapshot applied, revision {Revision}, {ChangedPaths} changed paths.", _pair, revision.ToString(), changedPaths);

    /// <summary>A success ends any failure, so the next failure is written at once.</summary>
    public void Succeeded()
    {
        _transientAt = null;
        _lastRejection = null;
    }

    public void Transient(ClientFailure failure)
    {
        if (_transientAt is { } at && time.GetElapsedTime(at) < Repeat) return;
        _transientAt = time.GetTimestamp();
        _logger?.LogWarning("Configuration pair '{Pair}': refresh failed ({ErrorKind}: {Detail}). The last values stay in use; retrying.", _pair, failure.Kind, failure.Message);
    }

    public void Rejected(ClientFailure failure)
    {
        var keys = failure.Snapshot is { Keys.Count: > 0 } s ? SnapshotRejectedException.Describe(s.Keys) : "-";
        var reason = failure.Snapshot?.Reason ?? failure.Message;
        var signature = reason + "|" + keys;
        if (signature == _lastRejection && time.GetElapsedTime(_rejectedAt) < Repeat) return;
        _lastRejection = signature;
        _rejectedAt = time.GetTimestamp();
        _logger?.LogWarning("Configuration pair '{Pair}': snapshot rejected ({Reason}) Keys: {Keys}. The last values stay in use; retrying.", _pair, reason, keys);
    }

    /// <summary>The server answered with an older revision of the same epoch; it is ignored.</summary>
    public void Older(SnapshotRevision held, SnapshotRevision received)
    {
        if (_olderAt is { } at && time.GetElapsedTime(at) < Repeat) return;
        _olderAt = time.GetTimestamp();
        _logger?.LogWarning("Configuration pair '{Pair}': the service answered with an older revision ({Received}) than the one in use ({Held}); it is ignored and the last values stay in use. After a database restore the revision epoch must be rotated.",
            _pair, received.ToString(), held.ToString());
    }

    public void StreamRefused(TimeSpan pollInterval, TimeSpan retryInterval)
    {
        if (_streamRefusedAt is { } at && time.GetElapsedTime(at) < StreamRefusalRepeat) return;
        _streamRefusedAt = time.GetTimestamp();
        _logger?.LogWarning("Configuration pair '{Pair}': change stream refused; polling instead every {PollSeconds} s. Reads still work. The stream is tried again every {RetrySeconds} s.",
            _pair, pollInterval.TotalSeconds, retryInterval.TotalSeconds);
    }

    public void Revoked(ClientFailure failure, TimeSpan retryInterval) =>
        _logger?.LogError("Configuration pair '{Pair}': access refused ({ErrorKind}: {Detail}). Updates are stopped and the last values stay in use; trying again every {Seconds} s.",
            _pair, failure.Kind, failure.Message, retryInterval.TotalSeconds);

    public void Restored() => _logger?.LogInformation("Configuration pair '{Pair}': access restored.", _pair);

    // The secret reload (ADR-0004, amendment). These lines name configuration keys, never values.
    public void SecretChanged(int generation) =>
        _logger?.LogInformation("Configuration pair '{Pair}': client secret changed (generation {Generation}); requesting a new token.", _pair, generation);

    public void SecretMissing(string key) =>
        _logger?.LogWarning("Configuration pair '{Pair}': client secret is missing or empty in configuration (key {Key}); the previous secret stays in use.", _pair, key);

    // Only the exception type: a provider's message can quote the content of its source.
    public void SecretUnreadable(Exception exception) =>
        _logger?.LogWarning("Configuration pair '{Pair}': configuration could not be read ({ErrorType}); the previous client secret stays in use.", _pair, Describe(exception));

    public void OptionChanged(string key) =>
        _logger?.LogWarning("Configuration pair '{Pair}': configuration key {Key} changed; it applies after a restart.", _pair, key);

    public void SecretNotWatched() =>
        _logger?.LogInformation("Configuration pair '{Pair}': the host configuration cannot be watched; a changed client secret applies after a restart.", _pair);

    public void StreamClosed(string reason) => _logger?.LogDebug("Configuration pair '{Pair}': change stream not connected ({Reason}).", _pair, reason);

    // Only the exception type: a callback or binding error can quote setting values.
    public void CallbackFailed(Exception exception) =>
        _logger?.LogWarning("Configuration pair '{Pair}': a change callback or options binding failed ({ErrorType}). The new values are in place.", _pair, Describe(exception));

    public void Unexpected(Exception exception) =>
        _logger?.LogError("Configuration pair '{Pair}': unexpected client error ({ErrorType}); retrying.", _pair, Describe(exception));

    private static string Describe(Exception exception) =>
        exception is AggregateException aggregate ? string.Join(", ", aggregate.Flatten().InnerExceptions.Select(e => e.GetType().Name).Distinct()) : exception.GetType().Name;
}
