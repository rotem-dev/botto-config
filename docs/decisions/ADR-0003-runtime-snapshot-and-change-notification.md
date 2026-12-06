# ADR 0003 — Runtime snapshot, ETag and change notification across replicas

- Status: Accepted
- Date: 2026-11-20
- Decision owner: Project owner (Delivery Lead coordinating)
- Related issue, brief, or PR: docs/01-configuration-api.md, docs/03-dotnet-client.md, ADR-0004 (the .NET client that follows the client behavior below)
- Supersedes / superseded by: none (revised 2026-11-20 after owner decision Q13; an earlier draft recommended LISTEN/NOTIFY and was never accepted)

## Context

Consumers need a complete effective snapshot, conditional reads, and an invalidation stream that reaches every affected client within 5 seconds under normal conditions, correct across multiple API replicas, with recovery after reconnects and API restarts. The owner requires that the core has no coupling to PostgreSQL: persistence stays behind repository interfaces (ADR-0001), so the notification mechanism may not use database-specific features such as LISTEN/NOTIFY. Redis and RabbitMQ are not in the baseline.

## Options considered

- A. Polling only: clients do conditional GETs every 2 s. Simplest, but constant load (N clients x 0.5 rps) and no "subscribe".
- B. SSE per replica; each replica polls the current revision through the repository on a short configurable interval. No database-specific feature; latency about one poll interval. Chosen.
- C. SSE per replica with PostgreSQL LISTEN/NOTIFY wake-up and poll safety net. Rejected by the owner: couples the core to PostgreSQL and needs session-level connections.
- D. Broker (RabbitMQ/Redis/NATS pub-sub) as the primary path. Rejected for v1: new infrastructure for a low-volume signal. Remains possible as an optional accelerator (below).

## Decision and rationale (Accepted 2026-11-20)

Option B: revision polling plus SSE, behind technology-neutral abstractions so a push notifier can be added later with no contract change.

### Abstractions (in the domain, no infrastructure references)
- `IRevisionSource`: `GetCurrentRevisionAsync()` returns (epoch, number). Default implementation `PollingRevisionSource` reads the revision through `IConfigurationRepository` (ADR-0001); it contains no SQL and no provider-specific calls.
- `IChangeFeed` (read side of change history): `GetChangesAsync(afterRevision, uptoRevision)` returns the change operations in `(after, upto]` through the repository, used to compute affected pairs.
- `IChangeNotifier`: `Task WaitForSignalAsync(CancellationToken)` completes when something may have changed (a hint only). The v1 implementation is `IntervalChangeNotifier`, a timer. An optional pluggable implementation (for example Redis or NATS pub-sub, published after commit by the writing replica) can be registered later to wake the dispatcher sooner. Because a signal is only a hint and the dispatcher always re-reads the revision, a lost, duplicated or absent signal cannot cause a missed change, and the HTTP/SSE contract does not change.
- Dispatcher (hosted service in each replica): loop { wait for signal or poll interval; read current revision via `IRevisionSource`; if it differs from the last dispatched one, read changes via `IChangeFeed`, compute affected pairs, write events to local SSE connections }.
- The write path (ADR-0001) sends no notification and has no knowledge of the notifier.

### Snapshot and ETag
- `GET /v1/runtime/configuration` resolves the pair from the token's service account. It reads the revision and all effective values in one consistent read scope (repository contract guarantee 4, ADR-0001), so revision and content agree.
- Revision is opaque: `epoch` + monotonic number. `epoch` is rotated after a database restore (`--job rotate-epoch`, run by the operator; a restore alone restores the old epoch), so clients never treat a post-restore snapshot as "older".
- `ETag` is the weak form of the revision; `If-None-Match` equal gives 304. The revision is global, so an unrelated commit yields a 200 with equal effective content; the client detects "no effective change" by content comparison and does not fire callbacks. A short-lived in-memory cache keyed by (pair, revision) keeps repeated reads cheap.
- A mixed or partial snapshot is never returned: group saves and rollbacks are one revision.

### Notification path
1. A mutation commits with a new revision N (ADR-0001). Nothing else happens on the write path.
2. Each replica's dispatcher polls the current revision every `Notifications:PollIntervalMs` (default 1000, allowed 500 to 2000; recommended 1000 to 2000). The poll is one trivial read through the repository. When the revision advanced, the dispatcher reads change operations in `(last, current]` and computes affected pairs: pair-scope change = that pair; tenant = all pairs of the tenant; application = all pairs of the application; global or definition change = all; registry deactivation = close that stream. Over-notification is allowed (the client reads conditionally); under-notification is not.
3. The replica writes one event to each local SSE connection whose pair is affected. Notifications coalesce: only the latest revision matters.
4. Because every replica polls independently, delivery across replicas needs no inter-replica communication. Revision ordering is guaranteed by the writer serialization in ADR-0001 (revision N+1 never visible before N).
5. If a pluggable push notifier is configured, it only shortens step 2's wait; the poll interval stays as the safety net (it may be relaxed to a longer value, still at most 5 s minus headroom).

