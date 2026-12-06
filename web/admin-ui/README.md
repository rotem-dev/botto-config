# Configuration admin UI

English-only web UI for the Configuration API. Design: `docs/admin-ui/`; decision: `docs/decisions/ADR-0005-admin-ui-architecture.md`.
Open items: [known issues](../../docs/admin-ui/known-issues.md).

## Start everything with Docker (one command)

You need Docker Desktop only (no Node). Run in the repository root:

```
docker compose -f docker-compose.dev.yml up -d --build
```

Then open http://localhost:4200. This starts the database, the migration, the API (http://localhost:8080) and the admin UI. The API
and the UI get the same Keycloak issuer from one setting, `DEV_KEYCLOAK_AUTHORITY`. For the dev realm `configuration-dev`, set it
in the git-ignored `.env` (`https://keycloak.example.com/auth/realms/configuration-dev`). Without it both use a Keycloak on
this machine (`http://host.docker.internal:8081/realms/configuration-dev`), which this stack does not start.
Through http://localhost:4200 only `/v1/admin/` reaches the API; other `/v1` paths are 404 (use http://localhost:8080 for them).
The client `configuration-admin-ui` needs the redirect URI and web origin `http://localhost:4200` and, for sign-out, the
post-logout redirect URI `http://localhost:4200/*`.

Or use the script, which does the same and prints whether organization claims are on:

```
.\scripts\start-admin-ui.ps1
```

**Organization claims (dev only).** The editor users get their rights from their Keycloak organization only when this switch is
on. It is **off** by default. To try the editors:

```
.\scripts\start-admin-ui.ps1 -OrganizationClaims
```

Run `.\scripts\start-admin-ui.ps1` (without the switch) to turn it off again. Without the script, in PowerShell:
`$env:DEV_ORG_CLAIMS_ENABLED='true'; docker compose -f docker-compose.dev.yml up -d; $env:DEV_ORG_CLAIMS_ENABLED='false'`,
and `docker compose -f docker-compose.dev.yml up -d` to turn it off. Never turn it on outside dev (ADR-0002).

**Stop:** `.\scripts\start-admin-ui.ps1 -Stop` or `docker compose -f docker-compose.dev.yml stop`. The database content is kept.
(`down -v` also deletes the database.)

**Port 4200 is shared.** The `admin-ui` container and the Vite dev server (`npm run dev`, `dev:mock`, `e2e:mock`, `e2e:local`) both
use it; run only one at a time. Free it with `docker compose -f docker-compose.dev.yml stop admin-ui`. On Windows both can seem
to start (one on IPv4, one on IPv6), and the browser then shows either one: stop the one you do not want.

The container serves the production build: after a code change, run the `up -d --build` command again. How it is served
(nginx, headers, settings): `deploy/README.md`, "Admin UI image".

## Develop with Node

Node 24 LTS (`.nvmrc`).

| Command | What it does |
|---|---|
| `npm ci` | Install the pinned versions. |
| `npm run dev:mock` | http://localhost:4200 with mock data, no Keycloak, no API. Choose the user with `?persona=administrator`, `pair-editor`, `shared-editor` or `mixed-editor` (a pair editor who also holds a shared grant in another tenant). Data resets on reload. |
| `npm run dev` | http://localhost:4200 with real sign-in; `/v1` is proxied to http://localhost:8080. Creates `public/config.json` from the example when missing. |

The port is fixed (4200) because the Keycloak client allows that redirect URI. Sign-out also needs the post-logout redirect URI
`http://localhost:4200/*` on the client `configuration-admin-ui`.

`public/config.json` (git-ignored) holds `environmentName` (must equal the name the API reports), `environmentKind`
(`development` or `dev`, `test`, `production`; anything else is shown as production), `keycloakUrl`, `realm` and `clientId`.
It holds no secrets: the UI client is public. The build leaves this file out; each environment supplies its own.

## Checks

