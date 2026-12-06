using System.Threading.Channels;
using ConfigurationService.Api.Observability;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Microsoft.Extensions.Options;

namespace ConfigurationService.Api.Runtime;

public sealed class NotificationOptions
{
    public const string Section = "Notifications";
    /// <summary>Revision poll interval (ADR-0003: default 1000, keep at or below 2000 to hold the 5 s budget).</summary>
    public int PollIntervalMs { get; set; } = 1000;
    public int HeartbeatSeconds { get; set; } = 15;
    /// <summary>How often an open stream re-checks that its service account is still active (ADR-0002 Q12).</summary>
    public int RegistryRecheckSeconds { get; set; } = 60;
    /// <summary>Readiness fails when the last successful poll is older than this.</summary>
    public int ReadinessMaxPollAgeSeconds { get; set; } = 15;
}

/// <summary>v1 notifier (ADR-0003): a timer. A push notifier (Redis, NATS) could replace it later; signals are hints only.</summary>
public sealed class IntervalChangeNotifier(IOptions<NotificationOptions> options) : IChangeNotifier
{
    public async Task WaitForSignalAsync(CancellationToken ct = default)
    {
        await Task.Delay(Math.Clamp(options.Value.PollIntervalMs, 50, 10_000), ct);
        ApiMetrics.NotifierSignals.Add(1);
    }
}

/// <summary>Which pairs a range of change sets can affect. Over-notification is fine; under-notification is not.</summary>
public sealed class ChangeImpact
{
    public bool All { get; private set; }
    private readonly HashSet<Guid> _tenants = [], _apps = [];
    private readonly HashSet<PairRef> _pairs = [];

    public static ChangeImpact Everything() => new() { All = true };

    public static ChangeImpact From(IEnumerable<ChangeSet> sets)
    {
        var impact = new ChangeImpact();
        foreach (var op in sets.SelectMany(s => s.Operations))
        {
            switch (op.Target)
            {
                case OperationTarget.Grant: break;   // grants never change effective runtime values
                case OperationTarget.Definition: impact.All = true; break;
                default:
                    switch (op.Scope)
                    {
                        case { Kind: ScopeKind.Pair } s: impact._pairs.Add(new PairRef(s.ApplicationId!.Value, s.TenantId!.Value)); break;
                        case { Kind: ScopeKind.Tenant } s: impact._tenants.Add(s.TenantId!.Value); break;
                        case { Kind: ScopeKind.Application } s: impact._apps.Add(s.ApplicationId!.Value); break;
                        default: impact.All = true; break;   // global or unknown scope
                    }
                    break;
            }
        }
        return impact;
    }

    public bool Affects(PairRef p) => All || _pairs.Contains(p) || _tenants.Contains(p.TenantId) || _apps.Contains(p.ApplicationId);
}

/// <summary>Local SSE connections of this replica. Writes coalesce: a bounded channel of one keeps only the latest revision.</summary>
public sealed class SseHub
{
    private readonly Lock _gate = new();
    private readonly List<Subscription> _subs = [];

    public Subscription Subscribe(PairRef pair)
    {
        var sub = new Subscription(this, pair);
        lock (_gate) _subs.Add(sub);
        return sub;
    }

    public int Count { get { lock (_gate) return _subs.Count; } }

    public void Publish(Revision revision, ChangeImpact impact)
    {
        Subscription[] snapshot;
        lock (_gate) snapshot = [.. _subs];
        foreach (var s in snapshot)
            if (impact.Affects(s.Pair)) s.Channel.Writer.TryWrite(revision);
    }

    /// <summary>
    /// First-poll catch-up (QA#3): the dispatcher has no earlier revision to diff against, so a change committed between a stream's hello and the
    /// dispatcher's first poll would otherwise never be announced. Every stream whose hello is not known to be the current revision (or whose hello
    /// has not been recorded yet) gets the current revision once; over-notification is harmless, clients ignore revisions they already hold.
    /// </summary>
    public void PublishToBehind(Revision current)
    {
        Subscription[] snapshot;
        lock (_gate) snapshot = [.. _subs];
        foreach (var s in snapshot)
            if (s.HelloRevision is not { } hello || hello != current) { s.RequestRecheck(); s.Channel.Writer.TryWrite(current); }
    }

