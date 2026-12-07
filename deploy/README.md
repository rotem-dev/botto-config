# Deployment

Images, local compose, CI and Kubernetes (kustomize) for the Configuration API and the admin UI image. Nothing here contains real secrets:
every credential is a dev-only placeholder or a Key Vault reference.

## Entry points, health and config keys used by the manifests (confirmed in the code)
| Area | Value | Used in |
|---|---|---|
| Job entry points | `dotnet ConfigurationService.Api.dll --job migrate`, `--job retention`, `--job registry-sync` and `--job rotate-epoch` (same image; confirmed in JobRunner.cs) | migration Job, CronJob, compose `migrate` |
| Health | `GET /health/live` (process) and `GET /health/ready` (repository + recent dispatcher poll, ADR-0003), also `/healthz` and `/readyz`; answered only on the operations port 9090 (404 on 8080) | Deployment probes, compose healthcheck |
| Metrics | Prometheus text at `/metrics`, only on the operations port 9090 (`Service__OperationsPort=9090`, `ASPNETCORE_HTTP_PORTS="8080;9090"`) | pod annotations, NetworkPolicy |
| Config keys | `ConnectionStrings__Configuration` (api role), `ConnectionStrings__Retention`, `ConnectionStrings__Migrations`, `Authentication__Authority`, `Authentication__Audience`, `Notifications__PollIntervalMs`, `Authorization__OrganizationClaimsEnabled` | ConfigMap, ExternalSecret |
| Graceful shutdown | API drains SSE within the 60 s grace period (10 s preStop sleep) | Deployment |

The config keys are bound in `src/ConfigurationService.Api/Auth/AuthOptions.cs`, `Runtime/Dispatcher.cs` and `Jobs/KeycloakRegistrySource.cs`. Rename in `deploy/k8s/base` if the backend changes them.

## Image
`docker build -t configuration-api:local .` (context = repo root). Multi-stage, Linux, runs as UID 1654 (non-root),
listens on 8080 (`ASPNETCORE_HTTP_PORTS=8080`; the image does not set `ASPNETCORE_URLS`, which would override it). Deployments add the operations
port 9090 through `ASPNETCORE_HTTP_PORTS` and `Service__OperationsPort`. Read-only root filesystem works (`/tmp` is an emptyDir in Kubernetes).

## Admin UI image
`docker build -f web/admin-ui/Dockerfile -t configuration-admin-ui:local .` (context = repo root; the file list is
`web/admin-ui/Dockerfile.dockerignore`). Built with Node 24 (`npm ci`, `npm run build`), served by `nginx-unprivileged` as UID 101 on
8080. Works with a read-only root filesystem; only `/tmp` must be writable. No source maps, no mock code, no secrets.

Settings are environment variables, rendered at start into `/config.json`, the nginx server and the policy. A missing or unusable
value stops the container with a message. All are public values.

| Variable | Meaning | Default |
|---|---|---|
| `UI_ENVIRONMENT_NAME` | must equal the API's `Service__EnvironmentName`, else the UI warns | required |
| `UI_ENVIRONMENT_KIND` | `dev`/`development`, `test`, `production` (anything else is shown as production) | required |
| `UI_KEYCLOAK_URL`, `UI_KEYCLOAK_REALM` | sign-in; the origin of the URL goes into the policy | required, unless `UI_KEYCLOAK_AUTHORITY` is set |
| `UI_KEYCLOAK_AUTHORITY` | instead of the two above: the issuer `<url>/realms/<realm>`, as in the API's `Authentication__Authority`; setting both forms stops the container | none |
| `UI_KEYCLOAK_CLIENT_ID` | the public UI client | required |
| `UI_API_UPSTREAM` | `host:port` that `/v1/admin/` is proxied to | `api:8080` |
| `UI_DNS_RESOLVER` | DNS server for that host | first one in `/etc/resolv.conf` |

Serving: unknown paths answer `index.html` (SPA); `/assets/*` is cached for a year (`immutable`, names carry a hash), a missing
asset is 404; `index.html` and `config.json` are `no-cache, no-store`; `color-mode.js` is `no-cache`. Only `/v1/admin/*` is passed
to the API, with its status and headers unchanged; every other `/v1` path (runtime API and change stream included) is 404 from nginx
(ADR-0005 section 7). Runtime clients use the API address, not the UI address. The operations port is not proxied. `/ui-health` is
the container health check. nginx waits at most 5 s to connect to the API, so an API that is gone gives a 502 or 504 quickly.

