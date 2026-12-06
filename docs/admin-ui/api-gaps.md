# Admin UI: gaps between the API contract and the UI needs

- Status: Accepted (2026-12-04; resolutions below, contract in openapi/v1.yaml, decision in ADR-0005)
- Date: 2026-12-04
- Checked against: openapi/v1.yaml, openapi/examples/*.json, `src/ConfigurationService.Api/Endpoints/AdminEndpoints.cs`, `src/ConfigurationService.Persistence.PostgreSql/PgVisibility.cs`
- Severity: High = a required workflow cannot be done well or at all; Medium = workable with a weaker UX or a client-side workaround; Low = polish or fixture drift.
- Every proposed API change must keep the non-disclosure rules (ADR-0002): additions return only data about operations and keys the caller can already see. Changes to business rules go through the Delivery Lead.

| Id | Severity | Gap | Effect on the UI | Workaround without API change | Proposed API change |
|---|---|---|---|---|---|
| G1 | High | No list of the caller's authorized pairs. `/tenants` and `/applications` are independent lists (AdminEndpoints `ListTenants`, `ListApplications`). An editor with Acme/Billing and Beta/Shop can pick Acme/Shop. | The context switcher offers combinations that give an empty page. The UI cannot pick a correct default pair for an editor. | Remember the last context that returned items; show "No settings for this selection". | Add `pairs: [{tenantId, applicationId}]` to `GET /v1/admin/me` for editors (their own pairs only), or a `GET /v1/admin/pairs` selector. Administrators can keep using the registry. |
| G2 | High | History operations and rollback preview items carry `definitionId` only, no key name. Non-administrators cannot call `/key-definitions`. | History and rollback preview cannot show key names without extra lookups. Names of retired keys cannot be found at all by editors. | Build a definitionId-to-name map from `/settings` pages (all pages, since there is no definitionId filter, G3). Show "Retired key" when not found. | Add `name` to each visible history operation and each rollback preview item. These are keys the caller can already see, so nothing new is disclosed. |
| G3 | Medium | `GET /v1/admin/settings` has no `definitionId` filter and there is no single-setting GET. | Deep links to a key (`/settings/<definitionId>`) and refresh of one key after a save need a full search. | Search by exact name and match client-side; refetch the current page. | Add a `definitionId` query filter (repeatable) to `/settings`. |
| G4 | Medium | History filters are only `definitionId` and scope kind. No `tenantId`/`applicationId`, no date range, no actor, no lookup of one change set by id. | "History for Acme" or "what changed yesterday" is not possible without paging through everything. A link to one change set cannot be opened. | Filter the loaded page client-side and say so ("Filtered within loaded entries"). | Add `tenantId`, `applicationId`, `from`, `to` filters and `GET /v1/admin/history/{changeSetId}` (404 when not visible). |
| G5 | High | `creatableScopes` is returned only when both `tenantId` and `applicationId` are given (AdminEndpoints line 201). A shared editor with a global or application-wide grant usually has no visible tenant (and for global no visible application) to form a pair. | Such a shared editor can update an existing value (`actions`) but the UI cannot know it may create the value if it does not exist yet. Also an administrator working "tenant-wide only" gets no creatable list (administrators can rely on `editAnyScope`). | For administrators, use `editAnyScope`. For shared editors, none that is safe; the UI would have to guess. | Return `creatableScopes` for the scopes the context allows: tenant only -> tenant-wide; application only -> application-wide; none -> global (and the shared scopes the caller holds). |
| G6 | Medium (owner question Q6) | No "value you would inherit if you remove your value". The API gives the effective value and its source (Q5 A), not the next value in line. | "Remove value" cannot tell an editor what comes back. | Administrators can compute it from the ladder. Editors get "This pair will use the inherited value" without the value. | Add `inheritedIfRemoved: {value, sourceScope}` per key in pair context, if the owner agrees it may be shown to editors. |
| G7 | Medium | Size limits (text 64 KiB, JSON 256 KiB, list 1000 items, depth 32, 100 operations per change set, schema 64 KiB) are configuration (`Limits:*`) and not exposed. | The UI cannot show "12 of 1000 items" or stop a 101st pending change reliably. | Hard-code the ADR-0002 Q4 defaults and rely on 422 `limit_exceeded`. | Add a `limits` object to `GET /v1/admin/me`. |
| G8 | Medium | `environment` is free text (`Service:EnvironmentName`, default `dev`). No kind such as production. | The UI cannot color the environment band reliably. | Map known names (`dev`, `test`, `prod`, `production`) in UI configuration; unknown names get the cautious (production) style. | Add `environmentKind: development | test | production` to `/me`, or keep the mapping in the UI build configuration (decision for Delivery Lead). |
| G9 | Low | `principalType` is a single value: a user with both pair grants and shared grants is `pairEditor`. `capabilities.rollback` is always true. The fixtures `pair-editor.json` and `shared-editor.json` lack `manageRegistry`, which the API returns. | Misleading if the UI branches on `principalType`. | Use `capabilities`, `actions`, `creatableScopes` and `rollbackEligible`; show `principalType` only as a label. | Update the two fixtures to include `"manageRegistry": false`. Optionally document that `principalType` is a label only. |
| G10 | Medium | Fixture `history-partial.json` contains `"actor": "admin"` while `partiallyVisible` is true. The contract and the implementation omit the actor in that case. The fixture also lacks `target`, `scope`, `before`, `after`. | UI work built on the fixture would display a withheld actor and miss the before/after layout. | Ignore `actor` when `partiallyVisible` is true. | Fix the fixture: remove `actor`, add `target`, `scope`, `before`, `after` for the visible operation. |
| G11 | Medium | The error code catalogue is not in the contract. Codes found in the code include `null_not_allowed`, `type_mismatch`, `too_short`, `too_long`, `out_of_range`, `not_allowed`, `schema_violation`, `invalid_property_name`, `limit_exceeded`, `retired_key`, `duplicate_operation`, `value_required`, `unknown_scope`, `empty_change_set`, `values_invalid`, `name_taken`, `name_collision`, `invalid_name`, `invalid_schema`, `remote_ref`, `invalid_rule`, `invalid_element_type`, `grant_exists`, `invalid_role`, `validation_timeout`, `ineligible`, `idempotency_key_reuse`. | The UI must rely on server `message` text for unknown codes. | Show the server `message` as the default; map known codes to friendlier copy (copy-and-error-messages.md). | List the codes per route in openapi/v1.yaml (an enum or a table in descriptions). |
| G12 | Medium | Shared grants take a free-text role reference (type, client id, name). There is no list of Keycloak roles and no check that the role exists. | A typo creates a grant that never matches anyone, silently. | Show the exact token location the API will match and a "Check spelling in Keycloak" hint. | Optional: a read-only role list (needs Keycloak admin access; the registry sync client could provide it). Owner and Delivery Lead decision. |
| G13 | Low | No validate-only (dry run) for change sets. JSON Schema is evaluated on the server only. | Errors appear only on save. For a group save this means "Nothing was saved" after the attempt. | Local checks for type, range, length, choices, JSON syntax and property names; server is authoritative. | Optional: `POST /v1/admin/change-sets?dryRun=true` returning the same 4xx without committing. |
| G14 | Low | No change notification for the admin UI. Another user's save is seen only on refetch or on a 409. | Stale screens on long sessions. | Refetch on window focus and every 60 s while a panel is open; 409 handling covers the risk. | None needed for v1. |
| G15 | Low | No "reach" count for a shared-scope change. | The confirm step cannot say how many pairs change. | Administrators: count active service accounts from `/registry/service-accounts` (filter by tenant or application; global = all). Shared editors: no count, a fixed sentence. | Optional: `affectedPairs` count in `/settings` for administrators. |
| G16 | Low | The realm fixture redirect URI is `http://localhost:4200/*`; Vite's default dev port is 5173. | Sign-in fails in dev with "Invalid redirect URI". | Configure the Vite dev server on port 4200 (`server.port: 4200, strictPort: true`). | None; record in the UI README. |
| G17 | Low | History scopes are ids only. Editors' `/tenants` lists only active, visible tenants, so an old entry for a deactivated tenant has no label. | A raw uuid appears in history. | Show "Tenant no longer available" with the short id. | Optional: include `tenantLabel`/`applicationLabel` on visible history operations. |
| G18 | Low | `/settings` returns no `retired` flag (retired keys are excluded), so keys that appear in history but not in settings cannot be told apart from keys that lost visibility. | Copy must stay neutral: "This key is not available to you now." | Neutral copy (also correct for non-disclosure). | None. |

## Confirmed as sufficient (no gap)

- Search, paging and totals on `/settings` run inside the authorized set; `total` for administrators only. Matches the non-disclosure rule. The UI shows "Showing 50" without a total for editors.
- Source scope label of the effective value (`effective.sourceScope`) when both tenant and application are given (Q5 A).
- Available actions per value (`scopes[].actions`: update, delete) and creatable scopes (`creatableScopes`), apart from G5.
- `scopes[]` is filtered to the context: values with no tenant or the given tenant, and no application or the given application (PgVisibility `ListVisibleValuesAsync`), which is exactly the ladder the UI needs.
- 409 errors carry `index` and `currentVersion` (Problems.cs), enough to mark the conflicting item. The fixture `conflict-409.json` omits `currentVersion`; adding it would make fixture-based UI work match (Low).
- Rollback preview returns current value, version, restored value and action per item; commit takes expected versions.
- `/v1/admin/me` gives the environment name. It does not give the user's display name; use the ID token claims (`name`, `preferred_username`) from keycloak-js.

## Resolution (2026-12-04)

The owner's answers (ADR-0005 "Owner answers") and the architect's contract decisions settle each gap as follows. "Contract" means the change is specified in openapi/v1.yaml; the API implements it since 2026-12-04 (implementation-plan.md step 1).

| Id | Resolution |
|---|---|
| G1 | Contract: `pairs` on `GET /v1/admin/me` (own pairs; null for administrators; [] for shared editors without pairs). |
| G2 | Contract: `name` and `type` on visible history operations and rollback preview items. |
| G3 | Contract: repeatable `definitionId` filter on `GET /v1/admin/settings` (at most 100). No single-setting route. |
| G4 | Contract: `tenantId` and `applicationId` filters on `GET /v1/admin/history` (owner answer 4 A). Date range, actor filter and lookup by change-set id: not in v1. |
| G5 | Contract: `creatableScopes` for every context; without context it also lists the caller's own grant scopes on the key. |
| G6 | Contract: `fallback` {value, sourceScope} or null, same disclosure rule as `effective` (owner answer Q6 A). |
| G7 | No API change in v1: the UI uses the ADR-0002 Q4 defaults and the server's 422 `limit_exceeded` stays authoritative. |
| G8 | No API change: `environmentKind` comes from the UI runtime configuration; a name mismatch with `/me` or an unknown kind uses the production style. |
| G9 | Fixtures fixed (`manageRegistry: false`, `pairs`). `principalType` documented as a label only; `capabilities.rollback` as a hint. |
| G10 | Fixture fixed: no actor, with target, name, type, scope, before and after. |
| G11 | Not in this step: the UI maps known codes (copy-and-error-messages.md) and shows the server message for others. |
| G12 | Owner answer 3 A: the role is typed by hand; suggestions come from the existing `GET /v1/admin/shared-grants` list. No role endpoint, no Keycloak read. |
| G13 | Not in v1 (no dry run). |
| G14 | Not in v1 (refetch on focus and the 409 handling are enough). |
| G15 | Not in v1: administrators count active service accounts from the registry; shared editors see a fixed sentence. |
| G16 | Decided: Vite dev server on port 4200 with strictPort. |
| G17 | Not in v1: neutral label "Tenant no longer available" with the short id. |
| G18 | No change (neutral copy). |
| 409 fixture | `conflict-409.json` now carries `index` and `currentVersion`. |
| Headers | Contract: `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on every `/v1/admin/*` response. |

## Noted after the design review

Accepted (Delivery Lead, 2026-12-04, restoring the accepted check 8a).

- A rollback takes no note: `POST /v1/admin/rollbacks` has no note field, so the undo dialog has none. A note could be added later as an optional field without breaking clients.
