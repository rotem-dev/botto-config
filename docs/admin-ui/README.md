# Admin UI design (Accepted 2026-12-04)

Design for the configuration admin UI (docs/02-admin-ui.md). The owner answered all questions on 2026-12-04 ("8 B, the rest A"); the decisions are recorded in docs/decisions/ADR-0005-admin-ui-architecture.md and owner-questions.md. The UI code will live in `web/admin-ui/`.

| File | Content |
|---|---|
| design-brief.md | Users, tasks, risky moments, reference research, three directions and the recommendation, visual language, accessibility, responsive behavior, what is not tested |
| screen-inventory-and-flows.md | Information architecture, screens S0 to S10 mapped to API routes, screen details, flows F1 to F11, token handling notes |
| wireframes.md | Low-fidelity wireframes W1 to W12 with sanitized sample data |
| copy-and-error-messages.md | Terms, state copy, confirm dialogs, error messages per API code, editors per type |
| api-gaps.md | Gaps G1 to G18 between the API and UI needs, with workarounds and proposed API changes |
| acceptance-checks.md | 46 observable checks for QA and design review |
| owner-questions.md | 12 questions for the owner with choices, recommendations and the owner's answers |
| implementation-plan.md | Contract changes, build order, tests and verification criteria |
| [known-issues.md](known-issues.md) | Open items after the build, and which commits were independently rechecked |

Nothing here has been tested with users.
