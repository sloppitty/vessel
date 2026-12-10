# Messaging, events and workers

October 18, 2026; transport replaced November 20, 2026 (issue #99). Developer and operator reference for the implemented event, messaging, worker and monitor design. It describes what the code does and how to work with it. The owner's decisions and their reasons are in the [monitor plan](play-monitor-plan.md); the browser API is in the [monitor API contract](play-monitor-api-contract.md); deployment commands are in [`deploy/README.md`](../../deploy/README.md). A diagram overview is in [play-monitor-overview.html](play-monitor-overview.html). Update this document with the code.

## Contents

- [Overview and principles](#overview-and-principles)
- [Projects and dependencies](#projects-and-dependencies)
- [Unit of work](#unit-of-work)
- [Event model](#event-model)
- [Transport](#transport)
- [Subscriptions](#subscriptions)
- [Modules](#modules)
- [Worker host](#worker-host)
- [Monitor](#monitor)
- [Discrepancies](#discrepancies)
- [Browser](#browser)
- [Configuration reference](#configuration-reference)
- [Operations runbook](#operations-runbook)
- [Testing map](#testing-map)

## Overview and principles

- **PostgreSQL is the record.** Events, each subscription's progress and receipts, pending monitor requests, leases and discrepancies live in PostgreSQL. Everything can be rebuilt from it.
- **PostgreSQL is the transport too (issue #99).** A `pg_notify` staged in the appending transaction wakes the listening workers, and only if the commit succeeds. A notification is a hint: losing it, or the listening connection, costs latency, not data; subscribers catch up from PostgreSQL and pending monitor requests are found again in `monitor_accounts`. There is no broker; RabbitMQ and Wolverine were removed in 0.4.4 (0.4.3 was tagged but never published).
- **Publishers never know subscribers.** An event is written once in the business transaction and notified once, with its owner, ID and type. No per-subscriber rows, no consumer list, no producer republish.
- **Each subscriber owns its subscription:** filter, receipts, retries and recovery.
- **Domain and Application are free of the transport.** The `pg_notify` outbox is in Persistence and the listening host code in `Vessel.Messaging`; `ArchitectureTests` enforces the project references and that no project references a broker package.
- **Nothing is created at runtime.** The API and workers never migrate or register subscriptions. The one-shot `migrate` step does, explicitly.
- **Events come from Vessel's own state changes** inside the unit of work, never from re-read venue rows. A price touch is never a fill. Discrepancies are flagged, never corrected.
- **Owner scope everywhere.** Every message carries `ownerId`; hosts validate Active/Suspended/Unknown through `IJournalOwnerDirectory` and create an assigned `IOwnerScopeFactory` scope. Owners are the identity users. A message never mutates an HTTP scope.

```mermaid
flowchart LR
    Browser["Browser<br/>REST + SSE"] --> Web["web (nginx)"]
    Web --> Api["api<br/>Vessel.Api"]
    Api -->|"unit of work: change + event + pg_notify"| Pg[("PostgreSQL<br/>the record and the wake-ups")]
    Pg -->|"LISTEN vessel.monitor.wake"| Worker["worker<br/>Vessel.Worker, monitor module"]
    Worker -->|"read and write, pg_notify in the unit"| Pg
    Pg -->|"LISTEN vessel.events"| Hub["worker-notifications<br/>notifications module"]
    Worker -->|"read-only checks, outside DB locks"| Venues["Venues<br/>Hyperliquid, Lighter, RISEx"]
    Api -->|"account Refresh"| Venues
    Api -->|"SSE reads committed events"| Pg
    Migrate["migrate (one-shot)<br/>identity + journal bundles,<br/>ensure-owner, then provision-messaging"] --> Pg
```

## Projects and dependencies

```mermaid
flowchart TD
    Api[Vessel.Api] --> Application
    Api --> Infrastructure
    Api --> Messaging
    Api --> Identity
    Worker --> Identity
    Identity[Vessel.Identity] --> Application
    Api --> Persistence
    Worker[Vessel.Worker] --> Application
    Worker --> Infrastructure
    Worker --> Messaging
    Worker --> Persistence
    Messaging["Vessel.Messaging<br/>LISTEN host, modules"] --> Application
    Messaging --> Persistence
    Persistence["Vessel.Persistence<br/>EF, UnitOfWork, event store, receipts"] --> Application
    Persistence --> Domain
    Infrastructure["Vessel.Infrastructure<br/>venue adapters"] --> Application
    Application["Vessel.Application<br/>use cases, ports"] --> Domain["Vessel.Domain<br/>entities, DiscrepancyLifecycle"]
```

Arrows point to what a project references. `backend/tests/Vessel.Unit.Tests/ArchitectureTests.cs` checks these exact references, that Domain and Application have no package references, and that no project references a `WolverineFx*` or `RabbitMQ*` package.

| Project | Messaging and monitor parts |
|---|---|
| `Vessel.Domain` | `Monitoring/MonitorAccount` (admission, leases, state and `StateRevision`), `MonitorExitWatch`, `PlayDiscrepancy`, `DiscrepancyLifecycle` |
| `Vessel.Application` | Ports: `IUnitOfWork`, `IUnitOfWorkParticipant`, `IVesselEventSink`, `IVesselEventReader`, `IMonitorWakeSignal`, `IMonitorWakeup`, `IVesselEventSubscriber`. Contracts: `VesselEvent`, `VesselEventDraft`, `VesselEventCursor`, `VesselEventValues.Types`. Event rules: `VesselEventDrafter` (lifecycle drafts), `VesselEventPayloads`, `VesselEventSerialization`. Use cases: `MonitorCoordinator`, `MonitorDiscrepancyService`, `MonitorOptions`; `Venues/OrderMechanics` |
| `Vessel.Persistence` | `UnitOfWork`; `Events/`: `VesselEventStore` (sink, fact reads, fill claims, cursor, dedup), `VesselEventMutationCapture`, `VesselEventHistory` (reader), `EventRetention`, `EventStreamEpoch`, `IVesselEventOutbox`, `VesselNotifications` (channels, payloads and the `pg_notify` outbox); `Events/Subscriptions/`: `EventSubscription`, `EventSubscriptionLimits`, `TopicFilter`, `EventDispatcher`, `EventCatchUp`, `EventSubscriptionRegistry`, `EventReceiptAdmin`; `MonitorStore`, `MonitorDiscrepancyStore`, `OwnerScopeFactory`, `ServerStateStore`, `SystemMonitorStore`, `SystemEventSubscriptionStore` (registered by `AddVesselPersistence`) |
| `Vessel.Infrastructure` | `ApplicationServices.AddVesselMonitoring` (monitor use cases, shared by the API and the monitor worker; `Vessel:Monitor` is bound by `AddVesselApplication` in every host), `Monitoring/MonitorRunExecutor` (lease renewal through fresh scopes), `MonitorRunLog` |
| `Vessel.Messaging` | `MessagingSettings`, `MessagingHosting` (`AddVesselMessaging`), `PostgresNotificationListener`, `EventSubscriptionListener`, `MessagingProvisioning`, `MessagingCommands` (offline CLI), `SubscriptionMaintenanceService`; `Modules/`: `IVesselModule`, `INotificationHandler`, `VesselModuleRegistry`, `Monitor/` (`MonitorModule`, `MonitorWakeListener`), `Notifications/`, `Verification/` |
| `Vessel.Identity` | `IdentityOwnerDirectory`, cookie-session principal validity and offline administration; its own context/schema, no journal-table access |
| `Vessel.Worker` | `WorkerHost`, `WorkerSettings`, `WorkerModules`, `MonitorScheduler`, `MonitorWakeup`, `HeartbeatFile` (the health file every module writes), `NotificationHeartbeat`, `NotificationRetentionService` |
| `Vessel.Api` | `AddVesselMessaging("api")`, offline command dispatch, `VesselEventEndpoints`, `MonitorEndpoints` |

Subscription definitions (`EventSubscription`) live in Persistence because the dispatcher, catch-up and registry use them; module descriptors live in Messaging; business handlers implement Application ports.

## Unit of work

`IUnitOfWork` (Application) and `UnitOfWork` (Persistence) own every database write boundary on the scoped, owner-filtered `VesselDbContext`.

- **One top-level transaction.** The outer `ExecuteAsync` starts the EF transaction and must own it; it refuses to adopt an existing transaction. Stores and their lock wrappers (for example `LockedAsync`) participate; they never begin, commit or roll back.
- **Nested participation.** A nested `ExecuteAsync` runs inside the outer one and saves its tracked changes before returning, so the caller reads them and conflicts surface at the nested call. It never commits. Intermediate `SaveChangesAsync` calls are allowed and stay inside the transaction.
- **Sequential only.** Calls in a scope must be awaited in order. Parallel, dangling or fire-and-forget callbacks are rejected and make the unit roll back.
- **Failures poison the unit.** Once a participant throws, the unit rolls back even if a caller catches the exception. Do not wrap participating calls in catch-and-continue blocks; only non-participating work (a venue HTTP read) can be handled and recorded, and then a new unit records it.
- **Commit.** After the operation, the final save and every participant's `BeforeCommitAsync`, the commit runs with `CancellationToken.None`: cancellation is honoured up to the commit, never halfway through it.
- **Rollback.** A rollback failure never replaces the original exception; it is attached under the exception data key `Vessel.UnitOfWork.RollbackError` and the scope becomes unusable.
- **Events and their notifications are staged before commit and delivered with it.** `VesselEventStore` is a participant: `BeforeCommitAsync` sequences and inserts events and stages a `pg_notify` for each (and one monitor wake when a Check was accepted) on the same transaction, through `IVesselEventOutbox`. PostgreSQL delivers the notifications only when that transaction commits, and drops them with a rollback or a savepoint rollback. Nothing is sent after commit; `AfterCommitAsync` only resets the buffers. `RollbackAsync` discards every buffered event and the wake.
- **No object I/O inside a transaction.** `IUnitOfWork.IsActive` is true while a unit runs in the scope (including a dispatcher savepoint) and for any EF, explicitly enlisted or ambient `System.Transactions` transaction. Evidence upload, deletion and Play deletion call `RequireOutermost` and refuse before touching storage, because a rollback cannot undo it. The same applies to any network call.
- **`IsolateAsync` is the dispatcher's savepoint.** `UnitOfWork.IsolateAsync` (internal) runs a subscription handler and saves its effects in a savepoint. On failure it rolls back to the savepoint, clears tracked entities and every participant's buffered state, and keeps the unit and its row locks, so the dispatcher can record the attempt in the same transaction. Call it before any other buffered participant write in the unit, since that state is discarded too. Only the dispatcher uses it.

## Event model

### Event payload

`VesselEvent` (`backend/src/Vessel.Application/Events/VesselEventContracts.cs`) is the one payload for storage and API. Serialization (`VesselEventJson`) uses web casing and writes every absent optional value as an explicit `null`. A notification never carries it: the dispatcher reads the stored event.

| Field | Meaning |
|---|---|
| `id` | UUIDv7, stable; subscribers and dedup tables key on it |
| `type`, `version` | One of `VesselEventValues.Types`; version `1` (the store rejects others) |
| `ownerId` | The journal owner |
| `sequence` | Owner-scoped, commit-ordered position as a decimal string |
| `runId` | The monitor run or owner action that produced it; groups related events |
| `dedupKey` | Unique per owner, at most 1,024 characters; a repeated key creates no event |
| `severity` | `info`, `warning` or `critical` |
| `occurredAt` / `detectedAt` | Source time when known, and when Vessel recorded it |
| `timeliness` | `late` when `detectedAt − occurredAt` is strictly more than twice `Vessel:Monitor:Interval`, else `timely` |
| `relevance` | `superseded` when a later change in the same unit overtook it, else `current` |
| `expiresAt` | Optional; a subscriber settles an event past it as `expired`. No v1 producer sets it yet |
| `subject` | `accountId`, `venueId`, `contractId`, `playId`, `entryId`, `levelId`, `discrepancyId`, each possibly `null` |
| `source` | `trigger` (`owner` or `monitor`), `orderIds`, `fillIds` (at most 200 IDs of at most 256 characters each, or `null`) |
| `data` | Type-specific JSON object, at most 32 KiB, exact decimal strings |

### Catalogue, version 1

| Type | Produced by | Severity | Dedup key |
|---|---|---|---|
| `play.opened` | Mutation capture: Planned or Paused → Open | `info`; `warning` from Paused | `play:{playId}:opened` |
| `play.closed` | Mutation capture: Open → Closed | `info` | `play:{playId}:closed` |
| `play.status-changed` | Mutation capture: other status changes | `info` | `status-change:{statusChangeId}` |
| `execution.filled` | Mutation capture: new linked fill quantity | `info`; `warning` for stops | `order:{accountId}:{importedOrderId}:filled:{cumulativeQuantity}` (internal order ID; payload `source.orderIds` stay venue IDs) |
| `link.needs-confirmation` | Mutation capture: link became `suggested` | `warning` | `link:{linkId}:suggested` |
| `execution.link-changed` | Mutation capture: other link changes | `info` | `link-change:{changeId}` |
| `discrepancy.opened` | `MonitorDiscrepancyService` | per kind | `discrepancy:{id}:{revision}:opened` |
| `discrepancy.resolved` | `MonitorDiscrepancyService`, cleared or dismissed (`data.resolution`) | `info` | `discrepancy:{id}:{revision}:resolved` or `…:dismissed` |
| `discrepancy.unverifiable` | `MonitorDiscrepancyService`, subject unobservable past the lifetime | `warning` | `discrepancy:{id}:{revision}:unverifiable` |
| `monitor.state-changed` | `MonitorCoordinator`, persisted state change | `warning` when leaving `live` (except to `idle`), else `info` | `monitor:{accountId}:{stateRevision}:{state}` |
| `monitor.run-completed` | `MonitorCoordinator`, owner Check finished | `info` | `monitor-run:{accountId}:{requestId}` |
| `credential.expiring` | `MonitorCoordinator`, token expires within 14 days | `warning` | `credential:{accountId}:{credentialRevision}:expiring` |

Field-level payloads and the decision history are in the [plan's event contract](play-monitor-plan.md#event-contract). The lifecycle events are decided in Application: `Events/VesselEventDrafter.cs` sets each one's type, severity, dedup key, source time, relevance and timeliness, and which claimed fills it announces, and `Events/VesselEventPayloads.cs` builds its typed data. The store reads the facts and persists the drafts (trk #191). Golden JSON for the lifecycle producers is checked by `VesselEventGoldenTests` against the database and, byte for byte, by `VesselEventPayloadTests`.

### Writing events

- Producers call `IVesselEventSink.AppendAsync(VesselEventDraft)` inside an active unit; `SetRunAsync(runId, "owner" | "monitor")` sets the run identity for the unit's events. Link, fill and status mutations are captured automatically by `VesselEventMutationCapture`, an EF interceptor; producers do not append those.
- **Causal order.** At `BeforeCommitAsync` the store orders captured link changes, then the fills they claim, then the status changes they caused, then explicit drafts (discrepancies, monitor and credential events). Within a kind the order never depends on the change tracker's enumeration (issue #208): link changes of one save by the link's last update time, then link ID (a removed link's is the update before its removal); fills by (account, external order ID, contract); status changes in the order they happened (`VesselEventDrafter.StatusChangeOrder`), each Play's in its version order, so a Play that opens and closes in one unit gets `play.opened` before `play.closed`, and across Plays the earlier change first, ties by Play ID.
- **Who decides what.** The interceptor only records what the unit saved: added status changes, link state or source changes (as `OrderLinkChange`), and the orders of added fills. At `BeforeCommitAsync` the store reads the facts behind them (link final states, link orders, accounts and Plays, monitoring baselines, linked orders and their fills), claims fill identities in `event_fills`, and hands everything to `VesselEventDrafter`, a pure Application class: which claimed fills an `execution.filled` announces (watched, at or after the baseline, not contradicting the link's role, not a retrospective Play), the counted cumulative quantity in its dedup key, the status event type and its source time, and the `play.closed` result. A status change that needs a Play's fills gets its ledger from one `PlayLedgerReader` read for every such Play in the unit, built by `PlayLedgerBuilder` (the same ledger as Open risk, Sizing and Review), and a manual Play's close reads its manual executions once. Which fills are claimed stays the store's rule: every fill of a linked order on a baselined account, contradicting and historical ones included, so their events stay suppressed.
- **Sequence allocation.** The store locks the owner's `event_cursors` row (`FOR UPDATE`, held to commit), inserts `event_dedup` first (`ON CONFLICT DO NOTHING`; a duplicate key creates nothing), increments the cursor and inserts the `events` row with its sequence and the event's `run_id` (the typed copy of the payload's `runId`), then stages its notification. No database sequence object is used, so a sequence below the committed cursor can never appear later. Sequences can have holes (account deletion, pruning), never late arrivals.
- **Durable identities.** `event_dedup` (key → event ID, subject account), `event_baselines` (per-account watch start) and `event_fills` (claimed fill identities: account, venue-native market and trade ID, the stored fill's own identity since issue #207) survive retention, so a pruned event cannot be re-created. Deleting an account removes its baselines, fill identities, events, dedup rows and their receipts.

### Cursor and epoch

`event_cursors` holds, per owner, `sequence` (last allocated), `retention_floor` (highest pruned sequence) and `epoch` (random UUID). The browser cursor is `{epoch}.{sequence}` with the epoch as 32 lowercase hex digits (`VesselEventCursor`), or `0` for the start of a stream not yet seen. A cursor from another epoch, below the floor, ahead of the database, or a bare pre-epoch sequence gets `resetRequired: true` and the head as `nextCursor`. `rotate-event-epoch` gives every owner a new epoch after a restore; `migrate` never rotates it.

## Transport

`VesselNotifications` (Persistence) names the channels and payloads; the default `IVesselEventOutbox`, `PostgresNotificationOutbox`, stages them with `SELECT pg_notify(...)` on the unit's own transaction:

| Channel | Payload | Staged by | Listened by |
|---|---|---|---|
| `vessel.events:<schema>` | `<ownerId> <eventId> <type>` (UUIDs as `D`) | every appended event | every host that runs a subscription |
| `vessel.monitor.wake:<schema>` | none (empty) | `IMonitorWakeSignal.WakeOnCommitAsync` (accepted Check) | hosts that run the `monitor` module |
| `vessel.activity.rebuild:<schema>` | none (empty) | an Activity read that served an out-of-date part because another builder held it or its rebuild failed (`ActivityReadModel`, on the read's own transaction; issue #182) | hosts that run the `monitor` module |

`<schema>` is `current_schema()` of the connection, and the whole name is cut to PostgreSQL's 63-character identifier limit. Journals in separate schemas of one database (tests, or two installations) never wake each other. Publisher and listener must therefore use the same connection string. A payload is at most a few hundred bytes, far below PostgreSQL's 8,000-byte limit.

`PostgresNotificationListener`, a hosted service registered by `AddVesselMessaging` only when the host runs a subscription or the monitor module (never the API), opens **one dedicated, unpooled connection** (application name `vessel-listen-<deployment>`), resolves each channel name in SQL, `LISTEN`s, and then waits for notifications. Each channel has a bounded in-memory queue (10,000 payloads) and one consumer, so payloads of one channel are handled one at a time and in order; a full queue drops the wake-up with a warning, and catch-up covers it. An idle connection is checked with `SELECT 1` every 15 seconds. When the connection fails, the listener logs one warning with the exception type, waits 1 second (doubling to 30 seconds, reset after a successful `LISTEN`) and connects again; nothing it missed is lost, because catch-up and the scheduler read PostgreSQL.

`LISTEN/NOTIFY` does not pass through a transaction-pooling proxy such as PgBouncer in `transaction` mode: the listener's session would not keep its `LISTEN`. Behind one, delivery degrades to catch-up. The Compose deployment connects directly.

Nothing is provisioned for the transport. `provision-messaging` only registers subscriptions (below).

## Subscriptions

### Flow

```mermaid
flowchart LR
    subgraph Unit["Publisher unit of work (API or worker)"]
        Change[Business change] --> Event["events row<br/>event_dedup, cursor"]
        Event --> Notify["pg_notify<br/>vessel.events"]
    end
    Notify -->|"delivered with the commit"| Listen["PostgresNotificationListener<br/>one connection per host"]
    Listen --> Listener["EventSubscriptionListener<br/>filter match, owner check"]
    Listener --> Dispatcher["EventDispatcher<br/>one transaction"]
    CatchUp["EventCatchUp<br/>every 30 s"] --> Dispatcher
    Event -.->|"discovery from PostgreSQL"| CatchUp
    Dispatcher --> Receipts[("event_receipts")]
    Dispatcher --> Handler["IVesselEventSubscriber<br/>database-only effects"]
    Listener -->|"terminal, invalid owner, unknown"| Log["Warning log by IDs<br/>diagnostic only"]
```

### Registration

- `EventSubscription(name, module, filters, limits?)`: the name is 1–48 characters (lowercase letter first; lowercase letters, digits, `-`); filters are 1–32 AMQP topic patterns over event types (words split on `.`, `*` one word, `#` zero or more); the owning module must equal the declaring module.
- `event_subscription_registrations` is the server-wide, insert-only subscription name/module/filter/fingerprint authority. Provisioning inserts a **new** registration and existing owners' initial progress in one statement (their current cursor is the responsibility start). Re-provisioning never backfills existing registrations or changes start/progress. Different module/fingerprint fails provisioning; changed filters need a new name.
- `event_subscriptions` remains per-owner progress/low-water/gaps and references the server registration; receipts remain per owner/event/subscription. Dispatch/catch-up, not a publisher, initialize missing progress under the owner's shared retention lock and registration `FOR KEY SHARE`. Start responsibility at zero, low-water at the retained floor; a positive floor records an explicit lagging gap. A missing row never means NotResponsible. Registration/fingerprint is rechecked for retry/failure/advance, so removed/incompatible subscriptions produce no effects.
- Deregistration is server-wide: lock/delete registration, cascade progress/receipts. Stale catch-up cannot recreate progress without registration. New users need no producer-side subscriber list or provisioning run.
- The dispatcher refuses to settle for a host whose compiled filter differs from the registered fingerprint.

### Dispatcher

`EventDispatcher.DispatchAsync` serves live delivery (`DispatchTrigger.Live`) and catch-up (`DispatchTrigger.CatchUp`). In one unit of work it:

1. rejects an owner other than the assigned scope's owner (`InvalidOwner`) and checks directory eligibility before starting a dispatch transaction; already-started work may finish during suspension;
2. takes the owner's retention advisory lock in shared mode, so no floor is published under it;
3. looks the event up by owner and ID, never trusting the message's sequence or payload. Absent with an `event_dedup` row: `Historical`; absent with neither: `Unknown`; retained at or below the floor: `Historical`;
4. checks responsibility: registered, same fingerprint, sequence above `responsible_from`, type matching the filter. Otherwise `NotResponsible`, with no receipt;
5. inserts the receipt if absent and locks it (`FOR UPDATE`; catch-up uses `SKIP LOCKED` and returns `Busy`, live delivery waits);
6. returns `AlreadySettled` for a terminal receipt and `NotDue` before `next_attempt_at`; settles `expired` past `expiresAt`, and `failed` with zero handler attempts when the stored payload cannot be read as an event (`Unreadable event.`; the payload is never logged), for a version above the subscription's `SupportedVersion` or when the attempt cap is reached. Each of these settles in the same transaction as the receipt insert, so a poison event never blocks catch-up or the low-water mark;
7. runs the keyed `IVesselEventSubscriber` inside `IsolateAsync` and settles `delivered` or `skipped`; on a handler or save failure it records the attempt on the still-locked receipt (`TerminalEventException` fails it at once).

If the whole unit then fails at commit after the handler ran, the attempt is recorded in a new transaction. The cap therefore bounds recorded attempts, not every rolled-back invocation; if that recording also fails or the process dies, the invocation is not counted. This is accepted because handlers are database-only and idempotent. Shutdown cancellation is not an attempt.

### Receipt states

```mermaid
stateDiagram-v2
    [*] --> pending: first dispatch of a responsible event
    pending --> delivered: handler returned Delivered
    pending --> skipped: handler returned Skipped
    pending --> pending: retryable failure, attempts + 1, next_attempt_at
    pending --> failed: attempt cap, unreadable payload, unsupported version or TerminalEventException
    pending --> expired: past expiresAt
    failed --> pending: retry-event-receipts adds a bounded budget
    delivered --> [*]
    skipped --> [*]
    expired --> [*]
```

Receipts are removed with their event by retention (cascade) and with their subscription by deregistration.

### Settlement

Live delivery (`EventSubscriptionListener`) reads the notification's owner, event ID and type, skips subscriptions whose filter does not match the type, checks the owner's directory status once, and runs the dispatcher for each matching subscription in a fresh owner scope. Nothing is acknowledged: the receipt, or its absence, is the record.

| Dispatch outcome | Receipt | Live delivery |
|---|---|---|
| `Delivered`, `Skipped`, `Expired` | Settled with any effects, same transaction | Done |
| `RetryScheduled` | Effects rolled back to the savepoint; `pending`, attempts + 1, `next_attempt_at` | Done; catch-up owns the retry |
| `Failed` | `failed` with a safe error | Warning log by IDs and outcome |
| `InvalidOwner` (also checked by the listener before dispatch) | None | Warning log by IDs |
| `Unknown` | None | Warning log by IDs |
| `Historical`, `AlreadySettled`, `NotResponsible`, `NotDue`, `Busy` | Unchanged | Done |
| Dispatcher threw (database unavailable, shutdown) | Whatever committed | Warning log by type; catch-up finds it later |
| Unreadable notification | None | Warning log; catch-up covers the event |

Every host that runs the subscription hears every notification, replicas included. They serialize on the receipt row lock (live delivery waits for it), and all but the first answer `AlreadySettled`. `DispatchResult.DeadLetter` keeps its name and now only selects the outcomes that are logged.

Suspended owners' live events are skipped without handling or a receipt; catch-up resumes after restore. Unknown owners are logged and dropped. Directory failures are logged and left to catch-up. Monitor wakes have no receipts and no payload: `MonitorWakeListener` only wakes the scheduler, whose pass finds pending requests in `monitor_accounts` and skips suspended and unknown owners before it claims anything. Duplicate and late wakes cost at most one extra pass.

### Retries and catch-up

`EventSubscriptionLimits` (code defaults, overridable per subscription): `MaxAttempts` 12, shared by live delivery and catch-up and copied into the receipt's `max_attempts` when it is created; backoff from `RetryBase` 1 minute doubling to `RetryCap` 1 hour with ±20% `RetryJitter`; `DiscoveryGrace` 30 s; `CatchUpInterval` 30 s; `BatchSize` 100; `MaxAdminRetryBudget` 12; `SupportedVersion` 1.

Each `EventCatchUp.RunAsync` pass for one subscription:

1. **Discovery:** up to `BatchSize` matching events above the low-water mark, `responsible_from` and the floor, detected more than `DiscoveryGrace` ago, with no receipt, in sequence order.
2. **Retry work:** up to `BatchSize` due `pending` receipts at any sequence above the floor, including admin retries behind the low-water mark.
3. **Advance:** under the subscription row lock, move the low-water mark monotonically to just before the first matching event without a terminal receipt, at most 10,000 sequences per pass and never past the committed cursor. Non-matching events, terminal receipts and holes count as settled. A lagging subscription whose mark reaches the floor becomes `active` again; its recorded gap stays.

One event that cannot be dispatched does not stop the pass. Catch-up covers a lost notification, a listening connection that was down or reconnecting, a delivery left for retry, a logged terminal outcome and a subscriber that was down. With the defaults, an event no listener heard is delivered between 30 and 60 seconds after it was detected (the discovery grace, then the next pass).

### Admin retry

`retry-event-receipts <name> (--owner <guid> | --all-owners) [--limit 1-1000] [--attempts n]` (defaults 100 and 3; `n` from 1 to the subscription's `MaxAdminRetryBudget`) returns up to `limit` retained `failed` receipts above the floor to `pending` with `max_attempts = attempts + n` and `next_attempt_at = now`. Exactly one owner-selection flag is required. With `--all-owners`, `--limit` applies per owner, not to the command's total. Attempt history is kept and the low-water mark is not rewound; catch-up in the hosting worker picks them up. It takes the retention lock shared, like dispatch. It works only for subscriptions compiled into the registry of the command's configuration.

### Retention

`SubscriptionMaintenanceService` runs `EventRetention` hourly in every worker host. Per owner:

1. **Floor publication** (short transaction, owner retention advisory lock exclusive; never the cursor lock while scanning): within the next 10,000 sequences above the floor, take the contiguous prefix of events whose `detected_at` is older than `Vessel:Events:RetentionDays`; cut it before the lowest `pending` receipt; mark every subscription whose low-water mark is below that point `lagging` with `gap_from`/`gap_to`; cut it at the lowest low-water mark of the remaining `active` subscriptions; raise `retention_floor`.
2. **Physical deletion:** delete events at or below the floor in batches of `Vessel:Events:RetentionBatch`; receipts follow by cascade. Repeatable.

In effect, age decides: a slow subscription never extends retention beyond the window, it becomes `lagging` with an explicit gap of events it will never receive. Only `pending` receipts hold the floor, so a subscription whose host was removed must be deregistered. `failed` receipts do not hold it. Every read and delivery path respects the logical floor. Dedup, baseline and fill identities survive.

### Accepted limits

- At-least-once delivery within each subscription's responsibility window; handlers must be idempotent on the event ID.
- The attempt cap bounds recorded attempts (above).
- Subscriptions are unordered; arrival order is not sequence order.
- An external send followed by a crash can repeat; restoring an older database can lose receipts of work already sent. A future external notification provider must tolerate duplicates.
- Subscription lag, gaps and failed receipts are not yet exposed through an API or health check; inspect them with SQL (see [runbook](#inspect-subscriptions-receipts-and-monitor-rows)).
- Live delivery needs a direct (or session-pooled) PostgreSQL connection; behind a transaction-pooling proxy it falls back to catch-up.
- `pg_notify` takes a database-wide lock at commit for notifying transactions. At Vessel's write rates (a few events per check) this is not measurable.

## Modules

### Contract

```csharp
public interface IVesselModule
{
    string Name { get; }                                  // also the default deployment
    IReadOnlyList<EventSubscription> Subscriptions { get; }
    void AddRunningServices(IServiceCollection services, IConfiguration configuration);
}
```

Only a host that runs a module calls `AddRunningServices` and listens on its channels: `events` when it runs a subscription, `monitor.wake` and `activity.rebuild` when it runs the monitor. `VesselModuleRegistry.From` is the explicit list of compiled-in modules: `MonitorModule` (wake-ups only, no subscription), `NotificationsModule` (subscription `notifications`, filter `#`, the Notification Hub; see [Notification Hub](#notification-hub)) and, only with `Vessel:Messaging:Verification=true`, `VerificationModule` (subscription `verification`, filter `#`, a no-op handler whose receipts are the evidence). There is no plugin discovery. The registry refuses invalid or duplicate module names, the name `api`, duplicate subscription names and a subscription owned by another module.

### Add an event subscription

1. **Choose the owner and name.** The subscription belongs to a module (existing or new). Its name and filters are permanent; a later filter change means a new name. Use the narrowest filters, for example `["play.*", "discrepancy.*"]`.
2. **Write the handler** implementing `IVesselEventSubscriber`:
   - database-only effects, idempotent on `message.Id`; it runs inside the dispatcher's unit, so no HTTP or object-storage calls (`RequireOutermost` refuses the latter);
   - return `EventHandling.Delivered`, or `Skipped` when the event no longer applies (for example superseded or no longer relevant);
   - throw `TerminalEventException` (safe, server-authored text, cut to 200 characters) for a permanent failure; any other exception is retried;
   - for external work, write durable work rows (and an outbox message) in the same transaction and send from elsewhere, never while holding the receipt lock.
3. **Declare it** in the module: `Subscriptions => [new("name", ModuleName, ["play.*"])]`, with an `EventSubscriptionLimits` override only if needed, and register the handler in `AddRunningServices`: `services.AddKeyedScoped<IVesselEventSubscriber, Handler>("name")`. Live delivery (`EventSubscriptionListener` behind the host's listening connection) and catch-up come with the host. A host that runs a subscription without its keyed handler fails at start (`EventSubscriberGuard`): a missing handler is a configuration error, never settled as a poison event.
4. **Provision before starting** the hosting worker: run `migrate` (or `provision-messaging`). The registration is created and starts at the current sequence.
5. **Run it** in a worker whose `Vessel:Worker:Modules` includes the module.
6. **Tests:** a handler unit test; a PostgreSQL test through `EventDispatcher` and `EventCatchUp` covering delivered, skipped, retried and terminal outcomes and idempotent redelivery (see `EventSubscriptionTests`); a registration test if the filter matters; optionally a live-delivery test in the `VesselEventTransportTests` style.
7. **Document** the subscription, its filter and its effects here.

### Add a worker module and deployment

Example: the `notifications` module (`NotificationsModule`), which follows these steps.

1. **Module class** in `backend/src/Vessel.Messaging/Modules/Notifications/NotificationsModule.cs` implementing `IVesselModule`, with `Name = "notifications"` (1–48 characters, lowercase letter first, letters, digits and `-`; not `api`).
2. **No commands.** There is no command framework: keep requests as rows in PostgreSQL that a worker loop finds. If such a loop needs an early start, follow the monitor wake (`IMonitorWakeSignal`, `IVesselEventOutbox.StageMonitorWakeAsync`, `MonitorWakeListener`): a payload-less `pg_notify` staged on commit, with every check done by the loop it wakes.
3. **Subscriptions** as in the previous section.
4. **Services.** Handlers and scoped services in `AddRunningServices`; worker-only hosted services (schedulers, senders) as a new `case` in `WorkerModules.AddHostedServices` (`backend/src/Vessel.Worker/Program.cs`).
5. **Registry.** Add the module to `VesselModuleRegistry.From`.
6. **Schema.** Business tables come from an EF migration in `Vessel.Persistence`, applied only by `migrate`. Nothing else is provisioned per deployment.
7. **Compose service**, same image:

   ```yaml
     worker-notifications:
       image: skorcius/vessel:api-${VESSEL_VERSION:-0.1.1}
       entrypoint: ["/app/worker"]
       environment:
         DOTNET_ENVIRONMENT: Production
         Vessel__Worker__Modules__0: notifications
         Vessel__Worker__Deployment: notifications
         # the worker service's ConnectionStrings__Vessel and identity settings
       # Never on migrate, which runs only as an explicit step (issue #180).
       depends_on:
         postgres:
           condition: service_healthy
       healthcheck:
         test: ["CMD", "/app/worker-health"]
       restart: unless-stopped
   ```

   `/app/worker-health` chooses its heartbeat file by the first module: the notifications module's file for `notifications`, otherwise the monitor scheduler's. Another module must write its own heartbeat (an `IMaintenanceHeartbeat`, which `SubscriptionMaintenanceService` calls after each pass in which every catch-up succeeded) and extend the script, or disable the healthcheck as the release check's `verifier` does. Mount the credential key ring only if the module decrypts venue tokens. The worker opens one more PostgreSQL connection to listen; size `max_connections` for it.
8. **Tests:** registry consistency; a `WorkerHostTests`-style startup test (unknown module, the listening connection); active/suspended/unknown-owner cases for its work; subscription tests; `docker compose config` for the new service; release verification if the service ships.
9. **Document** it in `deploy/README.md`, the Compose comments and here.

### Add an event type

1. Add the type string to `VesselEventValues.Types`; the store rejects unknown types.
2. Produce it with `IVesselEventSink.AppendAsync` from an actual state change in a unit of work, with a dedup key that identifies that change (revision-based when the same subject can change again), a severity, a subject and exact-string `data`.
3. Add a golden contract test from the real producer (`VesselEventGoldenTests` style), update the catalogue here and in the plan, and update the browser guards if the frontend reads it.
4. Optional additive fields keep version 1. A breaking change needs a new version, which the store's validation currently forbids, and subscribers' `SupportedVersion`.

## Worker host

`backend/src/Vessel.Worker/Program.cs`, entrypoint `/app/worker` in the API image (non-root, no HTTP ingress):

1. Reads the selected auth/identity directory configuration and `WorkerSettings` (`Vessel:Worker:Modules`, default `["monitor"]`; `Vessel:Worker:Deployment`, default the first module, never `api`).
2. Resolves the modules from the registry; an unknown name stops startup.
3. Registers Infrastructure, Identity directory, Persistence and each module's worker services, then `AddVesselMessaging(deployment, modules)` (with the listening connection) and `AddSubscriptionMaintenance()`. Directory selection is order-independent. Background work uses `IOwnerScopeFactory`; the worker no longer registers a fixed `WorkerOwnerContext`.
4. At start, `EventSubscriberGuard` refuses a running subscription without its keyed handler. The listening connection starts in the background and never blocks start: with PostgreSQL away it retries with its backoff. Nothing else is checked: there is no per-deployment storage.
5. Before the host starts, the entrypoint runs the schema check that API readiness uses (`SchemaCompatibility`): it refuses to start, prints `Vessel worker refused to start.` with the reason and exits with code 1 when the journal or identity schema has migrations the image does not know or lacks some of the image's migrations.
6. A startup failure prints only the exception type name.
7. `WorkerWatchdog`, registered last, stops the worker with exit code 3 when a module's loop makes no progress ([stale worker exit](#stale-worker-exit-issue-105)).

Replicas of one deployment each hold a listening connection and share its heartbeat.

```mermaid
flowchart TB
    subgraph Image["One image: skorcius/vessel:api-x.y.z"]
        ApiDep["api deployment<br/>Vessel.Api, no modules<br/>stages pg_notify, listens to nothing"]
        MonDep["worker, deployment monitor<br/>Modules = monitor, N replicas<br/>LISTEN vessel.monitor.wake"]
        VerDep["verifier, deployment verification<br/>release checks only<br/>LISTEN vessel.events"]
        NotDep["worker-notifications<br/>Modules = notifications<br/>LISTEN vessel.events"]
    end
    ApiDep -->|"pg_notify in the unit"| Pg[("PostgreSQL")]
    Pg -.->|"one listening connection each"| MonDep
    Pg -.-> VerDep
    Pg -.-> NotDep
    MonDep --> Maint["Every worker host:<br/>catch-up for its subscriptions,<br/>hourly retention"]
    VerDep --> Maint
    NotDep --> Maint
```

### Scheduler, leases and fencing

`MonitorScheduler` (monitor module) ticks every 30 s, or early when `MonitorWakeup` is signalled by a `monitor.wake` notification (coalesced to one extra pass):

1. System-store candidate discovery pages account/owner IDs and excludes server-wide venue deadlines. Active owners get fresh assigned scopes for `MonitorCoordinator.DiscoverAsync`; one owner's directory, discovery or claim error does not abort later owners. It starts/idles/reschedules accounts, ends expired watches and settles disabled/source-less work as `superseded`.
2. `ISystemMonitorStore.DueCandidatesAsync` pages due rows across owners (`NextRunAtUtc` reached or a pending request, no live lease, not behind a server-wide venue deadline) in (due, owner, account) order without locks. Pages omit no due row, so the keyset continuation never passes unexamined work; it persists across ticks within a bounded scan cycle that only considers work due by the cycle's start, then wraps, so accounts skipped during a cycle are revisited and recurring work cannot starve them. A tick reads at most 10 pages of 100 and resumes on the next tick; owners at capacity are skipped in memory for the rest of the tick. Background admission claims each candidate in its own owner-scoped transaction with `SKIP LOCKED`, in account-then-monitor order, so one blocked account does not stall later owners. API admission still waits. A venue found full is skipped for the rest of this tick.
3. Each claim checks the owner's read budget: an advisory lock `vessel-monitor-budget:{owner}` and fewer than two running leases. The limit remains two concurrent account reads per owner across workers/API Refreshes. A second advisory lock serializes admission per venue and counts live runs across owners/processes against `VenueReadConcurrency` (default 4). The scheduler process uses `WorkerConcurrency` (default 2); adding replicas never bypasses the database budgets. A manual Check queues even at capacity; only claiming consumes a lease.

   October 22 (Phase 2, item 6): a scheduled claim for an account that is eligible only because it keeps its execution history (no Play, watch or discrepancy work) runs behind protection checks.
   - Each tick claims protection work first. Due accounts with only kept history wait for the rest of the tick, and then leave one of the process's worker slots free when it has more than one.
   - Such a claim needs one of the owner's two slots left free, and fewer than `VenueReadConcurrency − ProtectionHeadroom` live runs on the venue (`ProtectionHeadroom`, default 1). The headroom never takes a venue's whole capacity: at most `VenueReadConcurrency − 1` slots are kept (Sol round 1 on 6a).
   - Owner Checks and Refreshes keep the plain budgets.
   - Owner-started backfills (item 6b) and then scheduled funding reads (October 22, item 9c) are claimed last, in runs of their own, with the same headroom and free slot; see [coverage signals](#coverage-signals).
   - Each of these two passes keeps its own place across ticks (`DueQueue`, item 9c Sol round 1): it pages its keys-only discovery after the last candidate it examined, so candidates it skips (suspended owners, capped owners or venues, refused claims) never hide the accounts after them. A tick that began part way starts again from the beginning at the end, once; a tick reads at most the same page budget as protection discovery.
4. A claim increments `Generation` and sets a 5-minute lease; `MonitorRunExecutor` renews it every minute and cancels the run if renewal fails.
5. Every write of results checks `Owns(generation, holder)` under the account lock. A worker that lost its lease cannot apply late results; an expired lease is recovered by the next claim.
6. After a productive discovery/claim pass, the scheduler writes its deployment heartbeat; it never depends on a user being present. `MonitorLease.OwnerId` fixes the owner of execution/renewal scopes.

### Monitor wake

The plan's `RunAccountMonitor` is the pending request row in `monitor_accounts` (request ID, trigger, `ManualState = pending`), written by an accepted Check. The same transaction stages an empty `pg_notify` on `vessel.monitor.wake`, which PostgreSQL delivers only with the commit. `MonitorWakeListener` reads nothing and only wakes the scheduler; the scheduler pass finds the row, rechecks the owner's status, and claims it under the account lock, so the request ID alone de-duplicates. It never reads a venue. A lost notification costs at most one 30-second tick. (Until this change the notification carried a JSON `MonitorAccountCommand` that a listener validated before the same wake; the scheduler already repeated every check.)

### Activity rebuild (issue #182)

The monitor module also runs `ActivityRebuilder`, which keeps the Activity read model current ahead of reads (see
[Activity operations](activity-operations.md#december-9-2026-rebuilt-by-the-worker-182) for what is built). It uses the
scheduler's loop: one sweep at start, one every `Vessel:Activity:RebuildInterval` (default 15 s), and one early, coalesced,
when `ActivityRebuildWakeup` is signalled by an `activity.rebuild` notification. An API read sends that notification,
payload-less, when it serves an account whose part is out of date (another builder held it, or the read's own rebuild
failed); nothing else is needed, because the sweep finds such accounts itself.

1. A sweep pages the active owners (`IJournalOwnerDirectory`), rechecks each one's status and opens an assigned owner scope.
2. In it, `ActivityReadModel.StaleAsync` lists the enabled real accounts whose part is not current, and
   `TryRefreshAsync` rebuilds each one under its claim (transaction advisory lock `vessel.activity-projection:{account}`,
   taken without waiting). An account another replica, the API or `activity-rebuild` holds is skipped until the next sweep.
3. An account whose build fails is logged with its ID and the exception type and left to the next sweep; the owner's
   other accounts are still rebuilt. A transient database error (an outage) fails the whole owner instead, which is
   logged and does not stop later owners.
4. Progress (`WorkerProgress`, name `activity`) advances after each owner swept, also when some of its accounts failed,
   and after a sweep that found no active owner. A sweep in which every owner hit an outage is not progress, so a worker
   cut off from PostgreSQL still exits for a restart. The watchdog watches it with `StaleExitAfter` whenever the monitor module runs with `Vessel:Activity:ReadModel`
   `Projection`.

With `Vessel:Activity:ReadModel=Memory` the loop does nothing. Replicas need no coordination beyond the claim; the
rebuild writes only the read model's own tables, never imported facts or events.

### Maintenance

`SubscriptionMaintenanceService` runs in every worker host, never in the API: catch-up for each subscription the host runs, every `min(CatchUpInterval)` of those subscriptions (1 hour when it runs none), and retention for all event-cursor owners (suspended included) hourly. Catch-up scans owners in keyset pages of 100 and dispatches only Active owners; skipped owners do not stall paging, and it wraps at the end. Both are replica-safe: receipts are claimed with row locks and `SKIP LOCKED`, low-water marks under the subscription row lock, floor decisions under the owner's retention advisory lock. Failures log the exception type and subscription name only.

### Heartbeat and health

- After each productive pass the monitor scheduler writes `<unix seconds> <timeout seconds>` to `Vessel:Monitor:HeartbeatFile` (written to a temporary file, then moved) and upserts `server_monitor_heartbeats(deployment, seen_at)` through `IServerStateStore`. If either fails, it deletes the file and the pass fails.
- `/app/worker-health` passes when the file is readable, has two numeric fields and its age is between 0 and the timeout it records.
- The API reports `workerOnline` when a monitor deployment heartbeat is at most `Vessel:Monitor:HeartbeatTimeout` old. Only the monitor scheduler writes `server_monitor_heartbeats`, so any deployment that runs the monitor counts and a non-monitor worker cannot make monitor health green; no host lists the deployments.
- Logs carry IDs and exception type names, never payloads, venue messages or secrets.

### Stale worker exit (issue #105)

The health check only marks a container unhealthy, and Compose never restarts an unhealthy container. So each worker also runs `WorkerWatchdog`: when one of its modules has made no progress for its limit, it logs `The {module} loop made no progress for … Stopping the worker with exit code 3 …` at Critical, stops the host and the process exits with code 3, so `restart: unless-stopped` starts a new one. A shutdown that does not finish within the host's shutdown timeout (30 s) plus 10 s ends the process with a fail-fast exit, also non-zero.

- **Progress** is the moment a module writes its heartbeat (`WorkerProgress`): the monitor scheduler after a productive pass, the monitor module's Activity rebuild after each owner it swept (watched as `activity`, issue #182), the notifications maintenance after a productive catch-up pass, the paper scheduler after a tick. The paper scheduler also counts each finished candle read inside a tick, failed or not, because one tick reads one window after another. Before the first heartbeat, time counts from the watchdog's start, which comes after every other hosted service has started. Modules without a heartbeat (`verification`) are not watched.
- **Limit**: `Vessel:Worker:StaleExitAfter` (default `00:10:00`, 2 minutes to 2 hours), never less than the module's own heartbeat timeout, so the container is reported unhealthy first. The watchdog checks every 30 seconds, so the exit comes between the limit and the limit plus 30 seconds.
- **Why 10 minutes.** A module's normal gap is 30 seconds: the monitor scheduler tick (`MonitorOptions.SchedulerTick`), the catch-up interval (`EventSubscriptionLimits.CatchUpInterval`) and the paper tick (`Vessel:Paper:SchedulerTickSeconds`). The longest legitimate wait inside one step is 20 seconds: a venue read at its whole-read deadline (`BoundedJsonHttp.Deadline`, the same as the venue `HttpClient` timeout). Monitor claims never wait on the paper worker's candle read, which counts as one used venue slot (`vessel-venue-paper-read:{venue}`). The other waits do not block a loop: a venue at its machine-wide capacity or behind a venue deadline (at most 1 hour) is skipped for the tick, not waited for; monitor runs, backfill pages (five reads of 20 seconds) and funding reads run on leases outside the scheduler tick, which never awaits them; venue reads never run inside a transaction or lock (Refresh and Check read under a lease, credential verification outside the lock), so a database lock is held only by a short unit; the paper worker's per-Play cadence (60 minutes by default) only decides which Plays are due, and its tick still writes a heartbeat every 30 seconds. 10 minutes is 20 normal gaps and 30 back-to-back 20-second waits. The longest configurable heartbeat timeout is 10 minutes for monitor and notifications and 15 minutes for paper; the limit follows it when it is longer.
- **Outages.** A module's heartbeat also stops when every owner's work fails, for example while PostgreSQL is unreachable. The worker then exits after the limit and restarts; at start it reads the schema, fails while the database is away, exits with code 1 and is restarted by Compose with its growing delay until the database returns. A lost listening connection does not stop the heartbeat: the listener reconnects on its own (see [Without a broker](#without-a-broker-issue-99)).

### Without a broker (issue #99)

Issue #98 measured (November 17, 2026) that with RabbitMQ unreachable at start, neither the API nor the monitor worker started: each failed with `BrokerInitializationException` after about 95 seconds, and the account the scheduler had claimed kept its 5-minute lease. The owner decided on November 20, 2026 to remove the broker (issue #99). The hosts now need only PostgreSQL:

| Question | Answer | Basis |
|---|---|---|
| Do the API and the monitor worker start with only PostgreSQL? | Yes, at once: no broker setting exists. The API serves `/health/ready` 200, the first scheduled run succeeds and every event it appends reaches the subscriber once, live. | `MonitorEndToEndTests.Api_and_monitor_worker_start_with_only_postgresql_and_a_check_wakes_the_worker`, `WorkerHostTests.Monitor_worker_starts_with_only_postgresql_and_listens_on_its_own_connection` |
| How fast is live delivery? | Append to settled receipt: under 2 s at the 95th percentile over 20 events, both in the integration test and in the packaged release check (measured in the database from `detected_at` to `settled_at`). Catch-up could not be this fast: its discovery grace is 30 s. | `VesselEventTransportTests.A_notification_wakes_live_delivery_well_before_catch_up_could`; `scripts/verify-release.py` (`delivery_latency`) |
| A Check while no worker listens? | `202`; the pending request waits in `monitor_accounts` and the next scheduler tick runs it. | `MonitorEndToEndTests.A_lost_listening_connection_only_delays_a_check_to_the_next_tick_and_reconnects` |
| The listening connection is killed? | The listener logs one warning by type, reconnects after 1 s and later Checks wake the worker again; an event appended meanwhile is delivered live after the reconnect or by catch-up. | `VesselEventTransportTests.A_killed_listening_connection_reconnects_and_live_delivery_resumes`, the same `MonitorEndToEndTests` test; `verify-release.py` and `e2e-full-stack.py` (step `8-listener`) |
| An event nobody heard (no listener, stopped listener, stopped subscriber)? | Catch-up delivers it from PostgreSQL. | `VesselEventTransportTests.Catch_up_recovers_events_whose_notification_no_listener_received`; `verify-release.py` (stopped Notification Hub, verifier stopped across backup and restore) |
| A notification for a rolled-back unit? | Never delivered: PostgreSQL drops it with the transaction. | `VesselEventTransportTests.Event_and_notification_commit_together_and_reach_a_verification_subscription_once`, `WorkerHostTests.A_monitor_request_notifies_the_worker_only_when_its_pending_row_commits` |

## Monitor

### Run lifecycle

```mermaid
sequenceDiagram
    participant Browser
    participant Api as API
    participant Pg as PostgreSQL
    participant Sch as MonitorScheduler
    participant Run as MonitorCoordinator
    participant Venue
    Browser->>Api: POST /api/accounts/{id}/monitor/run
    Api->>Pg: lock account and monitor row, admit (manual), pg_notify monitor.wake
    Api-->>Browser: 202 requestId and monitor (pending)
    Pg->>Sch: notification on commit; listener validates owner, wakes scheduler
    Sch->>Pg: discover, ClaimDueAsync with SKIP LOCKED, lease generation
    Sch->>Run: RunAsync(lease), renewed every minute
    Run->>Pg: capture revisions, commit monitoring baseline
    Run->>Venue: account, positions and fills read (no transaction)
    Run->>Venue: order read when the venue has Orders
    Run->>Pg: unit of work under account lock, check lease and revisions
    Note over Run,Pg: import, reconcile links and lifecycle, update watches, evaluate discrepancies, complete row, append events
    Run->>Pg: commit delivers the events' notifications
    Browser->>Api: SSE stream sees monitor.run-completed
```

1. **Capture** the account, credential revision and current `monitor_accounts` row; stop if the lease is no longer owned.
2. **Eligibility.** A check whose account no longer has work is superseded before any read.
3. **Baseline.** `EnsureMonitoringBaselineAsync` commits the account's watch baseline and known fill identities before the first adapter call, so pre-watch fills never become events.
4. **Venue deadline.** If another account learned a venue-wide `Retry-After` since the claim, the check stays pending until it passes (a Refresh answers 429).
5. **Reads** outside any transaction: the sync adapter, then the order reader when the venue descriptor has `Orders`. Read-only credentials are checked first; a refused or missing one leads to `credential-error`.
6. **Apply** in one unit under the account lock, discarded as superseded when the lease, enabled state, `SettingsRevision`, source, venue or credential revision changed, or a newer observation is already stored. Otherwise import the snapshot and fills, retain and reconcile orders, update watches, evaluate discrepancies, complete the row and append events.

A settings change of any kind (rename, portfolio move or unlink, disable, delete) bumps `SettingsRevision`; together with a credential save, it discards an in-flight Check or Refresh as superseded.

### Outcomes

| Outcome | Monitor row | Event |
|---|---|---|
| Succeeded | `live`, or `degraded` with incomplete coverage, or `credential-error`; failures reset; next run after the interval ±10%; cooldown starts | `monitor.state-changed` if the state changed; `monitor.run-completed` `succeeded` for an owner Check |
| Failed | First and second consecutive failure retry after 1 and 3 minutes, then the interval; `degraded`, `stale` from the third consecutive failure; a credential failure stops scheduling until the credential changes; cooldown starts | as above, `failed` |
| Superseded | Not a failure: state, backoff and last success kept; a scheduled run retries after 1 minute; cooldown starts | as above, `superseded` |
| Deferred by a venue deadline | Still pending | None |

The API also projects `stale` when a `live` row's last success is older than twice the interval. A failed owner Check is reported through the monitor state, not as an HTTP error: Check answers 202 and the run happens later.

### Admission, cooldown and triggers

- One admission gate per account (`MonitorAccount.Admit`), stored in `monitor_accounts` (`ManualState` `idle`, `pending` or `running`; `Trigger` `manual`, `refresh`, `monitor` or `confirmation`; `RequestId`; `NextManualAllowedAtUtc`). The API exposes `runTrigger` as `owner`, `refresh` or `scheduled`.
- Owner Check and Refresh are refused with 429 and `Retry-After` while a run is pending or running, during the cooldown (`Vessel:Monitor:ManualCooldown`, from every completion including failures), or behind a venue deadline. Check answers 409 for an account without eligible work. The cooldown never gates scheduled or confirmation claims.
- Check answers 503 "The monitor is offline; try again later." when the worker heartbeat is older than `HeartbeatTimeout` (the same signal as `workerOnline: false`), after the 409 and 429 checks; nothing is recorded. Refresh runs in the API and does not need the worker.
- Pending (unclaimed, unleased) check work that has been due for `Lease` (5 minutes) plus `HeartbeatTimeout` no longer gates Check or Refresh admission: admission returns it to idle under the account and monitor locks. Its due time stays in the past, so a returning worker's next scheduled claim still runs it as a scheduled run under a new request. An expired owner Check completes its own request with `monitor.run-completed` `superseded`, appended in the admitting transaction just before the new request replaces it; a refused admission (429 or the offline 503) rolls back and records neither the release nor the event. Running or leased work and the cooldown are unchanged.
- Venue 429 deadlines are server-wide in `server_venue_deadlines(venue_id, retry_after_until)`, through `IServerStateStore`. Since trk #185 the adapters' shared `BoundedJsonHttp` stores the deadline of every 429 it meets, from any port (candles, market context, catalogues and market sources included), and every venue request from any process waits for it; monitor claims, Refresh, discovery and credential verification also check it before they start. Deadlines commit in an independent transaction even if the caller rolls back. A missing or invalid `Retry-After` counts as 60 s; every deadline is clamped to at most 1 hour; a shorter later deadline never shortens a longer one.
- **Shared request budget (trk #185).** Every venue request first takes its declared weight from one token bucket per venue in `server_venue_budgets(venue_id, tokens, available, refilled_at, busy_until)` (`VenueRequestBudget`, `IVenueBudgetStore`), in one autocommit `INSERT … ON CONFLICT DO UPDATE … RETURNING` that refills the bucket, checks the venue deadline and takes the weight; the row lock lasts that statement only, so every API and worker replica spends the same budget. The refill is timed by the database's `statement_timestamp()`, never a replica's clock (only a test's injected `TimeProvider` replaces it); venue deadlines stay on the callers' clock. The bucket refills at `Vessel:VenueBudget:WeightPerMinute:<venue>` and holds 30 seconds of it. Monitor runs (`MonitorCoordinator.RunAsync`: Check, Refresh, scheduled funding, backfill) mark their flow with `VenueReadScope.Monitor()` and may spend the whole bucket; every other read (charts, market context, catalogues, market sources, discovery, verification, Paper) leaves `MonitorReservePercent` of it. A standard read waits for budget at most 2 s in all, over every request of the read (the outermost `BoundedJsonHttp` read clock sums its waits), so with its 20 s deadline it answers inside the browser's 25 s timeout; a monitor request waits at most 15 s each. Every wait pauses the 20 s read deadline. Past that the read fails with `VenueRateLimitException { SharedBudget = true }`, which is never stored as a venue deadline: charts, market context and the instrument catalogue answer the usual 429 wait notice, and Paper skips the venue until a later tick without recording a read failure. A refused **monitor** read also stores `busy_until` (when the bucket would have served it, at most a minute ahead) on the venue's row: `SystemMonitorStore` offers no check, backfill or funding candidate on that venue before it, and a scheduled or owner check that finds it at its start stays pending behind it. A check (not a Refresh) refused partway is postponed the same way (`DeferThrottledLeaseAsync` with the refusal's time): pending, `NextRunAtUtc` at the refusal's time, no failure counted, no state, error or owner cooldown change, no venue deadline. A Refresh refused before it imported anything (trk #210) is released the same way: no sync failure, no state or error change, no owner cooldown change beyond a stored venue deadline, and no venue deadline of its own; the owner gets 429 with `Retry-After` at the refusal's time and the ProblemDetails `code` `venue-busy`, and the browser retries it then (at most three times). If the run lost its lease before it could be released, the Refresh answers 502 as an interrupted run, not `venue-busy`. While the venue's `busy_until` lies ahead, Refresh admission answers `venue-busy` with that time straight away, before the read-capacity slot or any venue read, and records nothing, so a second tab, a batch or a scripted client cannot spend the budget the scheduled checks need. A budget refusal of a Refresh's order read keeps the committed import with the notice "the venue was busy, so the order check was deferred". Backfill and funding stay due. A venue's own 429 still fails a check, counts toward `degraded`/`stale` and stores the venue deadline. Weight a response adds for its size (Hyperliquid fills, orders and funding per 20 items, candles per 60) is taken from the bucket as soon as the response is parsed, by a charge-only take; only if that statement fails does the next request from the same process pay it. The read-capacity slots (`VenueReadConcurrency`) still cap concurrent account runs beside it.
- A scheduled run that starts before an accepted Check covers it; duplicate or late wakes cannot start another run for the same request ID.

### Refresh versus check

| | Owner Refresh (`POST /api/accounts/{id}/sync`) | Check (owner, scheduled, confirmation) |
|---|---|---|
| Where | Synchronous in the API, on its own lease (`api-…` holder) | Worker |
| Shares | Admission gate, cooldown, two-read budget, venue deadlines | Same |
| Does | Imports snapshot, fills and orders; records its import's fill continuity (can set the history gap, advances the watermark); fences older results | Also reconciles links and lifecycle, updates watches, evaluates discrepancies; records fill continuity the same way |
| Leaves alone | Monitor state, backoff, last success, consecutive failures, due time, credential revision; never clears a gap | — |
| Refused or abandoned | Answered to the owner (429, `venue-busy` 429 when the shared budget refused it, or 502); never replayed by the worker; a crashed API's lease is released, not replayed | Pending requests survive restarts |
| Interrupted by the caller (request abort, shutdown, lost lease renewal) | Lease released with the cooldown; no venue sync failure is recorded (the account keeps its sync status). If the snapshot was already applied, the order-coverage notice records that the order check did not complete. Venue deadlines and `HttpClient` timeouts are not caller cancellation and still record a sync failure | Superseded, not failed |

October 19 (owner decision 10, Phase 0 item 0.4b): Refresh used to leave gap evidence alone, so fills it retained looked like a gap to the next check. Every import, Refresh included, now records its fill continuity in the unit that retains its fills; see [coverage signals](#coverage-signals). Everything else Refresh leaves alone stays check-only.

### Watches

Linked exits (stops, targets, exits) and entries of Closed, Cancelled or Unresolved Plays are watched in `monitor_exit_watches`, from the later of the Play's end and the link change; a relinked order starts a new watch, and so does a Play that ends again (an Unresolved Play declared a second time after a return to Open). An Unresolved Play's end is its declaration.

- A read that reports the specific order filled, cancelled or rejected ends the watch (`terminal`), whether or not the read covers the whole book.
- Absence ends it (`absent`) only on a complete current open-order read. Only a current-book row (status time equal to the read time) proves the order still rests; historical `Open` rows do not.
- After `Vessel:Monitor:WatchLifetime` without proof the watch ends `unverifiable`: visible, never resolved, never a claim that the order is gone.
- Watches keep the account eligible for scheduled checks while they last; dismissing a warning does not stop them.

### Coverage signals

- `PerpetualVenueReadResult.OmittedExecutions` counts in-scope executions an adapter read but left out because a fact was missing or unverifiable: Lighter fills without reported P&L or with unverified or nonzero fees; Hyperliquid fills on a primary contract the catalogue does not list; RISEx fills on a USDC market the catalogue neither lists nor proves out of scope. Any omission makes the run `degraded` and fill-derived checks unknown.
- **History gaps.** Every import, Refresh included, checks continuity against the newest fill known before it: the later of the watermark `NewestFillAtUtc` and the newest retained fill. When the fill response is truncated and its oldest raw fill is newer than that boundary (or none is reported), `HasHistoryGap` is set, and checks are `degraded` ("fills may be missing") while it stays set. A first import never sets it, and a Refresh with unknown truncation records nothing. Each import advances the watermark to the newest fill it read.

  The gap is sticky. A Refresh never clears it, and no successful read alone does: a check clears it only when an adapter reports complete fill history (`FillHistoryComplete`), which none does today. Gaps stored before October 19, false ones included, stay until a recovery rule exists.
- **Coverage ledger (October 22, Phase 2, item 6).** Every import also records its coverage in `account_fill_coverage`, in the same unit and by the same rule: what it requested (the venue's recent window, so no start), whether the venue's cap was reached, the span it proves continuous and the gap it may have skipped.
  - A continuous import covers from the earlier of the boundary and its oldest raw fill to its read time. A gap runs, in execution time, from the boundary to the oldest raw fill, with an unknown end when none is reported, so venue clock skew never inverts it; the import covers from that fill. A first import covers from its oldest fill and has no gap. Unknown truncation records the request only.
  - Consecutive continuous imports of one source (Refresh or check) extend one record, with an import count, so the ledger grows with gaps and changes, not with every scheduled read. A later read reaching further back moves the record's start back.
  - Each gap is also an `account_history_gaps` row. The same gap found again from the same execution (out-of-scope fills keep the boundary where it was) widens the open one rather than adding a copy; each import's record keeps its own evidence. A gap closes only when a read proves its span covered; a successful call alone never closes one. Only a check's verified complete history (`FillHistoryComplete`) closes gaps today, as only a check clears the gap flag; item 6b adds the backfill that can. A gap flagged before the ledger was migrated in with unknown ends.
  - `GET /api/accounts/{id}/history-coverage` (real only; paper 409; disabled accounts show none) returns the opt-in, open and recently closed gaps and the latest records, at most 50 of each.
- **Backfill (October 22, Phase 2, item 6b).** The owner starts a backfill of one open gap (`POST /api/accounts/{id}/history-gaps/{gapId}/backfill`, real only; 202 with the backfill) on a venue with the `FillHistory` capability: Hyperliquid's `userFillsByTime`, at most 2,000 fills a page and only the latest 10,000 fills served. One backfill at a time per account (`account_history_backfills`); a closed gap or one beyond the venue's reach is a 409.
  - **Runs of its own (Sol round 1).** A backfill is not part of a check. The scheduler reads due backfills last, after protection checks and kept-history reads, and only while a worker slot stays free of them (`ISystemMonitorStore.DueBackfillsAsync`, keys only). `ClaimBackfillAsync` admits a run with trigger `backfill` only when the account has no other run, the backfill's next page is due, the venue has no deadline and the claim leaves the same protection headroom and owner slot as a kept-history read. The run reads up to five pages, each read outside any transaction and applied in its own unit fenced by the lease and unchanged settings, then releases its lease. It never moves the check schedule, attempt time, state or cooldown (`MonitorAccount.Background`), and the browser shows it as a scheduled run. Each read paces the next run a minute later (`HistoryBackfill.Pacing`). A rate limit defers the venue and leaves the backfill queued; other read failures count, and three in a row stop it.
  - **Paging and witnesses.** Every page reads to now, from the newest raw time read so far, inclusive. The first page starts at the newest execution Vessel retained at or before the gap's start and must return every retained execution at that time again; each later page must return every raw row the previous page ended on (by the venue's execution ID, Hyperliquid's `tid`). The window is exhausted only by a page with nothing newer than its cursor, below the page limit. A full page at one time, or more rows than the venue serves, stops the backfill: neither can be proven.
  - **Proof.** When the first page returns its witnesses, the venue still serves the gap's start and an exhausted window proves the span from it to the last page's time. When it does not, only from the oldest row read is proven, and the span before it is beyond the venue's reach. A later page without its witnesses means the reach moved while the backfill read: only up to the cursor is proven. A gap of unknown range reads from the epoch and proves the whole history only when it ends exhausted, with continuity kept and fewer distinct rows than the venue serves.
  - **Conclusion against the gaps as they stand.** The `backfill` coverage record states what was proven; the backfill settles gaps itself (a complete backfill record does not close gaps the way a check's does). Whole-history proof applies to every open gap, otherwise only to the backfill's own. Each covered gap closes, and what the span does not cover stays open as its own gap: before it, beyond the venue's reach when the venue no longer serves it; after it (a widened gap or broken continuity), open to another backfill. A gap of unknown end is bounded by the latest import that found it, or for a gap from before the ledger by when it was recorded. Executions the adapter could not verify keep the gap open. The account's gap flag clears only when no gap is left open.
  - **No notifications.** The fills go through the import's deduplication and conflict rules without touching the snapshot or sync state, are marked `Backfilled` and claimed as history in the same unit, under the owner's own trigger: no `execution.filled` is ever drafted for them, now or when their order is linked later. A later check may still open or close a Play from them; when the deciding fill (the first entry for Open, the latest exit for Closed) is backfilled, the event's source trigger is `history`, which no notification rule announces. A backfill creates no Play or thesis.
- **Funding schedule (October 22, Phase 2, item 9c).** The worker reads settled funding every `Vessel:Funding:Interval` (6 hours by default) for enabled real accounts with a source, on venues with a funding reader (`IVenueRegistry.Funding`, a capability, never a venue name), that have an Open venue Play of any origin or keep their execution history. Paper and disabled accounts are never read, and owners must be Active in either auth mode.
  - **Runs of its own.** After protection checks, kept-history reads and backfills, and only while a worker slot stays free of them, the scheduler pages `ISystemMonitorStore.DueFundingAsync` (keys only, for the funding venues it found in an owner scope). `ClaimFundingAsync` admits a run with trigger `funding` in the owner's scope only when the account is eligible, has no other run and no due check of its own (a due check always goes first), its read is due, the venue has no deadline and the claim leaves the kept-history headroom and owner slot. Like a backfill it never moves the check schedule, attempt time, state or cooldown (`MonitorAccount.Background`), shows as a scheduled run and releases its lease when done.
  - **The read.** The Refresh's own funding read (`MonitorCoordinator.ReadFundingAsync`): 9a's windows from the stored cursor with the same bounds, outside any transaction, and no account or order read. A venue that needs a read-only credential is not asked without a usable one. The result is applied in one unit under the account lock, fenced by the lease and the settings revision, source, venue and credential it was read with, through `IWorkspaceStore.SaveFundingAsync`, which deduplicates settlements and merges coverage as a Refresh does.
  - **Next due.** `monitor_accounts.NextFundingAtUtc` (migration `FundingSchedule`), null until the first read and so due at once. Any finished read, failed or not, sets it an interval later; a rate limit (which defers the venue as elsewhere), a venue deadline found before reading, a superseded result or an interrupted run leaves it due. Only a funding run moves it.
  - **Quiet.** A failed read keeps the last window and stores the Refresh's fixed notice; only the exception type is logged. Funding is not an event, so nothing is announced, and Play attribution, Review, sizing and Activity's rules are unchanged. See [venue funding](venue-funding.md#refresh-and-storage).
- **Allocations (October 23, Phase 2, item 11, Sol round 1).** The discrepancy facts carry the owner-confirmed fill allocations naming the evaluated Plays or on the loaded fills (`MonitorDiscrepancyFacts.Allocations`, read in the check's unit). The per-Play protection checks (`protection.missing`, `.cancelled`, `.short`, `.excess`, their grace and the recorded stop coverage) read the Play's quantity by the allocation read rule (`FillAllocations`): a Play a flip opened through an entry line, with no entry link, is checked like any other, and a shared exit leaves each Play its own part. A split order's unallocated execution leaves the quantity unknown. A fill with a current allocation is assigned, so never `fill.unlinked`. The instrument's position comparison (`position.*`) still reads linked fills only, as accepted: a Play reached only through lines leaves it unknown, never a false mismatch.
- Incomplete positions, open orders or fill windows also degrade the run. Structurally unknown discrepancy coverage does not.
- **Current book (October 19, Phase 0 item 0.4c).** On a venue whose descriptor lacks `CurrentOrderBook` (RISEx), the order read is history only, so `OpenOrdersComplete: false` no longer degrades the run by itself: the book-dependent per-Play checks do not run and protection coverage is recorded as unsupported, "current book not read". Every other reason above still degrades it.
- **Stop coverage.** Each evaluated check replaces the account's `monitor_coverage` rows in its unit, under the account lock: one per Open Play, `known`, `shared`, `unknown` or `unsupported`, with the check time, a reason and per-level stop evidence. Reads project `stale` after twice the interval. Failed, superseded and refresh runs leave the rows as they are. See the [monitor plan](play-monitor-plan.md#stop-coverage).

### Housekeeping invariant

An evaluated check settles discrepancy work inside the evaluator. Every other lease-owned outcome settles it exactly once through `SettleDiscrepanciesAsync`: a failed, discarded or interrupted check interrupts pending confirmations and ages work; a venue deferral, a check superseded before its read and any Refresh only age work. Eligibility is recomputed afterwards, so an account without remaining work goes idle. Because scheduled claims ignore the cooldown and Refresh never moves the due time, owner activity cannot postpone a due check.

### State identity

`monitor_accounts.StateRevision` increments under the account and monitor lock whenever the persisted state changes (run outcomes, discovery, credential changes) and keys `monitor.state-changed`. It is separate from the lease `Generation`, which only fences runs. API-derived `stale` and `offline` are projections; reads never create events.

## Discrepancies

`MonitorDiscrepancyService` observes; it never changes executions, links or Play status. Records are `play_discrepancies`, one per account, kind and subject.

### Kinds

| Kind | Scope | Severity |
|---|---|---|
| `protection.missing` | Play | critical |
| `protection.cancelled` | Play | critical |
| `entry.orphaned` | Play | critical |
| `protection.short` | Play | warning |
| `protection.excess` | Play | warning |
| `protection.orphaned` | Play | warning |
| `level.drift` | Play | info |
| `position.missing` | Account and instrument | critical |
| `position.opposite` | Account and instrument | critical |
| `position.short` | Account and instrument | warning |
| `position.excess` | Account and instrument | warning |
| `fill.unlinked` | Account and instrument | warning |
| `position.unprotected` | Account and instrument | warning |

Conditions are in the [plan](play-monitor-plan.md#discrepancies). `fill.unlinked` lists at most 20 fills and instrument-level details at most 50 Plays; counts, totals and fingerprints cover all. Details larger than 16,000 bytes are treated as unknown.

### Protection rules

- **`OrderMechanics`** classifies orders from the adapters' normalized type and trigger facts: `Plain`, `Stop`, `TakeProfit`, `UnknownTrigger`. The matcher, manual link validation and the monitor share it. Only `Stop` establishes protection; a target never does; an unknown trigger leaves coverage unknown. Manual linking refuses a take-profit for a stop level, and the matcher does not auto-match one.
- **Shared whole-position stops** cover sibling Open Plays only on the same account and native contract, as a real stop, closing on the compatible side, and only when the venue position equals the expected total; otherwise coverage is unknown, never critical missing.
- **Netting.** Opposite Plays that net out on a one-way account have unknown per-Play protection.
- **Reduce-only** orders do not count towards `protection.excess` for a sole Open Play on the instrument.
- **Precedence.** `protection.cancelled` supersedes `protection.missing` and `protection.short` for the same orders.
- **Unknown is not degraded.** Structural unknowns neither open nor resolve and do not degrade the run; missing or stale evidence does.
- **Omitted executions** and a recorded fill-history gap make fill-derived position, protection-quantity and unlinked-fill checks unknown.

### Lifecycle

`DiscrepancyLifecycle.Apply(record, input)` (Domain) is the only way a record changes. It is deterministic and free of I/O. Inputs: fresh present, fresh absent, incomplete, expiry tick, dismissal. A record has three independent aspects: `State` (`candidate`, `open`, `resolved`, `dismissed`), outstanding confirmation work (`PendingFingerprint`, `PendingSinceUtc`) and the last announcement (`PublishedTransition`, `PublishedRevision`). `unverifiable` is an outcome (`UnverifiableAtUtc`, DTO `outcome`), not a state.

```mermaid
stateDiagram-v2
    [*] --> candidate: fresh present, new subject
    candidate --> open: same evidence again at least 60 s later, opened
    candidate --> resolved: fresh absent, silent
    open --> open: fresh present, details updated silently
    open --> resolved: fresh absent, resolved
    open --> dismissed: owner dismissal, dismissed
    resolved --> open: changed recurrence confirmed, opened
    dismissed --> open: changed evidence confirmed, opened
    candidate --> unverifiable: unobservable past the lifetime
    open --> unverifiable: unobservable past the lifetime
    unverifiable --> resolved: fresh absent, resolved
    unverifiable --> dismissed: owner dismissal, dismissed
    unverifiable --> open: fresh present clears the outcome
    note right of unverifiable
        An outcome flag on a record with
        outstanding work, announced once as
        discrepancy.unverifiable
    end note
```

| Record | Input | Result | Announced |
|---|---|---|---|
| any | fresh present or absent | Clears `UnverifiableAtUtc`; sets `LastObservedAtUtc` | — |
| `open` | fresh present | Details and fingerprint follow the evidence | nothing |
| `dismissed`, same fingerprint | fresh present | Stays dismissed | `dismissed` only if the last announcement was `unverifiable` |
| `candidate`, `resolved`, or `dismissed` with changed evidence | fresh present | Starts or continues confirmation (on its condition for `protection.short`, `protection.missing`, `protection.cancelled` with no linked stop resting, `protection.excess`, `position.short`, `position.excess` and `position.unprotected`, below); once observed at least 60 s after the uninterrupted sequence began: `open`, `OpenedAtUtc` = sequence start, new revision | `opened` |
| `resolved` | fresh absent | Unchanged | `resolved` only if an `unverifiable` announcement is open |
| other | fresh absent | `resolved` | `resolved` if publicly open (last announcement `opened` or `unverifiable`), else silent |
| any | incomplete | Confirmation sequence restarts; work kept | nothing |
| with work | expiry tick, `now − LastObservedAtUtc ≥ UnobservableLifetime` | `UnverifiableAtUtc = now`; confirmation sequence cleared | `unverifiable` |
| publicly open | dismissal | `dismissed` with the note (pending evidence becomes the dismissed evidence) | `dismissed` |
| `dismissed`, not publicly open | dismissal | No-op | nothing |
| other | dismissal | Rejected: 409 | nothing |

Every announcement increments `Revision` and keys the event `discrepancy:{id}:{revision}:{transition}`. Anything ever announced stays visible (`Visible`), and every `opened` or `unverifiable` announcement gets exactly one matching close (`resolved` or `dismissed`). A repeated delivery of the same source snapshot is not independent confirmation.

**Confirmation on the condition (October 22, 2026, Phase 2, D-19; extended October 23 and November 17).** Six kinds, and `protection.cancelled` while no linked stop rests, confirm on their condition (`DiscrepancyInput.ConfirmsOnCondition`): their kind and subject, with the condition still present. A changing size is normal while a trade is built, so a position, stop or target whose quantity keeps changing still confirms after 60 s:
- `protection.short`: the Play's linked stop covers less than its open quantity (D-19);
- `protection.missing`: an open quantity past the grace with no resting stop covering it, so an entry that keeps filling after the grace still confirms (owner, October 23);
- `protection.cancelled`, only while no linked stop rests: a linked stop cancelled without filling and none resting, so an entry that keeps filling cannot keep restarting the critical that supersedes `protection.missing` (#94 under a gap, #140 without). While a linked stop rests the record is about that stop's size and confirms on its evidence;
- `protection.excess`: a resting linked stop or target above the Play's open quantity (October 23);
- `position.short` and `position.excess`: the venue position smaller (same sign) or larger than the Open Plays expect, per account and instrument (October 23). They are two kinds from one comparison, so a switch from one to the other is another record and starts its own sequence;
- `position.unprotected`: item 6c's open position with no Open Play and no resting stop (below).

The six kinds keep the changing evidence: the pending fingerprint, and a candidate's or open record's fingerprint and details, follow the latest observation. A dismissed record still stays dismissed when its dismissed evidence returns. Changed evidence reopens it only after the same 60 s confirmation. Interruptions still break the sequence: an incomplete, failed, discarded or interrupted check, a fresh absence, expiry, or the dismissed evidence returning. An observation that rests on both the position snapshot and the book confirms only when both of its reads are at least 60 s after the later read of the sequence's first observation (`EarliestSourceAtUtc`): `position.unprotected` always, and `protection.excess` when a whole-position order counts the open quantity because the snapshot agrees. The other four rest on one read (the book or the snapshot) and the linked fills. Every other kind confirms on its fingerprint: changed evidence restarts the sequence. Severity, announcements and the one record per cause are unchanged.

### Unobservable lifetime, eligibility and evaluation

- `Vessel:Monitor:UnobservableLifetime` (default 7 days) counts from the last decisive observation. An unverifiable record is neither resolved nor still checked; the owner can dismiss it; a later fresh decision clears it.
- **Eligibility** (`HasWork`): a candidate, an open record or pending re-confirmation that is not unverifiable keeps the account in scheduled checks.
- **Kept history (October 22, Phase 2, item 6).** "Keep execution history" also makes an enabled real venue account eligible. A run with no protection work, neither when it began nor before evaluation, imports and records coverage and makes only the kept-history check; it compares no positions, so opting in never floods an account without Plays with untracked-exposure warnings. A watch that ends during a run still gets the comparison the run was admitted for.
- **No resting stop (October 22, Phase 2, item 6c).** On an account that keeps its history, `position.unprotected` warns of an open position with no Open Play on its market and no stop resting on the closing side in the current book. Any stop on that side counts, whatever its size.
  - It follows the usual lifecycle and the Hub's discrepancy rules. It confirms on its condition (`ConfirmsOnCondition`, the mechanism D-19 also uses), so a changing quantity updates its evidence without re-announcing it or restarting its confirmation. Its fingerprint keeps the side and quantity, so a dismissed warning reopens when the position changes, after the same 60 s (Sol round 1).
  - It rests on two reads, the position snapshot and the book. It is observed at the later of the two and confirms only when every source of the confirming observation is at least 60 s after the later source of the first (`EarliestSourceAtUtc`).
  - Only an Open Play on the market owns the position. A Planned Play does not, until its entry is linked and it opens.
  - It needs a fresh, complete position read and a complete current book; a fill gap does not affect it. Without a current book it is undecidable by design, and an unrecognized trigger on the closing side leaves it unknown.
  - It is checked in every run of such an account, protection runs included. A run without protection work decides only this kind and leaves every other record as it is.
  - Its open warning is not protection work, so it never brings back the full comparison. It keeps the account checked until it resolves, and turning the opt-in off resolves it.
- **Evaluation membership** (`Tracked`) is wider: every tracked record's subject, including unverifiable or publicly open ones, is evaluated whenever the account is checked.
- Dismissal (`POST /api/plays/{id}/discrepancies/{discrepancyId}/dismiss` or `/api/accounts/{id}/discrepancies/{discrepancyId}/dismiss`) accepts a plain-text note of at most 2,000 characters and publishes its event in the same transaction. It does not stop monitoring.

## Browser

The browser stream is a database-cursor reader, not a durable subscriber. `frontend/src/api/event-cursor.ts` is the only code that parses, validates or orders cursors; everything else passes them through.

```mermaid
sequenceDiagram
    participant Shell as ApplicationShell
    participant Hook as useMonitorEvents
    participant Api as API
    Shell->>Hook: enabled after connect
    Hook->>Api: GET /api/events?after=9223372036854775807&limit=1
    Api-->>Hook: resetRequired with the head as nextCursor
    Hook-->>Shell: cursorReady
    Shell->>Api: stored reads (workspace, monitor summary, Plays, Review)
    Hook->>Api: GET /api/events/stream?after=head
    Api-->>Hook: status ready with nextCursor
    Api-->>Hook: event frames with SSE id resume cursors
    Hook->>Shell: one reload a second of the reads the events can change
    Note over Hook,Api: on close, reconnect from the last cursor with backoff
    Api-->>Hook: status reset (other epoch or pruned cursor)
    Hook->>Shell: reload stored state, continue from nextCursor
```

- **Head first.** There is no head route: the hook sends a bare pre-epoch sequence beyond any retained one, which always answers with a reset naming the head. The shell holds stored reads until then (`cursorReady`), so a change committed during the first load is streamed, not skipped. If the head read fails, the stream learns the head itself and reloads once.
- **Resume.** Event frames carry their resume cursor in the SSE `id:` line; status frames and pages carry `nextCursor`. An event in another epoch is new whatever its sequence.
- **Server side.** `GET /api/events` returns 1–200 events (default 100). The stream allows four per owner (a fifth gets 429 with `Retry-After: 5`), sends `ready` or `reset` first, polls every `Vessel:Events:StreamPollSeconds` when idle with keepalive comments, and never replays history after a reset. After `Vessel:Events:StreamMaxLifetime` (30 minutes) it ends the response cleanly between frames, never mid-frame: expiry is checked before every event frame, so a slow client cannot hold the response open for the rest of a page, and the unsent remainder is replayed on reconnect; the hook treats the close like any other, reconnects after the short backoff from the last event's `id:` cursor (or the last status `nextCursor`), and its catch-up page returns everything committed in between, or a reset if that history was pruned.
- **Idle watchdog.** The shared browser reader (`frontend/src/api/sse.ts`) ends a stream that sends no bytes for 45 s, so a half-open connection is treated as an interruption and resumes from its cursors. Keepalives reset it, so keep `Vessel:Events:StreamPollSeconds` well below 45 s (default 2).
- **Backoff.** Reconnects wait from 2 s doubling to 60 s with jitter, honour `Retry-After`, and reset only after the stream stays open for 30 s or delivers an event. After three consecutive 429 refusals the shell shows a notice and retries every 5 minutes.
- **Fallback.** Every 60 s: if the stream is not ready, reload stored state; if it is, refresh the monitor summary. These reads never contact a venue.
- **Check.** Only the explicit button calls `POST /api/accounts/{id}/monitor/run`. The 202 response shows `pending`; `monitor.run-completed` normally ends it, and while the shown account is not idle `useMonitorRun` reads the stored account monitor every 3 s, at most 40 times. A 429 shows the cooldown until `Retry-After` passes. A 503 (worker offline) shows the browser's own offline-specific text ("The monitor is offline, so the check could not start…"), not the API detail. Opening a Play or a timer never requests a check.
- **Epoch reset.** After a restore, `rotate-event-epoch` makes every old cursor reset, so the browser reloads stored state instead of trusting sequence numbers from another history.

### System state and upgrades

Only system stores (singleton `NpgsqlDataSource`, no `VesselDbContext`) access
server subscription registrations, owner discovery/inventory, monitor candidates
and server heartbeat/venue deadline tables (including `NotificationWorkerState`
and `server_notification_heartbeats`). Owner-specific work always resolves
inside `IOwnerScopeFactory`. `OwnerScopeArchitectureTests` inventories reviewed
unfiltered SQL and forbids plain background scope creation/`IgnoreQueryFilters`.

`20261018110000_ServerMonitorState` copies MAX deadlines by venue, creates empty
per-deployment monitor heartbeats and drops `monitor_heartbeats`/`monitor_venue_budgets`.
The preceding `20261018100000_ServerEventSubscriptions` separates server
registration from per-owner progress; both IDs replace unshipped October 17 IDs.
`20261018120000_ServerNotificationState` then creates empty
`server_notification_heartbeats` and **drops/replaces** `notification_heartbeats`;
no owner liveness is carried forward. Recreate disposable databases that applied
the old IDs; never rewrite migration-history rows.
**Stop all API/worker replicas and back up before migration.** Old images require
a pre-upgrade database restore, not a down migration. After restore, keep hosts
stopped, run identity reset/reconciliation and rotate the event
epoch before provisioning/starting. See the [deployment runbook](../../deploy/README.md).

## Notification Hub

The `notifications` module (plan: [notification-hub-plan.md](notification-hub-plan.md); browser contract: [notification-hub-api-contract.md](notification-hub-api-contract.md)).

- **Subscription** `notifications`, filter `#`, default limits. `NotificationHub` (Application) is its keyed `IVesselEventSubscriber`; unknown types are skipped.
- **Multi-owner delivery.** One server-wide registration, per-owner progress/receipts. `WorkerHost.Configure` calls `AddVesselIdentityDirectory` for every module: Token selects the fixed owner, Wallet selects `IdentityOwnerDirectory`. Live suspended-owner deliveries are acknowledged without a notification; active owners (including newly registered users) get assigned scopes and retained catch-up without re-provisioning. Notification retention enumerates retained owners, including suspended owners, in separate scopes. API, preferences, cursor/unread counts and popup claims are owner-scoped; operators have no journal bypass.
- **Test-event limit.** `/api/notifications/test` admits 6 requests/minute/user/API-process through `UserReadLimits`, besides the database per-owner cooldown (10 s by default); 429 with `Retry-After`. No venue call.
- **Run events** (`play.*`, `execution.*`, `link.*`) group per account and `runId` under an advisory lock: the handler reads the run's retained, uncovered events by `run_id` (index `ix_events_run_sequence` on owner, run and sequence, issue #178), keeps each one that passes every check itself, and writes one notification with a source row per covered event. Detail-only batches write nothing, so a later batch can include them.
- **Standalone events** (`discrepancy.*`, `monitor.state-changed`, `credential.expiring`, `notification.test-requested`) parse their subject and revision from the dedup key (`NotificationIdentity`), order generations by event sequence, withdraw superseded unread notifications first, then create one only if the decision rule, preferences and current state allow.
- **Records** are raw-SQL tables without foreign keys to accounts or Plays: `notifications`, `notification_sources`, `notification_deliveries`, `notification_cursors` (feed sequence, unread count, reset version, test cooldown), `notification_preferences`. Notification health alone is system state in
  `server_notification_heartbeats`, accessed through `NotificationWorkerState`. Every delivery state change takes the owner's cursor row first.
- **Locks.** Hub: dispatcher locks → run or subject advisory lock → cursor row → rows. API and retention: cursor → rows. Disable: management and account locks → cursor. Deletion: account lock → events and receipts → cursor. The hub never locks an account; it rechecks the account's enabled state after taking the cursor.
- **Worker services** (`case "notifications"`): `NotificationHeartbeat` (an `IMaintenanceHeartbeat`: module-specific file and per-deployment system row after each productive maintenance pass) and `NotificationRetentionService` (hourly, `RetentionDays`).
- **API**: `/api/notifications/*` and notification frames on `/api/events/stream?notificationsAfter=`; see the contract.

## Configuration reference

Settings use `:` in JSON and `__` in environment variables. The API and every worker validate `Vessel:Monitor` and `Vessel:Events`; give the API and the monitor worker the same values (Compose passes `VESSEL_MONITOR_INTERVAL`, `VESSEL_MONITOR_PROTECTION_GRACE` and `VESSEL_MONITOR_MANUAL_COOLDOWN` to both). The notifications and paper workers validate the monitor settings too but never read them, so the interval alone (or the defaults) is enough there. Neither `backend/src/Vessel.Api/appsettings.json` nor `backend/src/Vessel.Worker/appsettings.json` overrides these defaults.

### Required

| Setting | Used by | Notes |
|---|---|---|
| `ConnectionStrings:Vessel` | API, worker, offline commands | |
| `Vessel:Auth:OwnerId` | API, worker, offline commands | Token fixed owner; Wallet legacy owner/user 1. Never substitute it for a message's directory-validated owner. |

### `Vessel:Messaging`

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `Verification` | `false` | `true`/`false` | Compiles in the `verification` subscription. Release checks and tests only |

`RabbitMqUri`, `Prefix`, `DeliveryLimit` and `StorageSchemas` were removed with the broker (issue #99), and `Deployments` with the heartbeat filter it fed; a value left in configuration is ignored.

### `Vessel:Events` (`VesselEventSettings`)

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `RetentionDays` | `90` | 1–36500 | Event history window by `detected_at` |
| `MaxStreams` | `64` | 1–1024 | Event streams per API process, alongside four per user in both auth modes |
| `StreamPollSeconds` | `2` | 1–60 | API stream pause between empty reads |
| `StreamMaxLifetime` | `00:30:00` | `00:00:01`–`1.00:00:00` | Longest one browser event stream stays open; the API then ends it cleanly between frames and the browser reconnects from its cursor |
| `RetentionBatch` | `1000` | 1–10000 | Rows per physical deletion batch |

`VesselEventSettings.MonitorInterval` is bound from `Vessel:Monitor:Interval` for timeliness; do not set it under `Vessel:Events`.

### `Vessel:VenueBudget` (`VenueBudgetOptions`, trk #185)

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `WeightPerMinute:<venue>` | adapter's: `hyperliquid` 780, `risex` 720, `lighter` and `lighter-rh` 38 | 1–1,000,000 | Request weight per minute the venue's shared bucket refills; it holds 30 seconds of it, so the weight taken before requests in a rolling minute is at most 1.5 times this (Hyperliquid's size weight, charged on arrival, can add to one minute and is repaid in the next) |
| `MonitorReservePercent` | `50` | 0–90 | Share of the bucket only monitor runs may spend |

Every host binds and validates it at startup (`AddVesselInfrastructure`); set the same values on the API and every worker. A venue without an adapter limit or a setting has no bucket and only honours the venue deadline.

### `Vessel:Monitor` (`MonitorOptions`)

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `WorkerConcurrency` | `2` | 1–64 | Concurrent scheduler runs in this process |
| `VenueReadConcurrency` | `4` | 1–64 | Database-enforced live account-run capacity per venue across owners/processes |
| `ProtectionHeadroom` | `1` | 0–64 | Venue slots, and one owner slot, kept free for protection checks when an account is read only because it keeps its history |
| `Interval` | `00:10:00` | 1–60 minutes | Scheduled cadence (±10% jitter); `late` threshold is twice it; API `stale` projection |
| `ProtectionGrace` | `00:10:00` | 0–24 hours | Grace after the first entry fill before missing protection counts |
| `ManualCooldown` | `00:01:00` | 0 to `Interval` | Owner Check and Refresh cooldown after any completion |
| `HeartbeatTimeout` | `00:01:30` | 30 seconds–10 minutes | Worker offline after this; written into the heartbeat file |
| `HeartbeatFile` | `/tmp/vessel-worker-heartbeat` | path | Read by `/app/worker-health` (`Vessel__Monitor__HeartbeatFile`) |
| `WatchLifetime` | `7.00:00:00` | 1 hour–90 days | Leftover-order watch lifetime before `unverifiable` |
| `UnobservableLifetime` | `7.00:00:00` | 1 hour–90 days | Discrepancy lifetime without a decisive observation |

### `Vessel:Funding` (`FundingOptions`)

The owner Refresh reads settled funding in resumable windows (Phase 2, item 9a), and the monitor worker reads it on a slow schedule with the same windows (item 9c); see [venue funding](venue-funding.md#refresh-and-storage).

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `Lookback` | `30.00:00:00` | Up to 31 days | Span a Refresh tries to have covered |
| `Window` | `30.00:00:00` | Up to `Lookback` | Largest window, and the first when no last attempt is stored; halves only when the venue's page budget truncated it |
| `MinimumWindow` | `01:00:00` | 1 minute to `Window` | A truncated window this short ends the read |
| `MaxReads` | `8` | 1–100 | Venue reads per Refresh or scheduled read |
| `Recheck` | `1.00:00:00` | 0 to `Lookback` | Stored coverage read again before its end, for late settlements, with the reads left after the uncovered spans |
| `TimeBudget` | `00:00:20` | 1–60 seconds | All of a Refresh's or scheduled read's funding windows together |
| `Interval` | `06:00:00` | 1 hour–7 days, at most `Lookback` | Slow schedule: how long after a scheduled funding read the next is due (item 9c) |

### `Vessel:Activity` (worker: `ActivityRebuildOptions`)

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `ReadModel` | `Projection` | `Projection`, `Memory` | Activity pages from the read model or the in-memory aggregate (API); the worker rebuilds only under `Projection`. Set it the same on the API and the monitor worker |
| `RebuildInterval` | `00:00:15` | 1 second–10 minutes | Period of the monitor worker's Activity rebuild sweep (issue #182); a read that serves an out-of-date account wakes it early. Compose: `VESSEL_ACTIVITY_REBUILD_INTERVAL` (worker) and `VESSEL_ACTIVITY_READ_MODEL` (API and worker) |

### `Vessel:Worker` (`WorkerSettings`)

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `Modules:{i}` | `["monitor"]` | Compiled-in module names | Modules this worker runs; an unknown name stops startup |
| `Deployment` | First module | Valid name, not `api` | Logical deployment: heartbeat row and the listening connection's application name `vessel-listen-{deployment}` |
| `StaleExitAfter` | `00:10:00` | 2 minutes–2 hours | A module without progress for this long (never less than its heartbeat timeout) stops the worker with exit code 3 ([stale worker exit](#stale-worker-exit-issue-105)) |

### `Vessel:Notifications` (`NotificationOptions`)

The API and the notifications worker validate the same section; `MonitorInterval` is bound from `Vessel:Monitor:Interval`.

| Setting | Default | Allowed | Meaning |
|---|---|---|---|
| `RetentionDays` | `90` | 7–365, at least `MaxEventAge` plus one day | Notifications and handled sources older than this are deleted hourly |
| `MaxEventAge` | 7 days | 1 hour–30 days | Events detected longer ago create no notification (withdrawal still applies) |
| `PopupWindow` | 24 hours | 5 minutes–7 days | A claimed notification older than this is counted, not popped up |
| `RunGroupLimit` | `200` | 1–1000 | Events one run notification covers; later ones follow up |
| `TestCooldown` | 10 s | 1 s–5 min | Between test notification requests |
| `HeartbeatTimeout` | 90 s | 30 s–10 min | Written into the heartbeat file; the API's `workerOnline` uses it |
| `HeartbeatFile` | `/tmp/vessel-notifications-heartbeat` | Non-empty path | Read by `/app/worker-health` for a notifications worker |

### Fixed in code

| Value | Where |
|---|---|
| Attempt cap 12; backoff 1 minute doubling to 1 hour, ±20%; discovery grace 30 s; catch-up every 30 s, batch 100; admin budget at most 12; supported version 1 | `EventSubscriptionLimits` (per-subscription override) |
| Retention sweep hourly; 10,000-sequence floor decision and low-water advance windows | `SubscriptionMaintenanceService`, `EventRetention`, `EventCatchUp` |
| Listening connection: idle check every 15 s, reconnect after 1 s doubling to 30 s, 10,000 queued payloads per channel | `PostgresNotificationListener` |
| Scheduler tick 30 s; lease 5 minutes, renewed every minute; failure retries 1 and 3 minutes; superseded retry 1 minute; discovery page 500; two concurrent account reads per owner | `MonitorOptions`, `MonitorRunExecutor`, `MonitorCoordinator`, `MonitorStore` |
| Confirmation at least 60 s later | `DiscrepancyLifecycle.ConfirmationDelay` |
| Venue `Retry-After` default 60 s, at most 1 hour | `BoundedJsonHttp`, `VenueRateLimitException.MaxDelay` |
| Venue budget burst 30 s of the per-minute weight; waits at most 2 s in all per standard read (15 s per monitor request), the read deadline paused while waiting; a refused monitor read holds new monitor runs on the venue until the bucket would serve it (at most 1 minute); endpoint weights per adapter | `VenueRequestBudget`, `HyperliquidRequestWeights`, `RisexReader.Limit`, `LighterExchange.RequestLimit` |
| `credential.expiring` 14 days ahead | `MonitorCoordinator` |
| Four streams per owner; event page 1–200 | `VesselEventEndpoints`, `VesselEventHistory` |
| Admin retry `--limit` 1–1000 (default 100), `--attempts` default 3 | `MessagingCommands`, `EventReceiptAdmin` |

## Operations runbook

Commands assume the default Compose project in the operator directory; add every applicable `-f` overlay. Never print `.env`, `docker inspect` or `docker compose config` output.

### Offline commands

The API binary runs them without starting a host; they read `ConnectionStrings__Vessel`, `Vessel__Auth__OwnerId` and `Vessel__Messaging__Verification` and print only Vessel's own messages.
Retain the full private `COMPOSE_FILE` list on offline commands too; all hosts
need identical identity settings. The packaged migration preflight must not be bypassed for an upgrade.

```sh
# EF migrations, then provisioning (the normal path):
docker compose run --rm migrate
# Subscription registrations only, with PostgreSQL running:
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll provision-messaging
# Mandatory after every database restore, before provisioning and before any host starts:
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll rotate-event-epoch
# Return failed receipts to pending with a bounded extra budget:
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll \
  retry-event-receipts <name> --owner <guid> --limit 100 --attempts 3
# Remove a subscription's registration, progress and receipts:
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll \
  deregister-event-subscription <name>
```

`/app/migrate` first validates auth mode/token/Wallet origin, then runs
`/app/migrate-identity-ef`, `/app/migrate-ef`, `identity ensure-owner`, then
`provision-messaging`: insert-only subscription registrations of every compiled-in module, nothing else. It is idempotent. Exit code 2 prints the usage; 1 is a failure. The command name and its place in `/app/migrate` are kept so operator scripts that call it keep working.

### Upgrade

```sh
./vessel upgrade --to X.Y.Z        # prints the plan; add --yes to run it
```

`upgrade` stops every writer, backs up both schemas, then runs `migrate`
(identity → journal → owner bootstrap → provisioning) as its own step before API
and the workers start; a failed migration leaves them stopped. `up` never runs
`migrate`, which sits behind its own Compose profile (issue #180): API and workers
on an unmigrated schema stay unready or refuse to start. A worker stopped mid-run loses nothing: the next run repeats the work. Do not use `docker compose restart` to upgrade. See [deploy/README.md](../../deploy/README.md#upgrade).

### Backup

Stop web, API and **both workers on every host/replica**, dump both PostgreSQL schemas together, archive the stopped object store, start again (commands in [deploy/README.md](../../deploy/README.md#backups)). Keep the credential key ring separate.

### Restore

Into fresh volumes: stop every host → restore PostgreSQL (both schemas, and objects) → Wallet `identity reset-after-restore`
and trusted-record reconciliation → `rotate-event-epoch` → `migrate` → start. The rotation is what makes old browser cursors reset even after the restored stream reaches their sequence; skipping it lets a browser trust events from another history. Catch-up delivers unsettled events. Full steps: [deploy/README.md](../../deploy/README.md#isolated-restore).

### Inspect subscriptions, receipts and monitor rows

Read-only queries:

```sh
docker compose exec -T postgres psql -U vessel -d vessel -c \
  "SELECT name, module, status, responsible_from, low_water_mark, gap_from, gap_to FROM event_subscriptions ORDER BY name"
docker compose exec -T postgres psql -U vessel -d vessel -c \
  "SELECT subscription, state, count(*) FROM event_receipts GROUP BY 1, 2 ORDER BY 1, 2"
docker compose exec -T postgres psql -U vessel -d vessel -c \
  "SELECT subscription, event_id, sequence, attempts, max_attempts, error FROM event_receipts WHERE state = 'failed' ORDER BY sequence LIMIT 20"
docker compose exec -T postgres psql -U vessel -d vessel -c \
  "SELECT application_name, state, backend_start FROM pg_stat_activity WHERE application_name LIKE 'vessel-listen-%'"
docker compose exec -T postgres psql -U vessel -d vessel -c \
  'SELECT "AccountId", "State", "ManualState", "Trigger", "NextRunAtUtc", "ConsecutiveFailures", "Error" FROM monitor_accounts'
```

`error` is safe server text. A `lagging` subscription with a gap missed those events permanently; decide whether its consumer needs a manual reconciliation. Each worker that runs a subscription or the monitor module shows one `vessel-listen-<deployment>` row per replica; a missing row means it is reconnecting (see its log).

### Retry failed receipts

1. Find the failures and their `error` (above) and fix the cause (code, data or configuration).
2. Run `retry-event-receipts <name> --owner <guid> --limit <1-1000> --attempts <1-12>` (or replace `--owner <guid>` with `--all-owners`). The limit is per owner, not a command-wide total. Only retained receipts above the floor are reopened, oldest first; repeat for more.
3. The hosting worker's catch-up retries them within about 30 s. The subscription must be compiled in for the command's configuration (`Vessel__Messaging__Verification=true` for `verification`).

### Deregister a subscription

1. Stop the deployment that hosts it and remove the subscription (or module) from the code or `Vessel:Worker:Modules`.
2. Run `deregister-event-subscription <name>`. It deletes the registration, its progress and its receipts; anything it held is released.
3. If it is still compiled in, the next provisioning registers it again from the current sequence, without history.

### Scale workers

```sh
docker compose up -d --scale worker=2
```

Replicas of one deployment each listen on their own connection, claim accounts with `SKIP LOCKED` and run maintenance safely; a notification reaches every replica, and the receipt lock lets one of them settle it. The two-concurrent-reads budget per owner stays; extra replicas add availability. Give another module set its own deployment name and service, so its heartbeat stays separate.

### Monitor and health states

| State | Meaning | Action |
|---|---|---|
| `live` | Last check succeeded within twice the interval | None |
| `idle` | Nothing to watch (no eligible Plays, watches or discrepancy work) | None |
| `degraded` | Incomplete coverage: omitted executions, a fill-history gap, partial positions or orders (on a venue that reads the current book), an order-read failure, or one or two consecutive failed checks | Read the monitor error; check venue status. Most causes clear on the next complete check; a fill-history gap stays until an adapter reports complete fill history, which none does today |
| Stop coverage "Current book not read" (live) | The venue's order reader does not return the current book (RISEx); order-book checks (missing, short, cancelled and excess stops, orphaned exits and entries, level drift) do not run there | Not a fault. Check stops at the venue itself |
| `stale` | Three or more consecutive failures, or no success for twice the interval | Check worker logs (types and IDs), venue reachability and `server_venue_deadlines` deadlines |
| `credential-error` | Read-only token missing, refused or expired; scheduling stops | Save a valid token; discovery reschedules the account |
| Worker offline (`workerOnline: false`) | Heartbeat older than `HeartbeatTimeout` | `docker compose ps worker`, `docker compose logs --tail=100 worker`; check database reachability and migrations |
| Container unhealthy | Heartbeat file missing, malformed or too old | Same as offline |
| Worker restarts with exit code 3 | A module made no progress for `Vessel:Worker:StaleExitAfter` ([stale worker exit](#stale-worker-exit-issue-105)) | Read the log lines before `made no progress`; check database reachability. Repeated exits mean the loop keeps stalling |
| Worker exits at start with `refused to start` | The journal or identity schema is behind the image, or has migrations the image does not know (an older image on a newer schema) | Run `migrate`, or start the image that applied the newer migrations, or restore the pre-upgrade backup |
| Worker exits at start | Unknown module, or a subscription without its handler | Fix `Vessel__Worker__Modules`/`Deployment` |
| Live delivery slow (about a minute) | The listening connection is down or behind a transaction-pooling proxy; catch-up delivers | Read the worker log for `The notification listener lost its PostgreSQL connection`; connect workers directly to PostgreSQL |
| Discrepancy `unverifiable` | No decisive observation within the lifetime | Inspect the venue; dismiss with a note, or wait for a fresh decision |
| Watch `unverifiable` | Leftover order not proven gone within `WatchLifetime` | Check the order at the venue; cancel it there if it still rests |

`/health/ready` covers PostgreSQL and migrations only, not the workers, venues or object storage.

## Testing map

Run all backend suites with `pnpm test:backend` or `dotnet test backend/Vessel.slnx`.
The messaging, worker, persistence and service-backed API tests live in
`backend/tests/Vessel.Integration.Tests`, run separately with
`pnpm test:integration`. Use disposable services only: `Vessel_TEST_POSTGRES`
for PostgreSQL, which live delivery needs too. Without it, service-gated tests
skip; service-free infrastructure tests still run.
S3 evidence tests use the explicit `VESSEL_TEST_S3_*` settings in
`backend/README.md`. Release's reusable `.github/workflows/checks.yml` supplies
PostgreSQL. Value-only rules, fake-backed use cases, venue adapters
and service-free HTTP hosts have their own Unit, UseCases, Venues and Api
projects, with shared support in the non-test `Vessel.TestKit` library. Place
mixed tests by their heaviest dependency in that order: external service,
web host, real venue adapter, Application service with fakes, then pure rules.

| Area | Tests |
|---|---|
| Project boundaries | `ArchitectureTests` |
| Unit of work | `UnitOfWorkTests`, `TestUnitOfWork` (in-memory double with the same rules), `VesselEventUnitOfWorkTests`, `VesselEventParticipationTests` |
| Event store and identity | `VesselEventTests` (commit-ordered cursor, rollback, dedup, baselines, timeliness, lifecycle times) |
| Wire contract | `VesselEventGoldenTests` (real producers, explicit nulls, causal order) |
| Subscriptions | `EventSubscriptionTests` (registration, dispatcher, retries, races, savepoint, admin retry, low-water mark, retention, maintenance, epoch rotation, account deletion, settings binding) |
| Browser stream and API | `VesselEventStreamTests`, `VesselEventApiTests` |
| Live delivery | `VesselEventTransportTests` (notification committed with the event and dropped with a rollback, settlement table through the listening connection, catch-up for unheard notifications, killed listening connection, p95 latency, insert-only provisioning), `MonitorEndToEndTests` (scheduler without a browser, HTTP Check woken through a notification; in `MonitorWithoutBrokerTests.cs`, hosts starting with only PostgreSQL and a lost listening connection, see [Without a broker](#without-a-broker-issue-99)) |
| Worker host / multi-owner | `WorkerHostTests`, `MultiOwnerWorkerTests`, `MultiOwnerEventTests`, `MultiOwnerMessagingTests`, `MultiOwnerMonitorLimitsTests`, `OwnerScopeArchitectureTests`, `Isolation/BackgroundIsolationTests` (directory status, assigned scopes, cross-owner events/claims, shared budgets and deployment heartbeat) |
| Monitor | `MonitorAccountTests`, `MonitorPostgresTests`, `MonitorCredentialRaceTests` |
| Discrepancies | `DiscrepancyLifecycleTests` (table-driven state machine), `MonitorDiscrepancyTests`, `MonitorDiscrepancyReviewTests`, `MonitorDiscrepancyRound2Tests`–`Round7Tests`, `MonitorDiscrepancyStopConfirmationTests` (D-19), `MonitorDiscrepancyConditionKindsTests` (its October 23 extension), `MonitorDiscrepancyPostgresTests`, `MonitorDiscrepancyApiTests` |
| Contract fixture | `MonitorEndToEndTests.Monitor_http_json_matches_the_browser_contract_fixture` compares real, normalized API JSON with `frontend/src/test/contracts/monitor-api.json` (`VESSEL_UPDATE_CONTRACT_FIXTURES=1` rewrites it, through `ContractFixtures.AssertMatchesAsync`); `monitor-contract.test.ts` checks that file with the browser validators. `ApiContractFixtureTests.Notification_http_json_matches_the_browser_contract_fixture` records the notification routes and stream frames in `notifications-api.json`, checked by `api-contract.test.ts` |
| Frontend | `api/event-cursor.test.ts`, `api/sse.test.ts`, `api/monitor.test.ts`, `features/workspace/useMonitorEvents.test.tsx`, `features/monitor/MonitorPanel.test.tsx`, `features/monitor/review47.test.tsx`, `test/contracts/monitor-contract.test.ts` |
| Browser smoke | `scripts/monitor-browser-smoke.cjs` (UI-only fixtures, including an unverifiable discrepancy), run by `scripts/release-browser-smoke.cjs` from `verify-release.py --browser-module` |
| Packaged release | `scripts/verify-release.py`: worker entrypoint, health, non-root user and no ports; no broker and one listening connection per worker; unknown module rejected; events and SSE through nginx; live delivery p95 under 2 s; a killed listening connection; catch-up after a stopped Notification Hub; `verification` receipts in a separate `verifier` worker; restore after `rotate-event-epoch`; upgrade from the previous release's broker deploy files |
| Full stack | `scripts/e2e-full-stack.py`, the full-stack end-to-end scenario |

Run the frontend checks with `pnpm --filter vessel-frontend test` and the packaged checks as in [deploy/README.md](../../deploy/README.md#local-release-verification).
