# Configuration Service: .NET client manual

For: .NET developers who want an application to read its settings from Configuration Service.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [Keycloak guide](keycloak-guide.md) |
[admin UI manual](admin-ui-manual.md)

The package is called `Botto.Config.Client`, version 0.2.0, for `net10.0`. It loads the settings of one application-tenant
pair when your application starts, puts them into the normal .NET `IConfiguration`, and keeps them current while the application
runs. A change that someone saves normally reaches the application within about 5 seconds. In the local test it took about 3 seconds.

## Contents

1. [What you need before you start](#1-what-you-need-before-you-start)
2. [Install](#2-install)
3. [Register one pair](#3-register-one-pair)
4. [Console applications and workers](#4-console-applications-and-workers)
5. [Several pairs in one host](#5-several-pairs-in-one-host)
6. [Options of the client](#6-options-of-the-client)
7. [Typed options and callbacks](#7-typed-options-and-callbacks)
8. [Reading values: one key, all keys, what changed](#8-reading-values-one-key-all-keys-what-changed)
9. [Setting names and how values appear](#9-setting-names-and-how-values-appear)
10. [Startup and startup failure](#10-startup-and-startup-failure)
11. [While running: outages](#11-while-running-outages)
12. [Revocation](#12-revocation)
13. [Rotating the client secret](#13-rotating-the-client-secret)
14. [Health checks](#14-health-checks)
15. [Metrics](#15-metrics)
16. [Logging](#16-logging)
17. [Azure Key Vault (add-on)](#17-azure-key-vault-add-on)
18. [Tests and local development without the service](#18-tests-and-local-development-without-the-service)
19. [Troubleshooting](#19-troubleshooting)
20. [Known limits](#20-known-limits)
21. [How the examples were checked](#21-how-the-examples-were-checked)

---

## 1. What you need before you start

Ask the person who runs the service (and the Keycloak administrator) for:

- The address of the configuration API, for example `https://configuration.example.com`.
- The address of the Keycloak realm, for example `https://keycloak.example.com/auth/realms/my-realm`.
- A **client** in Keycloak for your pair: a confidential client with "service account" turned on. A service account is a client
  that signs in as a program. Each application-tenant pair has its own client, for example `billing-acme`. The service
  must know this client (the registry, see the [service manual](service-manual.md)).
- The **client secret** of that client. Treat it like a password. Never put it in a file that goes into source control.

The Keycloak side is explained in the [Keycloak guide](keycloak-guide.md).

---

## 2. Install

The package is not on a public feed yet. If your team has put it on a feed (nuget.org, GitHub Packages or Azure DevOps Artifacts, as
the [publishing guide](publishing-nuget.md) describes), add that feed and go to step 3. Otherwise build it from this repository and use
the folder as a local package source:

1. In the Configuration Service repository, pack it:

   ```
   dotnet pack src/ConfigurationService.Client -c Release -o local-results/packages
   ```

   This creates `local-results/packages/Botto.Config.Client.0.2.0.nupkg`. The version comes from the `Version` line in
   `src/ConfigurationService.Client/ConfigurationService.Client.csproj`. There is no separate pack script. `local-results/` is
   ignored by git.

2. In your solution, add that folder as a package source in `NuGet.config`:

   ```xml
   <configuration>
     <packageSources>
       <clear />
       <add key="configuration-local" value="C:\path\to\ConfigurationService\local-results\packages" />
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
     </packageSources>
     <packageSourceMapping>
       <packageSource key="configuration-local"><package pattern="Botto.Config.Client" /></packageSource>
       <packageSource key="nuget.org"><package pattern="*" /></packageSource>
     </packageSourceMapping>
   </configuration>
   ```

   The `packageSourceMapping` makes NuGet take `Botto.Config.Client` **only** from your folder. Without it, anybody who uploads a
   package with this id to nuget.org could get their code into your build.

3. Add the package to your application:

   ```
   dotnet add package Botto.Config.Client --version 0.2.0
   ```

   The package id is Botto.Config.Client. The C# namespace and the assembly are still ConfigurationService.Client.

If you pack the same version number again, NuGet keeps using the copy in its cache. Delete the folder
`%USERPROFILE%\.nuget\packages\botto.config.client` (on Linux and macOS: `~/.nuget/packages/botto.config.client`) first.

The package depends only on `Microsoft.Extensions.*` packages. It has no Azure dependency.

If you work in this repository, you can also use a project reference instead of the package, as the sample does:
`samples/ConfigurationService.Client.Sample`.

---

## 3. Register one pair

Most applications serve one pair. Register it with `AddConfigurationService`:

```csharp
using ConfigurationService.Client;

var builder = WebApplication.CreateBuilder(args);       // a console app: see section 4

// Sources that supply the client options (environment, user secrets, a secret file, a vault)
// must be added before the next line.
builder.AddConfigurationService();                      // reads the section "ConfigurationService"

builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection("Billing"));
var app = builder.Build();
```

The options go in `appsettings.json`. The secret does not:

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

Give the client secret through any configuration source that is not committed:

```
ConfigurationService__ClientSecret=<client-secret>               # environment variable, for example from a Kubernetes secret
dotnet user-secrets set ConfigurationService:ClientSecret <client-secret>     # a developer machine
```

A running application picks up a new secret without a restart only if its source reloads. Environment variables never do. See
[section 13](#13-rotating-the-client-secret).

What `AddConfigurationService` does:

- It loads the first snapshot (the full set of settings of the pair) **before it returns**, so `builder.Configuration` already holds the
  values.
- The pair's values are added as the **last** configuration source. They override earlier sources such as `appsettings.json`. A source you add
  *after* this call overrides the service.
- When a setting is removed in the service, a value with the same name from an earlier source (for example `appsettings.json`) becomes
  visible again.

You can use another section name, or change options in code:

```csharp
builder.AddConfigurationService("Platform:Configuration", options => options.StartupTimeout = TimeSpan.FromSeconds(60));
```

A complete small application with typed options, a worker that listens for changes, a health endpoint and a secret file that reloads
is shown in [section 7](#7-typed-options-and-callbacks) and [section 14](#14-health-checks).

---

## 4. Console applications and workers

A console application uses the client the same way as a web application, but you must do three things that a web application does
for you.

**1. Use a host.** The client does not plug into a plain `new ConfigurationBuilder()`. It needs a host builder
(`Host.CreateApplicationBuilder`), because the host runs the background work that receives changes. The host builder is the normal
.NET way to build console applications and background services, and it is fine for production. A plain console project does not
reference it, so add the package:

```
dotnet add package Microsoft.Extensions.Hosting
```

**2. Start the host.** `AddConfigurationService` loads the first values. Only `StartAsync` (or `Run`/`RunAsync`) starts the change
stream. Without it, the values never change.

**3. Keep running if you want changes.** Changes can only reach a process that is still running. An application that reads its
values and exits does not need them: it gets fresh values each time it starts.

A complete program. It was run against the local stack (see [section 21](#21-how-the-examples-were-checked)):

```csharp
using ConfigurationService.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory      // finds appsettings.json next to the .exe, wherever it is started from
});

// 1. Sources that supply the client secret (a vault, a secret file) go here, BEFORE AddConfigurationService.

// 2. Load the settings. This waits until the first snapshot is loaded (up to StartupTimeout, 30 seconds).
try
{
    builder.AddConfigurationService();               // reads the section "ConfigurationService"
}
catch (Exception e) when (e is ConfigurationServiceClientException or InvalidOperationException)
{
    Console.Error.WriteLine(e.Message);              // safe to print: no values, tokens or secrets
    return 1;
}

// 3. Build and start the host. Starting it starts the change stream: without StartAsync, values never change.
using var host = builder.Build();
await host.StartAsync();

var configuration = host.Services.GetRequiredService<IConfiguration>();      // all sources together
var serviceOnly = host.Services.GetRequiredService<IConfigurationServicePairs>()
                               .GetConfiguration(Options.DefaultName);       // only the values from the service

// 4. Read one value. Read it again each time you need it; do not keep it in a field.
Console.WriteLine($"Sample:Greeting = {configuration["Sample:Greeting"] ?? "(not set)"}");

// 5. List everything the service sent.
foreach (var (key, value) in Snapshot(serviceOnly).OrderBy(kv => kv.Key))
    Console.WriteLine($"  {key} = {value}");

if (args.Contains("--once"))                         // a job that runs once and exits
{
    await host.StopAsync();
    return 0;
}

// 6. Be told what changed, with the old and the new value.
var previous = Snapshot(serviceOnly);
using var subscription = ChangeToken.OnChange(serviceOnly.GetReloadToken, () =>
{
    var current = Snapshot(serviceOnly);
    foreach (var key in previous.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase).Order())
    {
        previous.TryGetValue(key, out var oldValue);
        current.TryGetValue(key, out var newValue);
        if (oldValue is null) Console.WriteLine($"Added:   {key} = {newValue}");
        else if (newValue is null) Console.WriteLine($"Removed: {key} (was {oldValue})");
        else if (oldValue != newValue) Console.WriteLine($"Changed: {key}: {oldValue} -> {newValue}");
    }
    previous = current;
});

// 7. Keep running until Ctrl+C (or SIGTERM in a container), so that changes can arrive.
Console.WriteLine("Waiting for changes. Press Ctrl+C to stop.");
await host.WaitForShutdownAsync();
return 0;

static Dictionary<string, string> Snapshot(IConfiguration config) =>
    config.AsEnumerable()
          .Where(kv => kv.Value is not null)
          .ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.OrdinalIgnoreCase);
```

The project file needs both packages and must copy `appsettings.json` to the output folder:

```xml
<ItemGroup>
  <PackageReference Include="Botto.Config.Client" Version="0.2.0" />
  <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.0" />
</ItemGroup>
<ItemGroup>
  <None Update="appsettings.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

`appsettings.json` is the same as in [section 3](#3-register-one-pair). The client logs one Information line for every snapshot it
applies. In a console application these lines appear between your own output. To keep them but hide the other .NET lines:

```json
"Logging": { "LogLevel": { "Default": "Warning", "ConfigurationService.Client": "Information" } }
```

What it printed when `Sample.MaxItems` was changed from 20 to 21 and back in the admin API while it ran:

```
Waiting for changes. Press Ctrl+C to stop.
info: ConfigurationService.Client[0]
      Configuration pair '(host)': snapshot applied, revision ….2304, 1 changed paths.
Changed: Sample:MaxItems: 20 -> 21
info: ConfigurationService.Client[0]
      Configuration pair '(host)': snapshot applied, revision ….2305, 1 changed paths.
Changed: Sample:MaxItems: 21 -> 20
```

### Run once, or keep running?

| Your application | What to do |
|---|---|
| Runs once and exits (a scheduled job, a command-line tool) | Leave out step 6 and `WaitForShutdownAsync`. Call `await host.StopAsync()` before you exit. |
| Keeps running (a worker, a service, a container) | Keep steps 6 and 7. Read values again each time you need them, or use `IOptionsMonitor<T>` ([section 7](#7-typed-options-and-callbacks)). |
| A bigger worker with its own classes | Put the work in a `BackgroundService` and call `await host.RunAsync()`. The sample application does this: `samples/ConfigurationService.Client.Sample`. |

### What the host builder adds

`Host.CreateApplicationBuilder` reads more sources than a plain `ConfigurationBuilder`, in this order. A later source overrides an
earlier one, and the service values come after all of them ([section 3](#3-register-one-pair)):

1. `appsettings.json`, then `appsettings.{Environment}.json` if it exists (for example `appsettings.Production.json`).
2. User secrets, only when the environment is `Development` and the project has a `UserSecretsId`.
3. Environment variables, for example `ConfigurationService__ClientSecret` (two underscores mean `:`).
4. Command-line arguments in the form `--Key=Value`, only if you pass `Args`. Plain words such as `run` are ignored.

The environment comes from `DOTNET_ENVIRONMENT`. When it is not set, it is `Production`. If you want none of these sources, use
`Host.CreateEmptyApplicationBuilder(...)` and add your own. In most cases the defaults are what you want: environment variables are
the normal way to give settings to a container.

The host also handles Ctrl+C and the stop signal of Docker and Kubernetes (SIGTERM): `WaitForShutdownAsync` returns, and the client
closes its connection cleanly.

### Good to know

- `ContentRootPath = AppContext.BaseDirectory` makes the host find `appsettings.json` next to the program. Without it, the host looks
  in the current folder, which is wrong when you start the program from somewhere else (a scheduled task, a service).
- `AddConfigurationService` **blocks** until the first values are loaded, up to `StartupTimeout`. If the service cannot be reached, it
  throws, and the program above exits with code 1 ([section 10](#10-startup-and-startup-failure)).
- Your own existing code can stay. If you already build a `ConfigurationBuilder` (for example for Azure Key Vault), add the same sources
  to `builder.Configuration` instead, before `AddConfigurationService`. Then use `host.Services.GetRequiredService<IConfiguration>()`
  where you used the built configuration. [Section 17](#17-azure-key-vault-add-on) shows the vault.

---

## 5. Several pairs in one host

A host that serves several tenants registers one **named pair** for each. Every pair is fully separate: its own token, HTTP connection,
snapshot, `IConfiguration` and named options. Nothing is merged, and nothing is added to `builder.Configuration`.

```csharp
builder.AddConfigurationServicePair("acme", "Pairs:Acme").BindOptions<BillingOptions>("Billing");
builder.AddConfigurationServicePair("beta", "Pairs:Beta").BindOptions<BillingOptions>("Billing");
```

```json
{
  "Pairs": {
    "Acme": { "ApiBaseUrl": "https://configuration.example.com", "Authority": "https://keycloak.example.com/auth/realms/my-realm", "ClientId": "billing-acme" },
    "Beta": { "ApiBaseUrl": "https://configuration.example.com", "Authority": "https://keycloak.example.com/auth/realms/my-realm", "ClientId": "billing-beta" }
  }
}
```

Each pair has its own client secret, for example `Pairs__Acme__ClientSecret` and `Pairs__Beta__ClientSecret`.

Read a pair's settings in one of these ways:

```csharp
public sealed class Invoicer(
    IOptionsMonitor<BillingOptions> options,                 // options.Get("acme")
    [FromKeyedServices("acme")] IConfiguration acme,         // the pair's settings only
    IConfigurationServicePairs pairs)                        // pairs.Names, pairs.GetConfiguration("beta"), pairs.GetStatus("beta")
{
    public int AcmeTimeout => options.Get("acme").TimeoutSeconds;
    public string? Raw => acme["Billing:TimeoutSeconds"];
    public ConfigurationServicePairState BetaState => pairs.GetStatus("beta").State;
}
```

`BindOptions<T>()` without a section binds all settings of the pair. The object that `AddConfigurationServicePair` returns also has
`PairName` and `Configuration`.

Rules:

- A host uses **either** one `AddConfigurationService` call **or** any number of named pairs, never both. Mixing them, or calling
  `AddConfigurationService` twice, throws `InvalidOperationException`. This stops code that reads the host configuration from
  silently getting one tenant's values.
- A pair name has 1 to 64 characters (letters, digits, `-`, `_`, `.`) and must be unique in the host, ignoring case. It is a label:
  it appears in logs, health check names and metric tags. Do not use anything secret.
- `GetConfiguration` and `GetStatus` find a pair ignoring case. Keyed services (`[FromKeyedServices]`) and named options
  (`IOptionsMonitor<T>.Get`) are part of .NET and compare case-sensitively: use the exact registered name there. A name in
  another case finds no keyed service, and `Get` returns default options without an error.
- `IConfigurationServicePairs` also works with the single host pair. Its name is the empty string, and `GetConfiguration("")` holds
  only that pair's settings, not the rest of the host configuration.

---

## 6. Options of the client

These keys are read from the section you registered (`ConfigurationService` by default).

| Key | Required | Default | Allowed | Meaning |
|---|---|---|---|---|
| `ApiBaseUrl` | yes | | `https`; `http` only for a loopback host (`localhost`, `127.0.0.1`) | Address of the configuration API. A path prefix is kept. |
| `Authority` | yes, unless `TokenEndpoint` is set | | same as above | The Keycloak realm address. Tokens come from `{Authority}/protocol/openid-connect/token`. |
| `TokenEndpoint` | no | | same as above | Replaces the token address. |
| `ClientId` | yes | | | The pair's service-account client. |
| `ClientSecret` | yes | | | Its secret, from a secure configuration source. |
| `Scope` | no | | | Scope of the token request, for example `configuration-api`. |
| `StartupTimeout` | no | `00:00:30` | 1 second to 10 minutes | How long startup waits for the first snapshot. |
| `FallbackPollInterval` | no | `00:00:05` | 1 to 60 seconds | How often the client polls while the change stream is down, and how often it retries while degraded. |
| `RevokedRetryInterval` | no | `00:01:00` | 10 seconds to 1 hour | Retry time while access is refused. Also used when only the change stream is refused. |
| `RequestTimeout` | no | `00:00:10` | 1 to 60 seconds | Time for one token request or snapshot request. |

Durations use the form `hh:mm:ss`. The options are read once, at registration. A wrong option throws `InvalidOperationException`
that names the configuration key and never its value. After registration, only `ClientSecret` follows configuration reloads
([section 13](#13-rotating-the-client-secret)). A change to any other option needs a restart.

HTTP redirects are not followed, so give the final addresses. A token or snapshot answer larger than 64 MB is not read (it is
reported as `Network`).

On a Windows developer machine, use `http://127.0.0.1:port` and not `http://localhost:port` when the service listens on IPv4 only (as
Docker's published ports on `127.0.0.1` do). The first attempt on `::1` can cost about two seconds for each new connection.

---

## 7. Typed options and callbacks

Bind a class to a section of your settings and read it through `IOptionsMonitor<T>`. The example below was compiled, and it was run
against the local stack (the secret came from a JSON file; a change of `Billing.TimeoutSeconds` from 30 to 45 was seen by the
endpoint after a few seconds, and the `OnChange` line was logged).

```csharp
using ConfigurationService.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Sources that supply the client options (a secret file, a vault) must be added before the next line.
builder.Configuration.AddJsonFile("secrets/client.json", optional: true, reloadOnChange: true);

try
{
    builder.AddConfigurationService();                      // reads the section "ConfigurationService"
}
catch (ConfigurationServiceClientException e)
{
    Console.Error.WriteLine(e.Message);                     // safe to log: no values, tokens or secrets
    throw;
}

builder.Services.Configure<BillingOptions>(builder.Configuration.GetSection("Billing"));
builder.Services.AddHostedService<Worker>();

var app = builder.Build();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("configuration-service") });
app.MapGet("/timeout", (IOptionsMonitor<BillingOptions> options) => options.CurrentValue.TimeoutSeconds);
app.Run();

public sealed class BillingOptions
{
    public int TimeoutSeconds { get; set; } = 30;                // setting "Billing.TimeoutSeconds"
    public bool Enabled { get; set; }                            // "Billing.Enabled"
    public List<string> AllowedDomains { get; set; } = [];       // list "Billing.AllowedDomains"
    public Dictionary<string, int> Quotas { get; set; } = [];    // json object "Billing.Quotas"
}

public sealed class Worker : BackgroundService
{
    private readonly IDisposable? _subscription;
    private readonly IOptionsMonitor<BillingOptions> _options;

    public Worker(IOptionsMonitor<BillingOptions> options, ILogger<Worker> log)
    {
        _options = options;
        _subscription = options.OnChange((value, name) => log.LogInformation("Billing settings changed ({Pair})", name));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // read _options.CurrentValue whenever you need a value
        return Task.CompletedTask;
    }

    public override void Dispose() { _subscription?.Dispose(); base.Dispose(); }
}
```

For a named pair, use `options.Get("acme")`. `OnChange` receives the pair name as `name` (an empty string for the host pair).

What to expect:

- Use `IOptionsMonitor<T>` (or `IOptionsSnapshot<T>` for each web request) and `IConfiguration` to see updates. `IOptions<T>` is read once and never changes.
- Callbacks fire only when the effective settings of the pair really changed. A commit that concerns other pairs, or that gives the
  same values, fires nothing.
- A change of any setting of a pair fires the callbacks of **all** options bound to that pair, also for sections that did not change.
  Compare old and new values if that matters to you.
- A group save or a rollback in the service is one update. The callbacks see all of its changes together.
- Callbacks run on the client's background thread. Keep them short and start longer work elsewhere. If a callback throws, the
  new values stay in place and the client logs a warning with the exception type only.
- If a new value cannot be converted to your property type (for example text where a number is expected), reading those options
  throws until the setting or your class is fixed. Keep the types in the service and in your classes the same.
- You can also subscribe to raw changes with `ChangeToken.OnChange(configuration.GetReloadToken, ...)`.

A `Worker` without a web server can read the health state with `HealthCheckService` and the pair state with `IConfigurationServicePairs`
(the sample application does this: `samples/ConfigurationService.Client.Sample/SettingsWatcher.cs`).

---

## 8. Reading values: one key, all keys, what changed

Typed options ([section 7](#7-typed-options-and-callbacks)) are the best way for most code. When you want the raw keys and values,
use `IConfiguration`. The program in [section 4](#4-console-applications-and-workers) shows each of these in full.

### Two views

| View | How to get it | What it holds |
|---|---|---|
| The host configuration | `IConfiguration` from the services (or `builder.Configuration`) | The service values **and** `appsettings.json`, environment variables, a vault and every other source, merged |
| The pair's own configuration | `IConfigurationServicePairs.GetConfiguration(name)` | Only the values from the service |

The `name` is the pair name. With `AddConfigurationService` there is one pair and its name is the empty string; `Options.DefaultName`
is the same `""` and reads better. With named pairs ([section 5](#5-several-pairs-in-one-host)) use the name you registered, for
example `"acme"`. `IConfigurationServicePairs.Names` lists them.

Read a value from the host configuration when you want the value your application really uses (a local source after the service would
win). Use the pair's own configuration to see or list what the service sent.

### One value

```csharp
string? greeting = configuration["Sample:Greeting"];             // setting "Sample.Greeting"; null when it is not set
int maxItems = configuration.GetValue("Sample:MaxItems", 10);     // converted, with a default
```

In a key, every `.` of the setting name becomes `:` ([section 9](#9-setting-names-and-how-values-appear)). Read the value again each
time you need it. A value that you copied into a variable or field at start does not change.

### All values

```csharp
foreach (var (key, value) in serviceOnly.AsEnumerable().Where(kv => kv.Value is not null).OrderBy(kv => kv.Key))
    Console.WriteLine($"{key} = {value}");
```

`AsEnumerable()` also returns the sections themselves (for example `Sample`) with a null value; the `Where` removes them. A list or a
json value appears as several keys (`Mail:Domains:0`, `Mail:Domains:1`). Use `serviceOnly.GetSection("Billing").AsEnumerable()` for
one section only.

### What changed, from which value to which

The client tells you **that** something changed, not what. Keep a copy of the values and compare it with the new ones. This is
step 6 of the program in [section 4](#4-console-applications-and-workers):

```csharp
var previous = Snapshot(serviceOnly);
using var subscription = ChangeToken.OnChange(serviceOnly.GetReloadToken, () =>
{
    var current = Snapshot(serviceOnly);
    foreach (var key in previous.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase).Order())
    {
        previous.TryGetValue(key, out var oldValue);
        current.TryGetValue(key, out var newValue);
        if (oldValue is null) Console.WriteLine($"Added:   {key} = {newValue}");
        else if (newValue is null) Console.WriteLine($"Removed: {key} (was {oldValue})");
        else if (oldValue != newValue) Console.WriteLine($"Changed: {key}: {oldValue} -> {newValue}");
    }
    previous = current;
});

static Dictionary<string, string> Snapshot(IConfiguration config) =>
    config.AsEnumerable().Where(kv => kv.Value is not null)
          .ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.OrdinalIgnoreCase);
```

- Subscribe to the **pair's own** configuration, as here. Then only changes from the service are compared, and a key from a vault or a
  local file never shows up.
- The callback runs on the client's background thread, once for each update. A group save or a rollback is one update with all its changes.
- Keep the callback short. Do slow work (writing to a database, calling another service) elsewhere.
- Keys are compared ignoring case, like all .NET configuration.
- **Do not log values in production** if some settings hold passwords or other secrets. Log the key name only, for example
  `Changed: {key}`. The client itself never logs values.
- The subscription returns an `IDisposable`. Dispose it (here: `using var`) when you no longer want to be told.

For typed options, `IOptionsMonitor<T>.OnChange` gives you the new object only. Keep the previous `CurrentValue` yourself if you need
to compare.

---

## 9. Setting names and how values appear

### The name rules

These rules are enforced by the service when a key is created, so your application normally never sees a bad name.

- A name is parts separated by `.` or `:`. No part is empty. A name starts with a letter or digit and may contain letters, digits, `_`
  and `-`. At most 200 characters.
- Names are not case-sensitive, like all .NET configuration.
- Every `.` in a name becomes `:` in `IConfiguration`. `Http.TimeoutSeconds` is read as `Http:TimeoutSeconds` and binds to the
  property `TimeoutSeconds` of the section `Http`.
- Two names must not collide as paths: `Mail` and `Mail.From` cannot both exist, because `Mail` would be a value and a section
  at the same time. The service refuses such a name (`name_collision`).
- In a `json` value, a property name must not be empty, must not contain `:`, and two names must not differ only by case. The service
  refuses such a value (`invalid_property_name`). As a safety net the client rejects a whole snapshot that breaks these rules and
  keeps the last good one (it never applies part of a snapshot).

### What you get for each type

| Setting in the service | In `IConfiguration` |
|---|---|
| text `Greeting` = `"hello"` | `Greeting` = `hello` (unchanged; an empty text is present as `""`) |
| number `Http.TimeoutSeconds` = `30.0` | `Http:TimeoutSeconds` = `30` (invariant culture, no exponent, no trailing zeros) |
| boolean `Feature.On` = `true` | `Feature:On` = `true` |
| list `Mail.Domains` = `["a.example","b.example"]` | `Mail:Domains:0`, `Mail:Domains:1` |
| json `Mail.Quota` = `{"example.com":5,"servers":[{"port":25}]}` | `Mail:Quota:example.com` = `5`, `Mail:Quota:servers:0:port` = `25` |
| json scalar, for example `42` | one value at the setting's path |

A `.` inside a property name of a json value is kept. A number inside json that does not fit `decimal` keeps its original text. Bind
amounts to `decimal`.

### Empty and removed values

- An empty list, an empty json object, an empty json array and `null` are **missing**. There is no entry, and your option keeps its default.
  If a text must be empty, store `""`.
- A setting that is removed in the service (also a retired key) disappears from `IConfiguration`, and the callbacks fire. Options return
  to their defaults.
- The binder adds list items to the items a list already holds, so give list and dictionary properties an empty default, as in the
  example above.

### Do not define the same lists or dictionaries in local sources

.NET configuration is a flat set of keys, and each key is overridden on its own. A list is only the keys `Name:0`, `Name:1`, and so
on. A dictionary or json object is one key for each entry. Several sources are therefore **merged entry by entry**, not replaced as a
whole. With `Mail:Allow:0` = `local0` and `Mail:Allow:1` = `local1` in `appsettings.json`:

| List `Mail.Allow` in the service | Your application sees |
|---|---|
| `["remote"]` | `remote`, `local1` |
| `[]` (empty counts as missing) | `local0`, `local1` |

So a list that was shortened or emptied in the service can still hold local items, for example an allow list that you meant to clear.
Dictionaries behave the same way. Keep every list and dictionary that the service owns out of `appsettings.json`, environment variables
and other local sources of the host configuration. (A named pair's own configuration has no local sources.)

---

## 10. Startup and startup failure

The first snapshot is always read from the service. Nothing is cached on disk. Registration therefore **waits** until the snapshot is loaded:

- **Temporary failures** (network, timeouts, status 408, 429 or 5xx) are retried after 1, 2, 4 seconds, then every 5 seconds, up to
  `StartupTimeout` (30 seconds).
- A **definite refusal** (wrong secret, disabled client, access denied twice, the second time with a fresh token) fails at once.
- A snapshot that breaks the name or property rules fails at once. Any other unusable answer is retried until the timeout.

A failure throws `ConfigurationServiceClientException` with `PairName` and `Kind`, and the application does not start. This also
applies to an application that ran well before: it cannot start while the service is down. Plan restarts and scale-out with that
in mind.

Checked on the local stack with the API stopped: the sample application exited with code 1 after 30 seconds and printed

```
Configuration Service: the host pair could not load its first snapshot (Network): no snapshot within 30 s; last error: the snapshot request failed: network error (ConnectionError).
```

```csharp
try { builder.AddConfigurationService(); }
catch (ConfigurationServiceClientException e)
{
    Console.Error.WriteLine(e.Message);   // safe to log: no values, tokens or secrets
    throw;
}
```

`e.Kind` is one of the values in [section 19](#19-troubleshooting). The background work (change stream, polling, token renewal) starts and
stops with the host.

---

## 11. While running: outages

- The client listens to a **change stream** (server-sent events). When it is told about a new revision, it reads the new snapshot. Each
  time it reconnects it also checks the current revision, so changes made during a gap are not missed.
- If the stream is down, the client reconnects after 1 to 5 seconds. Meanwhile it polls every `FallbackPollInterval` (5 seconds), so a
  change arrives within about that time.
- If **only the change stream** is refused (401 or 403, also with a fresh token) while reading still works, the pair stays `Healthy` and
  keeps its token. It polls every `FallbackPollInterval`, tries the stream again only every `RevokedRetryInterval` (60 seconds), and logs the
  warning "change stream refused; polling instead". If reading is refused too, the pair is [revoked](#12-revocation). The stream also waits
  `RevokedRetryInterval` before its next try when its answer is not an event stream, has an unexpected status, or when it was refused and the
  fresh-token request or the repeated stream request then fails for a passing reason (for example 503). Polling delivers changes meanwhile.
- If **reading fails**, the **last valid values stay in use**. The pair reports `Degraded`, and the client keeps retrying every 5 seconds
  (or later, when the server sends `Retry-After`, at most 60 seconds). When the service returns, the client catches up by itself.
- A malformed snapshot, or one older than the values in use (same epoch, lower number), never replaces them. See
  [section 14](#14-health-checks) for what each does to the state. After a database restore the operator changes the revision epoch (the first of the two numbers of a revision; it stands for one "life" of the database), and
  the client accepts the new epoch.
- A restarted application cannot start during an outage ([section 10](#10-startup-and-startup-failure)).

Checked on the local stack with the sample application and the API container stopped, then started:

| Moment | What the sample showed |
|---|---|
| API stopped | `stream down`, values unchanged. |
| About 6 to 12 seconds later | Warning "refresh failed (Network: the snapshot request failed: network error (ConnectionError)). The last values stay in use; retrying." The health state was `Degraded`, the last error `Network`, and it kept serving all its settings at the same revision. |
| API started | Within about 15 seconds: `Healthy`, last error `None`, stream connected. |

The values are only kept in memory. They are not saved for the next start.

---

## 12. Revocation

When access is **definitely** refused, the pair becomes `Revoked`. That means: the token endpoint refuses the credentials, or the API
answers 401 or 403 twice, the second time with a fresh token. Then:

- no updates are applied, and the change stream and polling stop;
- the **last values stay in use**, with no time limit;
- the health check reports `Unhealthy`;
- every `RevokedRetryInterval` (60 seconds) the client asks for a fresh token and reads once. When that works, the pair is `Healthy` again
  and receives everything that changed meanwhile. A [new client secret](#13-rotating-the-client-secret) ends the wait at once.

If your application must not run on old values after a revocation, act on the health check or on `GetStatus(name).State`. The
package does not stop your application by itself.

Revocation is covered by the product's own automated tests. It was not repeated by hand for this manual.

---

## 13. Rotating the client secret

A running application takes a new client secret from its configuration. No restart is needed. The package can only follow a source
that **reloads**. It listens to the reload signal of the host configuration (`builder.Configuration`), looks at the key the pair was
registered with (`ConfigurationService:ClientSecret`, or `{sectionPath}:ClientSecret`), and about 2 seconds after the signal it
compares the value with the one in use.

### Which sources reload and which do not

| Source of the secret | Reloads? | How |
|---|---|---|
| JSON file (a secret file or a settings file) | **yes** | `AddJsonFile(..., reloadOnChange: true)` before `AddConfigurationService`. The default `appsettings.json` and user secrets already reload in the default host (but never put the secret in a committed `appsettings.json`). |
| Kubernetes secret **mounted as files** (recommended on Kubernetes) | **yes**; on Linux **only with** `DOTNET_USE_POLLING_FILE_WATCHER=true` | `AddKeyPerFile(..., reloadOnChange: true)`, no `subPath`, and that environment variable |
| Azure Key Vault configuration provider | **yes**, by polling | set `ReloadInterval` |
| Another configuration provider | only if it raises the configuration reload token | check its documentation |
| Environment variables, command line | **never** | .NET reads them once. A Kubernetes secret used through `env` or `envFrom` needs a pod restart (for example a rollout). Use mounted files instead. |
| The `configure` delegate in code | **no** | A secret that the delegate sets or changes stays as it is, without a warning. Nothing reloads for that pair, and changes to its other options are not reported either. |

Add the reloading source **before** `AddConfigurationService` or `AddConfigurationServicePair`. Make sure no later source or environment
variable defines the same key. As everywhere in .NET configuration, the last source that has a key wins, so an environment variable added
after your file would hide every new value of the file. (The default host adds environment variables before your own sources.)

**Define the client secret in one configuration source only.** Remove the key from every earlier source too. A leftover value, for
example a `ConfigurationService__ClientSecret` environment variable that the default host reads, is hidden only while the later source
has the key. When that source is deleted or broken, the leftover becomes active, and the client takes it as a new secret.

### Examples

**A JSON file** (checked: the sample application reloads its secret from such a file, and the example in section 7 was run with it):

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("secrets/client.json", optional: false, reloadOnChange: true);   // keep the file out of source control
builder.AddConfigurationService();
```

```json
{ "ConfigurationService": { "ClientSecret": "<client-secret>" } }
```

**A Kubernetes secret mounted as files.** In a web application (`Microsoft.NET.Sdk.Web`) the KeyPerFile provider is part of ASP.NET
Core. In a worker application (`Microsoft.NET.Sdk`), add the package `Microsoft.Extensions.Configuration.KeyPerFile` to your application.

```csharp
builder.Configuration.AddKeyPerFile("/run/secrets/configservice", optional: false, reloadOnChange: true);
builder.AddConfigurationService();
```

```yaml
# pod spec (extract)
containers:
  - name: app
    volumeMounts:
      - name: client-secret
        mountPath: /run/secrets/configservice      # the whole directory: no subPath
        readOnly: true
    env:
      - name: DOTNET_USE_POLLING_FILE_WATCHER      # required on Linux: without it, updated secret files are not noticed
        value: "true"
volumes:
  - name: client-secret
    secret:
      secretName: billing-configuration-client
      items:
        - key: client-secret
          path: ConfigurationService__ClientSecret  # the file name is the configuration key, with __ for :
```

- Do not mount the secret with `subPath`. Kubernetes never updates such a mount.
- **On Linux, `DOTNET_USE_POLLING_FILE_WATCHER=true` is required.** The kubelet updates the files by swapping a symbolic link
  (`..data`), and the normal file watcher of .NET does not notice that. ADR-0004 (an "architecture decision record", a short note of what was decided and why; see [docs/decisions](../decisions)) records a test: none of 3 updates was noticed without
  the variable, and all 3 with it. This test was not repeated for the manual (there is no cluster here).
- With polling, the files are checked every few seconds, so the pickup takes a little longer (3 to 8 seconds in that test) than the
  normal 2 seconds. Before that, the kubelet updates the files after its sync period (often up to about a minute).
- The file content is the secret. Do not add a line break at its end.
- For a named pair, name the file after its section, for example `Pairs__Acme__ClientSecret`.

**Azure Key Vault** (documentation only; the package has no Azure dependency, see [section 17](#17-azure-key-vault-add-on)):

```csharp
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;

builder.Configuration.AddAzureKeyVault(new Uri("https://my-vault.vault.azure.net/"), new DefaultAzureCredential(),
    new AzureKeyVaultConfigurationOptions { ReloadInterval = TimeSpan.FromMinutes(5) });
builder.AddConfigurationService();
```

A new vault secret arrives within that interval plus about 2 seconds. Without `ReloadInterval` the vault is read once.

### What the client does with a new value

- **A different value:** the cached token is dropped, and at once the client asks for a token with the new secret and reads (also when
  the pair is revoked; a server's `Retry-After` is still honoured). A change stream that is open stays until it reconnects.
- **A wrong value:** the token endpoint refuses it, so the pair is `Revoked` and `Unhealthy` within seconds. The right value ends this
  within seconds too.
- **Missing, empty or only spaces:** the previous secret stays in use, and one warning is logged until a value appears again. The
  same happens, with its own warning, when the configuration cannot be read.
- **A JSON file that cannot be parsed** (for example half written): the previous secret stays in use. .NET raises no reload for such a file, so
  nothing is logged at that moment. Saving a good file again is enough. If another configuration reload happens before a good file is saved,
  the "missing or empty" warning appears, because the broken file then supplies no value. The previous secret still stays in use (but see
  above about a value left in an earlier source).
- **The same value:** nothing happens.
- **Several pairs:** each follows its own key. A change for one pair does not touch the others.
- **The pair's own settings never count:** a setting stored in the service under a name such as `ConfigurationService.ClientSecret` is not
  used as the credential.
- **Other options** (`ApiBaseUrl`, `Authority`, `TokenEndpoint`, `ClientId`, `Scope`, the durations) are not reloaded. A change is
  reported once for each key and applies after a restart. For a pair whose secret is set in code, nothing is reloaded and such changes
  are not reported.

Startup is unchanged. The first snapshot is read with the secret that is present at registration, and a wrong one fails startup at once.

### Recommended order with Keycloak

1. Make the new secret in Keycloak (regenerate the secret of the client).
2. Update the secret source of the application.

Running pairs keep working for about 5 minutes (with 5-minute tokens). The old token is used until the server closes the change
stream at token expiry and the next token request is refused. A read that is needed shortly before that, when the token is due for
renewal, can end it a little sooner. If the new secret has not arrived by then, the pairs become `Revoked` (values kept, `Unhealthy`)
and recover about 2 seconds after it arrives (a few seconds with the polling file watcher). The other order is worse: if you update the
source first, the pairs become `Revoked` at once, because Keycloak does not know the new secret yet. They then recover only at the next
`RevokedRetryInterval`. If the health check is part of readiness, keep the time between the two steps short.

You can try a secret change without touching Keycloak with the sample application and a wrong dummy value in a secret file. Its README
shows how: [samples/ConfigurationService.Client.Sample/README.md](../../samples/ConfigurationService.Client.Sample/README.md).

---

## 14. Health checks

One check per pair is registered automatically, tagged `configuration-service`. Its name is `configuration-service` for the host pair and
`configuration-service:{pairName}` for named pairs.

| Pair state | Meaning | Health |
|---|---|---|
| `Starting` | no snapshot yet | Degraded |
| `Healthy` | the last read succeeded, or was only older than the values in use (see below) | Healthy |
| `Degraded` | the last read failed or the snapshot was unusable; values still served | Degraded |
| `Revoked` | access refused; values still served | Unhealthy |

An **older revision** (same epoch, lower number) is ignored and is not treated as a failure of the connection:

- the values and `revision` stay as they are;
- `lastError` becomes `OlderRevision` until the next successful read, and `cacheAgeSeconds` is not reset, so it keeps growing;
- the state does not change. A `Healthy` pair stays `Healthy` (the health check does **not** report it), and a `Degraded` pair stays
  `Degraded` (and keeps retrying). Only a `Revoked` pair becomes `Healthy`, because access works again;
- a warning is logged (at most once a minute) and `configuration_client.refreshes` counts `rejected`.

To be told about it, alert on `lastError`, the warning, or a growing `snapshot_age`. A change stream that alone is refused does not
change the state either; `sseConnected` is then false.

The check data holds `state`, `revision`, `cacheAgeSeconds` (time since the last successful read), `lastError` and `sseConnected`. It never
holds values, key names or credentials. You decide where to show it, for example in an ASP.NET Core readiness endpoint (this line is part of
the example in section 7, and it answered `Healthy` against the local stack):

```csharp
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("configuration-service") });
```

With the default status codes, `Degraded` answers 200 and `Unhealthy` answers 503. A revoked instance therefore leaves the load balancer,
while an instance that only has an outage stays. In a worker without HTTP, use `HealthCheckService` (see the sample application).

The pair state is also available in code:

```csharp
ConfigurationServicePairStatus status = pairs.GetStatus("");   // "" is the host pair
// status.State, status.Revision, status.CacheAge, status.LastError, status.SseConnected
```

---

## 15. Metrics

The meter is `ConfigurationService.Client`. For OpenTelemetry, call `AddMeter("ConfigurationService.Client")` (needs the OpenTelemetry
packages in your application; not compiled for this manual). The tag `pair` is the pair name, empty for the host pair.

| Instrument | Kind | Tags and values |
|---|---|---|
| `configuration_client.refreshes` | counter | `pair`; `trigger` = startup, sse, poll, reconnect, revoked_retry, secret_changed; `outcome` = applied, unchanged, not_modified, rejected, failed |
| `configuration_client.token_requests` | counter | `pair`; `outcome` = ok, transient, refused |
| `configuration_client.snapshot_age` | gauge | `pair`; seconds since the last successful read |
| `configuration_client.sse_connected` | gauge | `pair`; 0 or 1 |
| `configuration_client.state` | gauge | `pair`; 0 Starting, 1 Healthy, 2 Degraded, 3 Revoked |

Useful alerts: `state` = 3, or `snapshot_age` growing beyond a few minutes.

---

## 16. Logging

Logs use the category `ConfigurationService.Client`, from the moment the host starts. (Failures before that are the startup
exception.) The host pair is named `(host)` in log messages; its metric tag is empty.

| Level | What is logged | How often |
|---|---|---|
| Information | snapshot applied (revision and number of changed paths); access restored | each time |
| Information | client secret changed (with its generation: 1 is the value at registration, then 2, 3, ...); a new token is requested | each change |
| Information | the host configuration cannot be watched, so a changed secret applies after a restart (only with a custom host builder) | once, at start |
| Warning | client secret is missing or empty in configuration (with the key); the previous secret stays in use | once, until a value has been seen again |
| Warning | configuration could not be read (exception type only); the previous client secret stays in use | once, until a read works again |
| Warning | another option changed in configuration (with the key); it applies after a restart | once for each key |
| Warning | a temporary failure | when it begins, then at most once a minute; a successful read starts afresh |
| Warning | a rejected snapshot or an unexpected status, with the setting keys when known | for each new reason, the same one at most once a minute; a successful read starts afresh |
| Warning | an older revision was ignored, with both revisions | at most once a minute |
| Warning | change stream refused; polling instead (logged once a read shows that reading still works) | at most once every ten minutes |
| Warning | a change callback or options binding failed (exception type only) | each time |
| Error | access refused (revoked) | once for each revocation, and once more for each newer client secret that is refused too |
| Error | unexpected client error (exception type only) | each time |
| Debug | why the change stream is not connected | each time |

Setting values, option values, tokens, secrets and response bodies are never logged. To see the client's lines in your log, make sure the
category is not filtered out (the sample application shows them at `Information`).

---

## 17. Azure Key Vault (add-on)

The package has no Azure dependency. Because the secret comes from normal .NET configuration, the Key Vault configuration provider can
supply it. Add these packages **to your application**:

```
dotnet add package Azure.Extensions.AspNetCore.Configuration.Secrets
dotnet add package Azure.Identity
```

```csharp
using Azure.Identity;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddAzureKeyVault(new Uri("https://my-vault.vault.azure.net/"), new DefaultAzureCredential());
builder.AddConfigurationService();          // after the vault, so the secret is there
```

To follow a rotated secret, set `ReloadInterval` ([section 13](#13-rotating-the-client-secret)).

Name the vault secret after the configuration key, with `--` for `:`:

| Configuration key | Key Vault secret name |
|---|---|
| `ConfigurationService:ClientSecret` | `ConfigurationService--ClientSecret` |
| `Pairs:Acme:ClientSecret` | `Pairs--Acme--ClientSecret` |

This example is documentation only. It is not part of the package or its tests, and it was not compiled.

---

## 18. Tests and local development without the service

The client needs the service and Keycloak at startup ([section 10](#10-startup-and-startup-failure)). Your unit tests and, at times,
your own machine do not have them. The client puts its values into normal .NET configuration, so you can give the same keys from
another source instead.

**Unit tests.** Do not call `AddConfigurationService` in a unit test. Write your code against `IConfiguration` or `IOptions…<T>`, and
give it the values in memory:

```csharp
var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Billing:TimeoutSeconds"] = "45",
        ["Billing:AllowedDomains:0"] = "a.example",
    })
    .Build();
```

**Running without the service.** Add a switch of your own and register the client only when it is on:

```csharp
if (builder.Configuration.GetValue("UseConfigurationService", true))
    builder.AddConfigurationService();
```

Turn it off on your machine only, for example in `appsettings.Development.json` (which the host reads when `DOTNET_ENVIRONMENT` is
`Development`), and put the settings you need in the same file:

```json
{
  "UseConfigurationService": false,
  "Billing": { "TimeoutSeconds": 45 }
}
```

When the client is not registered, `IConfigurationServicePairs` and the health check are not registered either. Code that asks for them
with `GetRequiredService` fails, so use `GetService` and check for null there. Keep the switch on by default, as above, so that a
missing setting in production never turns the service off without anyone noticing.

**Integration tests against a real service.** Use a test pair with its own Keycloak client and secret, never a production one. The
[manuals start page](README.md) shows how to run the whole stack on a developer machine.

---

## 19. Troubleshooting

| What you see | Likely cause | What to do |
|---|---|---|
| `Host` or `HostApplicationBuilderSettings` is unknown (CS0103, CS0246) | a console project does not reference the host | `dotnet add package Microsoft.Extensions.Hosting` and `using Microsoft.Extensions.Hosting;` ([section 4](#4-console-applications-and-workers)) |
| `AddConfigurationService` is unknown on a `ConfigurationBuilder` | the client needs a host builder, not a plain configuration builder | use `Host.CreateApplicationBuilder` ([section 4](#4-console-applications-and-workers)) |
| A console application never sees changes | the host was not started, the program already exited, or the value was copied into a variable at start | call `StartAsync` or `RunAsync`, keep the program running, and read the value again when you need it ([section 4](#4-console-applications-and-workers)) |
| `InvalidOperationException` naming `ConfigurationService:ApiBaseUrl` or another option, although `appsettings.json` has it | the file is not next to the program, or the host looks in the current folder | copy the file to the output (`CopyToOutputDirectory`) and set `ContentRootPath = AppContext.BaseDirectory` |
| `InvalidOperationException` naming a configuration key | a missing or invalid option, or an `http` address that is not loopback | fix that key; check that its source is added before registration |
| Kind `TokenRefused` | wrong client id or secret, disabled client, or a scope that is not allowed | check the Keycloak client and the secret; a corrected secret in a reloading source is used within seconds, otherwise restart |
| A new secret in the source is not picked up (no "client secret changed" line) | the source does not reload (environment variable, command line, `reloadOnChange` off, `subPath` mount, mounted files on Linux without `DOTNET_USE_POLLING_FILE_WATCHER=true`, no `ReloadInterval`), a later source defines the same key, or the secret was set in code | see [section 13](#13-rotating-the-client-secret) |
| Warning "client secret is missing or empty in configuration" | the key was removed or emptied, or its source lost its content | restore the value; the previous secret is used meanwhile |
| Warning "configuration key ... changed; it applies after a restart" | an option other than the secret changed | restart the application to apply it |
| Kind `AccessDenied` | the service account is not registered or was deactivated, or the token has the wrong audience or scope | check the registry entry of the pair (admin UI, Registry) and the client scopes |
| Kind `Network` | DNS, connection or TLS problem (the message names the error). Also seen at startup when the API is down. | check the address, the network and the certificate chain |
| Kind `Timeout` | no answer within `RequestTimeout`, or status 408 | check the service and any proxies |
| Kind `ServerError` | status 5xx, or a token answer that cannot be used | check the service and Keycloak |
| Kind `TooManyRequests` | status 429 | reduce load; the client waits as asked |
| Kind `InvalidSnapshot`, a warning naming keys | stored data breaks the name or property rules (a service-side problem) | an administrator fixes or retires the named keys; running applications recover by themselves |
| Kind `InvalidSnapshot`, "unexpected status 404" or "not valid JSON" | wrong `ApiBaseUrl`, or a proxy answering in place of the API | check the address and the proxy |
| Kind `OlderRevision` | the server returned older data than the client holds, for example after a restore without a new epoch | the operator runs the API job `rotate-epoch` ([service manual](service-manual.md), section 5) |
| `sseConnected` is false while the state is `Healthy` | a proxy buffers or cuts the change stream; polling covers it | turn off response buffering for `/v1/runtime/changes`, and allow idle times above the 15 second heartbeat |
| Warning "change stream refused; polling instead" | something refuses `/v1/runtime/changes` only, often a proxy or gateway rule | allow the route with the same authorization as `/v1/runtime/configuration` |
| A list option keeps its default | the list is empty or not set | empty lists count as missing |
| A list or dictionary holds entries the service does not have | a local source defines the same list or dictionary | remove it from the local sources ([why](#9-setting-names-and-how-values-appear)) |
| An option does not change | it is read through `IOptions<T>`, or a later configuration source overrides the service | use `IOptionsMonitor<T>`; check the order of sources |
| A key that exists in the service is missing in the application | the key has no value at any of the four levels for your pair, or the key is retired | open the admin UI, select the pair, and look at where the value comes from ([service manual](service-manual.md), section 2) |
| `AddConfigurationService and AddConfigurationServicePair cannot be used in the same host` | both styles are used | use named pairs only |
| The application stops at start with exit code 1 and "could not load its first snapshot" | the service is not reachable, or the credentials are wrong | read the kind in the message; fix it; the application cannot start without the service |

---

## 20. Known limits

- **No offline start.** Nothing is saved on disk. An application cannot start while the service is down.
- **One pair, one client.** A host serves either one pair in its own configuration or several named pairs. Never both.
- **Only the secret reloads.** Other client options need a restart.
- **Environment variables never reload.** Use a file source for a secret that you want to rotate without a restart.
- **Revoked pairs keep old values.** There is no time limit. Act on the health check if that is not acceptable.
- **Lists and dictionaries merge with local sources** ([section 9](#9-setting-names-and-how-values-appear)).
- **Needs a host.** The client works with `Host.CreateApplicationBuilder` and `WebApplication.CreateBuilder`, not with a plain
  `ConfigurationBuilder` ([section 4](#4-console-applications-and-workers)).
- **Tells you that something changed, not what.** Compare old and new values yourself ([section 8](#8-reading-values-one-key-all-keys-what-changed)).
- **Not tested here:** a Kubernetes cluster, an Azure Key Vault, OpenTelemetry export, and a production environment. Publishing the
  package to a feed is described in the [publishing guide](publishing-nuget.md). For deployment, see
  [deploy/README.md](../../deploy/README.md).

---

## 21. How the examples were checked

On 2026-12-06, from this repository:

- The package was packed with `dotnet pack src/ConfigurationService.Client -c Release` (the output went to a scratch folder instead of
  `local-results/packages`; the result is the same file, now named `Botto.Config.Client.0.2.0.nupkg`).
- A scratch project that uses the package from that local folder (as in [section 2](#2-install)) was built. Its code is the example of
  section 7 (one pair, typed options, `OnChange`, health endpoint, a JSON secret file and a KeyPerFile source), and a second project
  with the code of section 5 (named pairs, keyed `IConfiguration`, `IConfigurationServicePairs`). Both built with 0 errors.
- The first project was **run** against the local stack as the pair billing/acme with the secret in a JSON file. It reported `Healthy`
  on `/health/ready`. A new value of `Billing.TimeoutSeconds` (30 to 45) appeared in `IOptionsMonitor` after a few seconds, and the `OnChange`
  line was logged.
- The sample application (`samples/ConfigurationService.Client.Sample`) was run for the outage and startup checks in sections 10 and 11.
- The second project (several pairs) was only built, not run: the local stack has one consumer client.
- The Key Vault example and the OpenTelemetry line were not compiled.

On 2026-12-07, for sections 4, 8 and 18:

- The package was packed again in the same way, and a new console project used it from a local folder with the `NuGet.config` of
  [section 2](#2-install) and the project file of section 4. The program of section 4 and the short examples of sections 8 and 18
  built with 0 warnings and 0 errors.
- The program was **run** against the local stack as the pair billing/acme, with the secret in the environment variable
  `ConfigurationService__ClientSecret`. With `--once` it printed `Sample:Greeting`, listed all values of the pair and exited with code 0.
  Without it, it kept running. `Sample.MaxItems` was changed from 20 to 21 and back to 20 through the admin API: both lines
  (`Changed: Sample:MaxItems: 20 -> 21` and `21 -> 20`) appeared within the 8 seconds the check waited after each change.
- Not tried by hand: stopping with Ctrl+C or SIGTERM (the check ended the process), Azure Key Vault, and the switch of section 18 at run time.
