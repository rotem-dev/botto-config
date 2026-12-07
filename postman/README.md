# Postman collection for the Configuration API (v1)

Files:

- `ConfigurationService.postman_collection.json`: Postman collection v2.1 with every `/v1` route of `openapi/v1.yaml` (all methods), assertions, and an
  **Acceptance walkthrough** folder ordered for the six acceptance checks of `docs/01-configuration-api.md`.
- `ConfigurationService.local.postman_environment.json`: environment with non-secret defaults and empty `secret` fields.

The registry comes from the Keycloak sync by default; the admin-managed registry routes (manual fallback A, `/v1/admin/registry/...`) are in `openapi/v1.yaml` and in the collection (folders **Bootstrap registry** and **Admin: registry (fallback A)**). Neither file contains a secret or a token. Tokens, ETags,
row versions and ids are written to **collection variables** by the test scripts (they stay in your local Postman, not in the environment file).
Status: run with newman against the local compose API and the dev realm `configuration-dev` through `scripts/run-local-checks.ps1` (2026-12-03: sync default, `-OrgClaimsEnabled` and `-SkipSync -ManualRegistry` passes without failed assertions). Not run against a test or production environment.

## 1. Start the API locally

```powershell
docker compose -f docker-compose.dev.yml up --build
```

| What | URL |
|---|---|
| API (`baseUrl`) | http://localhost:8080 |
| Operations listener (`opsUrl`): `/health/ready`, `/healthz`, `/readyz`, `/metrics` (404 on 8080) | http://localhost:9090 |
| PostgreSQL | 127.0.0.1:5432 (dev-only passwords from the compose file) |

The API validates bearer JWTs against a Keycloak authority and **needs a reachable Keycloak** to start validating (it fetches the realm metadata and keys).
The compose file does not contain Keycloak. It reads the authority from the environment (default
`http://host.docker.internal:8081/realms/configuration-dev`) and the audience (default `configuration-api`):

```powershell
$env:DEV_KEYCLOAK_AUTHORITY = 'https://keycloak-test.example/realms/configuration-test'   # the owner's test Keycloak
$env:DEV_API_AUDIENCE       = 'configuration-api'
docker compose -f docker-compose.dev.yml up --build
```

You can also put `DEV_KEYCLOAK_AUTHORITY=...` in a git-ignored `.env` next to the compose file. These map to `Authentication__Authority` and
`Authentication__Audience` in the `api` service. Notes:

- The token `iss` must equal the authority **exactly** (scheme, host, port, path; `Authentication:Issuer` defaults to the authority). Request tokens through
  the same base URL the API uses, otherwise every call is 401. `RequireHttpsMetadata` is `false` in the compose file, so `http` works for a local Keycloak.
- To use another setting that compose does not expose (for example `Authentication__Issuer`, `Authentication__PlatformAdminRole__Name`), add a local, uncommitted
  `docker-compose.override.yml` with `services: api: environment: { ... }` instead of editing the compose file.
- Optional local Keycloak (test only), reachable by the API container and by Postman under the same name:

  ```powershell
  docker run --rm -p 8081:8080 -e KC_BOOTSTRAP_ADMIN_USERNAME=admin -e KC_BOOTSTRAP_ADMIN_PASSWORD=<choose-a-local-value> `
    -e KC_HOSTNAME=http://host.docker.internal:8081 quay.io/keycloak/keycloak:26.8.2 start-dev
  ```

  Then follow `docs/keycloak/README.md` to build the realm `configuration-test` (the fixture needs manual completion), and set
  `DEV_KEYCLOAK_AUTHORITY=http://host.docker.internal:8081/realms/configuration-test`. On Windows with Docker Desktop `host.docker.internal` also resolves on the host.

### Registry: Keycloak sync (default), manual bootstrap (fallback)

The API only knows tenants, applications and consumer service accounts once they are in its registry. Without entries the consumer is 403 and the tenant and application
selectors are empty. The default (owner decision Q1 B) is the Keycloak registry sync, which `scripts/run-local-checks.ps1` runs for you. The manual administrator API stays usable as a fallback. Pick one way:

