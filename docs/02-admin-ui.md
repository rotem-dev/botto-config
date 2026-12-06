# Configuration admin UI requirements

Build an English-only web UI for administering settings. Use the OpenAPI contract from 01-configuration-api.md and sign-in setup from 04-keycloak-setup.md. Changes are consumed by the package described in 03-dotnet-client.md.

## Required stack

| Area | Technology |
|---|---|
| Language and UI | TypeScript and React 19 |
| Build and routing | Vite 8 and React Router 7 |
| Styling | Tailwind CSS 3 and Radix UI primitives |
| Server state and tables | TanStack Query 5 and TanStack Table 8 |
| Forms and validation | React Hook Form and Zod |
| HTTP | Axios |
| Internationalization | i18next and react-i18next, English only |
| Authentication | Keycloak JavaScript adapter |
| Icons and notifications | Lucide React and Sonner |
| Utilities | date-fns, clsx, class-variance-authority, tailwind-merge |
| Linting | Oxlint |

## Required workflows

- Sign in with Keycloak and send the API access token. Handle expiration, sign-out, and authentication failures. Drive available actions from API permissions. The API is the enforcement point.
- Provide tenant and application selectors and show the current environment. Display only authorized entries and actions across global, tenant-wide, application-wide, and application–tenant scopes.
- Non-admin editors see only editable keys. An explicit shared grant gives access to the granted shared value independently of the user's application–tenant assignment.
- Show the key name, type, scope, and current value when authorized. When displaying an inherited value, label its source scope if authorized. Before saving, clearly show which scope will change.
- Provide editors for text, numbers, booleans, lists, and JSON. Display validation constraints and inline errors. Use the API's validation result as authoritative.
- Save valid changes immediately. Support grouping related edits into one save. Show pending, success, and failure states. On a concurrent update, preserve unsaved input and offer to reload the current version.
- Show authorized history, including author, time, scope, and value changes. Support preview and confirmation for single-key and grouped rollback. Let editors roll back changes when authorized to edit every affected key. Avoid disclosing hidden keys in ineligible change sets.
- Provide administrators with controls for key definitions, validation constraints, the user-editable marker, and shared grants to Keycloak roles. Show Keycloak-managed tenants and applications from the API. Provision identities in Keycloak.

## Integration and verification

Use environment, identity, application, tenant, and scope to isolate cached API data as applicable. Clear protected query data when the authenticated session changes. Refresh affected queries after saves and rollbacks. Use contract fixtures for administrator, pair editor, and shared editor during separate UI development.

1. Verify administrator workflows across all scopes and tenants.
2. Verify restricted editors see only authorized settings and history, including after navigation, search, and session changes.
3. Verify all supported types, server validation errors, concurrent editing feedback, grouped saves, and single/group rollback.
4. Verify that mixed-permission groups cannot be rolled back by the editor and reveal no hidden values. Verify keyboard navigation, focus, labels, and error messages.
5. Run Oxlint and the production build.
