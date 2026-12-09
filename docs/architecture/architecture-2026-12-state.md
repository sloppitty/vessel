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

PR: see branch `arch/177-template-test-database`. `JournalTemplate` (Integration tests) migrates one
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