### Registry changes (ADR-0002, sync and manual registry)
A registry mutation (admin registry or sync run) commits a revision together with `registry_change` rows and no change set. The dispatcher asks `IChangeFeed.HasRegistryChangesAsync(last, current)` for every revision range it dispatches; when true it wakes every open stream on that replica with the current revision and flags it to re-check its token against the registry before anything else (`SseHub.RequestRecheckAll`). A stream whose service account is deactivated, rebound, or whose tenant or application is deactivated ends within the poll interval; the 60 s periodic re-check remains as the safety net. Feeds that cannot answer (the interface default) return false, which only falls back to that periodic re-check. Other pairs see the extra revision as a no-op refetch.

### SSE protocol (`GET /v1/runtime/changes`)
- Authorization: bearer token, consumer principal only; payload is `event: revision`, `id: <epoch>.<number>`, `data: {"epoch":"<uuid>","number":<n>}` (the revision as an opaque pair, identical to the snapshot's `revision` object; see openapi/v1.yaml) and nothing else (no tenant metadata, no keys, no values).
- On connect the server immediately sends the current revision (`hello`), so a client that missed events during a gap discovers it without any replay log. `Last-Event-ID` is accepted but not used for replay.
- Heartbeat comment every 15 s. The server closes the stream when the token expires, when the service account is deactivated (re-checked every 60 s, and immediately after a registry change, see "Registry changes"), or on shutdown; client reconnects with a fresh token.
- Client behavior (for docs/03): on any event, conditional GET; on every (re)connect, conditional GET; reconnect with jittered backoff 1 s up to a 5 s cap; ignore revisions equal to or older than the held one within the same epoch; keep serving the last valid snapshot throughout. The client contract is identical whether or not a push notifier is deployed.

### Latency budget (normal conditions)
Worst case end to end: commit, up to one poll interval for the replica to notice (1 to 2 s configured), dispatch and SSE write (tens of milliseconds), plus the client's conditional read and network. With a 1 to 2 s interval this stays within the 5 s target with headroom. The interval is configurable so it can be tuned from the measured metric `now - change_set.created_utc` at dispatch, per replica. Do not configure an interval above 2 s without re-checking the budget.

### Polling load
Each replica issues about 0.5 to 1 revision reads per second regardless of client count; a single-row read through the repository. Replica count is small, so total load is negligible. The change-operation read happens only when the revision advanced.

### API restart and rolling deploys
- Restart drops streams; clients reconnect (possibly to another replica) and re-verify the revision, so changes committed during the gap are never lost.
- Pod shutdown: stop accepting new streams, send final close, `preStop` delay plus `terminationGracePeriodSeconds` larger than the drain; at least 2 replicas and a PodDisruptionBudget. Ingress must have response buffering disabled and a read timeout above the heartbeat interval.
- Readiness requires repository connectivity and a running dispatcher whose last successful poll is recent.

### Persistence neutrality
The notification feature uses only `IRevisionSource` and `IChangeFeed`, which are repository-backed. No LISTEN/NOTIFY, `pg_notify`, advisory-lock signalling or other PostgreSQL feature appears in the core, the write path, or the dispatcher. Anything PostgreSQL-specific stays in the PostgreSQL provider and its migrations (for example NULLS NOT DISTINCT, ADR-0001).

## Decisions confirmed (owner, 2026-11-20)

- Q13: B. Revision polling plus SSE, behind `IRevisionSource` / `IChangeNotifier` abstractions; polling implementation reads the revision via the repository interface; poll interval about 1 to 2 s, configurable, to meet 5 s across replicas; optional pluggable push notifier later (for example Redis or NATS) with no contract change; no LISTEN/NOTIFY in the core. (Changed from the earlier recommendation of option C.)

## Consequences

- Delivery is at-least-once, idempotent and coalescing; correctness rests on revision comparison, not on the event stream.
- Latency is bounded by the poll interval (up to 1 to 2 s) rather than tens of milliseconds; acceptable against the 5 s target.
- No dedicated long-lived database connection per replica; works behind transaction-pooling poolers.
- Small constant read load per replica, independent of client count.
- Over-notification can cause occasional unneeded conditional reads; acceptable.
- Adding a push notifier later is additive: a new `IChangeNotifier` implementation and infrastructure, no change to the API, SSE or client contract.
- Metrics and logs record commit counts, dispatch latency, poll count and failures, notifier signals received, and authorization failures, never values, tokens or credentials.

## Open questions

None for the owner.
