# Admin UI information architecture, screen inventory and flows

- Status: Accepted (owner answers 2026-12-04, ADR-0005); wording and layout details may still be refined during implementation
- Date: 2026-12-04
- Amended after the design review: text marked [DR] is Accepted (Delivery Lead, 2026-12-04, restoring the accepted check 8a).
- Related: design-brief.md, wireframes.md, api-gaps.md (gap ids G1 to G18 are referenced below)

## 1. Information architecture

```
[Environment band: PRODUCTION]                                        (always, stays in view [DR])
[Top bar] Configuration | Selection (Settings, History) | Pending (3) | User menu
[Rail]
  Settings            all principals
  History             all principals
  --- Administration  administrators only (capabilities from /v1/admin/me)
  Key definitions     manageDefinitions
  Shared grants       manageSharedGrants
  Registry            manageRegistry
    Sync status
    Tenants
    Applications
    Service accounts
    Registry changes
```

Rules:
- Navigation items appear only when the capability is true. The API still enforces; a 403 on any route shows the "No access" state, not a crash.
- Do not branch on `principalType` for permissions. A user with both pair and shared grants is reported as `pairEditor` (AdminEndpoints `Me`). Use `capabilities`, `scopes[].actions` and `creatableScopes`.
- The context (tenant, application) lives in the URL (`/settings?tenant=<id>&app=<id>`), so links can be shared and the back button works. Unknown or foreign ids give an empty, non-revealing result for editors (API behavior); the UI shows "No settings for this selection" and offers the user's own pairs.
- Below 1024 px the rail is behind a "Menu" button. The menu closes on every navigation (also the choice of the page already shown) and the browser's Back or Forward never opens it again. After a choice in the menu the focus is on the title of the page.
- Query cache keys include environment, user subject, tenant, application, scope filter and search. Clear all protected query data on sign-out, user change or environment change (docs/02 "Integration and verification").

## 2. Screen inventory

| Id | Screen | Who | Purpose | API routes |
|---|---|---|---|---|
| S0 | Session shell: signing in, session expired dialog, signed out, no access | all | Keycloak redirect (PKCE), token refresh, sign-out, 401/403 handling | Keycloak adapter; `GET /v1/admin/me` |
| S1 | Settings workspace | all | Find keys, see effective value and source, open editor | `GET /v1/admin/me`, `GET /v1/admin/tenants`, `GET /v1/admin/applications`, `GET /v1/admin/settings` |
| S2 | Setting panel (ladder, editor, mini history) | all | Edit, override, remove, see constraints and recent history | `GET /v1/admin/settings` (refetch), `POST /v1/admin/change-sets`, `GET /v1/admin/history?definitionId=` |
| S3 | Pending changes review | all | Group edits into one save with a note | `POST /v1/admin/change-sets` |
| S4 | Conflict resolution (inside S2 and S3) | all | Handle 409 `stale_version` | `GET /v1/admin/settings` (refetch), `POST /v1/admin/change-sets` |
| S5 | History | all | Browse permitted change sets, filter, start rollback | `GET /v1/admin/history`, `GET /v1/admin/settings` (names, G2), `GET /v1/admin/tenants` and `/applications` (labels) |
| S6 | Rollback preview and confirm (dialog) | all with eligible items | Preview, confirm, commit single or group rollback | `POST /v1/admin/rollbacks` (preview, then commit) |
| S7 | Key definitions list and editor | administrators | Create, edit type and validation, user-editable marker, retire | `GET/POST /v1/admin/key-definitions`, `GET/PUT /v1/admin/key-definitions/{id}`, `POST /v1/admin/key-definitions/{id}:retire` |
| S8 | Shared grants | administrators | List, create and remove grants of a key at a shared scope to a Keycloak role | `GET/POST /v1/admin/shared-grants`, `DELETE /v1/admin/shared-grants/{id}`, `GET /v1/admin/key-definitions`, tenants, applications |
| S9 | Registry: sync status, tenants, applications, service accounts, registry changes | administrators | See Keycloak-managed tenants and applications; manual fallback actions if the owner wants them (owner question Q11) | `GET /v1/admin/registry/sync-status`, `GET /v1/admin/registry/{tenants,applications,service-accounts}` (+ `{id}`, PUT, `:deactivate`, `:activate`, POST if manual actions are in scope), `GET /v1/admin/registry/changes` |
| S10 | Error and empty pages | all | 404, 503 with retry, offline, no keys yet | any |