Logs: the access log has no query strings and ends with `upstream=<status>` for proxied requests. nginx would write the full request
line, query included, into its upstream error messages, so the `/v1/admin/` location logs only `crit` and worse. A 502 or 504 is
therefore seen in the access log (and in the API's own logs), without nginx's reason text. To investigate in dev, raise that
`error_log` level in `web/admin-ui/nginx/server.conf.template` for a while and rebuild.

Headers on every response nginx makes itself (static files, `/ui-health`, 404 and other error pages, and its own 413/500/502/504 for
`/v1/admin/`):
- `Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self' <2 hashes>; img-src 'self' data:; connect-src 'self' <Keycloak origin>; form-action <Keycloak origin>; frame-ancestors 'none'; object-src 'none'; base-uri 'self'`.
  No `'unsafe-inline'`, no `'unsafe-eval'`, no nonce. The two style hashes are Sonner's style element (empty when appended, then its
  fixed CSS). `img-src data:` is for the empty favicon (`data:,`) and small inline images.
- `Cross-Origin-Opener-Policy: same-origin` (sign-in and sign-out are full-page redirects, no popup).
- `Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff`, `Permissions-Policy` that switches off camera, microphone,
  geolocation, payment, USB, sensors, MIDI and screen capture (the clipboard stays usable: "copy change id").

HSTS belongs to the TLS ingress, not to this container.

### Base image updates
Both base images in `web/admin-ui/Dockerfile` are pinned as `<exact version tag>@sha256:<digest>`: Node 24 (build stage) and
`nginx-unprivileged` 1.30 stable (final stage). Nothing updates them by itself; check monthly and after a security advisory.
1. Choose the new patch tag (stay on Node 24, as `.nvmrc`), for example `node:24.<minor>.<patch>-alpine<x.y>`.
2. Read its multi-platform digest: `docker buildx imagetools inspect <image>:<tag>` (the top `Digest:` line).
3. Replace tag and digest together in the `FROM` line.
4. `docker compose -f docker-compose.dev.yml up -d --build`, then `npm run e2e:prod` in `web/admin-ui` and check the response
   headers. After an nginx update also check that `/usr/share/nginx/html` holds only the UI.

## Local development
`docker compose -f docker-compose.dev.yml up --build` starts PostgreSQL 16, creates the two DB roles
(`deploy/db/00-create-roles.sh`, dev only), runs the migration job, then starts the API on `127.0.0.1:8080` and the operations listener on `127.0.0.1:9090`,
and the admin UI on `127.0.0.1:4200` (`web/admin-ui/README.md`)
(`curl http://127.0.0.1:9090/health/ready`; the same path on 8080 returns 404). The `api` service has a healthcheck on 9090.
Retention run (optional): `docker compose -f docker-compose.dev.yml --profile retention run --rm retention`.
Placeholders can be overridden through a git-ignored `.env`. Keycloak is not included: set `DEV_KEYCLOAK_AUTHORITY`
(`<url>/realms/<realm>`); the API and the admin UI both get this one value.

## CI (`.github/workflows/ci.yml`)
Runs on every pull request and on every push to `main`. A newer push to the same pull request cancels the older run. Jobs: restore/build/test (plus `dotnet list package --vulnerable --include-transitive`, failing on High/Critical) (ubuntu runner has Docker, needed for Testcontainers `postgres:16`), then pack of the client package as an artifact; `admin-ui` (`npm ci`, lint, typecheck, unit tests, build; the browser Playwright suites are not run in CI); OpenAPI lint of
`openapi/v1.yaml` and example JSON check; `kubectl kustomize` render of all overlays; Docker build of both images (api and admin UI). Nothing is published by CI.
Actions are pinned by full commit SHA (checked with `git ls-remote`, the tag is in a comment on each line). Redocly CLI is pinned to 1.34.24.

## Container images (GHCR)
`.github/workflows/release-images.yml` ("Release images") starts when a tag like `v0.3.0` is pushed. It builds and pushes:
- `ghcr.io/<owner>/botto-config-api`
- `ghcr.io/<owner>/botto-config-admin-ui`

