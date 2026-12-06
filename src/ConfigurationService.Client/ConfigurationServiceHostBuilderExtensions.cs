using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace ConfigurationService.Client;

/// <summary>Registers application-tenant pairs of Configuration Service in a host.</summary>
public static class ConfigurationServiceHostBuilderExtensions
{
    private const string HealthCheckName = "configuration-service";

    /// <summary>
    /// Adds one pair to the host's own configuration (<c>builder.Configuration</c>). The first snapshot is loaded before this returns.
    /// Sources that supply the options, such as a secret store, must be added before this call.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="sectionPath">Configuration section with the <see cref="ConfigurationServiceClientOptions"/>.</param>
    /// <param name="configure">Optional changes to the options after they are read.</param>
    /// <returns>The host builder.</returns>
    /// <exception cref="ConfigurationServiceClientException">The first snapshot could not be loaded.</exception>
    /// <exception cref="InvalidOperationException">The options are invalid, or a pair was already registered in a way that cannot be combined.</exception>
    public static IHostApplicationBuilder AddConfigurationService(this IHostApplicationBuilder builder,
        string sectionPath = "ConfigurationService", Action<ConfigurationServiceClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var registry = PairRegistry.For(builder.Services);
        registry.CheckCanAdd(null);
        var runtime = CreateRuntime(builder, "", sectionPath, configure);
        IConfigurationBuilder host = builder.Configuration;
        try { host.Add(runtime.Provider); }
        catch
        {
            host.Sources.Remove(runtime.Provider);
            runtime.Dispose();
            throw;
        }
        // A view of this pair's settings only, over the same provider.
        Register(builder, registry, runtime, new ConfigurationRoot([runtime.Provider]), HealthCheckName);
        return builder;
    }

    /// <summary>
    /// Adds a named, isolated pair with its own configuration root. Nothing is added to <c>builder.Configuration</c>. The first snapshot is
    /// loaded before this returns. The configuration is also a keyed service with the pair name as key; keyed services and named options
    /// compare names case-sensitively, so use the exact registered name there.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="pairName">A label of 1 to 64 letters, digits, '-', '_' or '.'. It appears in logs, metrics and health checks.</param>
    /// <param name="sectionPath">Configuration section with the <see cref="ConfigurationServiceClientOptions"/> of this pair.</param>
    /// <param name="configure">Optional changes to the options after they are read.</param>
    /// <returns>A builder for the pair.</returns>
    /// <exception cref="ConfigurationServiceClientException">The first snapshot could not be loaded.</exception>
    /// <exception cref="InvalidOperationException">The options are invalid, or the pair cannot be combined with an earlier registration.</exception>
    public static ConfigurationServicePairBuilder AddConfigurationServicePair(this IHostApplicationBuilder builder,
        string pairName, string sectionPath, Action<ConfigurationServiceClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(pairName);
        var registry = PairRegistry.For(builder.Services);
        registry.CheckCanAdd(pairName);
        var runtime = CreateRuntime(builder, pairName, sectionPath, configure);
        IConfigurationRoot configuration;
        try { configuration = new ConfigurationBuilder().Add(runtime.Provider).Build(); }
        catch
        {
            runtime.Dispose();
            throw;
        }
        builder.Services.AddKeyedSingleton<IConfiguration>(pairName, configuration);
        Register(builder, registry, runtime, configuration, HealthCheckName + ":" + pairName);
        return new ConfigurationServicePairBuilder(pairName, configuration, builder.Services);
    }

    private static PairRuntime CreateRuntime(IHostApplicationBuilder builder, string pairName, string sectionPath, Action<ConfigurationServiceClientOptions>? configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
        var options = PairSettings.Read(builder.Configuration, sectionPath);
        var origin = OptionsOrigin.Capture(builder.Configuration, sectionPath);
        var configured = options.ClientSecret;
        configure?.Invoke(options);
        // The secret follows configuration reloads only when it came from configuration: one set or changed in code stays as it is.
        var reloads = configured is not null && string.Equals(configured, options.ClientSecret, StringComparison.Ordinal);
        return new PairRuntime(pairName, PairSettings.Create(options, sectionPath, reloads ? origin : null));
    }

    private static void Register(IHostApplicationBuilder builder, PairRegistry registry, PairRuntime runtime, IConfigurationRoot configuration, string healthCheck)
    {
        registry.Add(runtime, configuration);
        builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(healthCheck, _ => new PairHealthCheck(runtime), null, [HealthCheckName]));
    }
}

/// <summary>Access to one named pair at registration.</summary>
public sealed class ConfigurationServicePairBuilder
{
    private readonly IServiceCollection _services;

    internal ConfigurationServicePairBuilder(string pairName, IConfiguration configuration, IServiceCollection services)
    {
        PairName = pairName;
        Configuration = configuration;
        _services = services;
    }

    /// <summary>Name of the pair.</summary>
    public string PairName { get; }

    /// <summary>The settings of this pair only.</summary>
    public IConfiguration Configuration { get; }

    /// <summary>Binds named options from this pair: read them with <c>IOptionsMonitor&lt;T&gt;.Get(PairName)</c>.</summary>
    /// <typeparam name="T">Options class.</typeparam>
    /// <param name="sectionPath">Section of the pair's settings; null binds all of them.</param>
    /// <returns>This builder.</returns>
    public ConfigurationServicePairBuilder BindOptions<T>(string? sectionPath = null) where T : class
    {
        _services.Configure<T>(PairName, sectionPath is null ? Configuration : Configuration.GetSection(sectionPath));
        return this;
    }
}
