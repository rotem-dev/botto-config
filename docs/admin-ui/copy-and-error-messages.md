# Admin UI copy, states and error messages

- Status: Accepted (owner answers 2026-12-04, ADR-0005); wording and layout details may still be refined during implementation
- Date: 2026-12-04
- Amended after the design review: text marked [DR] is Accepted (Delivery Lead, 2026-12-04, restoring the accepted check 8a).
- All strings go through i18next (English only) under namespaced keys, e.g. `settings.save.toScope`. Plain, short sentences. Say what happened and what to do next. Never name hidden keys, other tenants or values the user cannot see.

## 1. Terms used in the UI

| Concept (API) | UI word | Note |
|---|---|---|
| key definition | Key | "Key definition" only on the administrator screen |
| scoped value | Value | |
| pair scope | Pair: Acme / Billing | Always with the names |
| tenant scope | Tenant-wide: Acme | |
| application scope | Application-wide: Billing | |
| global scope | Global | |
| effective value | Used now | |
| change set | Change | "Group of changes" in the pending review |
| rollback | Undo | [DR] "Undo this change" (group), "Undo this setting" (key mode); one label everywhere |
| delete operation | Remove value | [DR] The button names the scope: "Remove value at {scope label}"; editors on their own pair: "Remove my value" |
| user-editable | Editors may change this key | |
| shared grant | Shared access | |
| retired | Retired | |

## 2. States

| Where | State | Copy |
|---|---|---|
| App | Signing in | "Signing you in..." |
| App | No access (403 on `/me`) | "You are signed in as {user}, but you have no access to configuration in {environment}. Ask a platform administrator." [Sign out] |
| App | Session ended | [DR] "Your session ended" / "Sign in again to continue." (+ "Your {n} pending changes are kept on this device until you sign in or sign out.") |
| App | Service unavailable (503) | "The configuration service is busy or unavailable. Try again in {seconds} seconds." (from `Retry-After`) [Try again] |
| App | Offline | "You are offline. Changes cannot be saved until the connection is back." |
| Settings | No context | "Choose a tenant and an application to see the values used there." |
| Settings | Empty for editor | "There are no settings you can edit here. If you expected some, ask a platform administrator." |
| Settings | No search result | "No keys match '{term}'. Search looks at key names." |
| Settings | Filters leave nothing (administrators) | [DR] "No keys match these filters." [Clear the filters] |
| Settings, History | Selection | [DR] Editors: label "Selection"; options "{tenant} / {application}" and "Values shared with you". Administrators: "Tenant" ("All tenants"), "Application" ("All applications") |
| Panel | One editable scope | [DR] "You can change the value for {tenant} / {application} only." |
| Settings | Loading | Skeleton rows; screen reader: "Loading settings". A changed search: the earlier rows stay, and the status line reads "Loading settings" until the new result is there |
| Panel | Opening a key | "Loading the setting" until the key has been read again; if that read fails: "The setting could not be loaded." with the reason [Try again]; while it runs again: "Loading the setting". Without a connection the read does not run: the same failure, with "Check your connection and try again.", and the read runs by itself when the connection is back. A kept copy is never edited |
| Panel | Leaving while a save runs | "Still saving. You leave this setting as soon as the save has succeeded. If it fails, you stay here." No question about discarding while the write runs. Searching or filtering the list meanwhile keeps the way out and the sentence |
| Panel | Leaving while a removal runs | "Still removing. You leave this setting as soon as the value is removed. If it fails, you stay here." Otherwise as for a save |
| Panel | While a save or removal runs | The "Change at" radios, the value and the note cannot be changed; they are read-only or `aria-disabled` and keep the focus |
| Panel | A write fails and its editor is gone | "Not saved at {scope}: {reason}" or "Not removed at {scope}: {reason}" at the top of the panel, announced politely. The reason is the message of the failure; for a conflict "Someone saved this value while you were editing." |
| Grants | While a removal runs | The row's button reads "Removing..."; the other "Remove" buttons are off |
| Any screen | [DR] "Try again" after a failed read | The focus moves to the heading of what could not be read (page, section, panel or dialog) and stays there while the read runs again and after it, whether it succeeds or fails. Each failure is announced again. A success that nothing else says (history, recent history, definitions, shared grants, registry, undo preview, a conflict in the pending review) is announced "Loaded." |
| Panel | Recent history cannot be loaded | Announced politely (it is a side section), at each try |
| Any list | Next page ("Load more", "Load older") | The button reads "Loading more..." and keeps the focus. Success: "{n} more loaded." (Settings: its "Showing n of m" line); after the last page the focus moves to the first new entry. Failure: the notice of the list, announced at each try. Its "Try again" asks for the same next page, with the same focus and announcements; the entries stay |
| Any screen | A button whose request runs | It looks and reads as disabled and does nothing, but keeps the focus |
| Settings | Selection that is not one of the editor's pairs, shared values there | Heading "Settings shared with you"; "This selection is not one of your pairs. Only values shared with you are listed here." |
| Settings | The same, without any shared access (for example a mistyped link) | Heading "Settings"; "No settings for this selection. Choose one of your own pairs above." Nothing about shared values |
| Panel | Saving | Button text "Saving..."; the button is pending (`aria-disabled`: it reads as unavailable and keeps the focus), the other write buttons are disabled; live region "Saving {key}" |
| Panel | Removing | The remove button reads "Removing..." and is pending in the same way; live region "Removing {key}" |
| Panel | Saved | Toast "Saved. Running applications pick it up within a few seconds." |
| Pending | Saved group | [DR] A focused line "Saved {n} changes." with the link "Back to Settings" (no toast) |
| Pending | All changes discarded | Toast "Pending changes discarded."; the focus is on the page title |
| Pending | Reading the conflicting values after a failed save | At each item "Loading the current value..."; the "Save" button is usable again (it no longer reads "Saving...") |
| Pending | A conflicting value cannot be read (no answer, or a fault) | At the item: "Your change was not saved: someone else changed this. The current version could not be loaded. Try again." [Try again] (reads that item only). "This value can no longer be changed here. Reload to see what you can edit." is only said when the service answers that it is gone (not in the answer, 404 or 403) |
| Key definition | A save or retirement is refused | Summary at the top ("{n} problems"), announced once, and the focus stays on the button; when a field is to blame the focus moves to the summary instead, which reads it |
| Key definition | "Use their version" after a conflict | "Their version is shown."; the focus is on "Save key" |
| App | Signed out, session ended | The focus is on the title of the page |
| History | Empty | "No changes yet that you can see." |
| History | Partially visible | "Some parts of this change are outside your access. You can undo single settings you can edit." |
| History | Not eligible (`not_eligible`) | "This change cannot be undone as a group. The keys may be retired or the history is no longer complete." |
| History | Not eligible (`not_permitted`) | "You cannot undo this change as a group with your access." |
| Rollback | Success | "Undone. A new change was recorded." [View in history] |

