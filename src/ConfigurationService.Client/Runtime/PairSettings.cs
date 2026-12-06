using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace ConfigurationService.Client.Runtime;

/// <summary>The validated, immutable settings of one pair. Error messages name configuration keys, never their values.</summary>
internal sealed class PairSettings
{
    public required Uri SnapshotUri { get; init; }
    public required Uri ChangesUri { get; init; }
    public required Uri TokenEndpoint { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public string? Scope { get; init; }
    public required TimeSpan StartupTimeout { get; init; }
    public required TimeSpan FallbackPollInterval { get; init; }
    public required TimeSpan RevokedRetryInterval { get; init; }
    public required TimeSpan RequestTimeout { get; init; }
    public required Func<HttpMessageHandler> HandlerFactory { get; init; }
    public required TimeProvider TimeProvider { get; init; }

    /// <summary>
    /// Where the options came from, so that the client secret can follow configuration reloads. Null when the secret was set in code;
    /// then nothing is reloaded.
    /// </summary>
    public OptionsOrigin? Origin { get; init; }

    public static ConfigurationServiceClientOptions Read(IConfiguration configuration, string sectionPath)
    {
        var section = configuration.GetSection(sectionPath);
        var options = new ConfigurationServiceClientOptions
        {
            ApiBaseUrl = ReadUri(section, sectionPath, nameof(ConfigurationServiceClientOptions.ApiBaseUrl)),
            Authority = ReadUri(section, sectionPath, nameof(ConfigurationServiceClientOptions.Authority)),
            TokenEndpoint = ReadUri(section, sectionPath, nameof(ConfigurationServiceClientOptions.TokenEndpoint)),
            ClientId = ReadText(section, nameof(ConfigurationServiceClientOptions.ClientId)),
            ClientSecret = ReadText(section, nameof(ConfigurationServiceClientOptions.ClientSecret)),
            Scope = ReadText(section, nameof(ConfigurationServiceClientOptions.Scope)),
        };
        if (ReadDuration(section, sectionPath, nameof(options.StartupTimeout)) is { } startup) options.StartupTimeout = startup;
        if (ReadDuration(section, sectionPath, nameof(options.FallbackPollInterval)) is { } poll) options.FallbackPollInterval = poll;
        if (ReadDuration(section, sectionPath, nameof(options.RevokedRetryInterval)) is { } revoked) options.RevokedRetryInterval = revoked;
        if (ReadDuration(section, sectionPath, nameof(options.RequestTimeout)) is { } request) options.RequestTimeout = request;
        return options;
    }

    public static PairSettings Create(ConfigurationServiceClientOptions options, string sectionPath, OptionsOrigin? origin = null)
    {
        var api = Secure(options.ApiBaseUrl ?? throw Required(sectionPath, nameof(options.ApiBaseUrl)), sectionPath, nameof(options.ApiBaseUrl));
        Uri token;
        if (options.TokenEndpoint is { } endpoint) token = Secure(endpoint, sectionPath, nameof(options.TokenEndpoint));
        else
        {
            var authority = Secure(options.Authority ?? throw Required(sectionPath, nameof(options.Authority)), sectionPath, nameof(options.Authority));
            token = Append(authority, "protocol/openid-connect/token");
        }
        if (string.IsNullOrWhiteSpace(options.ClientId)) throw Required(sectionPath, nameof(options.ClientId));
        if (string.IsNullOrWhiteSpace(options.ClientSecret)) throw Required(sectionPath, nameof(options.ClientSecret));

        return new PairSettings
        {
            SnapshotUri = Append(api, "v1/runtime/configuration"),
            ChangesUri = Append(api, "v1/runtime/changes"),
            TokenEndpoint = token,
            ClientId = options.ClientId,
            ClientSecret = options.ClientSecret,
            Scope = string.IsNullOrWhiteSpace(options.Scope) ? null : options.Scope,
            StartupTimeout = InRange(options.StartupTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10), sectionPath, nameof(options.StartupTimeout)),
            FallbackPollInterval = InRange(options.FallbackPollInterval, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), sectionPath, nameof(options.FallbackPollInterval)),
            RevokedRetryInterval = InRange(options.RevokedRetryInterval, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1), sectionPath, nameof(options.RevokedRetryInterval)),
            RequestTimeout = InRange(options.RequestTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), sectionPath, nameof(options.RequestTimeout)),
            HandlerFactory = options.HandlerFactory ?? DefaultHandler,
            TimeProvider = options.TimeProvider,
            Origin = origin,
        };
    }

    // Redirects are not followed: a redirected token request would send the client secret somewhere else.
    private static HttpMessageHandler DefaultHandler() =>
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false, UseCookies = false };

    private static Uri Append(Uri baseUri, string path) => new(baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/" + path);

    private static Uri Secure(Uri uri, string sectionPath, string name)
    {
        if (uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))) return uri;
        throw new InvalidOperationException($"Configuration key '{sectionPath}:{name}' must be an absolute https address (http only for a loopback host).");
    }

    private static TimeSpan InRange(TimeSpan value, TimeSpan min, TimeSpan max, string sectionPath, string name) =>
        value >= min && value <= max
            ? value
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Configuration key '{sectionPath}:{name}' must be between {min} and {max}."));

    private static InvalidOperationException Required(string sectionPath, string name) => new($"Configuration key '{sectionPath}:{name}' is required.");

    private static string? ReadText(IConfiguration section, string name) => string.IsNullOrWhiteSpace(section[name]) ? null : section[name];

    private static Uri? ReadUri(IConfiguration section, string sectionPath, string name)
    {
        if (ReadText(section, name) is not { } text) return null;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : throw new InvalidOperationException($"Configuration key '{sectionPath}:{name}' is not an absolute address.");
    }

    private static TimeSpan? ReadDuration(IConfiguration section, string sectionPath, string name)
    {
        if (ReadText(section, name) is not { } text) return null;
        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"Configuration key '{sectionPath}:{name}' is not a duration (hh:mm:ss).");
    }
}

