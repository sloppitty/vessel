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

Not started.

### #178 Indexed run id for notification run grouping

Not started.

### #179 Required constructor dependencies

Not started.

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

Not started.

### #183 Summaries without full-history loads

Not started.

## #174 Venue import scaling

### #184 Incremental venue refresh

Not started.

### #185 Shared per-venue request budget

Not started.

### #186 Fill dedupe key without derived ContractId

Not started.

### #187 Paper venue by capability and exact decimals

Not started.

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

Not started.

## #176 Business logic out of Persistence; split large classes

### #190 Application ledger builder

Not started.

### #191 Event drafting in Application

Not started.

### #192 Split PlayExecutionService

Not started.

### #193 PlaysPage reducer and grouped PlayWorkspace props

Not started.

## Final verification

Not started.