    /// <summary>
    /// A registry change was committed (admin registry or sync): every open stream is woken and must re-check its service account against the registry
    /// before anything else (deactivation closes it). Broad on purpose: registry changes are rare and the re-check is one cheap read.
    /// </summary>
    public void RequestRecheckAll(Revision current)
    {
        Subscription[] snapshot;
        lock (_gate) snapshot = [.. _subs];
        foreach (var s in snapshot) { s.RequestRecheck(); s.Channel.Writer.TryWrite(current); }
    }

    internal void Remove(Subscription s) { lock (_gate) _subs.Remove(s); }

    public sealed class Subscription : IDisposable
    {
        private readonly SseHub _hub;
        internal Subscription(SseHub hub, PairRef pair)
        {
            _hub = hub; Pair = pair;
            Channel = System.Threading.Channels.Channel.CreateBounded<Revision>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        }
        public PairRef Pair { get; }
        public Channel<Revision> Channel { get; }
        private readonly Lock _helloGate = new();
        private Revision? _hello;
        /// <summary>The revision sent to this stream as its hello; null until the endpoint has read it.</summary>
        public Revision? HelloRevision { get { lock (_helloGate) return _hello; } set { lock (_helloGate) _hello = value; } }
        private int _recheck;
        internal void RequestRecheck() => Interlocked.Exchange(ref _recheck, 1);
        /// <summary>True once per request: the stream must re-check its registry state now.</summary>
        public bool TakeRecheck() => Interlocked.Exchange(ref _recheck, 0) == 1;
        public void Dispose() => _hub.Remove(this);
    }
}

public sealed class DispatcherHealth
{
    private long _lastPollTicks;
    public void PollSucceeded(DateTime utc) => Interlocked.Exchange(ref _lastPollTicks, utc.Ticks);
    public DateTime? LastPollUtc => Interlocked.Read(ref _lastPollTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;
}

/// <summary>
/// ADR-0003 dispatcher, one per replica: wait for a signal, read the current revision through <see cref="IRevisionSource"/>; if it moved, read the
/// changes through <see cref="IChangeFeed"/>, compute the affected pairs and write the revision to the local streams. Every replica polls
/// independently, so delivery across replicas needs no inter-replica communication and a lost signal cannot lose a change.
/// </summary>
public sealed class ChangeDispatcher(IRevisionSource source, IChangeFeed feed, IChangeNotifier notifier, SseHub hub, DispatcherHealth health, IClock clock,
    ILogger<ChangeDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Revision? last = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var current = await source.GetCurrentRevisionAsync(ct);
                ApiMetrics.Polls.Add(1);
                health.PollSucceeded(clock.UtcNow);
                if (last is null)
                {
                    // First poll: nothing to diff against. Streams that connected earlier hold their hello revision, which may be older than
                    // `current`: announce the current revision to every stream that is not already at it, then diff from here on.
                    hub.PublishToBehind(current);
                    last = current;
                }
                else if (current != last)
                {
                    var impact = ChangeImpact.Everything();
                    IReadOnlyList<ChangeSet> changes = [];
                    var registryChanged = true;
                    if (current.Epoch == last.Value.Epoch && current.Number > last.Value.Number)
                    {
                        changes = await feed.GetChangesAsync(last.Value.Number, current.Number, ct);
                        impact = ChangeImpact.From(changes);
                        registryChanged = await feed.HasRegistryChangesAsync(last.Value.Number, current.Number, ct);
                    }
                    hub.Publish(current, impact);
                    if (registryChanged) hub.RequestRecheckAll(current);
                    var now = clock.UtcNow;
                    foreach (var cs in changes) ApiMetrics.DeliveryLatencyMs.Record(Math.Max(0, (now - cs.CreatedUtc).TotalMilliseconds));
                    last = current;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // Keep the last dispatched revision: the next successful poll re-reads the same range, so nothing is skipped.
                ApiMetrics.RefreshFailures.Add(1, new KeyValuePair<string, object?>("stage", "dispatch"));
                log.LogWarning("Revision poll failed ({ErrorType}); will retry.", e.GetType().Name);
            }

            try { await notifier.WaitForSignalAsync(ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
