using Microsoft.Extensions.Configuration;

namespace ConfigurationService.Client;

/// <summary>The pairs registered in this host.</summary>
public interface IConfigurationServicePairs
{
    /// <summary>Pair names; the single host pair is the empty string (<c>Options.DefaultName</c>).</summary>
    IReadOnlyCollection<string> Names { get; }

    /// <summary>The settings of one pair only.</summary>
    /// <param name="pairName">A name from <see cref="Names"/>, in any case.</param>
    IConfiguration GetConfiguration(string pairName);

    /// <summary>The current state of one pair.</summary>
    /// <param name="pairName">A name from <see cref="Names"/>, in any case.</param>
    ConfigurationServicePairStatus GetStatus(string pairName);
}

/// <summary>A point-in-time view of one pair. It never contains values, key names or credentials.</summary>
/// <param name="PairName">Name of the pair; empty for the host pair.</param>
/// <param name="State">State of the pair.</param>
/// <param name="Revision">Revision of the values in use, as <c>epoch.number</c>.</param>
/// <param name="LastSuccessUtc">Time of the last successful refresh.</param>
/// <param name="CacheAge">Time since the last successful refresh.</param>
/// <param name="LastError">Kind of the last failure; <see cref="ConfigurationServiceErrorKind.None"/> after a success.</param>
/// <param name="SseConnected">True while the change stream is connected.</param>
public sealed record ConfigurationServicePairStatus(string PairName, ConfigurationServicePairState State, string? Revision,
    DateTimeOffset? LastSuccessUtc, TimeSpan? CacheAge, ConfigurationServiceErrorKind LastError, bool SseConnected);

/// <summary>State of a pair.</summary>
public enum ConfigurationServicePairState
{
    /// <summary>The first snapshot is not loaded yet.</summary>
    Starting,

    /// <summary>The last refresh succeeded.</summary>
    Healthy,

    /// <summary>The last attempt failed transiently or a snapshot was rejected; the last valid values are served.</summary>
    Degraded,

    /// <summary>Access was definitely refused; updates are stopped, the last values are served, access is retried slowly.</summary>
    Revoked,
}

/// <summary>Why the last attempt failed.</summary>
public enum ConfigurationServiceErrorKind
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>The service could not be reached (network, DNS, connection or TLS).</summary>
    Network,

    /// <summary>A request did not finish in time.</summary>
    Timeout,

    /// <summary>The server answered with an error or with an answer that cannot be used.</summary>
    ServerError,

    /// <summary>The server asked the client to slow down.</summary>
    TooManyRequests,

    /// <summary>The API refused a fresh token (401 or 403).</summary>
    AccessDenied,

    /// <summary>The token endpoint refused the client credentials.</summary>
    TokenRefused,

    /// <summary>The snapshot could not be used.</summary>
    InvalidSnapshot,

    /// <summary>The snapshot was older than the values in use.</summary>
    OlderRevision,
}

/// <summary>The first snapshot of a pair could not be loaded, so startup fails.</summary>
public sealed class ConfigurationServiceClientException : Exception
{
    internal ConfigurationServiceClientException(string pairName, ConfigurationServiceErrorKind kind, string message) : base(message)
    {
        PairName = pairName;
        Kind = kind;
    }

    /// <summary>Name of the pair; empty for the host pair.</summary>
    public string PairName { get; }

    /// <summary>Why it failed.</summary>
    public ConfigurationServiceErrorKind Kind { get; }
}
