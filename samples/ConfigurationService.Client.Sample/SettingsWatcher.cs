using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace ConfigurationService.Client.Sample;

/// <summary>The sample's own settings, under the names Sample.Greeting and Sample.MaxItems. They exist only for this demonstration.</summary>
public sealed class SampleOptions
{
    public string Greeting { get; set; } = "(not set)";
    public int MaxItems { get; set; } = 10;
}

/// <summary>
/// Logs what the client delivers. For the pair's settings it writes key names and the revision only; the only values written are the two
/// settings of <see cref="SampleOptions"/>.
/// </summary>
public sealed class SettingsWatcher(IConfigurationServicePairs pairs, IOptionsMonitor<SampleOptions> options, HealthCheckService health,
    ILogger<SettingsWatcher> log) : BackgroundService
{
    private const string Pair = "";   // the single host pair
    private readonly Lock _gate = new();
    private Dictionary<string, string> _seen = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configuration = pairs.GetConfiguration(Pair);
        _seen = Read(configuration);
        log.LogInformation("Loaded {Count} settings at revision {Revision}: {Keys}", _seen.Count, pairs.GetStatus(Pair).Revision, Join(_seen.Keys));
        LogSampleOptions(options.CurrentValue);

        using var keys = ChangeToken.OnChange(configuration.GetReloadToken, () => ReportChange(configuration));
        using var typed = options.OnChange(LogSampleOptions);

        string? last = null;
        var quiet = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var report = await health.CheckHealthAsync(stoppingToken);
            var status = pairs.GetStatus(Pair);
            var summary = $"health {report.Status}, state {status.State}, last error {status.LastError}, stream {(status.SseConnected ? "connected" : "down")}";
            if (summary != last || ++quiet >= 10)
            {
                log.LogInformation("{Summary}; serving {Count} settings at revision {Revision}; Sample:Greeting = {Greeting}",
                    summary, Read(configuration).Count, status.Revision, options.CurrentValue.Greeting);
                last = summary;
                quiet = 0;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }

    private void ReportChange(IConfiguration configuration)
    {
        lock (_gate)
        {
            var now = Read(configuration);
            var added = now.Keys.Except(_seen.Keys).ToList();
            var removed = _seen.Keys.Except(now.Keys).ToList();
            var changed = now.Where(p => _seen.TryGetValue(p.Key, out var old) && old != p.Value).Select(p => p.Key).ToList();
            _seen = now;
            log.LogInformation("OnChange at revision {Revision}: added [{Added}], changed [{Changed}], removed [{Removed}]",
                pairs.GetStatus(Pair).Revision, Join(added), Join(changed), Join(removed));
        }
    }

    private void LogSampleOptions(SampleOptions value) =>
        log.LogInformation("Sample options: Greeting = {Greeting}, MaxItems = {MaxItems}", value.Greeting, value.MaxItems);

    private static Dictionary<string, string> Read(IConfiguration configuration) =>
        configuration.AsEnumerable().Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!);

    private static string Join(IEnumerable<string> keys) => string.Join(", ", keys.Order(StringComparer.OrdinalIgnoreCase));
}
