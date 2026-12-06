using System.Text.Json;
using ConfigurationService.Client.Core;

namespace ConfigurationService.Client.Runtime;

/// <summary>What the change stream reports to its pair.</summary>
internal interface IChangeStreamSink
{
    /// <summary>The server accepted a (re)connection.</summary>
    void StreamOpened();

    /// <summary>A revision event arrived; null when its data could not be read.</summary>
    void StreamRevision(SnapshotRevision? announced);

    /// <summary>The API refused the stream also with a fresh token (not called when the token endpoint refused that token).</summary>
    void StreamDenied();

    /// <summary>The stream is not connected any more.</summary>
    void StreamClosed(string reason);
}

/// <summary>
/// Keeps the change stream open: reads events, ends silent streams and reconnects with jittered backoff (ADR-0004 (g)). After a definite
/// refusal, an unusable answer, or a transient failure that followed a refusal it waits <paramref name="refusedDelay"/> before the next
/// attempt; polling covers the gap.
/// </summary>
internal sealed class ChangeStream(ApiClient api, TimeProvider time, IChangeStreamSink sink, TimeSpan refusedDelay)
{
    /// <summary>Three missed heartbeats: no byte for this long ends the stream.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(45);

    /// <summary>Random between 1 s and min(5 s, 2^attempt s).</summary>
    public static TimeSpan ReconnectDelay(int attempt, double random)
    {
        var upper = Math.Min(5d, Math.Pow(2, Math.Min(attempt, 10)));
        return TimeSpan.FromSeconds(1 + random * (upper - 1));
    }

    private int _attempt;
    private volatile Task? _waitingFor;

    /// <summary>True while the stream waits for bytes or for its next attempt (used by tests with a fake clock).</summary>
    internal bool IsWaiting => _waitingFor is { IsCompleted: false };

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan? retryAfter = null;
            var refused = false;
            var slow = false;
            var reason = "the server closed the stream";
            using var idle = new CancellationTokenSource(IdleLimit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
            try { await ReadAsync(idle, linked.Token); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (ClientFailure failure)
            {
                retryAfter = failure.RetryAfter;
                reason = failure.Message;
                refused = failure.Class == FailureClass.Definite;
                // Only an API refusal means "reads may still work"; a refused separate token is found by the next token renewal.
                if (refused && failure.Kind == ConfigurationServiceErrorKind.AccessDenied) sink.StreamDenied();
                // A stream answer that is not usable, or a stream refusal followed by a failing token endpoint: retrying every few seconds
                // would only add load; polling delivers changes meanwhile.
                slow = refused || failure.Class == FailureClass.Rejected || failure.AfterStreamRefusal;
            }
            catch (Exception e) { reason = idle.IsCancellationRequested ? "nothing was received in time" : e.GetType().Name; }
            sink.StreamClosed(reason);

            var delay = ReconnectDelay(_attempt, Random.Shared.NextDouble());
            if (_attempt < int.MaxValue) _attempt++;
            if (retryAfter > delay) delay = retryAfter.Value;
            if (slow && refusedDelay > delay) delay = refusedDelay;
            var pause = Task.Delay(delay, time, ct);
            _waitingFor = pause;
            try { await pause; }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ReadAsync(CancellationTokenSource idle, CancellationToken ct)
    {
        using var response = await api.OpenStreamAsync(ct);
        sink.StreamOpened();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var parser = new SseParser();
        var buffer = new byte[4096];
        while (true)
        {
            var pending = stream.ReadAsync(buffer, ct).AsTask();
            _waitingFor = pending;
            var read = await pending;
            if (read <= 0) break;
            idle.CancelAfter(IdleLimit);
            foreach (var message in parser.Feed(buffer.AsSpan(0, read)))
            {
                if (message.Event != "revision") continue;
                _attempt = 0;   // the stream works: it delivered its hello (or a later) revision
                sink.StreamRevision(ReadRevision(message.Data));
            }
        }
    }

    private static SnapshotRevision? ReadRevision(string data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            return SnapshotRevision.TryRead(document.RootElement, out var revision) ? revision : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }
}
