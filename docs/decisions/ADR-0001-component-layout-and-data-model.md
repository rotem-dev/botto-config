# ADR 0001 — Solution layout and persistence data model

- Status: Accepted
- Date: 2026-11-20
- Decision owner: Project owner (Delivery Lead coordinating)
- Related issue, brief, or PR: docs/01-configuration-api.md (Proposed v1 implementation contract)
- Supersedes / superseded by: none

## Context

The Configuration API (.NET 10, PostgreSQL, Keycloak, Linux/Kubernetes) must store key definitions and scoped values, resolve them by precedence (pair > tenant > app > global), keep immutable history for two years, support single and group rollback, and make every batch atomic with a global configuration revision. Each environment has its own deployment and database. Secrets are out of scope (Key Vault).

## Options considered

Layout:
- A. One ASP.NET Core project. Simple, but domain rules (resolution, validation, authorization policy) become hard to test without HTTP.
- B. Few projects split by responsibility (below). Recommended.
- C. Microservices (read vs write). Rejected: no scale evidence, adds delivery risk.

Value storage:
- A. One row per (definition, scope) in a single table with a scope-kind column and nullable tenant/app IDs. Recommended.
- B. Four tables, one per scope. Constraints are trivial but resolution, grants and history repeat four times.

Absence vs stored value:
- A. Absence = no row. A stored value is a row whose `value` is jsonb (jsonb `null` is a legal stored value only when the definition is nullable). Recommended.
- B. Nullable column where NULL means absent. Rejected: cannot tell "explicit null" from "inherit".

Global revision:
- A. Single-row counter updated in the writing transaction (`UPDATE ... SET revision = revision + 1 RETURNING`). Serializes writers, so revisions become visible in commit order with no gaps from rolled-back transactions. Recommended; config write rate is low.
- B. Postgres sequence. Can commit out of order and leave gaps, which breaks "revision N visible implies all lower visible".

## Decision and rationale (Accepted 2026-11-20)

### Solution layout (src/ and tests/)
- `ConfigurationService.Api`: ASP.NET Core host, endpoints, JWT/authn wiring, problem-details mapping, SSE endpoint, health/metrics.
- `ConfigurationService.Domain`: resolution, validation engine, change-set engine, rollback planner, access-policy abstractions, and the persistence ports (`IConfigurationRepository`, `IUnitOfWork`, `IRevisionSource`, see below). No ORM, Npgsql, SQL or HTTP references; nothing here may assume PostgreSQL.
- `ConfigurationService.Persistence.PostgreSql` (the only provider in v1): implements the domain ports with Npgsql and hand-written SQL (no ORM: the constraints, indexes, locks and snapshot reads below are SQL-level guarantees; this replaces the originally proposed EF Core), and owns migrations (embedded forward-only SQL files applied by `--job migrate`). All PostgreSQL-only features (NULLS NOT DISTINCT, `DISTINCT ON`, jsonb, citext, partial indexes, advisory locks, role grants) live only here and in its migrations. Another provider would have to reproduce the same guarantees (below) with its own mechanisms.
- `ConfigurationService.Jobs` (same image, `--job retention|registry-sync`): run as Kubernetes CronJobs; retention is guarded by a single-run lock obtained through a domain port (`IJobLock`; the PostgreSQL provider implements it with an advisory lock).
- `openapi/v1.yaml`: contract-first source of truth, checked in; Api is tested against it (UI and client sessions build from this file).
- Tests: `*.UnitTests`, `*.IntegrationTests` (real PostgreSQL via Testcontainers for the provider; domain tests use in-memory fakes of the ports; JWTs from a local signing key; a Keycloak realm fixture for AC6).
- Migrations are forward-only, executed by a Kubernetes init/Job before the rollout, never by replicas at startup. Each environment has its own database and its own issuer/audience configuration.

### Schema (schema `config`)