Each image gets two tags: the version (`0.3.0`) and `sha-<12 characters of the commit>`. There is no `latest` tag. The run has three gates: the tagged commit must be on `main`, the build and tests must pass (job `test`), and the push job runs in the GitHub environment `images`. The push job has only
`contents: read` and `packages: write`. Release images are built without the GitHub Actions build cache.

The registry comes from the repository variable `IMAGE_REGISTRY` (default `ghcr.io`). For ghcr.io the built-in `GITHUB_TOKEN` is used. For any other registry you **must** set the variable
`IMAGE_REGISTRY_USERNAME` and the secret `IMAGE_REGISTRY_PASSWORD` (store it as a secret of the environment `images`, not as a repository secret: a repository secret can be read by any workflow on any branch and so bypasses the reviewer gate); the run fails with a clear message if either is empty, and `GITHUB_TOKEN` is never sent to another registry. For ghcr.io the push uses `GITHUB_TOKEN`, so the environment mostly prevents accidents there; the tag ruleset and branch protection matter more.

**Registry decision (owner): GitHub Container Registry (ghcr.io) with public images.** The image path is built from the account that owns the repository (`github.repository_owner`, lower case), so the same workflow serves the owner's personal account and a company organization: no account name is written into the workflow or the manifests (only the NuGet package metadata names the repository URL, on purpose). The scripts ask for the image owner and the version and write them into a private overlay (`deploy/k8s/overlays/local-<namespace>/`, git-ignored); the committed overlay `deploy/k8s/overlays/test` keeps the placeholders `ghcr.io/<GITHUB_OWNER>/botto-config-api` and `...-admin-ui` with the tag `<VERSION>`. The image-name label `org.opencontainers.image.source` points GitHub to the repository, which links each package to it.

**Forks.** A private copy that was not made with the GitHub Fork button works as it is. A real GitHub fork skips both release workflows unless you set the repository variable `ALLOW_FORK_RELEASE` to `true`.

What the owner must do on GitHub (one time, **required** before the first tag):
- Create the environment `images` (Settings, Environments): add a required reviewer, and under deployment branches and tags choose "Selected branches and tags" with the tag rule `v*`. Do the same for the environment `nuget` (see `docs/manual/publishing-nuget.md`, section 8).
- Add a tag ruleset (Settings, Rules) that limits who may create `v*` tags, and branch protection on `main`.

Then:
1. Push a version tag (only when you are ready). Check the "Release images" run in the Actions tab.
2. The first push creates the two packages as private. Open each package (your profile or organization, Packages), then Package settings, "Change visibility", Public.
   Do this if you want the cluster to pull without a secret (the chosen setup). If a package is not linked to the repository, use "Connect repository" on its page.
3. Use the version tag, or better the digest, in the Kubernetes overlays (`deploy/k8s/overlays/*`) in place of the placeholder tag.

**A copy or fork under another account or organization** (for example the company) does the same, on its own side: it runs the workflow on its own tag (the repository variable `ALLOW_FORK_RELEASE` is needed only for a real GitHub fork), the images land in `ghcr.io/<that account>/...`, and it sets them to Public or keeps them private. Nothing in the repository needs editing for that, except the overlay placeholders on the cluster side.

**How the cluster pulls.** Public images need no secret. For private images (a private fork), create an `imagePullSecret` for `ghcr.io` from a classic personal access token with only `read:packages`, typed at a hidden prompt into a `.dockerconfigjson` file, and attach it to the two service accounts: see the guide, section 1, "Other image sources".

Not tested: the workflow has not run on GitHub (no push, no login, no registry). The two Docker builds were run locally and not pushed.

### Tag noise: one tag starts both release workflows

A tag such as `v0.3.0` starts **both** "Release images" and "Release NuGet" (both listen to `v*.*.*`). If you want the images but not the package, the NuGet run waits for approval in the environment `nuget`. When you **reject** it, GitHub shows the run as failed (red). This is cosmetic: nothing was published. Nothing in the workflows was changed for this note.

Options (pick one; none is done yet):

