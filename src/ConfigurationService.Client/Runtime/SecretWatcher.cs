using Microsoft.Extensions.Primitives;

namespace ConfigurationService.Client.Runtime;

/// <summary>
/// Follows the client secret of one pair in the host configuration while the host runs (ADR-0004, amendment on client secret reload,
/// rules 3 to 7). A reload signal only schedules a check; signals that arrive until the check runs are absorbed by it.
/// </summary>
internal sealed class SecretWatcher : IDisposable
{
    internal static readonly TimeSpan SecretCheckDelay = TimeSpan.FromSeconds(2);

    private readonly OptionsOrigin _origin;
    private readonly Action<string> _secretRead;
    private readonly PairLog _log;
    private readonly ITimer _timer;
    private readonly IDisposable _subscription;

    private readonly Lock _checking = new();   // one check at a time; the reload callback never takes it
    private readonly HashSet<string> _reported = [];
    private bool _missingReported;
    private bool _unreadableReported;

    private int _scheduled;
    private volatile bool _disposed;

    /// <param name="origin">Where the options were read; its root must not be null.</param>
    /// <param name="secretRead">Receives every non-empty value a check finds; it ignores the value already in use.</param>
    /// <param name="log">The log of the pair.</param>
    /// <param name="time">The clock of the pair.</param>
    public SecretWatcher(OptionsOrigin origin, Action<string> secretRead, PairLog log, TimeProvider time)
    {
        _origin = origin;
        _secretRead = secretRead;
        _log = log;
        _timer = time.CreateTimer(_ => Run(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _subscription = ChangeToken.OnChange(origin.Root!.GetReloadToken, Signal);
        Check();   // a change between registration and now is not lost
    }

    // Runs on the thread that reloads configuration, also on the pair's own snapshot swaps: no I/O, no lock, no exception.
    internal void Signal()
    {
        if (_disposed || Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        try { _timer.Change(SecretCheckDelay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }   // disposed since the test above: nothing is left to schedule
    }

    private void Run()
    {
        Interlocked.Exchange(ref _scheduled, 0);   // before reading: a signal from here on schedules the next check
        Check();
    }

    private void Check()
    {
        lock (_checking)
        {
            if (_disposed) return;
            try { Compare(); }
            catch (Exception e)
            {
                // An exception on a timer thread would end the process, and the logger can fail too.
                try { _log.Unexpected(e); }
                catch (Exception) { }
            }
        }
    }

    private void Compare()
    {
        string? secret;
        IReadOnlyList<string> changed;
        try
        {
            secret = _origin.ReadSecret();
            changed = _origin.ChangedOptions();
        }
        catch (Exception e)
        {
            if (_disposed) return;
            if (!_unreadableReported) _log.SecretUnreadable(e);
            _unreadableReported = true;
            return;
        }
        if (_disposed) return;   // disposed by the read itself (the lock admits its own thread): nothing is reported or taken over
        _unreadableReported = false;

        foreach (var key in changed)
            if (_reported.Add(key)) _log.OptionChanged(key);

        if (string.IsNullOrWhiteSpace(secret))
        {
            // A file being rewritten or an entry being replaced can be empty for a moment: keep what works.
            if (!_missingReported) _log.SecretMissing(_origin.SecretKey);
            _missingReported = true;
            return;
        }
        _missingReported = false;
        _secretRead(secret);
    }

    public void Dispose()
    {
        lock (_checking) _disposed = true;   // waits for a running check: once this returns, nothing is swapped or logged any more
        _subscription.Dispose();
        _timer.Dispose();
    }
}
