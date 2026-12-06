# ADR 0005 — Configuration admin UI: location, serving, sign-in and contract use

- Status: Accepted (2026-12-04, project owner: "8 B, the rest A"; see "Owner answers")
- Date: 2026-12-04 (proposed and accepted the same day)
- Decision owner: Project owner (Delivery Lead coordinating)
- Related issue, brief, or PR: docs/02-admin-ui.md, docs/01-configuration-api.md, docs/04-keycloak-setup.md, ADR-0002 (identity and authorization), openapi/v1.yaml, docs/admin-ui/ (design brief, api-gaps, owner-questions, implementation-plan)
- Supersedes / superseded by: none. Extends ADR-0002 with the additive admin contract fields listed under "API additions"; ADR-0002's visibility rule is unchanged.

## Context

docs/02 requires an English-only admin UI with a fixed stack: TypeScript, React 19, Vite 8, React Router 7, Tailwind CSS 3, Radix UI,
TanStack Query 5 and Table 8, React Hook Form and Zod, Axios, i18next/react-i18next (English only), the Keycloak JavaScript adapter,
Lucide React, Sonner, date-fns, clsx, class-variance-authority, tailwind-merge, Oxlint. The API is the only enforcement point (ADR-0002);
the UI shows what the API allows (`actions`, `creatableScopes`, `rollbackEligible`, `/v1/admin/me` capabilities).

Facts found in the repository (2026-12-04):
- The API publishes only `/v1` through the ingress (`deploy/k8s/base/ingress.yaml`, one host per environment). It has no CORS and sets no
  `Cache-Control` on `/v1/admin` responses. `RequireExplicitPolicyMiddleware` denies every endpoint that has no route class.
- Local dev: compose API on `127.0.0.1:8080`; Keycloak is not in compose (the dev realm `configuration-dev` runs on a remote HTTPS Keycloak
  with a `/auth` context path, see `scripts/run-local-checks.ps1`).
