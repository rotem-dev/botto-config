# Configuration Service

Central configuration API (.NET 10, PostgreSQL). Design: `docs/01-configuration-api.md` and the ADRs in `docs/decisions/`.
User manuals: [docs/manual/README.md](docs/manual/README.md). Publishing the client package: [docs/manual/publishing-nuget.md](docs/manual/publishing-nuget.md). Deploying to Kubernetes (k3s): [docs/manual/deploy-kubernetes.md](docs/manual/deploy-kubernetes.md), with guided scripts in [deploy/scripts/README.md](deploy/scripts/README.md). Postman against a deployed environment: [postman/README.md](postman/README.md#postman-against-a-deployed-environment).
Contract: `openapi/v1.yaml` (examples in `openapi/examples/`). The API tests check that the implemented `/v1` routes equal it.

## Author and license
Created by **Rotem Hershkowitz**. Free to use, change and share under the [MIT License](LICENSE). Please keep the copyright notice and the license text in copies of the code, and mention the author in your own README or credits when you can.

## Layout
- `src/ConfigurationService.Domain` - resolution, validation, change-set, rollback, shared-grant and registry-sync and admin-registry services, retention job, access policy and visibility filter, persistence ports. No Npgsql, EF or SQL.
- `src/ConfigurationService.Persistence.PostgreSql` - the PostgreSQL provider and its SQL migrations (PostgreSQL 15+).
- `src/ConfigurationService.Api` - ASP.NET Core host: JWT validation and the principal policy (`Auth/`), problem details (`Http/`), runtime snapshot and SSE (`Endpoints/RuntimeEndpoints.cs`, `Runtime/`), admin routes (`Endpoints/AdminEndpoints.cs`), job host (`Jobs/`), metrics (`Observability/`).
- `src/ConfigurationService.Client` - the .NET client package `Botto.Config.Client` (ADR-0004; the C# namespace is still `ConfigurationService.Client`); usage in the [client manual](docs/manual/client-manual.md) (its `README.md` is a short start). Pack locally with `dotnet pack src/ConfigurationService.Client -c Release -o local-results/packages`.
- `samples/ConfigurationService.Client.Sample` - a worker that uses the package; its `README.md` shows how to run it against the local stack.
- `tests/*.UnitTests` (in-memory fakes, token parsing), `tests/*.IntegrationTests` (real PostgreSQL via Testcontainers, full HTTP pipeline with test-signed JWTs, two API replicas on one database; the client against that API in `Client/`), `tests/ConfigurationService.Client.Tests` (client unit tests, no Docker), `tests/*.TestSupport`.
- `docs/keycloak` - AC6 realm fixture, verification script and checklist (registry sync verified against Keycloak 26.8.2; the rest of the realm checklist is still to be run).

## Prerequisites
.NET SDK 10 and Docker (integration tests start `postgres:16` through Testcontainers). No secrets are needed or stored; tests mint JWTs with a key generated per run.

## Build and test
```
dotnet build
dotnet test                                        # everything (needs Docker)
dotnet test tests/ConfigurationService.UnitTests   # no Docker needed
```

## Admin UI
`web/admin-ui/` (React). Start everything locally with `docker compose -f docker-compose.dev.yml up -d --build` (or `scripts/start-admin-ui.ps1`) and open http://localhost:4200; organization claims for the editor users, stopping and development: `web/admin-ui/README.md`.

## Local checks against the dev realm
`scripts/run-local-checks.ps1` starts the compose stack, runs the registry sync, the token-shape check and the Postman collection (needs the git-ignored secrets file). Organization-derived authorization is off; add `-OrgClaimsEnabled` to run the local API with it on (for that run only; it is recreated with it off at the end) and assert the pair-editor behavior (dev only). Without the flag the script recreates the API with it off.

**Before production:** rotate the dev client secrets and never reuse them in production (`deploy/README.md`, "Before production").

## Running the API
Entry points (same image; the Dockerfile/Kubernetes manifests use these names):
```
dotnet ConfigurationService.Api.dll                       # the API (default)
dotnet ConfigurationService.Api.dll --job migrate         # forward-only migrations (schema owner), never run by replicas
dotnet ConfigurationService.Api.dll --job retention       # prune change sets older than 2 years (retention role)
dotnet ConfigurationService.Api.dll --job registry-sync   # DEFAULT registry source (Q1 B): sync tenants/applications/pair clients from Keycloak (API role); the admin-managed registry (fallback A) stays a supported manual fallback
dotnet ConfigurationService.Api.dll --job registry-sync --force   # skip the mass-deactivation guard (operator confirmed the loss)
dotnet ConfigurationService.Api.dll --job rotate-epoch    # new revision epoch; run after a database restore (API role)
```
Jobs exit 0/1 (2 for bad usage), log counts only, and use their own connection string.

| Setting (env form `A__B`) | Meaning | Default |
|---|---|---|
| `ConnectionStrings:Configuration` / `Retention` / `Migrations` | API role / retention role / schema owner | required per process type |
| `Authentication:Authority` (or `Issuer`), `Audience` | issuer and audience of this environment | required (startup fails without them) |
| `Authentication:RequireHttpsMetadata`, `AllowedAlgorithms`, `ClockSkewSeconds` | JWT validation | true, RS256+ES256, 60 (max 60) |
| `Authentication:RequiredScope`, `ScopeClaim` | API scope (ADR-0002 Q11, configurable) | `configuration-api`, `scope` |
| `Authentication:PlatformAdminRole` | `{Type, ClientId, Name}`; client role on the audience client | `platform-admin` |
| `Authentication:PairEditorRole`, `ClientIdClaims`, `HumanIndicatorClaims` | pair editor role; consumer identity claims; human session claims | `configuration-editor`, `azp`+`client_id`, `sid` |
| `Authorization:OrganizationClaimsEnabled` | organization-derived pair-editor authorization | **false**; approved for dev only (ADR-0002, 2026-12-03), off in test and production until AC6 evidence and Q11 (`docs/keycloak`) |
| `Notifications:PollIntervalMs` | revision poll interval (ADR-0003; keep at most 2000) | 1000 |
| `Notifications:HeartbeatSeconds`, `RegistryRecheckSeconds` | SSE heartbeat; registry re-check of open streams | 15, 60 |
| `Service:EnvironmentName` | label shown by `/v1/admin/me` | `dev` |
| `Limits:*` | size limits (ADR-0002 Q4) and schema evaluation bounds: `SchemaEvaluationTimeout` (2 s), `RegexMatchTimeout` (100 ms), `RequestValidationBudget` (5 s), `MaxConcurrentSchemaEvaluations` (max(2, cores/2); beyond it 503 + `Retry-After`), `MaxCompiledSchemas` (256), `MaxReferenceChainDepth` (32) and `MaxReferenceExpansion` (10000) (caps on local `$ref` chains and fan-out, 422 `limit_exceeded`), `StuckEvaluationGrace` (30 s) and `FailReadinessOnStuckSlots` (true), `RequireEffectiveRegexGuard` (true) | per ADR |
| `RegistrySync:MaxDeactivationPercent`, `MaxDeactivationCount` | per entity type (tenants, applications, service accounts): abort a sync that would deactivate more than this share (%) or number of that type's active entries, or that reads an empty registry (unless `--force`) | 50, 50 |
| `RegistrySync:Tenants`, `Applications`, `ServiceAccounts` | per-type override `{MaxPercent, MaxCount}` of the two defaults above | inherit |
| `Retention:RetentionYears`, `BatchSize` | history retention window (the job refuses less than 2 years) and batch size | 2, 100 |
| `Service:OperationsPort` | serve `/health/*` and `/metrics` only on this local port (also add it to `ASPNETCORE_HTTP_PORTS`, e.g. `8080;9090`); that port answers 404 for everything else, `/v1` included (before authentication). Unset = operations routes stay on the main listener (not fail-closed: restrict them at the network layer) | unset |
| `KeycloakSync:*` | read-only admin client for the registry sync (secret from Key Vault/env) | - |

Operations endpoints (outside `/v1`, anonymous; set `Service:OperationsPort` to serve them on an internal listener only, otherwise restrict them at the network layer):
`/health/live` (`/healthz`), `/health/ready` (`/readyz`: repository reachable, a dispatcher poll within `ReadinessMaxPollAgeSeconds`, the regex timeout guard in effect unless `Limits:RequireEffectiveRegexGuard=false`, and not every schema evaluation slot stuck unless `Limits:FailReadinessOnStuckSlots=false`), `/metrics` (Prometheus text:
`configuration_commits`, `configuration_refresh_failures`, `configuration_delivery_latency`, `configuration_authz_failures`, `configuration_sse_connections`,
`configuration_retention_*`, `configuration_registry_sync_*` (`..._blocked{entity_type}` for guard refusals; job processes do not export metrics, the job log carries the same facts), `configuration_schema_evaluation_stuck_slots` / `_in_flight` / `_slots` / `_abandoned`, `configuration_regex_guard_failures`, `configuration_readiness_failures{reason}`; labels are coarse reason codes only).

## Behavior notes
- Authentication: bearer JWT, issuer/signature(JWKS)/exp/nbf/audience/scope, RS256/ES256 only. 401 with `WWW-Authenticate` for token problems, 403 for a valid token without permission for the route class. Every route declares a class (`Runtime`, `Admin`, `AdminOnly`); anything else is denied.
- Principal policy order: consumer (client identity matches an active service account, never with a human session) > platform administrator (dedicated role in the trusted top-level location) > pair editor (per organization by stable id, nested roles only, switch off by default) > shared editor (top-level role references matched against shared grants). Visibility = edit set: active, user-editable key (Q2 B) at a pair scope of the caller's pairs (Q3 B) or an explicit (key, scope) grant.
- Visibility is applied inside the repository queries (definitions, values, effective values, history, counts); hidden and missing are both 404; for mutations forbidden and unknown keys give the identical 403 (operation index only); administrators get 422 for unknown keys.
- Runtime: snapshot ETag is the weak revision (`W/"{epoch}.{number}"`); the SSE stream sends the current revision on connect, then revision-only events, heartbeat comments, and closes on token expiry or service-account deactivation (re-checked every 60 s). Each replica polls the revision (no LISTEN/NOTIFY) so delivery needs no inter-replica communication.
- Idempotency-Key on `POST /v1/admin/change-sets` replays a committed response per replica for 10 minutes (best effort; the version checks remain the real retry safety). The key is bound to the request body: the same key with a different body is 422 `idempotency_key_reuse`.
- History: a partially visible change set shows only its visible operations and timestamp; its `note` and `actor` are withheld. `rollbackEligible` in the list is a cheap hint; the rollback preview is authoritative.
- Request bodies with duplicate JSON keys are 400 `invalid_json`. JSON Schemas with dangling or self-looping local `$ref`s are rejected at definition time (422 `invalid_schema`).
- Key names (ADR-0004): segments separated by `.` or `:` are not empty (422 `invalid_name`), and no name may equal another or sit below it once `.` counts as `:` and case is ignored, retired keys included (422 `name_collision`; the same name in another case is 409 `name_taken`). Objects in `json` values need non-empty property names without `:` that differ by more than case (422 `invalid_property_name`).
- Logs and metrics never contain setting values, keys, tokens or credentials (tested); the one exception is a failed migration data check, which names the keys to fix.

## Migrations
Forward-only SQL files in `src/ConfigurationService.Persistence.PostgreSql/Migrations`, applied by `--job migrate` (`MigrationRunner`, advisory-locked).
The roles `configuration_api` and `configuration_retention` are created by the platform; grants apply only to roles that exist.

**Privileges the migration role (`ConnectionStrings:Migrations`, the schema owner) needs on a managed PostgreSQL** (PostgreSQL 15+):
- `CREATE` on the database (for `CREATE SCHEMA config`) and `CREATE` on schema `public` (the runner keeps its bookkeeping table `public.schema_migrations` there; PostgreSQL 15+ no longer grants `CREATE` on `public` to everyone, so grant it explicitly).
- Permission to create the `citext` extension (`CREATE EXTENSION IF NOT EXISTS citext` in migration 001). On Azure Database for PostgreSQL Flexible Server, add `CITEXT` to the `azure.extensions` server parameter first; on other managed services use a role that may create trusted extensions (citext is a trusted extension since PostgreSQL 13, so the database owner suffices where the service allows it) or have an administrator run `CREATE EXTENSION citext;` once.
- `gen_random_uuid()` (core since PostgreSQL 13) is used by migration 001 and by `--job rotate-epoch`.
The API role and the retention role never need these.
Migration `003_registry_sync_log.sql` adds the registry sync run table (API role: SELECT/INSERT).
Migration `004_registry_admin.sql` adds `row_version` and `source` (`manual`|`sync`) to the registry tables, the append-only `registry_change` audit table (API role: SELECT/INSERT only) and conflict columns on `registry_sync_run`; forward-only, no new roles.
Migration `005_client_path_rules.sql` (ADR-0004) changes nothing; it checks existing data and stops when two active keys collide as .NET configuration paths or an active `json` key holds an unusable property name. The migration job then exits 1 and logs the key names and counts (never values): retire one key of each pair (or correct the values) and run the job again. Retiring needs the API that is still running from the previous release.

## Registry (Keycloak sync is the default; admin-managed registry is the manual fallback)
The registry is filled by the Keycloak sync (`--job registry-sync`, CronJob every 5 minutes; owner decision Q1 B, ADR-0002 "Owner decision: sync is the primary source again"). The sync client (`configuration-registry-sync`) needs the `realm-management` roles `view-clients` and `view-realm` (organizations) **and, on Keycloak 26.8+, the built-in client scope `kc-admin-api` as a Default scope** (without it the Admin REST API answers 401 even with correct roles; see `docs/keycloak/README.md` section 4a). Organizations (`GET /admin/realms/{realm}/organizations`: id, alias, name) become tenants; clients with `configuration.application=true` become applications; service-account clients with `configuration.application-client-id` and `configuration.organization-id` become consumer accounts. Platform administrators can still maintain the registry by hand under `/v1/admin/registry/` (fallback A; see `openapi/v1.yaml`, ADR-0002). Manual bootstrap with administrator calls only: register tenants (Keycloak organization id + alias), applications (logical client id) and one consumer service account per application-tenant pair; the consumer then receives the snapshot of exactly that pair. Entries carry `source` = `manual` or `sync`; both sources can be used side by side. **Precedence (report-only): manual entries are flagged `source=manual` and always win; the sync never overwrites or deactivates them, it only reports the disagreement as a conflict (`GET /v1/admin/registry/sync-status`, `conflictDetails`). For sync-sourced rows Keycloak wins for all Keycloak-derived fields (alias, display name, binding, active state).** An administrator edit of a sync row adopts it as manual. The sync needs `KeycloakSync:*`. Every registry change is audited (`GET /v1/admin/registry/changes`), takes effect for authorization on the next request and ends the open streams of a deactivated consumer within the poll interval. Metrics: `configuration_registry_changes{entity,op}`, `configuration_registry_rejected{entity,reason}`, `configuration_registry_sync_conflicts`. The deploy manifests ship the registry-sync CronJob, the default way to keep the registry current; suspend it (`spec.suspend: true`) only when running on the manual registry.

## Operations runbook

**After restoring a database backup (revision epoch).** Revisions are a pair `(epoch, number)`; clients ignore revisions that are equal to or older than the one they hold *within the same epoch*. A restore brings back the epoch stored in the backup, and the revision number may be lower than what clients saw, so clients would keep their newer, now wrong, snapshot. The epoch does **not** change by itself (this is a manual step, not automatic):
1. Restore the database and start (or keep) the API replicas.
2. Run `dotnet ConfigurationService.Api.dll --job rotate-epoch` once, with `ConnectionStrings:Configuration` set (the API role is enough; the job takes the same row lock as writers, so replicas may keep serving). It logs the unchanged revision number.
3. Every replica notices the new epoch on its next poll (about a second), publishes a revision event to all open streams, and clients refetch their snapshot (their old `ETag` no longer matches). Check `configuration_delivery_latency` / the SSE reconnects if in doubt.
Skipping step 2 after a restore to an older backup can leave consumers on stale values without any error.

**Registry sync reports conflicts (`conflicts` in `GET /v1/admin/registry/sync-status`).** Keycloak disagrees with a manual registry entry (different alias, binding or pair holder). Nothing was applied for those entries and the manual entries are untouched. Compare `conflictDetails` (identifiers and reason codes) with the realm and either correct the manual entry through `/v1/admin/registry/` or fix Keycloak.

**Registry sync fails with a Keycloak Admin API 401/403 (job exit code 1; the log says "Keycloak Admin API returned 401. ... check the kc-admin-api client scope").** On Keycloak 26.8+ the sync client needs the built-in client scope `kc-admin-api` as a **Default** scope (so the token carries scope `kc-admin-api` and `aud` `https://<host>/auth/admin/realms/<realm>`) in addition to the `realm-management` roles `view-clients` and `view-realm` (organizations). Roles alone give 401. Fix the client in Keycloak (Clients, `configuration-registry-sync`, Client scopes, add `kc-admin-api` as Default), then re-run `--job registry-sync`; the failed run wrote nothing. A failure of the token request itself (wrong client id or secret) logs `HttpRequestException` and is a different problem. Meanwhile the manual registry routes keep working.

**Registry sync refused to run (`empty_source` or `mass_deactivation_blocked` in `GET /v1/admin/registry/sync-status`, job exit code 1).** The source (Keycloak) reported an empty registry or far fewer tenants/applications/pair clients than are active. Nothing was written. Check the realm, the sync client and its permissions; if the loss is real, re-run `--job registry-sync --force`. The guard applies per entity type (tenants, applications, service accounts); the job log names the types over their threshold (warning "blocked by the deactivation guard") and the run is recorded in the sync status. Thresholds: `RegistrySync:*`.

**Readiness 503 "schema evaluation slots exhausted" (`configuration_schema_evaluation_stuck_slots` equals the slot count).** JsonSchema.Net cannot cancel an evaluation, so one that runs past `SchemaEvaluationTimeout + StuckEvaluationGrace` keeps its thread and slot until it ends, and the replica answers 503 for schema validation. Readiness fails so the replica leaves the load balancer; if the evaluations never end, restart the pod (liveness is deliberately unaffected). Definitions whose `$ref` chains or fan-out exceed the caps are refused at definition time, which removes the main source of runaway evaluations.

**Readiness 503 "regex timeout guard not in effect" / startup warning "regex match timeout could not be applied".** A JsonSchema.Net upgrade renamed the private field that `RegexGuard` rewrites. Pin the previous library version or update `RegexGuard`; `Limits:RequireEffectiveRegexGuard=false` accepts the library's 5 s default for patterns (the per-evaluation timeout and the slot cap still hold).

**Retention** refuses a window below 2 years (job exit code 1, nothing deleted): fix `Retention:RetentionYears`.

## Known limits
See "Implementation status and limits" in `docs/decisions/openapi-outline.md`.