1. **Keycloak sync (default): `scripts/run-local-checks.ps1`** runs `docker compose run --rm api --job registry-sync` with `REGISTRY_SYNC_SECRET` from your git-ignored secrets file (in memory only), then compares `GET /v1/admin/registry/sync-status` and the registry lists with the expectation: tenants `acme` and `beta`, application `billing`, service account `billing-acme` for billing/acme. `-SkipSync` skips the job.
2. **Manual fallback, Postman folder `Bootstrap registry`** (section 5a). Idempotent walkthrough with assertions; use it when the sync is unavailable or to create entries by hand.
3. **Manual fallback, `scripts/run-local-checks.ps1 -ManualRegistry`**: gets a platform-admin token (used for registration only; it has NO organization claim), reads the organization ids from the human member tokens (editor-both gives acme and beta, editor-acme is the fallback for acme), registers tenants, application and service account (GET first, 409 tolerated), then runs newman.
4. By hand with the requests of folder **Admin: registry (fallback A)**.

The sync (`api --job registry-sync`, `GET /v1/admin/registry/sync-status`) needs the sync client `configuration-registry-sync` to have the built-in client scope **`kc-admin-api`** as a Default scope (Keycloak 26.8+) plus the realm-management roles `view-clients` and `view-realm`; without the scope the Admin REST API answers 401 (the job logs a hint and exits 1; see `docs/keycloak/README.md` section 4a). Manual entries (`source=manual`) always win over sync entries: the sync never overwrites or deactivates them and only reports conflicts; sync-sourced rows follow Keycloak (see `openapi/v1.yaml`).

## 2. Import and configure