| Table | Key columns and constraints |
|---|---|
| `tenant` | `id uuid pk`, `keycloak_org_id uuid unique not null`, `alias`, `display_name`, `active`. Migration 004 adds `row_version bigint` (configuration revision of the last change; the If-Match version) and `source` (`manual`|`sync`) to this table and to `application` and `service_account`; existing rows are `sync`. |
| `application` | `id uuid pk`, `keycloak_client_id text unique not null`, `display_name`, `active`. Only enrolled logical applications (not UI, API-audience or pair clients). |
| `service_account` | `id uuid pk`, `keycloak_client_id text unique not null`, `application_id fk`, `tenant_id fk`, `active`. Partial unique `(application_id, tenant_id) where active`. One account per pair. |
| `key_definition` | `id uuid pk` (stable), `name citext unique`, `value_type` (text, number, boolean, list, json), `element_type` (lists only), `validation jsonb`, `user_editable bool`, `retired_at null`, `row_version bigint`. Names are never reused. |
| `scoped_value` | `id`, `definition_id fk`, `scope_kind smallint`, `tenant_id null fk`, `application_id null fk`, `value jsonb not null`, `row_version bigint`, `updated_utc`, `updated_by`. See constraints below. |
| `shared_grant` | `id`, `definition_id fk`, `scope_kind` in (tenant-wide, application-wide, global), `tenant_id/application_id` per scope, `role_type` (realm or client), `role_client_id null`, `role_name`. Unique on `(definition_id, scope_kind, tenant_id, application_id, role_type, role_client_id, role_name)` with NULLS NOT DISTINCT. |
| `registry_change` | (migration 004) `id bigint identity pk`, `revision bigint`, `entity_type` (tenant, application, service_account), `entity_id uuid`, `op` (create, update, deactivate, activate), `actor_sub`, `actor_display`, `created_utc`, `source` (manual, sync), `before jsonb null`, `after jsonb null`. Append-only audit of registry changes (identifiers, labels, state; no secrets or values). API role: SELECT and INSERT only; the retention role has no access. `registry_sync_run` gains `conflicts` and `conflict_details` (identifiers only). |
| `change_set` | `id uuid pk`, `revision bigint unique`, `actor_sub`, `actor_display`, `created_utc`, `kind` (edit, rollback), `rollback_of_change_set_id null`, `rollback_mode null` (key, group). |
| `change_operation` | `id`, `change_set_id fk (cascade)`, `ordinal`, `target_kind` (value, definition, grant), `definition_id`, scope tuple, `op` (create, update, delete), `before_exists/before jsonb`, `after_exists/after jsonb`, `source_operation_id null`. |
| `config_revision` | Single row (check `id = 1`): `revision bigint`, `epoch uuid`. Since migration 004 a registry write (admin registry or sync run) also takes a revision under the same lock and records it in `registry_change`, so a revision can exist without a change set (it carries no configuration value change). |

`scoped_value` constraints:
- `CHECK` that `(scope_kind, tenant_id, application_id)` is one of: pair = (1, not null, not null), tenant = (2, not null, null), app = (3, null, not null), global = (4, null, null). This is the "invalid scope combination" guard.
- `UNIQUE (definition_id, tenant_id, application_id) NULLS NOT DISTINCT` (PostgreSQL 15+) prevents duplicates at every scope.
- Retired definitions: values are kept but excluded from snapshots and lists.
- Lookup index: `(tenant_id, application_id, definition_id)` and `(application_id)`.

History immutability: `change_set` and `change_operation` have no UPDATE/DELETE grants for the API database role. A separate `retention` role has DELETE only on `change_set`. Definition and grant changes are recorded as operations in the same change sets (audit), but only `target_kind = value` is rollback-able in v1.

`scoped_value` holds no foreign key to `change_set`, so pruning cannot touch live values; it carries `updated_utc/updated_by` instead.

### Persistence ports and provider contract
The domain depends only on these ports; the data model above is the PostgreSQL provider's realization.
- `IUnitOfWork` / `IConfigurationRepository`: begin a write scope; load and store definitions, values, grants, change sets; query effective values for a pair; query values visible to a principal. Authorization predicates are passed to the repository as allowed (definition, scope) sets; the provider turns them into native query predicates.
- `IRevisionSource` (read side, ADR-0003): `GetCurrentRevisionAsync()` returns (epoch, number). Implemented over the repository, not as a separate store.
- Guarantees any provider must give (the domain relies on them; contract tests run against each provider): (1) a write scope is atomic; (2) writers are serialized so revision N+1 never becomes visible before N and rolled-back writes leave no gap; (3) uniqueness of (definition, scope) and the valid-scope-combination rule are enforced by the store, not only in code; (4) a read scope returns revision and content from one consistent snapshot; (5) history rows cannot be updated by the API identity.
- PostgreSQL realization: the single-row `config_revision` counter locked and incremented in the write transaction (revision option A above). That mechanism is a provider detail and can be replaced without domain or contract change.

