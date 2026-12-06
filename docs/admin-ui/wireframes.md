# Admin UI wireframes (low fidelity, Direction A "Scope ladder workspace")

- Status: Accepted (owner answers 2026-12-04, ADR-0005); wording and layout details may still be refined during implementation
- Date: 2026-12-04
- Amended after the design review: text marked [DR] is Accepted (Delivery Lead, 2026-12-04, restoring the accepted check 8a).
- Content is sanitized sample data (tenants Acme and Beta, application Billing). Values are not real.
- Legend for scope glyphs (always with text): `[P]` pair, `[T]` tenant-wide, `[A]` application-wide, `[G]` global. `*` marks the winning value. `~~x~~` is a shadowed value.

## W1 Settings workspace, administrator, context Acme / Billing (desktop)

```
+==========================================================================================+
| PRODUCTION  - changes here reach live applications within seconds                         |
+==========================================================================================+
| Configuration   Tenant [Acme       v]  Application [Billing   v]     Pending (0)   R.Admin v |
+----------+-------------------------------------------------------------------------------+
| Settings |  Settings for Acme / Billing                                                  |
| History  |  [Search key names...            ]  Scope [All v]                              |
|----------|  Showing 50 of 312                                                            |
| ADMIN    |  +-------------------------+--------+-------------------+-------------+-----+ |
| Key defs |  | Key                     | Type   | Effective value   | Ladder      |     | |
| Grants   |  +-------------------------+--------+-------------------+-------------+-----+ |
| Registry |  | Billing.InvoiceDueDays  | number | 45                | P* T  A  G  |Open | |
|          |  | Billing.Currencies      | list   | EUR, USD (2)      | P  T  A* G  |Open | |
|          |  | Billing.RetryPolicy     | json   | {"maxAttempts":3..| P  T  A  G* |Open | |
|          |  | Features.NewCheckout    | boolean| On                | P  T* A  G  |Open | |
|          |  | Mail.FromAddress        | text   | billing@acme.exa..| P  T  A  G* |Open | |
|          |  +-------------------------+--------+-------------------+-------------+-----+ |
|          |  [Load 50 more]                                                               |
+----------+-------------------------------------------------------------------------------+
```
Notes
- Ladder cells: filled cell = value set at that scope; `*` + bold border = winner; empty outline = not set. Each cell has an accessible name, e.g. "Tenant-wide: set, overridden".
- [DR] The band and the header stay at the top while the page scrolls. The open row has a muted background and an accent bar on the left. "Group by name" is not in v1. The Scope filter is for administrators only. The Tenant and Application selects are shown only on Settings and History.
- The source column is merged into the ladder for administrators; editors get a text "Source" column instead (W3).

## W2 Setting panel, administrator, editing at tenant-wide

```
+--------------------------------------------- Billing.InvoiceDueDays --------- [x] -+
| number  |  User-editable: yes                                                       |
| Rules: required, 1 to 120                                                           |
|                                                                                     |
| Where the value comes from for Acme / Billing                                      |
|  [P] Pair  Acme / Billing           45     v12   * used        [Edit] [Remove]      |
|  [T] Tenant-wide  Acme              ~~30~~ v9    overridden    [Edit] [Remove]      |
|  [A] Application-wide  Billing      not set                    [Add value]          |
|  [G] Global                         ~~14~~ v3    overridden    [Edit] [Remove]      |
|                                                                                     |
| Change at:  ( ) Pair  Acme / Billing                                                |
|             (o) Tenant-wide  Acme                                                   |
|             ( ) Application-wide  Billing                                           |
|             ( ) Global                                                              |
| Value  [ 35        ]   1 to 120                                                     |
|                                                                                     |
| ! Acme / Billing will keep using its pair value (45). This change reaches the       |
|   other applications of Acme (5 pairs).                                             |
|                                                                                     |
| [Save to tenant-wide: Acme]   [Add to pending changes]   [Cancel]                   |
|-------------------------------------------------------------------------------------|
| Recent history                                                                      |
|  2026-12-03 14:10  j.doe   Pair Acme / Billing   30 -> 45     [Undo this setting]  |
|  2026-11-28 09:02  r.admin Tenant-wide Acme      (none) -> 30  [Undo this setting]  |
|  [Open full history for this key]                                                   |
+-------------------------------------------------------------------------------------+
```

