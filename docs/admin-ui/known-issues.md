# Admin UI: known issues

Open items at the wrap-up of the admin UI. None of them was judged blocking.

- **Severity:** *minor* (a user can notice it), *nit* (small), *test-only* (the tests, not the product), *limit* (how it is built,
  or a check that was not done).
- **Older:** was it already so before the last round of changes (`51434a1` and later)? *Yes*, *no* (it came with that round),
  *not compared* (older builds were not checked), or *-* (the question does not apply).

## Focus and keyboard

| What happens | When | How rare | Severity | Older |
|---|---|---|---|---|
| The focus moves from the page title to the row's "Open" button, although it was put on the title on purpose. The title counts as "lost" focus. | A way out held during a write closes the panel while the focus is on the title, after "Try again" of a failed list read, or after the row with the focus left the list. | Rare | nit | Yes |
| The focus drops to the page body. | The focus is on "Load more" at the moment a changed search applies and the button goes away. | Needs a very quick move | minor | Yes |
| Toasts above a modal dialog or sheet can be used with mouse or touch only; keyboard users cannot reach them there. This includes the setting panel below 1280 px: there, keyboard users cannot use "View in history" while the sheet is open. That they are announced under a modal was not checked with a real screen reader. | A toast shows while a dialog or the narrow-screen sheet is open. | Whenever both are open | limit | Yes |
| The toast is gone although nothing was left. The entry is still on History. | "View in history" leads to "Discard your changes?" and the user chooses "Keep editing". | Only with unsaved input | nit | Yes |
| At 320 px a visible toast covers the bottom of the sheet until it goes. | A toast shows while the sheet is open on a very narrow screen. | Every such toast | nit | Yes |
| An empty last page announces nothing. | "Load more" returns no more entries. | Rare | nit | Yes |
| The focus leaves a toast the user moved to on purpose (Alt+T) and goes to the row's "Open" button, not back to where the user was before. This is intended: it is never the page body. | The panel closes while the focus is in a toast. | Rare | nit | No |
| No test covers a way out held during a write that closes the panel while the focus is on a toast. By reading the code the result is right. | - | - | test-only | No |

## Reading, writing and navigation

| What happens | When | How rare | Severity | Older |
|---|---|---|---|---|
| The table is not marked `aria-busy` while the earlier rows still show. The only visible sign is the small grey "Loading settings" text; the rows are not dimmed. | A changed search is being read. | Every changed search, for a short moment | minor | No |
| Only the setting panel shows a "paused, check your connection" read state. Other lists show "Loading" under the offline banner until the connection is back. | A list is read while offline. | Offline only | minor | Yes |
| WebKit only: the address stays at `/history` while the panel stays. After a failed save the mismatch remains. | Two Back presses within about 16 ms during a save. | Machine speed only | nit | Not compared |
| Sign-out does not wait for a running save; it signs out at once. | "Sign out" while a save runs. | Rare | limit | Yes |
| The role type can still be changed while "Add access" runs. This does no harm. | Shared access form, during the request. | Rare | nit | Yes |

## Tests and documents

| What happens | When | How rare | Severity | Older |
|---|---|---|---|---|
| The rows kept during a search have no unit test (one e2e test only). The selection and filter cases, the empty message and "Load more" are not unit tested. | A change to the list code. | - | test-only | No |
| The logic that holds the browser's Back and Forward cannot be unit tested with the memory router (e2e only). | A change to that logic. | - | limit | Yes |
| The docs do not say that Forward plus a filter change is taken as a new history entry, or that Back and Forward to entries the app did not create are not held. | Reading the docs. | - | nit | Yes |
| Two WebKit time-outs: `sheet.spec.ts:141` (toast hover at 800x900) and `toast.spec.ts:100`. | `npm run e2e:prod` | Seen once | test-only | Not compared |
| One `ERR_ABORTED` during the warm-up. | `npm run e2e:mock` | Seen once | test-only | Not compared |
| A synthetic swipe in the QA script `modal.cjs` is a limit of the test tool, not a finding about the UI. | QA's own scripts. | - | test-only | Not compared |
| Playwright's Firefox crashes when axe or `evaluateAll` on role locators inspects the open panel. The cause is unknown. Check the panel by hand in real Firefox (`web/admin-ui/README.md`, "Checks by hand"). | Automated checks in Firefox. | Repeatable | test-only | Yes |
| Playwright's WebKit needs the `Cross-Origin-Opener-Policy` header removed for the made-up sign-in. Check a sign-in in real Safari by hand. | `npm run e2e:prod`, WebKit. | Always | test-only | Yes |

## Build and API

| What happens | When | How rare | Severity | Older |
|---|---|---|---|---|
| The setting panel's frame (`PanelFrame`) is our own composition of five of the parts that the Radix dialog is made of, with exact pins. Upgrade them together with `@radix-ui/react-dialog`. | Upgrading packages. | - | limit | Yes |
| `/v1/admin/me` does not say whether an editor holds shared grants; the UI works it out from the lists. A flag could be added to the API (optional). | Editors with pairs of their own. | - | limit | Yes |

## Not checked yet

All are *limit*:

- A real screen reader, a real touch device, and real Safari and Firefox.
- Acceptance check 44 in full (30 minutes of use without a new sign-in). Only a shortened 13-minute run was made; see
  "Real sign-in checks".
- A designer's review of the wording and focus changes made after the design review, for example "Loaded.", "{n} more loaded.",
  "Pending changes discarded.", "Their version is shown." and "Still saving" / "Still removing".

## For the end of the project (no action now)

- CI does not build or test `web/admin-ui`.
- `postgres:16` in `docker-compose.dev.yml` is not pinned by digest.

## Verification status

Independent QA and an independent code review (in separate sessions) checked each of these candidates:
`1caa1e9`, `677ee35`, `203cd44`, `1d49564`, `8aa3d01`, `214b4de`, `16129d6`, `f0ed9c6`, `da637c7`, `a480523`, `3d394d4`,
`82f3e69`, `d6f594a`. Most rounds found something, and it was fixed in the next candidate. The last full round, on `d6f594a`,
found one focus regression (focus fell to the page body after "View in history"). That is what `afbd20a` fixes.

Wrap-up commits:

- `afbd20a` (the focus fix) and `d1fcedc` (this page): narrow QA recheck and narrow code review done on `d1fcedc`. Both found
  nothing blocking. All required checks passed.
- The commit that updates this section and the real sign-in status (documents and test titles only): not independently rechecked.
  Lint and typecheck were run on it.

## Real sign-in checks

Run on 2026-12-06 at `d1fcedc` against the dev realm `configuration-dev`, with the local stack. Organization claims were ON only for
`e2e:local` and OFF again afterwards. No Keycloak setting had to change.

| Check | Result |
|---|---|
| `run-local-checks.ps1 -SkipNewman` | Failures: 0 |
| `npm run e2e:local` (docs/02 checks 1 to 4) | 8 of 8 passed, none skipped |
| Each test user: `admin-user`, `editor-acme`, `editor-both`, `shared-user` | Passed. The editors' own views were checked with claims ON by `e2e:local`; with claims OFF they correctly get "No access". |
| Acceptance check 10 (user change in the same tab) | Passed |
| Acceptance check 45 (session ended, same user and other user) | Passed. The session was ended through Keycloak's own sign-out page, not the admin console. |
| Acceptance check 46 (sign-out) | Passed |
| Acceptance check 44 (30 minutes) | **Not run in full.** A shortened 13-minute run had no new sign-in and no 401. |
| Real Firefox and real Safari by hand | **Not run** (needs a person; Safari needs a Mac) |
