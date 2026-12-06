# Admin UI implementation plan

- Status: Accepted (2026-12-04, owner answers "8 B, the rest A"; ADR-0005)
- Scope: the API additions, then `web/admin-ui/`. Local commits only; deployment, image push and remote work wait until the API, the .NET
  client package and the admin UI are all finished (section 6).
- Each step ends with its verification criteria passing, then a local commit. qa and code-reviewer check each step before the next one starts.

## 0. Contract (done in this step, architect)
- openapi/v1.yaml: `pairs` on `/me`; `fallback`, context-independent `creatableScopes` and a repeatable `definitionId` filter on
  `/settings`; `tenantId`/`applicationId` filters on `/history`; `name`/`type` on history operations and rollback preview items;
  `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on `/v1/admin/*`. Named schemas `PairRef`, `HistoryOperation`,
  `RollbackPreviewItem` (no wire change). No new route.
- openapi/examples: fixed `history-partial.json` (no actor), `conflict-409.json` (`index`, `currentVersion`), persona `/me` files
  (`manageRegistry`, `pairs`). New UI fixtures: `tenants.json`, `applications.json`, `settings-administrator.json`,
  `settings-pair-editor.json`, `settings-shared-editor.json`, `history-administrator.json`, `rollback-preview.json`,
  `rollback-commit.json`, `rollback-ineligible-422.json`, `change-set-created.json`, `forbidden-403.json`, `key-definitions.json`,
  `shared-grants.json`, `sync-status.json`. They share one consistent sample world (tenants acme and beta, applications billing and
  shop, four keys).

## 1. API implementation (backend-developer; then qa and code-reviewer)
Implemented 2026-12-04 (items 1 to 8, additive, no migration); qa and code-reviewer checks follow. In the dev realm editor-both has editor rights
in acme only, so "both pairs" is proven by the integration tests, not by the local collection.
Order (each item with its tests in the same commit):
1. Headers: a filter on the `/v1/admin` groups (or a middleware for the `/v1/admin` path prefix) that sets `Cache-Control: no-store` and
   `X-Content-Type-Options: nosniff` before authentication runs, so 401, 403 and 404 problems carry them too.
2. `/me` `pairs`: from `Principal.Access.Pairs` (already resolved and active), `null` for administrators, ordered by tenant id then application id.
3. History and rollback preview `name`/`type`: join `config.key_definition` (already joined in the visibility predicate) when loading
   operations; preview items take them from the plan's definitions.
4. `/settings` `definitionId` filter: `Guid[]` query binding, more than 100 is 400 `invalid_parameter`; applied in
   `ListVisibleDefinitionsAsync` and in the administrator `total`.
5. `creatableScopes` for every context (AdminEndpoints `ListSettings`): candidates per context as in openapi/v1.yaml, filtered by
   `CanEdit` and "no value at that scope among the visible values".
6. `fallback`: one more `DISTINCT ON` query like `GetVisibleEffectiveValuesAsync` with `scope_kind > 1`, run only when both ids are given
   and `CanSeeEffective` is true.
7. `/history` `tenantId`/`applicationId`: extend `HistoryQuery` and the `EXISTS` predicate in `ListVisibleHistoryAsync`
   (`o.target_kind = 'value' AND (@t IS NULL OR o.tenant_id IS NULL OR o.tenant_id = @t) AND (@a IS NULL OR o.application_id IS NULL OR o.application_id = @a)`),
   inside the visibility predicate. Also the in-memory provider, if one exists, must reproduce it.
8. Postman collection: requests or tests for the new query parameters and fields; `node postman/check-collection.js` passes.

Verification criteria (API):
- `dotnet test` passes, including `ContractTests` (routes unchanged).
- Headers: every `/v1/admin/*` response (200, 400, 401, 403, 404, 409, 422) has both headers; `/v1/runtime/*` and `/health*` are unchanged.
- `pairs`: administrator null; editor-acme exactly its pair; editor-both both pairs; shared-user []; a pair whose service account is
  deactivated disappears on the next request.
- `name`/`type`: present on every visible operation; a partially visible change set still lists only visible operations with no hidden
  name; preview items of a key rollback and a group rollback carry them.
- `creatableScopes`: for each persona and each of the four contexts, no scope is offered where the caller cannot edit or where a value
  exists; a foreign tenant gives none of the tenant or pair candidates; a shared editor without context gets its own grant scopes only.
- `fallback`: administrator and pair editor (own pair) get the next value in line, null when only a pair value exists, a stored JSON null
  as `{value: null}`; pair editor on a foreign pair and every shared editor get no `fallback` field; no context gives no field.
- `/history` filters: hidden operations never make a change set match (a change set with only a hidden match is not listed); paging
  over a filtered list returns each change set once; definition and grant operations never match a tenant or application filter;
  invalid ids are 400 `invalid_parameter`.
- `/settings?definitionId=`: hidden, retired and unknown ids are absent for non-administrators; 101 ids is 400.

## 2. UI scaffold (frontend-developer) in `web/admin-ui/`
- Vite 8 + React 19 + TypeScript (strict), npm + `package-lock.json`, `.nvmrc` (24), `engines`.
- Tailwind 3.4 through PostCSS, `darkMode: 'class'`, colors only as semantic CSS variables (light and dark sets in one `tokens.css`);
  Radix, cva, clsx, tailwind-merge; Lucide; Sonner; i18next (English only, all strings in `locales/en.json`).
- Oxlint (react, react-hooks, jsx-a11y, typescript plugins), `tsc --noEmit`, Vitest + Testing Library + user-event + MSW (jsdom),
  vitest-axe, Playwright with @axe-core/playwright.
- Scripts: `dev` (port 4200, strictPort, proxy `/v1` to http://localhost:8080), `dev:mock` (MSW, persona by `?persona=`), `gen:api`
  (openapi-typescript from `../../openapi/v1.yaml`), `check:api` (fails if the generated file differs), `check:examples` (validates each
  `openapi/examples/*.json` against its schema), `lint`, `typecheck`, `test`, `build`, `e2e:mock`, `e2e:local`.
- Runtime config: `public/config.example.json` checked in (environmentName, environmentKind, keycloakUrl, realm, clientId);
  `public/config.json` git-ignored.
- `public/color-mode.js`: reads `localStorage['configuration-admin-ui.colorMode']`, sets the `dark` class and `color-scheme` on
  `<html>` before the app script; loaded in `<head>` without `async`/`defer`. No inline script (CSP).
- Structure: `src/app` (router, providers), `src/auth` (keycloak-js wrapper, session store, BroadcastChannel), `src/api` (axios client,
  problem+json parser, generated schema, query keys), `src/theme` (color-mode store and menu), `src/features/{settings,history,definitions,grants,registry}`,
  `src/components/ui`, `src/mocks` (MSW handlers per persona from `openapi/examples/`).

Verification: `npm ci`, `lint`, `typecheck`, `check:api`, `check:examples`, `test`, `build` pass; the app starts on 4200 in mock mode.

## 3. Components and features, in order
Each item lists what it builds on. Component tests (Vitest + MSW + axe in light and dark) come with each item.
1. Design tokens and primitives: color tokens (light and dark), type scale, focus ring, Button, IconButton, Input, Select, Switch (two-option
   On/Off), Dialog, Sheet (side panel), Tooltip (UTC times), Toast setup, Table shell, ScopeBadge (text + glyph), EnvironmentBand.
2. Color mode: store, user-menu control (System, Light, Dark), `matchMedia` listener, persistence.
3. App shell: environment band (name from `/me`, kind from config, mismatch warning), top bar, rail, skip link, page titles with
   environment, 403 "no access" page.
4. Auth: keycloak-js `login-required` + PKCE, token in memory, `updateToken(30)` interceptor, one 401 retry, sign-out (post-logout URI),
   session-change clearing (`queryClient.clear()`, drafts, pending tray), BroadcastChannel sign-out, query keys starting with
   `[environment, subject]`.
5. Context switcher: administrators any tenant and application (or none); pair editors only `/me.pairs`; shared editors none. Kept in the URL.
6. Settings list: TanStack Table, search (debounced), scope filter, cursor paging ("Load more"; total for administrators), key name with
   bold last segment, effective value and source label, compact four-cell ladder (administrators) or two-line view (editors).
7. Side edit panel: full ladder (administrators), "Your value" / "Inherited from ..." (editors), constraints, secret reminder, explicit
   target scope from `actions`/`creatableScopes`, Save button naming the scope, optional note, "Remove value" confirm with `fallback`.
8. Value editors: text, number, boolean, list (Move up/down, counter), JSON (Format, line/column errors, property-name checks); Zod
   from `validation`; server 422 mapped by JSON pointer; "Empty (null)" only for nullable keys.
9. Saves: single save, pending-changes tray and review page (grouped and shared-scope saves, reach line, confirm naming the environment),
   Idempotency-Key per attempt, 409 compare view ("Use the current value" / "Keep mine and save again"), reload via `definitionId`.
10. History: list newest first with paging to the 2-year limit, tenant/application filters from the context, local time with UTC on
    hover and focus, key names from `name`, partially visible entries with the fixed sentence.
11. Rollback: preview (before, now, after, "Changed since"), confirm, commit with `expectedVersions`, 409 forces a new preview,
    "Undo this setting only" for visible operations, generic 422 `ineligible` text.
12. Administration: key definitions (create, edit with If-Match, retire, user-editable marker, validation and JSON Schema text);
    shared grants (role typed by hand with suggestions from the grant list, "no effect until user-editable" warning); registry view only
    (sync status, tenants, applications, service accounts, changes); "Manage people in Keycloak" link to the admin console.

## 4. Tests and verification criteria (UI)
- Always: Oxlint, typecheck, `check:api`, `check:examples`, component tests, production build (docs/02 step 5).
- Component (Vitest + MSW): each persona sees only fixture-allowed keys and actions; 409, 422 and 403 handling; drafts kept; session
  change clears data; axe with zero violations on every page component, once with and once without the `dark` class.
- Browser, mock mode (Playwright + MSW, CI): docs/02 checks 1 to 4 with the fixtures; keyboard-only paths; focus after dialogs;
  Playwright projects `light` and `dark` (`colorScheme`), axe (including color-contrast) on every screen in both; 200 % zoom and a
  320 px wide viewport in both modes; color-mode checks 47 to 49 of acceptance-checks.md.
- Browser, local mode (compose API, dev realm, real sign-in): admin-user, editor-acme, editor-both, shared-user (passwords from the
  environment only, never in files); grouped save; rollback; mixed-permission rollback refused without hidden data; restricted
  visibility after navigation, search and session change; axe in both modes on the main screens.
- Done when: every acceptance check in acceptance-checks.md (1 to 52) passes or is listed as a known limit with a reason, and docs/02
  items 1 to 5 are shown by the tests above.

## 5. Order summary
API headers -> `/me` pairs -> history/preview names -> settings filter -> creatableScopes -> fallback -> history filters -> Postman ->
UI scaffold -> tokens and primitives -> color mode -> shell -> auth -> context -> settings list -> side panel -> editors -> saves ->
history -> rollback -> administration -> full verification.

## 6. Notes for the end (not now)
- UI Dockerfile (multi-stage: node build, nginx-unprivileged, read-only root, non-root), nginx config with CSP, SPA fallback, `no-store`
  for `index.html`, `config.json` and `color-mode.js`, immutable hashed assets.
- k8s: UI Deployment, Service, ConfigMap (`config.json`), Ingress path `/` on the same host, NetworkPolicy, overlays per environment.
- CI job: npm ci, lint, typecheck, check:api, check:examples, test, build, e2e:mock, image build (not pushed).
- Keycloak per environment: exact HTTPS redirect URI, web origin and post-logout URI for `configuration-admin-ui`.
