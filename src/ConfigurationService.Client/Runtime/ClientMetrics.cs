using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace ConfigurationService.Client.Runtime;

/// <summary>Meter <c>ConfigurationService.Client</c> (ADR-0004 (f)). Tags are the pair name and coarse codes only.</summary>
internal static class ClientMetrics
{
    public const string MeterName = "ConfigurationService.Client";

    // Weak keys: the gauges never keep a pair alive, also when its host is never built and so never disposes it.
    private static readonly ConditionalWeakTable<PairRuntime, object> Pairs = [];
    private static readonly object Marker = new();
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Refreshes = Meter.CreateCounter<long>("configuration_client.refreshes");
    private static readonly Counter<long> TokenRequests = Meter.CreateCounter<long>("configuration_client.token_requests");

    static ClientMetrics()
    {
        Meter.CreateObservableGauge("configuration_client.snapshot_age",
            () => Observe(s => s.CacheAge?.TotalSeconds), unit: "s", description: "Seconds since the last successful refresh.");
        Meter.CreateObservableGauge("configuration_client.sse_connected", () => Observe(s => s.SseConnected ? 1d : 0d));
        Meter.CreateObservableGauge("configuration_client.state", () => Observe(s => (int)s.State),
            description: "0 Starting, 1 Healthy, 2 Degraded, 3 Revoked.");
    }

    public static void Add(PairRuntime pair) => Pairs.AddOrUpdate(pair, Marker);

    public static void Remove(PairRuntime pair) => Pairs.Remove(pair);

    /// <summary>True while the gauges report the pair (used by tests).</summary>
    internal static bool Reports(PairRuntime pair) => Pairs.TryGetValue(pair, out _);

    public static void Refresh(string pair, string trigger, string outcome) =>
        Refreshes.Add(1, new("pair", pair), new("trigger", trigger), new("outcome", outcome));

    public static void TokenRequest(string pair, string outcome) => TokenRequests.Add(1, new("pair", pair), new("outcome", outcome));

    private static List<Measurement<double>> Observe(Func<ConfigurationServicePairStatus, double?> read)
    {
        var measurements = new List<Measurement<double>>();
        foreach (var (pair, _) in Pairs)
        {
            var status = pair.Status;
            if (read(status) is { } value) measurements.Add(new(value, new KeyValuePair<string, object?>("pair", status.PairName)));
        }
        return measurements;
    }
}
