# Configuration Service: service manual

For: the owner and the people who run the service (operators), and anyone who needs to understand how it works.

Other manuals: [start page](README.md) | [Keycloak guide](keycloak-guide.md) | [admin UI manual](admin-ui-manual.md) |
[client manual](client-manual.md)

## Contents

1. [What Configuration Service is](#1-what-configuration-service-is)
2. [The concepts](#2-the-concepts)
3. [Who may do what](#3-who-may-do-what)
4. [How to configure it](#4-how-to-configure-it)
5. [Running it: jobs, health, metrics, logs](#5-running-it-jobs-health-metrics-logs)
6. [Worked scenarios](#6-worked-scenarios)
7. [Known limits and known issues](#7-known-limits-and-known-issues)
8. [What was checked and what was not](#8-what-was-checked-and-what-was-not)
9. [Product and doc inconsistencies found while writing](#9-product-and-doc-inconsistencies-found-while-writing)

Words that are used in a special way are explained the first time they appear. Section 2 is a short dictionary.

---

## 1. What Configuration Service is

Configuration Service keeps the settings of your applications in one place. An application does not read its settings from a
file on its own disk. It asks Configuration Service, and it gets the settings that are meant for it.

It has three parts that you run:

| Part | What it is | Who uses it |
|---|---|---|
| The API | A web service (.NET 10, PostgreSQL database). It stores settings, checks who may change them, and tells applications when something changed. | Everyone, through the admin UI or the client |
| The admin UI | A web page where people create keys and change values. | Administrators and editors |
| The .NET client package | A library that an application adds. It loads the settings at start-up and keeps them current. | .NET developers |

Keycloak (the sign-in system that your company already runs) tells the service who a person or an application is. Keycloak is
not part of this repository. See the [Keycloak guide](keycloak-guide.md).

What it can do:

- Keep a value for a key at four levels (global, per tenant, per application, per pair). The most specific value wins.
- Check each value: type, range, allowed choices, and a JSON Schema for structured values.
- Save a group of changes together, all or nothing.
- Tell running applications about a change. In the local test, a change reached the sample application within about
  3 seconds. The aim is 5 seconds "under normal conditions".
- Keep the history of every change for 2 years, and undo a change (a rollback).
- Give some people the right to change only some keys (editors).

What it does not do:

- It does not store secrets (passwords, tokens, connection strings with passwords). Keep those in Azure Key Vault or
  another secret store. The admin UI says so on every setting.
- It does not start or deploy anything. Deployment notes will come in a later step; for now see
  [deploy/README.md](../../deploy/README.md) as it is.

---

## 2. The concepts

### Tenant, application, pair

- A **tenant** is a customer or a unit of your company. In Keycloak, one Keycloak *organization* is one tenant.
- An **application** is a program that reads settings, for example `billing`. In Keycloak it is a client that carries a marker
  attribute.
- A **pair** is one application used by one tenant, for example "billing for acme". Each pair has its own Keycloak *service
  account* (a client that signs in as a program, not as a person). That service account is the *consumer* of the pair: it
  can read the settings of its pair, and nothing else.

### Key definition and key

A **key definition** describes a setting: its name, its type, its rules, and whether editors may change it. The setting
itself is called a **key**. For example, `Sample.Greeting` is a key of type text.

- The name is made of parts separated by `.` or `:` (`Billing.TimeoutSeconds`). It starts with a letter or digit, may
  contain letters, digits, `_` and `-`, and has at most 200 characters.
- Names are not case-sensitive. `sample.greeting` and `Sample.Greeting` are the same name.
- A name is never used twice, even after the key is retired.
- Names must not collide when read as .NET configuration paths. `.` counts as `:`, so you cannot have both `Mail` and
  `Mail.From` (one would be a section, the other a value). The API refuses such a name with `name_collision`.
- A name cannot be changed after it is created.

### Setting types

| Type | What it holds | Notes |
|---|---|---|
| `text` | A string | Up to 64 KiB by default |
| `number` | A decimal number | Rules: `min`, `max` |
| `boolean` | `true` or `false` | |
| `list` | A list of texts, numbers or booleans (`elementType`) | Up to 1,000 items by default |
| `json` | Any JSON | Up to 256 KiB by default, nested up to 32 levels. Property names must not be empty, must not contain `:` and must not differ only by case |

Other rules a definition can have: `required`, `nullable`, `minLength`, `maxLength`, `allowedChoices` (a fixed list of
allowed values) and `jsonSchema` (JSON Schema 2020-12, as text, with local `$ref` only). A value that breaks a rule is
refused with HTTP 422 and a message that says which rule.

### The four scope levels and which value wins

A key can have a value at four **scope** levels. The *scope* says who the value applies to.

| Priority | Scope name in the API | Applies to |
|---|---|---|
| 1 (wins) | `pair` | One application at one tenant |
| 2 | `tenant` ("tenant-wide") | All applications of one tenant |
| 3 | `application` ("application-wide") | One application at all tenants |
| 4 | `global` | Every pair |

For each key, separately, a pair gets the first value it finds, going from 1 to 4. If no level has a value, the key is **absent**
from that pair's settings (it is not sent as `null`).

Important, and checked on the local stack: a **tenant-wide value beats an application-wide value**. If both exist, the pair gets the
tenant-wide one.

Example, key `Sample.Greeting` for the pair billing/acme (all values were set on the local stack, and the sample application
showed the result):

| Values that exist | The pair billing/acme gets |
|---|---|
| global "Hello from global" | Hello from global |
| + application-wide (billing) "Hello Billing app" | Hello Billing app |
| + tenant-wide (acme) "Hello Acme" | Hello Acme |
| + pair (billing/acme) "Hello Acme Billing" | Hello Acme Billing |
| the pair value is removed again | Hello Acme |

### Revisions, history and rollback

- Every saved change gets a new **revision** number. The revision belongs to the whole service, not to one key. A revision is a
  pair `(epoch, number)`. The *epoch* is a number that stands for one "life" of the database. It changes only after a database restore (section 5), so applications know that older numbers no longer count.
- Several changes saved together are one **change set**. They get one revision, and they are applied together or not at
  all. Applications never see half of a group.
- **History** lists the change sets: who, when, what was before and after, and an optional note. It is kept for 2 years. The
  retention job removes older change sets. It never removes the current values.
- A **rollback** (the admin UI calls it "Undo") restores the values of an earlier change set. It does not delete history: it
  creates a new change set. Rolling back the creation of a value removes that value. A group rollback restores all members or
  none. You can roll back only what you may edit now, and only if the restored values still pass today's rules.
- Two people editing at once: each stored value has a **version**. A save must name the version it saw. If someone else saved
  first, the API answers 409 and nothing is changed, so nobody overwrites another person's change by accident.

### Shared grants

A **shared grant** lets one Keycloak role change one key at one shared scope (`tenant`, `application` or `global`). The key must be
marked *user-editable*, or the grant has no effect. A shared grant does not depend on any pair. Grants are managed by
administrators.

### Registry

The **registry** is the service's list of known tenants, applications and consumer service accounts. The API needs it to know which
pair a token belongs to. The Keycloak **registry sync** (a job) fills it from Keycloak. Administrators can also edit it by
hand (the "manual" registry). Each entry shows its `source`: `sync` or `manual`. Manual entries are never overwritten or
deactivated by the sync; if Keycloak disagrees, the sync reports a conflict and changes nothing for that entry.

### Consumers and editors

| Role of a person or program | What it can do |
|---|---|
| **Consumer** (service account of one pair) | Read the settings of its own pair, and listen for changes. Nothing else. |
| **Platform administrator** | Everything, in all tenants: key definitions, values at every scope, shared grants, registry, rollback. |
| **Pair editor** | Change values of *user-editable* keys at the *pair* scope, only for the pairs they belong to. |
| **Shared editor** | Change one key at one shared scope, through a shared grant. |

---

## 3. Who may do what

| Action | Administrator | Pair editor | Shared editor | Consumer |
|---|---|---|---|---|
| Read the settings of its own pair at runtime | no | no | no | yes |
| See and change values at any scope | yes | no | no | no |
| Change pair values of user-editable keys of own pairs | yes | yes | no | no |
| Change the one granted key at the granted shared scope | yes | no | yes | no |
| Create, change and retire key definitions | yes | no | no | no |
| Manage shared grants | yes | no | no | no |
| Manage the registry | yes | no | no | no |
| See history and undo | all | only what they can see and edit | only what they can see and edit | no |

What a user cannot see does not exist for that user. A hidden key never shows in lists, search or history: those calls answer 200 and
simply leave the key out. A direct call about a key the user may not change, or a write to it, answers 403 ("forbidden"), the same as
any other refused change. So the answer never tells the user whether a hidden key exists. The service checks all of this on the
server. The admin UI only hides buttons.

The four kinds of person come from Keycloak roles. How to set them up is in the [Keycloak guide](keycloak-guide.md).

---

## 4. How to configure it

Every setting can be given in the usual .NET ways: in `appsettings.json`, or as an environment variable. In an environment
variable, write `:` as a double underscore: `Authentication:Authority` becomes `Authentication__Authority`. Durations use the form
`hh:mm:ss`.

Do not put secrets in `appsettings.json`. Use environment variables from a secret store (for example Key Vault through the
platform).

### 4.1 API settings

Source: `src/ConfigurationService.Api` (options classes, `appsettings.json`, `ServiceRegistration.cs`).

**Required settings.** The API does not start without them.

| Setting | What it does | Default | When to change | Example |
|---|---|---|---|---|
| `ConnectionStrings:Configuration` | Database connection of the API (the role `configuration_api`). A secret. | none | Always set it, per environment | `Host=db;Port=5432;Database=configuration;Username=configuration_api;Password=<password>` |
| `Authentication:Authority` (or `Authentication:Issuer`) | The Keycloak realm address. It is also the issuer that tokens must carry, so a token from another environment is refused. | empty | Always set it, per environment | `https://<keycloak-host>/realms/<realm>` |
| `Authentication:Audience` | The audience (`aud`) that tokens must carry. Also the name of the client that holds the `platform-admin` role by default. | `configuration-api` in `appsettings.json` | Only if your API client has another name | `configuration-api` |

**Sign-in and tokens (all under `Authentication`).** Change these only when your Keycloak tokens look different. Keep the defaults
if you follow the [Keycloak guide](keycloak-guide.md).

| Setting | What it does | Default | When to change | Example |
|---|---|---|---|---|
| `RequireHttpsMetadata` | The address that gives the signing keys must be https. | `true` | Dev only: `false` when Keycloak runs on plain http (the dev compose file does this) | `false` |
| `MetadataAddress` | Where to read the signing keys, if not the usual place. | `{Issuer}/.well-known/openid-configuration` | Rarely: when the API reaches Keycloak by another address than the one in the token | `http://keycloak:8080/realms/<realm>/.well-known/openid-configuration` |
| `AllowedAlgorithms` | Token signature algorithms the API accepts. | `RS256`, `ES256` | Almost never | `["RS256"]` |
| `ClockSkewSeconds` | Allowed clock difference when checking token time. Capped at 60. | `60` | Lower it if your clocks are well synchronised | `30` |
| `RequiredScope` | The scope name a token must have. | `configuration-api` | Only if Keycloak uses another scope name | `configuration-api` |
| `ScopeClaim` | The token claim that holds the scope. | `scope` | Almost never | `scope` |
| `PlatformAdminRole` | The role that makes a person a platform administrator: `{ "Type": "client" or "realm", "ClientId": ..., "Name": ... }`. For a client role without `ClientId`, the audience client is used. | client role `platform-admin` | If your Keycloak role has another name or type | `Authentication__PlatformAdminRole__Name=platform-admin` |
| `PairEditorRole` | The name of the client role that makes a pair editor. | `configuration-editor` | If your role has another name | `configuration-editor` |
| `ClientIdClaims` | Claims that tell which client a token belongs to (for consumers). | `azp`, `client_id` | Almost never | |
| `HumanIndicatorClaims` | A token with any of these claims comes from a person's session and can never be a consumer. | `sid` | Almost never | |
| `SubjectClaim`, `DisplayNameClaim`, `OrganizationClaim`, `ResourceAccessClaim`, `RealmAccessClaim` | Where the API finds the user id, user name, organizations and roles in the token. | `sub`, `preferred_username`, `organization`, `resource_access`, `realm_access` | Almost never | |

**Organization claims switch (`Authorization:OrganizationClaimsEnabled`).**

| Setting | What it does | Default | When to change | Example |
|---|---|---|---|---|
| `Authorization:OrganizationClaimsEnabled` | When `true`, a person who is a member of a Keycloak organization, and holds the editor role for an application inside it, becomes a **pair editor** for that pair. When `false`, pair editors do not exist; only administrators and shared grants give access. | `false` | **Dev only.** Approved for dev only (ADR-0002; an ADR is an "architecture decision record", a short note of what was decided and why; they are in [docs/decisions](../decisions)). Keep it `false` in test and production until the Keycloak checks of acceptance check 6 are done and the owner confirms the role names | `true` (dev) |

Checked on the local stack: with the switch off, the test user `editor-acme` gets "forbidden" (HTTP 403) for `/v1/admin/me`,
so the admin UI shows "No access". With it on, the same user sees only user-editable keys and can change only the pair values
of billing/acme.

**Service and notifications.**

| Setting | What it does | Default | When to change | Example |
|---|---|---|---|---|
| `Service:EnvironmentName` | A label that the admin UI shows in a coloured band. The UI warns if its own `UI_ENVIRONMENT_NAME` differs. | `dev` | Set per environment | `test`, `prod` |
| `Service:OperationsPort` | If set, `/health/*` and `/metrics` answer only on this port, and every other path (the whole `/v1` too) is 404 there. On the main port they are then 404. Kestrel (the web server inside the API) must also listen on that port. If unset, they answer on the main port and you must protect them in the network. | unset | In every hosted environment, so health and metrics stay internal | `9090` (with `ASPNETCORE_HTTP_PORTS=8080;9090`) |
| `Notifications:PollIntervalMs` | How often each API instance asks the database for a new revision. This is the main part of the delay before applications hear about a change. Values below 50 or above 10,000 are clamped. | `1000` | Keep it at 2000 or lower, or the 5-second aim is at risk. Lower it for faster delivery, at more database reads | `1000` |
| `Notifications:HeartbeatSeconds` | How often the change stream sends a "still alive" line. Proxies must allow idle times longer than this. | `15` | Rarely | `15` |
| `Notifications:RegistryRecheckSeconds` | How often an open change stream checks that its service account is still active. A registry change also triggers an immediate check. | `60` | Rarely | `60` |
| `Notifications:ReadinessMaxPollAgeSeconds` | The readiness check fails if the last successful poll is older than this. | `15` | Rarely | `15` |

**Limits (all under `Limits`).** They protect the service from huge or slow input. An input over a limit is refused with HTTP 422
`limit_exceeded`. Change them only if you have a real need.

| Setting | What it does | Default |
|---|---|---|
| `MaxSchemaBytes` | Size of a JSON Schema | 65536 (64 KiB) |
| `MaxJsonValueBytes` | Size of a `json` value | 262144 (256 KiB) |
| `MaxTextBytes` | Size of a `text` value | 65536 (64 KiB) |
| `MaxListItems` | Items in a `list` | 1000 |
| `MaxNestingDepth` | Nesting depth of a `json` value | 32 |
| `MaxOperationsPerChangeSet` | Operations in one save | 100 |
| `SchemaEvaluationTimeout` | Time for one JSON Schema check | `00:00:02` |
| `RegexMatchTimeout` | Time for one regular expression in a schema | `00:00:00.100` |
| `RequestValidationBudget` | Total schema-check time of one request | `00:00:05` |
| `MaxConcurrentSchemaEvaluations` | Schema checks at the same time. More are answered with 503 and `Retry-After` | larger of 2 and half the CPU cores |
| `MaxCompiledSchemas` | Compiled schemas kept in memory | 256 |
| `MaxReferenceChainDepth`, `MaxReferenceExpansion` | Caps on `$ref` chains and fan-out in a schema | 32, 10000 |
| `StuckEvaluationGrace` | A schema check that runs this long past its timeout counts as stuck | `00:00:30` |
| `FailReadinessOnStuckSlots` | Readiness fails when every check slot is stuck, so the instance leaves the load balancer | `true` |
| `RequireEffectiveRegexGuard` | Readiness fails if the regex time limit could not be applied (after a library upgrade) | `true` |

The request body limit (1 MiB) is fixed in the code. It is not a setting.

**Jobs (used by the job processes, see section 5).**

| Setting | What it does | Default |
|---|---|---|
| `ConnectionStrings:Retention` | Database connection of the retention job (role `configuration_retention`). A secret. | none |
| `ConnectionStrings:Migrations` | Database connection of the migration job (the schema owner). A secret. Only the migration job gets it. | none |
| `Retention:RetentionYears` | How long history is kept. The job refuses less than 2 and deletes nothing. | `2` |
| `Retention:BatchSize` | Change sets removed per step | `100` |
| `RegistrySync:MaxDeactivationPercent`, `MaxDeactivationCount` | Safety guard. A sync run that would deactivate more than this share (%) or number of the active entries of one type, or that reads an empty registry, stops and writes nothing (unless run with `--force`). | `50`, `50` |
| `RegistrySync:Tenants`, `Applications`, `ServiceAccounts` | Per-type override: `{ "MaxPercent": ..., "MaxCount": ... }` | inherit |
| `KeycloakSync:ClientId`, `KeycloakSync:ClientSecret` | The Keycloak client that the sync job signs in with (read-only). The secret comes from the secret store. | none |
| `KeycloakSync:Authority` | Realm address for the sync | the value of `Authentication:Authority` |
| `KeycloakSync:AdminBaseUrl` | The Keycloak admin address, if not derived from the authority | derived |
| `KeycloakSync:MarkerAttribute` | Client attribute that marks an application | `configuration.application` |
| `KeycloakSync:PairApplicationAttribute`, `PairOrganizationAttribute` | Client attributes that bind a consumer client to its application and organization | `configuration.application-client-id`, `configuration.organization-id` |
| `KeycloakSync:PageSize` | Page size when reading from Keycloak. Below 1 stops the job. | `100` |

**Logging and general.** `Logging:LogLevel:*` is the normal .NET logging setting (default `Information`, `Microsoft.AspNetCore` at
`Warning`). `AllowedHosts` is `*`. Logs and metrics never contain setting values, key names, tokens or secrets. `ASPNETCORE_ENVIRONMENT`
is `Development` only in the local compose file.

### 4.2 The container (Dockerfile)

`docker build -t configuration-api:local .` builds the image from the repository root. It runs as user 1654 (not root) and
listens on port 8080. These variables are set in the image:

| Variable | Value | Meaning |
|---|---|---|
| `ASPNETCORE_HTTP_PORTS` | `8080` | The port the API listens on. Add the operations port here, for example `8080;9090`. Do not use `ASPNETCORE_URLS`: it would override this. |
| `DOTNET_EnableDiagnostics` | `0` | Switches off .NET diagnostic ports in the container |
| `DOTNET_gcServer` | `0` | Uses the workstation garbage collector |

The same image runs the API and the jobs (`--job migrate`, `--job retention`, `--job registry-sync`, `--job rotate-epoch`).

### 4.3 Local compose file (dev only)

`docker-compose.dev.yml` starts PostgreSQL 16, the migration job, the API and the admin UI. Everything in it is for a developer
machine. You can override the values with environment variables or a git-ignored `.env` file. The values below are the names only.

| Name | What it does | Default in the compose file |
|---|---|---|
| `DEV_KEYCLOAK_AUTHORITY` | The Keycloak realm address, `<address>/realms/<realm>`. The API and the admin UI both get this one value. Set it in `.env`. | a Keycloak on this machine, port 8081 (not started by this stack) |
| `DEV_API_AUDIENCE` | `Authentication__Audience` of the API | `configuration-api` |
| `DEV_ORG_CLAIMS_ENABLED` | **Dev only.** Becomes `Authorization__OrganizationClaimsEnabled`. Use `scripts/start-admin-ui.ps1 -OrganizationClaims` to turn it on, and the same script without the switch to turn it off. | `false` |
| `DEV_POSTGRES_PASSWORD`, `DEV_CONFIG_API_PASSWORD`, `DEV_CONFIG_RETENTION_PASSWORD` | Dev-only database passwords | dev-only placeholders; never reuse them elsewhere |

The compose file also sets, for the API: `ASPNETCORE_ENVIRONMENT=Development`, `Authentication__RequireHttpsMetadata=false` (dev only),
`Notifications__PollIntervalMs=1000`, `ASPNETCORE_HTTP_PORTS=8080;9090` and `Service__OperationsPort=9090`. The ports are published
on `127.0.0.1` only: API 8080, operations 9090, admin UI 4200, database 5432.

The git-ignored file `.env.secrets.ps1` holds the dev secrets that the local scripts need. Names only:
`VERIFY_SERVICE_ACCOUNT_SECRET` (the client secret of the `billing-acme` consumer), `REGISTRY_SYNC_SECRET` (the registry-sync
client), and the test-user passwords `VERIFY_ADMIN_PASSWORD`, `VERIFY_EDITOR_ACME_PASSWORD`, `VERIFY_EDITOR_BOTH_PASSWORD`,
`VERIFY_SHARED_PASSWORD`. The owner fills them in. Nothing prints them.

### 4.4 Admin UI container settings

The UI image reads environment variables when it starts and writes them into `/config.json` and the web server settings. If a value
is missing or has unusable characters, the container stops with a message. All of these values are public; none is a secret.

| Variable | What it does | Default | Example |
|---|---|---|---|
| `UI_ENVIRONMENT_NAME` | The name shown in the UI. Must equal the API's `Service__EnvironmentName`, or the UI warns. | required | `dev` |
| `UI_ENVIRONMENT_KIND` | `dev` (or `development`), `test`, or `production`. It sets the colour and wording of the environment band. Any other value is shown as production. | required | `dev` |
| `UI_KEYCLOAK_AUTHORITY` | The realm address, `<url>/realms/<realm>`, the same as the API's `Authentication__Authority`. Use this instead of the next two. Setting both forms stops the container. | none | `https://<keycloak-host>/realms/<realm>` |
| `UI_KEYCLOAK_URL`, `UI_KEYCLOAK_REALM` | The same, in two parts. | required unless `UI_KEYCLOAK_AUTHORITY` is set | `https://<keycloak-host>`, `<realm>` |
| `UI_KEYCLOAK_CLIENT_ID` | The public Keycloak client of the UI. | required | `configuration-admin-ui` |
| `UI_API_UPSTREAM` | `host:port` that `/v1/admin/` is passed to. | `api:8080` | `api:8080` |
| `UI_DNS_RESOLVER` | DNS server used to find that host. | the first one in `/etc/resolv.conf` | `10.0.0.2` |

Good to know: only `/v1/admin/*` goes through the UI address. Every other `/v1` path (the runtime API and the change stream) is
404 there. Applications must use the API address. The UI sends strict security headers, and it needs the Keycloak client to allow
the UI address as redirect URI and web origin (for local use `http://localhost:4200`, and `http://localhost:4200/*` for sign-out).

For `npm run dev` (the developer mode, not the container), the UI reads `web/admin-ui/public/config.json`. The file
`config.example.json` shows its keys: `environmentName`, `environmentKind`, `keycloakUrl`, `realm`, `clientId`. The dev script
copies it when `config.json` is missing.

### 4.5 What each setting achieves, in short

- Authority, Audience, scope and role names: decide **who is allowed in**. A wrong value means everyone gets 401 or 403.
- `OrganizationClaimsEnabled`: decides whether **pair editors exist** at all.
- `PollIntervalMs`: decides **how fast changes reach applications** (and how much the database is read).
- `OperationsPort`: decides whether **health and metrics stay internal**.
- `Limits`: decide **how big and how slow** a value or schema may be.
- `Retention`: decides **how long history is kept** (never less than 2 years).
- `RegistrySync`: decides **how careful the sync is** before it deactivates tenants, applications or service accounts.
- `UI_*`: decide **which Keycloak and API** the admin UI uses and **how it labels the environment**.

---

## 5. Running it: jobs, health, metrics, logs

**Jobs.** The same image runs one job and exits (0 = success, 1 = failure, 2 = wrong use). Jobs log counts only.

| Command | What it does | Who runs it |
|---|---|---|
| `dotnet ConfigurationService.Api.dll --job migrate` | Creates and updates the database tables. Forward only. | Once per release, before the new API starts |
| `... --job retention` | Removes history older than the retention window (2 years). | A daily schedule (set only in the Kubernetes files in `deploy/k8s`; not tested) |
| `... --job registry-sync` | Copies tenants, applications and consumer clients from Keycloak into the registry. `--force` skips the safety guard; use it only by hand and only when the loss is real. | A schedule every 5 minutes (set only in the Kubernetes files in `deploy/k8s`; not tested), or by hand |
| `... --job rotate-epoch` | Gives the service a new revision epoch. **Run it once after every database restore**, or applications can stay on old values with no error. | By hand, after a restore |

To run the registry sync on the local stack (this was run and finished with `succeeded=True`; it needs the secret
`REGISTRY_SYNC_SECRET` from the local secrets file; the command never prints it):

```powershell
. .\.env.secrets.ps1
$env:KeycloakSync__ClientSecret = $env:REGISTRY_SYNC_SECRET
docker compose -f docker-compose.dev.yml run --rm -e KeycloakSync__ClientId=configuration-registry-sync -e KeycloakSync__ClientSecret api --job registry-sync
Remove-Item Env:KeycloakSync__ClientSecret
```

A message "Cannot load library libgssapi_krb5.so.2" may appear at the start. It is harmless noise from the container image; the job
still ran.

**Health.** `GET /health/live` (or `/healthz`) says the process is up. `GET /health/ready` (or `/readyz`) says the database can be
reached, the change dispatcher polled recently, the regular-expression time limit is in effect (the regex guard; see `RequireEffectiveRegexGuard`), and the schema checks are not stuck. With `Service:OperationsPort` set, they answer
only on that port (9090 locally): `curl http://127.0.0.1:9090/health/ready`. On the main port they are 404.

**Metrics.** `GET /metrics` (Prometheus text, the plain-text format that the Prometheus monitoring tool reads; same port rule) is served by the API process. It shows counters such as
`configuration_commits`, `configuration_refresh_failures`, `configuration_delivery_latency`, `configuration_authz_failures`,
`configuration_sse_connections` and `configuration_readiness_failures`. Some of them (for example `configuration_refresh_failures` and
`configuration_readiness_failures`) appear only after the first event of that kind. The metrics never contain values or keys.

The results of the jobs are **not** in `/metrics`. The retention job and the registry sync job count their work inside their own
processes, and those processes have no metrics exporter. (A counter for registry sync runs exists in the code, but nothing increments it.)
Read job results in the job logs, and the last registry sync in the registry sync-status route (`GET /v1/admin/registry/sync-status`, or
**Registry**, **Sync status** in the admin UI).

**Logs.** Standard .NET logging to the console. Setting values, key names, tokens and secrets are not logged. One exception: a failed
migration data check names the keys that must be fixed.

**After a database restore.** Restore, start the API, then run `--job rotate-epoch` once. Every instance notices within about a second
and all applications reload.

**Behind a proxy.** `GET /v1/runtime/changes` is a long-lived stream. A proxy or ingress (the Kubernetes entry point that takes traffic from outside to the API) must not buffer the response, must allow idle
times well above 15 seconds, must not compress `text/event-stream`, and must use HTTP/1.1 to the API. If it does not, applications
still get changes (they poll every 5 seconds), but later. See [deploy/README.md](../../deploy/README.md), "Ingress and SSE" (SSE, server-sent events, is the format of this stream).

---

## 6. Worked scenarios

All scenarios use these names, which exist on the local stack: tenant `acme`, application `billing`, key `Sample.Greeting` (text).
The pair "billing for acme" is read by the sample application (see the [client manual](client-manual.md)). The admin UI shows display names from the registry (in the dev realm, for example "Acme" and "Billing (logical application)"), so
your screen may spell names differently from the short names used here. Each scenario shows the
admin UI steps in short form (full steps: [admin UI manual](admin-ui-manual.md)) and the API call.

**How the scenarios were checked.** On 2026-12-06 every API call below was run against the local stack, with the sample application
running as the pair billing/acme. The admin UI steps were done in a real browser by QA on 2026-12-06 (see the
[admin UI manual](admin-ui-manual.md), section 18): as `admin-user`, and as the editors with organization claims ON. Where a step needs Keycloak
changes that were not made, it says so.

### 6.0 How to call the API (for the examples)

All calls need a token. The admin UI does this for you. For a script on a developer machine, a token for a test user comes from the
Keycloak test client `configuration-verify`. That client exists only in the dev realm and must never exist in production. This
PowerShell sets a token without printing it, reading the password from the local secrets file:

```powershell
. .\.env.secrets.ps1                               # git-ignored; prints nothing
$authority = '<keycloak-address>/realms/<realm>'    # the same value as DEV_KEYCLOAK_AUTHORITY
$form = @{ grant_type = 'password'; client_id = 'configuration-verify'; username = 'admin-user';
           password = $env:VERIFY_ADMIN_PASSWORD; scope = 'openid configuration-api' }
$adminToken = (Invoke-RestMethod -Method Post -Uri "$authority/protocol/openid-connect/token" -Body $form).access_token
```

Then, for example (`api` is the address `http://127.0.0.1:8080`):

```powershell
Invoke-RestMethod -Uri 'http://127.0.0.1:8080/v1/admin/me' -Headers @{ Authorization = "Bearer $adminToken" }
```

Ids: most calls need the ids of the key, tenant and application. Get them with `GET /v1/admin/key-definitions?search=Sample.Greeting`
(administrators only), `GET /v1/admin/tenants` and `GET /v1/admin/applications`. Below, they are written `<greeting-id>`,
`<acme-id>`, `<billing-id>`.

Save a change with `POST /v1/admin/change-sets`. The body has a list of `operations`:

```json
{ "note": "why I change this", "operations": [
  { "op": "create", "definitionId": "<greeting-id>",
    "scope": { "kind": "tenant", "tenantId": "<acme-id>" }, "value": "Hello Acme" } ] }
```

- `op` is `create`, `update` or `delete`.
- `scope` is `{ "kind": "global" }`, `{ "kind": "tenant", "tenantId": ... }`, `{ "kind": "application", "applicationId": ... }` or
  `{ "kind": "pair", "tenantId": ..., "applicationId": ... }`.
- For `update` and `delete`, add `"expectedVersion": <version>`. Read the version from
  `GET /v1/admin/settings?definitionId=<greeting-id>` (each entry in `scopes` has a `version`). For `create`, leave it out.
- The answer is HTTP 201 with the new revision. Any error means nothing was changed.

To see the value that one pair gets: `GET /v1/admin/settings?definitionId=<greeting-id>&tenantId=<acme-id>&applicationId=<billing-id>`.
The result has `effective` (the value and the scope it comes from) and `fallback` (what the pair would get without its own pair value).

### 6.1 One global default

*Goal:* every pair gets "Hello from global" unless something more specific exists.

- Admin UI: **Settings**, leave tenant and application on "All", open the key, "Change at" **Global**, type the value, **Save**.
- API: change set with `{ "op": "create", "definitionId": "<greeting-id>", "scope": { "kind": "global" }, "value": "Hello from global" }`.

*Result checked:* the sample, which had no value before, got `Greeting = Hello from global` within a few seconds, with an `OnChange`
line in its log. `required` (`validation.required`) only means that a value may not be empty. It does not make every pair have a value. If you want every pair to have one, create a global value.

### 6.2 A different value for one tenant

*Goal:* all applications of `acme` say "Hello Acme".

- Admin UI: **Settings**, select tenant `acme` (application "All"), open the key, "Change at" **Tenant-wide: acme**, **Save**.
- API: scope `{ "kind": "tenant", "tenantId": "<acme-id>" }`.

*Result checked:* billing/acme got "Hello Acme". A pair of another tenant (beta/billing) kept its own result. For a tenant-wide value,
the UI says how many pairs it reaches before you save.

### 6.3 A different value for one application

*Goal:* the application `billing` says "Hello Billing app" at every tenant that has no tenant-wide value.

- Admin UI: select application `billing` (tenant "All"), "Change at" **Application-wide: billing**.
- API: scope `{ "kind": "application", "applicationId": "<billing-id>" }`.

*Result checked:* beta/billing got "Hello Billing app" (`effective.sourceScope` = `application`). **Watch out:** billing/acme did
**not** change, because acme already had a tenant-wide value, and tenant-wide beats application-wide (section 2). The admin UI
warns you in that case ("will keep using its tenant-wide value").

### 6.4 A different value for one pair

*Goal:* only "billing for acme" says "Hello Acme Billing".

- Admin UI: select tenant `acme` and application `billing`, "Change at" **Pair: acme / billing**.
- API: scope `{ "kind": "pair", "tenantId": "<acme-id>", "applicationId": "<billing-id>" }`.

*Result checked:* the sample changed from "Hello Acme" to "Hello Acme Billing" and its `OnChange` line named `Sample:Greeting`.
`effective` was `Hello Acme Billing` from `pair`, and `fallback` was `Hello Acme` from `tenant`. The `fallback` tells you what the
pair will use if you remove its pair value.

### 6.5 A feature flag on for one tenant only

*Goal:* the new checkout is on for `acme` and off for everybody else.

1. Create a key `Sample.NewCheckout.Enabled`, type `boolean`, not user-editable. Admin UI: **Key definitions**, the link **New key**.
   API: `POST /v1/admin/key-definitions` with `{ "name": "Sample.NewCheckout.Enabled", "type": "boolean", "userEditable": false, "validation": { "required": true } }`.
   If this name already exists (even as a retired key, or in another case), use another name: retired names stay reserved.
2. Set it to `false` at **global**.
3. Set it to `true` at **tenant** `acme`.

*Result checked:* the snapshot of billing/acme held `Sample.NewCheckout.Enabled = true`. The settings view for tenant beta showed
`false` from `global`. In an application, read it as a `bool` property of your options class (see the
[client manual](client-manual.md)). To switch it off for acme again, delete the tenant value (the pair falls back to the global
`false`), or set it to `false`.

### 6.6 Rolling a setting back

*Goal:* undo the pair value from 6.4.

- Admin UI: **History**, find the change, **Undo this change**, read the preview, confirm. For one key of a group, open the key
  and use its recent history.
- API: first preview, then commit with the versions the preview showed:

```json
POST /v1/admin/rollbacks
{ "mode": "preview", "source": { "changeSetId": "<change-set-id>" } }
```

```json
POST /v1/admin/rollbacks
{ "mode": "commit", "source": { "changeSetId": "<change-set-id>" },
  "expectedVersions": [ { "definitionId": "<greeting-id>", "scope": { "kind": "pair", "tenantId": "<acme-id>", "applicationId": "<billing-id>" }, "version": <version from the preview> } ] }
```

Find `<change-set-id>` with `GET /v1/admin/history?definitionId=<greeting-id>`; each entry has `rollbackEligible`.

*Result checked:* the preview said `rollbackMode = group`, `action = delete` (the change had created the value, so undoing it removes
it). After the commit, the sample went back to "Hello Acme". The history got a new entry of kind `rollback` that points to the
original change set; the original entry stayed.

You may be refused (HTTP 422 `ineligible`) when a restored value would break today's rules, a key was retired, the history is
gone (older than 2 years), or you may not edit every key in the group. An editor sees only a general reason, so hidden keys stay hidden.

### 6.7 An editor who may change only their own pair

*Goal:* the person `editor-acme` may change the **pair** value of selected keys for billing/acme, and nothing else.

What must be true:

1. In Keycloak, the user is a member of the organization `acme` and holds the client role `configuration-editor` of the
   application client, inside that organization. Keycloak administrators do this; see the [Keycloak guide](keycloak-guide.md).
2. In the API, `Authorization:OrganizationClaimsEnabled` is `true`. **This is for dev only for now.**
3. The key is marked **user-editable** (Admin UI: **Key definitions**, edit the key; API: `"userEditable": true`).

*Result checked (organization claims were ON for this check; see "Organization claims" in section 8):* `editor-acme`'s `/v1/admin/me` said
`pairEditor` with exactly one pair, billing/acme. Settings listed only the user-editable key (other keys do not show in lists). The editor could create and delete the
**pair** value of billing/acme (HTTP 201), and the sample received it. The same editor got HTTP 403 for: a pair value for tenant beta,
a tenant-wide value, a global value, a key that is not user-editable (a direct write gives 403, not "not found"), and the key definitions list. With organization claims OFF the
same user gets 403 on `/v1/admin/me`, and the UI shows "No access".

### 6.8 A shared editor for one key

*Goal:* the people in the Keycloak role `global-config-editor` (client `shared-editors`) may change the **global** value of
`Sample.MaxItems`, and nothing else.

1. The key must be user-editable.
2. An administrator adds a grant. Admin UI: **Shared grants**, **New shared access**, choose the key, scope **Global**, role type
   **client**, client id `shared-editors`, role name `global-config-editor`, **Add access**.
   API: `POST /v1/admin/shared-grants` with
   `{ "definitionId": "<maxitems-id>", "scope": { "kind": "global" }, "role": { "type": "client", "clientId": "shared-editors", "name": "global-config-editor" } }`.
3. In Keycloak, the person holds that role. It works on the person's next request.

*Result checked:* `shared-user` saw only `Sample.MaxItems` in the lists (other keys are left out). Changing the global value gave HTTP 201 and the sample got the new
number. The same person got 403 for another key (`Sample.Greeting`), 403 for the same key at tenant scope (the grant is for global
only) and 403 for the key definitions list. Their change shows in history with their name and note. To end the access, remove the grant
(`DELETE /v1/admin/shared-grants/<grant-id>`, or **Remove** in the UI).

### 6.9 A new tenant or application (the registry sync)

*Goal:* a new customer `gamma`, or a new application, becomes known to the service.

1. In Keycloak (a Keycloak administrator): for a **tenant**, create an organization with an alias. For an **application**, create
   a client with the attribute `configuration.application=true`. For a **pair**, create a service-account client with the attributes
   `configuration.application-client-id` (the application) and `configuration.organization-id` (the organization id). Exact
   steps are in the [Keycloak guide](keycloak-guide.md).
2. Wait for the sync. In a hosted environment the Kubernetes files in `deploy/k8s` set it to run every 5 minutes (not tested). On the local stack, run the command in section 5.
3. Check it. Admin UI: **Registry**, **Sync status** (last run, counts, conflicts) and the lists of tenants, applications and service
   accounts. API: `GET /v1/admin/registry/sync-status`.
4. Give the new application the client secret of its consumer client (from Keycloak) and register it in the application, as in the
   [client manual](client-manual.md).

*Checked:* the sync job ran on the local stack and ended with `succeeded=True` (2 tenants, 1 application, 1 service account, 0 deactivated,
0 conflicts). **Not checked:** creating a new organization or client in Keycloak, because Keycloak was not changed.

If you must not wait for Keycloak, an administrator can add entries by hand with the API (`POST /v1/admin/registry/...`). The admin UI **Registry** screen is for viewing only. Those entries
are `manual`: the sync never changes them.

If the sync stops with `empty_source` or `mass_deactivation_blocked`, the source looked wrong (empty, or far fewer entries than
before). Nothing was written. Check Keycloak and the sync client. If the loss is real, run the job again with `--force`. If it stops
with a Keycloak 401, the sync client probably lacks the client scope `kc-admin-api` as a Default scope (Keycloak 26.8 and later).

### 6.10 A retired key

*Goal:* the flag in 6.5 is no longer needed.

- Admin UI: **Key definitions**, open the key, **Retire key**, confirm. API: `POST /v1/admin/key-definitions/<id>:retire` with the header
  `If-Match: <version of the definition>`.

*Result checked:* the key left the snapshot of billing/acme within seconds, and the sample's log showed `removed [Sample:NewCheckout:Enabled]`.
Retiring is the only way to remove a key; keys are never deleted. If you want to use a name again, you cannot: use another name (retired names stay reserved). The values and the history stay (history still showed 4 entries
for the retired key). New values are refused with 422 `retired_key`. The name stays reserved: creating the same name again, even in
another case, gives 409. A key that applications still read will, after retiring, fall back to whatever local value or default
the application has (see the [client manual](client-manual.md), "How names and values appear").

### 6.11 An outage of the service

What applications see when the API (or the database) is down. The API container was stopped while the sample application ran:

| Time | What the sample did |
|---|---|
| Right away | The change stream went down (`stream down`). Values stayed the same. |
| After about 6 to 12 seconds | The client logged a warning "refresh failed (Network ...). The last values stay in use; retrying." and the health state became `Degraded`. |
| During the outage | The application kept running with the **last values**. Nothing was lost and nothing was set to a default. |
| API started again | Within about 15 seconds the state returned to `Healthy`, the stream reconnected, and any change made meanwhile was applied. |

Also checked: a **new start** of the application while the API was down failed after 30 seconds with exit code 1 and the message
"the host pair could not load its first snapshot (Network): no snapshot within 30 s; last error: the snapshot request failed: network
error (ConnectionError)". The client keeps nothing on disk, so an application cannot start during an outage, even if it ran well
before. Plan restarts and scale-out with this in mind.

With the default health setup, `Degraded` answers HTTP 200 (the instance stays in the load balancer) and `Revoked` answers 503. People
using the admin UI during an outage cannot read or save. The UI design has an error state for this; it was not looked at during this test.

What was **not** tested here: Keycloak being down (tokens renewed during that time), the database being down while the API runs (the
code answers 503 with `Retry-After: 5`), and a revoked service account. The product's own tests cover revocation (see the client manual).

---

## 7. Known limits and known issues

In plain words:

- **No secrets here.** The service is for non-secret settings. Values are stored as plain data and shown in the UI.
- **One shared revision.** A change anywhere gives all applications a quick check. They compare the content and only react to
  real changes, but it is some background traffic.
- **Start needs the service.** An application cannot start while the service is down (see 6.11).
- **Idempotency is per instance.** The `Idempotency-Key` header is an optional header on a save request. If the same request is sent again with the same key, the service answers again with the saved answer instead of saving twice. It replays a saved answer from memory for 10 minutes, per API instance. It is a
  convenience. The version checks are the real protection against double saves.
- **Registry data is typed by hand if you use the manual registry.** Organization ids and client ids are not checked against Keycloak.
  A typo shows up as a consumer who cannot get in, not as a leak.
- **Pair editors are dev-only for now.** Organization claims are approved for dev only. In test and production they stay off until
  the Keycloak checks (acceptance check 6, `docs/keycloak/README.md`) are done and the owner confirms the role and scope names.
- **A schema check cannot be cancelled.** A runaway JSON Schema evaluation keeps its slot until it ends. The service refuses schemas that
  could do this, and readiness fails if all slots are stuck. If that happens, restart the instance.
- **Rollback is not always possible.** See 6.6.
- **History is pruned after 2 years.** Current values are never pruned.
- **Names are forever.** A key can be retired but not deleted, and its name is never reused.
- **Poll interval wording.** ADR-0003 says 500 to 2000 ms; the code accepts 50 to 10,000 ms (values outside are clamped). Keep it at
  2000 ms or less.
- **Not covered by tests:** several API instances on Kubernetes beyond a two-instance test, real proxy behaviour for the change stream,
  load and performance, and Keycloak tokens beyond the dev realm.

Admin UI known issues (from [docs/admin-ui/known-issues.md](../admin-ui/known-issues.md)), in short: small focus and keyboard details
(for example the focus can drop to the page body after "Load more", and toasts above a dialog cannot be reached with the
keyboard); a toast can cover the bottom of the narrow-screen sheet; a sign-out during a running save signs out at once; the
API's `/v1/admin/me` has no flag for "this editor has shared grants", so the UI works it out from the lists. Not checked yet: a real screen reader, a real touch
device, real Firefox and Safari by hand, and the full 30-minute session check (a 13-minute run passed).

Related decisions: [ADR-0001 data model](../decisions/ADR-0001-component-layout-and-data-model.md),
[ADR-0002 identity and authorization](../decisions/ADR-0002-identity-and-authorization.md),
[ADR-0003 snapshot and notification](../decisions/ADR-0003-runtime-snapshot-and-change-notification.md),
[ADR-0004 .NET client](../decisions/ADR-0004-dotnet-client-package.md), [ADR-0005 admin UI](../decisions/ADR-0005-admin-ui-architecture.md).
The contract of every route is in [openapi/v1.yaml](../../openapi/v1.yaml).

---

## 8. What was checked and what was not

Checked on 2026-12-06 on the local stack (database, API, admin UI in containers; dev Keycloak realm):

- Scenarios 6.1 to 6.4, 6.6 to 6.8, 6.10 and 6.11, through the API, with the sample application as the consumer.
- The registry sync job (6.9, run only).
- The settings tables in section 4 were read from the code (options classes, `appsettings.json`, compose file, `entrypoint.sh`,
  `Dockerfile`). Default values come from the code. The API was not started with changed values.
- **Organization claims:** the API was running with the switch **on** when the checks began. That state was used for the editor check in 6.7.
  At the end `scripts/start-admin-ui.ps1` was run without the switch. The API then reported `Authorization__OrganizationClaimsEnabled=false`,
  and `editor-acme` got 403.
- **Admin UI steps in a real browser:** QA did them on 2026-12-06 as `admin-user`, and as the editors with organization claims ON. See the
  [admin UI manual](admin-ui-manual.md), section 18.

**Not tested:**

- Anything in a test or production environment, Kubernetes, CI, ingress, and the deploy files. This is not checked and not claimed.
- Sign-in with other browsers and devices, and a real screen reader (see the [admin UI manual](admin-ui-manual.md), section 17).
- Creating tenants or clients in Keycloak (6.9), and the Keycloak-side setup of editors.
- Keycloak or database outages while the API runs, and revocation.
- Package publishing. Deployment, NuGet publishing and Kubernetes step-by-step notes will come in a later step. For now see
  [deploy/README.md](../../deploy/README.md) as it is.

The local data left behind: the checks left the keys `Sample.Greeting`, `Sample.MaxItems`, a retired key `Sample.NewCheckout.Enabled`
and a retired scratch key `Billing.TimeoutSeconds` in the local database, and their history entries. No values and no grants are
left from this test.

---

## 9. Product and doc inconsistencies found while writing

This list is for the owner. Items 3, 4, 5, 6, 7, 8 and 16 were fixed in the commit "Keycloak setup files: fixture, verify script, evidence ignore, docs" (see `git log`). The rest is not fixed. Each line has a severity: **low** (wording or tidiness), **medium** (could
confuse or mislead a person) or **high** (can break a real set-up). No item is high.

| # | What | Severity |
|---|---|---|
| 1 | ADR-0003 says the poll interval is 500 to 2000 ms, but the code clamps it to 50 to 10,000 ms. | low |
| 2 | `registry-sync` prints "libgssapi_krb5.so.2" noise in the container, although the job works. | low |
| 3 | `realm-fixture.json` has no post logout redirect URI on `configuration-admin-ui`, so sign-out fails on a realm made from it. **Fixed:** the fixture sets `post.logout.redirect.uris`. | medium |
| 4 | The fixture gives the sync account only `view-clients`, `view-realm` and `query-clients`, but `docs/keycloak/README.md` says it also needs `view-organizations` and `query-organizations`. **Fixed:** both added. | medium |
| 5 | The fixture's sync client has empty default scopes (no `roles`, no `kc-admin-api`), so the sync cannot work until they are added by hand. **Fixed:** the fixture lists `roles` and `kc-admin-api`. | medium |
| 6 | The fixture realm is `configuration-test`, `verify-tokens.ps1` defaults to `configuration-test`, and `run-local-checks.ps1` passes `configuration-dev`. **Fixed by documenting:** the names stay as they are and both guides explain the difference. | low |
| 7 | `verify-tokens.ps1` still says "NOT YET RUN" and `docs/keycloak/README.md` calls its output "not yet observed", though it passes 27/27 on dev. **Fixed:** both now state the dev result. | low |
| 8 | `verify-tokens.ps1` has no explicit `exit 0` at the end. **Fixed.** | low |
| 9 | `docs/keycloak/README.md` step 4 says "bearer-only", which the Keycloak 26 console no longer offers. | low |
| 10 | The admin UI text "1 pairs" has no singular form. | low |
| 11 | An editor who opens a selection that is not theirs sees "Showing 0" together with a "Load more" button. | low |
| 12 | A stale "Not saved: This rule would make 3 stored values invalid..." line stays in the key definition form after the rule is changed back. | low |
| 13 | The page of a retired key shows no type choice. | low |
| 14 | `docs/admin-ui/copy-and-error-messages.md` is older than `en.json`. | low |
| 15 | The sample `appsettings.json`, `config.example.json`, `web/admin-ui/README.md` and `run-local-checks.ps1` contain the dev Keycloak host name (not a secret). | low |
| 16 | `ac6-evidence.json` (written by `verify-tokens.ps1` into the folder you run it from) is not git-ignored. **Fixed:** `.gitignore` now has `ac6-evidence.json` and `*-evidence.json`; no evidence file was ever committed. | medium |
| 17 | The client README link breaks when the README is shown inside the NuGet package. | low |