- Realm fixture (`docs/keycloak/realm-fixture.json`, realm `configuration-test`): client `configuration-admin-ui` is public, standard flow,
  PKCE S256, direct grants off, access token 300 s, default scope `configuration-api` (audience mapper to `configuration-api`), optional
  scope `organization`. Redirect URI `http://localhost:4200/*` and web origin `http://localhost:4200` (an Angular port, not Vite's default 5173). Decided: the Vite dev server runs on port 4200 (`strictPort`) so the existing redirect URI and web origin stay valid; only a post-logout redirect URI must be added.
  The fixture now sets the post-logout redirect URI `http://localhost:4200/*` (attribute `post.logout.redirect.uris`); the owner also added it to the dev realm on 2026-12-05. The `organization` scope in the fixture has only the membership mapper; the group-membership mapper
  is added by hand (README step 2).
- Roles used by the API (configuration, ADR-0002 Q11 still open): client role `platform-admin` on `configuration-api`; nested organization
  role `configuration-editor` on the application client (`billing`); shared roles by explicit reference (example
  `shared-editors/global-config-editor`). Required API scope `configuration-api`. Organization-derived authorization is on in dev only.
- Test users: `admin-user`, `editor-acme`, `editor-both`, `shared-user` (passwords only in the git-ignored `.env.secrets.ps1`).
- The CI checks only that `openapi/examples/*.json` is valid JSON, not that it matches the schemas. `history-partial.json` carried an
  `actor` although the schema and the code omit it for partially visible change sets (fixed with this decision).

## Options considered

### 1. Where the UI lives
- A. `web/admin-ui/` in this repository. One commit can change `openapi/v1.yaml`, the API and the UI together; types are generated from the
  file in place; the local-only workflow (no remote yet) stays simple. Cost: a .NET repository gains a Node toolchain and a second CI job.
- B. Separate repository. Clean ownership, but the contract must be copied or published, and it is cross-repository work (owner decision).
- Recommendation: A.

### 2. How it is served
- A. Static files in an unprivileged nginx container, same ingress host: `/` goes to the UI service, `/v1` to the API (unchanged). Same
  origin, so no CORS; security headers and the SPA fallback live in nginx; the UI is released independently of the API image.
- B. Served by the API (ASP.NET static files). One image, but couples UI and API releases, needs anonymous static routes and an SPA
  fallback next to the deny-by-default middleware, and puts browser security headers into the API.
- C. Separate host plus CORS on the API. Needs a CORS policy per environment (origins, `Authorization`, `Content-Type`, `If-Match`,
  `Idempotency-Key`, exposed `ETag` and `Location`), preflight handling before authentication and the explicit-policy middleware, and a
  second TLS host. More moving parts with no benefit here.
- Recommendation (accepted): A. CORS is not added to the API. Option C stays possible later as an additive change (`Cors:AllowedOrigins`, empty by default).

### 3. Sign-in and tokens
- keycloak-js (26.x adapter line, released separately from the server; check it works with server 26.8.2), `onLoad: 'login-required'`,
  `pkceMethod: 'S256'`, `checkLoginIframe: false`, no silent check-sso iframe. Reason: every page of this tool needs a signed-in user,
  and the iframe flows break when browsers block third-party cookies (Keycloak is on another site than the UI in dev).
- Tokens stay in memory only (keycloak-js default). Never in localStorage or sessionStorage. A reload signs in again through the
  Keycloak SSO cookie (top-level redirect, usually without a prompt).
- Refresh: an Axios request interceptor calls `updateToken(30)` before each request (one shared in-flight refresh); a 401 triggers one
  refresh and one retry, then sign-in again. `onAuthRefreshError` and `onAuthLogout` end the session in the UI.
- [DR] 2026-12-04 (replaces the last sentence above and "a refresh error" in section 4): only these end the session: a 400, 401 or 403
  answer from Keycloak to the refresh, a missing refresh token, `onAuthLogout`, or a second 401 from the API. A refresh that brings
  another user (`sub`) also ends the session, and keeps nothing: pending changes are removed. Any other refresh failure
  (no connection, a busy or unreachable Keycloak) fails only that request, as a network error, and keeps the session.
  `onAuthRefreshError` is not used: keycloak-js raises it for a dropped connection too.
- Requested scope: `openid organization:*` so a member of several organizations (editor-both) gets every membership in one token without an
  organization picker. This is verified with the password grant only; it must be verified with the browser code flow (docs/04 step 6).
- Fixed `redirectUri` = the site root (for example `http://localhost:4200/`), the wanted route is kept in the OAuth `state`-adjacent
  sessionStorage entry (route only, no token), so Keycloak can use exact redirect URIs in test and production.
- Sign-out: `keycloak.logout({ redirectUri: origin + '/' })`; needs a post-logout redirect URI on the client. Cross-tab: a BroadcastChannel
  message makes other tabs clear their data and sign out too.
- Unsaved pending changes (setting values and the note, never tokens) are kept in `sessionStorage` for the same user (`sub`) and environment, restored after sign-in, and removed on explicit sign-out or when the user or environment differs (Delivery Lead, 2026-12-04, consistent with flow F8; this narrows "drop the unsaved-edit draft" in section 4 and the storage sentence under "Color mode").

### 4. Server-state isolation
- Every query key starts with `[environment, subject]` (environment from runtime config and checked against `/v1/admin/me`, subject = token
  `sub`), then resource, then tenant, application, scope and filters. When the subject changes, on sign-out, or on a refresh error:
  cancel queries, `queryClient.clear()`, drop the unsaved-edit draft, return to the start page. No query persistence to storage.
- After a save or rollback: invalidate settings and history for the environment and subject (all tenants and applications), and `me`.
- [DR] 2026-12-04: "a refresh error" above means only one that ends the session (section 3): a 400, 401 or 403 answer from Keycloak,
  a missing refresh token, `onAuthLogout`, or a second 401. Any other refresh failure fails only that request as a network error; the
  session stays and nothing is cleared.

### 5. Contract use
- Types: `openapi-typescript` generates `src/api/schema.d.ts` from `../../openapi/v1.yaml` (types only, no runtime code). A small
  hand-written Axios module and TanStack Query hooks use those types. CI fails when the generated file is out of date.
  Rejected: Orval (generated hooks and clients are hard to shape around If-Match, Idempotency-Key and problem+json handling) and hand-written
  types (drift).
- Mocks: MSW 2. Handlers per persona (administrator, pair editor, shared editor) built from `openapi/examples/` plus new examples (settings
  lists per persona, rollback preview, definitions, grants, tenants, applications, 409 and 422 problems). The same handlers serve
  `npm run dev:mock` and the component tests. A CI step validates every example against its schema.

### 6. Runtime configuration
- One image for every environment. nginx serves `/config.json` (from a ConfigMap): environment name, Keycloak URL, realm, client id.
  The API base is always the same origin (`/v1`). In dev the Vite server serves `public/config.json` (git-ignored local copy of a
  checked-in example) and proxies `/v1` to `http://localhost:8080`.

### 7. Security headers (nginx, option 2A)
- `Content-Security-Policy: default-src 'self'; script-src 'self'; connect-src 'self' <keycloak origin>; frame-src <keycloak origin> only if
  ever needed (not with the chosen flow); img-src 'self' data:; style-src 'self' (check Radix/Sonner; add a hash or 'unsafe-inline' for
  style only if a library injects a style element); object-src 'none'; base-uri 'self'; form-action <keycloak origin>; frame-ancestors 'none'`.
- `Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff`, `Permissions-Policy` minimal, HSTS at the ingress in test and production.
  `index.html` and `config.json` are `no-store`; hashed assets are immutable.
- API (small change): `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on `/v1/admin/*` responses (they carry values).
- [DR] 2026-12-04 (Delivery Lead, technical hardening after review): the UI address proxies only `/v1/admin/`, all the UI calls; any
  other `/v1` path is 404 from nginx. Responses nginx makes itself carry the headers above plus `Cross-Origin-Opener-Policy: same-origin`
  (sign-in is a full-page redirect, no popup). The API's own `/v1` publication is unchanged.

### 8. Testing
- docs/02 requires only Oxlint and the production build. Add: `tsc --noEmit` (Vite does not type-check), Vitest + Testing Library +
  user-event (jsdom) with MSW for component and flow tests, axe checks in component tests, and Playwright e2e in two modes: mock mode
  (MSW, no Keycloak, runs in CI) and local-stack mode (compose API, dev realm, real sign-in for admin-user, editor-acme, editor-both,
  shared-user; passwords from the environment only) with @axe-core/playwright. Reason: docs/02 verification steps 1 to 4 (restricted
  visibility after navigation, search and session change; mixed-permission rollback; keyboard and focus) cannot be shown by a build.
  Accepted (owner answer 5 A, Q3 B): every axe check, component and browser, runs once in light and once in dark mode (component tests
  toggle the `dark` class; Playwright uses `colorScheme: 'light'` and `'dark'` projects), including color-contrast rules.

### 9. Toolchain
- Node 24 LTS in CI and Docker (Vite 8 needs Node 20.19+ or 22.12+); `.nvmrc` and `engines`. Local Node 25 works but is not in Vite's CI.
- npm with a committed `package-lock.json` (already installed; no extra tool). Exact versions pinned.
- React Router 7 in data mode (`createBrowserRouter`), not framework mode (no SSR, no React Router Vite plugin).
- Tailwind CSS 3.4 through PostCSS (not `@tailwindcss/vite`, which is v4). Radix primitives styled with Tailwind, cva and tailwind-merge.

### 10. Light and dark mode (added after owner answer Q3 B)
- A. Follow the operating system only (`prefers-color-scheme`). No control in the UI; a user on a shared or badly set machine cannot change it.
- B. A UI switch only, default light. Ignores the system setting that most users already chose.
- C. Three-way setting "System / Light / Dark", default System, the choice remembered in the browser (`localStorage`), applied before the
  first paint. Small cost: one tiny same-origin script and one storage key that holds no personal or protected data.
- Recommendation and decision: C (details under "Decision").

## Owner answers (2026-12-04)

The owner answered "8 B, the rest A" to the questions in this ADR and in docs/admin-ui/owner-questions.md. Recorded answers:

| # | Question | Answer | What it means |
|---|---|---|---|
| ADR 1 | Where the UI lives | A | `web/admin-ui/` in this repository. |
| ADR 2 | How it is served | A | Its own small nginx container on the same host as the API (`/` to the UI, `/v1` to the API). Same origin, so no CORS. |
| ADR 3 | Shared-grant roles | A | The administrator types the Keycloak role (type, client id, name). Roles already used in grants are offered as suggestions. |
| ADR 4 | History filters by tenant and application | A | Added now (API addition below). |
| ADR 5 | Automatic UI tests | A | Component tests, browser tests that sign in as each test user, and accessibility checks. |
| Q1 | Devices | A | Desktop and laptop first. Must still work at 200 % zoom and in a narrow window (320 CSS px reflow). |
| Q2 | Branding | A | Neutral, clean look; plain name "Configuration"; a place is kept for a logo. |
| Q3 | Dark mode | B | Light and dark mode in version 1 (option 10 C). |
| Q4 | Environment display | A | Colored band on every page with the environment name. |
| Q5 | Read-only keys for editors | A | Editors see only the keys they may edit (unchanged ADR-0002 rule). |
| Q6 | Value after removing one's own value | A | Shown before removal; needs the `fallback` field (API addition below). |
| Q7 | History | A | Newest first, paged, back to the 2-year retention limit. |
| Q8 | Values | A | Plain text, with the reminder "Do not store secrets here. Use Azure Key Vault." on the key editor. |
| Q9 | Time | A | Local time; exact UTC on hover and focus. |
| Q10 | Save note | A | Optional note on every save. |
| Q11 | Registry in the UI | A | View only (lists, sync status, change log). Manual fallback stays in the API and Postman. |
| Q12 | "Provision identities" | A | A link to the Keycloak admin console. The UI creates no users or roles. |
| Design | Visual direction | A | Scope ladder with a side edit panel; a simpler two-line view for editors ("Your value" / "Inherited from ..."). |

Also decided with the answers: the Vite dev server runs on port 4200; the owner adds the post-logout redirect URI on 2026-12-05.

## Decision and rationale

Accepted: 1A, 2A, sign-in and token handling as in 3, isolation as in 4, openapi-typescript and MSW as in 5, runtime config as in 6,
headers as in 7, tests as in 8 (extended for both color modes), toolchain as in 9, color mode as in 10 C. These keep the API unchanged
except for small additive contract fields and two response headers, avoid CORS entirely, and let the UI be built and tested against
fixtures before the local stack is used.

### Color mode (Q3 B, option 10 C)
- Setting "System / Light / Dark" in the user menu; default System. Stored in `localStorage` under `configuration-admin-ui.colorMode`
  (`system` | `light` | `dark`). This is the only value the UI writes to browser storage. It is a display preference, not protected data:
  it is per browser, not per user, and is kept on sign-out. Tokens and API data still never go to storage (section 3 and 4).
- Applied before the first paint by a small same-origin script `/color-mode.js` loaded in `<head>` (CSP `script-src 'self'` allows it; no
  inline script). It sets `class="dark"` on `<html>` when the mode is dark, or System and `prefers-color-scheme: dark` matches, and sets
  `color-scheme` so native controls and scrollbars follow. In System mode a `matchMedia` listener follows later system changes live.
  Unknown or unreadable stored values (storage blocked) fall back to System.
- Tailwind 3 `darkMode: 'class'`. All colors are semantic CSS variables (surface, text, muted text, border, focus ring, the four scope
  tokens, danger/warning/success, the three environment band colors) defined once for light and once for dark. Components use only the
  semantic tokens, never raw palette colors, so each component is checked once per mode.
- Contrast in both modes: text 4.5:1, large text and UI parts (borders of inputs, focus ring, scope glyphs) 3:1, environment band text
  4.5:1 on its band color. `forced-colors: active` (Windows contrast themes) uses system colors; the focus ring and band border stay visible.
- The Keycloak sign-in page keeps Keycloak's own theme (outside this UI).

### Environment band (Q4 A, api-gaps G8)
- No API change. `config.json` (per environment ConfigMap) carries `environmentName` and `environmentKind` (`development` | `test` |
  `production`). The band shows the name from `/v1/admin/me`; if it differs from `environmentName`, the UI shows a warning and uses the
  production style. An unknown kind also uses the production style. Colors: production red, test amber, development gray, in both modes.

### API additions (additive only; specified in openapi/v1.yaml)
No existing field, status code, rule or route changes. No new route (the contract test requires routes to equal the implementation).
1. `GET /v1/admin/me`: `pairs` = the caller's own editable pairs `[{tenantId, applicationId}]` (exactly the pairs authorization uses);
   `null` for administrators (every combination, as `capabilities.editAnyScope` says); `[]` for shared editors without pairs. Reason: the
   context switcher must offer only real pairs (G1). A flag-only design was rejected because the UI would still guess pairs.
2. `GET /v1/admin/history` operations and rollback preview items gain `name` and `type` of the key (G2). Only visible operations are
   returned, so only names the caller can already see are added. `type` is the key's current type.
3. `creatableScopes` on every `/v1/admin/settings` item for every context (G5). Candidates: both ids: pair, tenant, application, global;
   tenant only: tenant, global; application only: application, global; neither: global plus the caller's own shared-grant scopes on the
   key. Kept only where `CanEdit` is true, every tenant and application of the scope is active (a change set there would otherwise be
   refused with 400 `unknown_scope`) and no value exists. Because a non-administrator may edit only where it may see, the "no value
   exists" check reveals nothing hidden.
4. `GET /v1/admin/history?tenantId=&applicationId=` (owner answer 4): value operations whose scope applies to the tenant (tenant id equal
   or absent) and/or the application (application id equal or absent), the same rule as `/settings`; both together give the pair's ladder.
   Evaluated inside the visibility predicate, so hidden operations never make a change set match and paging stays correct. A filter, not
   a lookup: no 404.
5. `GET /v1/admin/settings?definitionId=` (repeatable, at most 100): reload single keys after a save or a 409 (G3). Hidden or unknown ids
   are simply absent.
6. `fallback` on `/v1/admin/settings` items (owner answer Q6 A): `{value, sourceScope}` = the value the pair would use without its
   pair-scope value (best of tenant, application, global), or `null` when none exists. Disclosure rule = the rule for `effective` (Q5 A):
   present only when both ids are given and the caller may see the pair's effective value (administrators; pair editors for their own
   pairs). Omitted otherwise, so shared editors and foreign pairs never receive it. Rationale: a pair editor already sees the effective
   value and its source; right after removing the pair value they would see exactly this value as `effective`. It adds timing, not new
   data. Rejected: a "source label only" form (owner chose to show the value) and a separate lookup route (a new route and more cost).
   Shared-scope removals (tenant-wide, application-wide, global) affect many pairs; the UI states that in words and shows no value.
7. "Roles already used" for shared grants (owner answer 3): no new endpoint. `GET /v1/admin/shared-grants` without a filter already
   returns every grant with its role; the UI takes the distinct (type, clientId, name) values. Grants are few (one per key and scope).
8. `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on every `/v1/admin/*` response, errors included (one middleware or
   group filter registered before authentication, so 401 and 403 carry them too).

Failure behavior: all additions are read-only. If `pairs` or `fallback` were missing (an older API), the UI degrades to the documented
workarounds (api-gaps G1, G6) instead of failing. Rollout: the API change ships before or with the first UI build; no database migration
is needed (all data exists: key names and types in `config.key_definition`, values in `config.scoped_value`). Recovery: reverting the API
change removes only optional fields.

## Consequences

- The repository gains `web/admin-ui/` (Node toolchain), a UI CI job and later a second container image and Kubernetes objects
  (Deployment, Service, ConfigMap, Ingress path `/`, NetworkPolicy). Deployment work waits until API, client and UI are finished.
- Keycloak needs per-environment redirect URI, web origin and post-logout URI for `configuration-admin-ui` (owner action; dev
  post-logout URI on 2026-12-05).
- Pair editors cannot use the UI in test and production until organization-derived authorization is turned on there (AC6, ADR-0002).
- The contract gains the additive fields above, which the API integration tests and the Postman collection must cover.
- Two color modes double the contrast and visual checks; this is covered by running the accessibility checks in both modes (8).
- One browser storage key exists for the color mode only.

## Open questions

None for the owner. Remaining engineering choices (exact color values, nginx details) are made during implementation within the rules above.