/// <summary>
/// The host configuration a pair read its options from, with the raw option strings of the registration (ADR-0004, amendment on client
/// secret reload, rules 1, 2 and 6). Later reads skip every pair provider: the host pair's own settings live inside the host configuration
/// and must never replace the pair's credential.
/// </summary>
internal sealed class OptionsOrigin
{
    /// <summary>Every option except the secret. A change of one of these is only reported: it applies after a restart.</summary>
    private static readonly string[] FixedOptions =
    [
        nameof(ConfigurationServiceClientOptions.ApiBaseUrl), nameof(ConfigurationServiceClientOptions.Authority),
        nameof(ConfigurationServiceClientOptions.TokenEndpoint), nameof(ConfigurationServiceClientOptions.ClientId),
        nameof(ConfigurationServiceClientOptions.Scope), nameof(ConfigurationServiceClientOptions.StartupTimeout),
        nameof(ConfigurationServiceClientOptions.FallbackPollInterval), nameof(ConfigurationServiceClientOptions.RevokedRetryInterval),
        nameof(ConfigurationServiceClientOptions.RequestTimeout),
    ];

    private readonly (string Key, string? Value)[] _registered;

    private OptionsOrigin(IConfigurationRoot? root, string sectionPath)
    {
        Root = root;
        SecretKey = ConfigurationPath.Combine(sectionPath, nameof(ConfigurationServiceClientOptions.ClientSecret));
        _registered = root is null
            ? []
            : FixedOptions.Select(name => ConfigurationPath.Combine(sectionPath, name)).Select(key => (key, Read(root, key))).ToArray();
    }

    /// <summary>Null when the host configuration cannot be watched.</summary>
    public IConfigurationRoot? Root { get; }

    /// <summary>The configuration key of the client secret.</summary>
    public string SecretKey { get; }

    public static OptionsOrigin Capture(IConfiguration host, string sectionPath) => new(host as IConfigurationRoot, sectionPath);

    /// <summary>The current raw value of the secret key.</summary>
    public string? ReadSecret() => Read(Root!, SecretKey);

    /// <summary>The keys of the other options whose raw value is not the one of the registration.</summary>
    public IReadOnlyList<string> ChangedOptions() =>
        _registered.Where(o => !string.Equals(Read(Root!, o.Key), o.Value, StringComparison.Ordinal)).Select(o => o.Key).ToList();

    /// <summary>The value of a key as the configuration would give it without any pair provider: the last provider that has it wins.</summary>
    internal static string? Read(IConfigurationRoot root, string key)
    {
        foreach (var provider in root.Providers.Reverse())
        {
            if (provider is PairConfigurationProvider) continue;
            if (provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot chained })
            {
                // A chained configuration can hold a pair provider too. Like .NET, an empty value of a chain counts as absent.
                if (Read(chained, key) is { Length: > 0 } inner) return inner;
                continue;
            }
            if (provider.TryGet(key, out var value)) return value;
        }
        return null;
    }
}
