# Admin UI design brief

- Status: Accepted (2026-12-04, project owner; Direction A with a simpler editor view; light and dark mode; see ADR-0005 "Owner answers")
- Date: 2026-12-04
- Author: UX/UI designer (discovery, no implementation)
- Inputs: docs/02-admin-ui.md, docs/01-configuration-api.md, docs/04-keycloak-setup.md, ADR-0001 to ADR-0004, openapi/v1.yaml, openapi/examples/*.json, docs/keycloak/README.md, docs/keycloak/realm-fixture.json, README.md, and a read of `src/ConfigurationService.Api/Endpoints/AdminEndpoints.cs` to confirm route behavior.
- Companion drafts: screen-inventory-and-flows.md, wireframes.md, copy-and-error-messages.md, api-gaps.md, acceptance-checks.md, owner-questions.md.

## 1. Evidence and assumptions

Observed (from the repository):
- Three human principal types: platform administrator, pair editor, shared editor (`GET /v1/admin/me`). Capabilities are coarse; per-value `actions` and per-key `creatableScopes` on `GET /v1/admin/settings` are the fine-grained permission signal.
- Four scopes resolve per key in this order: pair (application and tenant) > tenant-wide > application-wide > global.
- Visibility equals the edit set for non-administrators. Hidden keys must not be inferable from lists, counts, search, history or rollback previews.
- Saves are change sets of up to 100 operations, atomic, with optimistic concurrency (`expectedVersion`, 409 `stale_version`).
- Rollback is preview then commit with expected versions; a partially visible change set is listed but not eligible for group rollback (generic reason). Single-key rollback of a visible key from such a set is allowed.
- Access tokens live 5 minutes (Q12). The UI client is public, PKCE S256, redirect `http://localhost:4200/*` in the fixture, optional client scope `organization`.
- English only. Settings are non-secret by policy (secrets live in Azure Key Vault).

Assumptions (not tested with users; nobody has been interviewed):
- A1. Users are a small group of internal engineers and operations staff, on desktop or laptop browsers. Pair editors may be less technical (customer success or tenant operations).
- A2. The number of keys is in the hundreds, not thousands (ADR-0004 says "a few hundred rows at most"). Tenants and applications are tens, not thousands.
- A3. Most edits are single-key changes at the pair scope. Grouped saves are less frequent but higher risk (feature rollouts, migrations).
- A4. Administrators switch tenants often; editors usually work in one pair.
- A5. Mistakes at a shared scope (global, application-wide, tenant-wide) are the costliest because they reach many running applications within about 5 seconds.

## 2. Users and their main tasks

| User | Main tasks | What they need to see | Frequency (assumed) |
|---|---|---|---|
| Platform administrator | Set and override values at any scope; define keys and validation; mark keys user-editable; grant shared roles; inspect history and roll back; check the registry and the Keycloak sync | All scopes side by side for a key, which scope wins for a chosen pair, how many pairs a shared-scope change reaches, full history with actor and note | Daily to weekly |
| Pair editor | Change user-editable values for their application and tenant; remove their override to go back to the inherited value; undo their own recent changes | Only their editable keys, the effective value and where it comes from (Q5 A), constraints, history of their keys | Weekly to monthly |
| Shared editor | Change one granted key at one shared scope (for example `Features.NewCheckout` at application-wide `billing`) | The granted key and scope only, clear statement of the reach of a shared-scope change | Rare |

## 3. Risky moments and how the design answers them

| Risk | What can go wrong | Design answer |
|---|---|---|
| Saving at the wrong scope | An administrator meant to override for Acme / Billing but saved global; every tenant changes within seconds | The target scope is a required, explicit choice (never inferred from the row). The Save button names the scope ("Save to tenant-wide: Acme"). A shared-scope save shows a reach line ("Reaches 14 running pairs") and a confirm step. The environment is visible on every screen. |
| Saving at a scope that does not win | Admin edits the global value while a tenant-wide value overrides it for the current pair, then wonders why nothing changed | The scope ladder shows the winning rung. When the chosen target is below the winner, show "Acme / Billing will keep using the tenant-wide value. This change reaches other pairs only." |
| Inherited values | An editor thinks a value is theirs and "edits" it, which actually creates an override; or deletes an override not knowing what comes back | Every value carries a source label (Own value / Inherited from tenant-wide / ...). Creating an override is an explicit "Override for this pair" action. Removing reads "Remove override (go back to inherited value)" and states what comes back where the API allows (see api-gaps.md G6). |
| Explicit null versus absent | A nullable key set to null is not the same as "not set" (ADR-0001) | Distinct controls: "Set to empty (null)" for nullable keys only, and "Remove value" which means inherit. Booleans use a two-option control (On/Off), never a checkbox, because "not set" is a third state. |
| Concurrent edit (409) | Someone saved first; a naive retry overwrites their change | Keep the user's input. Show which operation conflicted, fetch the current value, show "Theirs (now)" next to "Yours", let the user choose "Use the current value" or "Keep mine and save again" (re-based on the new version). Never silently retry. |
| Grouped saves | A batch fails on one item and the user does not realize nothing was saved | Pending changes tray. On failure: "Nothing was saved" headline, each failing item marked with the reason, other items kept. Success announces the count and revision once. Max 100 operations, shown as a counter. |
| Single and group rollback with hidden keys | An editor learns about hidden keys from a rollback preview or error | Use only what the API returns. A partially visible change set shows the visible operations and a fixed generic sentence. No counts, no "N hidden changes", no actor or note (the API withholds them). Offer "Undo this setting only" for each visible operation. |
| Rollback after later edits (Q7 B) | The restored value overwrites a newer, wanted change | The preview shows three values per item: value before the change, value now, value after restore, and marks items where "now" differs from the change's "after" state ("Changed since"). Commit sends the previewed versions; a 409 forces a new preview. |
| Editing JSON | Invalid JSON, property names that break the .NET client (empty, contains `:`, duplicates ignoring case), schema violations | A plain monospace JSON editor with Format, line and column for parse errors, a local check for the three property-name rules, and server errors mapped to the JSON pointer. The server result is authoritative. |
| Editing lists | Element type mismatch, empty items, reordering by drag only | One row per item, typed by `elementType`, Add/Remove/Move up/Move down buttons, an optional "Edit as text, one item per line" mode for text lists, counter "12 of 1000 items". |
| Session expiry with unsaved input | A 5-minute token and a re-login redirect lose a long draft | Refresh the token silently before calls. If the session truly ended, keep the drafts and the pending tray, show a "Sign in again" dialog; restore drafts only for the same user and environment, clear them on sign-out or user change. |
| Wrong environment | Editing production thinking it is test | Persistent environment band with the name from `/v1/admin/me`, colored by environment kind (owner answer Q4 A: production red, test amber, development gray; kind from the UI runtime configuration, ADR-0005). The environment name also appears in the confirm dialogs and the browser tab title. |

## 4. Reference research (proportional; from prior knowledge, not re-checked online in this session)

| Reference | Domain | What works | What falls short | Principle to adapt |
|---|---|---|---|---|
| VS Code Settings editor | Direct (layered settings: default, user, workspace, folder) | Scope tabs; "Modified in: Workspace" note on each setting; "Reset setting"; search; JSON escape hatch | The scope you write to is a tab, easy to miss; no preview of reach | Show where a value is also set and which layer wins, on the setting itself |
| Browser DevTools "Styles" and "Computed" panes | Cross-domain (CSS cascade) | Overridden declarations are struck through; every value links to its source; the winning value is obvious | Dense for newcomers | The scope ladder: show all layers top to bottom, mark the winner, strike through the shadowed ones |
| Feature-flag consoles (for example LaunchDarkly) | Direct (runtime configuration with environments) | Strong environment identity; change history with diffs; confirmation that names the environment; optional comment on save | Many screens built for marketing targeting, not for scope hierarchies | Name the environment and the reach in every confirm step; keep a short note with each change |
| Cloud key-value configuration stores (for example Azure App Configuration) | Direct | Flat key list with label filters; revision history and restore of a point in time | Restore shows little about what will be overwritten | Rollback must preview current versus restored per item |
| Code review "pending review" (for example GitHub batch review comments) | Cross-domain (grouped submission) | Draft comments collect in a visible tray and are submitted together; count visible at all times | Drafts can be forgotten | A pending-changes tray with a count in the header, a warning on navigation away, and one Save for the group |

Not available: real users, analytics, support tickets, an existing HLG design system or brand assets. If an HLG design system exists, it should replace the visual tokens in section 6 while keeping the interaction rules.

## 5. Visual and interaction directions

### Direction A: "Scope ladder workspace" (recommended)
- Hierarchy: a dense table of keys for the chosen context (tenant and application). Each row shows the effective value and a compact four-cell ladder (Pair, Tenant, App, Global) with the winning cell filled and the shadowed cells outlined. Selecting a row opens a side panel with the full ladder, the editor and the key's history.
- Navigation: left rail (Settings, History, and for administrators Key definitions, Shared grants, Registry); context switcher in the top bar.
- Density: high, monospace values, 32 px rows on desktop.
- Interaction: edit in the side panel; "Save now" or "Add to pending changes"; pending tray docked at the bottom.
- For editors the ladder collapses to two lines: "Your value" and "Inherited from ..." because they only edit one scope.
- Tradeoffs: best for administrators comparing scopes and for spotting overrides; needs care to stay readable for occasional editors (solved by the role-adaptive collapse).

### Direction B: "Settings form by context"
- Hierarchy: pick tenant and application first, then a long form grouped by name prefix (`Billing`, `Mail`, `Features`), one card per key, like an operating-system settings page.
- Density: low to medium; friendly for occasional editors.
- Interaction: inline editing; a "Save to ..." segmented control per key.
- Tradeoffs: easy for pair editors; weak for administrators (no side-by-side scopes, poor for "where is this overridden?"); long scrolling with hundreds of keys.

### Direction C: "Change request"
- Hierarchy: every edit goes into a draft change set; a dedicated "Review and save" page shows a diff of all drafts with scope and reach; history is a timeline of change requests.
- Interaction: two steps for every save, like a code review.
- Tradeoffs: the safest for shared scopes, but slows the common single pair edit and fights the requirement "save valid changes immediately".

### Recommendation
Direction A, with two borrowings: the prefix grouping of B as an optional "Group by name" toggle, and the review page of C as the pending-changes review (used only for grouped saves and for any shared-scope change). This keeps quick pair edits to one step and makes the risky saves deliberate.

## 6. Visual language (Direction A)

Purpose first; no hero areas, gradients, stock images or decorative cards.
- Typography: a system UI sans-serif for text, a monospace for key names and values (keys are code identifiers, and alignment of values matters). Key names use the monospace with the last segment in bold (`Billing.` **`InvoiceDueDays`**) to aid scanning.
- Scope identity: four fixed scope tokens, each with a short text label and a glyph so color is never the only signal: Pair (filled square), Tenant (half square), App (outline square), Global (circle outline). Colors are muted and pass 3:1 against the background for the glyph, text labels pass 4.5:1.
- Environment band: a 32 px full-width band above the top bar with the environment name in text (for example "PRODUCTION"), colored by kind (owner answer Q4 A).
- States: values that are inherited use regular weight with a source label; own values use medium weight; shadowed values are shown with a strike-through and the label "Overridden by tenant-wide" (text, not only the strike).
- Icons: Lucide, always with a visible text label or an accessible name.
- Notifications: Sonner toasts only for success and background events; errors stay inline and persistent.
- Color modes (owner answer Q3 B): light and dark in version 1. Default follows the system setting; a "System / Light / Dark" choice in the user menu overrides it and is remembered in this browser (ADR-0005 "Color mode"). Both modes use the same semantic color tokens (surface, text, muted, border, focus, scope tokens, status colors, environment band colors), each pair checked for contrast. Dark mode uses dark gray surfaces (not pure black) and slightly desaturated scope and status colors so they keep 3:1 against the surface.
- Look (owner answer Q2 A): neutral and clean; product name "Configuration" in text; a slot for a logo, empty for now.
- Spacing: 4 px base grid; 32 px table rows; 40 px minimum control height for primary actions; 24 px minimum target for any control (WCAG 2.2 2.5.8).

## 7. Accessibility requirements (WCAG 2.2 AA)

- Keyboard: every action reachable by keyboard in a logical order; the settings table is a normal HTML table with a row header per key (no ARIA grid unless arrow-key navigation is added; if added, follow the grid pattern fully). The side panel opens on Enter and returns focus to the row on close. Escape closes panels and dialogs. A "Skip to settings table" link.
- Focus: a visible focus ring of at least 2 px with 3:1 contrast against adjacent colors (2.4.11, 2.4.13), never hidden under the sticky pending tray or top bar (2.4.11 Focus Not Obscured).
- Labels: every input has a visible label; key name, type and scope are part of the accessible name of edit controls ("Value for Billing.InvoiceDueDays, pair scope Acme / Billing"). Constraints are linked with `aria-describedby`.
- Errors: inline text next to the field, `aria-invalid`, plus an error summary at the top of the panel or review page with links to each field on submit. Messages say what is wrong and how to fix it. Do not rely on color or icons alone.
- Status: save progress and results announced through a polite live region; failures through an assertive one once, not repeated.
- Redundant entry (3.3.7): after a 409 or a failed group save the user's input is kept, never retyped.
- Accessible authentication (3.3.8): sign-in is Keycloak's page; do not block password managers or paste in any UI field.
- Dragging (2.5.7): list reorder has Move up/Move down buttons.
- Reduced motion: no animated transitions beyond 150 ms fades; respect `prefers-reduced-motion`.
- Contrast: text 4.5:1, large text and UI parts 3:1, in every state including disabled-looking read-only cells.
- Zoom and reflow: usable at 200 % zoom; at 320 CSS px width the content reflows (tables scroll horizontally inside their own region with the key column fixed).
- Language: `lang="en"`; times shown in local time with the exact UTC time on hover and focus (owner answer Q9 A).
- RTL: not required (English only).

## 8. Responsive behavior

- Desktop (1280 px and up): rail, table and side panel side by side.
- Laptop (1024 to 1279 px): side panel overlays the table at 480 px wide.
- Tablet and phone (below 1024 px): rail becomes a menu button; side panel becomes a full-screen sheet; the ladder becomes a vertical list. Editing works, but the main target is desktop and laptop (owner answer Q1 A); 200 % zoom and narrow windows must still work.

## 9. Not tested

No usability testing has been done. The directions, copy and flows are hypotheses. Suggested first test: five sessions (two administrators, two pair editors, one shared editor) with clickable wireframes and the three fixture principals, tasks: "override a value for Acme only", "make Billing use the global value again", "undo yesterday's grouped change".
