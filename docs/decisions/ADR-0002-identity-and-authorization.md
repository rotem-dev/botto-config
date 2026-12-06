# ADR 0002 — Identity and authorization

- Status: Accepted (Q11 remains Proposed / open, see below; updated 2026-12-03: organization-derived authorization approved for dev only)
- Date: 2026-11-20
- Decision owner: Project owner (Delivery Lead coordinating)
- Related issue, brief, or PR: docs/01-configuration-api.md (Authorization, Open decisions), docs/04-keycloak-setup.md
- Supersedes / superseded by: none

## Context

Four actors exist: platform administrator, pair editor, shared editor, consumer service account. Tenant privileges must derive only from trusted organization claims bound to the granting organization. Missing or ambiguous claims are denied. Visibility must hold for direct lookups, lists, search, history, and rollback previews. Several policy paths are unconfirmed and must stay denied until approved. Keycloak 26.8.2 behavior for nested organization-group roles is unproven on the real realm (docs/04, issue #52764), so organization-derived authorization must stay disabled until the Keycloak verification guide is complete (acceptance check 6).

## Decision and rationale (Accepted 2026-11-20, except Q11)

### Token validation (all routes)
- Bearer JWT only. Issuer must equal the configured issuer for this environment (the realm URL differs per environment, which also rejects wrong-environment tokens). Signature via the issuer's JWKS (cached, refreshed on unknown `kid`, bounded). `exp` and `nbf` enforced with at most 60 s skew. Audience must contain the configured API audience. Algorithms restricted to an allow-list (RS256/ES256); `none` and symmetric rejected.
- Required OAuth scope claim for the API (name is configuration, not hardcoded; default `configuration-api`; Q11 open). Missing = 403.
- Failures: 401 with `WWW-Authenticate` for invalid or expired token; 403 for valid token without any permission for the route class.

### Principal construction (single policy component)
The policy produces an immutable principal; endpoints never read raw claims.
1. Consumer: token has no human subject type, client identity (`azp`/`client_id`) matches an active `service_account` row. Principal = exactly one (tenant, application) pair. It may call only `/v1/runtime/*`. Not in registry or inactive = deny.
2. Platform administrator: the dedicated role (Q11) found in the trusted location. Never inferred from organization-nested roles or from any top-level flattened role that could come from a group.
3. Pair editor: parse the `organization` claim. For each organization entry, resolve the tenant by the stable organization `id` (never alias); the alias key is only a path component and must match the registry alias. Read `resource_access.<application-client-id>.roles` nested inside that entry only. A pair grant exists when the editing role is present, the application client is enrolled, and an active pair (application, tenant) exists in the registry. Each organization is evaluated independently, so roles in Tenant A never apply to Tenant B.
4. Shared editor: the principal's role references (realm and client roles from the trusted token location, Q11) are matched against `shared_grant.role_*`. A grant gives edit rights on exactly one key at exactly one shared scope.

Deny rules: `organization` claim absent, not an object, entry without `id`, duplicate ids, unknown id, alias mismatch, or role claim of the wrong shape means no tenant privileges for that organization (and no fallback to other claims). Any tenant-scope privilege is never derived from top-level `realm_access` or `resource_access`.

Organization-derived authorization (paths 3) is behind a configuration switch, off by default in test and production until AC6 evidence is attached (approved for dev only on 2026-12-03, see "Owner decision: organization-derived authorization approved for dev only"). Platform admin and consumer paths do not depend on organization claims.

### Capability matrix

| Actor | View | Edit | Create/remove override | Runtime |
|---|---|---|---|---|
| Platform admin | everything | everything | yes | no |
| Pair editor | pair-scope values of keys flagged user-editable, for own pairs | same set | Q3 | no |
| Shared editor | the granted key at the granted shared scope | same | create/edit/remove only at that scope | no |
| Consumer | effective snapshot for own pair | none | none | own pair only |

### Visibility enforcement
- A single `CanView(key, scope)` / `CanEdit(key, scope)` function, applied inside the query (predicates passed to the repository as allowed (definition, scope) sets, which the persistence provider turns into native query predicates), not after retrieval. Lists, search, counts, pagination totals, history, rollback previews and autocompletion all use it, so hidden keys cannot be inferred from totals or ordering.
- Non-existent and not-visible both return 404 on lookups. For mutations, per-operation authorization runs before validation and before conflict checks, and an unknown key and a forbidden key give the identical response (403 with operation index only). Admin gets 422 for unknown keys.
- Accepted by the owner (2026-12-03, keep this behaviour): `GET /v1/admin/settings` is a filtered list, not a lookup; `tenantId` and `applicationId` select the context. Administrators get 404 for an unknown tenant or application. A non-administrator who names an unknown or a foreign tenant gets 200 with no tenant or pair data and `effective` null, and a write at a tenant or pair scope there is 403. The items are only keys the caller can see anyway; values and creatable scopes from shared grants that do not depend on the tenant (global, application) may still appear. Existence is not disclosed: the Postman collection (folder `Settings`, organization claims on) compares the pair editor's answers for a foreign and an unknown tenant and asserts they are identical.
- Paths with no explicit policy rule resolve to deny.

### Owner decisions

Owner decision Q1 (CONFIRMED B; sync is the primary source again, fallback A stays supported, see below): application enrollment mechanism.
- A. Admin-managed registry: administrators enroll Keycloak client ids and pair bindings through the API/UI. No Keycloak admin credentials in the API. Simplest, but can drift from Keycloak.
- B. Registry synced from Keycloak: a CronJob reads Keycloak with a read-only service account; a client attribute marks logical applications; pair service-account clients carry attributes naming application and organization id. Keycloak stays the source of truth (matches docs/04 "Keycloak as source"). Registry tables cache the result, so a Keycloak outage leaves existing mappings intact; removed items are deactivated, not deleted.
- C. Config-as-code per environment (Helm values/migration seed). Reviewable, but every enrollment needs a deployment.
- Decision: B, a read-only sync job over Keycloak client attributes; fall back to A (admin-managed registry) if no read-only Keycloak admin identity is provided. Tables and authorization are identical in all options, so only the sync adapter is affected.

### Owner decision: sync is the primary source again, fallback A stays supported (2026-11-21; supersedes the earlier "fallback A chosen for now")

Earlier on 2026-11-21 the owner chose fallback A (admin-managed registry) for now because the Keycloak Admin REST API answered 401 to the sync client. The cause was found: on Keycloak 26.8.2 the Admin REST API requires the built-in client scope `kc-admin-api` (Default scope on `configuration-registry-sync`) so the token carries scope `kc-admin-api` and `aud` `https://<host>/auth/admin/realms/<realm>`; the `realm-management` roles alone give 401. With the scope the sync is verified on the dev realm (the organizations list returns acme and beta, 200). The owner therefore restored **Q1 option B (Keycloak sync, CronJob) as the primary and default registry source**; **fallback A (admin-managed registry routes) stays supported as a manual fallback** and both can run side by side. Tables and authorization are unchanged; migration 004 only adds a row version and a source per row.

Precedence when both define the same entry (owner: "sync wins for Keycloak-derived fields, manual entries flagged"): rows are flagged `source` = `manual` or `sync`. For **sync-sourced rows** Keycloak wins for every Keycloak-derived field (alias, display name, binding, active state). **Manual rows are flagged and never overwritten or deactivated by the sync; a disagreement is reported as a conflict in the sync status (report-only).** A configurable policy that lets the sync overwrite manual rows (`syncWins`) was considered and not built: it would silently undo an administrator's deliberate deactivation or binding, which is the unsafe direction; the conflict list lets operators decide. An administrator edit of a sync row adopts it as manual (rule 1 below).

What administrators maintain (routes under `/v1/admin/registry/`, platform administrators only; route class `AdminOnly` and asserted again in `RegistryAdminService`, so the domain denies by default as well):
- Tenants: bound to the Keycloak organization id (immutable identity) plus the alias that must match the token's organization entry; display name is a label.
- Applications: the logical application client id (immutable identity) plus a display name. Only enrolled clients exist here; UI, API-audience and consumer clients are never registered as applications.
- Consumer service accounts: the service-account client id (immutable identity) bound to one application and one tenant. One active account per pair (unchanged partial unique index; 409 `pair_taken`). The binding can be changed by an update (the account then serves the new pair from the next request). Application and tenant must exist and be active when an account is created or reactivated.
- Create, update, deactivate and reactivate (no delete: rows are never removed, ids stay stable, history stays meaningful). Deactivating a tenant or application does not cascade to the accounts that point at it; those accounts are denied as `inactive_pair`.

Concurrency and errors (same conventions as key definitions): mutations of existing entries need `If-Match` with the entry version (the configuration revision of its last change; 428 without it, 400 if malformed, 409 `stale_version` with the current version when stale). Duplicates are 409 (`org_id_taken`, `alias_taken`, `client_id_taken`, `pair_taken`); input errors are 422 with a pointer per field (`invalid_org_id`, `invalid_alias`, `invalid_client_id`, `unknown_application`, `unknown_tenant`, `inactive_*`, `immutable_field`). Messages describe only the caller's input and never name another entry. A change that would not alter anything (same values, entry already manual, or already in the requested state) commits nothing.

Audit: every registry change writes an immutable `registry_change` row in the same transaction (actor sub and display, UTC time, entity, operation, `source`, before and after as identifiers, labels and state; no secrets, no configuration values). The API role has INSERT and SELECT only, like change sets. Sync runs write the same records under the actor `system:registry-sync`. `GET /v1/admin/registry/changes` reads them (administrators only, paged, filterable by entity). The registry audit is not subject to the two-year change-set pruning in v1; the retention role has no access to it.

Immediate effect: authorization reads the registry on every request, so a deactivation denies the consumer from the next request (existing behavior). Every registry mutation also takes a revision under the writer lock (so the entry version is that revision) and writes a registry change in that revision. Each replica's dispatcher (ADR-0003) notices a registry change in the revision range it just polled and asks every open stream to re-check its token against the registry right away, instead of waiting for the 60 s interval; a stream whose service account was deactivated, rebound or lost its tenant or application ends within the poll interval. The re-check is broad on purpose (registry changes are rare and the re-check is one cheap read); the periodic 60 s re-check stays as the safety net. The revision bump also reaches the open streams of other pairs as a harmless extra revision event: those clients refetch and receive the same values under the new revision.

Source and precedence between manual entries and the Keycloak sync (every row has `source` = `manual` or `sync`; rows that existed before migration 004 are `sync`):
1. A manual create makes a manual row. A manual update, deactivation or reactivation of any row, including a no-change save of a sync row, marks it manual: a sync-created row is adopted by the first manual edit.
2. The sync never overwrites a manual row (labels, alias, binding, state) and never deactivates one. Entries that Keycloak no longer lists are deactivated only if they are sync rows. The mass-deactivation guard counts sync rows only, so manual rows neither trigger nor dilute it.
3. A manually deactivated sync entry stays deactivated although Keycloak still lists it.
4. Conflicts are reported, never applied: a Keycloak tenant whose organization id matches a manual tenant with a different alias (`alias_differs_from_manual_entry`), a Keycloak pair client whose client id matches a manual account bound to another pair (`binding_differs_from_manual_entry`), and a Keycloak pair client for a pair a different manual account already serves (`pair_held_by_manual_entry`). They are counted (`configuration_registry_sync_conflicts`) and listed with identifiers only in `GET /v1/admin/registry/sync-status` (`lastRun.conflicts`, `lastRun.conflictDetails`, at most 100). The administrator resolves a conflict by editing or deactivating the manual entry, or by fixing Keycloak. Further conflict reasons, also reported and never applied:
   - `alias_taken_by_manual_entry`: a Keycloak tenant whose alias a manual tenant of another organization already holds (the tenant is not created or updated, and its pair clients are ignored).
   - `tenant_inactive_manual_entry`, `application_inactive_manual_entry`: a Keycloak pair client bound to a tenant or application that a manual entry keeps inactive (never bound or activated).
5. A sync-versus-sync clash (two sync accounts for one pair after a move) still aborts the run with `pair_conflict`, nothing written, as before.
6. The sync takes the same writer lock and a revision, versions the rows it changes and writes registry changes, so an admin change and a sync run never interleave. A run that changes nothing is rolled back (no revision, no audit rows).

Upgrade note (migration 004): registry rows that already exist when 004 is applied get `source` = `sync` by default, including rows an operator inserted by hand before the admin routes existed. The sync therefore treats them as its own and may update or deactivate them. Before enabling the sync on such a database, adopt the rows an operator wants to keep (any no-change manual save through the admin routes marks a row manual), or set `source` = `manual` for them by hand.

Alias uniqueness: the application checks that a tenant alias is unique (admin create/update: `alias_taken`; sync: `alias_taken_by_manual_entry` against manual tenants). There is no unique index on `config.tenant.alias` (no migration 005): existing databases may already hold duplicate aliases from earlier syncs, and a unique index would make the migration fail on them. Sync-versus-sync alias clashes between two organizations are not detected; add the index only after the data is checked for duplicates and the duplicate handling in the sync is decided.

Read paths: the registry list and get routes read the store directly and are protected by the route class `AdminOnly` only; the domain-level administrator assertion exists on the mutations (`RegistryAdminService`). This asymmetry is deliberate for now (the read routes have no domain service) and is covered by the integration tests that call each route as non-administrators.

Audit retention: the `actor_display` column of `registry_change` (and of `change_set`) stores the actor's display name as given by the token at the time of the change and is kept with the row. How long it may be kept, and whether it must be pseudonymised on request, is an owner decision (data protection); until decided it follows the audit retention above (registry audit not pruned).

Limits: the Keycloak organization id and the client ids are entered by the administrator and are not verified against Keycloak (no Keycloak admin identity); a typo shows up as a consumer or editor that cannot get in, not as a leak. Drift from Keycloak is possible in A: the registry is the authority for enrollment; Keycloak still authenticates.

### Owner decision: organization-derived authorization approved for dev only (2026-12-03)

- The owner approved enabling `Authorization:OrganizationClaimsEnabled` in **dev only** (local dev API against realm `configuration-dev`). It stays **OFF in test and production**; `appsettings.json`, `deploy/k8s/base/configmap.yaml` and `docker-compose.dev.yml` keep it off by default. In local dev it is switched on explicitly for a run: `scripts/run-local-checks.ps1 -OrgClaimsEnabled` (sets `DEV_ORG_CLAIMS_ENABLED=true`).
- Q11 is **not** closed by this: the role and scope names (client role `platform-admin`, nested organization role `configuration-editor`, scope `configuration-api`, human indicator `sid`) still have to be confirmed against real test tokens, with the AC6 evidence of `docs/keycloak/README.md`, before the switch is turned on in test.
- The owner accepted the registry precedence as built (rules below): the sync never overwrites or deactivates manual entries, it only reports conflicts. No `syncWins` policy is built.

Owner decision Q2 (CONFIRMED B): shared-grant requirements.
- A. Grant alone suffices.
- B. Grant plus the key's user-editable marker; no general editor role. Recommended: the marker stays a single kill-switch for all non-admin edits, while the grant remains the explicit, scope- and key-specific authority; the general editor role is an app-in-organization role that has no meaning for global or app-wide scopes.
- C. Grant plus general editor role plus marker. Strictest; couples shared grants to pair assignment, which docs/01 says they must be independent from.

Owner decision Q3 (CONFIRMED B): who can create or remove overrides.
- A. Administrators only; editors modify existing values.
- B. Pair editors may create and remove pair-scope overrides on user-editable keys (remove = revert to inherited); shared editors may create/remove only at their granted scope. Recommended: under A a pair editor of a key with no pair value cannot do anything, which defeats the feature.
- C. Create allowed for editors, remove admin-only.

Owner decision Q4 (CONFIRMED): JSON Schema dialect and size limits.
- Dialect options: Draft 2020-12 (recommended, current, supported by maintained .NET libraries); Draft 2019-09; Draft 7 (widest tooling, older).
- Safety rules (recommended regardless): reject remote `$ref` (local `#/$defs` only), no network access during validation, schema is compiled once and cached, validation has a time and recursion bound.
- Proposed limits (configurable, refuse with 422 `limit_exceeded`): schema 64 KiB; JSON value 256 KiB; text 64 KiB; list 1,000 items; nesting depth 32; change set 100 operations; request body 1 MiB. The snapshot as a whole has an alarm threshold (5 MiB) instead of a hard limit.
- Decision: JSON Schema Draft 2020-12; local `$ref` only (`#/$defs`); no network access; schema compiled once and cached; validation time- and recursion-bounded; limits as listed above (configurable). The dialect stays behind an interface.

Owner decision Q5 (CONFIRMED A): inherited values for non-admin editors.
- A. Show effective value and source scope label for keys they can edit. Recommended: needed to edit meaningfully, and the value is the one their pair already consumes.
- B. Show value but not source.
- C. Show only values at scopes they can edit.

Owner decision Q6 (CONFIRMED A): history and rollback for change sets only partly visible to the caller.
- A. List the change set with only the visible operations, `partiallyVisible: true` and rollback ineligible with a generic reason. No counts, names or values of hidden operations. Recommended: matches the UI requirement to explain ineligibility without leaking.
- B. Do not list the change set; show visible operations as single-key entries only. Strongest non-disclosure, weaker explanation.
- Group rollback preview for a mixed set returns the same generic ineligible result and changes nothing.

Owner decision Q11 (DEFERRED; Proposed / open): where roles live in the token.
- Platform administrator: client role on the API audience client (recommended, scoped to this API) vs realm role.
- Shared roles: matched by explicit reference (type, client id, name) in the top-level token location; org-nested roles are not used for shared grants.
- Needs the Keycloak verification (AC6) to confirm which locations appear in real tokens.
- Owner deferral (2026-11-20): role and scope names are configuration, not hardcoded, with these recommended defaults: platform administrator = client role on the API audience client; shared roles referenced by explicit (type, client id, name) at the top-level token location; API scope `configuration-api`. The owner will confirm against real tokens later. Until then organization-derived authorization stays switched off (existing switch) and this question stays open. (2026-12-03: dev is the one approved exception, see above; test and production unchanged.)

Owner decision Q12 (CONFIRMED): revocation latency and token lifetime.
- Role or account revocation takes effect at next token (access token lifetime). Decision: 5 minutes maximum access-token lifetime for UI and consumer clients; registry deactivation takes effect immediately (checked per request; open SSE streams are asked to re-check as soon as a registry change commits, and re-check every 60 s as a safety net). Optional token introspection is not proposed.

## Consequences

- One policy component and a deny-by-default posture; new paths need an explicit rule.
- Pushing permissions into repository queries costs some query complexity but removes a whole class of leaks.
- Organization-based editing may stay disabled in an environment until Keycloak proves the nested claim shape (test and production are in this state; dev may enable it).
- Platform-admin cross-tenant power relies on a Keycloak role that must not be reachable via organization groups.

## Decisions confirmed (owner, 2026-11-20)

- Q1: B (Keycloak client-attribute sync by a read-only job); fallback A (admin-managed registry) if no read-only admin identity. Update 2026-11-21: first fallback A chosen for now (Admin API 401), reversed the same day once the `kc-admin-api` client-scope requirement was found: sync is primary again, fallback A stays supported (precedence rules in the Q1 section).
- Q2: B (shared grant plus the key's user-editable marker; no general editor role).
- Q3: B (pair editors create/remove pair-scope overrides on user-editable keys; shared editors create/edit/remove at their granted scope).
- Q4: JSON Schema 2020-12, local `$ref` only, no network, time-bounded; limits as listed.
- Q5: A (effective value and source scope label for editable keys).
- Q6: A (partially visible change sets listed with visible operations only; rollback ineligible with a generic reason).
- Q12: accepted (5 minute maximum access token; registry deactivation immediate).
- Q11: DEFERRED, not decided (Proposed; see above).

## Open questions

Q11 (owner, open): confirm role and scope names against real Keycloak tokens in test. Until then names are configuration with the defaults above and organization-derived authorization remains disabled in test and production (dev only is approved, 2026-12-03). Names span repositories; route through Delivery Lead.
