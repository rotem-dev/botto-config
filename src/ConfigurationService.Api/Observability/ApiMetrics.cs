using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace ConfigurationService.Api.Observability;

/// <summary>
/// Operational metrics (ADR-0003 Consequences, docs/01 "metrics and logs"): commits, refresh failures, delivery latency, authorization
/// failures. Tags are coarse reason codes only; never values, keys, tokens or tenant data.
/// </summary>
public static class ApiMetrics
{
    public const string MeterName = "ConfigurationService.Api";
    private static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> Commits = Meter.CreateCounter<long>("configuration.commits", description: "Committed change sets, definition and grant changes");
    public static readonly Counter<long> RefreshFailures = Meter.CreateCounter<long>("configuration.refresh_failures", description: "Failed revision polls, change reads or snapshot reads");
    public static readonly Counter<long> Polls = Meter.CreateCounter<long>("configuration.revision_polls");
    public static readonly Counter<long> NotifierSignals = Meter.CreateCounter<long>("configuration.notifier_signals");
    public static readonly Histogram<double> DeliveryLatencyMs = Meter.CreateHistogram<double>("configuration.delivery_latency", "ms", "Commit to dispatch of the invalidation, per replica");
    public static readonly Counter<long> AuthzFailures = Meter.CreateCounter<long>("configuration.authz_failures", description: "401/403 decisions by coarse reason");
    public static readonly UpDownCounter<long> SseConnections = Meter.CreateUpDownCounter<long>("configuration.sse_connections");
    public static readonly Counter<long> RegistrySyncRuns = Meter.CreateCounter<long>("configuration.registry_sync_runs");
    public static readonly Counter<long> RegexGuardFailures = Meter.CreateCounter<long>("configuration.regex_guard_failures", description: "Startups where the JSON Schema regex timeout could not be applied");
    public static readonly Counter<long> ReadinessFailures = Meter.CreateCounter<long>("configuration.readiness_failures", description: "Readiness probes answered 503, by reason");
}

/// <summary>Minimal Prometheus text exposition of every meter of this service (no extra dependency). Tags become labels.</summary>
public sealed class MetricsExporter : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Kind, Dictionary<string, double> Series)> _data = new();

    public MetricsExporter()
    {
        _listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name.StartsWith("ConfigurationService.", StringComparison.Ordinal)) l.EnableMeasurementEvents(inst);
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
        _listener.Start();
    }

    private static string Name(string n) => n.Replace('.', '_');

    private void Record<T>(Instrument inst, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags) where T : struct
    {
        var v = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        var label = string.Join(",", tags.ToArray().OrderBy(t => t.Key).Select(t => $"{Name(t.Key)}=\"{Escape(t.Value?.ToString() ?? "")}\""));
        var histogram = inst.GetType().Name.StartsWith("Histogram", StringComparison.Ordinal);
        lock (_gate)
        {
            var name = Name(inst.Name);
            var gauge = inst is ObservableInstrument<T>;
            if (!_data.TryGetValue(name, out var entry)) _data[name] = entry = (histogram ? "summary" : gauge ? "gauge" : "counter", new());
            void Add(string key, double d) => entry.Series[key] = entry.Series.GetValueOrDefault(key) + d;
            if (gauge) entry.Series[name + "{" + label + "}"] = v;   // a gauge is the latest observation, not a sum
            else if (histogram) { Add(name + "_sum{" + label + "}", v); Add(name + "_count{" + label + "}", 1); }
            else Add(name + "{" + label + "}", v);
        }
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    public string Render()
    {
        _listener.RecordObservableInstruments();   // gauges are polled at scrape time
        var sb = new StringBuilder();
        lock (_gate)
            foreach (var (name, (kind, series)) in _data.OrderBy(d => d.Key))
            {
                sb.Append("# TYPE ").Append(name).Append(' ').Append(kind).Append('\n');
                foreach (var (k, v) in series.OrderBy(s => s.Key)) sb.Append(k.Replace("{}", "")).Append(' ').Append(v.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            }
        return sb.ToString();
    }

    public void Dispose() => _listener.Dispose();
}