## 3. Screen details

### S1 Settings workspace
- [DR] Selection (shown on Settings and History only). Administrators: two selects, Tenant (from `/tenants`) and Application (from `/applications`), each with an "All" option; any combination. Editors: one "Selection" select with their own pairs (`/v1/admin/me` `pairs`, G1 resolved), shown as "Acme / Billing", plus "Values shared with you" (the view without a tenant and application) when they hold shared grants; they start in their first pair. An editor with one pair and no shared grants sees the pair as plain text. Shared editors have no switcher.
- Table columns: Key (monospace, row header), Type, Effective value (truncated, full value in panel), Source (scope label), Scope ladder (four cells, administrators; editors see "Own value" or "Inherited"), Actions (Open). [DR] In the wide layout the open row is marked. Below 1024 px (this includes 200% zoom on common screens) there is no Actions column: the key name is the button that opens the panel ("Open {key}"), and the key column stays in place when the table scrolls sideways. Key names break only after "." or ":".
- Search: by key name, server-side (`search`), debounced 300 ms, minimum 1 character; Escape clears. While a changed search is read, the rows found before stay and the status line reads "Loading settings", so a focused button of a row stays where it is (for example after "Close" right after typing). If the new result leaves that row out, the focus moves to the title of the page. A change of the selection or the scope filter shows the loading rows.
- [DR] Scope filter (administrators only): All, Pair, Tenant-wide, Application-wide, Global (`scope`). As in the API contract, it limits which values are shown, not which keys are listed; a line under the filter says so. With a pair selected the ladder shows only the cell of that scope; otherwise the column counts the values at that scope ("Values set: Global"). The filter never empties the list, so it has no empty state of its own. The panel always shows every scope.
- Paging: cursor, "Load more" button (not infinite scroll, so keyboard and screen-reader users keep their place). When a next page fails (here and in History, Key definitions and Registry changes), "Try again" in the notice asks for that page again, exactly as the button does: the entries stay, the focus is on the button, and success or failure is announced in the same way. Administrators see "Showing 50 of 312" (`total`); editors see "Showing 50" without a total (by design, no total for non-admins).
- [DR] Group by name prefix: not in v1.
- Administrator with no pair selected: the effective column is empty ("Choose a tenant and application to see the effective value") and the panel lists all scoped values of the key across tenants.
- States: loading skeleton rows (5), empty context ("Choose a tenant and an application"), no results for search ("No keys match 'mail'. Search looks at key names only."), editor with nothing editable ("You have no settings to edit here. Ask a platform administrator for access."), error with Retry.

