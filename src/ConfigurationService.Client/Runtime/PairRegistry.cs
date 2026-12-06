using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ConfigurationService.Client.Runtime;

/// <summary>The pairs of one host. It owns their runtimes; the host's container disposes it.</summary>
internal sealed partial class PairRegistry : IConfigurationServicePairs, IDisposable
{
    // Ignoring case, as pair names are unique ignoring case. (Keyed services and named options of .NET compare case-sensitively.)
    private readonly Dictionary<string, (PairRuntime Runtime, IConfigurationRoot Configuration)> _pairs = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A[A-Za-z0-9._\-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PairName();

    public IReadOnlyCollection<string> Names => _pairs.Keys.ToArray();

    public IEnumerable<PairRuntime> Runtimes => _pairs.Values.Select(p => p.Runtime);

    public PairRuntime Runtime(string pairName) => Find(pairName).Runtime;

    public IConfiguration GetConfiguration(string pairName) => Find(pairName).Configuration;

    public ConfigurationServicePairStatus GetStatus(string pairName) => Find(pairName).Runtime.Status;

    private (PairRuntime Runtime, IConfigurationRoot Configuration) Find(string pairName)
    {
        ArgumentNullException.ThrowIfNull(pairName);
        return _pairs.TryGetValue(pairName, out var pair) ? pair : throw new KeyNotFoundException($"No configuration pair named '{pairName}' is registered.");
    }

    /// <summary>Checks a new registration before anything is loaded: one host pair, or any number of named pairs, never both.</summary>
    public void CheckCanAdd(string? pairName)
    {
        var hasHostPair = _pairs.ContainsKey("");
        if (pairName is null)
        {
            if (hasHostPair) throw new InvalidOperationException("AddConfigurationService was already called: the host configuration holds at most one pair.");
            if (_pairs.Count > 0) throw Mixed();
            return;
        }
        if (!PairName().IsMatch(pairName))
            throw new ArgumentException("A pair name has 1 to 64 characters: letters, digits, '-', '_' and '.'.", nameof(pairName));
        if (hasHostPair) throw Mixed();
        // ignoring case: health check names must differ by more than case
        if (_pairs.ContainsKey(pairName)) throw new InvalidOperationException($"A configuration pair named '{pairName}' is already registered.");
    }

    private static InvalidOperationException Mixed() => new(
        "AddConfigurationService and AddConfigurationServicePair cannot be used in the same host: code that reads the host configuration must not silently get one pair's values.");

    public void Add(PairRuntime runtime, IConfigurationRoot configuration) => _pairs.Add(runtime.Name, (runtime, configuration));

    /// <summary>The registry of a service collection, registered with its hosted service on first use.</summary>
    public static PairRegistry For(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(Holder))?.ImplementationInstance is Holder holder) return holder.Registry;
        var registry = new PairRegistry();
        services.AddSingleton(new Holder(registry));
        services.AddSingleton(_ => registry);   // through a factory, so the container disposes it
        services.AddSingleton<IConfigurationServicePairs>(sp => sp.GetRequiredService<PairRegistry>());
        services.AddSingleton<IHostedService, ConfigurationServiceHostedService>();
        return registry;
    }

    private sealed record Holder(PairRegistry Registry);

    public void Dispose()
    {
        foreach (var (runtime, configuration) in _pairs.Values)
        {
            (configuration as IDisposable)?.Dispose();
            runtime.Dispose();
        }
    }
}

/// <summary>Runs the background work of every pair while the host runs.</summary>
internal sealed class ConfigurationServiceHostedService(PairRegistry registry, IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(PairLog.Category) ?? NullLogger.Instance;
        foreach (var runtime in registry.Runtimes) runtime.Start(logger);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(registry.Runtimes.Select(r => r.StopAsync())).WaitAsync(cancellationToken);
}
