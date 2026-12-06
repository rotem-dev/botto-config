# Configuration client requirements

Deliver a reusable .NET 10 package. Use the runtime contract from 01-configuration-api.md and service-account provisioning from 04-keycloak-setup.md. The UI described in 02-admin-ui.md creates the changes this package consumes.

## Confirmed behavior

- Authenticate with a dedicated Keycloak service account for each application–tenant pair.
- Obtain a fresh snapshot from the configuration API at startup. Fail startup when the service cannot supply one.
- Keep the latest valid snapshot in memory while running. Continue using it if fetching an update fails during an outage, and refresh automatically when connectivity returns.
- Subscribe to change notifications. Apply connected updates within five seconds of a committed save under normal operating conditions. Deliver rollback through the same mechanism.
- Expose settings through IConfiguration and IOptionsMonitor<T>, including OnChange notifications.

## Package design (Accepted 2026-12-04, see docs/decisions/ADR-0004-dotnet-client-package.md)

The owner accepted the design on 2026-12-04. ADR-0004 holds the exact rules, the public API, the implementation order and the verification criteria. Package `Botto.Config.Client` 0.2.0 (renamed from `ConfigurationService.Client` on 2026-12-06; namespace unchanged), net10.0 only (0.1.0 plus client secret reload).

- Accepted 2026-12-04 (ADR-0004, "Amendment 2026-12-04: client secret reload"): a running application picks up a new client secret from a configuration source that reloads (secret file, Kubernetes secret mounted as files, Key Vault provider with a reload interval), without a restart. Environment variables never reload. Other options still need a restart.

- Document host registration with the API address, Keycloak authority, service-account identity, and a secure credential source. Accepted: the client secret comes only from normal .NET configuration; the package has no Azure dependency and the docs show the Azure Key Vault configuration provider as an add-on. Renew access tokens as needed and keep secrets out of logs.
- Scope each authenticated client and cache to its pair. When one host serves multiple pairs, isolate client instances, tokens, snapshots, and tenant-aware options. Never use one merged default configuration for multiple tenants. Accepted: fully isolated named pairs (own token, HTTP client, snapshot, configuration and named options); the host's own configuration holds at most one pair and only when no named pairs are used.
- Convert typed snapshots to stable .NET configuration paths. Accepted: every `.` in a name becomes `:`; lists and JSON values split into sub-paths (`:0`, `:1`, property names); empty lists, objects and arrays and JSON null count as missing; a removed setting disappears and callbacks fire; numbers and booleans use invariant formatting. Path collisions: the API refuses colliding names (422 `name_collision`) and bad JSON property names (422 `invalid_property_name`); the client rejects a colliding snapshot and keeps the last good one.
- For the proposed SSE design, use a revision notification to trigger a conditional snapshot read. Reconnect with bounded backoff and verify the current snapshot on each reconnection. Handle duplicate, missed, and out-of-order notifications. Accepted: while SSE fails, poll conditionally every 5 s until SSE works again.
- Validate and atomically replace the snapshot before signalling .NET reload. Keep callbacks limited to actual effective changes. Signal failures and cache age through diagnostics without including values or credentials. Accepted: startup timeout 30 s by default, configurable; health checks and metrics per pair.
- Confirm handling of a definite authorization revocation separately from transient service unavailability. Accepted: on a definite revocation stop applying updates, report unhealthy and keep the last values, retrying every 60 s until access returns; on a transient outage keep the last values, retry and recover.

## Acceptance checks

1. A healthy startup loads fresh settings. Startup fails on service outage even if the app ran successfully before.
2. Every supported value type binds as specified. Effective changes become visible through IConfiguration and IOptionsMonitor<T>, and OnChange observes the new values within five seconds under normal conditions.
3. An already running application keeps serving cached values during an outage and catches up after recovery. Malformed or older snapshots cannot replace valid settings.
4. Two pair clients in a host cannot share credentials, settings, or option values. Group saves and rollbacks appear as coherent snapshots.
5. Package usage documentation covers installation, host registration, typed options, callbacks, and outage behavior.
