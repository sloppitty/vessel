# Architecture plan, December 2026: state

Authorized by D63 (2026-12-09). Tracked in `trk` features #172–#176. Each task records what it
verified under its own heading below: the pull request, the checks run with their results, and
any upgrade step. Keep each entry short; details belong in the pull request.

## Order

At most two agents run at a time. Tasks with a migration run one after another.

| Step | Tasks |
| --- | --- |
| 1 | #177 template test database · #188 event-scoped invalidation |
| 2 | #181 docs and scripts cleanup · #180 opt-in migrate |
| 3 | #178 notification run id · #179 required dependencies |
| 4 | #189 recorded API fixtures · #187 Paper venue by capability |
| 5 | #186 fill dedupe key · #190 Application ledger builder |
| 6 | #184 incremental venue refresh · #192 split PlayExecutionService |
| 7 | #185 per-venue request budget · #193 PlaysPage reducer |
| 8 | #182 worker-side Activity rebuild · #191 event drafting in Application |
| 9 | #183 summaries without full-history loads |
| 10 | Full `pnpm check:docker` on main, then `scripts/e2e-full-stack.py` |

## #172 Hardening and faster checks

### #177 Template database for PostgreSQL tests

PR: https://github.com/sloppitty/vessel/pull/178. `JournalTemplate` (Integration tests) migrates one
`vessel_template_<uuid>` database per test process; every fully migrated `CoreDatabase`, `DiscrepancyDatabase` and
`PostgresTests` journal is its own `CREATE DATABASE vessel_test_<uuid> TEMPLATE …` copy, dropped `WITH (FORCE)` on
disposal, and the template is dropped at process exit. GUID names make template creation race-free across parallel
classes and concurrent runs. Journals at an earlier migration still migrate their own schema; identity schemas keep
unique names, and tests whose host shares a journal now create the identity schema in that journal's database.
The no-database guard is unchanged: `[PostgresFact]` still skips without `Vessel_TEST_POSTGRES` and `pnpm check`
still refuses to run without it. The role now needs `CREATE DATABASE` (test-db.sh and CI use the superuser).

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 948 passed; UseCases
739 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed (no database tests, so unchanged at about
2 m 41 s); Integration 1575 passed, 2 skipped (S3), including the new `JournalTemplateTests` (six concurrent copies
are fully migrated, isolated and dropped). No `vessel_template_*` or `vessel_test_*` database was left on the server.
Integration timing on this shared 8-core host (other agents' load 2–13): `main` 12 m 10 s and 12 m 50 s; with the
template 10 m 21 s under heavy load, then 6 m 24 s and 6 m 09 s. Back to back: 12 m 50 s before, 6 m 09 s after.
One run had `MultiOwnerWorkerTests.A_due_funding_read_waits_behind_a_due_protection_check…` time out its 30 s wait
under load; the class passed 3 of 3 times alone and in the other full runs. Upgrade step: none (tests only).

### #178 Indexed run id for notification run grouping

PR [#180](https://github.com/sloppitty/vessel/pull/180). `events.run_id uuid NULL` is written with every event from its
typed `RunId` (the store's only insert). Migration `20261209114557_EventRunId` backfills rows detected in the last 31 days (older events exceed any `MaxEventAge` and can no longer be grouped; this keeps long retention within the migrate command timeout) in one `UPDATE`
from `payload->>'runId'` where it is a canonical UUID (malformed, missing, numeric or null stay null), creates
`ix_events_run_sequence (owner_id, run_id, sequence) WHERE run_id IS NOT NULL` and drops `ix_events_run`, the
`payload->>'runId'` expression index from 20261017180000 (Down restores it and drops the column). Run grouping
filters `e.run_id=@run`; every other condition is unchanged. The old query was not a full scan on every page: the
first page used `ix_events_run`; a later page could use the primary key and discard other runs (12,000 rows for
a 3,000-row page in the seeded plan test). Now run and sequence bound are index conditions on every page; the
planner still top-N sorts the run's rows.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 948 passed; UseCases
739 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed; Integration 1577 passed, 2 skipped, 1 failed:
`NotificationServerStateTests.Upgrade_discards_owner_heartbeats…` ran current code on a schema stopped at
20261018120000, so the new insert column was missing. It now finishes the upgrade first; with the new
`EventRunIdPostgresTests` (backfill, Down and Up again; EXPLAIN before and after) and the notification classes:
34 passed. Upgrade step: `./vessel upgrade` (adds a column and an index and backfills retained events).

### #179 Required constructor dependencies

PR [#181](https://github.com/sloppitty/vessel/pull/181). About 27 services lost their `= null` constructor defaults
(Play execution, monitor coordinator and execution view, open risk, candles and market stream, Activity, Plays, sizing,
review, Play bundle export, the Activity read model, summary reader and cache, the stores' clocks, the unit of work, the
monitor store, worker heartbeats, subscription maintenance, the Hyperliquid and Lighter readers and the market stream
endpoint), with the code that handled their absence. `AddVesselApplication(configuration)` binds the `Vessel:Monitor`,
`Vessel:Plays` and funding settings in every host (workers without the monitor module used to get defaults), every
worker registers the Paper use cases, persistence registers `TimeProvider.System`, and `Vessel:Activity:ReadModel=Memory`
registers `AggregateActivityPages` explicitly. Test-only stand-ins and builders are in `TestKit/TestCollaborators.cs`.
`HostCompositionTests` resolves every Vessel service of the API, seven worker module combinations (paper included) and
the three offline command containers with `ValidateOnBuild`/`ValidateScopes`, and shows a removed registration failing at
build. One test of the removed no-Activity sizing path was deleted. In shipped hosts the owner context was always
registered, so the per-user candle bucket was never shared; no user-visible change and no CHANGELOG line.

Verified on 2026-12-09 against `scripts/test-db.sh` (pinned SDK in Docker): Release build 0 warnings, 0 errors; Unit 948
passed; UseCases 738 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed; Integration 1585 passed, 2 skipped
(S3), 15 m 27 s. An earlier run hung only because a stale run of mine shared the same database. Upgrade step:
none; workers without the monitor module now also validate `Vessel:Monitor`, `Vessel:Plays` and funding settings at
startup, which the API already did with the same environment.

### #180 Opt-in migrate in Compose

PR [#179](https://github.com/sloppitty/vessel/pull/179). `migrate` has the `migrate` Compose profile and nothing depends on it: api and the
workers (paper and both storage overlays included) depend on `postgres: service_healthy`, so `up`
never migrates. A stale schema stays blocked: `/health/ready` is 503 until `SchemaCompatibility`
finds every migration applied (so web, which waits for a healthy API, does not start), and
`/app/worker` exits 1 before any module runs. `deploy/vessel` reads `migrate` from a second
`--profile migrate` config read, because that option replaces `COMPOSE_PROFILES`; its upgrade,
restore and rollback still run `run --rm migrate` after the backup and before any host starts.
The verify-release and e2e `verifier` services no longer depend on `migrate`; both scripts already
migrate explicitly. Checks: `python3 -m unittest discover -s scripts -p 'test_*.py'` 297 passed
(3 new: every overlay combination resolves without `migrate` in `up`, and the script reads
`migrate` and keeps `COMPOSE_PROFILES` against real Compose and the fake; the upgrade, restore and
rollback tests also check that no `up` names `migrate`). No
backend or frontend change. Upgrade step: after taking this release's deploy files, run
`./vessel upgrade` as usual; a hand-run `up` no longer migrates.

### #181 Docs and scripts cleanup

PR [#177](https://github.com/sloppitty/vessel/pull/177). Archived to `docs/archive/` with a
banner: `proposal.md`, `runtime-persistence-research.md`, `mvp-alignment.md`, `scaffold-contract.md`,
`foundation-state.md` (Bearer sign-in) and `wolverine-fit-research.md` (D61); links updated, and
every relative link in the changed docs resolves. Kept, because a live decision or contract cites
them: `multi-user-review-log.md` (D42), the backend and frontend reviews (open backlogs), and the
funding, Paper candle and token storage research. Fixed the RabbitMQ lines in
`notification-hub-state.md` and the branch-migration, proxy-trust and LAN-address lines in
`development.md`. Removed `check_decision_log.py` with its test, `review-smoke.cjs` and
`e2e/shell-e2e.cjs` (only docs referred to them; in git history at `d3b60715`). Kept
`benchmark.py`: it was extended through November 21 and measures the Activity work in #182 and
#183. Checks: `python3 -m unittest discover -s scripts -p 'test_*.py'` 293 passed (8 fewer, the
removed decision-log tests). No backend or frontend change. Upgrade step: none.

## #173 Activity scaling

### #182 Worker-side incremental Activity read-model rebuild

PR: https://github.com/sloppitty/vessel/pull/190. The monitor module now runs `ActivityRebuilder`: a sweep
of the active owners at start, every `Vessel:Activity:RebuildInterval` (default 15 s) and early on an `activity.rebuild`
notification, rebuilding each enabled real account whose part is not current. A rebuild is one repeatable-read transaction
whose first statement claims the account with `pg_try_advisory_xact_lock` on `vessel.activity-projection:{account}` (never
waiting, so the snapshot is never older than the claim; the claim ends with the transaction), so replicas, the API and
`activity-rebuild` never build one account at once. The part is still computed over all of the account's facts (coverage,
funding attribution and snapshot comparison are per account, and the revision does not say which contract changed); the
write is incremental: rows equal to the new build stay, changed operations are upserted by ID, vanished ones deleted, the
part row moves to a new build number; another owner's part, or a change to more than half the operations, is replaced
whole. A read builds accounts without a part, and tries each out-of-date part once without waiting (the same claim), so
the owner's own change shows on the next read; only when the claim is held (the worker is building it) or the rebuild fails
is the part served as last built with a per-account coverage notice (added after the version, so the version still hashes
the rows served), and the read sends `activity.rebuild`. The worker catches a failed build per account (logged, counted,
left to the next sweep) and still counts the owner as swept; a transient database error fails the owner and is not
progress. The in-memory fallback, `Memory` mode, Paper and the offline commands are unchanged. The watchdog watches the
loop's progress (`activity`). Compose passes `VESSEL_ACTIVITY_READ_MODEL` to the API and the monitor worker and
`VESSEL_ACTIVITY_REBUILD_INTERVAL` to the worker. No new DTO field: the recorded `activity-api.json` is unchanged.

Verified by new `ActivityReadModelPostgresTests` cases: a read of a built, out-of-date account with a free claim rebuilds
that account only and matches the in-memory aggregate; with the claim held elsewhere it answers without waiting, writes
nothing, shows the notice for that account only with the same version, and wakes `LISTEN`; a read whose rebuild fails serves
the last build with the notice; the worker sweep rebuilds exactly the changed accounts and reports progress; an account whose
build always fails is skipped while the owner's other accounts are built and the sweep still advances progress, and a
database outage does not; two worker hosts sweeping at once build each account once, a held claim makes a worker skip
and a waiting refresh build only after release; an incremental rebuild equals a full rebuild (stored values compared) and
rewrites no operation of another contract, for a new fill on one contract, a new order, a new link and a removed link; a read
that cannot settle still falls back to the in-memory aggregate field for field; a change to more than half of a part, and a
part another owner left for the account, replace it whole (every row rewritten) and equal a full rebuild.
`WorkerHostTests` shows the notification reaching the monitor worker's rebuild wakeup. API test hosts run no worker and use
the production reader (the test-only `CaughtUpActivityPages` is gone): `ReadModelIsolationTests` links an order through the
API and the very next Activity read shows the row linked, without the notice, in both isolation hosts.

Checks on 2026-12-09 against `scripts/test-db.sh`, after the review fixes and the merge of `main` (#184): Release build 0
warnings, 0 errors; Unit 971 passed; UseCases 738 passed, 1 skipped; Venues 1099 passed, 5 skipped; Api 428 passed;
Integration 1633 passed, 2 skipped (S3); script tests 299 passed. No frontend change.
Upgrade step: none (no migration). The monitor worker should get the same `Vessel:Activity:ReadModel` as the API.

### #183 Summaries without full-history loads

In review: branch `arch/183-bounded-summaries` (PR linked in trk #183). Overview totals, the sizing fallback and Review's
imported positions read the Activity read model's stored operations, from current parts only (a stale part gets one
rebuild attempt that never waits; when another builder holds it or the rebuild throws, the read logs it and aggregates in
memory as before, never a stored out-of-date figure and never a 500): SQL counts and sums each account's period results, and applies the missing-execution rule per operation from its
stored order keys and retained quantities with a live unique-key order lookup, and the allocated-fill rule by stored fill
IDs. An expanded row finds its operation by key and aggregates only the account's markets connected to it
(`ActivitySlice`), checked against the stored row. Still in memory, documented: Paper, `ReadModel=Memory`, a read that
cannot settle, a Play's funding proof (account aggregate through the cache), and Sizing's Play record (every closed Play;
the ladder walks all decided outcomes). Verified: recorded API fixtures unchanged (`ApiContractFixtureTests`); new tests
compare every Overview grouping, period and scope, sizing, Review positions and every row's executions with the in-memory
aggregate on the golden journal and a synthetic journal with scratch, partial, open, incomplete, missing-execution,
omitted-execution and TP/SL cases over several accounts, and assert no whole-history load; allocated flags match.
Review round 1 (PR #192): a held claim or a throwing rebuild returns promptly with the in-memory figures (test holds the
advisory lock and uses a failing build); an order's status, size and omission flag changed after the part is current are
followed by Overview, sizing and Review without a rebuild (build IDs unchanged); a mismatched expanded-row slice falls back
to the account aggregate correctly; `DatabaseIndexPlanTests` shows the period results reading
`ix_activity_operations_results` and both reads looking orders up by `IX_imported_orders_OwnerId_AccountId_ContractId_ExternalOrderId`
(no sequential scan of orders); parts carry `ActivityProjection.LogicVersion` in their observation key (bump on any
projection logic change). After round 1, merged with `main` (#191's
`20261209223031_VenueRequestBudget` sorts first; it changes no EF model, so this migration's Designer, regenerated with
the EF tools, equals the merged snapshot): Release build 0 warnings; Unit 973, UseCases 738 (1 skipped), Venues 1108
(5 skipped), Api 428, Integration 1646 (2 S3 skipped) passed with the throwaway database. Upgrade step: `migrate` applies `20261209230000_ActivityOperationResults`
(adds columns, marks every stored part out of date); the worker rebuilds them, or run `activity-rebuild --apply` ahead.

## #174 Venue import scaling

### #184 Incremental venue refresh

In review: branch `arch/184-incremental-venue-refresh` (PR linked in trk #184). Checks and Refreshes read fills from the
continuity boundary minus `Vessel:Monitor:FillReadOverlap` (default 10 minutes, 10 minutes to 30 days) through a new
`IPerpetualVenueReader.ReadAsync(account, fillsFromUtc, ct)` overload: Hyperliquid `userFillsByTime`, RISEx one
`start_time` page, Lighter paging that stops once newest-first trades reach before the start. The monitor asks for the
full window on a first import, while a gap is open, and while an omission marker first recorded within
`Vessel:Monitor:OmissionRereadPeriod` (default 3 days, 1 hour to 30 days) is neither venue-forced nor imported since. A
window at the venue's bound falls back to the unchanged full read, with the same truncation, boundary, notice and
markers. A window read that does not return the newest stored fill (oldest raw row after the boundary, or the newest
retained fill missing by source ID) is replaced in the same run by the full read and logged. Remaining risk: a fill
published later than the overlap after its own time is read only by a later full read. Account reads keep the
60-second catalogue and reload it once only when a position or fill names an unlisted market; Hyperliquid `spotMeta`
is cached for 5 minutes. Order, funding and fill-history reads still force a catalogue reload. Details in
[venue-registry.md](venue-registry.md#incremental-refresh-184-december-9-2026).

Verified on 2026-12-09 against `scripts/test-db.sh`: non-incremental Release build 0 warnings, 0 errors; Unit 962
passed; UseCases 738 passed, 1 skipped; Venues 1099 passed, 5 skipped (idle window request counts and parameters,
fallback equal to the full read, catalogue kept when known and reloaded on an unlisted market for all three venues,
shared `spotMeta`); Api 428 passed; Integration 1614 passed, 2 skipped (S3), including `MonitorIncrementalRefreshTests`
(first import full, windows from the newest stored fill minus 10 minutes, overlap re-reads stored once, a window past
the bound falls back and its gap keeps later reads full, one full read after a new omission). The builder continuity
fixture now answers a capped window like the venue would. Upgrade step: none (no migration).

Review fixes (PR #189), verified on 2026-12-09 after merging `main` (PR #188): non-incremental Release build 0
warnings, 0 errors; Unit 971 passed; Venues 1099 passed, 5 skipped (opt-in live tests; the idle window fixtures now
return the stored fill, as a venue would); UseCases 738 passed, 1 skipped; Api 428 passed; Integration 1619 passed, 2
skipped (S3), including an empty window and a window without the newest stored fill each replaced by the full read in
the same run with both new fills imported and no gap, a healthy window with no extra read, a transiently omitted row
(missing P&L) read in full until a later read imports it and windows resume, and markers past the three-day period or
venue-forced not forcing full reads. Upgrade step: none (no migration).

### #185 Shared per-venue request budget

In review: branch `arch/185-venue-request-budget` (PR linked in trk #185). Every venue request takes its declared weight
from one token bucket per venue in `server_venue_budgets` (migration `20261209223031_VenueRequestBudget`) before it is
sent, in one autocommit `INSERT … ON CONFLICT DO UPDATE … RETURNING` that refills the bucket, checks
`server_venue_deadlines` and takes the weight, so every API and worker replica spends one budget. `BoundedJsonHttp` is the
single choke point: it takes the weight, stores every 429's clamped `Retry-After` for all ports, and charges size-based
weight (Hyperliquid history per 20 items, candles per 60) as soon as the response arrives. The bucket refills at
`Vessel:VenueBudget:WeightPerMinute:<venue>` and holds 30 seconds of it; defaults Hyperliquid 780 (worst minute 1,170 of
1,200), RISEx 720 (worst ten seconds 480 of 500), Lighter and Lighter RH 38 (worst minute 57 of 60). Monitor runs mark
their flow (`VenueReadScope.Monitor()`) and may spend the last `MonitorReservePercent` (50) of the bucket; other reads may
not. A read waits at most 2 s (monitor 15 s) with its 20 s read deadline paused, then fails as
`VenueRateLimitException { SharedBudget }`, never stored as a venue deadline: charts, market context and the instrument
catalogue answer the 429 wait notice (also for a venue 429, formerly 502), market sources and unrealized marks degrade as
before, Paper skips the venue without a read failure. Lighter's per-process gate is removed. `VenueReadConcurrency` is
unchanged. A ten-second burst was tried first and left chart reads about three Hyperliquid requests above the reserve.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 971 passed; UseCases 738
passed, 1 skipped; Venues 1107 passed, 5 skipped (endpoint weights and the next-request charge, the reserve floor by
priority, refusal without a request or stored deadline, the read deadline paused while waiting (fails with the pause
removed), a 429 on one port holding another, the market-context wait notice); Api 428 passed (venue 429 on candles,
market context and catalogue now the wait notice); Integration 1623 passed, 2 skipped (S3), including
`VenueRequestBudgetPostgresTests` (chart reads stop at the reserve while monitor reads spend it, refill to the cap, two
service providers on one database spending one bucket, a chart 429 holding the other process's monitor read and the
reverse with Retry-After still clamped to one hour). `UserVenueReadLimitIntegrationTests` now expects the wait notice
for a rate-limited candle read. Scripts 299 passed. Upgrade step: `migrate` applies `VenueRequestBudget` (creates the
empty table; no backfill or post-step). New optional settings, the same on the API and every worker. After merging `main` (PR #190): Release build 0 warnings;
Unit 971, UseCases 738 (1 skipped), Venues 1107 (5 skipped), Integration 1637 (2 skipped) passed; Api 427 passed, 1
failed under load (`PlayRequestLimitTests…POST /api/plays`, broken pipe), which passed alone three times.

Review fixes (PR #191 review, 2026-12-09):

- **Budget refusals no longer fail checks.** A check (not a Refresh) whose read the budget refuses is kept pending until
  the refusal's time (`DeferThrottledLeaseAsync` with `budgetUntil`): no failure counted, no state, error, state event or
  owner cooldown change, no venue deadline. A refused monitor read also stores `server_venue_budgets.busy_until` (added
  to the same, still unshipped migration `20261209223031_VenueRequestBudget`, which stays the latest), at most a minute
  ahead; `SystemMonitorStore` offers no check, backfill or funding candidate on the venue before it, and a check that
  finds it at its start stays pending. A venue 429 still fails the check and stores the venue deadline.
- **Size weight charged at once.** Hyperliquid's size weight is taken from the shared bucket by a charge-only take as
  soon as the response is parsed (the in-process carry-over remains only for a failed charge statement). The "at most
  1,170 per minute" claims now say that this bounds the weight taken before requests; size weight known only afterwards
  can add up to about 100 per 2,000-fill page to one minute, repaid by the requests after it.
- **Database clock.** Refills are timed by `statement_timestamp()`; only a test's injected `TimeProvider` replaces it.
  Venue deadlines stay on the callers' clock.
- **Total wait per standard read.** A standard read's budget waits share one 2 s allowance over all its requests (the
  outermost read clock sums its pauses), so a chart read ends within 22 s, inside the browser's 25 s timeout.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 971
passed (the ownerless-SQL inventory lists the changed scheduler and budget statements and the two hold statements);
UseCases 738 passed, 1 skipped; Venues 1108 passed, 5 skipped (the size charge taken at once as a charge-only take, a
refused monitor read storing the hold and a standard one not, two requests of one chart read refused once their waits
pass 2 s in all); Api 428 passed; Integration 1639 passed, 2 skipped (S3), including
`MonitorPostgresTests.A_check_the_shared_budget_refuses_is_postponed_without_a_failure_and_holds_the_venue` (a real
bucket refuses the check: failures 0, state, revision and error unchanged, pending until the refusal's time, no state
event or venue deadline; no due candidate on the venue meanwhile; another check claimed during the hold stays pending
without asking the venue; both offered again afterwards and the postponed check succeeds; a venue 429 still counts a
failure, sets `degraded` and stores the deadline) and
`VenueRequestBudgetPostgresTests.On_the_system_clock_the_database_clock_times_the_refill`. Scripts 299 passed. Upgrade
step unchanged: `migrate` applies `VenueRequestBudget` (now with the nullable `busy_until` column; no backfill).

Follow-up trk #210 (PR #196, 2026-12-10): an owner Refresh the budget refuses before it imports anything is released like
a postponed check (no sync failure, no state, error or venue deadline, no cooldown beyond a stored venue deadline) and
answers 429 `venue-busy` with `Retry-After` at the refusal's time; a run that lost its lease answers 502. While the
venue's `busy_until` lies ahead, Refresh admission answers `venue-busy` at once, before the read slot or any venue read.
The browser retries a `venue-busy` refresh up to three times, and a batch lists accounts still busy after that as
"Venue busy: …". Verified against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 973 passed; UseCases 738
passed, 1 skipped; Venues 1108 passed, 5 skipped; Api 428 passed (one run under load failed
`PlayRequestLimitTests…POST /api/plays` with a socket error, then passed alone); Integration 1650 passed, 2 skipped,
including `MonitorPostgresTests.An_owner_refresh_the_shared_budget_refuses_records_no_failure_and_answers_venue_busy`,
`A_refresh_inside_the_venue_budget_hold_is_answered_venue_busy_without_reading` and
`A_budget_refusal_of_the_read_replacing_an_unanchored_window_imports_nothing_and_answers_venue_busy`; frontend typecheck,
lint, build and 4584 tests passed. No migration.

### #186 Fill dedupe key without derived ContractId

In review: [#185](https://github.com/sloppitty/vessel/pull/185). Imported fills are unique on `(OwnerId, AccountId,
NativeContractId, SourceFillId)`, where `NativeContractId` is the stored generated `COALESCE(VenueContractId,
ContractId)` (migration `20261209200540_FillSourceIdentity`), and both store paths use the same identity
(`FillIdentity.SameTrade`, which also matches a copy without a venue contract under the same canonical contract). The
derived canonical name is out of the key, so a changed mapping is a fill conflict on the new `contract` field, not a
second fill. The native market stays in because RISEx trade IDs have no in-repo evidence of uniqueness across markets
(first review round; [execution facts](execution-facts.md#fill-identity-december-9-2026) has the per-venue evidence).
RISEx and Lighter have set `VenueContractId` on every fill since their first commit; Hyperliquid leaves it null only
where `ContractId` is the native coin. The migration refuses, changing nothing, when a trade is already stored twice
on one native market of an account, and its rollback refuses when a trade ID sits on two native markets of one
contract; the repair is the owner's (`deploy/README.md`, "Duplicate imported fills"). Verified by
`FillSourceIdentityPostgresTests` (mapping change on refresh and backfill, one RISEx ID on two markets through refresh,
backfill and one read, the database refusal both ways round, the migration with and without duplicates and its
guarded rollback), `FillConflictPostgresTests` and `FillIdentityTests`. Verified on 2026-12-09 against `scripts/test-db.sh`, merged with `main` at `3dde4200`: Release build 0 warnings; Unit 961 passed; UseCases 738 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed; Integration 1611 passed, 2 skipped (S3). Frontend typecheck, lint and build pass; tests 4566 of 4567 passed, the one failure being `PaperSettings.test.tsx` (known flake, trk #195), which then passed alone three times. Upgrade step: `migrate`
applies `FillSourceIdentity`, which rewrites `imported_fills` once for the generated column; no post-step.

### #187 Paper venue by capability and exact decimals

PR: https://github.com/sloppitty/vessel/pull/182. `PaperAccountCandidate` carries the account's `VenueId`, and `PaperScheduler` groups the tick's accounts
by venue: that venue's deadline, `PaperExecution` capability and candle reader, rate-limit deferral, real-monitor
capacity count and `vessel-venue-budget:{venue}`/`vessel-venue-paper-read:{venue}` keys apply only to its accounts,
and candle windows are shared only within a venue. A venue in backoff, at capacity or without a paper reader skips its
own accounts (checkpoints kept) instead of ending the tick; a missing reader or capability skips its accounts but
fails the tick after the other venues run, so health still fails (review fix). `ParseCandle` reads prices (and a
reported no-trade candle's volume) with `ExactDecimal.TryParseVenue` (nonnegative), so over-precise or
out-of-range text is a deterministic malformed candle, never rounded. Hyperliquid-only installs behave as before.
`CK_accounts_paper` still pins paper accounts to Hyperliquid (the owner's Hyperliquid-only rule); a second paper venue
needs an owner decision and a migration. The ownerless-SQL inventory now lists the parameterized venue lock statements.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 948 passed; UseCases
739 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed; Integration 1590 passed, 2 skipped (S3).
New tests: two paper-capable venues read their own candles (same contract, no shared window), a venue in backoff, rate
limited or at real capacity does not hold the other, and an over-precise candle price is rejected with the
five-minute source-failure timer started (`PaperWorkerPostgresTests`; the constraint is dropped only in the throwaway
database), plus exact-text parse cases (`PaperWorkerTests`). Upgrade step: none (no migration).

## #175 Frontend live updates and contracts

### #188 Event-scoped invalidation

In review: [#176](https://github.com/sloppitty/vessel/pull/176). Monitor events reload only the read areas their
type can change, for their account and Play (`features/workspace/invalidation.ts`). Unknown types, resets, missed
windows and an unknown head reload everything. Stream reloads use a 1 s trailing window. A new reload generation lets
the read in flight finish and then reads once more (`lib/generation-reads.ts`), in `useApiRead`, the shell's Overview
read, the monitor summary and `usePlayExecution`. Unmount, sign-out, disconnect, API replacement and key changes still
abort. Verified by tests for a burst of fills (one coalesced reload of only the fill areas, also at shell level),
unknown types, resets, slow reads that are not aborted, and unmount aborts. Frontend typecheck, lint and build pass.
The final full test run passed (216 files, 4554 tests); `PaperSettings` flaked under load in 3 of 7 runs and passes
alone. Not converted: the Plays editor's stored-Play reread and the Paper settings effect still abort on a new
generation. Upgrade step: none.

### #189 Recorded backend fixtures for API contracts

In review: [#183](https://github.com/sloppitty/vessel/pull/183). `ApiContractFixtureTests` (Vessel.Integration.Tests) serves the synthetic golden journal through
the real API over PostgreSQL on its fixed clock and records `plays-api.json` (list pages, counts, a Closed and an Open
Play, their executions, history), `activity-api.json` (pages, operation fills), `review-api.json` (document,
exclusions, a process lane), `overview-summary-api.json` (by portfolio and by account) and `notifications-api.json`
(head, pages, stream frames, claim, read all, read, preferences) under `frontend/src/test/contracts/`. Each entry keeps
the request path. They are written and compared through the monitor fixture's mechanism, now shared as
`ContractFixtures.AssertMatchesAsync` (`VESSEL_UPDATE_CONTRACT_FIXTURES=1` regenerates). Venue marks are fixed and
every venue HTTP request is refused and counted (asserted zero): without that the host read live Hyperliquid and RISEx
marks. `api-contract.test.ts` rebuilds the paths that have `api/*` path functions (inline-built routes are not compared), parses each body with the real guards,
asserts key values and checks that a renamed field is rejected. Verified: the recordings were identical across three
runs. Backend Release build 0 warnings; Unit 948, UseCases 738 (1 skipped), Venues 1079 (5 live skipped), Api 428,
Integration 1590 (2 S3 skipped) passed with the throwaway database. Frontend typecheck, lint and build pass; the full
test run passed 4565 of 4566, and the one failure, `PaperSettings`, passed alone (load flake). Guard strictness is
unchanged: `notifications.ts` rejects extra keys, the other guards accept them. Upgrade step: none.

## #176 Business logic out of Persistence; split large classes

### #190 Application ledger builder

PR: https://github.com/sloppitty/vessel/pull/184. `IPlayLedgerReader` (Application port, `Persistence/PlayLedgerReader`) reads a set of Plays' linked links,
orders, retained fills and allocations in at most eight owner-scoped queries; `PlayLedgerBuilder` (Application) builds
each ledger with `FillAllocations.Ledger` and its completeness. `RiskStore` (through `OpenRiskLedger`) and `SizingStore`,
and through it Review and the journal search projection, now use it; the stores only select Plays and load facts. The copies disagreed
on a linked order that is not stored (risk: missing executions; sizing/Review: silently no fills). It cannot occur: the
link's foreign key to its order is `ON DELETE RESTRICT` with the same owner and account (a new database test shows the
delete refused with 23001). The builder still treats it as incomplete everywhere. No existing result changed. Event
drafting re-read its facts until #191 moved it onto the builder; the Application-side copies in `PlaySettlement.Settle` (formerly `PlayExecutionService.Settle`, #192) and the
monitor's protection checks remain.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 953 passed (5 new builder
tests); UseCases 738 passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed; Integration 1603 passed, 2 skipped
(S3), 1 failed under load (`MultiOwnerWorkerTests…funding_read…`, passed alone). Upgrade step: none.

### #191 Event drafting in Application

PR: https://github.com/sloppitty/vessel/pull/188. The lifecycle event rules moved from `VesselEventStore.Mutations` to the pure Application `VesselEventDrafter`: each
event's type, severity, dedup key (including the counted cumulative quantity of `execution.filled`), source time and whether it
is history, relevance, timeliness, which newly claimed fills it announces (watched, at or after the baseline, not contradicting
the link's role, not a retrospective Play) and the `play.closed` result. The store keeps the fact reads, the `event_fills`
claims (the claim set is unchanged), sequencing, dedup, the outbox and `run_id`. The interceptor still records what a unit
saved, now as the Application `OrderLinkChange`; the event JSON policy moved to Application (`VesselEventSerialization`), and
`VesselEventJson` forwards to it. A status change's source time and closed result now use the ledger from one
`PlayLedgerReader` read for every Play in the unit, built by `PlayLedgerBuilder`, instead of per-change reads of links, orders,
fills and allocations; manual executions are read once. That is the same ledger: a link's order is on the Play's account (the link takes the
Play's account, and its foreign key to the order includes the account), and on the Play's contract, which Application enforces
when a link is made (`ExecutionMatcher`, `PlayLinkCommands`, and the `PlayOrderLink` constructor) and which is fixed once the
Play is planned; event capture relies on that, not on a database constraint. The order cannot be deleted (restricting foreign
key), and a linked link is unique per order, so a batched read adds no allocation that changes another Play's ledger. The store's constructor is unchanged.

Verified: no existing test changed, and every event test passed unchanged (event capture, fill capture batching including its
2-command count, golden payloads, monitor end-to-end with its contract JSON, notifications, Unresolved, order identity, recorded
API fixtures). New: 8 `VesselEventDrafterTests` (link, fill and status rules, open and close source times with backfilled and
incomplete facts, the manual close) and a command-count test showing `PlayLedgerReader.ReadAsync` issues the same number of
queries (at most 8) for one Play or two, with an allocation present. After review, a PostgreSQL event test
(`FillAllocationEventTests`) has one unit close two Plays on one account that share an allocated sell, with one of them also
opening in that unit: each `play.closed` carries its own Play's quantities and fee share, a null closed P&L (a split fill), and
its own source time, and the opened event its first entry's time. It passes unchanged on `main`, and fails when the capture loop
is made to swap the two Plays' ledgers. Within one save, status-change events follow the order capture sees the changes in
(the change tracker's, here the reverse of the order they were added), so a Play opened and closed in one unit has its
`play.closed` sequenced before its `play.opened`; that is unchanged from `main`, and the test pins it.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 961 passed (8 new); UseCases 738
passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed (API fixtures unchanged); Integration 1605 passed, 2 skipped
(S3). Upgrade step: none.

### #192 Split PlayExecutionService

PR: https://github.com/sloppitty/vessel/pull/186. `PlayExecutionService` (1,052 lines) is split without a behaviour change: `ExecutionReconciler` (Monitoring's
`IMonitorImporter`: retain, match, transitions), `PlayExecutionQueries` (execution view, allocated-fill pages, link record),
`PlayLinkCommands` (link, reject, unlink, rebind, declare Unresolved, return to Open) and `FillAllocationService`. The
settlement rules and transitions they share are in the internal static `PlaySettlement`. Units of work, account and Play
locks, version fences and status changes run in the same order as before. `PlayMapping` now holds the Play's API names and
DTOs (`StatusName`, `Summary`, `ToDtoAsync`), and `ReviewScoring` holds `Score`, `PlayScore` and `NotAllocated`, so services
no longer call `PlayService` or `ReviewService` statics. `Settle` still does its own reads rather than `PlayLedgerBuilder`,
because switching is not behaviour-identical: the builder reports a linked order that is not stored as incomplete, and
`Settle` reports only stored ones. The execution view also loads linked and offered orders in one read, and the narrowed-read
tests count these store reads. Tests use a TestKit `ExecutionServices` handle that forwards to the four services, so call
sites changed only type names. `HostCompositionTests` resolves the four services and checks that the importer is the
scope's `ExecutionReconciler`.

Verified on 2026-12-09 against `scripts/test-db.sh`: Release build 0 warnings, 0 errors; Unit 953 passed; UseCases 738
passed, 1 skipped; Venues 1079 passed, 5 skipped; Api 428 passed (API fixtures unchanged); Integration 1604 passed, 2
skipped (S3). Frontend (comment-only change): typecheck, lint and build pass; the full test run passed 4565 of 4566, and the
one failure, `PaperSettings`, passed alone (load flake). Upgrade step: none.

### #193 PlaysPage reducer and grouped PlayWorkspace props

PR: https://github.com/sloppitty/vessel/pull/187. The Plays editor's owner actions (save, status changes, review, Unresolved and
Return to Open, open, delete) and the shell's open requests moved from `PlaysPage` into `usePlaySession`, backed by the
`play-session.ts` reducer (busy work, dialog token, errors, epoch, the saved Play held). A response applies only while its
ticket's epoch and Play are current; unmount and API replacement bump the epoch and abort the open request; a first save
adopts the Play it created. The Play check is new: a late save for a Play the shell switched away from is now ignored.
`PlayWorkspace`'s 42 props are 14 plain props plus `sizing`, `execution`, `chart`, `journal`, `review` and `plan` slots; no
DOM or layout change. P6 in `frontend-review.md` is partly done (the manual-execution guard and the if-then rule keep their
own guards). Verified by reducer tests and hook tests (late save after a Play switch, unmount abort, API replacement);
the Play-switch test fails without the Play check. Only `Suggestions.test.tsx` changed, for the slot shape. Frontend
typecheck, lint and build pass; the full test run passed (219 files, 4579 tests). Upgrade step: none.

## Final verification

2026-12-10, on `main` at `95769103` (all 17 tasks merged).

- `pnpm check:docker` passed in 9 m 47 s: script tests 299 OK (1 skip); Release build 0 warnings; Unit 973, Venues 1108
  (5 skipped), UseCases 738 (1 skipped), Api 428, Integration 1646 (2 skipped, S3); frontend 219 files, 4580 tests,
  typecheck, lint and build clean. The 8 backend skips are the opt-in live-venue and S3 tests.
- `scripts/e2e-full-stack.py` needed two harness fixes, in the PR that records this section: the isolated subnet falls
  back to `10.213.x` when another Compose project holds all of `172.28.0.0/16`, and the fake venue answers
  `userFillsByTime`, which the incremental refresh (#184) now sends. With both, all 16 steps passed: 177 checks, 0
  failed, 18 m 14 s.
- Before the fake venue fix, step 3 (`3-link`) failed because the monitor run got an error for `userFillsByTime`; the
  product code was right, the harness was behind.
