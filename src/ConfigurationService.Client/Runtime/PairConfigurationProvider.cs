using Microsoft.Extensions.Configuration;

namespace ConfigurationService.Client.Runtime;

/// <summary>
/// The configuration provider of one pair. The first <see cref="Load"/> reads the first snapshot (and throws when it cannot); later
/// updates replace <see cref="ConfigurationProvider.Data"/> in one assignment and then signal the reload.
/// </summary>
internal sealed class PairConfigurationProvider(Action<PairConfigurationProvider> loadFirstSnapshot) : ConfigurationProvider, IConfigurationSource
{
    private bool _loaded;

    // The provider is its own source: a host that rebuilds its sources gets the same loaded provider again.
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public override void Load()
    {
        if (_loaded) return;
        loadFirstSnapshot(this);
        _loaded = true;
    }

    /// <summary>Replaces all values of the pair. A removed path is simply absent.</summary>
    public void Replace(IReadOnlyDictionary<string, string> values) =>
        Data = values.ToDictionary(p => p.Key, p => (string?)p.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>Fires the change token, so IConfiguration readers, IOptionsMonitor and OnChange see the new values together.</summary>
    public void Signal() => OnReload();
}
