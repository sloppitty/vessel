# Changelog

## Unreleased

### Added

- `AllowList` registration is supported: only the wallets listed in `VESSEL_IDENTITY_ALLOWLIST`
  can create a journal, and `check-config` no longer warns about it. The sign-in screen tells
  an unlisted wallet that it is not approved.
- `pnpm check:docker` runs the full local check in the pinned .NET SDK and Node images with
  its own throwaway PostgreSQL, removed on exit.

### Changed

- The Overview totals, Review's imported positions, the sizing fallback from Activity and an
  expanded Activity row read Activity's stored operations instead of loading your whole trading
  history; their figures are unchanged. After upgrading, the worker rebuilds each account's stored
  Activity once.
- Every venue request, from any API or worker process, now spends one shared request budget per
  venue, kept below the venue's published limit. Monitoring keeps a reserved share, so browsing
  charts can no longer starve protection checks, and a venue rate limit met by any read pauses
  every read of that venue. A chart read over the budget gets the usual wait notice. A scheduled
  check the budget cannot serve yet is postponed until it refills, never counted as a failure, and
  an account Refresh it refuses says the venue is busy and retries shortly instead of failing. New
  settings: `Vessel:VenueBudget:WeightPerMinute:<venue>` and `MonitorReservePercent`; the upgrade
  adds one table.
- Candle requests within the same candle interval (at most one hour) share one cached venue
  read, and each user can start at most 30 candle venue reads per minute; further reads get
  a wait notice.
- Moving or resizing a chart drawing updates the Play once, when you release it; an
  interrupted drag leaves the drawing where it was.
- The execution totals' venue closed P&L, and the same field in the Play bundle export, is
  null instead of a partial sum when a fill is allocated between Plays.
- When the host .NET SDK does not match `global.json` and Docker is available, the pre-push
  hook runs the backend build in the pinned SDK image instead of skipping it.
- Live updates reload only the data an event can change, at most once a second, and no
  longer cancel a slow page load: importing many fills no longer keeps Review or Activity
  loading.
- `docker compose up` no longer runs database migrations: `migrate` sits behind its own Compose
  profile and runs only through `./vessel upgrade` or `docker compose run --rm migrate`. After a
  manual version change, `up` leaves the API unready until migrations run, instead of
  migrating the database without a backup.
- The monitor worker now keeps Activity's stored operations current, writing only the operations
  that changed. A page load that finds an account out of date updates it at once without waiting,
  so your own changes show immediately; only while the worker is updating that account does the
  page show its last update with a notice to reload.
- Notifications group a run's events through an indexed run id instead of reading the event
  payloads, so grouping stays fast as event history grows. The upgrade adds the column, fills
  it for retained events and replaces the old index.
