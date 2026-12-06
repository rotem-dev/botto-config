namespace ConfigurationService.Client;

/// <summary>
/// How one application-tenant pair connects to Configuration Service. Read from configuration at registration; afterwards only
/// <see cref="ClientSecret"/> follows configuration reloads while the host runs.
/// </summary>
public sealed class ConfigurationServiceClientOptions
{
    /// <summary>Address of the configuration API. Required; https unless the host is loopback.</summary>
    public Uri? ApiBaseUrl { get; set; }

    /// <summary>Keycloak realm URL. The token endpoint is <c>{Authority}/protocol/openid-connect/token</c>.</summary>
    public Uri? Authority { get; set; }

    /// <summary>Optional override of the token endpoint; https unless the host is loopback.</summary>
    public Uri? TokenEndpoint { get; set; }

    /// <summary>Client id of the pair's service account. Required.</summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Client secret of the pair's service account. Required; supply it through a configuration provider, never in committed files.
    /// While the host runs, a new value of this configuration key is used without a restart when its source raises a configuration reload.
    /// A secret set or changed in the <c>configure</c> delegate is not reloaded.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>Optional scope of the token request, for example <c>configuration-api</c>.</summary>
    public string? Scope { get; set; }

    /// <summary>How long startup waits for the first snapshot before it fails. 1 s to 10 min, default 30 s.</summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Polling interval while the change stream is down, and retry interval while degraded. 1 s to 60 s, default 5 s.</summary>
    public TimeSpan FallbackPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often a revoked pair tries to get access back, and how often a refused change stream is tried again while reads work.
    /// 10 s to 1 h, default 60 s.
    /// </summary>
    public TimeSpan RevokedRetryInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Timeout of one token or snapshot request. 1 s to 60 s, default 10 s.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    // Test hooks, not part of the public API.
    internal Func<HttpMessageHandler>? HandlerFactory { get; set; }
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