1. **Separate tag patterns.** Images on `v*.*.*`, NuGet on `client-v*.*.*` (for example `client-v1.0.0`). Needs: the trigger and the version step of `release-nuget.yml` (`${GITHUB_REF_NAME#v}` becomes `#client-v`), the tag rule `client-v*` in the environment `nuget` and in the tag ruleset. Best when the package and the service get different version numbers.
2. **NuGet by hand only.** Remove the tag trigger from `release-nuget.yml`, keep `workflow_dispatch`, and add a `version` input (and let the publish jobs run for it). Nothing starts by itself. Costs more edits and a manual step for every package release.
3. **One tag, and the NuGet workflow skips itself when a repository variable says so.** Add `vars.SKIP_NUGET_RELEASE != 'true'` to the `if:` of the job `pack` (the publish jobs need `pack`, so they are skipped too). Set the variable `SKIP_NUGET_RELEASE` to `true` in Settings, Secrets and variables, Actions, Variables. The run then shows as **skipped (grey)**, not failed. Delete the variable the day you publish the package.

**Recommendation: option 3 now.** It is the smallest change (one line and one variable), it keeps one tag for one release, it is easy to undo, and no approval waits and nothing turns red. When the package gets its own version numbers (after the first real package release), move to option 1.

**The red run you have now:** leave it, or delete it for a clean list (Actions tab, open the run, the three dots, "Delete workflow run"). Until option 3 or 1 is in place, you can **cancel** the waiting NuGet run instead of rejecting it: a cancelled run is grey, not red.

## Kubernetes layout
**Guided deployment (k3s):** [deploy/scripts/README.md](scripts/README.md) describes `deploy/scripts/configsvc.sh`, which asks questions, creates the roles, Secrets and a private overlay, and applies it in the right order (migrate first). The step-by-step guide, the nginx example for an external load balancer, backup and restore, and troubleshooting are in [docs/manual/deploy-kubernetes.md](../docs/manual/deploy-kubernetes.md). Both are generic; every address in them is an Example.
The committed overlay `deploy/k8s/overlays/test` is the model the scripts follow. It holds placeholders for the image owner and version (`<GITHUB_OWNER>`, `<VERSION>`), the host names, the TLS Secret name and the Keycloak issuer. Do not put real values into tracked files; use a private overlay (`deploy/k8s/overlays/local-*/` is git-ignored).

`deploy/k8s/base` (Deployment with 2 replicas, rolling update with zero unavailable, PDB, Service, Ingress, migration Job,
retention CronJob, ExternalSecret placeholder) and `deploy/k8s/overlays/{dev,test,prod}` (namespace, image
registry/tag, Keycloak authority/audience, `Notifications__PollIntervalMs`, host, replicas: 2/2/3).
`deploy/k8s/components/admin-ui` holds the admin UI (own ServiceAccount, Deployment, Service, Ingress, and a NetworkPolicy rule for UI to API traffic); only `overlays/test` uses it so far. Render: `kubectl kustomize deploy/k8s/overlays/prod`. Replace every `example.invalid`, `REPLACE_*`, the image tag, and (test overlay) `<GITHUB_OWNER>` and `<VERSION>`.

Poll interval: 1000 ms in every environment (ADR-0003: keep at or below 2000 ms to hold the 5 s notification budget).

### Secrets
`base/externalsecret.yaml` references Azure Key Vault entries through External Secrets Operator (store name and secret
names are placeholders). Three connection strings are separated by privilege: API role, retention role, migration owner.
Only the migration Job gets the owner credential. Alternative with the same Secret name: Secrets Store CSI driver.

### Database roles (before the first migration)
The platform creates `configuration_api` and `configuration_retention` (see `deploy/db/create-roles.sql`; passwords come
from Key Vault, passed as psql variables). Migration 002 grants only to roles that exist, so if a role is created after
migrating, re-run the grant block of `002_grants.sql` as the schema owner. Roles must exist per environment database.

### Release order and migrations
(In the commands below and in the sections after this one, a word in angle brackets such as `<ns>` is a placeholder. Replace the **whole word, including the angle brackets**, with your value, for example `configuration`.
If you type the `<` by mistake, the shell reads it as "take input from a file" and the command fails in a strange way. The guided scripts in `deploy/scripts` have no placeholders.)

