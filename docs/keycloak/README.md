# Keycloak verification (acceptance check 6)

> **Status: PARTLY VERIFIED (dev realm only).** On 2026-12-03 `verify-tokens.ps1` passed (27 PASS, 0 FAIL, 0 SKIP) against the dev realm
> `configuration-dev`, and the local API accepted the nested organization role end to end (`scripts/run-local-checks.ps1 -OrgClaimsEnabled`).
> The checklist below has **not** been completed on the test realm (identity providers, redacted claim samples, owner confirmation of Q11).
> Organization-derived authorization is **off by default** (`Authorization:OrganizationClaimsEnabled=false`); the owner approved it for
> **dev only** (ADR-0002, 2026-12-03). Test and production stay off. The platform administrator, shared-grant and consumer paths do not depend on organization claims.
>
> **Fixture:** `realm-fixture.json` describes the **test** realm name `configuration-test`; local development uses `configuration-dev` (see "Realm names" below). The sync client in the fixture has the `roles` and `kc-admin-api` scopes and the five `realm-management` roles; the admin UI client has its post logout redirect URI. The fixture was only parsed as JSON after this change, not imported again.
>
> **Registry:** on Keycloak 26.8.2 the Admin REST API returns 401 for a token that lacks the built-in `kc-admin-api` client scope and its audience (see section 4a below). With that scope on the sync client the Admin REST API works (verified on the dev realm: organizations and clients listed, HTTP 200), and the **Keycloak registry sync is the default registry source** (owner decision Q1 B; `scripts/run-local-checks.ps1` runs it). The admin-managed registry (`/v1/admin/registry/...`, Postman folder "Bootstrap registry" or `scripts/run-local-checks.ps1 -ManualRegistry`) stays a supported manual fallback; manual entries are flagged and win over sync entries. For the manual path the tenant organization id is read from `organization.<alias>.id` of a human organization-member token (editor-both gives acme and beta, editor-acme acme). The admin token has no `organization` claim because the admin user is not an organization member. The sync-client setup below (`configuration-registry-sync`, `realm-management` roles and the `kc-admin-api` scope) is needed for the default sync.

Related: ADR-0002 (Q11 open), `docs/04-keycloak-setup.md`, Keycloak issue #52764.

## What the API expects (all names are configuration, defaults from ADR-0002)

| Item | Default | Setting |
|---|---|---|
| Issuer | realm URL of the environment | `Authentication:Authority` (or `Issuer`) |
| Audience | `configuration-api` | `Authentication:Audience` |
| API scope claim / value | `scope` / `configuration-api` | `Authentication:ScopeClaim`, `RequiredScope` |
| Platform administrator | client role `platform-admin` on the audience client, at top-level `resource_access.<audience>.roles` | `Authentication:PlatformAdminRole` |
| Shared roles | explicit (type, client id, name) at top-level `realm_access.roles` / `resource_access.<client>.roles` | shared grants (database) |
| Pair editor | role `configuration-editor` at `organization.<alias>.resource_access.<application-client-id>.roles`, organization resolved by `organization.<alias>.id` | `Authentication:PairEditorRole`, switch `Authorization:OrganizationClaimsEnabled` |
| Consumer | client identity `azp` / `client_id` equals an active service account in the registry; no `sid` | `Authentication:ClientIdClaims`, `HumanIndicatorClaims` |
| Registry (default: Keycloak sync, Q1 B; manual fallback A under `/v1/admin/registry/`, see `postman/README.md`) | client attributes `configuration.application=true` (logical app), `configuration.application-client-id` + `configuration.organization-id` (pair consumer client) | `KeycloakSync:*` |
| Access token lifetime | 5 minutes maximum (Q12) | Keycloak client setting |

Deny rules the API already enforces (unit and integration tested): organization claim absent, not an object, entry without a GUID
`id`, duplicate aliases or ids, alias not matching the registry, roles of the wrong shape; top-level roles never grant tenant
privileges; the administrator role found only in organization-nested roles is ignored; duplicate claim names deny the token.

## Checklist (complete on the real test realm, then attach `ac6-evidence.json` and the outcome)