[DR] Note on W2: the per-rung [Edit], [Remove] and [Add value] buttons are not built. The "Change at" group chooses the scope, and one remove button below the editor names it ("Remove value at tenant-wide: Acme"). In the wide layout the panel is not modal: Tab can leave it, and Escape closes it.

## W3 Settings workspace, pair editor (collapsed ladder)

```
| TEST                                                                                     |
| Configuration   Selection [Acme / Billing v]                      Pending (1)   J.Doe v  |
|  Settings you can edit for Acme / Billing                                                 |
|  [Search key names...]                                    Showing 3                       |
|  | Key                    | Type    | Value      | Source                     |      |    |
|  | Billing.InvoiceDueDays | number  | 45         | Your value                 | Open |    |
|  | Features.NewCheckout   | boolean | On         | Inherited (tenant-wide)    | Open |    |
|  | Mail.FromAddress       | text    | billing@.. | Inherited (global)         | Open |    |
```
No total, no ladder, no hint about keys the editor cannot edit.

[DR] Editors have one "Selection" control: their own pairs, plus "Values shared with you" when they hold shared grants. With one pair and no grants the pair is plain text. Editors have no Scope filter.

## W4 Setting panel, pair editor, inherited value

```
+------------------------------------------- Features.NewCheckout -------- [x] -+
| boolean                                                                       |
| Used now:  On   inherited from tenant-wide                                    |
| You can change the value for Acme / Billing only. A value here replaces it.   |
|                                                                               |
| Your value for Acme / Billing:   ( ) On   ( ) Off      (nothing chosen yet)   |
|                                                                               |
| [Save for Acme / Billing]   [Add to pending changes]   [Cancel]               |
+-------------------------------------------------------------------------------+
```
[DR] When the editor already has an own value, a "Remove my value" button appears with the confirm "Remove your value?" and the text "Acme / Billing will use 45 from tenant-wide." (value and source from `fallback`)

## W5 Shared editor home (no tenant or application needed)

```
| PRODUCTION                                                                    |
| Configuration                                              Pending (0)  K.Lee v |
|  Settings shared with you                                                     |
|  | Key                  | Scope                       | Value | Version |     |
|  | Features.NewCheckout | [A] Application-wide Billing | Off   | v18     |Open |
|                                                                               |
|  A change here reaches every tenant that uses Billing and has no own value.   |
```
Shared editors do not get a context switcher: their grants are fixed scopes. If the value does not exist yet, they can create it: without a context, `creatableScopes` lists their own grant scopes (G5 resolved).

## W6 Pending changes review

```
+-------------------------------- Review pending changes (3 of 100) ------------------+
| PRODUCTION                                                                          |
| Key                    Scope                     Change            Before -> After   |
| Billing.InvoiceDueDays [P] Acme / Billing        Update            45 -> 60  [Edit][x]|
| Mail.FromAddress       [T] Acme                  Create  (shared)  - -> billing@acme..|
| Features.NewCheckout   [P] Acme / Billing        Remove            On -> inherited    |
|                                                                                     |
| 1 change reaches a shared scope (Acme, 6 pairs).                                    |
| Note (optional)  [Raise due days for Q1 invoicing                         ]          |
|                                                                                     |
| [Save all 3 changes]   [Keep editing]   [Discard all]                               |
+-------------------------------------------------------------------------------------+
```
Failure state: top summary "Nothing was saved. 1 change needs attention." The row is marked with the error text under it and a link "Go to change"; the other rows stay.