1. Create/verify DB roles and secrets (first deploy only).
2. Run the migration Job with the new image, wait for completion:
   `kubectl -n <ns> delete job configuration-migrate --ignore-not-found`, apply (with `-n <ns>` or the overlay namespace), then
   `kubectl -n <ns> wait --for=condition=complete job/configuration-migrate --timeout=10m`.
   The MigrationRunner holds a PostgreSQL advisory lock, so concurrent runs serialize. API replicas never migrate.
3. Roll out the Deployment (`kubectl apply -k deploy/k8s/overlays/<env>`; the Job manifest is part of the base, so for
   pipelines apply the Job first with `kubectl apply -k` limited by selector, or run it as an Argo CD PreSync hook).
4. Verify: `kubectl rollout status deploy/configuration-api`, `/health/ready`, a runtime snapshot read, SSE connect.

Migrations are forward-only. Recovery: roll back the Deployment image (`kubectl rollout undo`) only if the new schema is
backward compatible with the previous image (write migrations as expand-then-contract); otherwise ship a forward fix.
Database restore changes the revision epoch (ADR-0001/0003); clients handle it.

### Rotate epoch (manual, after a database restore)
`--job rotate-epoch` (API DB role) is a manual post-restore step, not scheduled: there is deliberately no CronJob. After restoring a
backup and before sending traffic, run it once so clients see a new epoch and resync:
`kubectl -n <ns> create job --from=cronjob/configuration-registry-sync rotate-epoch-manual --dry-run=client -o yaml`, change the
container `args` to `["--job","rotate-epoch"]`, create it with `kubectl -n <ns> create -f -` (the second kubectl needs `-n <ns>` too), then
`kubectl -n <ns> wait --for=condition=complete job/rotate-epoch-manual`.
Details: the backend "Operations runbook".

### Retention CronJob
Daily 02:17 UTC, `--job retention`, `concurrencyPolicy: Forbid`, uses only the retention role. Manual run:
`kubectl -n <ns> create job --from=cronjob/configuration-retention retention-manual`.
Alert on failed Jobs and on the job's failure log (no values are logged; the jobs have no metrics exporter).

### Registry-sync CronJob
Every 5 minutes (`*/5 * * * *`), `--job registry-sync`, `concurrencyPolicy: Forbid`, API DB role. Config keys: `KeycloakSync__ClientId`
(ConfigMap/overlays), `KeycloakSync__ClientSecret` (Secret `configuration-keycloak-sync`, ExternalSecret with placeholder Key Vault
ref), optional `KeycloakSync__Authority` (defaults to `Authentication__Authority`), `__AdminBaseUrl`, `__MarkerAttribute`,
`__PairApplicationAttribute`, `__PairOrganizationAttribute`, `__PageSize`. The Keycloak client needs view-clients and view-realm
(organizations) roles **and, on Keycloak 26.8+, the built-in client scope `kc-admin-api` as a Default scope** (without it the Admin REST API answers 401; the job then logs a hint and exits 1, see the README runbook). A wrong `KeycloakSync__ClientId` or `KeycloakSync__ClientSecret` makes the token request fail: the job logs `Keycloak token endpoint returned <status>` (usually 401, or 400 when service accounts are off) with a hint to check those two keys, and exits 1. A `__PageSize` below 1 is logged with the configured value and exits 1. These log lines carry only the HTTP status or the error kind (for example `ConnectionError`, `timeout`), the listing path, the configured PageSize and a fixed hint, never tokens, secrets or response bodies. Verified against Keycloak 26.8.2. This CronJob is the default registry source (owner decision Q1 B); suspend it only when running on the manual registry. Manual run:
`kubectl -n <ns> create job --from=cronjob/configuration-registry-sync registry-sync-manual`. `--force` (skips the mass-deactivation guard) is for manual runs only; never put it in the CronJob args. Append it to the
command of the manual Job only after confirming the deactivation is intended.

### Ingress, metrics exposure and NetworkPolicy
The Ingress publishes only `/v1` (add an `/openapi` path if the spec is meant to be public). `/metrics` and `/health*` answer only on the
operations port 9090 (404 on 8080); the Service exposes only 8080 (`http`) and the Ingress routes only `/v1`, so 9090 is never
published. Probes target 9090 (`ops`) and Prometheus scrapes it through the pod annotations. `base/networkpolicy.yaml` allows port 8080
only from the ingress controller namespace (`ingress-nginx`) and port 9090 only from the monitoring namespace (`monitoring`); both
names are placeholders, adjust per cluster. Kubelet probes come from the node and are not matched by namespace selectors: verify that
your CNI enforces NetworkPolicy and still lets node-originated probe traffic through (Calico, Cilium and Azure NPM do by default).