## 3. Confirm dialogs

[DR] Confirm dialogs for a save, a removal or an undo show the environment once, as a colored chip written like the band ("DEV", "PRODUCTION"). This includes "Retire key" and "Remove shared access": no second environment line.

While a removal at a pair reads the value that takes its place: "Checking what would be used instead...". If the read fails: "The inherited value could not be checked." [Try again]. The primary button stays disabled until the read has succeeded. During and after "Try again" the focus is on the dialog title.

Closing a confirm dialog puts the focus on what opened it; when that is gone (for example after "Discard all"), on the title of the page; for sign-out on the user menu.

An undo that fails keeps the dialog open and the focus inside it: on "Preview again" when no answer came back, on the title while a new preview is read, on "Close" when trying again cannot help, else on the confirm button.

| Trigger | Title | Body | Primary button |
|---|---|---|---|
| Save at tenant-wide, application-wide or global | "Change {key} for {scope label}?" | "This reaches {n} pairs in {ENVIRONMENT}." (administrators) / "This reaches every pair that uses this value." (shared editors) | "Save to {scope label}" |
| Remove your value (editor, own pair) | "Remove your value?" | [DR] "{tenant} / {application} will use {value} from {source}."; when `fallback` is null: "... will then have no value for this key." | "Remove my value" |
| Remove value (other cases) | "Remove this value?" | [DR] Pair: the same sentence. Shared scope: "Pairs that used the value at {scope label} will use their next inherited value, or have no value for this key." and, for administrators, "This reaches {n} pairs." | "Remove value at {scope label}" |
| Group rollback | "Undo change of {time}?" | Preview table; "{m} values changed since this change." when applicable | "Undo {n} settings in {ENVIRONMENT}" |
| Retire key | "Retire {key}?" | "The name stays reserved. Values and history are kept, but the key leaves every running application's configuration." | "Retire key" |
| Delete shared grant | "Remove shared access?" | "Role {role} can no longer change {key} at {scope label}. It takes effect on their next request." | "Remove access" |
| Leave with pending changes | "You have {n} pending changes" | "They are kept while you are signed in on this device." | "Stay" / "Leave" |

## 4. Error messages by code

Default: show the API `message` when the code is not in this table. Place field errors under the field (pointer `/operations/{i}/value` -> the value field of item i; `/name` -> name field). Never show raw pointers or codes to users; log them for support without values.

