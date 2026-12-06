# Admin UI design acceptance checks (for QA and design review)

- Status: Accepted (owner answers 2026-12-04, ADR-0005); wording and layout details may still be refined during implementation
- Date: 2026-12-04
- Amended after the design review: text marked [DR] is Accepted (Delivery Lead, 2026-12-04, restoring the accepted check 8a).
- These are observable checks that extend docs/02-admin-ui.md "Integration and verification" items 1 to 5. Run each with the three fixture principals (administrator.json, pair-editor.json, shared-editor.json) during UI development, and later with real tokens.

## A. Context, scope and inheritance
1. The environment name from `/v1/admin/me` is visible on every screen, in every confirm dialog for a save or undo, and in the browser tab title.
2. In context Acme / Billing an administrator sees, for one key set at all four scopes, all four ladder rungs, with the pair value marked as used and the other three marked "overridden" in text.
3. Removing the pair value moves the "used" mark to tenant-wide after refetch, and the source label changes. Before the removal, the confirm dialog shows the value and source from `fallback` ("Acme / Billing will use 45 from tenant-wide"), or "will have no value" when `fallback` is null (owner answer Q6 A).
4. The Save button always names the target scope and its tenant or application ("Save to tenant-wide: Acme"). There is no Save button without a scope name. [DR] The remove buttons name the scope too ("Remove value at tenant-wide: Acme", "Add removal at tenant-wide: Acme to pending changes"); an editor on their own pair sees "Remove my value".
5. Saving at tenant-wide, application-wide or global asks for confirmation that names the reach. Saving at the pair scope does not.
6. When the target scope is below the winning scope for the current pair, a warning says that this pair will not change.
7. A pair editor sees only their editable keys, no ladder, no total count, and a source label "Your value" or "Inherited ({scope})".
8. A shared editor sees only the granted key at the granted scope, with no tenant or application switcher, and can create the value when it does not exist yet (`creatableScopes` without context).
8a. [DR] Editors get one "Selection" control: their own pairs from `/v1/admin/me` `pairs`, shown as "Acme / Billing", plus "Values shared with you" (the view without a tenant and application) when they hold shared grants. They start in their first pair. An editor with one pair and no shared grants sees the pair as plain text, with no select. Shared editors have no switcher. Administrators have two selects (tenant, application), each with "All". The switcher is shown only on Settings and History.
9. After switching tenant, the table, panel and history never show data of the previous tenant (cache keyed by context).
10. After signing out and signing in as another user, no data of the first user is shown at any moment, including the pending tray and drafts.

## B. Types and validation
11. text, number, boolean, list and json each have their editor; boolean has a "not set" state distinct from Off.
12. Constraints (required, range, length, choices, schema) are shown before the user types.
13. A local check error appears inline next to the field, the field has `aria-invalid="true"` and the message is linked by `aria-describedby`.
14. A server 422 for `/operations/{i}/value` appears under the value field of item i, in the panel or in the pending review.
15. JSON with an empty property name, a name containing ':' or two names differing only in case is flagged before save.
16. A nullable key offers "Empty (null)" and "Remove value" as two different actions; a non-nullable key offers only "Remove value".