### Mutation transaction
One write scope (domain-level steps): acquire the next revision through the unit of work (serializes writers); re-read each target row; check `expectedVersion` per operation (stale = abort, nothing written); validate against current definition; apply; write `change_set` with the new revision and operations; commit. The write path sends no notification; other replicas observe the new revision by reading it (ADR-0003). Any failure rolls back everything, so no partial batch and no revision gap.

### Resolution
Domain rule (provider-neutral): per key, independently: pick the row with lowest `scope_kind` among {pair(A,T), tenant(T), app(A), global}. In the PostgreSQL provider this is one set-based query (`DISTINCT ON (definition_id) ... ORDER BY definition_id, scope_kind`) filtered to the exact pair ids, so unrelated tenants and applications can never match (AC1). Keys with no applicable value are omitted from the snapshot (absence, not null).

### Retention and rollback eligibility
- Daily job deletes `change_set` rows with `created_utc < now() - 2 years` in small batches, one change set per transaction, so a group is always pruned whole. Live `scoped_value` rows are untouched. Job emits count, duration and failure metrics, no values.
- A change set is group-rollback eligible iff it still exists (so all its operations exist), every target value still exists or is restorable, the keys are not retired, the restored value passes current validation, and the caller may edit every affected value now. Otherwise the whole request is refused with zero changes.
- A rollback creates a new change set (`kind = rollback`, with `rollback_of_change_set_id` and per-operation `source_operation_id`). It restores each operation's before-state (a before-state of "absent" means delete the row).

### Owner decisions in this ADR

Owner decision Q7 (CONFIRMED B): rollback when a key changed after the change set being reverted.
- A. Refuse unless the current value equals the change set's after-state (strict).
- B. Allow; preview shows current value and restored value; commit requires the preview's expected versions. Recommended: strict refusal would make most real rollbacks impossible after any later edit, and the preview + expected-version already protects against surprises.

Owner decision Q8 (CONFIRMED A): tightening validation or changing a key's type when stored values would no longer pass.
- A. Reject the definition change (422) unless every stored value passes (admin sees the count of failing scopes). Recommended: keeps the invariant that every stored value is valid and every snapshot is servable.
- B. Accept; invalid stored values keep being served; they must be fixed before next edit.
- C. Accept and treat invalid values as absent. Rejected as silent behavior change.

Owner decision Q9 (CONFIRMED B): meaning of "required" validation.
- A. Enforced only on save of a value (cannot save null or empty) and on delete at a scope when no other scope would still supply a value for any registered pair that depends on it. Heavier.
- B. Required means the value, when stored, must not be null or empty; nothing else. Recommended for v1: pair-specific completeness cannot be checked at save time without knowing future pairs; add a snapshot-completeness diagnostic later.

Owner decision Q10 (CONFIRMED A): removing a key definition.
- A. Retire only (soft; name reserved; values and history kept; excluded from snapshots and lists). Recommended: preserves history and rollback.
- B. Hard delete when no values exist. Possible later.

## Consequences

- Constraints, not application code, prevent duplicates and invalid scope combinations.
- The revision row serializes all writes. Acceptable at configuration write rates; revisit only with evidence.
- Rollback of old history becomes impossible after 2 years by design; UI shows ineligible with a generic reason.
- Restoring a database backup can move the revision backward; `epoch` must change after a restore (ADR-0003) so clients do not reject the snapshot as "older". A restore brings back the epoch stored in the backup, so it does not change by itself: the operator runs `--job rotate-epoch` after every restore (README, "Operations runbook").
- The PostgreSQL provider requires PostgreSQL 15 or later (NULLS NOT DISTINCT). That requirement belongs to the provider and its migrations only; the domain and API contract do not depend on it.
- Port-level contract tests add some test code but keep the domain testable without a database and keep a second provider possible.

## Decisions confirmed (owner, 2026-11-20)

- Q7: B. Rollback is allowed after later edits; preview shows current and restored values; commit requires the preview's expected versions.
- Q8: A. A definition change (tighten validation or change type) is rejected with 422 unless every stored value passes; the admin sees the count of failing scopes.
- Q9: B. "Required" means a stored value must not be null or empty; no cross-scope completeness check in v1.
- Q10: A. Definitions are retired only (soft); name reserved; values and history kept.
- Q13 (affects this ADR): no coupling to PostgreSQL in the domain. Persistence sits behind repository interfaces; PostgreSQL-specific features are isolated in the PostgreSQL provider and its migrations; no LISTEN/NOTIFY or `pg_notify` in the write path (ADR-0003).

## Open questions

None for the owner. Role naming for the retention database role and CronJob schedule belong to platform-engineer; no owner input needed.
