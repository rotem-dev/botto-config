using ConfigurationService.Client;
using ConfigurationService.Client.Sample;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "HH:mm:ss.fff'Z' ";
});

// The client secret is not in appsettings.json. Supply it as the environment variable ConfigurationService__ClientSecret (read once),
// or in a git-ignored JSON file that is reloaded while the sample runs, so that the secret can be rotated: --SecretFile=<path>
if (builder.Configuration["SecretFile"] is { Length: > 0 } secretFile)
{
    try { builder.Configuration.AddJsonFile(Path.GetFullPath(secretFile), optional: false, reloadOnChange: true); }
    catch (Exception e) when (e is IOException or InvalidDataException)
    {
        Console.Error.WriteLine($"The secret file could not be read ({e.GetType().Name}).");   // a parser message could quote the content
        return 1;
    }
}

try
{
    builder.AddConfigurationService();
}
catch (Exception e) when (e is ConfigurationServiceClientException or InvalidOperationException)
{
    Console.Error.WriteLine(e.Message);   // names keys and error kinds, never values or secrets
    return 1;
}

builder.Services.Configure<SampleOptions>(builder.Configuration.GetSection("Sample"));
builder.Services.AddHostedService<SettingsWatcher>();

await builder.Build().RunAsync();
return 0;