[DR] Success state: the list empties and focus moves to the line "Saved 3 changes." with the link "Back to Settings". A conflict (409) is said once, in the conflict block of its row.

## W7 Conflict (409) inside the panel

```
| ! Someone saved this value while you were editing.                         |
|   Now:   60   (version 41, saved after you opened it)                      |
|   Yours: 45                                                                |
|   [Keep mine and save again]   [Use the current value]                     |
```
"Keep mine and save again" re-sends with expectedVersion 41. Focus moves to the message heading.

## W8 History

```
| History                         Key [All keys      v]  Scope [All v]                        |
| History is kept for 2 years. Times are local (UTC+1).                                       |
|---------------------------------------------------------------------------------------------|
| 2026-12-03 14:10  j.doe   Edit   "Raise due days for Q1 invoicing"                           |
|   Billing.InvoiceDueDays  [P] Acme / Billing   30 -> 45                  [Undo this setting] |
|   Mail.FromAddress        [T] Acme             (none) -> billing@acme..  [Undo this setting] |
|   [Undo this change]                                                                         |
|---------------------------------------------------------------------------------------------|
| 2026-11-30 08:45  (not shown)   Edit                                                         |
|   Features.NewCheckout    [P] Acme / Billing   Off -> On                 [Undo this setting] |
|   i Some parts of this change are outside your access. You can undo single settings         |
|     you can edit.                                                                            |
|---------------------------------------------------------------------------------------------|
| [Load older]                                                                                 |
```

## W9 Rollback preview dialog (group)

```
+------------------------------- Undo change of 2026-12-03 14:10 ----------------------------+
| [PRODUCTION]                                                                               |
| Key                    Scope              Before change   Now        After undo   Action  |
| Billing.InvoiceDueDays [P] Acme / Billing 30              60 !       30           Update  |
| Mail.FromAddress       [T] Acme           not set         billing@.. not set      Remove  |
|                                                                                            |
| ! Billing.InvoiceDueDays changed since (45 -> 60). Undo will replace 60 with 30.           |
|                                                                                            |
| [Undo 2 settings in PRODUCTION]   [Cancel]                                                 |
+--------------------------------------------------------------------------------------------+
```
[DR] The environment is a colored chip written like the band. There is no note field: the API takes none with an undo.

Not eligible: the dialog is not opened; the entry shows the reason text instead of the button.

## W10 Key definition editor (administrator)

```
| New key definition                                                            |
| Name  [Billing.LateFeePercent          ]  Letters, digits, _ and -, parts    |
|                                           separated by . or :                |
| Type  (o) number ( ) text ( ) boolean ( ) list ( ) json                       |
| Rules [x] Required  [ ] Allow empty (null)  Min [0  ]  Max [25 ]              |
| Allowed choices  [                         ] (optional, one per line)         |
| [x] Editors may change this key (user-editable)                               |
|     Editors and shared grants can change this key only when this is on.       |
| [Create key]  [Cancel]                                                        |
```

## W11 Session ended page

```
+------------------------------ Your session ended ---------------------------+
| Sign in again to continue. Your 3 pending changes are kept on this device     |
| until you sign in or sign out.                                               |
| [Sign in again]   [Sign out and discard changes]                             |
+------------------------------------------------------------------------------+
```

## W12 Narrow screen (below 1024 px)

```
| PRODUCTION                       |
| [=] Configuration  Pending (1)   |
| Tenant [Acme v]                  |
| Application [Billing v]          |
| [Search key names...]            |
| Billing.          | 45  Your value|
| InvoiceDueDays    |               |
| Features.         | On  Inherited |
| NewCheckout       | (tenant-wide) |
```
[DR] The key name is the button that opens the panel; the key column stays in place when the table scrolls sideways. The panel opens as a full-screen sheet that repeats the environment at its top; the ladder becomes a vertical list. The band stays at the top while the page scrolls.