## C. Saves, groups and conflicts
17. A single save shows Saving..., then a success message, then refreshed data; the history panel shows the new entry.
18. Three edits added to pending changes are saved as one change set (one history entry with three operations).
19. If one item in a group fails, the headline says "Nothing was saved", the failing item is marked, and all items stay in the tray unchanged.
20. A 409 keeps the user's input, shows the current value and version, and offers "Keep mine and save again" and "Use the current value". Nothing is retried without the user's choice.
20a. A key that is opened again shows the current value and version (after a group save, an undo or another user's change), and saving it raises no false conflict. Changes added or edited while "Save all" runs stay pending.
21. A network failure during save can be retried without creating a duplicate change (same Idempotency-Key for the same body).
21a. While a save or removal of the panel runs, "Change at", the value and the note cannot be changed and keep the focus; the same change cannot be sent twice. A failure is shown even when the editor that sent the write is gone. A way out chosen meanwhile is taken after success, also after typing in the search or changing the scope filter; it names a removal as a removal.
22. The pending tray count is visible in the header on every screen; leaving the app with pending changes asks for confirmation.
22a. [DR] The environment stays in sight. From 1024 px the environment band and the header with "Pending (n)" stay at the top while the page scrolls; below 1024 px the band stays. The full-screen setting sheet repeats the environment at its top in the band colors, and confirm dialogs show it as a colored chip written like the band ("DEV", "PRODUCTION"). A focused element is never hidden under the parts that stay.
22b. [DR] After a successful "Save all", focus is on a visible line "Saved {n} changes." with a link back to Settings, and the result is announced once.

## D. History and undo
23. History shows author, local time (UTC on hover or focus), scope, and before and after for each visible operation.
24. A partially visible entry shows no actor, no note, no count of hidden items, and the fixed sentence from copy-and-error-messages.md.
25. Group undo is offered only when `rollbackEligible` is true; otherwise the reason text is shown in place of the button.
26. Undo always opens a preview first; the preview marks values that changed since the original change.
27. A 409 at undo commit shows a fresh preview; nothing is committed without a second confirmation.
28. For an editor, a mixed-permission group cannot be undone and the UI shows no hidden key name, value or count (docs/02 item 4).
29. "Undo this setting" works for a visible key from a partially visible change.

## E. Administration
30. Key definitions: create with a colliding name shows the server message on the name field; the name is read-only after creation; retire asks for confirmation.
31. Tightening a rule that would break stored values shows the count from `values_invalid` and changes nothing.
32. Shared grants: creating a grant for a key that is not user-editable shows the "no effect until" warning.
33. Registry screens show the source (Keycloak sync or Manual) and the last sync result with conflicts in plain words.

## F. Keyboard, focus and screen readers
34. Every task above can be completed with the keyboard only; Tab order follows the visual order.
35. Opening a panel or dialog moves focus into it; closing returns focus to the element that opened it; Escape closes. [DR] Dialogs and the full-screen sheet keep focus inside. The wide side panel is not modal: Tab after its last control goes to the next control after the panel (or to the header), Shift+Tab from "Close" goes back to the row's "Open" button, and the open row is marked (muted background, accent bar on the left, `aria-current="true"` on its row header).
35a. The focus is never left on the page body when the used control disappears or is disabled, also while its request runs (the button of a running request keeps it): after a save it is on the value in the panel; after a failed save, removal or retirement on the button that was used; after saving a key on "Save key", or on the error summary when a field is refused; after creating a key on its panel or the page; after a failed "Add access" on that button; after "Use the current value" on the value (pending review: the next change or the page title; key definition: "Save key"); after moving a list item on that item's button; after removing one on the neighbor's "Remove" or "Add item"; after removing shared access on the key's heading or the page title; after retiring a key on the title of the key list; after a failed "Save all" on its headline (unless the user has moved on to another field); after "Discard all" on the page title; after "Try again" on a failed read on the heading of what could not be read (remove dialog: its title); after the last "Load more" or "Load older" on the first new entry (also when it was reached with "Try again" of a failed next page, which asks for that page again and keeps the entries); during the retry of a next page on that button; after a choice in the menu of screens narrower than 1024 px on the title of the chosen page (the menu closes on every navigation and Back never opens it again); after leaving the setting panel during a save, on the row's "Open" button or the new page once the save has succeeded (while it runs nothing is asked, and on failure the panel stays); after a link or result that leaves the page, on the new page; after sign-out or the end of the session on the title of that page; after cancelling sign-out on the user menu.
35b. A failed undo keeps its dialog open with the focus inside; Tab cannot leave it, and arrow keys do not reach the page behind.
36. The focus ring is always visible (at least 2 px, 3:1 contrast) and never hidden under the sticky header or the pending tray.
37. Each table row has a row header (the key name); ladder cells and icon buttons have accessible names that include key and scope.
38. The result of every action (save, removal, "Save all", discard, undo, key create, save and retire, shared access, next page, "Try again") is announced once, by a live region or by the element that takes the focus; errors are announced and remain on screen until fixed. The same failure a second time is announced again.
38a. In the pending review a conflicting value that cannot be read (no answer, or a fault) is not described as gone; "Try again" reads that item only.
39. List items can be reordered with buttons, not only by dragging.
40. Every interactive target is at least 24 by 24 CSS px; primary actions at least 40 px high.
41. At 200 % zoom and at 320 px width, no content or function is lost.
42. Text contrast at least 4.5:1, UI parts and glyphs at least 3:1, including scope glyphs and the environment band.
43. With `prefers-reduced-motion`, no slide animations play.

## G. Session
44. With a 5-minute token, a user working for 30 minutes is never interrupted while the Keycloak session is alive.
45. [DR] When the session has ended, the "Your session ended" page appears and says that the pending changes are kept on this device. After signing in as the same user in the same environment they come back; as another user they are discarded. Input that was typed but not added to pending changes is not stored.
45a. A dropped connection while the token is refreshed does not end the session: the request fails with the network message and works again when the connection is back.
46. Sign out clears cached data, drafts and the pending tray before redirecting.

## H. Light and dark mode (owner answer Q3 B)
47. With no stored choice, the UI follows the system setting; changing the system setting while the UI is open switches the mode without reload.
48. The user menu offers System, Light and Dark; the choice survives a reload and a sign-out and sign-in in the same browser.
49. No flash of the wrong mode on load (the mode is applied before the first paint).
50. Checks 36, 40, 41 and 42 pass in both modes, including the environment band, the scope glyphs, focus rings, disabled-looking read-only cells, error text and toasts.
51. Automated axe checks (component and browser) pass in both modes with zero violations, including color-contrast.
52. Windows contrast themes (`forced-colors: active`) keep focus rings, the environment band border and scope labels visible.
