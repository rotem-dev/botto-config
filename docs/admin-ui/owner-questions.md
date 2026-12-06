# Admin UI: questions for the owner

- Status: Accepted (answered by the project owner on 2026-12-04: "8 B, the rest A")
- Date: 2026-12-04
- Each question has choices and a recommendation. The owner's answer is recorded under each question. Q3 (dark mode) was answered B; every other question A. Decision record: docs/decisions/ADR-0005-admin-ui-architecture.md ("Owner answers").

Q1. Who uses the admin UI, and on which devices?
- A. Desktop and laptop only. Small screens still work, but we do not test them deeply.
- B. Desktop and tablet.
- C. Desktop, tablet and phone, all fully tested.
- Recommended: A. Settings work is careful desk work. The screens will still fit a phone, but we will test them mainly on desktop.
- Answer (2026-12-04): A. Desktop and laptop first; the UI must still work at 200 % zoom and in a narrow window.

Q2. Branding: should the UI show a company logo and company colors?
- A. No logo for now. A plain name "Configuration" and neutral colors. We leave a place for a logo.
- B. Yes. You send us the logo file and the main colors.
- Recommended: A, unless an HLG style guide already exists. If one exists, please share it and we will follow it.
- Answer (2026-12-04): A. Neutral, clean look.

Q3. Dark mode?
- A. Light mode only in the first version.
- B. Light and dark, following the computer's setting.
- Recommended: A. Dark mode doubles the color checks. We can add it later without changing screens.
- Answer (2026-12-04): B. Light and dark mode in version 1. The mode follows the computer's setting by default; a "System / Light / Dark" switch in the user menu overrides it and is remembered in this browser. Contrast and accessibility checks run in both modes.

Q4. How should the environment (dev, test, production) be shown?
- A. A colored band across the top of every page with the name in large letters (production red, test amber, dev gray).
- B. A small label in the header only.
- Recommended: A. It is the best guard against changing production by mistake.
- Answer (2026-12-04): A.

Q5. Should editors also see settings they are not allowed to change (read-only)?
- A. No. Editors see only what they can change. This is what the current rules and the API do.
- B. Yes. This needs new API rules and a new review of what may be shown.
- Recommended: A. It keeps the agreed privacy rules and needs no API change.
- Answer (2026-12-04): A.

Q6. When an editor removes their own value, may the screen show the value that will be used instead?
- A. Yes, show it ("Acme / Billing will use 30 from tenant-wide"). This needs a small API addition.
- B. No, only say "the inherited value will be used again".
- Recommended: A. Editors already see the value used now and where it comes from (your earlier decision Q5 A), so this shows nothing new in kind, and it prevents surprises.
- Answer (2026-12-04): A. Needs the `fallback` field on /v1/admin/settings (added to openapi/v1.yaml).

Q7. How should history be shown?
- A. Newest first, page by page, back to the 2-year limit.
- B. Only the last 90 days by default, with a button to show older entries.
- Recommended: A. It is simple and matches the API. We will show the line "History is kept for 2 years."
- Answer (2026-12-04): A.

Q8. Values are never secret by your rules. How should the UI treat them?
- A. Show all values in plain text, and show a short reminder on the key editor: "Do not store secrets here. Use Azure Key Vault."
- B. Hide values by default and show them on click.
- Recommended: A. Hiding values makes editing slow and suggests they are secret. The reminder keeps the rule visible.
- Answer (2026-12-04): A.

Q9. Which time should the UI show?
- A. The user's local time, with the exact UTC time when you point at it.
- B. UTC only.
- Recommended: A. People think in local time; UTC stays available for support.
- Answer (2026-12-04): A.

Q10. Should every save ask for a short note ("why")?
- A. Optional always. The note field is shown for grouped saves and undo.
- B. Required for grouped saves, undo and shared-scope changes; optional for single pair changes.
- C. Required always.
- Recommended: A for the first version. We can make it required later if the history lacks context.
- Answer (2026-12-04): A.

Q11. Registry screens (tenants, applications, service accounts): what may administrators do in the UI?
- A. View only: the lists, the last Keycloak sync result and the change log. Changes are made in Keycloak.
- B. View and also the manual fallback (create, edit, deactivate). A manual edit stops the Keycloak sync from updating that entry.
- Recommended: A for the first version. Keycloak sync is the main source. The manual fallback stays available through the API and Postman, and we can add it to the UI later.
- Answer (2026-12-04): A.

Q12. The requirement says "Provision identities in Keycloak". What do you mean?
- A. The UI links to the Keycloak admin console. People, roles and groups are still made in Keycloak.
- B. The UI creates users and roles in Keycloak itself. This needs Keycloak admin rights for the API and is a large new piece of work.
- Recommended: A. It keeps Keycloak as the single place for identities and adds no new admin rights.
- Answer (2026-12-04): A.

Also answered on 2026-12-04 (ADR-0005 questions): the UI lives in this repository; it runs in its own small web-server container at the same web address as the API (no CORS); for shared grants the administrator types the Keycloak role name and roles already used are offered as suggestions; history filters by tenant and application are added now; automatic UI tests (component tests, browser tests that sign in as each test user, accessibility checks) are wanted; the scope ladder with a side edit panel and a simpler view for editors is the chosen design.

Owner action already agreed: add the post-logout redirect URI for `configuration-admin-ui` in the dev realm on 2026-12-05. There are no open questions left in this file.