### S2 Setting panel
- Header: key name, type, user-editable marker (administrators), close.
- Opening a key always reads it again before the editor appears, so the box and the version it saves against are current. While the panel stays open, a later read in the background never moves what the editor started from (also across a switch of "Change at"): a newer version meets the user as a conflict.
- Constraints block: required, nullable, min/max, length, allowed choices, JSON Schema summary (link "Show schema" for administrators; editors see the schema too because it is part of `validation` and explains errors).
- Scope ladder: four rungs top to bottom (Pair, Tenant-wide, Application-wide, Global) for the current context. Each rung: value or "Not set", version, winner mark, actions from `scopes[].actions` and `creatableScopes`. Rungs the caller cannot see are not shown at all for editors (showing "hidden" would hint at existence); the effective source label still tells them where the value comes from (Q5 A).
- Edit area: "Change at" radio group listing only editable targets (existing values with `update` plus `creatableScopes`), preselected to the most specific editable scope; the type editor; a remove button for targets with `delete`. [DR] It names the scope ("Remove value at tenant-wide: Acme"); an editor on their own pair sees "Remove my value".
- Buttons: primary "Save to <scope label>" (immediate single change set), secondary "Add to pending changes", tertiary "Cancel".
- Reach line for shared scopes (administrators): "Reaches all applications of Acme (6 pairs)" computed from `/registry/service-accounts` (G15). Editors with a shared grant see "Reaches every pair that uses this application-wide value".
- Shadow warning: when the target is below the winning rung for the current pair.
- Mini history: last 5 entries for this key (`/history?definitionId=`), link to full history filtered by the key.
- Leaving while a save or removal of the panel runs ("Close", "Cancel", Escape, another key or selection, another page, the browser's Back): nothing is asked, because the result is not known yet. The panel stays and says "Still saving. You leave this setting as soon as the save has succeeded. If it fails, you stay here." (during a removal: "Still removing. You leave this setting as soon as the value is removed. If it fails, you stay here."). On success the way out that was chosen last is taken and the result is announced. Typing in the search or changing the scope filter meanwhile does not leave the setting and does not cancel the way out; both stay as chosen, also when the search applies (a moment after the typing) just as the save ends or after the setting was left: it never opens the panel again and never leads back to a screen that was left. The focus does not leave what the user has moved to meanwhile: when the panel closes this way, a control outside it (the search, the filter, a button of the list, "Load more") keeps the focus; when it shows another key this way, the panel takes the focus only if the user is still on the control that asked for that key (never a field), in the panel, or nowhere. The exception is the browser's Back: the address is then the one of the entry that Back leads to, so the scope filter chosen meanwhile is not kept (the typed search is). If input typed for another scope is still unsaved, "Discard your changes?" is asked after the success and stays until it is answered; a search or filter that applies meanwhile does not close it. Otherwise it never appears. On failure or conflict the panel stays and shows it; nothing is left by itself. A request without an answer is given up after 30 seconds; a token refresh before it and the reads that follow a write or a conflict can add to that, so the wait usually ends within about a minute.
- While a save or removal of the panel runs, nothing that its result depends on can be changed. The "Change at" radios are locked, so the editor that sent the write stays to show a failure or conflict, and the same change cannot be sent twice. The value (every kind of editor) and the note are read-only, so nothing can be typed that success would throw away. Locked controls read as unavailable but keep the focus. An undo from the recent history that ends meanwhile does not restart the editor.
- If the editor that sent a write is gone when it fails (for example the value may no longer be changed at that scope), the top of the panel says "Not saved at {scope}: {reason}" or "Not removed at {scope}: {reason}"; a focus that went with the editor moves to the title of the panel. It stays until the next write, or until the panel is closed or shows another key.
- [DR] Wide layout: the panel sits beside the list and is not modal (Tab can leave it; Escape closes it and returns focus). Narrower (below 1280 px): a modal sheet over the page that repeats the environment at its top; from 768 px it is 34rem wide at the right edge, with the dimmed page beside it, and below 768 px it fills the screen. Its overlay covers the whole page, also the environment band and the header. Tab goes round inside it, and the control that takes the focus is scrolled into view. A toast that shows above it can be used and closed with a mouse or by touch only (a pen behaves like a mouse): Tab stays in the sheet or in the dialog above it, so keyboard and screen-reader users cannot reach the toast there; they get the same message announced. Using or closing it closes neither the sheet nor a dialog above it, and the focus, the caret and a selection in a field stay where they are. Resizing the window (also by snapping, zooming or rotating) changes only the shape of the open panel: the chosen scope, typed input, open dialogs and a running save or removal with its result stay. When the panel becomes the sheet, a focus that was outside moves into it.

### S3 Pending changes review
- Opened from the header "Pending (n)". Lists operations: key, scope label, op (Create, Update, Remove), before and after, per-item Remove from group, Edit.
- Note field (optional, prompted: "Why are you making these changes?"), counter "3 of 100".
- Summary line for reach: "2 changes reach shared scopes".
- "Save all" posts one change set with an `Idempotency-Key` per attempt (reuse the same key when retrying the identical body after a network error).
- [DR] Results: on success the tray empties and focus moves to a visible line "Saved 3 changes." with a link "Back to Settings"; failure keeps every item and marks the failing ones (index from `errors[].index` or `/operations/{i}`). A conflict (409) is said once, in the conflict block of its item.
- A successful "Save all" removes only what was sent. Changes added or edited while it ran stay pending (listed below the "Saved" line), and so does a note typed since. A pending change that is edited while "Save all" runs keeps its old version, so saving it later meets a conflict; the conflict screen handles that.

### S5 History
- List newest first: time (local), actor (or "Not shown" when partially visible), kind (Edit / Rollback of ...), note, operations (key, scope, before -> after, Create/Update/Remove), eligibility.
- [DR] Filters: key (`definitionId`), scope kind (`scope`), and the tenant and application of the selection (G4). Date range and actor filters: not in v1.
- Actions per entry: "Undo this change" (group rollback, only when `rollbackEligible`), [DR] "Undo this setting" per operation (key mode), "Copy change id".
- Partially visible entry: a neutral info line "Some parts of this change are outside your access. You can undo single settings you can edit." No count.
- Retention line in the page header: "History is kept for 2 years."

### S6 Rollback dialog
- Step 1 Preview: table per item: key, scope, action (Create, Update, Remove, No change), Before the change / Now / After restore. Items where Now differs from the change's after-state are marked "Changed since".
- [DR] Step 2 Confirm: "Undo 3 settings in PRODUCTION" button naming count and environment; the environment is also shown as a chip. There is no note: the API takes none with an undo.
- [DR] "View in history" on the success message leads to the new entry. If typed input would be lost, "Discard your changes?" is asked first: it takes the focus on "Keep editing", which returns to the field that was being edited. While a confirmation or an undo is open, "View in history" does nothing and the message stays, because leaving would drop what that dialog asks; it works again once the dialog is closed, as long as the message is still shown. The setting panel as a sheet is not such a dialog: from it the link works, with the same question about typed input.
- Result: success with link to the new rollback entry; 409 -> "Values changed while you were looking. Preview again." with an automatic new preview; 422 `ineligible` -> generic message; 422 `validation_timeout` (administrators) -> "Validation took too long. Try again."

### S7 Key definitions (administrators)
- List: name, type, user-editable, retired, search, "Show retired" toggle, Load more.
- Create form: name (live format check with the regex from the contract; server checks collisions), type, element type (lists), validation fields per type, JSON Schema text area (2020-12, local `$ref` only), user-editable switch with explanation "Editors and shared grants can change this key only when this is on."
- Edit form: name read-only; If-Match from the loaded version; 422 `values_invalid` shows "This rule would make 4 stored values invalid. Change those values first." (count from the API).
- Retire: confirm dialog "Retire Billing.LegacyMode? The name stays reserved forever. Values and history are kept but the key leaves every snapshot."

### S8 Shared grants (administrators)
- List grouped by key: scope label, role reference (realm role `name` or client role `clientId / name`), Remove.
- While a removal runs its button reads "Removing..." and keeps the focus, and the other "Remove" buttons are off until the request has ended.
- While "Add access" runs, the typed fields (client id, role name) are read only and "Roles already used" is off. Afterwards client id and role name are emptied; key, scope and role type stay as they are then.
- Create form: key (search select), scope kind (tenant-wide, application-wide, global) plus tenant or application, role type, client id (client roles), role name (free text; G12). Warning when the key is not user-editable: "This grant has no effect until the key is marked user-editable."

### S9 Registry (administrators)
- Sync status card: last run start and end, success, counts, deactivated, error code with explanation, conflicts with identifiers and reason in plain words.
- Tenants, Applications, Service accounts: tables with source (Keycloak sync or Manual), active, display name, ids; filters active/inactive.
- Registry changes: paged audit (actor, time, entity, operation, before/after).
- Manual actions (create, edit, deactivate, activate) only if the owner says so (Q11); each needs If-Match and a confirm that says "This entry becomes manual. The Keycloak sync will no longer update it."

## 4. Main flows

F1 Quick pair edit (pair editor)
1. Sign in; `/me` and selectors load; context defaults to the editor's pair.
2. Search "due"; open `Billing.InvoiceDueDays` (inherited 30 from tenant-wide).
3. "Change at: This pair (Acme / Billing)" is the only option. Type 45; inline check 1 to 120 passes.
4. "Save to pair: Acme / Billing" -> `POST /change-sets` [create, expectedVersion null] -> 201 -> toast "Saved. Running applications pick it up within a few seconds." -> refetch settings and the key's history.

F2 Administrator edit at a shared scope
1. Context Acme / Billing; open `Mail.FromAddress`; ladder shows Global winner.
2. Choose "Change at: Tenant-wide (Acme)"; reach line "Reaches 6 pairs".
3. Save -> confirm dialog "Change Mail.FromAddress for all applications of Acme in PRODUCTION?" -> commit -> refetch.

F3 Grouped save
1. Edit three keys; each "Add to pending changes"; header shows "Pending (3)".
2. Open review; add note; "Save all" -> one change set.
3. On 422 at `/operations/1/value` -> "Nothing was saved. 1 change needs attention." Item 2 highlighted, others kept. Fix, Save all again.

F4 Concurrent edit
1. Save returns 409 `stale_version` at `/operations/0/expectedVersion`.
2. Keep the input; refetch the key; panel shows "Someone saved this value while you were editing. Now: 60 (version 41). Yours: 45."
3. Choices: "Keep mine and save" (re-sends with the new version after the user has seen the current value) or "Use the current value" (discard mine).

F5 Remove an override
1. [DR] Pair editor opens a key with an own value; "Remove my value" -> confirm "Remove your value?" with one sentence from the `fallback` field (owner answer Q6 A, G6 resolved): "Acme / Billing will use {fallback.value} from {fallback.sourceScope}."; when `fallback` is null: "Acme / Billing will then have no value for this key."
2. `POST /change-sets` [delete, expectedVersion] -> refetch; source label changes to "Inherited from ...".

F6 Single-key rollback
1. [DR] History -> entry -> "Undo this setting" on one operation -> preview (key mode) -> confirm -> commit.

F7 Group rollback
1. Eligible: "Undo this change" -> preview all items -> confirm -> commit.
2. Not eligible: the button is replaced by the reason text; per-operation undo stays available for visible keys the user can edit.
3. Stale at commit: 409 -> re-preview automatically, show what changed.

F8 Session expiry with pending changes
1. [DR] Keycloak refuses the token refresh (session ended). A refresh that gets no answer fails only that request, as a network error. Page "Your session ended": "Sign in again to continue." and, when there are pending changes, "Your 3 pending changes are kept on this device until you sign in or sign out."
2. [DR] After sign-in as the same user in the same environment the pending changes are restored. A different user: they are discarded without being shown. Input typed but not added to pending changes is not stored.

F9 Context switch with pending changes
1. Pending items carry their full scope, so they remain valid. On switch show "You have 3 pending changes for other selections" in the header tray; nothing is discarded silently.

F10 Create a key definition (administrators)
1. Key definitions -> New -> name, type, validation, user-editable -> Create -> 201 -> open the new key in Settings to add a first value.
2. 409 `name_taken` / 422 `name_collision` shown on the name field with the server message.

F11 Grant a shared role (administrators)
1. Shared grants -> New -> key, scope, role -> Create -> list refresh; warning if the key is not user-editable.

## 5. Token and request handling (for Frontend)

- keycloak-js with PKCE S256, `onLoad: 'login-required'`, request scope `organization` (optional client scope on `configuration-admin-ui`) so pair-editor claims are present where enabled.
- Refresh before each request when the token expires within 30 s (`updateToken(30)`); one in-flight refresh shared by all requests.
- A refresh ends the session only when Keycloak refuses it (400, 401 or 403, for example `invalid_grant`). Without an answer, or with another status, the request fails as a network error and the next request tries again.
- 401 from the API after a refresh attempt -> session expired flow (F8). 403 on a route -> "No access" state for that screen.
- Sign-out: clear query cache, drafts and tray, then `keycloak.logout()`.
- Dev port: the fixture redirect URI is `http://localhost:4200/*`; Vite defaults to 5173. Decided: the Vite dev server runs on port 4200 with strictPort (G16).
