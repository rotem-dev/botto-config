# Configuration API requirements

Build the central configuration API in C# on .NET 10 with PostgreSQL. Deliver database migrations, a versioned OpenAPI contract, and integration tests. The admin UI (02-admin-ui.md) manages settings through this API. The .NET package (03-dotnet-client.md) reads snapshots and subscribes to changes. See 04-keycloak-setup.md for identity and compatibility checks.

## Confirmed requirements

- Run dev on each developer's machine, test on the test server, and production on the production server. Each environment has its own deployment and database. Target Linux/Kubernetes for hosted workloads.
- Use Keycloak as the source of tenants and applications. One Keycloak Organization maps to one tenant. Each application–tenant pair has its own Keycloak service account.
- Manage non-secret settings. Keep integration credentials, passwords, and other secrets in Azure Key Vault.
- Support text, numbers, booleans, lists, and structured JSON. Administrators configure per-key validation, including required values, ranges, allowed choices, and JSON Schema.
- Resolve each key independently using the first stored value in this precedence order. Values at any shared scope can be overridden by higher-priority scopes.

| Priority | Scope | Identifiers |
|---|---|---|
| 1 | Application–tenant | Application and tenant |
| 2 | Tenant-wide | Tenant |
| 3 | Application-wide | Application |
| 4 | Global | Neither |

- Valid saves become active immediately. Notify connected applications so they apply effective updates within five seconds under normal operating conditions.
- Retain configuration history for two years without a version-count limit. Support rollback of a single key and of a group of changes saved together.

## Authorization

| Actor | Access |
|---|---|
| Platform administrator | Dedicated Keycloak role granting access across all tenants. Manage definitions, validation, editability, shared grants, values, and rollback. |
| Pair editor | Requires the editing role, assignment to the exact application–tenant pair, and a key marked user-editable. Only show keys the user can edit. |
| Shared editor | Requires a separate explicit grant to a Keycloak role for the shared value, independent of assignment to a pair. Grant scope can be global, tenant-wide, or application-wide. |
| Consumer service account | Read effective values and subscribe to changes for its mapped pair. Deny administrative access and access to any other pair. |

Validate JWT issuer, signature, expiration, audience, and the permitted scope. Bind tenant privileges to the organization that granted them and use only trusted identity mappings. Reject missing or ambiguous authorization claims. Enforce visibility on direct lookups, lists, search, history, and rollback previews. Rollback requires current permission to edit every affected value. A group rollback either restores the entire group or changes nothing.

## Proposed v1 implementation contract

Align the three components on OpenAPI before implementing the UI and client in separate sessions. The following is a proposed design.

- Store key definitions separately from scoped values. Include a stable definition ID, unique name, type, validation rules, and user-editable flag. Names are also unique as .NET configuration paths and JSON values have usable property names (422 `name_collision` and `invalid_property_name`, ADR-0004). Use database constraints to prevent duplicate values and invalid scope combinations. Distinguish absence of a scoped value from a stored value.
- Record stable tenant, application, and service-account identifiers. Store grants against the specific key, shared scope, and unambiguous Keycloak role reference. The deployment determines the environment.
- Store immutable change-set records with actor, UTC time, operations, before and after states, and rollback source if applicable. Rollback produces a new change set. Apply current validation and authorization before restoration. Prune expired history without deleting live values. Do not offer a group rollback unless every needed revision remains available.
- Apply a batch atomically. Record the revisions and update the configuration version in the same transaction. Require expected versions for mutations to avoid overwriting concurrent edits.
- Runtime reads return a complete effective snapshot with typed values and an opaque revision. Support conditional reads using an ETag or equivalent. Send revision-only invalidations after commit. A proposed transport is authenticated Server-Sent Events (SSE). On reconnect, check the current revision to recover from missed notifications. Keep notification delivery correct across API replicas.
- Provide metrics and logs for commits, refresh failures, delivery latency, retention jobs, and authorization failures. Exclude setting values, credentials, and tokens from operational logs.

| Proposed route | Contract |
|---|---|
| GET /v1/runtime/configuration | Resolve scope from the service account. Return snapshot or 304 for an unchanged conditional read. |
| GET /v1/runtime/changes | Stream authorized invalidations. Send no other tenant metadata or setting values. |
| GET /v1/admin/tenants and /v1/admin/applications | List authorized selectors. Exclude infrastructure and consumer identities from the application registry view. |
| /v1/admin/registry/tenants, /applications, /service-accounts (and /changes) | Administrator-only registry maintenance (create, update, deactivate, reactivate with If-Match; audited). Manual fallback A next to the default Keycloak sync, see ADR-0002. |
| GET /v1/admin/settings | Return authorized values, scope, validation, version, and available actions. |
| POST /v1/admin/change-sets | Validate and authorize each mutation. Commit all changes atomically. |
| GET /v1/admin/history | Return permitted revisions and rollback eligibility. |
| POST /v1/admin/rollbacks | Restore a scoped key or all members of a change set, subject to current permissions. |
| /v1/admin/key-definitions and /v1/admin/shared-grants | Manage definitions and shared grants. Specify CRUD details in OpenAPI. |

Document authentication, permission, validation, and conflict responses. Return actionable field errors without disclosing hidden data.

Malformed parameters: a query or header parameter that cannot be bound (not a GUID or number, the text `null`, or an empty value for an optional GUID such as `tenantId=`) is `400` problem+json with `errors[0].code = invalid_parameter`. An empty optional GUID is malformed, not treated as absent: omit the parameter instead. The raw value is not echoed. A route id that is not a GUID matches no route and is `404`. Authentication runs first, so malformed parameters give no oracle to anonymous callers.

## Acceptance checks

1. Resolve one key set at all four scopes and verify every fallback level. Exclude unrelated tenants and applications.
2. A user who edits a pair in Tenant A cannot use that grant in Tenant B. A shared role grant works independently of pair assignment and is confined to the granted scope and key.
3. Hidden keys cannot be retrieved directly or inferred from list, search, or history results. Mixed-permission rollback makes zero changes.
4. Invalid or stale batches make zero changes. Single and grouped rollback create new immutable history. Two-year pruning preserves live values.
5. A consumer can fetch and subscribe only for its pair. Effective changes reach all affected connected clients within five seconds under normal conditions. Test reconnects and API restarts.
6. Complete the Keycloak verification guide before enabling organization-derived authorization.

## Open decisions

Confirm the precise application enrollment mechanism, whether a shared grant also requires the general editor role and user-editable marker, and who can create or remove overrides. Confirm supported JSON Schema dialect and size limits. Keep unresolved authorization paths denied until policy is approved. Routes, storage layout, and SSE are design proposals.