- Remapped contracts no longer import a venue fill twice: a fill is identified by its venue
  trade ID on the venue's own market, not by Vessel's contract name, and a trade reported under
  another contract name keeps its first copy and shows as an import conflict on its contract.
  The upgrade adds a generated column and replaces the unique index, and stops, changing
  nothing, if a trade is already stored twice (see `deploy/README.md`, "Duplicate imported
  fills").
- Account checks and Refresh make fewer venue requests: after the first import they read only
  fills since the newest stored fill, with a ten-minute overlap (`Vessel:Monitor:FillReadOverlap`),
  and reuse the shared market catalogue unless the read names a market it lacks. A window that
  reaches the venue's page limit, or does not return the newest stored fill, an open history gap
  or an execution omitted in the last three days (`Vessel:Monitor:OmissionRereadPeriod`) still
  reads the full recent window with the same notices.

### Fixed

- Two RISEx fills with the same trade ID on two markets that share a contract name each get
  their own execution event and notification; before, only the first did. The upgrade
  announces nothing and announces no fill twice. A second copy in an order you had not linked
  yet is announced when you link it.
- A Play that opens and closes in one update gets its opened event before its closed event.
- A refused public Lighter read no longer marks a valid read-only token refused, and refused
  Lighter catalogue or candle reads degrade instead of failing with a server error.
- A Lighter execution omitted on two history pages counts once, so protection checks no
  longer become unknown for every Play on the account.
- A RISEx percentage TP/SL whose size the venue does not report shows no size instead of 0,
  and once filled it is flagged as possibly missing executions.
- A venue account that has not been read yet shows its positions as unknown on Accounts and
  Overview instead of 0.
- A closed Play's event and notification no longer list an unknown manual fee as a zero fee:
  `play.closed` leaves it out and sets `feesComplete` to false, and the notification says
  that some fees are unknown.
- The `play.status-changed` event names a cancellation `changed-mind`, as the API does.
- A paper candle read no longer makes Refresh, settings, link or Play edits on the account
  wait or fail with 503.
- A worker with a custom `Vessel__Worker__Deployment` no longer fails every heartbeat,
  restarts with exit code 3 about every 10 minutes, or makes Check answer 503.

### Removed

- `Vessel__Messaging__Deployments` is no longer read: monitor and notification health come
  from whichever deployment runs the module.
- The standalone Review design mock (`review-proposal.html`) and the `spikes/wolverine/`
  research spike (restore it from `a67acd55` to reproduce the Wolverine research).

## 0.4.4 - December 4, 2026

Release notes: [docs/releases/v0.4.4.md](docs/releases/v0.4.4.md).

v0.4.3 was tagged but never published: its release verification could not read the v0.4.2
deploy files, because the verification job checked out the repository without its tags. No
0.4.3 images or GitHub Release exist. 0.4.4 carries every change below; upgrade from 0.4.2
straight to 0.4.4.

### Added

- An opt-in pre-push hook (`git config core.hooksPath scripts/hooks`) runs the quick checks
  the pushed files need and refuses a `v*` tag that fails `scripts/release.py check --tag`.
  See `docs/development.md`. (#138)
- `deploy/vessel` operator command: `status`, `preflight`, `backup`, `upgrade --to X`,
  `restore --from DIR` and `rollback`. Changing commands print their plan and need `--yes`,
  stop every writer (paper and notification workers included) and restart what was running;
  a backup is timestamped, never overwritten and always taken before a migration. (#163)
- `deploy/vessel upgrade` runs the post-steps in each release's upgrade manifest
  (`docs/releases/vX.Y.Z.upgrade.json`, carried in the API image) for every release it
  crosses. From 0.4.3 on, it stops before changing anything when the target's manifest is
  missing or cannot be read. (#165)
- `scripts/release.py check` requires the upgrade manifest from 0.4.3, and release
  verification upgrades the previous published release, with data, through `./vessel
  upgrade`. (#165)
- A `vessel-upgrade` agent skill runs the operator command, and only when the owner asks for
  a deployment. (#165)
- `activity-rebuild [--apply]` and `activity-verify` commands, and the optional
  `Vessel:Activity:ReadModel` setting (`Projection` by default, or `Memory` for the previous
  in-memory path). (#170)
- `Open` registration (`Vessel:Identity:Registration=Open`) is supported for an installation
  reachable only from a trusted private network: any wallet that signs in registers with its
  own journal, and the API is ready without an operator wallet, so a new installation starts
  without `identity bind-wallet`. No wallet takes over the configured owner. There are no
  per-user quotas yet, and `check-config` warns when `Open` is set. See `deploy/README.md`,
  "Registration policies". (#172)

### Fixed

- Release verification checks out the full history, so the upgrade check can read the
  previous release's deploy files from its tag. This stopped v0.4.3 before publication.
- After an API outage, open pages kept their load error until the next event. The shell now
  reloads once when the event stream returns. (#84)
- The instrument selector keeps the keyboard highlight in view in long lists. (#84)
- A file download on iOS Safari could be cancelled because its link was released at once. (#84)
- Docker stopped the API and the workers after 10 seconds although they drain for up to 30.
  Compose now allows 40 seconds, so a stopping worker no longer leaves a check "running". (#84)
- Identity records that carry a session token or pairing secret no longer print it when
  turned into text. (#84)
- A live stream that stopped sending data, for example after a Wi-Fi or network change, kept
  showing "Live" with frozen prices. Both streams now reconnect within a minute and resume
  where they left off, and the chart shows "Reconnecting" while it is down. (#135)
- Activity marks an operation whose net result is unknown, or whose coverage is incomplete,
  with a coverage badge on the row. (#136)
- Review no longer prints a signed zero or a coloured "$0" for a tiny amount, prints R as
  "R" like the Play receipt, gives average loss its sign, and colours every figure by its
  exact value with exact zero neutral. (#136)
- With imported positions counted, Review labels the weighted figures as weighted and counts
  "results" where positions are included. (#136)
- Monitor: a history gap or an omitted execution no longer switches off the "no stop at all"
  check. A gap now affects only Plays that started before it ended, and an omission only its
  own contract; quantity comparisons stay unknown where the gap applies. Accounts that
  already hold a gap can raise a missing-stop critical after the upgrade. (#139)
- A tab left open across an upgrade now shows a "New version" notice with a Reload button,
  and a read that fails because the versions differ says to reload where it used to report
  incompatible data. Reload asks first while Play work is unsaved. (#141)
- A refresh with an incomplete position read (for example an unreadable Hyperliquid builder
  DEX) no longer shows 0 positions and $0 unrealized P&L. They read as unknown with a reason
  until the next complete read, and Activity draws no snapshot conclusions from an
  incomplete read. (#142)
- Activity's unrealized P&L uses the average cost of the quantity still open, where it used
  the average of every entry. After buying 10 at 100, selling 5 at 110 and buying 5 at 120,
  a mark of 130 now reads +200, matching the venue, where it read +233.33. (#143)
- Unrealized P&L uses only the mark of the operation's own market. A retired RISEx market
  shows unknown where it could take its successor's mark. (#143)
- Monitor: a stop cancelled without filling now raises its critical after two checks a
  minute apart even while the entry keeps filling. Each new fill used to restart the
  confirmation, so the no-stop warning stayed hidden while the position grew. (#144)
- One unrecognized venue row (a new Lighter trade type, an unknown Hyperliquid or RISEx
  side, a RISEx negative fee) no longer stops an account's whole import. It leaves an
  omission marker and its operation counts as incomplete everywhere. A malformed row or
  response still fails the read. (#145)
- Open risk counts a part-filled stop for the quantity it still rests for, read from the
  linked order as the venue reported it (45 where it reported 9 in a two-stop example). A
  fully filled stop still adds nothing, and stop order facts that do not add up make the
  Play's open risk unknown. (#146)
- The Plays list kept a Play's result and R after a later refresh found that one of its
  orders had left an execution out, although Review had already withdrawn it. The list now
  follows Review. (#147)
- Overview leaves out operations with known missing executions from its realized total and
  count, as Review and Sizing do, and says how many it left out. (#148)
- "Limited history" no longer appears on Overview just because an account has funding
  coverage. (#148)
- Overview's unrealized P&L is labelled "at last refresh" with its time. (#148)
- Review and the Overview summary keep the last loaded figures on screen while a background
  reload runs, where they went back to "Loading…". (#149)
- Balances no longer combine the perpetuals of one refresh with the wallet or positions of
  another: a snapshot and its rows are read in one statement. (#151)
- A separate-ledger Hyperliquid account whose stablecoin wallet was never read shows an
  unknown balance with a reason, where it showed the perpetuals alone. An observed empty
  wallet stays a known zero. (#151)
- Monitor: an open order Vessel cannot read now leaves only its own market's stop coverage
  unknown, where it left every Play on the account unknown: a Hyperliquid order with
  attached TP/SL on its own market, and a Lighter TWAP or unsized order. The reason names
  the order kind. Anything that cannot be attributed safely, including a Lighter order with
  flags, still leaves the whole book unknown. (#152)
- Review loads much faster (about 1.8 s to 0.2 s on the benchmark journal): unassigned fills
  are counted by order key, and only the closed Plays in the selected scope are read. An
  excluded Play now lists its reasons in a stable order, by fill time. (#153)
- An API or worker image older than the database schema now refuses to become ready or to
  start, and logs the unknown migration IDs. (#157)
- A worker whose loop makes no progress for `Vessel:Worker:StaleExitAfter` (default 10
  minutes) exits with code 3, so Compose restarts it. (#157)
- Requests and workers no longer hang on a blocked database: lock waits time out after 10
  seconds and statements after 25, and the API answers 503 "The database is busy. Try again
  in a moment." with `Retry-After: 1`. (#159)
- A busy database no longer leaves a monitor lease held, fails same-owner monitor admission
  or live event delivery, loses a failed event attempt, or blocks sign-in during the
  identity cleanup, which now deletes in batches. (#159)
- Saving a Play request larger than 2 MiB is refused before it is parsed ("Play request is
  too large."). (#160)
- Notification settings no longer keep an old load error on screen while Retry reads, and a
  save is no longer undone by a background reread that started before it. (#161)
- The web app rejects Review, Overview summary, account and portfolio responses without
  `tradingMode`, Overview summaries without `paperExecutionCount`, and venues missing a
  capability flag. (#164)
- Warnings about real accounts were not delivered while the app was in Paper mode. They are
  again, a popup link cancelled with Keep editing no longer marks the warning read, and the
  sidebar and header Notifications links return to the top-level page. (#134)
- Refresh was refused for good when a worker stopped in the middle of a Check. A check whose
  lease has expired now releases the account at admission. (#133)
- Prices are shown exactly, with the instrument's tick precision, on pages, chart controls and
  protection warnings, where some were rounded. (#132)
- Hyperliquid: while builder-market metadata cannot be read, Refresh and Check no longer prove
  fill continuity and fill imports wait, so a missing builder-market fill can no longer hide
  behind newer fills. History backfill retries without storing a partial page. (#131)

### Changed

- One shared rule decides that a venue read failed (`VenueFailures.IsReadFailure`). (#84)
- Number formatters are created once and reused. (#84)
- Backups, dumps and key-ring files are git-ignored, and `docs` and `spikes` are left out of
  the image build context. (#84)
- Claude Code can see the repository skills through `.claude/skills`. (#84)
- Added the November 2026 codebase health review under `docs/architecture`. (#84)
- Tests: a hand-checked golden journal (`docs/architecture/golden-journal.md`) is asserted
  through Activity, Overview, Review, Sizing, Open risk and the Plays list, with identities
  that tie the screens to each other. (#137)
- The web app no longer accepts monitor, account, portfolio, history-coverage and review
  responses with fields missing. Those fallbacks existed for older API versions, which the
  version notice now covers. (#141)
- Eighteen page reads share one hook (`useApiRead`) for cancelling, discarding stale answers
  and error text. (#149)
- Activity's per-account fill reads and the Plays search use new indexes (about 3.9 ms to
  0.06 ms and 5.8 ms to 0.4 ms on the benchmark journal). (#154)
- The web app also requires every field the API always sends in Play execution, Play list
  and history, sizing, risk settings, manual ledger and account snapshot reads, where it
  filled in defaults for older API versions. (#155)
- Store ports no longer have default members: every production store implements each member
  explicitly, and an architecture test rejects new defaults. (#156)
- Every Compose service has capped logs, `no-new-privileges`, no capabilities beyond those
  listed and a read-only root, and every long-running service has a health check (new for
  web and the TLS proxy). (#157)
- Releases build both images once and publish exactly the images that were verified;
  rerunning the same release run reuses the originally built pair, and the GitHub Release
  lists both image digests. (#158)
- Base images are pinned by digest and workflow actions by commit SHA with token-free
  checkouts; Dependabot proposes the updates. (#158)
- Each API and worker process uses one connection pool for journal reads and one for
  identity and server-wide reads, so a nested borrow can never wait for a pool it holds; the
  paper worker's lock session has its own connection. (#159)
- Chart drawings are stored in their own table, so the Plays list, Review, Sizing and
  exports no longer load them. (#160)
- The shared read hook also covers Activity, the Plays list rows, the settings forms,
  history coverage, account snapshots and the paper, ledger and open-risk reads. (#161)
- Activity's cache survives monitor checks that only refresh observations, cached pages are
  not sorted again, account reads reuse the owner-wide aggregate, repeated strings are
  stored once, and an aggregate too large to cache logs a warning. The benchmark also times
  a Play's execution view. (#162)
- Trading mode is a required type in the backend: no call reads the real journal because the
  mode was left out, real-only endpoints are declared with `.RealOnly()` metadata, and every
  API endpoint must be classified as real-only or mode-aware. (#164)
- `deploy/README.md` keeps only what the operator command does not cover; the manual upgrade
  and backup command blocks point to `./vessel`. (#165)
- `AGENTS.md` now holds only current rules. Dated history moved verbatim to
  `docs/decisions.md`, area rules to `backend/`, `frontend/` and `deploy/AGENTS.md`, checked
  by `scripts/check_decision_log.py`. (#166)
- Agent sessions (Claude Code through `.claude/settings.json`, Codex through `.codex/`) run
  `scripts/agent_guard.py` before each command and refuse reading or printing `.env` files
  and secrets, force pushes and tag pushes or moves, image publishing, migrating or querying
  the development database, and destructive commands against the owner's Compose project,
  including through wrappers, shells, here-documents and pipes. (#168)
- `scripts/release.py check` compares the current-release examples in the docs, and with
  `--tag` refuses a changelog section that does not name, as `#N`, every pull request merged
  since the previous tag; the release pull request (the one that adds the release notes) is
  exempt. (#168)
- Activity pages, filters and counts are served in SQL from a per-account read model: at
  four times today's history a filtered page takes about 10 ms instead of 2.6 s. (#170)
- RabbitMQ and Wolverine are removed. Events and Checks wake the workers through PostgreSQL
  `LISTEN/NOTIFY`, with the 30-second catch-up as the safety net; the API and every worker
  start with only PostgreSQL, and live delivery typically takes under 0.1 s. A broker outage
  can no longer stop protection checks. (#171)
- Newtonsoft.Json is pinned to 13.0.3, the version the images already shipped. (#171)

Migrations: stop the API and every worker, back up, then apply the journal migrations with
the explicit migration service before starting the updated images. The updated API and
workers need these columns, so they must not start against an unmigrated database.

- `20261117090000_SnapshotPositionsComplete` adds `PositionsComplete` to account snapshots.
  It is additive and existing snapshots stay complete.
- `20261117102251_UnrecognizedRowOmissions` adds the `unrecognized-row` omission kind and
  widens `accounts.HistoryNotice` to 1,200 characters. Roll it back only from a backup.
- `20261118010457_DatabaseHygieneIndexes` adds an index on fill times per account and a
  trigram index for Plays search. It creates the `pg_trgm` extension in `public`, which the
  database owner may do; otherwise a superuser runs
  `CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public;` first (see `deploy/README.md`).
- `20261120115353_PlayDrawingsTable` creates `play_drawings` and copies every Play's drawings
  unchanged. The old `plays."Drawings"` column stays, unread, until a later release drops it;
  rolling back copies the current drawings back into it.
- `20261120143000_ActivityExecutionRevision` adds an execution revision that moves only when
  retained history changes, so observation-only refreshes keep Activity's cache. It is additive.
- `20261120200000_ActivityReadModelTables` adds the Activity read-model tables. They start
  empty and are built on the first Activity read, or ahead of time with `activity-rebuild --apply`.

After upgrading: once every updated host is running, rebuild the Plays list projection in
full, once. Rows that went stale before this release are not repaired by a plain rebuild,
which skips rows that already hold the current projection version.

    docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll play-search-rebuild --apply --all

Compose: `docker compose up -d` recreates every container and creates the `api-tmp` volume.
Restore commands that run as root now need `--cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add
FOWNER`. With `tls internal`, Caddy logs that it cannot install its root certificate, because
its root filesystem is read-only; see `deploy/README.md`.

Configuration: `Vessel:Worker:StaleExitAfter` (optional, 2 minutes to 2 hours, default 10 minutes).
Optional `Vessel:Database:LockTimeout` (default 10 seconds) and `Vessel:Database:StatementTimeout`
(default 25 seconds, below the connection's `Command Timeout`); `check-config` validates them.
Size PostgreSQL `max_connections` for two pools of `Maximum Pool Size` per API and worker
process, plus one listening connection per monitor, notifications or verification worker
replica and one paper-worker connection. PgBouncer drops or refuses the `options` startup
parameter, so the limits do not apply behind it, and a transaction-pooling PgBouncer does not
pass `LISTEN/NOTIFY` (delivery then falls back to the catch-up); see `deploy/README.md`.

RabbitMQ: the broker is gone. Keep a copy of the 0.4.2 deploy files and the broker lines of
the operator's environment file for a rollback, then use this release's deploy files and
`./vessel upgrade`. The leftover broker container, its volume and the Wolverine schemas are
removed by hand later, as `deploy/README.md` ("From v0.4.2 to v0.4.4") describes. The
`RabbitMqUri`, `Prefix`, `DeliveryLimit` and `StorageSchemas` messaging settings are ignored
if left in place.

Registration: `Vessel:Identity:Registration=Open` (in Compose, `VESSEL_IDENTITY_REGISTRATION=Open`)
lets a new installation start without `identity bind-wallet`. Use it only where the origin is
reachable from a trusted private network: there are no per-user quotas yet. `Closed` and
`Invitation` behave as before.

Pull requests without an owner-facing change: #130, #150, #169.

## 0.4.2 - November 7, 2026

Release notes: [docs/releases/v0.4.2.md](docs/releases/v0.4.2.md).

### Fixed

- The Play editor's Account field showed nothing for the selected account in Brave: its
  trigger turned the value into a container through `:has()` and Brave laid it out 0px tall.
  The container query is gone; the venue tag now shrinks before the account name instead.

No migrations and no configuration changes.

## 0.4.1 - November 4, 2026

Release notes: [docs/releases/v0.4.1.md](docs/releases/v0.4.1.md).

### Added

- A Closed Play shows where its stops started once they were moved, for example to break-even
  after the entry filled. The chart draws each original stop the entry no longer has as a
  faint, fixed `SL orig` line, and the Review tab's "Stops moved" section lists each moved
  entry with how many times it moved, its original stops (with their plan revision) and its
  final stops. It is read from the existing plan revisions; Cancelled, Unresolved and
  retrospective Plays show nothing, and no result, R or sizing figure changes.

### Changed

- The chart's active timeframe is a filled, outlined, bold chip instead of a text colour change
  alone, readable in every built-in theme.

No migrations and no configuration changes.

## 0.4.0 - November 2, 2026

Release notes: [docs/releases/v0.4.0.md](docs/releases/v0.4.0.md).

### Added

- Hyperliquid builder markets, such as gold (`xyz:GOLD`), stocks and indices, can be planned,
  charted and tracked, including their positions, orders, fills and funding. USDC-margined
  builder DEXes only; balances stay the primary DEX's. Settings has a Market sources section to
  hide a source from the selector; Plays on its markets stay. Apply the `MarketSources`
  migration.
- One instrument selector for every venue, with Category, Source and Instrument columns that
  appear when a venue has them, and search by the venue's keywords (`xau` finds gold).
- `scripts/benchmark.py` times Activity, Review, the Plays list, Overview, open risk and search
  over a synthetic multi-year dataset in throwaway containers; it never runs in CI.
- Several Plays closed by one exit fill, or a flip fill that closes one Play and opens another,
  can now be split between them by the owner, conserving the fill's quantity and splitting its
  fee pro rata. Such a Play closes with its own local result; its venue result reads "Not
  allocated" and it is left out of Review's scores and sizing.
- The journal can be searched: titles, theses, invalidations, strategies, evidence notes,
  reviews, log entries and image notes, with the matching field and an excerpt. Ended Plays in
  the list show their exit, result and estimated R. After the migration, run
  `play-search-rebuild --apply` once to index existing Plays.
- The monitor worker now reads settled funding about every 6 hours (`Vessel:Funding:Interval`)
  for accounts with an Open Play or kept history, after protection checks and without
  delaying them.
- A Play shows the funding it settled when it is provably the only position on its market over
  its holding window; otherwise the line says the funding is shared or its coverage incomplete.
  Funding is never added to a result.
- Activity no longer walks across executions an import left out: the operation they interrupt reads
  "direction unknown: executions omitted" instead of a phantom opposite operation, and
  venue-forced executions show as rows with their exclusion. A round trip across an omission
  can no longer become a retrospective Play.
- Executions an import leaves out (Lighter liquidations, deleverages, settlements and
  fee-bearing trades, rows without reported P&L, unrecognized markets) now leave durable
  markers. An order with an omitted execution is known to be missing executions, so its Play
  is neither settled nor scored. A RISEx trade without reported P&L no longer fails the whole
  refresh.
- Accounts that keep their execution history warn of an open position with no resting stop
  and no Open Play.
- History gaps on Hyperliquid accounts can be backfilled from Account detail. The monitor
  reads the gap's executions in its own runs behind protection checks, proves each page continues
  the last, and closes only the part of a gap it proves; what the venue no longer serves is marked
  beyond its reach. Backfilled executions never raise notifications.
- Accounts can keep their execution history (Manage account → Keep execution history): the
  monitor reads them on its schedule even without a Play, after protection checks. Account
  detail shows what each import covered and any gap it may have skipped.
- One if-then rule per trading mode. Write one, or promote a next action, from the Thesis
  tab. Plan it shows it for an acknowledgement or an exception with a reason, never blocking;
  the review asks whether you followed it, and Review counts the answers.
- Daily and weekly loss limits in R (Settings → Risk limits). Today's and this week's loss, by
  your reporting week, shows beside open risk; a reached limit is flagged in Suggestions and at
  Plan it, where you can add a cooldown note. Nothing is blocked.
- Review's Week view shows one reporting week: its results, exclusions, process cases and
  repeated mistake tags, your latest next actions and the Plays waiting for review. Settings →
  Reporting week sets its time zone and first day (UTC and Monday until you change it).
- Settings → Cost assumptions: your round-trip fee and slippage per venue. A Play's
  summary shows the assumed cost beside the planned figures, in R when the stops give a
  loss. Nothing else reads it.
- Funding history now fills in window by window: a venue whose page budget cannot
  hold 30 days (such as Lighter) is covered over successive Refreshes. Coverage says when
  it is partial, and missing funding is never shown as zero.

- A missing-stop warning offers "Link this stop" for a compatible resting stop order, and
  the monitor panel explains that checks are periodic, not stop protection.
- The monitor flags a stop beyond the venue's reported liquidation price as critical:
  the position would be liquidated before that stop could act.
- Positions keep the venue's reported liquidation price and margin mode, and a Play's
  Execution panel shows them now and at its first entry fill. Unknown stays unknown.
- A saved Play can be downloaded as a zip: its plan revisions, history, executions,
  review, log and evidence notes as JSON, with every evidence original unchanged.
- Settings → Data export downloads an account's retained executions or funding as CSV,
  with native IDs, exact amounts and fees kept apart, for reconciliation tools. Nothing is
  computed, and it is not a tax report.
- Review can download its current selection as CSV: the scored Plays and imported
  positions, then the exclusions with their reasons. Amounts stay exact, unknown stays
  empty, and text cells are protected against spreadsheet formulas. It is not a tax
  report.
- A Play's Execution tab also lists compatible orders placed shortly before
  you saved it (24 hours by default), under "Placed before this Play was
  saved", so a fast entry you journaled afterwards can be linked by hand.
  Vessel never links them by itself (D-20).

- Open risk: the loss if every current stop fills across your Planned and
  Open Plays, long and short shown apart and never netted. A stop at or
  beyond its entry adds nothing, and a Play that cannot be measured is
  counted as unknown, never partly summed. Capital context shows this Play's
  own increment as you edit it, Overview has an Open risk tile, and Settings
  has an optional soft limit, blank until you set it, which is flagged and
  never enforced (G-06).

### Fixed

- Open risk stays unknown for unfinished leverage or unallocated executions of a split
  order. A flip allocation cannot be removed while later entry allocations depend on it.
- Review CSV exports use the displayed imported-position threshold. Play bundles verify
  each included original's recorded size and SHA-256 before delivering the download.
- Changed Lighter fill reports reach conflict recording, stale search projections stay
  out of results, and failed history rereads label the previous data and offer Retry.
- The missing-stop, oversized-stop and position-size warnings now also open when the position
  or the order keeps changing size between checks.
- A stop that stays smaller than its Play's position now raises the undersized-stop warning
  even when the position or the stop keeps changing size.
- When a venue later reports a retained fill with different values, Vessel keeps the first
  copy and lists the fill and the fields that differed in Account detail.
- Hyperliquid: chart and suggestion prices follow the venue's decimal limit, so a planned
  low-priced level matches the order the venue accepts. A wallet read failure on a
  default-mode account no longer blocks the perpetuals refresh; the account balance shows as
  unknown until the wallet is read again.
- RISEx: history pages share one fixed end time, so new trades cannot shift them, and
  the history notice counts trades on unrecognized markets.

### Upgrade

- Stop web, every API and every worker/replica (including notifications and
  optional paper workers), then back up both database schemas, evidence,
  credential keys and private configuration. Use matching v0.4.0 images and
  apply the explicit migration service before restarting. No new identity
  migration is included.
- Journal migrations, in order: `20261021144248_RiskSettings`,
  `20261021164349_RiskContext`, `20261021180627_FillImportConflicts`,
  `20261022100811_ReportingSettings`, `20261022104353_LossLimits`,
  `20261022124043_IfThenRule`, `20261022143200_HistoryRetention`,
  `20261022182854_HistoryBackfill`, `20261022185700_ExecutionOmissions`,
  `20261022193325_FundingSchedule`, `20261023075337_JournalSearch`,
  `20261023083202_FillAllocations` and `20261102123723_MarketSources`.
- After `migrate`, run `play-search-rebuild --apply` once so existing Plays are
  searchable (dry-run by default; see the deployment guide).
- No new required configuration. Limits, history retention and market sources
  keep their off or blank defaults; the monitor's funding read runs about
  every 6 hours (`Vessel:Funding:Interval`).
- Roll back with the pre-upgrade backup and matching previous images; the down
  migrations of `FillAllocations` and `UnresolvedStatus` refuse to run once
  allocations or Unresolved history exist.

## 0.3.5 - October 28, 2026

Release notes: [docs/releases/v0.3.5.md](docs/releases/v0.3.5.md).

### Added

- **Connect a phone.** Sign in on a phone or tablet without a wallet: Settings
  → Sessions → Connect a phone asks for one wallet signature and shows a
  single-use QR code, valid for two minutes, with an optional code to type.
  The phone scans it from Vessel's sign-in screen (Scan a code from your
  desktop) or with its camera app, then shows a six-digit code that must be
  typed on the computer to approve it. The phone gets its own session, listed
  as "Paired" and revocable like any other. A second device scanning the same
  code cancels it.
- Activity shows **Unrealized P&L** for open operations, in Journal and Paper
  playground, replacing the table's Play column. Hyperliquid, RISEx and Paper
  (through Hyperliquid) mark the remaining quantity at the venue's current mark
  price, read server-side through the shared 10-second market-context cache.
  Lighter, which has no market context, uses the latest refresh's
  venue-reported figure, and only when that snapshot is newer than the last
  execution and holds exactly the remaining position. Closed operations show
  "—"; an open operation that cannot be priced shows "Unavailable", never zero.
  The tooltip gives the exact value, its source and time, and states that it is
  before fees and funding. The values are observations: they are read per page
  outside the Activity version, so a moving price never flags changed history,
  and they never enter Review, sizing, Overview or Play results.

### Changed

- "Keep me signed in" now lasts 10 days idle instead of 14, with the 30-day
  absolute limit unchanged. Installations that set
  `Vessel:Identity:Session:RememberIdleDays` keep their value.
- The web server sends `Permissions-Policy: camera=(self), microphone=(),
  geolocation=()`.
- The linked Play, and Journal this trade, moved into the expanded operation
  row. Journal this trade replaces "Inspect retrospective eligibility" on closed
  operations that are not on a Play, since both opened the same preview.
- The compact Overview and account-detail operation tables are unchanged.
- Activity page rows gain optional `unrealizedPnlUsd`, `unrealizedPnlSource`,
  `unrealizedPnlMarkPrice` and `unrealizedPnlAsOfUtc` fields.

### Fixed

- The startup warm-up readiness tests no longer race the three-second warm-up
  deadline on a busy runner; the deadline now uses the registered
  `TimeProvider`. Production behaviour is unchanged.

### Upgrade

- New identity migration `20261027213124_DevicePairing`; stop every writer,
  back up both schemas and apply it with the explicit `migrate` service before
  starting the new hosts. No new journal migrations.
- No new required configuration. Phone pairing needs an HTTPS origin the phone
  can reach, not a desktop loopback address.

## 0.3.4 - October 25, 2026

Release notes: [docs/releases/v0.3.4.md](docs/releases/v0.3.4.md).

### Added

- A sticky shell header keeps a session-only route breadcrumb and shared
  notices on every page. Drill-downs retain their context, and returning to a
  saved Play respects unsaved-work protection and ignores superseded requests.
- The brand subtitle switches between Journal and Paper playground, with a
  confirmation dialog before discarding unsaved or in-flight Play work.
  Paper has its own boat mark and theme-derived accents; the disclosure appears
  once in the header instead of repeated per-item chips. Reduced motion skips
  the switch animation.

### Removed

- **Breaking:** the API token (Token sign-in) is gone; Vessel signs in with
  Ethereum wallets only. The API, workers, `check-config` and `migrate` refuse
  to start while `Vessel__Auth__Token` is set or `Vessel__Auth__Mode` is
  anything but `Wallet`, and readiness waits until the operator's wallet is
  bound. Sign-in needs HTTPS. `compose.yaml` now carries the identity
  settings (`VESSEL_IDENTITY_ORIGIN` is required) and `compose.wallet.yaml` is
  removed. Token installations must follow "Moving from the API token to
  wallet sign-in" in `deploy/README.md` before upgrading: keep the owner GUID,
  migrate, bind the operator's wallet, then start. No journal migration.
- The browser's API token screen, the Token-mode owner card and its Settings
  panel; `/api/auth/config` no longer reports a mode.

### Changed

- Workers no longer register ASP.NET authorization, so they also start in the
  Development environment. `scripts/dev.py` applies the identity migrations and
  `identity ensure-owner` in `migrate`, allows sign-in from the Vite page and
  adds `pnpm dev:identity` for binding a development wallet.

### Upgrade

- **Wallet sign-in and HTTPS are required.** Stop web, every API and every
  worker/replica, including notifications and optional paper workers, and back
  up both database schemas, evidence, credential keys and private configuration.
  Use matching v0.3.4 images and this release's deploy files.
- Token installations must remove retired token/mode settings, configure their
  public HTTPS origin, run the explicit `migrate` service and bind the operator
  wallet before starting. Preserve the existing owner GUID; remove the obsolete
  `compose.wallet.yaml` overlay. Existing Wallet installations retain their
  wallet bindings but must also update the deploy files and overlay list.
- No new identity or journal migrations from v0.3.3. Keep registration `Closed`
  until the outstanding real-wallet/non-mainnet acceptance is recorded. Earlier
  upgrade requirements still apply. Rollback requires the previous deploy files
  and private configuration as well as matching previous images.

## 0.3.3 - October 22, 2026

Release notes: [docs/releases/v0.3.3.md](docs/releases/v0.3.3.md).

### Added

- An opt-in Hyperliquid paper playground keeps virtual portfolios, accounts,
  capital and simulated executions separate from real accounts and results.
  Starting capital is chosen once (4,000 nominal USD by default). Its optional
  standalone worker checks closed minute candles hourly by default and counts
  full eligible allocations at touched planned prices with zero fees/slippage.
  Missing or ambiguous candles hold reservations and leave results unscored;
  v1 has no manual resolution or simulated-close endpoint. New migration
  `PaperTradingFoundation`; apply it explicitly before enabling Paper.
- Settings has a Times choice: Local (your browser's zone, the default) or
  UTC. Every page shows times in that zone and names it, with the other zone
  in each time's tooltip; Activity and Review still filter by UTC days and
  say so. Numbers use one en-US format (F-05, G-13).
- Recording a manual execution is quicker and clearer: each error sits on
  its own field, the time is typed in your zone with a Now button and sent
  as UTC, the side follows the role, and the Source stays required beside the
  time (F-01).
- Duplicate opens a planned Play's plan as a new Draft, with its account,
  instrument, direction, leverage, levels and notes, checked like any new plan
  before its first Save (F-04).
- Orders to confirm are listed once each with every level they match, and say
  "another play" only when another active Play is offered the same order
  (F-03).
- A Play's fills appear on its chart as buy and sell markers at their time
  and price, with a tooltip, never as a level line. Closed, unresolved and
  retrospective Plays open the chart on the trade's own dates instead of
  today (G-03, F-06).
- Review shows process and outcome as cases: how the period's closed,
  cancelled and unresolved Plays were answered (followed, deviated, not
  applicable, unanswered) beside how they turned out, with retrospective and
  unscored Plays in their own lanes and each mistake tag counted. Every count
  opens exactly its Plays; a share appears only once its own count reaches 10.
  The breakdown adds Origin and Direction, whose rates also wait for 10, the
  pre-flight counts open their Plays, and the review form suggests your
  earlier mistake tags (G-01). Cancelled Plays now appear with the exclusions,
  with their cancel reason, and count in the excluded total.
- Several manual executions can be corrected together with one reason: a
  closed 1-in/1-out ledger can become 2-in/2-out in one step. The corrections
  apply all or nothing, only the final ledger has to be valid, and the audit
  history groups them (D-15). New migration `ManualCorrectionBatch`; apply it
  explicitly.
- An open Play whose venue executions can never settle it (a shared close, a
  flip, a forced exit that was not retained) can be declared Unresolved, with
  a reason and a note. Vessel keeps a snapshot of its execution facts, gives
  it no result and never sets it on its own. It is reviewed like a closed
  Play, Review lists it among the excluded with its declaration, and sizing
  shows how many are not counted. It takes no new orders until returned to
  Open; if fills on its linked orders settle it later, it closes as usual
  (D-06). New migration `UnresolvedStatus`; apply it explicitly. Rolling it
  back is refused once an Unresolved Play exists.
- A review is complete only when you say so. Complete review works on a
  closed or cancelled Play with or without new text, saving changed review
  answers completes it too, and Review again reopens it; a cancellation that
  never filled can be marked "No review needed" in one step. Writing in the
  Review box no longer moves a Play to Reviewed, so a note written while it
  was open waits in Needs review after it closes. History names each step,
  and Review counts completed reviews. The journal gains an append-only Log
  for timestamped notes during the trade, each with an optional state (calm,
  rushed, FOMO, tired, after a loss); log entries never count as a review
  (D-14, G-04). New migration `ReviewCompletion`; apply it explicitly. It
  keeps every Play the Reviewed tab listed before as reviewed.
- Planning brings your own lessons back: the Thesis tab lists your recent next
  actions with their source Plays, and Copy into plan adds one as an if-then
  you complete. Plan it first shows a short checklist (priced stops, shares,
  thesis and invalidation, risk within your setting at the ladder level,
  liquidation beyond the stops). It never blocks, keeps the checklist with the
  plan and is counted in Review (G-02, G-05). New migration
  `PlanPreflight`; apply it explicitly.
- A Play whose plan was written after its first execution is marked "Plan
  written after first execution" in its header, above its review and in
  Review's lists. It is still scored and sized like any other (D-17). Review
  names each metric's own sample size: 20 scratches and one win reads
  "n = 1 decided · Small sample" rather than a confident 100% batting
  average. The R average is labelled "Estimated R expectancy (planned-stop
  model)" (F-08).
- A Play shows what happened beside its plan. Each entry shows its average
  fill against the planned price and its filled against planned quantity,
  from the plan in force at its first fill. The Review tab opens with the
  result on both bases, fees, estimated R over its initial risk (or why it is
  unknown, by Review's own rule) and time held. The journal and its expanded
  view gain Save play, and a retrospective Play's panel lists its trade facts
  (G-03, F-06).
- Activity names each linked Play by its title, as a link that opens it,
  instead of a UUID prefix. A closed, unassigned operation offers "Journal
  this trade". The retrospective preview leads with the trade in plain terms,
  keeps fill IDs and hashes in a collapsed disclosure, and starts with a
  default title such as `BTC Long · 12 Oct 2026` (F-05, F-06).
- Once an entry has filled, its stops can be moved to break-even or into
  profit with a reason; before any fill, a stop at the entry, `0 %`
  included, is refused. The Summary shows the signed result if every stop is
  hit ("+5 USDC locked in" or "−5 USDC at risk") from the average fill, and
  initial R stays frozen at the first fill. A drifted linked stop or target
  can be rebound to the order resting at the venue in one version-checked
  step (D-03, F-10).
- Each closed Play shows a Play-local result from its own fills beside the
  scored venue result, with basis labels and a "Sign differs by basis" flag
  in the Execution panel and Review; Review and sizing count sign differences
  and fee-only losses. R is labelled "Estimated R (planned-stop model)". The
  scored basis is unchanged (D-01, F-09, I-04, I-05).
- Review can include closed imported positions that belong to no Play. An
  "Include imported positions" switch is automatic by default: positions are
  included while the selection has fewer scored Plays than a threshold (5 by
  default, set in Settings → Review, stored in the browser). A Play weighs
  twice a position in batting average, average gain and loss, payoff and
  expectancy; net P&L, profit factor, drawdown, streaks and counts are not
  weighted. Positions have no plan, R or review and never become Plays.

### Fixed

- Plan numbers follow one grammar everywhere: the server refuses exponent,
  signed and trailing-dot text on write, naming the field, while unchanged
  stored text still saves; the browser never writes exponent text; a negative
  percentage stop is refused instead of saving as no stop (D-03).
- Sizing suggestions tell the truth about their inputs. A size is suggested
  only when every part of the position has a priced stop. Nothing offers
  Accept while the record is stale or failed. The budget is the account's
  normalized available balance with its source and time, and a known zero
  stays zero. The Summary's risk uses the account balance. Size and leverage
  are no longer suggested after an entry fills. Lighter liquidations are no
  longer counted as fee-bearing (D-04, D-07, D-11, D-12, D-13, D-24, D-25,
  F-16).
- The monitor records each Open Play's stop coverage (known, shared,
  unknown with a reason, unsupported, or stale) and never says "Monitored"
  unless every Play is covered. Chart stops say what the venue evidence shows
  ("resting as of … UTC", "not seen at the venue", "unknown"). RISEx, whose
  current order book Vessel cannot read, is labelled "current book not read"
  instead of being permanently degraded (D-08, D-09, D-18). New migration
  `MonitorCoverage`; apply it explicitly.
- A manual Refresh now records fill continuity like a scheduled check, so a
  run of Refresh-only use no longer leaves a permanent false history gap that
  switched off missing- and short-stop checks. Refresh can set a gap but never
  clears one (D-02).
- Open monitor incidents stay visible: a count on the Plays navigation entry,
  Plays rows and the Play header, a conditional row on Overview, and a monitor
  heading that never says "Monitored" beside an open record. Discrepancies
  read as plain facts (open, stop and uncovered quantity, last observed) with
  one next action; the recorded JSON moves behind a disclosure (D-08, F-02).
- Sizing orders closed Plays by when they actually closed, their latest linked
  exit fill, instead of when a check or Refresh noticed. Several results found
  by one Refresh no longer get a ladder level that depends on Play IDs; results
  that share an exit time are disclosed (D-05). Historical ladder levels can
  change on upgrade.
- A saved Play opens even when an evidence image cannot be read. Originals load
  one by one after the Play opens; an unavailable image offers Retry, a missing
  one says so, and saving never deletes or re-uploads an image that has not
  loaded (D-10).

### Upgrade

- Stop web, every API and every worker/replica (including notifications and
  optional paper workers), then back up both database schemas, evidence,
  credential keys and private configuration. Use matching v0.3.3 images and
  apply the explicit migration service before restarting. No new identity
  migration is included.
- Journal migrations, in order: `20261019132931_MonitorCoverage`,
  `20261020085301_PlanPreflight`, `20261020093407_ReviewCompletion`,
  `20261020102320_UnresolvedStatus`, `20261020112132_ManualCorrectionBatch`,
  `20261020155750_PaperTradingFoundation`. Existing records remain Real and
  previously Reviewed Plays keep their completion. Paper stays off by default.
- Historical sizing ladder levels may change because results now follow
  actual exit times and recovery requires consecutive wins. Roll back with
  the pre-upgrade backup and matching previous images; down migrations refuse
  retained Unresolved history or paper data.
- Earlier installations must also follow the existing upgrade requirements,
  including the v0.3.0 order-identity restriction. See the deployment guide.

## 0.3.2 - October 19, 2026

Release notes: [docs/releases/v0.3.2.md](docs/releases/v0.3.2.md).

### Fixed

- The Review account selector keeps its shared border, field background and
  typography instead of inheriting the page button reset.

### Changed

- GitHub Actions runs checks and publication only for release tags; branch
  pushes and pull requests use local checks without starting CI runners.

### Upgrade

- No new database migrations or configuration changes from v0.3.1. Use matching
  v0.3.2 API and web images; earlier upgrade requirements still apply.

## 0.3.1 - October 19, 2026

Release notes: [docs/releases/v0.3.1.md](docs/releases/v0.3.1.md).

### Added

- Activity operations show the venue-reported leverage observed while they were
  open or closed: from RISEx fills that report it and from retained refresh
  observations (new `LeverageObservations` migration), including a position
  that closed and reopened identically between refreshes. Unobserved leverage,
  and the latest value when its observations conflict, is shown as unknown,
  never inferred.
- Sizing suggestions start from closed Activity positions while no closed Play
  has a win or loss, labelled "From Activity"; R multiples stay unknown, and
  positions with known missing executions, an out-of-range return or an entry
  notional beyond exact decimal precision are left out.

### Fixed

- A Play's entry notional is now the exact sum of its entry fills' quantity ×
  price, summed before any conversion. A Play whose summed entry notional needs
  more than 28 decimal places is excluded from Review and sizing as beyond exact
  precision, instead of being rounded into a different return.

### Changed

- Faster first requests through ReadyToRun API/worker images, a bounded read-only
  API warm-up before readiness, and fewer cookie-authentication database reads.
- Activity aggregation is reused within a bounded in-process, owner-scoped
  cache keyed by a commit-ordered facts revision. Database writes invalidate
  cached facts; authentication and authorization are checked on every request.
- Play account selection uses the shared searchable account picker.
- GitHub workflows use Blacksmith runners in the `sloppitty/vessel` fork.

### Upgrade

- Stop web, API and every worker on all hosts and back up both database schemas,
  evidence and credential keys before upgrading. Use both v0.3.1 images and the
  explicit one-shot `migrate` service before restarting hosts.
- Journal migrations `20261018180202_LeverageObservations` and
  `20261019100000_ActivityFactsRevision` retain reported leverage and install
  Activity cache revision counters/invalidation triggers. No new identity
  migration is required. Recreate disposable databases that applied the old
  unshipped `20261018130000_ActivityFactsRevision`; never rename history rows.
- Upgrading from v0.2.0 or earlier retains the v0.3.0 order-identity restriction:
  databases containing imported orders, fills or Play order links cannot be
  upgraded in place. Rollback requires the pre-upgrade backup and old images.

### Known limits

- Unreported leverage stays unknown; retained refresh observations do not
  reconstruct earlier history. Activity sizing is a fallback, not a merged
  record of Activity and Play outcomes.
- API warm-up is bounded to 30 seconds by default (60 seconds maximum); a
  timeout or failure does not prevent the existing readiness checks from running.
- Wallet mode remains opt-in, with real-wallet acceptance pending and registration
  kept `Closed`. Funding remains separate from execution net.

## 0.3.0 - October 18, 2026

Release notes: [docs/releases/v0.3.0.md](docs/releases/v0.3.0.md).

### Added

- Opt-in Wallet sign-in for Ethereum externally owned accounts, with separate
  owner-scoped journals, invitations and revocable server sessions. Token mode
  remains the default. Wallet signatures are sign-in proofs, never transactions
  or venue permissions.
- Profile, linked-wallet and session management, action-bound wallet step-up,
  and offline operator commands for invitations, access and restore recovery.
- Multi-owner background monitoring and event subscriptions, database-wide
  venue read admission and per-user API limits. Suspended users cannot start
  new monitor or notification work.
- In-app Notification Hub: a Notifications page, unread badge, preferences,
  test notifications and timed popups claimed once across tabs. A separate
  `worker-notifications` service delivers notifications and catches up from
  retained events.
- Bounded 30-day settled funding imports for Hyperliquid, RISEx, Lighter and
  Lighter on Robinhood Chain, with exact signed payments, attribution coverage
  and attributable/unassigned Activity views.

### Changed

- Account pickers and allocation legends show account identity. Lighter import
  diagnostics distinguish excluded history from valid reported executions.
- The workspace loads after the connection screen; React has a separate vendor
  chunk. Backend reads, event capture and JSON parsing are bounded more tightly.
- Health reports monitor and notification deployments separately. Offline
  monitor checks are refused explicitly; expired unclaimed work is completed
  rather than left pending.
- Migration runs validate configuration before opening a database or applying
  either EF bundle. Wallet session streams close if identity revalidation
  stalls; frontend identity updates reject stale cross-tab responses.

### Changed (breaking)

- Order identity: Play order links now reference Vessel's internal order ID,
  and a venue order ID is unique per account and instrument rather than per
  account. Fills belong to an order by account, instrument and venue order ID,
  so a fill can never be attributed to a Play on another instrument. The same
  venue ID on two instruments becomes two orders, and an order reported on a
  different native market fails closed instead of being overwritten. The
  `execution.filled` dedup key uses the internal order ID. API and event
  payloads keep the venue `orderId`. See
  [docs/architecture/order-identity.md](docs/architecture/order-identity.md).
- **Database:** the `OrderIdentity` migration has no backfill and refuses to
  run when imported orders, fills or Play order links exist. Recreate the
  database before applying it.

### Upgrade

- Stop all API, web and worker instances on every host, including the new
  `worker-notifications`, and back up both database schemas, evidence and
  credential keys. This is not a rolling upgrade. Do not bypass the order
  migration guard or delete individual tables to force an upgrade.
- The identity bundle adds `20261017155708_InitialIdentity`. Journal migrations
  since v0.2.0 are `20261016174509_FundingPayments`,
  `20261017091636_OrderIdentity`, `20261017180000_NotificationHub`,
  `20261018100000_ServerEventSubscriptions`,
  `20261018110000_ServerMonitorState` and
  `20261018120000_ServerNotificationState`. Server heartbeat migrations replace
  owner heartbeat tables; old and new hosts must not run together.
- Use the explicit `migrate` service: configuration validation, identity bundle,
  journal bundle, owner bootstrap and messaging provisioning, in that order.
  Nothing migrates at application startup. Rollback requires the pre-upgrade
  backup and matching old images, not down migrations.
- Wallet mode needs an allowed HTTPS origin, an empty bearer token and explicit
  binding of the operator's public wallet address. Keep registration `Closed`
  until real-wallet acceptance is complete. After restore, reconcile identity
  records and run `identity reset-after-restore` as well as event-epoch rotation
  before starting hosts. See [the deployment guide](deploy/README.md).

### Known limits

- Real-wallet compatibility, including a non-mainnet-connected EOA, still awaits
  owner acceptance. Automated Chromium/Firefox checks use synthetic signatures.
  WalletConnect, smart-contract wallets, user deletion and public `Open` or
  `AllowList` registration are not supported.
- Funding remains separate from execution net while the execution-PnL funding
  basis is unknown. It does not change Review, sizing or Play attribution.
- Notifications are in-app only. External channels, browser system
  notifications and drawing/price alerts remain out of scope.
- Venue checks remain periodic and read-only. Per-user API rate limits are
  per process; they are not a global cap on every venue HTTP call.

## 0.2.0 - October 16, 2026

Release notes: [docs/releases/v0.2.0.md](docs/releases/v0.2.0.md).

### Added

- Background Play monitor: a separate `worker` service (same API image,
  `/app/worker`) checks accounts with active venue Plays or pending linked
  orders every 10 minutes by default, imports fills and orders, links what
  matches and moves Plays to Open or Closed without an open browser. Check
  in the account detail or the Play's Execution tab requests an extra run
  (202, with a server-enforced cooldown); account Refresh stays synchronous.
- Discrepancies: missing, cancelled, short or excess stop protection, orphaned
  stops, targets and entries after a Play ends, plan drift, venue positions
  that disagree with open Plays and unlinked fills. They are flagged and
  dismissable, never corrected; subjects that stay unobservable for 7 days
  become `unverifiable`.
- Events: every Play, execution, link, discrepancy and monitor change is
  recorded in PostgreSQL in the same transaction and published once to a
  RabbitMQ topic through a Wolverine outbox; subscriptions catch up from the
  database. The browser follows them through an authenticated SSE stream with
  an opaque `{epoch}.{sequence}` cursor and reloads stored state only.
- Linked exits and entries of closed or cancelled Plays stay watched until the
  venue shows they no longer rest, or end `unverifiable` after 7 days.

### Changed

- All database writes go through one unit of work; object-storage writes
  refuse to run inside a database transaction.
- `POST /api/plays/{id}/execution/check` no longer reads venues: it records the
  same request as `POST /api/accounts/{id}/monitor/run` and answers 202.
  Opening a Play or a browser timer never reads a venue.
- Adapters report omitted executions (unverified fees, unreported PnL,
  unrecognized contracts); a run with omissions is degraded and its fill-based
  discrepancy checks are unknown.

### Upgrade

- New services: `rabbitmq` (set `RABBITMQ_USER` and `RABBITMQ_PASSWORD` in
  `.env`; optional least-privilege `RABBITMQ_APP_USER`/`RABBITMQ_APP_PASSWORD`)
  and `worker`. AMQP stays unpublished; the management page binds to loopback.
- Migrations `20261016110000_VesselEvents`, `20261016110100_AccountMonitor`,
  `20261016110200_MessagingDeployments`, `20261016110300_PlayDiscrepancies` and
  `20261016110400_PlayDiscrepancyUnverifiable` apply after v0.1.3's
  `PlayDirection`. `migrate` runs them, then `provision-messaging` against a
  healthy `rabbitmq` (envelope storage, broker topology, subscriptions);
  nothing migrates or provisions at API or worker startup.
- Stop web, API and worker for upgrades and backups. Every database restore
  must run `rotate-event-epoch` before provisioning and starting hosts.
  See "From v0.1.3 to v0.2.0" in `deploy/README.md`.

### Known limits

- Checks are periodic (10 minutes by default), not real time; a price touch is
  never a fill.
- No notification channel exists yet; events are delivered to the browser
  stream and recorded for a later Notification Hub.
- Lighter Standard accounts exclude fee-bearing or unverified-fee fills, which
  leaves those checks unknown.

## 0.1.3 - October 16, 2026

Release notes: [docs/releases/v0.1.3.md](docs/releases/v0.1.3.md).

### Added

- Activity pages on the server with a 25 / 50 / 100 rows selector (default 25),
  server-side filters and executions loaded when an operation is expanded. The
  500-operation and 10,000-row response limits are gone.
- Plays list tabs Drafts, In progress, Needs review, Reviewed, Closed, Cancelled
  and All with counts, a title/instrument search and the same pager for ended
  and All views. Overview Plays adds a Drafts tab and shows the five most recent
  Plays per tab.
- Delayed loading skeletons that match the row layout.

### Changed

- The Plays list reads summary columns only; a new `Direction` column
  (migration `PlayDirection`, backfilled from the plan) avoids parsing every
  plan. Apply the migration before starting the new API.
- Overview Plays and recent operations request only the five rows they show,
  with counts from the server.

### Upgrade

- Migration `20261016104756_PlayDirection` adds the column and two list
  indexes. Stop web and API while it runs. Older API images cannot save Plays
  after it is applied; restore the backup to roll back.

### Known limits

- Activity still aggregates every retained fill on each request before paging.
- On a desktop Overview the Plays tabs wrap to two lines.

## 0.1.2 - October 15, 2026

Release notes: [docs/releases/v0.1.2.md](docs/releases/v0.1.2.md).

### Added

- Overview Allocation panel: donuts of each portfolio's share of the total and
  each account's share of its portfolio, following the Overview scope. A View all
  button sits beside the scope; the back arrow and a second click on the selected
  slice always return to All accounts.
- S3-compatible evidence storage. The deployment Compose example now starts a
  private RustFS by default; overlays keep a local folder
  (`compose.storage-local.yaml`) or use an external S3 service
  (`compose.storage-external.yaml`). Invalid S3 settings or outages never fall
  back to local files.
- Offline, dry-run-by-default `evidence-copy-to-s3` and `evidence-copy-to-local`
  API commands that copy and verify originals by size and SHA-256 without
  deleting them or changing metadata or configuration.
- Default Play titles (`BTC Long · 15 Oct 2026`) when saved without a name.
- Accounts grouping by venue or owner address.
- Release workflow: pushing an annotated `vX.Y.Z` tag on `main` runs the checks
  and release verification, publishes both Docker Hub images, moves the latest
  tags and creates the GitHub Release from `docs/releases/vX.Y.Z.md`.

### Changed

- Visual refresh: a readable type scale, a signature accent per theme, lit panels,
  a new mark, a depth-contour texture and ruled journal notes; layout unchanged.
  Graphite's accent moved from `#b9c9e4` to `#9ab5f2`.
- Play journal: one header row, an Expand journal dialog, more default height and
  a Review tab only once a Play is Open, Closed or Cancelled.
- Distinct asset, venue and account in Play lists, and one shared select style.
- Less helper text: pills, info tips, coverage badges shown only when incomplete
  and one "About these numbers" disclosure, keeping required notices.

### Fixed

- The deployment Compose PostgreSQL health check probes TCP, so a first start no
  longer lets migrations connect to the image's temporary init server.

### Upgrade

- No database migration. The one-shot migration service has nothing to apply.
- With no storage settings the API keeps using its original local evidence
  folder. Existing Compose installations that take the new `compose.yaml` must
  add `-f compose.storage-local.yaml` to every Compose command to keep their
  images, or copy them to S3 first with `evidence-copy-to-s3`. Do not point the
  new Compose default at an older API image.
- Linux amd64 image tags are `skorcius/vessel:api-0.1.2` and
  `skorcius/vessel:web-0.1.2`.

### Known limits

- Lighter and manual accounts store no owner address, so grouping by address
  lists them together in one group without an address.

## 0.1.1 - October 15, 2026

### Added

- Owner-recorded manual executions with partial exits, explicit unknown costs,
  correction history and idempotent writes.
- Preview and confirmation of eligible retrospective Plays from completed
  imported operations, without inventing a pre-trade plan or initial-risk R.
- Structured Play reviews, amendment history and pending/reviewed queues.
- Review exclusion details with the affected Play, order and fill reasons.
- Whole-position planned loss, gain, reward-to-risk and risk-share estimates
  with separate allocation, priced-quantity and exit coverage.
- Read-only Lighter · Robinhood accounts, with separate credential purposes,
  USDG collateral support and bounded history.
- Bundled venue logos, updated account controls and configurable venue hosts.
- Nominal supported-stablecoin fee and result handling across Activity, Review,
  manual executions, sizing and Overview, with explicit 1:1 valuation caveats.

### Fixed

- Execution completeness, exact residual quantities, partial-exit average cost
  and execution-time ordering in lifecycle, Review and sizing calculations.
- Imported order-link roles, retrospective eligibility and atomic account moves.
- Retained order-history coverage, route body limits and pending evidence edits.
- Extreme percentage-derived prices and tiny-price matching tolerances.
- Stale execution and discovery responses, cancellation, polling and evidence
  Blob URL cleanup.
- Unsaved Play exit protection, page error recovery and lazy-loaded pages.
- Typed chart-level precision, generated tick rounding, leverage confirmation,
  light-theme native controls and remaining hard-coded component colours.

### Upgrade

- Apply `20261013190344_DiaryCompletion` with the explicit one-shot migration
  service while web and API are stopped. Back up the database, evidence and
  credential key ring first. API startup never applies migrations.
- Linux amd64 image tags are `skorcius/vessel:api-0.1.1` and
  `skorcius/vessel:web-0.1.1`. Image publication remains an owner-operated step.
- Existing Lighter accounts and tokens remain separate from Lighter · Robinhood.
  Supported stablecoins are valued nominally at 1:1, not at an FX or depeg price.

## 0.1.0 - October 13, 2026

First manual release of the self-hosted, single-owner Vessel application.

- Overview with enabled-account balances, coverage and recent activity.
- Accounts and portfolios, custom portfolio icons, manual accounts, disabling,
  moving and explicit deletion with retained-data safeguards.
- Bounded read-only Hyperliquid, Lighter and RISEx integration. Lighter read-only
  tokens use encrypted server-side storage. No trading orders are submitted.
- Saved Plays, lifecycle status, plan revisions and imported order/fill linking.
- Venue candle charts, drawings, plan/range tools, EMAs, Volume and RSI.
- Journal evidence captures and uploads, notes and vector markup beside originals.
- Portfolio review of closed Plays from linked executions, with coverage limits.
- Sizing suggestions with explicit acceptance and reasoning, not automatic advice.
- Venue-neutral activity operations with expandable executions and filters.
- Settings, built-in dark/light themes and browser-saved custom palettes.
- Production auth hardening, health endpoints and explicitly trusted proxy settings.
- Separate API and web Docker images, explicit migration bundle and Compose example.
- Exact single-hop proxy trust, an optional Caddy TLS overlay with unpublished web,
  static security headers/CSP and backend-only API compression decisions.
- Isolated database/evidence/key-ring restore instructions and local HTTP/TLS,
  browser CSP and restore verification scripts.

Full-history backfills, background monitoring and notification delivery remain
outside this release. Activity operations are not retrospective Plays or inferred
trading intent.