1. Postman: Import both JSON files. Select the environment **ConfigurationService local**.
2. Edit the environment: `keycloakBaseUrl` (the same base the API's authority uses), `realm`, and the secret fields `consumerClientSecret`, `adminPassword`,
   `editorPassword`, `editorBothPassword`, `sharedPassword`. Leave them empty in anything you export or share. Use *current value* only (not *initial value*) so they are not synced to the cloud.
3. The realm default is `configuration-dev`. The other defaults follow `docs/keycloak/realm-fixture.json`: clients `configuration-verify` (test only) and `billing-acme`, users `admin-user`, `editor-acme`, `editor-both`, `shared-user`, tenant alias `acme` (second tenant `beta`), application `billing`.
4. `orgClaimsEnabled` (environment) must mirror the API setting `Authorization__OrganizationClaimsEnabled`. It is **`false`** by default, and then the editor requests assert **403**. `true` is for dev only (ADR-0002, 2026-12-03): `scripts/run-local-checks.ps1 -OrgClaimsEnabled` sets both for the run and recreates the API with the switch off at the end; it needs `VERIFY_EDITOR_BOTH_PASSWORD`.
5. `skipSse` (environment, default `false`): `true` skips the two open-ended SSE requests. `scripts/run-local-checks.ps1` sets it and checks the first SSE frame itself.

| Variable | Where | Meaning |
|---|---|---|
| `baseUrl`, `opsUrl` | environment | API and operations listener |
| `keycloakBaseUrl`, `realm` | environment | Token endpoint is `{{keycloakBaseUrl}}/realms/{{realm}}/protocol/openid-connect/token` |
| `verifyClientId`, `consumerClientId` | environment | Test password-grant client; consumer service-account client |
| `adminUsername`, `editorUsername`, `editorBothUsername`, `sharedUsername`, `tenantAlias`, `otherTenantAlias`, `applicationName` | environment | Fixture names |
| `orgClaimsEnabled`, `skipSse` | environment | Mirror of the API switch; skip the SSE requests in unattended runs |
| `consumerClientSecret`, `adminPassword`, `editorPassword`, `editorBothPassword`, `sharedPassword` | environment, type `secret`, empty | Fill locally |
| `adminToken`, `editorToken`, `consumerToken`, `sharedToken` | collection (set by scripts) | Bearer tokens, 5 minutes lifetime: re-run the Auth request when you get 401 |
| `orgIdAcme`, `orgIdBeta`, `serviceAccountId`, `tenantEtag`, `tenantBEtag`, `applicationEtag`, `serviceAccountEtag`, `runtimeEtag`, `runtimeRevision`, `tenantId`, `tenantBId`, `applicationId`, `definitionId`, `definitionVersion`, `hiddenDefinitionId`, `changeSetId`, `updateChangeSetId`, `hiddenChangeSetId`, `rollbackSourceId`, `rollbackChangeSetId`, `rollbackExpected`, `grantId`, `v_global`, `v_application`, `v_tenant`, `v_pair`, `v_pair_prev`, `runSuffix`, `demoName` | collection (set by scripts) | ETag, ids and row versions between requests |

## 3. Get tokens (folder `Auth (Keycloak)`)

| Request | Grant | Notes |
|---|---|---|
| Consumer token | `client_credentials`, client `billing-acme` | Production-style flow. Asserts audience, scope, lifetime, no `sid`, `azp` |
| Admin token | `password`, client `configuration-verify`, user `admin-user` | **TEST REALM ONLY.** The password grant is deprecated and is enabled only on the throw-away fixture client. Never enable it in production |
| Editor token | `password`, user `editor-acme` | **TEST REALM ONLY.** Logs the keys of the `organization` claim to the Postman Console |
| Shared-user token | `password`, user `shared-user` | **TEST REALM ONLY** |

Each request stores its token in the matching collection variable and asserts `aud` contains `configuration-api`, `scope` contains `configuration-api`, and lifetime at most 300 s.

## 4. Folders

`Auth (Keycloak)`, `Bootstrap registry`, `Runtime (consumer)`, `Admin: identity and selectors`, `Admin: registry (fallback A)`, `Key definitions`, `Settings`, `Change sets`, `History`, `Rollbacks`, `Shared grants`,
`Authorization negatives` (401 without token, 403 wrong principal class, ops port), `Acceptance walkthrough`, and `Editor authorization (organization claims)`. Area folders can be run alone but depend on earlier ones
(create the key definition, then change sets, then history/rollback). `Rollbacks` creates its own mixed (visible plus hidden key) change set for the editor denial. Run `Key definitions > POST retire` last, because a retired key is no longer editable.

A collection-level test asserts `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on every `/v1/admin` response, whatever the status or persona.
The admin UI additions (ADR-0005) are asserted per persona: `pairs` on `/me`, `creatableScopes`, `fallback` and the `definitionId` filter on `/settings`, the `tenantId` and `applicationId` filters on `/history`, and key `name` and `type` in history and rollback preview.

`Editor authorization (organization claims)` (E1 to E28) is self-contained: own tokens, ids and key definitions; it needs the registry with `acme`, `beta`, `billing` and `billing-acme`. With `orgClaimsEnabled=true` `editor-acme` and `editor-both` are pair editors in `acme` only: own pair values of user-editable keys are readable and writable, tenant scope, hidden keys and `beta` writes are 403, and reading `beta` (or an unknown tenant) is 200 with nothing disclosed. With `false` every editor request expects 403.

Behaviors asserted: 401 with `WWW-Authenticate`; 403 for a valid token on the wrong route class (consumer on admin, admin on runtime); 404 for unknown or not visible ids; 409 `stale_version` with operation index
and `currentVersion`; 422 `out_of_range` pointing at the operation value; 428 for a missing `If-Match` on key-definition update and retire; 304 with `If-None-Match`; Idempotency-Key replay and reuse (422 `idempotency_key_reuse`).

### The SSE route (`GET /v1/runtime/changes`)

Postman is not a streaming test tool. A normal request keeps the connection open and runs its tests only when it ends (token expiry within 5 minutes, request timeout, or Cancel). Recent Postman versions show streamed events in the
response pane while it is open; older ones may show nothing until it closes. Set a request timeout (Settings) of about 20 seconds to end it. The frames (`id`, `event: revision`, `data` with revision only, 15 s comment heartbeat) are described in the request.
Under newman set `skipSse=true`, otherwise each SSE request blocks until the token expires; the runner does this, checks the first frame itself and also runs newman with per-request, per-script and whole-run timeouts.
The five-second delivery check and reconnect and restart behavior are better verified with `curl -N -H "Authorization: Bearer <token>" -H "Accept: text/event-stream" http://localhost:8080/v1/runtime/changes` in a second window while you commit a change set in Postman.

## 5a. Bootstrap registry (folder `Bootstrap registry`, manual fallback when the Keycloak sync is not used)

Run the folder top to bottom with the Collection Runner (secrets `adminPassword` and `consumerClientSecret` filled in the environment):

| Step | What | Expects |
|---|---|---|
| B0 | Admin token, used for every registration call. The admin is not an organization member, so this token has **no `organization` claim**; ids are not read from it | 200 |
| B0a | editor-both token (member of acme and beta): stores `orgIdAcme` and `orgIdBeta` from `organization.<alias>.id`. Skipped without `editorBothPassword` | 200 |
| B0b | editor-acme token: fallback for `orgIdAcme` only; skipped when B0a already captured it or `editorPassword` is empty | 200 |
| B1 | `GET /v1/admin/me`: administrator with `manageRegistry`; asserts `orgIdAcme` was captured | 200 |
| B2, B3 | Register tenant `acme` (org id = `orgIdAcme`), then list to resolve id and version | 201 first run, 409 on re-run |
| B4, B5 | Register tenant `beta` (needs `orgIdBeta`; **skipped when no member token carried `organization.beta`**, e.g. without `editorBothPassword`: set the collection variable `orgIdBeta` by hand from Keycloak, Organizations, beta, to register it) | 201 / 409 |
| B6, B7 | Register application `billing` and resolve it | 201 / 409 |
| B8, B9 | Register service account `billing-acme` for the billing/acme pair and resolve it | 201 / 409 |
| B10 to B13 | Duplicate tenant, PUT without If-Match, PUT with a stale If-Match, PUT with the current If-Match (**B13 runs only when B3 saw `source=manual`** and is skipped otherwise, because a manual save would adopt a sync-owned tenant as manual) | 409, 428, 409, 200 |
| B14, B15 | Consumer token, then the runtime snapshot as the consumer | 200 (403 = pair not registered or inactive) |

Versions are the ETag values (`"<version>"`) kept in `tenantEtag`, `applicationEtag`, `serviceAccountEtag`. Afterwards folder **Admin: registry (fallback A)** exercises every registry route
(list, get, duplicate/invalid create, update, deactivate/activate, audit changes, 403/401 negatives). Update, deactivate and activate act only on manual scratch entries (`postman-scratch`, `postman-scratch-app`, `postman-scratch-sa`, created by the **Scratch entries** subfolder and left in the registry), never on synced rows; deactivate and activate run as a pair and leave the entries active.

Offline check of the collection (JSON, script syntax, every operation of `openapi/v1.yaml` covered, no secrets): `node postman/check-collection.js`.

## 5. Acceptance walkthrough

Run `Acceptance walkthrough` with the Collection Runner (or request by request) in order, starting with `Prepare`. Use a test environment.

1. **Check 1, four-scope fallback.** Creates one value at global, application, tenant and pair, asserts the effective value and source scope, deletes level by level and asserts each fallback, and compares with the consumer snapshot. Unrelated tenants and applications: add a second pair by hand and confirm it does not leak.
2. **Check 2, pair confinement and shared grants.** Editor writes the own tenant (needs org claims ON, else 403) and another tenant (403); admin creates a shared grant, the shared user writes only the granted key and scope, pair scope is 403.
3. **Check 3, hidden keys.** Mixed change set with a hidden key; editor cannot list, write, or infer it, history is `partiallyVisible`, and the editor's rollback is denied generically with zero changes. Identical 403 for a forbidden and an unknown definition id.
4. **Check 4, atomicity and rollbacks.** Invalid (422) and stale (409) batches change nothing; grouped rollback preview then commit; a second commit with old versions is 409; history shows a new `rollback` entry. Two-year pruning: run `docker compose -f docker-compose.dev.yml --profile retention run --rm retention` and check live values remain.
5. **Check 5, consumer.** Snapshot, `If-None-Match` 304, SSE (see above), consumer 403 on admin routes, admin 403 on runtime. Reconnects and API restart: `docker compose -f docker-compose.dev.yml restart api`, get a fresh token if needed, repeat the conditional GET.
6. **Check 6, Keycloak verification.** Follow `docs/keycloak/README.md` and run `docs/keycloak/verify-tokens.ps1`. **Organization-derived authorization is OFF by default** (`Authorization__OrganizationClaimsEnabled=false`).
   In **dev only** (approved, ADR-0002, 2026-12-03): `scripts/run-local-checks.ps1 -OrgClaimsEnabled` (the switch is on for that run only; by hand: `$env:DEV_ORG_CLAIMS_ENABLED='true'`, `docker compose -f docker-compose.dev.yml up -d api`, environment variable `orgClaimsEnabled=true`, and recreate the `api` with `false` afterwards); checks 2 and 3 then expect 200/201 in the own tenant and 403 in another.
   Do not enable it in test (until the verification has evidence there) or in production.

## 6. Troubleshooting

- 401 everywhere: token expired (5 minutes), wrong `iss` (different Keycloak base URL than the API's authority), wrong audience, or the API cannot reach Keycloak (check `docker compose logs api`).
- 403 for the consumer: the registry has no active service account `billing-acme` for the billing/acme pair (run **Bootstrap registry**; see `GET /v1/admin/registry/service-accounts`).
- Editor always 403: expected while org claims are off; otherwise check the nested role in the token (`docs/keycloak/README.md`).
- Walkthrough step fails after an aborted run: set `runSuffix` to empty (collection variable) to start with fresh key names.

## Postman against a deployed environment

Use this when the service runs on a cluster (see `docs/manual/deploy-kubernetes.md`) and you want to call it from Postman. All addresses below are **Examples**.

**Why this section exists:** the environment file in this folder points at the local stack (`http://localhost:8080`, `host.docker.internal`, realm `configuration-dev`). If you only switch the collection and keep that environment, every request goes to your own PC and nothing works. Make a **new** environment.

1. In Postman, duplicate the environment **ConfigurationService local** and rename the copy (Example: `ConfigurationService test`). Do not edit the original, and do not export the copy with values in it.
2. Set these variables in the copy (the names are the ones in `ConfigurationService.local.postman_environment.json`):

   | Variable | Example value | Notes |
   |---|---|---|
   | `baseUrl` | `https://config-api.example.org` | the **API** address (not the UI address). No trailing slash |
   | `keycloakBaseUrl` | `https://keycloak.example.org` | add the path prefix if your Keycloak has one (for example `/auth`); no `/realms/...`. Postman must reach it, and it must be the **same** address that is in the API's `Authentication__Authority`, or every call is 401 (`iss` mismatch) |
   | `realm` | `configuration-test` | the realm of that environment |
   | `consumerClientId` | `billing-acme` | a consumer client of that realm (client_credentials) |
   | `verifyClientId` | `configuration-verify` | only if that test client exists in the realm. Without it the admin, editor and shared tokens cannot be fetched with the password grant |
   | `adminUsername`, `editorUsername`, `editorBothUsername`, `sharedUsername` | your test users | only if you use the password-grant requests |
   | `tenantAlias`, `otherTenantAlias`, `applicationName` | `acme`, `beta`, `billing` | must match the registry of that environment |
   | `orgClaimsEnabled` | `false` | must mirror the API (it is OFF on test), see below |
   | `skipSse` | `true` for a run with the Collection Runner | the SSE requests never end on their own |

3. Type the secrets **only in the Current value column** of the copy: `consumerClientSecret`, `adminPassword`, `editorPassword`, `editorBothPassword`, `sharedPassword`. Never in **Initial value** (that is shared or synced), never in an exported file, never in a ticket or a chat. Select the new environment (top right) before you send anything.
4. Send `Auth (Keycloak) > Consumer token` first. A 200 and a stored `consumerToken` mean the Keycloak address, realm and secret are right. Tokens last 5 minutes: send it again when you get 401.
5. Then send `Runtime (consumer)` requests: `401` without a token and `200` with it show that the address, the certificate and the issuer are right.

**What is not expected to work on a deployed environment:**

- **`opsUrl` and every request that uses it** (`/health/ready`, `/metrics`, and the `Authorization negatives` request that checks the ops port). The operations port 9090 is **not exposed** by the Ingress or the Services on purpose. Leave `opsUrl` empty or ignore those requests. For a health check on a deployed service use a port-forward (`kubectl port-forward`).
- **The folder `Editor authorization (organization claims)`, and the editor requests in the acceptance walkthrough that expect 200 or 201.** They need organization claims ON. On a test or production environment `Authorization__OrganizationClaimsEnabled` is **OFF**, so pair editors always get 403. With `orgClaimsEnabled=false` the collection expects exactly that 403, so they pass as "denied". Do not switch the service switch on to make them pass.
- **Password-grant requests** (admin, editor and shared tokens) need the test-only client `configuration-verify`, which must not exist in production.
- **The five-second delivery check** and long SSE streams: Postman is not a streaming tool (see above).

**If not:** `Could not get any response` or a certificate error: the DNS name, or the certificate of the load balancer. 401 on every call: an expired token, a different Keycloak address than the API's authority, or the wrong audience. 403 for the consumer: the registry has no active service account for the pair (the registry sync runs every 5 minutes; see `docs/manual/deploy-kubernetes.md`). Requests go to `localhost`: you are still on the local environment.

## Missing prerequisites

A collection-level pre-request script refuses to send a request whose URL or body still contains an unset id or version variable (`orgIdAcme`, `tenantId`, `applicationId`, `definitionId`, `hiddenDefinitionId`, `serviceAccountId`, `grantId`, `rollbackSourceId`, `rollbackExpected`, `v_global`, `v_application`, `v_tenant`, `v_pair`, `v_pair_prev`, `scratchTenantId`, `scratchApplicationId`, `scratchServiceAccountId`, `edDefId`, `edHiddenDefId`, `rbVisibleDefId`, `rbHiddenDefId`, `rbMixedChangeSetId`). The request is skipped and one failing assertion `PREREQUISITE MISSING: <names>` is reported, so the first broken step is visible instead of a cascade of 400/403/422 answers. (An empty unquoted version such as `expectedVersion: {{v_pair}}` produced invalid JSON and a 400 `invalid_json`.)