| Command | What it checks |
|---|---|
| `npm run lint` | Oxlint, warnings fail. |
| `npm run typecheck` | `tsc --noEmit`, strict. |
| `npm test` | Vitest: components and flows against MSW, axe in light and dark mode, token contrast, and a production build that must contain no mock code. |
| `npm run build` | Type check and production build into `dist/`. |
| `npm run check:api` | `src/api/schema.d.ts` matches `openapi/v1.yaml` (`npm run gen:api` writes it). |
| `npm run check:examples` | Every `openapi/examples/*.json` matches its schema. |
| `npm run e2e:mock` | Playwright in a real browser on mock data, light and dark, with axe including color contrast and 320 px checks. Each screen is opened once before the tests start (`e2e/warmup.ts`), so that the development server has compiled it. Uses the installed Edge; set `PW_CHANNEL=chrome`, or `chromium` after `npx playwright install chromium`. |
| `npm run e2e:prod` | Builds, serves `dist/` with the security headers of `nginx/headers.conf.template` on port 4201, and tests the production build in three real browser engines (Chromium, Firefox, WebKit; once before the first run: `npx playwright install firefox webkit`; one engine only: `npm run e2e:prod -- --project=firefox`): `csp.spec.ts` walks the signed-in UI while watching for Content-Security-Policy violations and checks that closing the setting panel puts the focus back on the same "Open" button; `focus.spec.ts` checks where the focus and the wording end up after a failed "Save all", a failed read and its "Try again", a lost connection and a conflict that cannot be read; `actions.spec.ts` is a table of user actions (writes, undo, sign-out, dialogs, next pages) with success and failures, checking that the focus is never on the page body, that each result is announced once and that an open dialog keeps the focus; it also covers leaving the panel during a save. `writing.spec.ts` checks what is locked while a write of the panel runs, that its failure is always shown, and that a way out chosen meanwhile outlives the search and the scope filter, also when the save is answered just as the typed search applies, and with the browser's Back and Forward; that such a way out does not take the focus from what the user has moved to; and that "Close" right after typing in the search keeps the focus on the row's button while the list is read. `resize.spec.ts` resizes the window across the layout widths while the panel is open, idle, during a write and under a confirm dialog. `sheet.spec.ts` checks the panel as a modal sheet: its overlay is painted above the sticky parts of the page, a toast above it can be closed with the mouse or by touch (a pen behaves like a mouse) without moving the focus or the caret, and Tab that goes round scrolls the focused control into view. `toast.spec.ts` follows "View in history" after an undo: the question about typed input owns the focus, and the link does nothing while a confirmation or an undo is open; when the panel closes while the focus is on the toast ("View in history", or the browser's Back), the focus ends on the history page or on the row's button, also after the toast has gone. `menu.spec.ts` walks every entry of the menu below 1024 px, and Back and Forward. Keycloak and `/v1` are answered inside the browser with made-up tokens and `openapi/examples`: no sign-in and no API. Takes about 15 minutes. |
| `npm run e2e:local` | Playwright against the local API with real Keycloak sign-in (docs/02 checks 1 to 4). First run on 2026-12-06 at `d1fcedc`: 8 of 8 passed. See "Tests with real sign-in". |

### Waiting in `e2e-prod`

Tests wait for something on the page: an element, the address, `nextFrames` (two renderings, after which effects and zero
timers have run and the browser has taken the focus from what is gone) or `trackRequests` (no request is open). A fixed wait
is only used where something must **not** happen and the page gives no signal. Those settle windows are named in
`SETTLE_WINDOWS` in `e2e-prod/watching.ts`:

| Name | Length | Why |
|---|---|---|
| `secondAnnouncementMs` | 400 ms | After a message was heard, a second copy of it gets this long to appear. Longer than the delay of the announcer (100 ms). |
| `lateSearchMs` | 800 ms | After a held save was answered, a late search (it applies 300 ms after the last key) or a late navigation gets this long to undo what the end of the save did. |

The waits between the last key and the answer of a held save (`ANSWER_AFTER_LAST_KEY_MS` in `writing.spec.ts`) are not settle windows:
they are the timings under test. The exact order of a write that ends and a navigation that is not rendered yet is set by hand in
`src/features/settings/heldLeave.test.tsx`.

### Differences between the engines (tests only)

These are properties of Playwright's builds or of the engine, not of the UI. The tests allow for them and say so where they do:

- WebKit: the driver fails when the made-up sign-in returns to a page with `Cross-Origin-Opener-Policy`, so `support.ts` leaves
  that one header out of the pages there. `csp.spec.ts` still checks in all three engines that the server sends it (it asks for
  the page directly); what a page does with it is exercised in Chromium and Firefox only, so check a sign-in in real Safari by hand.
- WebKit on Windows with display scaling: pages are laid out smaller than asked and a touch lands in the wrong place.
  `support.ts` makes up for both.
- WebKit does not give a radio button the focus on a click.
- Firefox: there is no clipboard permission to grant; box sizes can have fractions of a pixel; `evaluateAll` on some role
  locators ends in "Page crashed", so those readings are made one by one.
- Firefox and WebKit get longer time limits: they start pages more slowly.

Playwright's WebKit is not Safari. Check Safari by hand before relying on it.

## Tests with real sign-in (`e2e:local`)

Status: first run on 2026-12-06 at `d1fcedc` against the dev realm, 8 of 8 passed. Results of the hand checks are in
`docs/admin-ui/known-issues.md`, "Real sign-in checks".
Everything here is for the dev realm and this machine only.

### Before the first run

1. **Keycloak realm `configuration-dev`** (the realm of local development; `config.example.json`, `run-local-checks.ps1` and
   `DEV_KEYCLOAK_AUTHORITY` use it): set up as in `docs/keycloak/README.md`, with Organizations, the users `admin-user`,
   `editor-acme`, `editor-both` and `shared-user`, and their roles and memberships. The steps there are written for the test realm
   `configuration-test`: for local development use the name `configuration-dev` instead (see "Realm names" there).
2. **Keycloak client `configuration-admin-ui`:**

   | Setting | Value |
   |---|---|
   | Client authentication | Off (public client; it has no secret) |
   | Standard flow | On |
   | PKCE method | `S256` |
   | Valid redirect URIs | `http://localhost:4200/*` |
   | Valid post logout redirect URIs | `http://localhost:4200/*` |
   | Web origins | `http://localhost:4200` |
   | Client scopes | `configuration-api` as Default, `organization` as Optional |
   | Access token lifespan | 5 minutes |

3. **This machine:** Docker Desktop, Node 24 and Microsoft Edge (or set `PW_CHANNEL`). `DEV_KEYCLOAK_AUTHORITY` in the git-ignored
   `.env` points at the dev realm, and so does `web/admin-ui/public/config.json` (copied from `config.example.json` when missing).
4. **Passwords and secrets:** the environment variables `VERIFY_ADMIN_PASSWORD`, `VERIFY_EDITOR_ACME_PASSWORD`,
   `VERIFY_EDITOR_BOTH_PASSWORD` and `VERIFY_SHARED_PASSWORD`. `run-local-checks.ps1` (step 2 below) also needs
   `VERIFY_SERVICE_ACCOUNT_SECRET` (the secret of the client `billing-acme`): without it one of its checks fails, and it does not
   end with "Failures: 0". The git-ignored `.env.secrets.ps1` in the repository root sets them.
5. **Registry:** the local API knows the tenants `acme` and `beta` and the application `billing`. The sync that fills this also
   needs `REGISTRY_SYNC_SECRET` (in the same file). It is kept in the database, so it is only needed once and again after
   `down -v` or a change in Keycloak.

### Run (PowerShell, from the repository root)

```powershell
# 1. Load the variables into this window (prints nothing).
. .\.env.secrets.ps1

# 2. Once: install, and fill the registry from Keycloak. This also runs other API checks; it should end with "Failures: 0".
npm --prefix web/admin-ui ci
.\scripts\run-local-checks.ps1 -SkipNewman

# 3. Start the stack with organization claims ON (dev only), then free port 4200 for the test server.
.\scripts\start-admin-ui.ps1 -OrganizationClaims
docker compose -f docker-compose.dev.yml stop admin-ui

# 4. Run the real sign-in tests.
npm --prefix web/admin-ui run e2e:local

# 5. Always, also after a failure: organization claims OFF again, and the admin UI back on port 4200.
.\scripts\start-admin-ui.ps1
```

Step 5 is done when the script prints `Organization claims: OFF (default)`. Then close the window, so that the passwords leave with it.
Without organization claims the editors have no access, so the editor tests fail.

`npm run e2e:local` starts its own development server (`npm run dev`) on port 4200 and stops it at the end. When a variable is
missing it says which one, runs nothing and ends with success, so read the output: `SKIPPED` is not a pass.
The passwords are read from the environment only; they are not written to files, logs or test titles. Traces, videos and screenshots are off.
If you switch one on to investigate, the output goes to `e2e-local-artifacts/` (git-ignored): it can hold sensitive data, so delete it afterwards.
The tests create keys named `E2E.<run>.*` and one shared grant, and retire the keys in the last test. A run that stops early leaves
those keys; retire them under "Key definitions". The grant stays (it has no effect on a retired key).

### What the automated run covers

| Test (title starts with) | Real users | Covers |
|---|---|---|
| check 1 | `admin-user` | docs/02 check 1: all scopes, a second tenant, shared access, registry |
| check 2 | `editor-acme`, then `shared-user` in the same browser, then `editor-both` | docs/02 check 2. A real sign-out: "Sign out" must lead to an empty Keycloak sign-in form. Part of acceptance check 10: after the change of user, no tenant switcher, no pair scope and "Pending (0)" |
| check 3 (three tests) | `admin-user` (twice at once for the conflict) | docs/02 check 3: types, server validation, a concurrent change, grouped save and undo |
| check 4 (two tests) | `editor-acme` | docs/02 check 4: a partly visible change, keyboard, focus, labels, errors |

### Checks by hand

The automated run does **not** cover acceptance checks 44 and 45, and only parts of 10 and 46 (`docs/admin-ui/acceptance-checks.md`).
Do these after step 5, in the container's UI at http://localhost:4200, as `admin-user` (no organization claims needed). The second
user in checks 10 and 45 is `shared-user`.

To make a pending change: open a key, enter a value, "Add to pending changes". Do not save it.

- **Check 10 (change of user):** make a pending change, choose "Sign out" in the user menu and confirm "Sign out and discard".
  Sign in as `shared-user` in the same tab. At no moment may data of `admin-user` show; the header says "Pending (0)".
- **Check 44 (30 minutes without interruption):** sign in, then work for at least 30 minutes, doing something that loads data every
  few minutes (change page, search). No sign-in page and no "Your session ended" may appear. The realm's SSO Session Idle time must
  be longer than your longest pause.
- **Check 45 (ended session):** make a pending change. In the Keycloak admin console open the user, Sessions, and sign the session
  out. Wait until the access token has run out (up to 5 minutes), then load something (change page). "Your session ended" must
  appear and say that the pending change is kept. "Sign in again" as the same user: it is back. Repeat, but sign in as
  `shared-user`: it is gone. (Another user can only be entered once the Keycloak session of the first one has ended, as here.)
- **Check 46 (sign out):** make a pending change, sign out and confirm. A sign-in form must appear (not an automatic sign-in).
  Sign in as `admin-user` again: "Pending (0)", and nothing typed before is there.

#### Real Firefox and real Safari

The automated tests use Playwright's builds of these engines, not the browsers themselves. Once, by hand, open
http://localhost:4200 in each, sign in and open a setting.

- **Firefox:** with the setting panel open, open the developer tools, tab "Accessibility" (the accessibility inspector), and check
  the panel: it is a dialog named after the key, every control in it has a name, and "Check for issues: All issues" reports
  nothing in it. This is by hand because Playwright's Firefox crashes when axe runs inside the panel.
- **Safari:** sign in once, from the start page to the settings list. This confirms that `Cross-Origin-Opener-Policy: same-origin`
  does not disturb the sign-in. Safari needs a Mac that runs the stack (the Keycloak client allows `http://localhost:4200` only).

## Layout

`src/app` shell and services, `src/auth` Keycloak and session, `src/api` client and generated types, `src/theme` and
`src/styles` color mode and tokens, `src/features` (`settings`, `saves`, `history`, `keys`, `grants`, `registry`),
`src/components/ui` primitives, `src/mocks` the mock service (mock mode and tests only), `src/test` test support,
`e2e` browser checks on mock data, `e2e-prod` browser tests of the production build (policy, focus, announcements, every user action), `e2e-local` browser tests with real sign-in.

## Rules the code keeps

- Tokens stay in memory. The UI writes only the color mode to `localStorage`. To `sessionStorage` go the wanted route, in mock mode
  the persona, and the pending changes (including their values) so that they survive a new sign-in or a reload. Pending changes are
  restored only for the same user and environment, and removed on sign-out or when either differs (ADR-0005 section 3). Input typed
  in an editor but not added to pending changes is not stored. keycloak-js itself keeps its short-lived sign-in state (not tokens) in
  `localStorage` during the redirect.
- No inline scripts, no `eval` and no `<style>` elements of our own: the served UI has a strict Content-Security-Policy. Import `z`
  from `src/config/zod.ts` (Oxlint checks it), which stops zod from trying `new Function`. Radix scroll locking goes through
  `src/lib/styleSingleton.ts` (a Vite alias for `react-style-singleton`, constructed style sheets). Sonner's one fixed style
  element is allowed by a hash that the image build computes (`scripts/csp-style-hashes.mjs`). After upgrading Radix, Sonner
  or zod, run `npm run e2e:prod` and check the browser console of the served UI for policy violations.
- Every query key starts with `[environment, subject]`; the cache is cleared when the session ends.
- An undo always shows a preview first and commits with the previewed versions.
- The settings screen changes its query parameters with `useChangeSearch` (`src/app/liveLocation.ts`), from the address as it is
  at that moment: the router's updates are transitions, so a rendering can be older than the address. For the same reason the
  setting panel keeps a held way out itself and takes it as a new navigation; it never calls `blocker.proceed()`.
- The button of a running request takes `pending`, not `disabled`: a disabled button drops the focus to the page. Dialogs give
  the focus back through `returnToOpener` (`src/lib/focus.ts`). A result that nothing on screen announces uses `announce`
  (`src/lib/announce.ts`). A new action gets a row in `e2e-prod/actions.spec.ts`.
- The setting panel keeps one element tree at every width (`src/components/ui/PanelFrame.tsx`, put together from the parts of the Radix
  dialog, because `Dialog.Content` mounts its content again when `modal` changes). Do not render the panel's content in a different
  element or portal per layout. The Radix parts are pinned to the versions that `@radix-ui/react-dialog` uses; upgrade them together.
- Colors come only from the tokens in `src/styles/tokens.css`.
- The environment band stays in view; from 1024 px the header does too. `src/app/useStickyTop.ts` keeps their height in the CSS variable
  `--sticky-top`, which keeps scrolled-to and focused elements clear of them.
- Only real values use the value font and may break anywhere (`src/components/ui/ValueText.tsx`).
- `/v1/admin/me` does not say whether an editor holds shared grants. The "Values shared with you" choice appears when the list read
  without a tenant and application contains a value at a scope that is not one of the editor's pairs (or the tenant and application
  lists show other entries).
- The mock service follows the API rule for inactive tenants and applications: their values offer no actions and no creatable scopes.

## Not built

The "Group by name" toggle (not in v1), the per-rung buttons of wireframe W2, and manual registry changes (the registry screens are for viewing only). The API takes no note with an
undo, so the undo dialog has no note field.
