# Configuration Service: admin UI manual

For: administrators and editors who use the admin UI. You do not need to be an expert.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [Keycloak guide](keycloak-guide.md) |
[client manual](client-manual.md)

## Contents

1. [What the admin UI is, and the words you need](#1-what-the-admin-ui-is-and-the-words-you-need)
2. [Who sees what (the three kinds of user)](#2-who-sees-what-the-three-kinds-of-user)
3. [Sign in and sign out](#3-sign-in-and-sign-out)
4. [The page: band, header, menu, Selection, user menu](#4-the-page-band-header-menu-selection-user-menu)
5. [Settings: find a setting](#5-settings-find-a-setting)
6. [The setting panel: look at a setting and change it](#6-the-setting-panel-look-at-a-setting-and-change-it)
7. [Pending changes and Save all](#7-pending-changes-and-save-all)
8. [Conflicts: someone else saved first](#8-conflicts-someone-else-saved-first)
9. [Remove a value](#9-remove-a-value)
10. [History and undo](#10-history-and-undo)
11. [Key definitions (administrators)](#11-key-definitions-administrators)
12. [Shared grants (administrators)](#12-shared-grants-administrators)
13. [Registry (administrators)](#13-registry-administrators)
14. [Keyboard, narrow windows and zoom](#14-keyboard-narrow-windows-and-zoom)
15. [Messages and what to do](#15-messages-and-what-to-do)
16. [Step by step: common jobs](#16-step-by-step-common-jobs)
17. [Known limits](#17-known-limits)
18. [What was checked and what was not](#18-what-was-checked-and-what-was-not)

Words that are used in a special way are explained the first time they appear. Texts in "double quotes" are the texts you see on
the screen. They are written exactly as the screen shows them. The only exceptions are names (of tenants and applications) and numbers
(for example "This reaches 2 pairs"): these come from your registry and your data, so the ones in this manual are examples.

---

## 1. What the admin UI is, and the words you need

The admin UI is a web page. In it you look at the settings of your applications, change them, see who changed what, and undo a
change. It talks to the Configuration API. Nothing you do in it is stored in your browser, except what is said in section 3
(pending changes) and the color mode (section 4).

The words you need (the [service manual](service-manual.md), section 2, explains them in more detail):

- **Key**: one setting, for example `Sample.Greeting`. A **key definition** describes the key: its name, its type and its rules.
- **Value**: what a key is set to. A key can have a value at four levels. The level is called the **scope**.
- **Tenant**: a customer or a unit of your company. **Application**: a program that reads settings. **Pair**: one application
  used by one tenant, for example "billing for acme".
- **The four scopes**, from the most specific to the least specific:

  | Scope (the screen's word) | The value applies to |
  |---|---|
  | Pair | One application at one tenant |
  | Tenant-wide | All applications of one tenant |
  | Application-wide | One application at all tenants |
  | Global | Every pair |

  For one pair, the most specific value wins. A tenant-wide value beats an application-wide value. The screen shows the value that
  wins as "Used now".
- **Version**: each saved value has a version number. A save names the version you saw. If someone else saved first, you get a
  **conflict** (section 8) and nothing is overwritten.
- **Environment**: the service you are using, for example `dev`. The colored band at the top names it. Be careful in
  production: a change there reaches live applications within seconds.
- **Toast**: a short message that appears for a few seconds, for example "Saved. Running applications pick it up within a few seconds."

The service never stores secrets (passwords, tokens). The panel of every setting says so: "Do not store secrets here. Use Azure Key Vault."

---

## 2. Who sees what (the three kinds of user)

The screen shows your kind of user in the user menu (section 4). The service checks every request itself. The screen only
hides what you may not use.

| Kind of user (the screen's word) | Who it is | What you see and can do |
|---|---|---|
| "Platform administrator" | Holds the role `platform-admin` in Keycloak | Everything: all tenants and applications, values at all four scopes, key definitions, shared grants, registry, history of everything, undo. |
| "Editor" | A member of a Keycloak organization (a tenant) who holds the editor role | Only the keys that are marked "Editors may change this key", and only for the pairs of that tenant. Can change the value at the pair scope. Sees the history of what they can see. |
| "Shared access editor" | Holds a role that has a shared grant (section 12) | Only the key and scope named in the grant. Can change that value (it reaches many pairs). |

An editor who also holds a shared grant is shown as "Editor". They get one more choice in the Selection: "Values shared with you".

What you cannot see does not exist for you: a hidden key is not in the lists, in search or in history. If you open a page
you may not use, you get "You do not have access to this page." with "Go to settings".

| Screen | Administrator | Editor | Shared access editor |
|---|---|---|---|
| Settings | yes, all keys | yes, editable keys of own pairs | yes, shared values |
| Setting panel | all scopes | own pair | the granted scope |
| Pending changes | yes | yes | yes |
| History and undo | everything | what they can see and edit | what they can see and edit |
| Key definitions | yes | no | no |
| Shared grants | yes | no | no |
| Registry | yes | no | no |

How the roles are set up in Keycloak: [Keycloak guide](keycloak-guide.md). In the development set-up an editor gets access
through the Keycloak organization only when the development switch "organization claims" is on (see the
[start page](README.md)). When it is off, an editor sees "No access". This switch is for development only.

---

## 3. Sign in and sign out

**Who: everyone. Where: the address of the admin UI, for example http://localhost:4200 on a development machine.**

### Sign in

1. Open the address. The page says "Signing you in..." and sends you to the Keycloak sign-in page.
2. Enter your user name and password on the Keycloak page. (This page belongs to Keycloak, not to the admin UI.)
3. You come back to the admin UI. You see the page "Settings".

If something goes wrong, you see one of these pages:

| What you see | What it means | What to do |
|---|---|---|
| "Sign-in did not work" and "The sign-in service could not be reached or refused the request. Try again." | Keycloak did not answer or refused | Choose "Try again". If it keeps failing, tell an administrator. |
| "The application is not set up" and "The file config.json is missing or not valid. Ask a platform administrator." | The setting file of the admin UI is wrong | Tell a platform administrator. You cannot fix it in the browser. |
| "No access" and "You are signed in as {user}, but you have no access to configuration in {environment}. Ask a platform administrator." | You have no role | Ask a platform administrator. There is a "Sign out" button on the page. |
| "Service unavailable" | The service is busy or down | Wait and use "Try again". The text says how many seconds when the service tells it. |

### Pending changes stay for the same person

A **pending change** is a change you collected but did not save yet (section 7). The browser keeps your pending changes in the
tab, with their values. They are kept when you reload the page or when you sign in again as the **same user** in the **same
environment**. They are removed when you sign out, or when another user signs in. What you typed in a value box but did not add to
the pending changes is not kept.

### "Your session ended"

Your sign-in has a time limit. The admin UI renews it by itself. If Keycloak refuses to renew it (for example an administrator
ended your session, or the Keycloak session ran out), you see the page "Your session ended" with "Sign in again to continue."

- If you had pending changes, the page also says "Your 1 pending change is kept on this device until you sign in or sign out." (with more changes: "Your 3 pending changes are kept on this device until you sign in or sign out.").
- Choose "Sign in again". If you sign in as the same user, your pending changes are back. If another user signs in, they are discarded
  without being shown to that user.
- "Sign out and discard changes" signs you out and discards the pending changes.
- A short loss of connection does not end the session. The request fails with a message about the connection and the next
  request tries again.

### Sign out

**Where: the user menu (your name, top right) and "Sign out".**

- With no pending changes, you are signed out at once and the Keycloak sign-in page opens. It does not sign you in again by itself.
- With pending changes, a question opens: "Sign out and discard changes?" and "You have 2 pending changes. They will be discarded."
  Choose "Sign out and discard" or "Cancel".
- After you sign out, a page may say "You are signed out" and "Sign in to continue." with the button "Sign in".

Sign-out does not wait for a save that is still running (section 17).

---

## 4. The page: band, header, menu, Selection, user menu

### The environment band

The colored band at the top of every page names the environment, for example `dev`. The color tells the kind: development,
test or production. In production the band also says "Changes here reach live applications within seconds." Every question that
confirms a change also shows the environment as a small colored label ("Environment:" and the name).

If the page was set up for another environment than the one the service reports, the band says "Warning: this page is set up for
{configured} but the service reports {reported}. Treat it as production." Stop and tell a platform administrator.

In mock mode (for developers) the band also says "Mock data".

### The header

From left to right: the name "Configuration", the **Selection** (Settings and History only), "Pending (n)", and the user menu.
The number in "Pending (n)" is the number of pending changes. It is a link to the pending changes page. The header stays in
view from a width of 1024 pixels; the band always stays in view.

### The menu

The menu has "Settings" and "History". Administrators also see, under the heading Administration: "Key definitions", "Shared grants" and "Registry".
Below 1024 pixels the menu is behind the button "Menu". It closes when you choose an entry. After a choice, the focus (the
place where the keyboard types) is on the title of the new page.

### The Selection (tenant and application)

The Selection says whose settings you look at. It applies to "Settings" and "History". The address of the page holds the
Selection, so you can send the link to a colleague, and the browser's Back button works.

**Administrators** have two lists:

- "Tenant": "All tenants" or one tenant.
- "Application": "All applications" or one application.

You can combine them as you like. With a tenant **and** an application, the page shows the values **used** by that pair. With
less, it shows how many values are set at each scope.

**Editors** have one list with the name "Selection":

- One entry per pair of the editor, written "Acme / Billing" (tenant / application).
- "Values shared with you", only for an editor who also holds a shared grant.
- "Other selection", only when the address of the page names something that is not one of the editor's pairs.

An editor with one pair and no shared grant sees the pair as plain text, with no list. The editor starts in the first pair.

**Shared access editors** have no Selection. They always see "Settings shared with you".

If the address names a tenant or application that no longer exists, the list shows "Tenant no longer available ({id})" or "Application no longer available ({id})". If you have pending changes for other selections, the page says "You have 2 pending changes for other selections." Nothing is discarded when you change the Selection.

### The user menu

Open it with your name ("User menu for {name}"). It shows:

- Your name and your kind of user: "Platform administrator", "Editor" or "Shared access editor".
- "Color mode" with three choices: "System" (follows your computer), "Light" and "Dark". The choice is kept in your browser
  (the only thing besides pending changes that the admin UI stores).
- "Sign out".

---

## 5. Settings: find a setting

**Who: everyone. Where: "Settings" in the menu.**

The page title depends on who you are and what you chose:

| Title | When |
|---|---|
| "Settings" | An administrator with less than a tenant and an application chosen |
| "Settings for {tenant} / {application}" | An administrator with a pair chosen |
| "Settings you can edit for {tenant} / {application}" | An editor |
| "Settings shared with you" | A shared access editor, or an editor who chose "Values shared with you" |

Under the title are the search box, the scope filter (administrators) and the table.

### Search

The box is called "Search key names". It searches key names only. It waits a moment after your last key (about a third of a
second) and then reads the list again. While it reads, the old rows stay and a small text says "Loading settings". If nothing
matches, you see "No keys match 'term'. Search looks at key names." (with your word). Press Escape in the box to empty it.

### The scope filter (administrators)

The list "Scope" has "All", "Pair", "Tenant-wide", "Application-wide" and "Global". It limits which **values** are shown. It does not
remove keys from the list: the line "All keys stay in the list. The filter only limits which values are shown." says so. With a pair
chosen, the ladder column then shows only the cell of the chosen scope. Without a pair, the count column is named after the scope,
for example "Values set: Global". The setting panel (section 6) always shows every scope.

### The table and its columns

The rows are keys, in the order of their names. The first column "Key" shows the key name. At the end of the row, the button "Open"
opens the setting panel. Below 1024 pixels there is no "Open" column: the key name itself is the button. While the panel is open
beside the list, the column "Type" is hidden to make room.

**Administrators**

| Selection | Columns |
|---|---|
| A tenant and an application | "Key", "Type", "Used now", "Ladder", "Open" |
| Anything else | "Key", "Type", "Values set" (for example "3 values"), "Open" |

With less than a pair chosen, the page says "Choose a tenant and an application to see the values used there."

The **ladder** is four small boxes: P (pair), T (tenant-wide), A (application-wide), G (global). A box with a star and a filled look is
the value that is **used now**. A box with a solid line is a value that is set but **overridden** by a more specific one. A dashed box is
not set. Each box also has a text for screen readers, for example "Pair: set, used now", "Tenant-wide: set, overridden" or
"Application-wide: not set".

**Editors**

| Column | What it shows |
|---|---|
| "Key" | The key name |
| "Type" | The type (text, number, boolean, list, json) |
| "Value" | The value in use for the pair, or "No value" |
| "Source" | "Your value" (set at the pair), "Inherited (tenant-wide)", "Inherited (application-wide)", "Inherited (global)", or "Not set" |

**Shared access editors** (and editors who chose "Values shared with you")

| Column | What it shows |
|---|---|
| "Key" | The key name |
| "Type" | The type |
| "Scope" | The scope you may change, for example "Application-wide: Billing", and its value or "Not set" |

Above this table the page says "A change here reaches every pair that uses the value and has no more specific value of its own." Think before you save.

### How many rows

The page shows 50 rows at first. Administrators see "Showing 50 of 339"; editors see "Showing 50" (no total). Choose "Load more" to
read the next rows ("Loading more..." while it works). If the list has nothing to show:

| Text | Meaning |
|---|---|
| "There are no settings for this selection." | The selection has no keys |
| "There are no settings you can edit here. If you expected some, ask a platform administrator." | An editor has no editable key |
| "No settings for this selection. Choose one of your own pairs above." | An editor opened an address that is not theirs |
| "This selection is not one of your pairs. Only values shared with you are listed here." | An editor with a shared grant opened such an address |
| "The settings could not be loaded." | The read failed; use "Try again" (section 15) |

---

## 6. The setting panel: look at a setting and change it

**Who: everyone. Where: "Open" on a row, or the key name below 1024 pixels.**

The panel opens beside the list. Below 1280 pixels it is a **sheet** that lies over the page (section 14). While it opens, it reads
the key again, so what you see is current: "Loading the setting". If that fails, you see "The setting could not be loaded." and "Try again".
If the key is no longer yours, "This key is not available to you now."

### What is in the panel (top to bottom)

1. The key name, its type, and for administrators "Editors may change this key: yes" or "no".
2. The line "Rules:" in short words, for example: optional, 1 to 120. For a JSON key, "Show schema" opens the JSON Schema.
3. "Do not store secrets here. Use Azure Key Vault."
4. **Where the value comes from.** For an administrator with a pair chosen: "Where the value comes from for {tenant} / {application}"
   is a list of the four scopes. Each shows the value or "Not set", its version ("version 44"), and "used now" or "overridden".
   Without a pair, "Values of this key" lists the values you can see ("No value is set that you can see." when none).
   For an editor: "Your value for {pair}:" or "Used now:" with "inherited from global" (or tenant-wide, application-wide).
5. **Change at**, the editor, the note and the buttons (below).
6. "Recent history": the last 5 changes of this key, with "Open full history for this key".

### "Change at": choose which value you change

"Change at" lists the scopes where you may change the value. A scope that has no value yet is marked "(no value yet)". The
panel chooses the most specific scope for you.

- An administrator with a pair chosen sees all four scopes. Without a pair the panel offers the scopes where a value can be made
  (for a new key: "You can change the value for global only.").
- An editor with one target sees no choice, only "You can change the value for Acme / Billing only."
- Someone who can see a key but may not change it here sees "You can see this key but you cannot change it in this selection."
- When the scope has no value yet, the panel says "A value here replaces the inherited value."

Two lines help you judge the effect:

- **Reach**: for a shared scope, "Reaches all applications of {tenant} (n pairs)." or "Reaches every tenant that uses {application} (n pairs)." or "Reaches every application of every tenant (n pairs)." Editors with a shared grant see "Reaches every pair that uses this value."
- **Shadow warning**: if the scope you chose is overridden for the pair you look at, the panel says for example "Acme Corp / Billing will keep using its pair value (60).
  This change reaches other pairs only."

### The value editors

The box under "Change at" is named "Value for {key}, {scope}". It depends on the type of the key. The panel checks your input before
it sends it. A problem shows under the box and in a list "There is 1 problem" at the top (messages: section 15).

| Type | What you see | Notes |
|---|---|---|
| text | A one-line box | The checkbox "Multi-line" makes a larger box (it is on when the value already has a line break). "0 of 20 characters" shows when the key has a maximum length. |
| text or number with allowed choices | A list that starts with "Choose..." | You can only choose one of the allowed values. The rules line says "one of: red, green, blue". |
| number | A text box (not a counter) | Write the number as you want it stored. It is sent as typed. "Enter a number." appears when it is not a number. |
| boolean (on/off) | A radio group with the choices "On" and "Off" | Never a checkbox, because "not set" is a third state. Before you choose it reads "(nothing chosen yet)". |
| list | One row per item, each named "Item 1", "Item 2" | "Add item"; per row "Move item 1 up", "Move item 1 down" and "Remove item 1". The checkbox "Edit as text, one item per line" lets you edit all items as text. The counter reads "3 of 253 items". |
| json | A text area | "Format" lays the JSON out in a readable way and says "JSON formatted." A mistake shows "The JSON is not valid at line 1, column 6." |
| any type, if the key allows it | A checkbox "Empty (null)" | The value is "empty on purpose". The value box is switched off while it is checked. |

**Empty (null) is not the same as removing a value.** "Empty (null)" is a value: the setting is there, and it is empty. It is
only offered when the key's definition says "Allow empty (null)". "Remove value" (section 9) deletes the value, so the pair
uses the next value down the ladder. If a key is "required" you cannot save an empty value ("A value is required. To use the
inherited value, remove this value instead.").

### Note

"Note (optional)" is a free text with the question "Why are you making this change?" The note is kept with the change in the
history. Fill it in: it helps the next person.

### The buttons

| Button | What it does |
|---|---|
| "Save to {scope}" (for example "Save to pair: Acme / Billing") | Saves this one change now. While it works it reads "Saving...". |
| "Add to pending changes" | Does not save. Adds the change to the pending changes (section 7) and says "Added to pending changes." The panel closes. |
| "Cancel" | Closes the panel. If you typed something, you are asked first (below). |
| "Remove value at {scope}" or "Remove my value" | Section 9 |
| "Add removal at {scope} to pending changes" | Adds the removal to the pending changes |

**Save at a shared scope asks for confirmation.** Saving at tenant-wide, application-wide or global (and saving as a shared
editor) opens a question: "Change {key} for {scope}?" with the environment, and the reach: "This reaches 2 pairs in dev." (or, for
shared editors, "This reaches every pair that uses this value in dev."). Saving at a pair does not ask.

After a save, the toast says "Saved. Running applications pick it up within a few seconds." and the panel stays open with the new values. If a
pending change for the same value exists, the panel says "This value has a pending change. Saving or adding replaces it."

While a save runs, "Change at", the value and the note cannot be changed. If you try to leave (Close, Cancel, Escape, another
key), the panel says "Still saving. You leave this setting as soon as the save has succeeded. If it fails, you stay here." You leave after
the save has worked. If it fails, you stay and see why.

### Leaving with typed input: "Discard your changes?"

If you typed a value and did not save or add it, then Close, Cancel, Escape, another key or another page asks "Discard your changes?" with
"What you typed has not been saved." Choose "Keep editing" (go back to the box) or "Discard".

---

## 7. Pending changes and Save all

A **pending change** is one change in a collection that you save together. Use it when several values belong together: they are
saved **all, or none** (one change set), and applications never see half of them.

**Who: everyone. Where: "Pending (n)" in the header.**

1. In a setting panel, enter a value and choose "Add to pending changes". Or choose "Add removal ... to pending changes".
2. Repeat for other keys, also in other selections. The header shows "Pending (3)". A group holds at most 100 changes ("A group holds at most 100 changes. Save or remove some first.").
3. Choose "Pending (3)". The page "Review pending changes" shows "3 of 100" and a table:

   | Column | Content |
   |---|---|
   | "Key" | The key name |
   | "Scope" | The scope, for example "Pair: Acme / Billing" |
   | "Change" | "Create", "Update" or "Remove" |
   | "Before and after" | For example "60 to 70". "inherited" stands for a value that came from a higher scope. |
   | "Actions" | "Edit" (opens the panel for it) and "Remove from group" |

   If some changes reach a shared scope, the page says "1 change reaches a shared scope." (or "2 changes reach shared scopes.").
4. Write a note if you like ("Note (optional)", "Why are you making these changes?").
5. Choose "Save all 3 changes" (with one change: "Save 1 change"). A question opens: "Save 3 changes in dev?" with
   "All changes are saved together, or none of them." For each change that reaches a shared scope the question adds a line, for example "Global: This reaches 2 pairs in dev." Confirm with the same button.
6. When it worked, the page says "Saved 3 changes." with the link "Back to Settings".

Other buttons: "Keep editing" (back to the list) and "Discard all". "Discard all" asks "Discard all pending changes?" and
"Nothing has been saved yet. This cannot be undone." and then says "Pending changes discarded."

**When it fails**, nothing is saved. The page says "Nothing was saved. 1 change needs attention." (with more changes: "Nothing was saved. 2 changes need attention.") and marks each
change that has a problem with its message (section 15). "Go to change: {key}" takes you to it. Fix it or remove it from the group,
and save again. A change that causes a conflict has its own block (section 8).

If you add or edit pending changes while Save all runs, only what was sent is removed. The rest stays pending.

---

## 8. Conflicts: someone else saved first

A conflict means: the value changed after you opened it. The service refuses your save so that you do not overwrite
the other person's change. Nothing is lost: what you typed stays on the screen.

In the setting panel you see "Someone saved this value while you were editing." and two lines:

- "Now:" the current value, with its version, for example "8 (version 2234)". When the value was removed: "no value (removed)".
- "Yours:" your value, or "remove the value" when you wanted to remove it.

You have two choices:

| Button | What it does |
|---|---|
| "Keep mine and save again" (for a removal: "Remove it anyway") | Saves your value on top of the current version. Use it when you looked at the "Now" value and still want yours. |
| "Use the current value" | Throws your input away and shows the current value. |

In the pending changes page (section 7) the same block is under the change. Its buttons are "Keep mine" (it takes the current
version as the base and keeps your value in the group; then choose Save all again) and "Use the current value" (it takes the change out of the group).

While the current value is read, the block says "Loading the current value..." If it cannot be read: "Your change was not saved: someone else
changed this. The current version could not be loaded. Try again." If the value can no longer be changed by you: "This value can no longer be changed here. Reload to see what you can edit."

---

## 9. Remove a value

To **remove** a value means: delete the value at one scope. The scope then has no value, and each pair falls back to the next
value down the ladder (or to no value at all if none is left).

**Who: administrators (any scope), editors (own pair: "Remove my value"), shared access editors (the granted scope).**

1. Open the setting panel. In "Change at", choose the scope (administrators).
2. Choose "Remove value at {scope}" (editors: "Remove my value").
3. A question opens. It tells you **which value will apply** afterwards:

   | Question | What it says |
   |---|---|
   | "Remove this value?" (at a pair) | "{pair} will use 45 from tenant-wide." (the next value and where it comes from) |
   | "Remove this value?" (nothing is left) | "{pair} will then have no value for this key." |
   | "Remove your value?" (editor) | The same two sentences. |
   | "Remove this value?" (at a shared scope) | "Pairs that used the value at {scope} will use their next inherited value, or have no value for this key." For administrators also "This reaches n pairs." |

   While the page finds the value that will apply, it says "Checking what would be used instead..." The button stays off until this is
   known. If it cannot be found: "The inherited value could not be checked." and "Try again".
4. Confirm with the red button ("Remove value at {scope}" or "Remove my value"). The toast says "Value removed. Running applications pick it up within a few seconds."

You can also add the removal to the pending changes ("Add removal at {scope} to pending changes"). Note: removing is not the same as the
checkbox "Empty (null)" (section 6).

You can bring a removed value back with Undo (section 10).

---

## 10. History and undo

**Who: everyone (each sees what they may see). Where: "History" in the menu.**

### The list

The history lists **changes**. A change is one save: one value or a group. The newest change is on top. History is kept for 2 years ("History is kept for 2 years. Times are local (UTC+02:00).").

The line under the title says whose changes you see, for example "Changes that apply to: Acme, Billing." For administrators it ends with "Use the selectors at the top to narrow or widen this.", and with nothing chosen it reads "Changes that apply to: All tenants, All applications."
The names are display names from the registry. In the dev realm the application's display name is "Billing (logical application)", so administrators also see "Changes that apply to: Acme, Billing (logical application)."
Editors see the same kind of line. Shared access editors see no such line.

Each change shows:

- The time and the person ("admin-user"). If the change also holds parts that you may not see, the person is "Not shown".
- The kind: "Edit" or "Undo" (an undo of an earlier change: "Undo of change {id}").
- The note in quotes, if there is one.
- One line per part: the key, the scope, the kind of the part ("Create", "Update" or "Remove") and the values ("45 to 60"; "Not set to 50").
- For a key definition change: "Key definition created", "Key definition changed" or "Key definition removed". A shared grant change:
  "Shared access added", "Shared access changed" or "Shared access removed". "Details" shows the stored text before and after the change.
- A line if the change cannot be undone as a whole (below).

If you cannot see any change: "No changes yet that you can see." With the filters on: "No changes that you can see match these filters."
Use "Load older" to read older changes.

### Filters

- "Find a key" is a small search that makes the list "Key" shorter; "Key" chooses one key ("All keys" shows all).
- "Scope" chooses "All", "Pair", "Tenant-wide", "Application-wide" or "Global".
- The tenant and the application of the **Selection** at the top (administrators) also narrow the list.

There are no filters for date or person.

### Undo

Undo **restores the values of an earlier change**. It does not delete history. It writes a **new** change ("Undo"). Undoing the
creation of a value removes that value. You can undo only what you may change now, and only if the old value still passes today's rules.

Two buttons:

| Button | What it undoes |
|---|---|
| "Undo this change" | The whole change (all its parts). Not offered when it cannot be undone as a whole. |
| "Undo this setting" | One part: one key at one scope. |

The buttons have longer names for screen readers, for example "Undo this change of 2026-12-03 16:10". Also: "Copy change id" copies the number of the
change (toast "Change id copied.") so you can quote it to someone.

When "Undo this change" is not offered you see why:

| Text | Meaning |
|---|---|
| "This change cannot be undone as a group. The keys may be retired or the history is no longer complete." | A key was retired, or parts are missing. Key definition changes always say this. |
| "You cannot undo this change as a group with your access." | You may not change some of its parts. |
| "Some parts of this change are outside your access. You can undo single settings you can edit." | The change holds parts you cannot see. Use "Undo this setting". |

### The preview

Both buttons open a **preview** first. It is a question with the title "Undo change of 2026-12-03 16:10?" (or "Undo Manual.Num from the change of 2026-12-06 13:10?") and the
environment. While it is prepared: "Preparing the preview...". The table "What the undo will do" has the columns:

| Column | Meaning |
|---|---|
| "Key", "Scope" | What is changed |
| "Before the change" | The value before the old change. This is what the undo goes back to. |
| "Now" | The value now. If it changed since the old change, "Changed since" is shown. |
| "After undo" | The value after the undo |
| "Action" | "Create", "Update", "Remove" or "No change" |

If values changed since the old change, the preview says "2 values changed since this change." and for each one, for example "Billing.InvoiceDueDays changed since (45 to 60). Undo will replace 60 with 50."
Read this: the undo will replace the **current** value.

Confirm with "Undo 2 settings in dev" (with one: "Undo 1 setting in dev"). It says "Undoing..." and then shows "Undone. A new change was recorded." with the link "View in history". The restored value reaches running applications within seconds.

If something changed while you looked at the preview, you see "Values changed while you were looking. Here is a new preview." and the preview is made again.
Other texts of the dialog are in section 15.

---

## 11. Key definitions (administrators)

**Who: platform administrators. Where: "Key definitions" under the heading Administration.**

A key definition says what a key is: its name, its type and its rules. A key must exist here before it can have values.

### The list

"Key definitions" lists "Key", "Type" (a list shows "List of text"), "Editors may change" ("yes" or "no") and "State" ("Active" or "Retired").
"Search key names" finds a name; "Show retired" also lists retired keys; "Load more" reads more. The names are links to the edit page.

### Create a key

1. Choose the link "New key". The page "New key definition" opens.
2. Fill in "Name" and choose the "Type" (number, text, boolean, list, json). The rules that fit the type appear.
3. Choose "Create key".
4. The toast says "Key created. Add its first value here." and the setting panel of the new key opens (at "global"). Add the first value.

**Name rules** (you see "Letters, digits, _ and -, in parts separated by . or : . The name cannot be changed later."):

- Parts are separated by `.` or `:`, for example `Billing.TimeoutSeconds`.
- A name starts with a letter or digit, may contain letters, digits, `_` and `-`, and has at most 200 characters.
- No part may be empty: no `..`, no `::`, and no `.` or `:` at the end.
- Names are not case-sensitive (`sample.greeting` and `Sample.Greeting` are the same) and a name is never used twice, even when the key is retired.
- `.` counts as `:`: you cannot have both `Mail` and `Mail.From`. The service refuses that and names the key in the way.
- You cannot rename a key later.

**The fields**

| Field | When | What it does |
|---|---|---|
| "Name" | always | See above. |
| "Type" | always | number, text, boolean, list, json |
| "Type of each item" | list | text, number or boolean |
| "Required" | always | A value may not be empty. |
| "Allow empty (null)" | always | Anyone who may change the value (an administrator, an editor or a shared access editor) may save the value "Empty (null)". |
| "Minimum", "Maximum" | number, and lists of numbers | The allowed range. |
| "Minimum length", "Maximum length" | text, list | Characters in a text. "For a list the length is the number of items." |
| "Allowed choices" | not for json | "Optional, one per line." Only these values are allowed (they become a list in the editor). |
| "JSON Schema" | json | "Optional. JSON Schema 2020-12. Only local references (#/$defs/...) are allowed." |
| "Editors may change this key" | always | Editors and shared grants can change this key only when this is on. |

### Edit a key

Open the key from the list. The page is "Key definition {key}". The name cannot be changed ("The name cannot be changed."). Change what you need and choose "Save key" ("Key saved.").

- A rule that stored values would break is refused: "This rule would make 3 stored values invalid. Change those values first."
- If "Editors may change this key" is switched off, the page warns "After saving, editors and shared grants can no longer change this key."
- You can change the type of a key that has no values. The service refuses a type that stored values do not fit.
- If someone else changed the key while you edit, you see "Someone changed this while you were editing. Reload to see their version. Your input is kept below." and "Their version: text. Rules: optional. Editors may change it: no." Choose "Use their version" ("Their version is shown.")
  or "Keep mine and save again".
- "Cancel" leaves the page. With unsaved changes it asks "Discard your changes?" ("The changes to this key definition are not saved.").

### Retire a key

To **retire** a key means: it is closed for good. Its name stays reserved. Its values and history are kept, but the key **leaves the
configuration of every running application**. A retired key cannot be edited or given values, and it is not in "Settings" any more. You cannot undo a retirement from the admin UI.

1. Open the key and choose "Retire key".
2. The question "Retire Manual.Pick?" says "The name stays reserved. Values and history are kept, but the key leaves every running application's configuration."
3. Confirm with "Retire key". The toast says "Key retired." and you are back in the list. "Show retired" lists it again with the state "Retired". Its page says "This key was retired and cannot be changed."

---

## 12. Shared grants (administrators)

**Who: platform administrators. Where: "Shared grants" under the heading Administration.**

"A shared grant lets a Keycloak role change one key at one shared scope." A shared scope is tenant-wide, application-wide or global. A person
who holds the role gets the kind of user "Shared access editor" and sees the key in "Settings shared with you".

The page lists the existing grants, grouped by key: the scope, the role ("shared-editors / global-config-editor (client role)" or "billing-operators (realm role)") and the button "Remove".

### Add a grant

In "New shared access":

1. "Find a key" (type to make the list shorter) and choose the "Key". If the key is not marked for editors, the page warns "This grant has no effect until the key is marked user-editable." Change the key definition first (section 11).
2. Choose the "Scope": "Tenant-wide", "Application-wide" or "Global". For the first two, choose the "Tenant" ("Choose a tenant...") or the "Application" ("Choose an application...").
3. Choose the "Role type": "Client role" or "Realm role". For a client role, fill in "Client id". Fill in "Role name". "Roles already used" lists roles that other grants use, so you can pick one.
   Type the role exactly as Keycloak names it: "Type the role exactly as it is named in Keycloak. It is not checked against Keycloak."
4. Choose "Add access". The toast says "Shared access added." The fields "Client id" and "Role name" are emptied; the others stay.

If the same role already has access to this key at this scope: "This role already has shared access to this key and scope."
Missing fields give "Choose a key.", "Choose a tenant.", "Choose an application.", "Enter the client id." or "Enter the role name."

### Remove a grant

Choose "Remove" on the row. The question "Remove shared access?" says "Role {role} can no longer change {key} at {scope}. It takes effect on their next request."
Confirm with "Remove access". The toast says "Shared access removed." Values the role saved earlier stay as they are.

---

## 13. Registry (administrators)

**Who: platform administrators. Where: "Registry" under the heading Administration.**

The registry is the service's list of tenants, applications and service accounts (the consumer of each pair). The page says "Tenants, applications and service accounts as this service knows them. This screen is for viewing only."
You cannot change the registry here. The link "Manage people in Keycloak" "(opens in a new tab)" goes to Keycloak.

Five sections, shown as a row of links under the title (the code and this manual call them tabs, but they are not tabs in the sense of the keyboard and screen reader pattern for tabs):

| Tab | What it shows |
|---|---|
| "Sync status" | The last run of the sync with Keycloak: "The last sync succeeded." or "The last sync failed." (and why), "Started", "Finished", counts read ("Tenants", "Applications", "Service accounts"), "Deactivated", "Conflicts", and the table "Registry now" ("Kind", "Total", "Inactive", "Manual"). A conflict list "Entries the sync did not apply" explains each entry. |
| "Tenants" | "Display name", "Alias", "Keycloak organization id", "Source", "State" |
| "Applications" | "Display name", "Client id", "Source", "State" |
| "Service accounts" | "Client id", "Application", "Tenant", "Source", "State" |
| "Registry changes" | A record of changes: "Time", "By", "Entry", "Change" ("Created", "Changed", "Deactivated", "Activated"), "Source", "Details". Filter "Entry": "All", "Tenant", "Application", "Service account". |

"Source" is "Keycloak sync" or "Manual" (an entry made by hand; the sync does not overwrite it: "A manual entry takes precedence over Keycloak."). In the tables, the list "State" has "All", "Active only" and "Inactive only".
"Nothing to show." means the list is empty. Before the first sync: "The sync with Keycloak has not run yet." For the words in the conflict list and for sync errors, see section 15.

---

## 14. Keyboard, narrow windows and zoom

### Keyboard

You can use everything with the keyboard. Tab moves forward, Shift+Tab back, Enter or Space uses a button, and the arrow keys change a choice.

| Keys | What happens |
|---|---|
| Tab (first press on a page) | Goes to "Skip to content". Enter jumps over the header to the page content. |
| Escape in "Search key names" | Empties the search. |
| Escape in the setting panel | Closes it, and puts the focus back on the "Open" button of the row. If you typed a value, it first asks "Discard your changes?" |
| Escape in a question (dialog) | Same as "Cancel". The focus goes back to what opened it. |
| Alt+T | Moves the focus to the toasts (the short messages). Tab then goes from one toast to the next. |

The focus (the place where the keyboard types) is always visible. It is never lost to the page body, except in the rare case described in section 17: when a panel or dialog closes, it goes back to the button that opened it,
or to the page title if that button is gone. After a failed save, the focus goes to the list of problems ("There is 1 problem") or to the field.
When you change page with the menu, the focus is on the new page title. The page also tells screen readers what happened ("Loaded.", "50 more loaded.", "Saved 3 changes.").
A button that is busy ("Saving...") looks off and does nothing, but keeps the focus.

### Narrow windows

| Window width | What changes |
|---|---|
| 1280 pixels or more | The setting panel sits beside the list. It is not modal: you can Tab out of it. |
| Below 1280 pixels | The panel is a **sheet** over the page (34 rem wide at the right edge from 768 pixels, the whole screen below). It repeats the environment at the top. Tab stays inside it. |
| Below 1024 pixels | The menu is behind the button "Menu". The table has no "Open" column; the key name opens the panel. The header does not stay in view. |

If you resize the window while the panel is open, nothing is lost: your input, the chosen scope, open questions and a running save stay.
The page is made to work at 320 pixels wide and at 200% zoom (this is about 720 pixels on a common screen). The table scrolls sideways; the key column stays in place.

### Color

"Dark" and "Light" are in the user menu (section 4). Both are made to be easy to read. "System" follows your computer.

---

## 15. Messages and what to do

### Pages and the connection

| Message | What it means | What to do |
|---|---|---|
| "You are offline. Changes cannot be saved until the connection is back." | The browser has no connection | Wait. Reading starts again by itself. Do not close the page if you have typed something. |
| "Service unavailable" with "The configuration service is busy or unavailable. Try again in a moment." (or "The configuration service is busy or unavailable. Try again in {seconds} seconds.") | The service is busy | Wait and choose "Try again". |
| "Something went wrong" and "This page could not be shown. Reload and try again." | An error in the page | Choose "Reload". |
| "Page not found" and "There is no page at this address." | A wrong address | Choose "Go to settings". |
| "You do not have access to this page." | Your user may not use this page | Ask a platform administrator if you need it. |
| "Could not load. Check your connection and try again." | A read had no answer | Check the connection and use "Try again". |
| "Could not load. Try again." | A read failed without a reason | Use "Try again". |
| "The settings could not be loaded." / "The setting could not be loaded." / "The history could not be loaded." / "The key definitions could not be loaded." / "The shared grants could not be loaded." / "The registry could not be loaded." | The read named failed | Use "Try again" (the focus moves to the title; success is announced as "Loaded."). |
| "This item does not exist or is not available to you." | The thing is gone or hidden from you | Go back to the list. |

### Saving a value

These come from the check in the box (before sending) or from the service (after sending). The text under the box says what is wrong.

| Message | What it means | What to do |
|---|---|---|
| "Enter a number." | The text is not a number | Write a number. |
| "This number has more digits than the browser can send exactly." | The number is too exact for the browser | Use fewer digits. |
| "Value must be at least {min}." / "Value must be at most {max}." / "Value must be between {min} and {max}." | Outside the allowed range | Use a number in the range. |
| "Enter at least {min} characters." / "Enter at most {max} characters." | The text is too short or too long | Change the length. |
| "Choose one of the allowed values: {choices}." / "Choose one of the allowed values." | The key allows only some values | Choose from the list. |
| "Choose On or Off." | A boolean has no choice yet | Choose "On" or "Off". |
| "Use at most {max} items." / "Add at least {min} items." | The list is too long or too short | Change the number of items. |
| "A value is required. To use the inherited value, remove this value instead." | The key is required and the value is empty | Type a value, or remove the value (section 9). |
| "Use null only for keys that may be empty." | The word null in JSON for a key that does not allow empty | Type a value. |
| "Enter a {type}." (for example "Enter a number.") | The value has the wrong type | Use the right type. |
| "The JSON is not valid at line {line}, column {column}." | A syntax mistake in JSON | Go to the place; "Format" may help. |
| "A property name is empty (line {line}, column {column})." / "The property name '{name}' contains ':' (line {line}, column {column})." / "The property name '{name}' repeats another name; letter case is ignored (line {line}, column {column})." | A JSON property name is not allowed | Change the name. |
| "A property name in this JSON is empty, contains ':' or repeats another name with different letter case." | The same, found by the service | Change the name. |
| "This JSON is nested too deeply." | More than 32 levels | Make it flatter. |
| "The JSON does not match the rules for this key: {message}" | The JSON Schema of the key refuses it | Read the message and change the JSON. "Show schema" shows the schema. |
| "This is too large: {message}" | The value is over a size limit | Make it smaller. |
| "Checking the value took too long. Try again." | The service needed too long to check the value | Try again. |
| "This key was retired and cannot be changed." | The key is retired | Nothing to do; ask an administrator if it was a mistake. |
| "The same value is changed twice in this group. Remove one of them." | Two pending changes for the same value | Remove one in the pending changes page. |
| "You cannot change {key} at {scope}. Your access may have changed. Reload to see what you can edit." | You no longer have the right | Reload the page. Ask an administrator if you need the right. |
| "The request could not be read. Reload the page and try again." | A fault in the request | Reload and try again. If it repeats, tell an administrator. |
| "Someone saved this value while you were editing." | A conflict | Section 8. |
| "The service is busy. Try again." / "The service is busy. Try again in {seconds} seconds." | The service is busy | Wait and save again. |
| "The change could not be sent. Check your connection and try again." | No answer from the service | Check the connection and save again. Your input is still there. Look in History first: a change may have arrived. |
| "The change could not be saved." | A failure without a reason | Try again. If it repeats, tell an administrator. |
| "Not saved at {scope}: {reason}" / "Not removed at {scope}: {reason}" | A save or removal failed and its box is gone | Read the reason. The message stays until your next save or you close the panel. |
| "Nothing was saved. 2 changes need attention."  | A group save failed | Section 7. |

### Undo

| Message | What it means | What to do |
|---|---|---|
| "This change cannot be undone with your access, or the values no longer pass the current rules. Nothing was changed." | The undo is not allowed or not possible now | Change the values by hand. |
| "The service did not answer, so the undo may or may not have happened. Check a new preview or the history before trying again." | No answer | Choose "Preview again" or open History, then decide. Do not press the undo twice without looking. |
| "Values changed while you were looking. Here is a new preview." | Another change came in | Read the new preview. |

The buttons of the undo question are "Cancel", "Close", "Preview again" and the confirm button.

### Key definitions

| Message | What it means | What to do |
|---|---|---|
| "Enter a name." / "A name has at most 200 characters." | The name is empty or too long | Fix it. |
| "Use letters, digits, _ and -, in parts separated by . or : . Start with a letter or digit." | A character is not allowed | Fix it. |
| "Each part of the name must have at least one character. Do not use '..', '::' or end with '.' or ':'." | An empty part | Fix it. |
| "A key with this name already exists (letter case is ignored)." | The name is taken (retired keys count) | Use another name. |
| "Enter a number." / "Enter a whole number, 0 or more." / "The maximum is below the minimum." | A rule field is wrong | Fix it. |
| "Each choice must be a number." / "Each choice must be true or false." | A choice does not fit the type | Fix it. |
| "This is not valid JSON." | The JSON Schema is not JSON | Fix it. |
| "The JSON Schema is not valid: {message}. Only local references (#/$defs/...) are allowed." | The schema is refused | Fix it. |
| "This rule would make 3 stored values invalid. Change those values first." | Stored values would break | Change those values first. |
| A message from the service that names another key | `.` counts as `:` and the name clashes with that key | Choose another name. |
| "{field}: {message}" in the list "There is 1 problem" | Which field the problem belongs to | Fix the field. |

### Shared grants

"This role already has shared access to this key and scope." and the field messages are in section 12. "The inherited value could not be checked." is in section 9.

### Registry

| Message | What it means | What to do |
|---|---|---|
| "Keycloak could not be read. The registry was not changed." | The sync could not reach Keycloak | Check Keycloak, then the next run works. |
| "The run would have deactivated too many entries at once, so nothing was changed. Check Keycloak, then ask a platform administrator." | A safety stop | Check Keycloak; ask a platform administrator. |
| "Keycloak returned no entries, so nothing was changed. Check Keycloak and the sync settings." | An empty answer | Check Keycloak and the sync settings. |
| "Keycloak returned two entries for the same thing, so nothing was changed. Remove the duplicate in Keycloak." | A duplicate in Keycloak | Remove the duplicate. |
| "Two service accounts claim the same tenant and application, so nothing was changed. Correct this in Keycloak." | Two clients for one pair | Correct it in Keycloak. |
| "The sync failed (code {code})." | Another failure | Give the code to a platform administrator. |

The list "Entries the sync did not apply" has lines like "Service account billing-beta: a manual entry takes precedence." The reasons: "a manual tenant already uses this alias.",
"the manual tenant for this organization has another alias.", "its application was deactivated by hand.", "its tenant was deactivated by hand.",
"the manual entry with this client id belongs to another tenant or application.", "another manual service account already serves this tenant and application.",
"a manual entry takes precedence.", and "not applied (code {code})."

---

## 16. Step by step: common jobs

The examples use these names: tenant `Acme`, application `Billing`, key `Billing.InvoiceDueDays` (a number). Use your own names. Try new things in a
development environment first.

### 16.1 Change a value for one pair

**Who: an administrator, or an editor of the pair. Where: Settings.**

1. Open "Settings". Administrators: choose "Tenant" and "Application". Editors: choose the pair in "Selection" (if there is a list).
2. Type the key name in "Search key names". Choose "Open" on the row.
3. In "Change at", choose "Pair: Acme / Billing" (editors: it is the only choice).
4. Type the new value in the box. If you like, write a note.
5. Choose "Save to pair: Acme / Billing". The toast says "Saved. Running applications pick it up within a few seconds."
6. Check: the table (or the panel) shows the new value as "Used now" or "Your value".

### 16.2 Set a tenant-wide default

**Who: an administrator.**

1. In "Settings", choose the tenant and an application and open the key.
2. In "Change at", choose "Tenant-wide: Acme". The panel says how many pairs it reaches. If this pair has its own value, it says that the pair keeps it.
3. Type the value and choose "Save to tenant-wide: Acme".
4. A question "Change Billing.InvoiceDueDays for tenant-wide: Acme?" shows the reach ("This reaches 2 pairs in dev."). Confirm with "Save to tenant-wide: Acme".
5. Every pair of Acme that has no own value now uses it. Pairs with their own pair value keep that value.

### 16.3 Turn a feature flag on for one tenant

A feature flag is a key of type boolean. Here: `Features.NewCheckout`.

1. Make sure the key exists (section 11): type "boolean". If editors should do it, switch on "Editors may change this key".
2. In "Settings", choose the tenant and an application and open the key.
3. In "Change at", choose "Tenant-wide: Acme".
4. Choose "On" and "Save to tenant-wide: Acme". Confirm the question.
5. Only Acme uses "On". Other tenants keep the value of a higher scope (for example Global "Off"). Check: choose another tenant: the key shows its own value or "No value".

### 16.4 Undo a change

**Who: anyone who may change the value. Where: History.**

1. Open "History". Narrow the list with "Key" or "Find a key", or with the Selection.
2. Find the change by its time, person and note. Choose "Undo this change" (the whole change) or "Undo this setting" (one part).
3. Read the preview. Check the "Now" column and "Changed since": the undo replaces the **current** value.
4. Choose "Undo 1 setting in dev". The toast says "Undone. A new change was recorded." Choose "View in history" to see it.

### 16.5 Give an editor access to one key (shared grant)

**Who: an administrator, then the person who holds the role.**

1. Check the Keycloak role of the person (a client role such as "shared-editors / global-config-editor"). Setting up roles: [Keycloak guide](keycloak-guide.md).
2. In "Key definitions", make sure the key has "Editors may change this key" switched on.
3. In "Shared grants", under "New shared access": find and choose the key, choose "Application-wide" and the application, choose "Client role",
   fill in "Client id" and "Role name", and choose "Add access". The toast says "Shared access added."
4. The person signs in (or reloads). They see "Settings shared with you" and the key with the scope "Application-wide: Billing".
   They can change the value for that scope only. A change reaches every pair that uses the application and has no more specific value.
5. To take the access away: "Shared grants", choose "Remove" on the row and "Remove access". It works from their next request.

### 16.6 Retire a key

**Who: an administrator.**

1. Check where the key is used (the applications that read it). A retired key leaves their configuration at once.
2. Open "Key definitions", find the key and open it.
3. Choose "Retire key" and read the question. Choose "Retire key".
4. The toast says "Key retired." The key is no longer in "Settings". Its values and history stay. Remove its shared grants if you like: they have no effect on a retired key.

---

## 17. Known limits

These are small things that were found and not fixed. None of them stops the work.

**What the admin UI does not do**

- The registry is for viewing only. Entries are made by the Keycloak sync. Manual entries need the API.
- There is no group-by-name view, no date or person filter in History, and no note field when you undo (the service takes no note with an undo).
- The service does not tell the admin UI whether an editor holds shared grants. The admin UI works it out from the lists it can read. If an editor
  has a grant, the choice "Values shared with you" shows up when a value at a scope that is not one of the editor's pairs is in the list.
- Sign-out does not wait for a save that is still running. It signs you out at once. Wait for the toast before you sign out.
- The role type can still be changed while "Add access" runs. This does no harm.

**Keyboard and screen readers**

- A toast that shows over a question (dialog) or over the narrow-window sheet can be used with the mouse or by touch only. Keyboard users
  cannot reach it there. This includes "View in history" while the sheet is open (below 1280 pixels). Use "History" in the menu instead. That the
  message is announced under a question was not checked with a real screen reader.
- In rare cases the focus goes to the "Open" button or to the page title when you might expect it somewhere else. The focus drops to the
  page body only when you press "Load more" at the moment a changed search removes the button.
- If you leave a setting with "View in history" and answer "Keep editing" to "Discard your changes?", the toast is gone although nothing was left. The change is in History.
- At 320 pixels, a visible toast covers the bottom of the sheet until it goes.
- When "Load more" returns no more entries, nothing is announced.

**Reading and the connection**

- While a changed search is read, the old rows stay and the table is not marked busy. The only sign is the small text "Loading settings".
- Only the setting panel shows a paused state that asks you to check your connection. Other lists show their loading text under the offline banner until the connection is back.
- In one browser engine (WebKit) the address may stay at /history after two quick Back presses during a save. It is a rare timing case.

**Odd texts seen while writing this manual (not changed)**

- The question before a save at a shared scope says "This reaches 1 pairs in dev." when the reach is one pair, and the reach line of the panel says (1 pairs) in the same way. The text has no singular form.
- A pair editor who opens a selection that is not theirs sees "Showing 0" with a "Load more" button below "No settings for this selection. Choose one of your own pairs above."

**Not checked**

- A real screen reader, a real touch device, and real Firefox and Safari. All checks of the admin UI ran in Chromium-based browsers (and
  the automated tests also in Playwright's Firefox and WebKit).
- A full 30 minutes of use without a new sign-in. A shortened run of 13 minutes had no new sign-in and no error.
- The wording and focus of some late changes was not reviewed again by the designer, for example "Loaded.", "Pending changes discarded.", "Their version is shown.", and the two texts that start with Still saving and Still removing.

More technical detail for developers: [docs/admin-ui/known-issues.md](../admin-ui/known-issues.md).

---

## 18. What was checked and what was not

Checked on 2026-12-06 at commit `f0003c3` of this repository, with a QA recheck at commit `b3c268d`, by walking the screens in a real browser (Microsoft Edge, driven by a script):

- **Mock mode** (the admin UI with made-up data, no Keycloak): every screen as administrator, as a pair editor, as a shared access editor and as an
  editor who also holds a shared grant. This covered the Selection, the table in each kind of view, the scope filter, search, the panel, every value editor
  (text, choice list, number, on/off, list, JSON, empty), pending changes, Save all, removal, History with its filters, undo with its preview, key definitions
  (create, edit, retire), shared grants, the registry tabs, the user menu, the color mode, the keyboard (Tab, Escape, Alt+T), narrow windows (the panel as a sheet at 1279, 1100, 800, 700 and 500 pixels, beside the list at 1440 pixels, the menu at 900 and 320 pixels) and the sign-out question.
- **Real sign-in** on the local stack at http://localhost:4200 with the dev realm:
  - `admin-user`: sign-in, the Selection, a global default, a tenant-wide value, a pair value, a feature flag, removal with which value will apply, a conflict from two browsers
    ("Keep mine and save again", "Use the current value", and the same in the pending changes page), pending changes with Save all, History with the key and scope filters,
    single and group undo, "Copy change id" (toast "Change id copied."), "View in history", key definitions (create a number, a boolean, a text and a text with allowed choices; change of type; retire; "Show retired"), a group of two new values saved with Save all and then undone as a group, shared grants (add, the duplicate message, the removal question), the registry tabs, and sign-out with a pending change.
  - `editor-acme` (organization claims ON): the editor's list, a pair value of a choice-list key, "Remove my value" and its question, History, the message for a selection that is not theirs, "No access" on an administrator page, offline banner.
  - `shared-user` (organization claims ON): the shared list, the panel, the question before a save, pending changes, a save at the granted scope.
  - "Your session ended" was checked by ending the Keycloak session of `admin-user` (through the Keycloak sign-out page) with one pending change and waiting about 6 minutes for the access token to run out. The page showed "Your session ended", "Sign in again to continue.", "Your 1 pending change is kept on this device until you sign in or sign out.", and the two buttons "Sign in again" and "Sign out and discard changes". After "Sign in again" and a new sign-in as the same user, the header showed "Pending (1)".
- The organization claims were turned back OFF afterwards ("Organization claims: OFF (default)").
- Test data has names that start with "Manual.". At the end, the shared grant was removed and the six test keys (`Manual.Flag`, `Manual.Num`, `Manual.Pick`, `Manual.Text`, `Manual.GroupA`, `Manual.GroupB`) were retired. A retired key keeps its values and history, so those stay in the service, and in "Registry" and "History" you may still see the test entries.
- All links in the manuals of this folder were checked (see the commit).

**Not tested:**

- The production look of the band ("Changes here reach live applications within seconds.") and the warning "Warning: this page is set up for {configured} but the service reports {reported}. Treat it as production." Mock mode always reports `dev`.
- The messages that need a failing service: "Service unavailable" (also with seconds), "Something went wrong", "Checking the value took too long. Try again." and the undo message that says the service did not answer.
- Registry sync errors and the conflict reasons of the list "Entries the sync did not apply" (only one conflict, "a manual entry takes precedence.", was seen, in mock mode).
- The page "The application is not set up", "Sign-in did not work" and "You are signed out" (the pages exist in the texts but were not opened).
- A value above the size limits, JSON that fails a JSON Schema, and the check that a rule would make stored values invalid in the real service (seen in mock mode; the message texts are copied from the texts file).
- That pending changes are discarded when **another** user signs in after "Your session ended" (only the same-user case was run here; the other case was checked in an earlier round, see [known-issues.md](../admin-ui/known-issues.md)).
- The text "You cannot undo this change as a group with your access." (it did not come up). An undo made by an editor (editors only looked at History). "Some parts of this change are outside your access. You can undo single settings you can edit." was seen as shared-user and in mock mode, but no undo was run on it.
- A browser zoom of 200% (only the same narrow widths were tried).