### PostgreSQL privileges for migrations (managed PostgreSQL)
The migration role needs `CREATE` on schema `public` and the privilege to run `CREATE EXTENSION citext` (on Azure Database for
PostgreSQL, allow-list `CITEXT` in the `azure.extensions` server parameter first; other providers have an equivalent allow-list or
require a superuser/`rds_superuser`-style role to create it once).

### Ingress and SSE
`GET /v1/runtime/changes` is a long-lived stream with a 15 s heartbeat. Required at any ingress/proxy/gateway:
response buffering off, read/idle timeout well above 15 s (set to 3600 s here), HTTP/1.1 to the upstream, no response
compression of `text/event-stream`, no session affinity. The base is for ingress-nginx; for Azure Application Gateway or
others set the equivalent request/idle timeout. Clients reconnect on timeout, so correctness never depends on the stream.

### Operational ownership and observability
Platform engineering owns the manifests, secrets wiring and DB roles; the backend owns entry points, health and metric
names. Scrape `/metrics` on port 9090 (commit counts, delivery latency, poll failures, authorization failures; some counters appear only after the first event). Retention and registry-sync results are not in `/metrics`: those jobs have no exporter, so read their job logs and the registry sync-status route.
Dashboards/alerts are not included yet.

## Later (not done; only after API, client package and admin UI are finished)
- Kubernetes for the admin UI (a first version is in `deploy/k8s/components/admin-ui`, used by the test overlay and not run on a cluster; HSTS, production overlay and monitoring remain): Deployment (read-only root filesystem, `emptyDir` on `/tmp`, runAsNonRoot 101, probes on `/ui-health`,
  small resources), Service, ConfigMap with the `UI_*` values per environment, Ingress path `/` on its own host (it may share the API host: `/v1` keeps going
  straight to the API), HSTS at the ingress, NetworkPolicy. Set `UI_API_UPSTREAM` to the full service name (nginx does not use DNS
  search domains).
- CI: add `check:api`, `check:examples` and the mock browser tests (`e2e:mock`) to the UI job.
- Keycloak redirect URI, web origin and post-logout URI of `configuration-admin-ui` per environment.

## Before production (open items)
- [ ] Rotate the client secrets used on the dev realm (consumer pair client, registry-sync client and any other confidential client) and the dev test-user passwords. The shared dev test-user password (admin, editor and shared test users of `configuration-dev`) appeared in a local session log on 2026-12-04; the owner decided to change it when the whole product is finished. **Never reuse a dev secret in production**: production secrets are generated for the production realm and stored only in Key Vault or the approved secret store.
- [ ] `Authorization__OrganizationClaimsEnabled` stays `"false"` in test and production (`base/configmap.yaml`). It is approved for dev only (ADR-0002, 2026-12-03); enabling it elsewhere needs the AC6 evidence (`docs/keycloak/README.md`) and the owner's confirmation of the role and scope names (Q11).
- [ ] No test-only password-grant client (`configuration-verify`) in the production realm.
- [ ] PostgreSQL on the k3s cluster (for IT): close the outside `LoadBalancer` port and set the data volume to `Retain`. See `docs/manual/deploy-kubernetes.md`, section 9 (the notes are for IT; nothing is changed by the scripts or the guide).

## Validation status
Done locally: `docker build` and run as non-root, `docker compose config`, `kubectl kustomize` for all overlays, full compose startup
(`/health/ready` 200 on 9090 and 404 on 8080, api healthcheck healthy). Admin UI image: runs read-only and non-root in compose; headers,
`/v1/admin/` pass-through, 404 for other `/v1` paths, nginx-made error headers and the sign-in redirect checked; screens checked for policy violations in a headless browser with sign-in and API
answers faked in the browser. Real sign-in is not yet tested.
Not done: cluster apply (no authorized cluster), `kubeconform`/yamllint (not installed), CI and release runs on GitHub (the workflow YAML was parsed, and the same build, test, pack, npm and Docker commands were run locally).
