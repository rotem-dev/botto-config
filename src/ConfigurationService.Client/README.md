# Botto.Config.Client

.NET 10 client for Configuration Service. It loads the settings of an application-tenant pair at startup, exposes them through
`IConfiguration` and `IOptionsMonitor<T>`, and keeps them current while the application runs. Changes normally arrive within five
seconds of being saved.

**The full manual is [docs/manual/client-manual.md](https://github.com/rotem-dev/botto-config/blob/main/docs/manual/client-manual.md)** (in the Configuration Service repository). It
covers installation, one pair and several pairs, typed options, the name rules, health checks, metrics, logging, outages,
revocation, secret reload, startup failure and troubleshooting. This page is only a short start.

## Install

The package is distributed as a local package file for now.

```
dotnet pack src/ConfigurationService.Client -c Release -o local-results/packages
```

Add that folder as a package source in your `NuGet.config`, and map the package id to it with `packageSourceMapping`, so that the id
resolves **only** from your folder. This matters: until you publish, nobody should be able to supply a package with this id from nuget.org.

The package id is `Botto.Config.Client`. The C# namespace and the assembly are still `ConfigurationService.Client`.

```xml
<packageSources>
  <clear />
  <add key="local" value="local-results/packages" />
  <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
</packageSources>
<packageSourceMapping>
  <packageSource key="local"><package pattern="Botto.Config.Client" /></packageSource>
  <packageSource key="nuget.org"><package pattern="*" /></packageSource>
</packageSourceMapping>
```

Then:

```
dotnet add package Botto.Config.Client --version 0.2.0
```

## Register one pair

```csharp
using ConfigurationService.Client;

var builder = WebApplication.CreateBuilder(args);       // or Host.CreateApplicationBuilder(args)

// Sources that supply the options below (environment, user secrets, a vault) must be added before this line.
builder.AddConfigurationService();                      // reads the section "ConfigurationService"

builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection("Billing"));
var app = builder.Build();
```

```json
{
  "ConfigurationService": {
    "ApiBaseUrl": "https://configuration.example.com",
    "Authority": "https://keycloak.example.com/auth/realms/my-realm",
    "ClientId": "billing-acme",
    "Scope": "configuration-api"
  }
}
```

Do not put the client secret in `appsettings.json`. Supply it through a configuration source, for example the environment variable
`ConfigurationService__ClientSecret`. A secret that must change while the application runs needs a source that reloads (not an
environment variable); see the manual, section "Rotating the client secret".

**Console application?** Add `Microsoft.Extensions.Hosting`, use `Host.CreateApplicationBuilder`, call `await host.StartAsync()` and
keep the program running to receive changes. The client does not work with a plain `new ConfigurationBuilder()`. The manual has a
complete program, section 4.

Read the settings with `IOptionsMonitor<T>` (and `OnChange`) to see updates. Several tenants in one host use
`AddConfigurationServicePair`. If the service cannot be reached at startup, the application does not start
(`ConfigurationServiceClientException`). While running, the last values stay in use during an outage.
