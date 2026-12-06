using ConfigurationService.Client.Core;
using Microsoft.Extensions.Logging;

namespace ConfigurationService.Client.Runtime;

/// <summary>
/// One isolated pair: its own HTTP client, tokens, snapshot, configuration and background loop (ADR-0004 (d) and (g)).
/// Only the first load and then the loop read snapshots, so there is never more than one read at a time; triggers that arrive during a
/// read are merged into one follow-up read.
/// </summary>
internal sealed class PairRuntime : IChangeStreamSink, IDisposable
{
    private static readonly TimeSpan[] StartupBackoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5)];
    private static readonly TimeSpan FollowUpDelay = TimeSpan.FromSeconds(1);

    /// <summary>The largest token or snapshot answer that is read into memory. The change stream is bounded by its parser.</summary>
    internal const int MaxResponseBytes = 64 * 1024 * 1024;

    private readonly PairSettings _settings;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly TokenClient _tokens;
    private readonly ApiClient _api;
    private readonly PairLog _log;
    private readonly long _origin;

    private readonly Lock _gate = new();
    private ConfigurationServicePairState _state = ConfigurationServicePairState.Starting;
    private ConfigurationServiceErrorKind _lastError;
    private long? _lastSuccessTimestamp;
    private DateTimeOffset? _lastSuccessUtc;
    private SnapshotRevision? _held;
    private IReadOnlyDictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);
    private bool _sseConnected;
    private bool _streamRefused;   // refused since the last read; reported once a read shows that reads still work
    private int? _revocationLogged;   // the newest secret generation whose refusal was logged as a revocation

    // scheduling; all times are measured from _origin with the monotonic clock
    private (string Trigger, SnapshotRevision? Announced)? _pending;
    private TimeSpan? _followUpAt;
    private TimeSpan _pollAnchor;
    private TimeSpan _notBefore;
    private bool _secretQueued;   // a changed secret waits for its read; apart from _pending, which a revocation clears
    private TaskCompletionSource _wake = NewSignal();
    private volatile Task[]? _sleep;   // what the loop sleeps on

    private volatile ChangeStream? _changes;
    private SecretWatcher? _watcher;
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;
    private bool _disposed;

    public PairRuntime(string name, PairSettings settings)
    {
        Name = name;
        _settings = settings;
        _time = settings.TimeProvider;
        _origin = _time.GetTimestamp();
        _http = new HttpClient(settings.HandlerFactory(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxResponseBytes };
        _tokens = new TokenClient(_http, settings, name);
        _api = new ApiClient(_http, _tokens, settings);
        _log = new PairLog(name, _time);
        Provider = new PairConfigurationProvider(LoadFirstSnapshot);
        ClientMetrics.Add(this);
    }

    public string Name { get; }

    public PairConfigurationProvider Provider { get; }

    /// <summary>True while the background loop is working, as opposed to sleeping until its next task (used by tests with a fake clock).</summary>
    internal bool IsBusy => !_loop.IsCompleted && !(IsIdle && IsStreamIdle);

    /// <summary>True while the background loop sleeps and nothing has woken it.</summary>
    internal bool IsIdle => _sleep is { } sleep && Array.TrueForAll(sleep, t => !t.IsCompleted);

    /// <summary>True when there is no change stream, or it waits for bytes or for its next attempt.</summary>
    internal bool IsStreamIdle => _changes is not { } changes || changes.IsWaiting;

    public ConfigurationServicePairStatus Status
    {
        get
        {
            lock (_gate)
                return new ConfigurationServicePairStatus(Name, _state, _held?.ToString(), _lastSuccessUtc,
                    _lastSuccessTimestamp is { } at ? _time.GetElapsedTime(at) : null, _lastError, _sseConnected);
        }
    }

    // ------------------------------------------------------------------ startup

    private void LoadFirstSnapshot(PairConfigurationProvider provider) => Task.Run(LoadFirstSnapshotAsync).GetAwaiter().GetResult();

    /// <summary>Reads the first snapshot. A definite failure or an unusable snapshot fails at once; other failures are retried until the timeout.</summary>
    private async Task LoadFirstSnapshotAsync()
    {
        using var deadline = new CancellationTokenSource(_settings.StartupTimeout, _time);
        ClientFailure? last = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await _api.FetchAsync(null, true, deadline.Token);
                Accept(result, "startup", signal: false);
                return;
            }
            catch (ClientFailure failure)
            {
                ClientMetrics.Refresh(Name, "startup", Outcome(failure));
                last = failure;
                if (failure.Class == FailureClass.Definite || failure.Snapshot is { BreaksPathRules: true })
                    throw StartupFailure(failure.Kind, failure.Message);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { break; }

            var delay = StartupBackoff[Math.Min(attempt, StartupBackoff.Length - 1)];
            if (last.RetryAfter > delay) delay = last.RetryAfter.Value;
            try { await Task.Delay(delay, _time, deadline.Token); }
            catch (OperationCanceledException) { break; }
        }
        throw StartupFailure(last?.Kind ?? ConfigurationServiceErrorKind.Timeout,
            FormattableString.Invariant($"no snapshot within {_settings.StartupTimeout.TotalSeconds} s; last error: {last?.Message ?? "the request did not finish"}"));
    }

    private ConfigurationServiceClientException StartupFailure(ConfigurationServiceErrorKind kind, string detail)
    {
        var pair = Name.Length == 0 ? "the host pair" : $"pair '{Name}'";
        return new ConfigurationServiceClientException(Name, kind, $"Configuration Service: {pair} could not load its first snapshot ({kind}): {detail.TrimEnd('.')}.");
    }

    // ------------------------------------------------------------------ background

    /// <summary>Starts the change stream, polling and recovery. Called by the hosted service.</summary>
    public void Start(ILogger logger)
    {
        if (_disposed || _stop is not null) return;
        _log.Attach(logger);
        lock (_gate)
        {
            if (_held is { } revision) _log.Applied(revision, _values.Count);
            _pollAnchor = Now();
        }
        _stop = new CancellationTokenSource();
        var ct = _stop.Token;
        WatchSecret();   // before the loop, so that a change made since registration is part of its first read
        _loop = Task.Run(() => RunAsync(ct));
    }

    private void WatchSecret()
    {
        if (_settings.Origin is not { } origin) return;   // the secret was set in code
        if (origin.Root is null) _log.SecretNotWatched();
        else _watcher = new SecretWatcher(origin, SecretChanged, _log, _time);
    }

    /// <summary>
    /// The configuration holds this value for the client secret. When it is not the one in use, it takes over: the cached token is dropped
    /// and a read follows at once, also while revoked (ADR-0004, amendment, rule 8).
    /// </summary>
    private void SecretChanged(string secret)
    {
        lock (_gate)
        {
            if (!_tokens.TryChangeSecret(secret, out var generation)) return;
            _log.SecretChanged(generation);
            _secretQueued = true;
            Wake();
        }
    }

    public async Task StopAsync()
    {
        _watcher?.Dispose();
        _stop?.Cancel();
        await _loop;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        (CancellationTokenSource Cancel, Task Task)? stream = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (IsRevoked())
                    {
                        await StopStreamAsync(stream);
                        stream = null;
                        var trigger = await WaitOutRevocationAsync(ct);
                        _tokens.Invalidate(_tokens.Generation);   // every retry asks for a fresh token
                        await RefreshAsync(trigger, null, retryWithFreshToken: false, ct);
                        continue;
                    }
                    stream ??= StartStream(ct);
                    await StepAsync(ct);
                }
                catch (Exception) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    // The loop must survive anything; the pair is degraded until a read succeeds again.
                    _log.Unexpected(e);
                    lock (_gate)
                    {
                        if (_state != ConfigurationServicePairState.Revoked) _state = ConfigurationServicePairState.Degraded;
                        _pollAnchor = Now();
                    }
                    try { await Task.Delay(_settings.FallbackPollInterval, _time, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        finally
        {
            await StopStreamAsync(stream);
            lock (_gate) _sseConnected = false;
        }
    }

    private (CancellationTokenSource, Task) StartStream(CancellationToken ct)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = cancel.Token;
        var changes = new ChangeStream(_api, _time, this, _settings.RevokedRetryInterval);
        _changes = changes;
        return (cancel, Task.Run(() => changes.RunAsync(token)));
    }

    private async Task StopStreamAsync((CancellationTokenSource Cancel, Task Task)? stream)
    {
        if (stream is not { } s) return;
        s.Cancel.Cancel();
        try { await s.Task; }
        catch (Exception e) when (e is not OperationCanceledException) { _log.Unexpected(e); }
        catch (OperationCanceledException) { }
        s.Cancel.Dispose();
        _changes = null;
    }

    /// <summary>Waits for the slow retry, or for a changed secret, which ends the wait at once. Returns the trigger of the next read.</summary>
    private async Task<string> WaitOutRevocationAsync(CancellationToken ct)
    {
        TimeSpan retryAt;
        lock (_gate)
        {
            _sseConnected = false;
            _pending = null;
            _followUpAt = null;
            _streamRefused = false;
            retryAt = Now() + _settings.RevokedRetryInterval;
        }
        while (true)
        {
            TimeSpan wait;
            Task wake;
            lock (_gate)
            {
                var now = Now();
                var at = _secretQueued ? now : retryAt;
                if (_notBefore > at) at = _notBefore;   // the server asked to wait (Retry-After)
                if (at <= now)
                {
                    var trigger = _secretQueued ? "secret_changed" : "revoked_retry";
                    _secretQueued = false;
                    return trigger;
                }
                wait = TimeSpan.FromMilliseconds(Math.Ceiling((at - now).TotalMilliseconds));
                wake = _wake.Task;
            }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(wait, _time, cancel.Token);
            _sleep = [wake, delay];
            try { await Task.WhenAny(wake, delay); }
            finally { _sleep = null; }
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Does the next due read, or sleeps until one is due or something happens.</summary>
    private async Task StepAsync(CancellationToken ct)
    {
        string trigger = "poll";
        SnapshotRevision? announced = null;
        TimeSpan? wait = null;
        var due = false;
        Task wake;
        lock (_gate)
        {
            wake = _wake.Task;
            var now = Now();
            TimeSpan? at = null;
            if (_secretQueued) (at, trigger, announced) = (now, "secret_changed", _pending?.Announced);
            else if (_pending is { } pending) (at, trigger, announced) = (now, pending.Trigger, pending.Announced);
            else
            {
                if (_followUpAt is { } followUp) (at, trigger) = (followUp, "sse");
                if (!_sseConnected || _state == ConfigurationServicePairState.Degraded)
                {
                    var poll = _pollAnchor + _settings.FallbackPollInterval;
                    if (at is null || poll < at) (at, trigger) = (poll, "poll");
                }
            }
            if (at is { } time)
            {
                if (_notBefore > time) time = _notBefore;   // the server asked to wait (Retry-After)
                if (time <= now)
                {
                    due = true;
                    _pending = null;
                    _followUpAt = null;
                    _secretQueued = false;
                }
                else wait = TimeSpan.FromMilliseconds(Math.Ceiling((time - now).TotalMilliseconds));
            }
        }

        if (due)
        {
            await RefreshAsync(trigger, announced, retryWithFreshToken: true, ct);
            return;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(wait ?? Timeout.InfiniteTimeSpan, _time, cancel.Token);
        _sleep = [wake, delay];
        try { await Task.WhenAny(wake, delay); }
        finally { _sleep = null; }
        cancel.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    private async Task RefreshAsync(string trigger, SnapshotRevision? announced, bool retryWithFreshToken, CancellationToken ct)
    {
        SnapshotRevision? held;
        lock (_gate) held = _held;
        try
        {
            var result = await _api.FetchAsync(held, retryWithFreshToken, ct);
            Accept(result, trigger, signal: true);
            lock (_gate)
            {
                _pollAnchor = Now();
                // The event announced more than this read returned: read once more shortly.
                if (announced is { } a && (_held is not { } h || h.Epoch != a.Epoch || h.Number < a.Number)) _followUpAt = Now() + FollowUpDelay;
            }
        }
        catch (ClientFailure failure) { Fail(failure, trigger); }
    }

    /// <summary>Applies a successful read: revision order first, then one swap when the effective values differ (ADR-0004 (g)).</summary>
    private void Accept(FetchResult result, string trigger, bool signal)
    {
        var outcome = "not_modified";
        var changed = 0;
        if (result.Snapshot is { } snapshot)
        {
            SnapshotRevision? held;
            IReadOnlyDictionary<string, string> values;
            lock (_gate) (held, values) = (_held, _values);
            var order = SnapshotRevision.Compare(held, snapshot.Revision);
            if (order == RevisionOrder.Older)
            {
                lock (_gate)
                {
                    _lastError = ConfigurationServiceErrorKind.OlderRevision;
                    _pollAnchor = Now();
                    // Access works again, but the values stay as they are.
                    if (_state == ConfigurationServicePairState.Revoked) { _state = ConfigurationServicePairState.Healthy; _log.Restored(); }
                }
                _log.Older(held!.Value, snapshot.Revision);
                ReportStreamRefusal();
                ClientMetrics.Refresh(Name, trigger, "rejected");
                return;
            }
            outcome = "unchanged";
            if (order != RevisionOrder.Same)
            {
                changed = Core.Snapshot.CountChanges(values, snapshot.Values);
                if (changed > 0)
                {
                    outcome = "applied";
                    Provider.Replace(snapshot.Values);
                }
                lock (_gate)
                {
                    _held = snapshot.Revision;
                    if (changed > 0) _values = snapshot.Values;
                }
            }
        }

        bool restored;
        lock (_gate)
        {
            restored = _state == ConfigurationServicePairState.Revoked;
            _state = ConfigurationServicePairState.Healthy;
            _lastError = ConfigurationServiceErrorKind.None;
            _lastSuccessTimestamp = _time.GetTimestamp();
            _lastSuccessUtc = _time.GetUtcNow();
            _notBefore = TimeSpan.Zero;
        }
        _log.Succeeded();
        if (restored) _log.Restored();
        ReportStreamRefusal();
        ClientMetrics.Refresh(Name, trigger, outcome);

        if (changed == 0 || !signal) return;
        _log.Applied(result.Snapshot!.Revision, changed);
        try { Provider.Signal(); }
        catch (Exception e) { _log.CallbackFailed(e); }
    }

    /// <summary>A read worked although the change stream was refused: say that the pair now relies on polling.</summary>
    private void ReportStreamRefusal()
    {
        lock (_gate)
        {
            if (!_streamRefused) return;
            _streamRefused = false;
        }
        _log.StreamRefused(_settings.FallbackPollInterval, _settings.RevokedRetryInterval);
    }

    private void Fail(ClientFailure failure, string trigger)
    {
        ClientMetrics.Refresh(Name, trigger, Outcome(failure));
        lock (_gate)
        {
            _pollAnchor = Now();
            var revoked = _state == ConfigurationServicePairState.Revoked;
            switch (failure.Class)
            {
                case FailureClass.Definite when failure.Generation < _tokens.Generation:
                    // The refused secret has been replaced meanwhile, so this says nothing about the new one: the queued read decides.
                    break;
                case FailureClass.Definite:
                    _secretQueued = false;   // the secret in use is the one that was just refused
                    _state = ConfigurationServicePairState.Revoked;
                    _lastError = failure.Kind;
                    _pending = null;
                    _followUpAt = null;
                    // Once for each revocation, and again when a newer secret is refused too: whoever supplied it must hear of it.
                    if (!revoked || failure.Generation > _revocationLogged)
                    {
                        _revocationLogged = failure.Generation;
                        _log.Revoked(failure, _settings.RevokedRetryInterval);
                    }
                    break;
                case FailureClass.Transient:
                    if (!revoked) _state = ConfigurationServicePairState.Degraded;
                    _lastError = failure.Kind;
                    _notBefore = failure.RetryAfter is { } wait ? Now() + wait : TimeSpan.Zero;
                    _log.Transient(failure);
                    break;
                default:
                    // An unusable snapshot (a 200) proves access works again; an unexpected status does not.
                    if (revoked && failure.Snapshot is not null) _log.Restored();
                    if (!revoked || failure.Snapshot is not null) _state = ConfigurationServicePairState.Degraded;
                    _lastError = failure.Kind;
                    _log.Rejected(failure);
                    break;
            }
        }
    }

    // ------------------------------------------------------------------ change stream

    void IChangeStreamSink.StreamOpened() => Post("reconnect", null);

    void IChangeStreamSink.StreamRevision(SnapshotRevision? announced)
    {
        lock (_gate)
        {
            _sseConnected = true;
            // Equal or older within the same epoch: duplicates and out-of-order events need no read.
            if (announced is { } a && _held is { } held && held.Epoch == a.Epoch && a.Number <= held.Number) Wake();
            else Post("sse", announced);
        }
    }

    // The next read decides whether the pair lost access: if it is refused too, it asks for a fresh token itself and the pair is revoked.
    void IChangeStreamSink.StreamDenied()
    {
        lock (_gate) _streamRefused = true;
        Post("reconnect", null);
    }

    void IChangeStreamSink.StreamClosed(string reason)
    {
        lock (_gate)
        {
            if (_sseConnected)
            {
                _sseConnected = false;
                _pollAnchor = Now();   // polling starts one interval after the stream was lost
                Wake();
            }
        }
        _log.StreamClosed(reason);
    }

    private void Post(string trigger, SnapshotRevision? announced)
    {
        lock (_gate)
        {
            if (_pending is { } p)
            {
                if (p.Trigger == "reconnect") trigger = p.Trigger;
                announced ??= p.Announced;
            }
            _pending = (trigger, announced);
            Wake();
        }
    }

    // callers hold _gate
    private void Wake()
    {
        var signal = _wake;
        _wake = NewSignal();
        signal.TrySetResult();
    }

    private bool IsRevoked() { lock (_gate) return _state == ConfigurationServicePairState.Revoked; }

    private TimeSpan Now() => _time.GetElapsedTime(_origin);

    private static string Outcome(ClientFailure failure) => failure.Class == FailureClass.Rejected ? "rejected" : "failed";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher?.Dispose();
        _stop?.Cancel();
        _stop?.Dispose();
        _stop = null;
        ClientMetrics.Remove(this);
        _tokens.Dispose();
        _http.Dispose();
    }
}