| HTTP | Code | UI message |
|---|---|---|
| 400 | `invalid_json` | "The request could not be read. Reload the page and try again." |
| 400 | `invalid_parameter`, `invalid_limit`, `invalid_cursor` | "The page link is not valid. Go back to the list." |
| 401 | (any) | Session flow (refresh, then "Your session ended") |
| 403 | `forbidden` (change set, with index) | "You cannot change {key} at {scope label}. Your access may have changed. Reload to see what you can edit." |
| 403 | route class | "You do not have access to this page." |
| 404 | lookup | "This item does not exist or is not available to you." |
| 409 | `stale_version` (value) | "Someone saved this value while you were editing." + conflict block (W7) |
| 409 | `stale_version` (value, definition) and the current version cannot be read | "Your change was not saved: someone else changed this. The current version could not be loaded. Try again." |
| 409 | `stale_version` (rollback commit) | "Values changed while you were looking. Here is a new preview." |
| 409 | `stale_version` (definition, registry) | "Someone changed this while you were editing. Reload to see their version. Your input is kept below." |
| 409 | `name_taken` | "A key with this name already exists (letter case is ignored)." |
| 409 | `grant_exists` | "This role already has shared access to this key and scope." |
| 409 | `org_id_taken`, `alias_taken`, `client_id_taken`, `pair_taken` | API message (registry) |
| 422 | `out_of_range` | API message, e.g. "Value must be between 1 and 120." |
| 422 | `too_short`, `too_long` | API message |
| 422 | `not_allowed` | "Choose one of the allowed values." (list them) |
| 422 | `type_mismatch` | "Enter a {type}." (e.g. "Enter a number.") |
| 422 | `null_not_allowed`, `value_required` | "A value is required. To use the inherited value, remove this value instead." |
| 422 | `schema_violation` | "The JSON does not match the rules for this key: {API message}." |
| 422 | `invalid_property_name` | "A property name in this JSON is empty, contains ':' or repeats another name with different letter case." |
| 422 | `limit_exceeded` | "This is too large: {API message}." |
| 422 | `retired_key` | "This key was retired and cannot be changed." |
| 422 | `duplicate_operation` | "The same value is changed twice in this group. Remove one of them." |
| 422 | `ineligible` | "This change cannot be undone with your access, or the values no longer pass the current rules. Nothing was changed." |
| 422 | `validation_timeout` | "Checking the value took too long. Try again." |
| 422 | `values_invalid` | "This rule would make {count} stored values invalid. Change those values first." |
| 422 | `name_collision` | API message (names the existing key; administrators only) |
| 422 | `invalid_name` | "Each part of the name must have at least one character. Do not use '..', '::' or end with '.' or ':'." |
| 422 | `invalid_schema`, `remote_ref` | "The JSON Schema is not valid: {API message}. Only local references (#/$defs/...) are allowed." |
| 422 | `idempotency_key_reuse` | Internal error; retry with a new key automatically, never shown |
| 428 | (any) | Internal error; never shown (UI always sends If-Match) |
| 503 | (any) | "The service is busy. Try again in {seconds} seconds." |

[DR] Failed reads have their own words; "change ... sent" is only for a change.

| A read fails because | On its own | After a line that says what could not be loaded (for example "The shared grants could not be loaded.") |
|---|---|---|
| No answer (connection) | "Could not load. Check your connection and try again." | "Check your connection and try again." |
| An answer without a message of its own | "Could not load. Try again." | "Try again." |

Other answers (403, 404, 503, a code in the table above) say the same for reads and changes.

Group save failure headline: "Nothing was saved. {n} change(s) need attention." Then each item's message. [DR] The headline takes the focus, which announces it; it is not an alert as well, and the conflict blocks of the items do not take the focus from it. A user who has meanwhile moved to another field, such as the note, keeps the focus there.

When the sign-in cannot be refreshed because there is no answer (dropped connection, busy sign-in service), the request fails like any network failure (a change: "The change could not be sent. Check your connection and try again."; a read: the read wording below) and the session stays. "Your session ended" appears only when the sign-in service refuses the refresh.

## 5. Editors by type

[DR] Only real values use the value (monospace) font. "Not set", "inherited" and item counts use the normal font, muted italic.

| Type | Control | Local checks before save | Notes |
|---|---|---|---|
| text | Single-line input; "Multi-line" toggle when the current value contains a newline | minLength, maxLength, allowedChoices (select when present), required | Show character count when maxLength is set |
| number | Text input with `inputmode="decimal"` (not a spinner) | number syntax, min, max, allowedChoices | Do not round; send the number as typed |
| boolean | Two radio buttons "On" / "Off" | none | Never a checkbox: "not set" is a third state |
| list | One row per item, typed by elementType; Add, Remove, Move up, Move down; "Edit as text" for text lists (one item per line) | element type, item count, min/max per element where defined | [DR] "{n} of {max} items": the key's maximum when one is set, otherwise 1000 |
| json | Monospace text area, Format button, line numbers | JSON syntax with line and column, property-name rules, size | JSON Schema checked by the server |
| nullable (any type) | Extra option "Empty (null)" | | Distinct from "Remove value" |
