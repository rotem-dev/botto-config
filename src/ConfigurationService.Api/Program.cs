using ConfigurationService.Api;
using ConfigurationService.Api.Jobs;

if (args.Contains("--job")) return await JobRunner.RunAsync(args);

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddConfigurationService();
var app = builder.Build();
app.UseConfigurationService();
app.Run();
return 0;

/// <summary>Entry point type, public for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