1. [ ] Realm: Organizations enabled; organizations `acme` and `beta` exist; record their stable ids and aliases.
2. [ ] Clients: `configuration-api` (audience), logical application `billing` (marker attribute), admin UI (public, PKCE S256, exact redirect URIs/origins), one confidential service-account client per pair with the two attributes. Access token lifetime 5 min.
3. [ ] Client scope `organization`: Organization Membership mapper with organization ID, plus Organization Group Membership mapper (Add to access token, Add group role mappings). Attached to the UI client; check whether `organization:*` is needed for all memberships.
4. [ ] Roles: dedicated `platform-admin` client role on the audience client, assigned only directly to administrators (never to an organization group); client role `configuration-editor` on `billing`, assigned through a group inside the organization.
5. [ ] Run `verify-tokens.ps1` (below) for: administrator, editor in Acme only, user with roles in Acme but not Beta, shared-role user, service account. Include initial sign-in AND refresh, and each supported identity provider (including Entra, if used).
6. [ ] Record where roles really appear on 26.8.2 (nested under `organization.<alias>.resource_access` and/or top level; issue #52764). If nested roles are absent, keep the affected permission disabled and choose an alternative mapping (route through Delivery Lead; names are configuration so no code change is expected).
7. [ ] Confirm the human-session indicator for the consumer path: service-account tokens must not carry `sid`; otherwise change `Authentication:HumanIndicatorClaims`.
8. [ ] Registry sync (the default registry source; fallback A, the admin-managed registry, needs no Keycloak admin API): run `dotnet ConfigurationService.Api.dll --job registry-sync` with a read-only Keycloak service account (view-clients, view-realm, query-clients, view-organizations, query-organizations; client scope `kc-admin-api`, see section 4a) and compare `GET /v1/admin/registry/sync-status` with Keycloak.
9. [ ] Flip `Authorization__OrganizationClaimsEnabled=true` in the **test** environment only, and rerun acceptance check 2 (Tenant A grant unusable in Tenant B) with real tokens.
10. [ ] Owner confirms Q11 (role and scope names) from the evidence; update ADR-0002.

## Step-by-step for the owner's test Keycloak (26.8.2)

Everything below is for a **disposable test realm**. Do not run it against production. Only the dev realm `configuration-dev` has been checked with `verify-tokens.ps1`; the test realm has not.
Every step that says "check" is part of the verification.

**Realm names.** There are two. The steps below are written for the test realm, `configuration-test`. **Local development uses the dev
realm `configuration-dev`**: it is the default of `scripts/run-local-checks.ps1`, the realm in `web/admin-ui/public/config.example.json`
and the one `DEV_KEYCLOAK_AUTHORITY` in `.env` points at. To set up the dev realm, follow the same steps and use `configuration-dev`
wherever they say `configuration-test`, also for `verify-tokens.ps1 -Realm`. Take route A: the fixture names the test realm, so a full
import (route B) would create `configuration-test`.

### 0. Decide how to load the fixture

`realm-fixture.json` describes realm `configuration-test`: client roles, two custom client scopes, seven clients, two organizations and
five users (four people and the registry-sync service account). It contains no credentials. The `_comment` keys were removed from the file so strict
importers do not reject unknown properties; the notes live in this README instead.

| Route | Imports | Does not import / caveats |
|---|---|---|
| **A (recommended): create the realm by hand, then Admin console partial import** (Realm settings, Action, Partial import) | roles, clients (with attributes), users | Client scopes and organizations are not part of a partial import. Create the scopes first (step 2), because clients reference them by name. Built-in scopes (`roles`, `profile`, `basic`, `organization`, ...) come from normal realm creation. |
| **B: full import** (`kc.sh import --file realm-fixture.json` with the server stopped, or `--import-realm` with the file in `data/import`) | everything in the file, including organizations and the two custom scopes | The file lists `clientScopes`, so Keycloak may create **only** those two scopes and omit the built-in ones (`roles` produces `resource_access`; without it the role checks fail). Compare the realm's client scopes with a fresh realm afterwards and add what is missing. Whether organization members are imported is not verified. |

Use route A unless you want a fully scripted rebuild. After either route, do steps 1 to 7: the fixture cannot carry everything.

### 1. Realm and Organizations

1. Create realm `configuration-test` (route A) or confirm it exists (route B).
2. Realm settings, General: enable **Organizations**. Realm settings, Tokens: Access Token Lifespan 5 minutes.
3. Organizations: create (or check) `Acme` (alias `acme`) and `Beta` (alias `beta`). The fixture ids `11111111-1111-4111-8111-111111111111` and
   `22222222-2222-4222-8222-222222222222` are placeholders; on route A the console assigns its own ids. **Record the real ids**
   and put the Acme id into the `configuration.organization-id` attribute of client `billing-acme` (step 4). The registry sync uses this id for the tenant binding.

### 2. Client scopes (route A, before importing clients)

1. Create client scope `configuration-api` (Include in token scope ON). Add mapper **Audience** named `configuration-api-audience`:
   Included Client Audience `configuration-api`, Add to access token ON, Add to ID token OFF. If the audience client is not in the dropdown yet,
   create client `configuration-api` (bearer-only) first or type the id.
2. Client scope `organization`: in 26 it exists by default; check it. Mappers: keep **Organization Membership** (name `organization`,
   Add organization id ON, Add to access token ON, claim name `organization`) and add **Organization Group Membership** with
   *Add to access token* and *Add group role mappings* ON (docs/04 step 5). Mapper names differ between 26.x builds: check on the server.
3. Confirm the realm has the built-in `roles` scope (provides `realm_access` and `resource_access`).

### 3. Import the fixture (route A)

Admin console, Realm settings, Action, **Partial import**, choose `docs/keycloak/realm-fixture.json`; select Clients, Roles and Users;
policy "Skip" is fine on a first run. Expected result: 7 clients (`configuration-api`, `billing`, `configuration-admin-ui`,
`configuration-verify`, `billing-acme`, `configuration-registry-sync`, `shared-editors`), 3 client roles
(`configuration-api/platform-admin`, `billing/configuration-editor`, `shared-editors/global-config-editor`), 5 users.
If the import complains about a missing client scope, create it (step 2) and repeat.

**Organization ids and `billing-acme` (learned on the first real run).** Organizations are not part of a partial import, so the console generates its own ids. Create the organizations (step 1), copy the real Acme id, put it into `docs/keycloak/billing-acme-import.json` (replace `REPLACE-WITH-REAL-ACME-ORG-ID`), and partial-import that file with policy **Overwrite** (Clients only). Or edit the attribute `configuration.organization-id` on `billing-acme` by hand: same result.

**Service accounts are not created by a partial import.** After the import, for both `billing-acme` and `configuration-registry-sync` open Settings, switch **Service accounts roles** off, Save, switch it on, Save. Without this, the token request fails with `The associated service account for the client does not exist`. Then assign the `realm-management` roles to the `configuration-registry-sync` service account (Service account roles tab, filter by clients: `view-clients`, `view-realm`, `query-clients`, `view-organizations`, `query-organizations`; the fixture lists all five, but a partial import does not create the service account, so check them after the toggle). Without them its token has no `resource_access` and the Keycloak admin API answers 401/403, so the registry sync fails with `source_unavailable`.

### 4. Clients: attributes and secrets

| Client | Manual action |
|---|---|
| `configuration-api` | Bearer-only audience. Role `platform-admin` must exist. |
| `billing` | Bearer-only logical application. Attribute `configuration.application = true`. Role `configuration-editor` must exist. |
| `billing-acme` | Confidential, Service accounts roles ON. Open Credentials and **generate a client secret** (the fixture contains none); keep it in `VERIFY_SERVICE_ACCOUNT_SECRET` and the Postman environment field `consumerClientSecret`. Check attributes `configuration.application-client-id = billing` and set `configuration.organization-id` to the **real** Acme id from step 1. Confirm client scope `configuration-api` is a default scope. |
| `configuration-verify` | TEST ONLY. Public, Direct access grants ON, standard flow OFF, default scopes `configuration-api` and `organization`. Never create it in production. |
| `configuration-admin-ui` | Public, PKCE S256, redirect `http://localhost:4200/*`. Default scope `configuration-api`, optional scope `organization`. Adjust redirect URIs to your admin UI. |
| `configuration-registry-sync` | Confidential, service account. Generate a client secret (used as `KeycloakSync__ClientSecret`). Check the service-account user has the `realm-management` roles `view-clients`, `view-realm`, `query-clients`, `view-organizations`, `query-organizations` (sufficient on 26.8.2). **Also add the built-in client scope `kc-admin-api` as Default** (Client scopes tab, Add client scope, Default). The fixture already lists `roles` and `kc-admin-api`; check the result after import. Without it every Admin REST call returns 401 on 26.8.2 (section 4a). |
| `shared-editors` | Bearer-only holder of the example role `global-config-editor`. |


### 4a. Keycloak 26.8.2: Admin REST API needs `kc-admin-api`

Found on the dev realm (`configuration-dev`, Keycloak 26.8.2, behind a reverse proxy). A service account with the right `realm-management` roles still got a bare `401 {"error":"HTTP 401 Unauthorized"}` from `/auth/admin/realms/<realm>/...`, with nothing in the default server log. Cause, reported by the Keycloak operator and confirmed with a fresh token: Keycloak 26.8.2 requires Admin REST API tokens to carry the built-in client scope **`kc-admin-api`** and the Admin API audience. The roles alone are not enough.

1. Open Clients, `configuration-registry-sync`, Client scopes tab, Add client scope, choose `kc-admin-api`, add it as **Default**.
2. Request a completely fresh token (old tokens keep the old scope).
3. The token should then show a `scope` containing `roles profile kc-admin-api` and an `aud` containing `realm-management` and `https://<host>/auth/admin/realms/<realm>`.
4. `GET /auth/admin/realms/<realm>/organizations` and `.../clients?clientId=billing-acme` then return 200.

Do **not** replace it with a custom Audience mapper and do **not** disable the audience check; the built-in scope is the supported way. This applies to any client that calls the Admin REST API (the registry-sync client and any automation). It does not apply to consumer service accounts or user tokens. A working token request and roles visible in `resource_access` are necessary but not sufficient: always test a real Admin REST call. Source: the Keycloak 26.8.2 upgrade notes, as reported by the operator (not independently re-read here).

### 5. Roles and groups (not in the fixture)

1. `configuration-api/platform-admin` is assigned **directly** to `admin-user` (the fixture does this) and to no group.
2. Organization `acme`, Groups: create group `billing-editors`; give it the client role `billing` / `configuration-editor` (Role mapping).
   Add `editor-acme` and `editor-both` to this group. Organization groups and their role mappings cannot be imported.
3. Organization `beta`: add `editor-both` as a member with **no** role (proves per-organization evaluation).
4. `shared-user` holds client role `shared-editors` / `global-config-editor` directly (from the fixture).

### 6. Users and memberships

| User | Set manually | Roles expected |
|---|---|---|
| `admin-user` | password (Credentials, Temporary OFF) | `configuration-api/platform-admin` (direct) |
| `editor-acme` | password; member of organization `acme` and of group `billing-editors` there; not in `beta` | `billing/configuration-editor` via the organization group |
| `editor-both` | password; member of `acme` (with the group) and of `beta` (no group) | role in Acme only |
| `shared-user` | password; no organization needed | `shared-editors/global-config-editor` (direct) |

Passwords are for the test realm only: generate them locally and keep them in shell variables or the Postman environment's secret fields, never in the repository.
First and last names are in the fixture so Keycloak does not demand a profile update before the password grant works; leave Required user actions empty.

### 7. Quick manual check

Use the Postman folder `Auth (Keycloak)` (see `postman/README.md`), or request a token for `editor-acme` from client `configuration-verify` and decode its payload
(second segment, base64url). Expected: `iss` = realm URL, `aud` contains `configuration-api`, `scope` contains `configuration-api`, `exp - iat <= 300`,
`organization.acme.id` is a GUID, and the editor role sits under `organization.acme.resource_access.billing.roles` (possibly also at top level: record where, see issue #52764).

## Run `verify-tokens.ps1`

Windows PowerShell 5.1 or PowerShell 7. Secrets come from environment variables of your shell only; a missing variable gives SKIP, never PASS.

```powershell
$env:VERIFY_ADMIN_PASSWORD         = Read-Host 'admin-user password'
$env:VERIFY_EDITOR_ACME_PASSWORD   = Read-Host 'editor-acme password'
$env:VERIFY_EDITOR_BOTH_PASSWORD   = Read-Host 'editor-both password'
$env:VERIFY_SHARED_PASSWORD        = Read-Host 'shared-user password'
$env:VERIFY_SERVICE_ACCOUNT_SECRET = Read-Host 'billing-acme client secret'
./docs/keycloak/verify-tokens.ps1 -BaseUrl https://keycloak-test.example -Realm configuration-test
```

(`Read-Host` echoes the text; use `Read-Host -AsSecureString` plus conversion, or type the values in a session you will close.)

| Parameter | Default | Meaning |
|---|---|---|
| `-BaseUrl` (required) | | Keycloak root URL without `/realms/...` (include a context path if there is one) |
| `-Realm` | `configuration-test` | Realm name |
| `-Audience`, `-Scope` | `configuration-api` | Expected `aud` entry and `scope` value |
| `-AdminRole`, `-EditorRole` | `platform-admin`, `configuration-editor` | Role names |
| `-ApplicationClient` | `billing` | Logical application client id under `resource_access` |
| `-AcmeAlias`, `-BetaAlias` | `acme`, `beta` | Organization aliases |
| `-ServiceAccountClient` | `billing-acme` | Pair consumer client |
| `-VerifyClient` | `configuration-verify` | Test-only direct-grant client |
| `-EvidenceFile` | `./ac6-evidence.json` | Output (claim names and types only). Git-ignored (`ac6-evidence.json`, `*-evidence.json`); never commit it |

Expected output when everything matches the proposed mapping. Observed on the dev realm `configuration-dev` on 2026-12-06: `PASS=27 FAIL=0 SKIP=0`, exit code 0. Not yet run against the test or production realm. Shortened excerpt (the exact list of checks is longer):

```
Check                                                      Result Detail
-----                                                      ------ ------
admin issuer                                               PASS   iss=https://keycloak-test.example/realms/configuration-test
admin has client role platform-admin on configuration-api  PASS
admin role is NOT reachable through organization groups    PASS
organization claim is an object keyed by alias             PASS
organization.acme.resource_access.billing.roles contains   PASS   proposed nested mapping (docs/04)
no organization entry for beta                             PASS
no sid (no human session)                                  PASS
...
PASS=27 FAIL=0 SKIP=0. Evidence (shapes only): ./ac6-evidence.json
```

Exit code 0 means no FAIL (SKIP is not a FAIL). Exit code 1 means at least one FAIL. A FAIL on a nested-role check is a valid finding (issue #52764), not a script error: report it. The script already refreshes the
`editor-acme` token. Run it again for each supported identity provider by signing in through that provider if the direct grant cannot do so, and record the claims manually.
An HTTP 400/401 error from `Invoke-RestMethod` means a wrong password, missing grant or disabled client: fix the user or client, do not loosen the check.

## What to report back

Attach to the issue (never tokens or secrets):

1. The script's PASS/FAIL/SKIP table and `ac6-evidence.json` (claim names and types only; review organization or client names you consider sensitive).
2. A redacted **claim sample per scenario** of docs/04: administrator, editor in Tenant A only, user with different roles in A and B (`editor-both`), explicit shared role,
   service account, and each identity provider in use, for both initial sign-in and refresh. Decode the payload yourself, then replace the
   signature (third segment), `jti`, `sid`, `sub`, `session_state`, e-mail addresses and any secret with `<redacted>`; keep claim names, `iss`, `aud`, `scope`, `azp`, `exp`/`iat`,
   organization aliases and ids, and role names.
3. Where roles really appear on 26.8.2: top-level `resource_access`, nested `organization.<alias>.resource_access`, or both (issue #52764), and whether `organization:*` was needed.
4. Whether service-account tokens lack `sid`, and the access-token lifetime.
5. The registry sync result (`GET /v1/admin/registry/sync-status`) compared with the realm. With the manual fallback A compare `GET /v1/admin/registry/tenants` (keycloakOrgId equals `organization.<alias>.id` in the editor-both / editor-acme member token; the admin token has no organization claim) instead.
6. The exact Keycloak version, whether the fixture was loaded by route A or B, and every manual fix you had to make.

## Organization-derived authorization: dev only, OFF in test and production

The owner approved `Authorization__OrganizationClaimsEnabled=true` for **dev only** (ADR-0002, 2026-12-03). **Do not set it in test or production** until the checklist
above has evidence attached; production additionally needs the owner's confirmation of Q11 and an ADR-0002 update.
While it is off pair editors are denied (403) on admin routes by design; platform administrators, shared grants and consumers keep working because they do not depend on organization claims.
After verification on the test realm, enable it in **test** only, rerun acceptance check 2, and keep production off.

### Local dev run with the switch on (`-OrgClaimsEnabled`)

```powershell
./scripts/run-local-checks.ps1 -OrgClaimsEnabled   # switch ON for this run only (collection with orgClaimsEnabled=true), API recreated with it OFF at the end
./scripts/run-local-checks.ps1                     # the default: switch OFF
```

The script always sets `DEV_ORG_CLAIMS_ENABLED` itself (a value left in the shell has no effect), then verifies the variable inside the running `api` container and
the behavior (`editor-acme` on `GET /v1/admin/me`: 200 `pairEditor` when on, 403 when off). After an `-OrgClaimsEnabled` run, also a failed or interrupted one, the script
recreates the `api` container with the switch OFF and verifies it. After every run the script leaves `DEV_ORG_CLAIMS_ENABLED=false` in the shell, also when it was
set to anything but `false` before (it then prints a note) and also when the `VERIFY_EDITOR_BOTH_PASSWORD` check stops the run at once, so a later manual `docker compose up` in the same shell starts with the switch OFF. If the process is killed before
that, run the script again without the flag. With the switch on, the
collection asserts that `editor-acme` and `editor-both` read and write pair values of user-editable keys in `acme` only (folder **Editor authorization (organization claims)**
and acceptance checks 2 and 3). It needs `VERIFY_EDITOR_ACME_PASSWORD` and `VERIFY_EDITOR_BOTH_PASSWORD` (the script stops at once without the latter). Starting compose by hand, set `DEV_ORG_CLAIMS_ENABLED=true` for the same effect and recreate the `api` with `false` afterwards.

## Placeholders in the fixture: never reuse in production

- Realm name `configuration-test`, client ids and role names are proposals; production realms need their own names and review (ADR-0002, Q11 still open).
- Organization ids `11111111-...` and `22222222-...` and the domains `acme.example` / `beta.example` (unverified) are fake. The id in `billing-acme`'s `configuration.organization-id` must be replaced with the real organization id in every environment.
- Users `admin-user`, `editor-acme`, `editor-both`, `shared-user`, their e-mail addresses and names are test identities with no credentials in the file; set passwords locally and do not reuse them elsewhere.
- Client `configuration-verify` (direct access grants, password grant) is a test-only inspection client. Never create it in production.
- Admin UI redirect URI and post logout redirect URI `http://localhost:4200/*` and the web origin are development values (HTTP, wildcard path); production uses exact HTTPS URIs.
- Access token lifetime 300 s matches Q12 but must be set deliberately per environment.
- `view-clients`, `view-realm`, `query-clients`, `view-organizations`, `query-organizations` plus the `kc-admin-api` scope were sufficient for the registry-sync account on the dev realm (Keycloak 26.8.2); keep it read-only.
- No client secret exists in the file: every secret is generated on the server and stored in Key Vault or the approved secret store, never in this repository.
- The platform administrator role is assigned directly to a user in the fixture for convenience; production assignment follows the owner's access process.
- The example role `shared-editors/global-config-editor` only illustrates a shared grant; real shared roles are chosen by the owner.
