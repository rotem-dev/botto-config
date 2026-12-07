# Configuration Service: manuals

Configuration Service keeps the settings of your applications in one place. People change them in a web page (the admin UI).
Applications read them with a small .NET library (the client). Keycloak says who may do what.

## Contents

1. [Which manual is for whom](#which-manual-is-for-whom)
2. [Quick start in 15 minutes](#quick-start-in-15-minutes)
3. [If something goes wrong](#if-something-goes-wrong)
4. [Known limits](#known-limits)
5. [Other places](#other-places)

## Which manual is for whom

| Manual | For | What it covers |
|---|---|---|
| [Service manual](service-manual.md) | Operators and the owner | What the service is, the concepts (tenant, application, pair, scopes, rollback, registry), every setting an operator may change, worked scenarios, known limits |
| [Keycloak guide](keycloak-guide.md) | Keycloak administrators | Setting up organizations, clients, roles and test users so that sign-in and permissions work |
| [Admin UI manual](admin-ui-manual.md) | Administrators and editors | How to use the admin UI: find and change settings, groups of changes, history and undo, key definitions, shared grants, registry |
| [Client manual](client-manual.md) | .NET developers | How to add the NuGet package to an application (web or console): registration, reading values and changes, typed options, health, outages, secret reload, tests, troubleshooting |
| [Publishing the NuGet package](publishing-nuget.md) | The owner | Version rules, a local dry run, and how to publish to nuget.org, GitHub Packages and Azure DevOps Artifacts |
| [Deploy to Kubernetes (k3s)](deploy-kubernetes.md) | The owner and operators | The guided scripts first, then the manual commands, Keycloak settings, a fresh test run, troubleshooting, the external nginx example, backup and restore, upgrade. Generic: all addresses are Examples. The scripts are not yet tested on a real cluster |
| [Postman against a deployed environment](../../postman/README.md#postman-against-a-deployed-environment) | Testers and developers | The environment variables to set, and which requests are not expected to work on a deployed service |

Each manual can be read alone. Where one needs another, it links to it.

Deployment: the guide for a Kubernetes (k3s) cluster is [deploy-kubernetes.md](deploy-kubernetes.md); the guided scripts are described in
[deploy/scripts/README.md](../../deploy/scripts/README.md). The
reference notes for images, CI and the manifests are in [deploy/README.md](../../deploy/README.md).

## Quick start in 15 minutes

This starts the service on your machine, creates two settings, and reads them from the sample application. Use it to see the
whole path once: **admin UI, API, database, change notification, client**.

Everything here runs only on a developer machine. It is not a test or production set-up.

### Before you begin

You need:

- Windows with PowerShell, Docker Desktop, the .NET 10 SDK, and a browser.
- A Keycloak that has the dev realm `configuration-dev` (users, clients and organizations). Setting this up is in the
  [Keycloak guide](keycloak-guide.md). The owner usually has it already.
- Two local files that git ignores. They are in the repository folder, and nobody should commit or paste them anywhere:
  - `.env` with the line `DEV_KEYCLOAK_AUTHORITY=<keycloak-address>/realms/configuration-dev`.
  - `.env.secrets.ps1` with the dev secrets. The quick start uses these names only: `VERIFY_ADMIN_PASSWORD` (the password of the test
    user `admin-user`), `VERIFY_SERVICE_ACCOUNT_SECRET` (the client secret of `billing-acme`, the sample's client) and
    `REGISTRY_SYNC_SECRET` (the client secret of the registry-sync client). The owner fills in the values.

All commands below run in PowerShell, in the repository folder.

### Step 1. Start the stack (the first build takes several minutes)

```powershell
.\scripts\start-admin-ui.ps1
```

This starts the database, the database migration, the API and the admin UI with Docker Compose, and waits until they are healthy. At
the end it prints `Admin UI:  http://localhost:4200` and `Organization claims: OFF (default)`. "Organization claims" is a dev
switch for editors (see the [service manual](service-manual.md)); leave it off.

Check the API: `curl.exe http://127.0.0.1:9090/health/ready` answers `ready`.

(The same without the script: `docker compose -f docker-compose.dev.yml up -d --build`.)

### Step 2. Let the service learn the tenants and applications (first time only)

The service must know the tenants, applications and consumer clients before anyone can read settings. They come from Keycloak. Run the
registry sync once. It prints no secret.

```powershell
. .\.env.secrets.ps1
$env:KeycloakSync__ClientSecret = $env:REGISTRY_SYNC_SECRET
docker compose -f docker-compose.dev.yml run --rm -e KeycloakSync__ClientId=configuration-registry-sync -e KeycloakSync__ClientSecret api --job registry-sync
Remove-Item Env:KeycloakSync__ClientSecret
```

You should see `Registry sync finished: ran=True succeeded=True tenants=2 applications=1 serviceAccounts=1 ...`. A line about
`libgssapi_krb5.so.2` before it is harmless. After this, the dev realm's tenants `acme` and `beta`, the application `billing` and the
consumer client `billing-acme` are known. (In a hosted environment, the Kubernetes files in [deploy/k8s](../../deploy/k8s) set a schedule that runs this every 5 minutes. That schedule was not tested.)

### Step 3. Sign in

1. Open http://localhost:4200 in your browser.
2. Sign in with Keycloak as `admin-user`. The password is the value of `VERIFY_ADMIN_PASSWORD` in `.env.secrets.ps1`. Open that file in an
   editor to copy it. Do not print it in the terminal.
3. You see the **Settings** page and a band that says `dev`.

### Step 4. Create two keys

A **key** is one setting. Create these two. (Menu **Key definitions**, then the link **New key**.)

| Name | Type | Notes |
|---|---|---|
| `Sample.Greeting` | text | |
| `Sample.MaxItems` | number | You may set minimum 1 and maximum 1000 |

The sample application reads exactly these two names. Leave everything else in the form at its default. If the keys already exist
(someone did this before), skip this step.

### Step 5. Set the values

1. Go to **Settings**. Leave the tenant and the application on "All". With both on "All", the setting panel of a new key has no "Change at"
   list. It says "You can change the value for global only." (If the key already has a value at another scope, the list can show.)
2. Open `Sample.Greeting`, type `Hello from global`, and choose **Save to global**. A question opens: "Change Sample.Greeting for
   global?" It also says how many pairs the change reaches (for example "This reaches 2 pairs in dev."). Confirm it with **Save to global**.
   Do the same for `Sample.MaxItems` with the value `20`.
3. Now choose the tenant `acme` and the application `billing` in the selectors at the top, and open `Sample.Greeting`. Now the
   "Change at" list appears. Choose **Pair: Acme / Billing (logical application)**, type `Hello Acme Billing`, and save. (If the panel
   asks a question first, confirm it.)

The screen shows the **display names** from the registry. In the dev realm the tenant shows as "Acme" and the application as "Billing (logical application)".
Names and numbers on your screen come from your registry and may differ from these examples.

The pair value is more specific, so billing/acme will get `Hello Acme Billing` and `20`, while every other pair gets `Hello from global` and `20`.
More about this in the [service manual](service-manual.md), section 2. Exact UI steps: [admin UI manual](admin-ui-manual.md).

### Step 6. Read the values from the sample application

The sample is a small worker in `samples/ConfigurationService.Client.Sample`. It is the pair billing/acme. It needs the **client
secret** of `billing-acme`. This comes from the environment variable `ConfigurationService__ClientSecret`, which you set from the local secrets
file (nothing is printed):

```powershell
. .\.env.secrets.ps1
$env:ConfigurationService__ClientSecret = $env:VERIFY_SERVICE_ACCOUNT_SECRET
dotnet run --project samples/ConfigurationService.Client.Sample
```

The sample's `appsettings.json` already holds the API address (`http://127.0.0.1:8080`), the Keycloak address of the dev realm and the client id
`billing-acme`. If your Keycloak address is different, set `ConfigurationService__Authority` before you run it.

After a few seconds you should see lines like these (times and the revision will differ; the revision has two numbers, the epoch and a counter, and the epoch changes only after a
database restore):

```
<time> info: ConfigurationService.Client.Sample.SettingsWatcher[0] Loaded <n> settings at revision <epoch>.<number>: <key names ...>
<time> info: ConfigurationService.Client.Sample.SettingsWatcher[0] Sample options: Greeting = Hello Acme Billing, MaxItems = 20
<time> info: ConfigurationService.Client.Sample.SettingsWatcher[0] health Healthy, state Healthy, last error None, stream connected; serving <n> settings at revision <epoch>.<number>; Sample:Greeting = Hello Acme Billing
```

The sample prints the **names** of all settings of the pair when it starts (not their values). If your database holds many keys, the first "Loaded" line can be very long.

Now watch a change arrive. Leave the sample running. In the admin UI, change the pair value of `Sample.Greeting` to something else and
save. Within a few seconds the sample prints an `OnChange` line and a new `Sample options` line. To go back to the old value, use
**History**, find your change and choose **Undo this change**.

### Step 7. Stop

- Stop the sample with Ctrl+C. Then `Remove-Item Env:ConfigurationService__ClientSecret`, so the secret does not stay in your shell.
- Stop the stack, and keep the data: `.\scripts\start-admin-ui.ps1 -Stop`.

### What was checked for this quick start

On 2026-12-06 steps 1, 2 and 6 were run as written on the local stack, and the changes of steps 4 and 5 were also made through the API with
the same keys and values. The sample printed the results above, and a change reached it within about 3 seconds.
After that, QA did the quick start and the admin UI steps (sign-in, the keys, the values, History and Undo) in a real browser the same day, as
`admin-user`. The editor screens were checked as editors with organization claims ON (they are OFF again now). The details are in the
[admin UI manual](admin-ui-manual.md), section 18. If a button has another name when you try it, that manual is the authority.

## If something goes wrong

| What you see | What to do |
|---|---|
| The start script says the stack did not start | Port 4200 or 8080 may be taken (for example by `npm run dev`). Stop the other program and run the script again. |
| The sign-in page does not open or says the realm is unknown | `DEV_KEYCLOAK_AUTHORITY` in `.env` is missing or wrong. Fix it and run the start script again. |
| The UI says "No access" | The user has no role. `admin-user` must have the `platform-admin` role (see the [Keycloak guide](keycloak-guide.md)). Editors need the dev switch for organization claims. |
| The sample stops at start with "could not load its first snapshot" | Read the word in brackets, for example `(TokenRefused)`: wrong secret or client; `(AccessDenied)`: the registry does not know the pair (run step 2); `(Network)`: the API is not running. See the [client manual](client-manual.md), section 19. |
| The sample shows `(not set)` for the greeting | No value exists at any level for billing/acme. Do step 5. |

## Known limits

Each manual ends with its own list of known limits. Read the one that fits your job:

- Service and operations: [service manual, section 7](service-manual.md#7-known-limits-and-known-issues).
- Keycloak set-up: [Keycloak guide, section 9](keycloak-guide.md#9-known-limits).
- Admin UI: [admin UI manual, section 17](admin-ui-manual.md#17-known-limits), and the developer list
  [docs/admin-ui/known-issues.md](../admin-ui/known-issues.md).
- .NET client: [client manual, section 20](client-manual.md#20-known-limits).

Problems found in the product and the documents while these manuals were written are listed in the
[service manual, section 9](service-manual.md#9-product-and-doc-inconsistencies-found-while-writing). Nothing in that list is fixed yet.

## Other places

- [docs/decisions](../decisions): the design decisions (ADRs, "architecture decision records": short notes on what was decided and why).
- [openapi/v1.yaml](../../openapi/v1.yaml): the API contract.
- [docs/admin-ui/known-issues.md](../admin-ui/known-issues.md): known issues of the admin UI.
