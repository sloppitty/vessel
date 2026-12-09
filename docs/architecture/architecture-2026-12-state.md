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

Not started.

### #181 Docs and scripts cleanup

Not started.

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

Not started.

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
