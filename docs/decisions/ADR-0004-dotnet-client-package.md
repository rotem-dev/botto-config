> Note (2026-12-06): the NuGet package id is now Botto.Config.Client; the namespace and assembly stay ConfigurationService.Client. See docs/manual/publishing-nuget.md.

# ADR 0004 — .NET client package (ConfigurationService.Client)

- Status: Accepted
- Date: 2026-12-04
- Amended: 2026-12-04, client secret reload (Accepted, see [Amendment 2026-12-04: client secret reload](#amendment-2026-12-04-client-secret-reload))
- Decision owner: Project owner (Delivery Lead coordinating)
- Related issue, brief, or PR: docs/03-dotnet-client.md (requirements), docs/01-configuration-api.md, openapi/v1.yaml (runtime routes, key-definition create), ADR-0001 (names, Q8 type changes, Q10 retirement), ADR-0002 (consumer identity), ADR-0003 (snapshot, ETag, SSE)
- Supersedes / superseded by: none

## Context

docs/03 asks for a reusable .NET 10 package that loads a fresh snapshot at startup, keeps the last valid snapshot during outages, applies changes within 5 s through SSE, and exposes settings through `IConfiguration` and `IOptionsMonitor<T>`. Before the public contract is final it asks us to define: the mapping of typed snapshot values to .NET configuration paths, collections and objects, empty values, path collisions, removed values, credential handling, multiple pairs per host, and the difference between a definite authorization revocation and a transient outage.

Constraints from earlier decisions:
- Key names follow `^[A-Za-z0-9][A-Za-z0-9._:\-]{0,199}$`, are unique case-insensitively (`citext UNIQUE`), are immutable after creation and are never reused, also after retirement (ADR-0001 Q10). A definition's type can change through `PUT` when every stored value still passes (ADR-0001 Q8; for example `text` to `json`).
- Lists have element type `text`, `number` or `boolean` only; list items are never objects or null. `json` values are any JSON, at most 256 KiB and 32 levels deep. Numbers of `number` keys and of numeric list items always fit `decimal` (the validator parses them as `decimal`); numbers inside `json` values need not.
- Snapshot: `{ revision: { epoch, number }, values: [{ key, type, value }] }`, keys without a value are absent, ETag `W/"{epoch}.{number}"`, 304 on `If-None-Match`. SSE `event: revision` with the revision as data, a hello event on connect, a heartbeat comment every 15 s, the server closes the stream at token expiry and on deactivation (ADR-0003). A consumer whose service account is not (or no longer) active gets 403; an invalid or expired token gets 401 (ADR-0002).
- Keycloak access tokens live 5 minutes (docs/keycloak). Consumer clients use the client-credentials grant.

## Options considered

Name mapping: (A) `.` becomes `:` (chosen, owner 1); (B) keep names literally, so `Http.TimeoutSeconds` is one flat key that typed options cannot bind as a section.

Collision handling: (A) the API refuses names that would collide as .NET paths, and the client rejects a colliding snapshot as a safety net (chosen, owner 2); (B) the client resolves collisions by a precedence rule (silent, surprising); (C) the client drops the colliding keys (partial configuration, silent).

Lists and JSON: (A) split into sub-paths like `appsettings.json` does (chosen, owner 3); (B) one key with the raw JSON text (typed options cannot bind it).

Multiple pairs: (A) fully isolated pair clients, each with its own configuration root and named options (chosen, owner 8); (B) one merged configuration with tenant prefixes (rejected by docs/03: never merge tenants).

Credentials: (A) the client secret comes from normal .NET configuration, so any configuration provider (Azure Key Vault, Kubernetes secret as environment variable, user secrets) can supply it, and the package has no Azure dependency (chosen, owner 6); (B) built-in Key Vault support (adds Azure SDK dependencies to every consumer).

## Decision and rationale (Accepted 2026-12-04)

### Owner decisions accepted on 2026-12-04

1. **Name to path.** Every `.` in a setting name becomes `:`. `Http.TimeoutSeconds` is read as `Http:TimeoutSeconds`. A `:` already in a name stays.
2. **Name collisions.** The API refuses setting names that would collide as .NET paths (case-insensitive, `.` and `:` equivalent; exact rule below). The client is a safety net: it rejects a colliding snapshot and keeps the last good one.
3. **Lists and JSON values are split into sub-paths** so typed options bind: list items as `:0`, `:1`, ...; JSON object properties as sub-paths; arrays inside JSON indexed the same way.
4. **Empty list, empty JSON object and empty JSON array count as missing.** Typed options keep their defaults. This is documented in the package README.
5. **A removed setting disappears** from `IConfiguration`, and change callbacks fire.
6. **Client secret only from normal .NET configuration.** No Azure dependency in the package. The docs show the Azure Key Vault configuration provider as an add-on.
7. **Definite authorization revocation**: stop applying updates, report unhealthy through the health check, keep the last values. **Transient outage**: keep the last values, retry, recover.
8. **Multiple pairs per host, fully isolated**: own token, HTTP client, snapshot, configuration and named options. Never one merged configuration.
9. **Package** `ConfigurationService.Client`, version 0.1.0, target `net10.0` only. (Version 0.2.0 since the amendment on client secret reload.)
10. **Startup timeout** for the first snapshot: default 30 s, configurable. Startup fails after it.
11. **While SSE fails**, the client polls conditionally every 5 s until SSE works again.

### a) API name-collision rule (exact)

Normalized name: `norm(n)` = `n` with every `.` replaced by `:`, then upper-cased with the invariant culture (equivalent to comparing with `StringComparer.OrdinalIgnoreCase`, which is what .NET configuration uses; names are ASCII).

When a key definition is **created** with name `N`, then for every existing definition `E` (active **and** retired):
- `N` equal to `E` ignoring case: unchanged, `409 name_taken`.
- otherwise, `422 name_collision` (pointer `/name`) when any of these holds:
  1. `norm(N) == norm(E)` (for example `Http.Timeout` vs `http:timeout`);
  2. `norm(E)` starts with `norm(N) + ":"` (`N` would be a section above an existing key, for example `Mail` vs `Mail.From`);
  3. `norm(N)` starts with `norm(E) + ":"` (`N` would sit below an existing key, for example `Mail.From` vs `Mail`).

In words: **after mapping to .NET paths, no name may equal another or be a path prefix of another.** The message names the conflicting existing key only when the caller is an administrator (key-definition routes are administrator-only, so always) and never includes values.

Why this exact rule:
- **Type does not matter.** A `json` or `list` key produces sub-paths under its name, so any key below it collides with its content. A scalar key with keys below it is legal in `IConfiguration` (a section value plus children) but confusing, and binding a class to that section ignores the value. Also, a definition's type can change (Q8: for example `text` to `json`) and names are immutable, so a type-dependent rule could be broken later by a type change. A type-independent rule is checked once, at creation, and holds forever.
- **Retired names count.** Names are never reused (Q10), so a retired name keeps blocking its path family. This keeps the mental model simple ("a name reserves its path forever") and means rule checking never depends on retirement state.
- **Update needs no check**: the name is immutable on `PUT`, and the rule does not depend on type or validation.
- **Name format tightened (same code `invalid_name`):** segments between separators must not be empty, so a name may not contain `..`, `.:`, `:.` or `::` and may not end with `.` or `:`. Such names map to paths with empty segments that options binding cannot reach. New regex: `^[A-Za-z0-9][A-Za-z0-9_\-]*([.:][A-Za-z0-9_\-]+)*$`, length 1 to 200.
- **Concurrency:** `DefinitionService.CreateAsync` already checks under the writer lock (`AcquireNextRevisionAsync` serializes every writer, ADR-0001 guarantee 2), so two concurrent creates cannot both pass. The repository gets one provider-neutral read: `ListDefinitionNamesAsync()` (all definitions, including retired; a few hundred rows at most). The check itself is pure domain code (`NameCollisionRule`). No database index: an expression index can enforce rule 1 only, not prefixes, and would fail on existing retired data; the serialized writer is the guarantee.

### b) Property names inside JSON values

API validation for type `json` (a value rule in `ValueValidator`, so it applies to change sets, rollbacks and the Q8 stored-values check of a definition update). New code `invalid_property_name` (422, pointer to the object; rollbacks keep their generic 422 `ineligible` and updates count the value in `values_invalid`), when any object at any depth has:
- an empty property name;
- a property name that contains `:` (it would create an extra path level and could collide with a nested object);
- two property names that are equal ignoring case (`OrdinalIgnoreCase`), because .NET configuration is case-insensitive and one would hide the other.

A `.` inside a JSON property name is allowed and kept literally (`{"example.com": 5}` under key `Mail.Quota` becomes `Mail:Quota:example.com`). Only setting names convert `.` to `:`. This matches how `appsettings.json` treats property names and keeps dictionaries keyed by host names possible.

Lists cannot contain objects (element type is text, number or boolean), so the rule only concerns `json` values; arrays inside a `json` value are covered at every depth.

Client (safety net): the same three property-name checks run while flattening. Any violation, any duplicate flattened path, or any key pair breaking the name rule above makes the **whole snapshot unusable**: a running client keeps the last good snapshot, logs the offending key names (never values), counts a `rejected` refresh and reports Degraded; a starting client fails startup with `ConfigurationServiceClientException` (kind `InvalidSnapshot`) naming the keys. We do not drop single keys: a partial configuration could silently switch a feature to its default, and the accepted rule is coherent snapshots (docs/03 check 4). Because the API refuses these values and the migration in (e) removes existing ones, this path means a server bug, and fixing the data makes the next snapshot acceptable again without restarting running instances. A fresh instance can start again as soon as the data is fixed; this is the accepted startup-fail behaviour (owner decision 10).

### c) Value formatting (configuration strings)

All formatting uses `CultureInfo.InvariantCulture`, whatever the host's culture.

| Snapshot value | Configuration value |
|---|---|
| `text` | The string unchanged (no trimming). An empty string is a present key with value `""` (only empty lists/objects/arrays count as missing, owner decision 4). |
| `number` and numeric list items | Parsed as `decimal`, written in fixed-point without exponent and without trailing zeros: format `0.############################`. `30.0` becomes `30`, `-0` becomes `0`, `1.50` becomes `1.5`, `1e3` becomes `1000`. This always parses with `int`/`long`/`decimal`/`double` converters when the value fits the target type. |
| number inside a `json` value | Same as above when it fits `decimal`; otherwise (for example `1e400` or more than 28 to 29 significant digits) the raw JSON number text, unchanged, which binds to `double` or `string`. |
| `boolean`, boolean list items, booleans inside JSON | `true` / `false` (lowercase, as in JSON; `bool` binding is case-insensitive). |
| `list` | `Name:0`, `Name:1`, ... in order. Empty list: no entries (missing). |
| `json` object | One sub-path per property, recursively; empty object at any depth: no entries. |
| `json` array | `:0`, `:1`, ... at any depth; empty array at any depth: no entries. |
| `json` top-level scalar | One entry at the key's path, formatted as above. |
| JSON `null` (top level for nullable keys, or inside a JSON value) | No entry: treated as missing, typed options keep defaults. `null` and "not set" are the same to the application; a text setting that must be empty uses `""`. |

Large numbers: `number` keys are limited to `decimal` by the API validator; applications should bind amounts to `decimal` (exact) rather than `double`.

### d) Definite revocation versus transient failure, and recovery

Classification of one refresh attempt:

| Result | Class |
|---|---|
| Network error, DNS failure, connection refused, TLS handshake failure, request timeout (default 10 s) | Transient |
| HTTP 408, 429, 500 to 599 from the token endpoint or the API (honour `Retry-After` up to 60 s) | Transient |
| API 401: get a fresh token (bypassing the cache) and retry once. A second 401 with the fresh token | Definite |
| API 403: get a fresh token and retry once (the account may just have been re-bound). A second 403 | Definite |
| Token endpoint 400 or 401 (for example `invalid_client`, `unauthorized_client`, `invalid_scope`, disabled client, wrong secret), or any other token endpoint 4xx except 408 and 429 | Definite |
| API 200 whose body is not a valid snapshot, a snapshot that breaks the rules in (b), or an unexpected API status (for example 400 or 404) | Rejected snapshot: last good kept, Degraded, retried after `FallbackPollInterval` and on the next SSE event |

States per pair: `Starting`, `Healthy`, `Degraded` (the last attempt failed transiently or a snapshot was rejected; values still served), `Revoked` (definite failure; values still served).

- In `Revoked` the client stops SSE and the 5 s polling, applies no update, and reports **Unhealthy**. Every `RevokedRetryInterval` (default 60 s, allowed 10 s to 1 h) it requests a fresh token and makes one conditional GET. When that succeeds (200 or 304) the pair returns to `Healthy`, applies the snapshot through the normal validation (so changes made meanwhile arrive), and restarts SSE. Load is one token request and one GET per minute per revoked pair.
- At startup a definite failure fails immediately (no waiting for the full startup timeout); transient failures retry with 1, 2, 4, 5, 5 ... s backoff until the startup timeout, then fail.
- Health check results: `Healthy` = Healthy; `Degraded` = Degraded; `Revoked` = Unhealthy; `Starting` = Degraded. Data: state, revision (`epoch.number`), cache age in seconds, last error kind, SSE connected. Never values, key names, tokens, secrets or client ids.

### e) Existing stored data after the API change

No production data exists; only local dev data. A new forward-only migration `005_client_path_rules.sql` (PostgreSQL provider) **checks and fails with a clear message** when it finds:
- two **active** definitions that break the collision rule (1 to 3 in (a)); the message lists the name pairs and says: "retire one key of each pair, then run the migration again";
- stored values of **active** `json` definitions that break the property-name rule in (b) (checked with `jsonb_path_query(value, 'strict $.**')` and `jsonb_object_keys`); the message lists the key names and the number of failing scopes, never values.

It changes no data. Collisions that involve a retired definition and names with empty segments do not block: retired keys are not in snapshots, and empty-segment names do not break the client (they map to paths binding cannot reach, but nothing collides). After the migration passes once, the API rule prevents new cases.

Why fail instead of a non-blocking report: such data makes every snapshot of the affected pairs unusable for the client (fresh instances could not start). Failing the migration shows the problem at the one moment an operator is watching, before any client sees it, and retiring a key is an available fix that needs no database reset. Case-folding in SQL uses `lower()`; names are ASCII, so it matches .NET for names; for non-ASCII JSON property names the client remains the safety net.

### f) Public API surface

Package `ConfigurationService.Client` 0.1.0 (0.2.0 after the amendment below; no type or member changes), `net10.0`, namespace `ConfigurationService.Client`. Dependencies, Microsoft.Extensions only: `Configuration`, `Configuration.Binder`, `Options`, `Options.ConfigurationExtensions`, `DependencyInjection.Abstractions`, `Hosting.Abstractions`, `Logging.Abstractions`, `Diagnostics.HealthChecks`. HTTP, JSON, SSE and metrics use the base library (`HttpClient`, `System.Text.Json`, `System.Diagnostics.Metrics`, `TimeProvider`). No Azure, no IdentityModel packages.

```csharp
public sealed class ConfigurationServiceClientOptions
{
    public Uri? ApiBaseUrl { get; set; }                  // required; https unless the host is loopback
    public Uri? Authority { get; set; }                   // Keycloak realm URL; token endpoint = {Authority}/protocol/openid-connect/token
    public Uri? TokenEndpoint { get; set; }               // optional override of the token endpoint
    public string? ClientId { get; set; }                 // required: the pair's service-account client
    public string? ClientSecret { get; set; }             // required: from configuration (Key Vault provider, environment, user secrets)
    public string? Scope { get; set; }                    // optional, for example "configuration-api"
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);        // 1 s to 10 min
    public TimeSpan FallbackPollInterval { get; set; } = TimeSpan.FromSeconds(5);   // 1 s to 60 s, used while SSE is down
    public TimeSpan RevokedRetryInterval { get; set; } = TimeSpan.FromSeconds(60);  // 10 s to 1 h
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);        // 1 s to 60 s, token and snapshot requests
}

public static class ConfigurationServiceHostBuilderExtensions
{
    // Single pair, added to the host's own configuration (builder.Configuration). Options from section "ConfigurationService".
    public static IHostApplicationBuilder AddConfigurationService(this IHostApplicationBuilder builder,
        string sectionPath = "ConfigurationService", Action<ConfigurationServiceClientOptions>? configure = null);

    // Named, isolated pair with its own IConfigurationRoot. Never added to builder.Configuration.
    public static ConfigurationServicePairBuilder AddConfigurationServicePair(this IHostApplicationBuilder builder,
        string pairName, string sectionPath, Action<ConfigurationServiceClientOptions>? configure = null);
}

public sealed class ConfigurationServicePairBuilder
{
    public string PairName { get; }
    public IConfiguration Configuration { get; }          // this pair's settings only
    // services.Configure<T>(PairName, Configuration.GetSection(sectionPath)): IOptionsMonitor<T>.Get(PairName)
    public ConfigurationServicePairBuilder BindOptions<T>(string? sectionPath = null) where T : class;
}

public interface IConfigurationServicePairs
{
    IReadOnlyCollection<string> Names { get; }            // "" (Options.DefaultName) for the single host pair
    IConfiguration GetConfiguration(string pairName);
    ConfigurationServicePairStatus GetStatus(string pairName);
}

public sealed record ConfigurationServicePairStatus(string PairName, ConfigurationServicePairState State, string? Revision,
    DateTimeOffset? LastSuccessUtc, TimeSpan? CacheAge, ConfigurationServiceErrorKind LastError, bool SseConnected);
public enum ConfigurationServicePairState { Starting, Healthy, Degraded, Revoked }
public enum ConfigurationServiceErrorKind { None, Network, Timeout, ServerError, TooManyRequests, AccessDenied, TokenRefused, InvalidSnapshot, OlderRevision }

public sealed class ConfigurationServiceClientException : Exception   // startup failures only
{
    public string PairName { get; }
    public ConfigurationServiceErrorKind Kind { get; }
}
```

Rules:
- **Host configuration receives at most one pair, and only if the host uses no named pairs.** `AddConfigurationService` adds one provider to `builder.Configuration`; standard `services.Configure<T>(builder.Configuration.GetSection("Billing"))` and `IOptionsMonitor<T>.CurrentValue` work. A second `AddConfigurationService`, or mixing it with `AddConfigurationServicePair` in the same host, throws `InvalidOperationException` at registration. Reason: when a host serves several tenants, code that reads the host's `IConfiguration` must not silently get one tenant's values.
- **Named pairs:** each has its own `IConfigurationRoot`, token cache, `HttpClient` (own `SocketsHttpHandler`, `PooledConnectionLifetime` 5 min), snapshot and background loop. The pair's configuration is also registered as a keyed service: `[FromKeyedServices("acme")] IConfiguration`. Options use the pair name as the options name: `IOptionsMonitor<BillingOptions>.Get("acme")`; `OnChange((value, name) => ...)` receives the pair name. Pair names: 1 to 64 characters, letters, digits, `-`, `_`, `.`; unique per host; they are labels (they appear in health check names, metric tags and logs), so do not use secrets.
- **Startup:** the first snapshot is loaded synchronously at registration (inside `IConfigurationProvider.Load`) with the startup timeout, so `builder.Configuration` already holds the values before `Build()`. Options are read from the host configuration that exists at that moment, so the Key Vault provider (or any secret source) must be added before. After the host starts, only `ClientSecret` follows configuration reloads (see the amendment); every other option stays as read at registration. The background loop (SSE, polling, token renewal) is started and stopped by one hosted service; it runs only while the host runs.
- **Secrets:** `ClientSecret` is taken from configuration (for example `ConfigurationService:ClientSecret`, Key Vault secret name `ConfigurationService--ClientSecret`). Validation errors name the configuration key, never the value. The secret, tokens and setting values never appear in logs, exceptions, health data or metrics.
- **Health checks** are registered automatically (`services.AddHealthChecks().AddCheck`): name `configuration-service` for the host pair, `configuration-service:{pairName}` for named pairs, tag `configuration-service`. The application decides which endpoint (for example readiness) includes them.
- **Metrics:** meter `ConfigurationService.Client`. `configuration_client.refreshes` (counter; tags `pair`, `trigger` = startup|sse|poll|reconnect|revoked_retry|secret_changed (the last one since the amendment), `outcome` = applied|unchanged|not_modified|rejected|failed), `configuration_client.token_requests` (counter; `pair`, `outcome` = ok|transient|refused), `configuration_client.snapshot_age` (observable gauge, seconds since the last successful refresh), `configuration_client.sse_connected` (observable gauge 0/1), `configuration_client.state` (observable gauge 0 Starting, 1 Healthy, 2 Degraded, 3 Revoked). Tags never contain key names, values or tenant ids.
- **Logging:** category `ConfigurationService.Client`. The logger is attached when the host starts (startup failures before that surface as the exception). Information: snapshot applied (pair, revision, number of changed paths only). Warning: transient failure (first one, then at most once a minute while it lasts), snapshot rejected (pair, reason, key names). Error: revoked, and recovery from revoked at Information. Never values, response bodies, tokens or secrets.
- **Not in 0.1.0** (internal, test-only through `InternalsVisibleTo`): a custom `HttpMessageHandler` factory and a custom `TimeProvider`.

### g) Snapshot handling, swap, ETag and SSE

- **Fetch:** one fetch at a time per pair (single flight; later triggers coalesce into one follow-up fetch). `GET /v1/runtime/configuration` with `If-None-Match: W/"{epoch}.{number}"` of the held snapshot. 304: nothing changes except the last-success time (cache age resets).
- **Validation** of a 200 response before anything is visible: valid JSON; `revision.epoch` a UUID and `revision.number` an integer; `values` an array of `{ key, type, value }` with a known type; the value matches its type (number, boolean, string, list of the element kind, any JSON); the rules in (a) and (b) hold; flattening succeeds. Unknown extra properties are ignored (forward compatible).
- **Revision order:** same epoch and lower number: rejected as older (`OlderRevision`, kept last good, no state change beyond the counter). Same epoch and same number: treated as unchanged. Different epoch: accepted whatever the number (a restore, ADR-0003). Because fetches are single flight, an in-flight old-epoch response cannot overtake a newer one.
- **Atomic swap:** flatten into a new `Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase)`, compare with the current one (same set of keys compared ordinally, same values compared ordinally). Equal: update the revision only, no reload. Different: replace the provider's `Data` reference in one assignment, then call `OnReload()`, which fires the change token, so `IConfiguration` readers, `IOptionsMonitor<T>` and `OnChange` see the new state together. A group save or rollback is one revision and therefore one swap. Removed keys are simply absent in the new dictionary.
- **SSE:** `GET /v1/runtime/changes` with `Accept: text/event-stream`, the bearer token, `HttpCompletionOption.ResponseHeadersRead`, no request timeout. Parser per the SSE format: lines split on LF/CRLF, `event:`, `data:` (several lines joined with LF), `id:`, comment lines starting with `:` (heartbeats), dispatch on an empty line; unknown events ignored; `retry:` ignored. For `event: revision` with data `{epoch, number}`: same epoch and not newer than held: ignore; otherwise fetch. Malformed data: fetch (safe default). If a fetch returns a revision older than the event announced, fetch once more after 1 s.
- **On every (re)connect** the client fetches once (verify), independent of the hello event.
- **Liveness:** no byte (event or heartbeat) for 45 s (three heartbeats) ends the stream and reconnects.
- **Reconnect** delay: random between 1 s and `min(5 s, 2^attempt s)`; the attempt count resets after a hello event. A server close at token expiry is a normal reconnect with a fresh token.
- **Fallback polling:** while the stream is not connected, a conditional fetch every `FallbackPollInterval` (5 s). It stops when a stream delivers its hello event.
- **Token renewal:** client-credentials grant (form body, `client_id` and `client_secret` in the body, `scope` when set). Tokens are cached per pair and renewed when the remaining lifetime is below `max(30 s, 20 % of the lifetime)` (60 s for Keycloak's 5-minute tokens), single flight. A 401 forces renewal (see d).

### h) Testing strategy (docs/03 acceptance checks 1 to 5)

1. **Unit tests** `tests/ConfigurationService.Client.Tests` (xUnit, as the other test projects): a fake `HttpMessageHandler` scripting token, snapshot and SSE responses, and `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`, test project only). Cover: name mapping; every type and formatting row in (c) bound to typed options; empty and null as missing; collision and property-name rejection; older revision rejected, new epoch accepted, malformed snapshot rejected (check 3); 304; reload only on effective change (callback count); removed key disappears and fires; SSE parser (frames split across reads, multi-line data, comments, unknown events, CRLF); reconnect delays within 1 to 5 s; fallback polling every 5 s only while SSE is down; token renewal timing; classification table in (d) including the fresh-token retry; Revoked: no updates applied, Unhealthy, 60 s retry, recovery; startup timeout and immediate definite failure; mixing host pair and named pairs throws; two pairs never share token or values; a capture logger proves that a sentinel secret, token and value never reach logs, exception messages or health data.
2. **Integration tests against the real API in process:** a `Client/` folder inside the existing `tests/ConfigurationService.IntegrationTests` project (it already owns `ApiHost`, `PostgresFixture`, `World`, `TestIdentity`; a second project would have to copy or move them). The client reaches `ApiHost` through the test server handler; a small routing handler answers the token endpoint with `TestIdentity.Consumer(clientId)` tokens. Scenarios: check 1 healthy startup, and startup failure after the API is stopped even though an earlier instance ran; check 2 all types bind and a committed change is seen by `IOptionsMonitor<T>.OnChange` within 5 s (poll interval 1000 ms), deleted value disappears; check 3 a running client keeps values while the API host is stopped, catches up after a new `ApiHost` on the same database starts, and accepts a new epoch after `EpochRotation.RotateAsync`; check 4 two pairs (`sa-app1-t1`, `sa-app2-t2`) in one host get different values and named options, distinct tokens, a group save is observed as one coherent change, and deactivating one service account makes only that pair Unhealthy; name-collision and property-name 422 tests for the API rule.
3. **Sample app** `samples/ConfigurationService.Client.Sample` (generic host worker): registers the host pair, binds a typed options class, logs when options change, maps health. Manual check against the local docker dev stack and Keycloak: start the stack (`docker-compose.dev.yml`), dot-source the git-ignored `.env.secrets.ps1` in the same PowerShell session, set `$env:ConfigurationService__ClientSecret = $env:VERIFY_SERVICE_ACCOUNT_SECRET` (never echo it), run the sample with client `billing-acme` and the realm and API URLs from `scripts/run-local-checks.ps1`, change a value through Postman or the admin UI and see the change within 5 s; stop the API container and see the sample keep its values and report Degraded; start it again and see it catch up. Nothing secret is printed or committed.
4. **Check 5 (docs):** the package `README.md` (packed as the NuGet readme) covers installation, host registration, named pairs, typed options, callbacks, path mapping and empty values, outage and revocation behaviour, health, metrics, and the Key Vault add-on. A reviewer ticks each topic.
5. **Packing:** `dotnet pack src/ConfigurationService.Client -c Release -o local-results/packages` (git-ignored). Check the `.nupkg`: only `lib/net10.0`, version 0.1.0, dependencies only `Microsoft.Extensions.*`, readme included.

### i) Project layout

- `src/ConfigurationService.Client/ConfigurationService.Client.csproj`: `IsPackable` true, `PackageId` `ConfigurationService.Client`, `Version` 0.1.0, `GenerateDocumentationFile` true, `PackageReadmeFile` README.md, `InternalsVisibleTo` for the two test projects. No reference to the Domain or Api projects (the client must not pull server code; the few shared rules are re-implemented and covered by the same test cases).
- `tests/ConfigurationService.Client.Tests/` (unit, `IsPackable` false).
- `tests/ConfigurationService.IntegrationTests/Client/` (integration, existing project gains a reference to the client project).
- `samples/ConfigurationService.Client.Sample/` (`IsPackable` false).
- All added to `ConfigurationService.slnx` (new `/samples/` folder). The client project keeps `Directory.Build.props` settings (warnings as errors, nullable); `InvariantGlobalization` has no effect on consuming apps, so the code formats with the invariant culture explicitly.
- Packing is local only (`dotnet pack`).

### j) Implementation order and ownership

1. **backend-developer: API rule.** `DefinitionValidator` name regex (empty segments), `NameCollisionRule` and `ListDefinitionNamesAsync` (port, PostgreSQL and in-memory store), `name_collision` in `DefinitionService.CreateAsync` under the writer lock, `invalid_property_name` in `ValueValidator` for `json`, migration `005_client_path_rules.sql`, unit and integration tests, Postman negative request in folder "Key definitions" (keep `node postman/check-collection.js` green). openapi/v1.yaml is already updated by this ADR.
2. **backend-developer: client core** (pure code first): path mapping, flattening and formatting, snapshot validation, collision checks, effective-change comparison, with unit tests.
3. **backend-developer: client runtime:** token client, snapshot fetcher, SSE reader, state machine (Healthy, Degraded, Revoked), configuration provider and swap, registration extensions, hosted service, health checks, metrics, logging, with unit tests.
4. **backend-developer: integration tests** in `tests/ConfigurationService.IntegrationTests/Client/`.
5. **backend-developer: sample app and package README** (the README is the check 5 document).
6. **qa:** independent verification of docs/03 checks 1 to 5, including the local docker and Keycloak run with the sample.
7. **code-reviewer**, then Delivery Lead commits the result locally.

Steps 1 and 2 are independent (the client has its own safety net), but run them one after the other because only one writer works on the tree at a time.

### Verification criteria

- `dotnet build ConfigurationService.slnx` with no warnings; all existing tests still pass.
- API: creating `Mail.From` when `Mail` exists (or the reverse, or `Http:Timeout` next to `Http.Timeout`, also against a retired key) gives 422 `name_collision` with pointer `/name`; the same name in other case still gives 409 `name_taken`; names with empty segments give 422 `invalid_name`; a JSON value with an empty, `:`-containing or case-duplicate property name gives 422 `invalid_property_name` in change sets, a rollback that would restore it is refused (generic 422 `ineligible`), and a definition update to `json` counts such stored values as failing; migration 005 passes on a clean database and fails with the listed names on a seeded collision.
- Client unit tests cover every row of the tables in (c) and (d) and every bullet in (g).
- Client integration tests pass for checks 1 to 4, with the 5 s change test measured.
- The packed `.nupkg` is `ConfigurationService.Client` 0.1.0, `lib/net10.0` only, Microsoft.Extensions dependencies only.
- A log-capture test proves no secret, token or setting value appears in logs, exceptions, health data or metric tags.
- The sample run against the local stack shows a change within 5 s, values kept during an API stop, and catch-up after restart.

## Implementation notes (accepted deviations and additions, 2026-12-04)

- **Plain http** is accepted for loopback hosts only, also for `Authority` and `TokenEndpoint`, not just `ApiBaseUrl`.
- **Redirects are not followed**, so a token request can never carry the client secret to another address.
- **Startup retries:** every failure that is not definite and not a break of the path rules (also an unusable answer or an unexpected status) is retried until the startup timeout.
- **A refused change stream alone** (401 or 403, also with a fresh token) does not make the pair `Revoked`; a snapshot read decides. The stream-only retry token never replaces or clears the pair's shared token unless the API accepts it. While reads work, the client polls every `FallbackPollInterval`, tries the stream again every `RevokedRetryInterval` and warns "change stream refused; polling instead". The warning is written only for an API refusal (not when the token endpoint refuses the separate token; the next renewal finds that). The stream also waits `RevokedRetryInterval` when its answer is unusable (not an event stream, unexpected status) and when it was refused and the fresh-token request or the retried stream request then fails transiently, so none of these cases sends requests every few seconds.
- **Degraded** pairs retry every `FallbackPollInterval`, also while the stream is connected.
- **Warnings are throttled:** repeated transient failures, rejections and older revisions at most once a minute, a refused stream at most once every ten minutes.
- **An older revision** (g) leaves the state as (g) says and is recorded as `LastError` = `OlderRevision`; it now also logs a warning.
- **`GetConfiguration("")`** returns the host pair's settings only, not the host configuration. Name lookups on `IConfigurationServicePairs` ignore case; keyed services and named options need the exact registered name.
- **Tokens:** a response without `expires_in` counts as 60 s. The renewal margin of (g) is capped at half the lifetime, so a very short token is still reused.
- **Size limit:** a token or snapshot answer larger than 64 MB is not read; the change stream is bounded by its parser (64 KiB for a line or an event).
- **Options, including the secret, are read once** at registration, so a rotated client secret needs an application restart. *Superseded for `ClientSecret` by the amendment below (2026-12-04): the secret now follows configuration reloads while the host runs; all other options are still read once.*
- **Logs** name the host pair `(host)`; its metric tag stays empty.
- **Revocation error after a secret change** (amendment below): while a pair stays `Revoked`, the error is logged again when a newer secret generation is refused too, once for each such generation. Retries with the same secret log nothing more.

## Consequences

- Applications bind settings like `appsettings.json`: `Http.TimeoutSeconds` binds to `HttpOptions.TimeoutSeconds` under section `Http`; lists bind to arrays and `List<T>`; JSON binds to nested classes and dictionaries.
- Administrators can no longer create a key under a JSON or list key, or a key above existing keys, and cannot reuse a retired name's path family. Names are chosen once, so this is a small, permanent restriction that removes a whole class of confusing behaviour.
- JSON values cannot use `:` or empty property names, or property names that differ only by case.
- A server-side bug that produced an unusable snapshot stops updates for that pair (running instances keep the last good values) and stops new instances from starting until the data is fixed. This is deliberate: no silent partial configuration.
- During an SSE outage, changes arrive within the 5 s polling interval plus request time, so slightly above 5 s in the worst case; the 5 s target applies to normal conditions.
- A revoked pair keeps serving its last values indefinitely and reports Unhealthy; if the application wires the health check into readiness, the instance leaves the load balancer. That is the owner's choice (decision 7).
- No disk cache: a restarted instance always needs the service (docs/03 check 1).
- Follow-up work: the implementation steps in (j). Publishing the package to a feed is not part of this ADR; packing stays local.

## Open questions

None for the owner. All decisions (owner decisions 1 to 11 and items a to j above) are made.

## Amendment 2026-12-04: client secret reload

- Status: Accepted (2026-12-04)
- Decision owner: Project owner (Delivery Lead coordinating)
- Changes: owner decision 6 is extended; the implementation note "Options, including the secret, are read once" is superseded for `ClientSecret`; package version 0.2.0.

### Context

Until now every option, including `ClientSecret`, was read once at registration (rules in (f), implementation notes). A rotated secret needed an application restart. The owner decided that a running application picks up a new client secret without a restart. The secret still comes only from normal .NET configuration (owner decision 6); the package gains no Azure or other new dependency.

### Decision log

| Question | Options considered | Decision and reason |
|---|---|---|
| Where does a reload come from? | (A) the `IConfiguration` reload token of the host configuration the pair read its options from; (B) a package API such as `UpdateSecret(...)`; (C) built-in Key Vault or file watching | **A.** Every provider that reloads (JSON or secret file with `reloadOnChange`, key-per-file, Azure Key Vault with `ReloadInterval`, user secrets, custom providers) raises this token. No new public API, no new dependency. B can be added later if a real need appears. |
| Which options reload? | (A) `ClientSecret` only; (B) also `ClientId`, `Authority`, `TokenEndpoint`, `ApiBaseUrl`, `Scope`, durations | **A.** Changing `ClientId` changes the identity, and with it the tenant: a running pair would swap one tenant's settings for another's, against the isolation rule (owner decision 8). Changing `ApiBaseUrl` or `Authority` mixes revisions and ETags of different servers and lets a reloadable source redirect where the secret is sent (the reason redirects are not followed). Durations are harmless but add code for no real need. Other changes are ignored with one warning; they apply after a restart. |
| Cached token when the secret changes | (A) keep the token until normal renewal; (B) drop it and get a new token at once | **B.** It gives feedback within seconds: a wrong new secret shows as `TokenRefused` and Unhealthy while the operator is still watching, not up to 4 minutes later. It is one rule for every state (Healthy, Degraded, Revoked). Security does not decide it: Keycloak does not revoke issued tokens when a secret is regenerated, and a leaked secret lets an attacker get their own tokens, so dropping ours protects nothing; it costs one token request per change. |
| A definite failure that used an older secret | (A) Revoked as usual; (B) ignored when a newer secret exists, retry at once | **B**, with a secret generation number (below). |
| Missing or empty new value | (A) fail or revoke; (B) keep the last good secret and warn | **B.** A file being rewritten or a vault entry being replaced can be empty for a moment; the old secret may still be valid. |

### Rules

1. **Source and scope.** At registration the pair remembers the host configuration (`builder.Configuration`) and the key `{sectionPath}:ClientSecret`. The secret reload is **on** when the value used at registration came from that key: the `configure` delegate left `ClientSecret` unchanged (ordinal compare of the value before and after the delegate). When the delegate set or changed the secret, or the section had none, the secret comes from code and **nothing reloads** for that pair (documented; no warning, and changes of other options are not reported either).
2. **What is read (the chicken-and-egg rule).** The new value is read from the host configuration's providers **excluding every Configuration Service pair provider**: walk `IConfigurationRoot.Providers` from last to first, skip `PairConfigurationProvider` instances, and take the first provider whose `TryGet` finds the key. Reason: the host pair's own provider sits inside the host configuration, so a stored setting named `ConfigurationService.ClientSecret` (path `ConfigurationService:ClientSecret`) would otherwise replace the pair's own credential. Registration already avoids this, because the options are read before the pair's provider is added. If the host configuration is not an `IConfigurationRoot` (it always is for `HostApplicationBuilder` and `WebApplicationBuilder`, whose `ConfigurationManager` implements it), the reload is off and one Information message says so. Later sources added after registration count like any other source (last source wins, as everywhere in .NET configuration). Applications should define the secret in one source only: a leftover value in an earlier source (for example an environment variable) becomes active when the later source is deleted or cannot be parsed.
3. **When it runs.** Watching starts when the host starts (the hosted service starts the pair) and stops when the host stops or the pair is disposed. At start the pair compares once, so a change between registration and start is not lost. The startup load itself always uses the registration value: a wrong secret at startup still fails startup at once (owner decision 10 unchanged).
4. **Signals and debounce.** The pair subscribes with `ChangeToken.OnChange` to the reload token of the host configuration (a section's reload token is the root's token, so it fires for any provider, also for the host pair's own snapshot swaps). The callback does no I/O, takes no lock that the reload path can hold, and never throws: it only schedules one check `SecretCheckDelay` (2 s, internal constant, uses the pair's `TimeProvider`) after the first signal; signals during that window are absorbed. So a burst (file watchers often fire several events per save) becomes one check, and at most one check runs every 2 s per pair. A provider that throws during the read is caught, logged once as a warning without the message text of the provider, and the old secret stays.
5. **Compare.** The check compares the new raw value with the current secret by ordinal value, in memory only. The same value: nothing happens (no log, no request). A value that is null, empty or only white space: keep the current secret and log **one** warning ("client secret for pair X is missing or empty in configuration; the previous secret stays in use", with the configuration key name, never a value); no further warning until a non-empty value has been seen again. A different non-empty value: it becomes the current secret with the next **generation number** (1 at registration, then 2, 3, ...; a returning older value is a new generation too).
6. **Other options.** At registration the pair keeps the raw strings of its other option keys (`ApiBaseUrl`, `Authority`, `TokenEndpoint`, `ClientId`, `Scope`, the four durations), read the same way as rule 2. When a check finds one of them different, it logs one warning per key name for the life of the pair: "configuration key K changed for pair X; it applies after a restart". The value is never logged, the change is not applied, and an invalid new value causes no error.
7. **Isolation.** Each pair has its own watcher, key, current secret, generation and debounce timer. The reload token is shared by the host configuration, so every pair checks on a reload, but a pair whose own key did not change does nothing; one pair's change never touches another pair's token cache, state or requests. Two pairs that point to the same section see the same secret, which is the application's choice.
8. **Effect of a change** (any state): the token cache is dropped, and an immediate conditional read is queued with trigger `secret_changed` (it needs a token, so a new token is requested with the new secret). A pending server `Retry-After` (at most 60 s) is still honoured. In `Revoked` the wait for `RevokedRetryInterval` ends at once; this applies whatever caused the revocation (wrong secret, a secret revoked in Keycloak, or API 403), because a new secret is the most likely fix. Success: the pair returns to `Healthy` as today (Information "access restored"), applies changes made meanwhile through the normal validation, and restarts the change stream. A change stream that is open keeps its old token until it reconnects (the server closes it at token expiry); its next token comes from the cache.
9. **Generations against in-flight requests.** Each token request records the generation of the secret it sent. A token is cached only if its generation is still the current one (an older one may be used for the request that asked for it, but is not kept). Every `ClientFailure` raised by a token request or an API call made with such a token carries that generation. A **definite** failure (`TokenRefused`, `AccessDenied`) whose generation is older than the current one does **not** make the pair `Revoked` and does not log the revocation error; the queued `secret_changed` read decides instead. A definite failure with the current generation is handled as today: `Revoked`, Unhealthy, retry every `RevokedRetryInterval` or at once on the next secret change.
10. **No secret anywhere.** Old and new secrets never appear in logs, exception messages, health data, metrics or `ConfigurationServicePairStatus`. Logs say only: Information "client secret changed for pair X (generation N); requesting a new token", the missing-value warning of rule 5, the other-option warning of rule 6. Logs name configuration keys, never values. The metric `configuration_client.refreshes` gains the trigger value `secret_changed`; no new instrument.

### What an application must do so its secret source really reloads

The package can only follow a source that raises a reload. The README gets a section "Rotating the client secret":

| Source | Reloads? | How |
|---|---|---|
| Secret or settings JSON file | yes | `builder.Configuration.AddJsonFile("secrets/client.json", optional: false, reloadOnChange: true)` before `AddConfigurationService`. The default `appsettings.json` and user secrets already use `reloadOnChange` in the default host (do not put the secret in a committed `appsettings.json`). |
| Kubernetes secret **mounted as files** (recommended for Kubernetes) | yes | `builder.Configuration.AddKeyPerFile("/run/secrets/configservice", optional: false, reloadOnChange: true)` (package `Microsoft.Extensions.Configuration.KeyPerFile`, added by the application); file name `ConfigurationService__ClientSecret` maps to `ConfigurationService:ClientSecret`. Do not mount with `subPath` (such mounts are never updated). The kubelet updates the files after its sync period (often up to about a minute) through a symlink swap; on Linux `DOTNET_USE_POLLING_FILE_WATCHER=true` is required, because the .NET file watcher does not see the symlink swap (QA 2026-12-04: 0 of 3 updates without it, 3 of 3 with it; later 9 of 9 with it in 3 to 8 s, so expect a few seconds, up to about 10). |
| Azure Key Vault configuration provider (documentation only, no dependency) | yes, by polling | `AddAzureKeyVault(vaultUri, credential, new AzureKeyVaultConfigurationOptions { ReloadInterval = TimeSpan.FromMinutes(5) })`. The new secret arrives within that interval plus 2 s. |
| Environment variables, command line | **never** | .NET reads them once. A Kubernetes `env`/`envFrom` secret needs a pod restart (for example a rollout). Use mounted files instead. |
| `configure` delegate in code | no | See rule 1. |

Recommended rotation order with Keycloak: regenerate the secret in Keycloak first, then update the source. Running pairs keep using their old token for about 5 minutes with 5-minute tokens (until the server closes the stream at token expiry and the next token request is refused; a read that is due when the token is renewed can end it a little sooner) and then become `Revoked` (values kept, Unhealthy) if the new secret has not arrived yet; they recover within about 2 s of the new secret arriving. Updating the source first makes pairs `Revoked` at once (the new secret is refused until Keycloak has it) and they then recover at the next `RevokedRetryInterval`. If the health check is part of readiness, keep the gap between the two steps short.

### Public API and version

- No new types or members. `ConfigurationServiceClientOptions.ClientSecret` keeps its shape; the XML doc of the class ("Read from configuration at registration") and of `ClientSecret` say that the secret follows configuration reloads while the host runs.
- Behaviour changes: the secret can change at run time; a change causes an immediate token request and read; new log messages; new metric trigger value `secret_changed`.
- **Version 0.2.0**, not 0.1.1. Before 1.0, the minor number marks new features and behaviour changes and the patch number marks fixes only. This is a new feature that changes documented behaviour (the README said "restart after a rotation") and adds a metric tag value that dashboards may filter on. A distinct minor number also keeps locally packed 0.1.0 files apart from the new ones.

### Implementation order (backend-developer, then qa and code-reviewer)

1. `PairSettings`: keep the registration raw strings of the option keys and whether the secret reload is on (rule 1); a reader that skips pair providers (rule 2).
2. `TokenClient`: current credential `(Secret, Generation)` swapped atomically; tokens and token-endpoint failures carry the generation; cache only the current generation (rule 9). `ApiClient`: API failures carry the generation of the token used.
3. `PairRuntime`: `SecretChanged()` drops the token cache, queues `secret_changed`, ends the revoked wait; `Fail()` ignores a definite failure of an older generation (rule 9).
4. New internal `SecretWatcher` per pair: subscribe at `Start`, one check at start, 2 s coalescing, compare, warnings (rules 3 to 7); disposed on stop and dispose; never throws from the callback.
5. `PairLog` messages and the metric trigger value (rule 10).
6. Unit tests, then integration tests (below).
7. README: replace "Options are read once ... restart" and the `TokenRefused` troubleshooting advice, add "Rotating the client secret" (table above, rotation order), list `secret_changed` under metrics and the new log lines under logging; update the XML docs; csproj `Version` 0.2.0.
8. qa runs the verification below, including the real-stack check; code-reviewer reviews; commit locally.

### Verification criteria

Unit tests (`tests/ConfigurationService.Client.Tests`, fake handler and `FakeTimeProvider`, a small reloadable in-memory configuration provider that can set or remove a key and raise `OnReload`):
1. A changed secret is used by the next token request after the 2 s delay; the cache was dropped; one Information log with generation 2; a read with trigger `secret_changed` is counted.
2. The same value again: no token request, no log.
3. Empty, white-space or removed key: the old secret keeps working; exactly one warning over many signals; a later valid value is applied.
4. Ten signals within 2 s give one check and one token request.
5. `Revoked` after `TokenRefused` (wrong secret): a corrected secret leads to a token request and a conditional read at once (long before `RevokedRetryInterval`), state `Healthy`, "access restored" logged, change stream started again. The same after `Revoked` from API 403.
6. In-flight: a token request with secret generation 1 is held by the fake; the secret changes; the request is then refused with 401: the pair is not `Revoked`, no revocation error is logged, and the next request uses generation 2. An old-generation token that succeeds late is not cached.
7. Healthy pair, wrong new secret: `Revoked` and Unhealthy at once, one error logged; correct secret afterwards: recovery at once.
8. `ClientId` or `ApiBaseUrl` changed: ignored, one warning per key name without the value, requests still go to the old address with the old id.
9. Secret set by the `configure` delegate: changes in configuration have no effect.
10. Two named pairs: changing pair A's key causes no token request, cache change or state change in pair B.
11. Host pair: its own snapshot swaps cause no token request; a stored setting `ConfigurationService.ClientSecret` in the snapshot is never used as the secret.
12. After `StopAsync` or `Dispose`, reload signals do nothing (no timer, no exception); a provider that throws during the read is caught and the old secret stays.
13. The log-capture sentinel test includes an old and a new sentinel secret: neither appears in logs, exception messages, health data, status or metric tags.

Integration tests (`tests/ConfigurationService.IntegrationTests/Client`, real API in process): the fake token router accepts one configurable valid secret per client id and gives short-lived tokens. (a) Start with S1; the router switches to S2; once the pair is `Revoked`, the test sets S2 in a reloadable source: `Healthy` within 5 s and a committed change then reaches `OnChange` within 5 s. (b) A wrong S3 then the right secret: `Revoked`, then recovery at once. (c) The same flow once through a real JSON file with `reloadOnChange` in a temporary folder (the test project may reference `Microsoft.Extensions.Configuration.Json`; the client package gains no dependency). (d) Two pairs: only the changed pair is affected.

Real-stack check (qa, manual, with the sample): **never change a real Keycloak secret.** Run the sample against the local docker stack with its secret in a git-ignored JSON file with `reloadOnChange` (written from `$env:VERIFY_SERVICE_ACCOUNT_SECRET`, never echoed). Write a dummy wrong value into the file: within a few seconds the pair is Unhealthy with `TokenRefused`. Write the right value back: `Healthy` again within a few seconds, and a change made in the admin UI meanwhile arrives. Check that neither value appears in the output. Delete the file afterwards.

Packing: the `.nupkg` is version 0.2.0 with the same dependency list as before.

### Consequences

- Secret rotation no longer needs a restart, as long as the secret source reloads. Environment variables never reload; the README says so and recommends mounted files for Kubernetes.
- A wrong new secret shows as Unhealthy within seconds instead of at the next token renewal; a corrected one recovers within about 2 s.
- Each secret change costs one token request and one conditional read per pair.
- Every other option still needs a restart, with a warning when it changes.
