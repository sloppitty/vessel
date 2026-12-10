# Decision log

Owner decisions and agent guidance for Vessel, newest first. Entries D01 to D59 are the
paragraphs of the former top-level `AGENTS.md` (as of `e1b2ea40`), copied verbatim. Current
rules live in [`AGENTS.md`](../AGENTS.md) and the area files
([`backend/AGENTS.md`](../backend/AGENTS.md), [`frontend/AGENTS.md`](../frontend/AGENTS.md),
[`deploy/AGENTS.md`](../deploy/AGENTS.md)); the contract and state documents an entry names
remain the detailed authority for that feature.

"Superseded by" names the later entry, or the current fact, that replaced all or part of an
entry. An entry without that line still applies. Undated entries carried no date in the old
file; they are placed by their position and content.

Add a new decision at the top with the next number. Do not edit an old entry: add a
"Superseded by" line to it instead. The copy was checked once against the former `AGENTS.md`
by `scripts/check_decision_log.py`, removed in December 2026 (it is in git history at
`d3b60715`). Paths in older entries are as they were when written; documents since moved to
[`archive/`](archive/README.md) are listed there.

## D64 · 2026-12-10 · AllowList registration is supported

Bug #196: `Vessel:Identity:Registration=AllowList` was parsed and enforced (a wallet not on
`Vessel:Identity:AllowList` gets 403 `registration-closed`) but documented as unsupported until
per-user quotas exist, and `check-config` warned about it. The owner chose to support it as it
is: only the listed addresses can register, each with its own journal, so the operator decides
who can create users and the missing per-user quotas matter no more than they do for an
invitation. `check-config` no longer warns about it. Like `Closed` and `Invitation`, it keeps the
readiness gate (an active operator with a wallet). `Open` stays as D62 describes it.

## D63 · 2026-12-09 · December 2026 architecture plan authorized

The owner reviewed five architecture reviews (backend layering, data and scalability, venue
imports, frontend, operations) and authorized implementing their suggestions, with Opus agents
implementing and reviewing each pull request (in place of the Sol review for this plan) and at
most two agents at a time. Scope and order are in
[`architecture-2026-12-state.md`](architecture/architecture-2026-12-state.md): faster database
tests, an indexed notification run id, required constructor dependencies, `migrate` run only
on request (a plain `docker compose up` no longer migrates), docs and scripts cleanup,
worker-side incremental Activity rebuilds, summaries without full-history loads, incremental
venue refresh, a shared per-venue request budget, a fill dedupe key that excludes the derived
contract name, Paper venue chosen by capability, event-scoped frontend reloads, recorded API
fixtures, and moving ledger and event rules from Persistence into Application. Every hard rule
in `AGENTS.md` still applies. No release, image or deployment is part of this plan, and
migrations are applied only through tests.

## D62 · 2026-12-04 · Open registration on a trusted network, without quotas

A new installation stayed unready (`no-operator-wallet`) until the operator ran
`identity bind-wallet` on the host, and the owner asked for any wallet to be able to register
instead. The operator role grants no access to anyone's journal, so the owner sees no reason to
hold sign-in back for it. `Vessel:Identity:Registration=Open` is now supported, without the
per-user account and evidence quotas the multi-user contract (§13) required first, for an
installation reachable only from a trusted private network (a LAN or a tailnet). Under `Open`,
`/health/ready` no longer requires an active operator with a wallet. Every new wallet registers
as a `member` with its own journal; none takes over the configured owner or its journal, which a
wallet reaches only through `identity bind-wallet`. `check-config` warns whenever `Open` is set.
`Closed` and `Invitation` keep the readiness gate, and `AllowList` stays unsupported until the
quotas exist. Follow `deploy/README.md` ("Registration policies").

Superseded by: D64, in part: `AllowList` is supported.

## D61 · 2026-11-20 · No message broker: PostgreSQL LISTEN/NOTIFY

Issue #99. The owner chose the recommended option: remove RabbitMQ and Wolverine now, and add a
broker back the day a consumer outside the process needs one. Each appended event, and each
monitor request, stages a `pg_notify` in its own transaction; one dedicated listening connection
per worker wakes the existing dispatcher (or the scheduler), and the 30-second catch-up and the
scheduler tick remain the safety net. PostgreSQL stays the record; at-least-once delivery with
receipt dedup, the receipt as the business retry limit, lagging and gap rules, retention floors,
server-wide subscriptions with per-owner progress, per-deployment heartbeats, suspended-owner
handling, `rotate-event-epoch`, the SSE database-cursor reader and the monitor's Check, cooldown
and 503 rules are unchanged. `provision-messaging` stays, reduced to the insert-only subscription
registrations. There are no dead-letter queues: terminal and unknown outcomes are logged. The
upgrade leaves Wolverine's schemas and `messaging_deployments` in place so a rollback to 0.4.2 can
restore its backup; `deploy/README.md` ("Upgrade to 0.4.3") documents their later manual removal.
`LISTEN/NOTIFY` does not pass through a transaction-pooling proxy. Follow
[messaging and workers](architecture/messaging-and-workers.md).

## D60 · 2026-11-20 · Agent guidance restructured

Issue #102. The top-level `AGENTS.md` now states only current rules, with no dates: what Vessel
is, the hard rules, the layout, how to build and test, the definition of done and the
workflow. Area rules moved to `backend/AGENTS.md`, `frontend/AGENTS.md` and
`deploy/AGENTS.md`. Every paragraph of the former file moved here unchanged. The active
repository is `sloppitty/vessel` (see [publishing from the organization fork](development.md#publishing-from-the-organization-fork));
links to `jcarcaboso/vessel` in older documents point to the earlier repository.

## D59 · 2026-11-17 · Pre-push hook

November 17, 2026: a repository pre-push hook (`scripts/hooks/pre-push`,
issue #104) runs the quick checks the pushed files need and refuses a `v*` tag
that fails `scripts/release.py check --tag`. Install it once per clone with
`git config core.hooksPath scripts/hooks`; see `docs/development.md`. Missing
tools are skipped with a reason; `git push --no-verify` is the only bypass. It
does not replace the local checks before merging, and CI still runs only on
release tags.

## D58 · 2026-11-02 · Cascade instrument selector and market sources

November 2, 2026: the owner chose the Cascade instrument selector and asked for one generic selector for all venues, with Hyperliquid builder markets that can be turned on and off. Follow `docs/architecture/market-sources.md`. `InstrumentPicker` has no venue logic: Category and Source columns appear when the catalogue has more than one choice, categories are the normalized `MarketCategories` set, and Lighter stays uncategorized rather than guessed. `xyz:GOLD`-style native keys allow one colon. Only USDC-margined builder DEXes are in scope; balances stay the primary DEX's. A disabled source only filters the selector: the catalogue, imports, positions and the monitor never read the setting, so Plays on its markets stay and keep working. Builder metadata failing never stops primary reads, and coverage reports partial. Apply the `MarketSources` migration explicitly, never to the owner's database during tests.

## D57 · 2026-10-27 · Phone sign-in by device pairing

October 27, 2026: the owner asked to sign in on a phone with the same account and no wallet on the phone. Follow `docs/architecture/device-pairing-plan.md`: a signed-in desktop signs a `device.pair` step-up and shows a single-use, 5-minute QR (2 minutes until the owner lengthened every pairing deadline on October 28) (`{origin}/#pair=<secret>`, secret in the fragment, hash stored); the phone claims it, either with **Scan a code from your desktop** on the sign-in screen or with the system camera app, and shows a 6-digit code that the owner must type on the desktop to approve (owner decision); a second claim cancels the pairing. An optional "Enter a code instead" typed code (10 Crockford characters, valid only while its pairing is pending) covers failed scans. The phone gets its own new session with full access, tied to the step-up signer's wallet; its "keep me signed in" is checked by default. The `RememberIdleDays` default becomes 10 days for every sign-in (30 days absolute unchanged). Never put a private key, venue credential or existing session token in the QR. React Native and the installable web app are parked. The owner authorized implementation the same day; record verified progress in `docs/architecture/device-pairing-state.md`. A reverse proxy in front of Vessel must not replace its `Permissions-Policy: camera=(self)` header, or the in-app scanner cannot ask for the camera.

## D56 · 2026-10-27 · Unrealized P&L column in Activity

October 27, 2026: the owner replaced the Activity table's Play column with Unrealized P&L in both real and Paper modes. Follow the Unrealized P&L column section of `docs/architecture/activity-operations.md`. Open operations are marked server-side at the venue's current mark through the shared market-context cache. Venues without one (Lighter) use a matching snapshot that is not stale. Failures stay null, never zero. Marks are read per page outside the version hash, and never enter results. The Play link and Journal this trade now live in the expanded row.

## D55 · 2026-10-25 · Wallet-only sign-in

October 25, 2026: the owner removed Token (API token) sign-in; Vessel signs in with wallets only, verified by Sol (Codex) reviews before the pull request. This supersedes "Token remains the default" and the Wallet opt-in above. Every host, `check-config` and the identity commands refuse a set `Vessel:Auth:Token` or a `Vessel:Auth:Mode` other than `Wallet`; the session scheme, identity owner directory and session stream check are always registered (authorization only in the API); readiness waits for a bound operator wallet; `/api/auth/config` reports no mode. `compose.yaml` carries the identity settings (`VESSEL_IDENTITY_ORIGIN` required, registration `Closed` by default) and `compose.wallet.yaml` is gone; Token installations follow the README's token-to-wallet path, keeping the owner GUID. Local development binds a wallet with `pnpm dev:identity bind-wallet …` and runs dev workers as Development. API tests authenticate through a test-only header scheme beside the real session scheme; never reintroduce a bearer path in production code. §10 remains not signed off (the real-wallet/non-mainnet EOA check is owner-pending). No deployment, live migration or release is implied; see the October 25 section of `docs/architecture/multi-user-state.md`.

## D54 · 2026-10-24 · Header, breadcrumb and trading mode switch

October 24, 2026: the owner asked to drop per-item Paper chips and the Paper banner at the top of pages, add a header with a route-history breadcrumb and an info banner, and replace the Trading mode select. Follow the October 24 section of `docs/architecture/core-workspace-contract.md`. A sticky header on every page holds the breadcrumb, kept in shell memory only: top-level navigation resets it, drill-downs append the target page and location, revisits truncate and long trails collapse. Saved-Play crumbs go through PlaysPage's unsaved-work protection, and a restore the shell cleared or superseded never replaces the editor. The Paper disclosure appears once, in the header notice slot. Do not tag items as Paper again; keep sentences that explain simulated semantics. The owner chose the brand lockup (option 5 in `docs/design/trading-mode-switch/`, prototype `prototype/trading-mode-switch.html`): the subtitle under the wordmark names the mode ("Journal"/"Paper playground"; renamed from "Real journal" the same day) and switches it, asking in an in-app dialog when Play work is unsaved or in flight. Paper ambience uses `--paper-*` tokens derived from theme tokens, which must pass the built-in contrast checks. The mark's sink/rise after a switch is an owner-approved motion exception, absent on load and under reduced motion.

## D53 · 2026-10-21 · Phase 2: risk and coverage

October 21, 2026: the owner asked to deliver Phase 2 ("risk and coverage") of the same review, after Phase 1 merged into main. Follow `docs/architecture/phase2-risk-coverage-contract.md` and record verified progress in `phase2-risk-coverage-state.md`. The owner accepted: open risk at the plan's stops across Planned and Open real Plays, long and short never netted, a stop at or beyond entry adding zero, unknown Plays counted and never partly summed; every limit an owner setting with no default, stored on the server, flagged and never enforced; one owner reporting setting (IANA zone and week start, default UTC and Monday) for the week page and the soft daily and weekly loss limits in R, while 1.6e's display zone stays display-only and Activity and Review filters keep UTC; one active if-then rule acknowledged or excepted at Plan it and answered in the review; compatible orders placed up to 24 hours before a Play's creation offered only as owner-confirmed candidates, with order retention and the automatic matcher unchanged; decision 11 (opt-in per-account history retention with a coverage ledger, owner-started Hyperliquid backfill, an "open position, no resting stop, no Play" warning and protection checks first; Lighter liquidation, deleverage and settlement kept as unscored forced events with nullable money, ordinary fee-bearing trades still omitted but leaving durable omission markers, and gap-aware Activity); a slow funding schedule inside the monitor worker; owner-confirmed, quantity-conserving shared-exit and flip allocations whose venue result stays unallocated and unscored under decision 1; a separate journal search projection; `protection.beyond-liquidation` as critical; and condition-based confirmation of a persistent undersized stop (D-19). Exports are owner-scoped, exact, formula-neutralized, never contain secrets and are not a tax report. Venue-fact features are real-only; paper requests get 409. The external critical channel and dead-man check (decision 12) are deferred, so external channels stay out of scope. Every PR gets one adversarial Sol (Codex) review. The scored basis, decision 8, the ladder thresholds, pooled ladder, 20-decided window, exact-zero scratch rule, monitor severity and re-announcing are unchanged.

## D52 · 2026-10-20 · Imported positions in Review

October 20, 2026: the owner asked Review to include imported positions when there are no Plays. Follow the Imported positions section of `docs/architecture/portfolio-review.md`: closed unassigned Activity operations by the sizing fallback's eligibility rule, `positions=exclude|include|auto` with a `minPlays` threshold (default 5, a browser preference in Settings), auto on while the selection has fewer scored Plays, a switch with Automatic/Manual state, and a Play weighing 2 positions in batting, average gain/loss, payoff and expectancy only; dollar totals, drawdown, streaks and counts are never weighted. Positions never become Plays or links, and R, reviews and Play-local figures cover Plays only.

## D51 · 2026-10-20 · Paper playground

October 20, 2026: the owner authorized an opt-in, Hyperliquid-only paper
playground, with Sol implementation and independent verification. Follow
`docs/architecture/paper-trading-delivery-contract.md`, the refined
`paper-trading-plan.md` and current `paper-trading-state.md`; integration is not
signed off until that state records it. Paper-only portfolios/accounts have
creation-only immutable virtual capital (default 4,000), separate typed
simulated executions and no effect on real financial readers or actual facts.
Only this explicit simulation counts full eligible allocations at touched
planned prices, with zero fees/slippage; a touch is still never an actual fill.
Check closed minute candles hourly by default, independently configurable.
Keep shared-account decisions chronological across all active sibling Plays.
Ambiguities/gaps are held and unscored, not guessed; v1 has no resolution or
manual simulated-close endpoint and open/unresolved equity is unknown.
The standalone optional `paper` worker is broker-free; never add it to existing
monitor/notifications module sets or generate real events from paper lifecycle.
Reuse the existing shell/Play layout. No live migration, deployment or release
is authorized.

## D50 · 2026-10-20 · Phase 1: close the learning loop

October 20, 2026: the owner asked to deliver Phase 1 ("close the learning loop") of the same review, built on the open Phase 0 PRs. Follow `docs/architecture/phase1-learning-loop-contract.md` and record verified progress in `phase1-learning-loop-state.md`. The owner accepted: an explicit post-close Complete review, Review again and No review needed, with structured answers counting, append-only in-trade log entries never counting, and Plays already listed as Reviewed kept (decision 3); an owner-declared `Unresolved` status for stuck Open Plays with a reason, note and execution-facts snapshot, a null result and no inferred sign, independent of the monitor and never set from account flatness (decision 4); an atomic, reasoned, version-checked manual correction batch that validates only the final closed ledger (decision 5); and post-hoc plans answering "Followed" and counting in the process cells, marked only by the "plan written after first execution" badge (decision 9). Process views show cases and counts, no rate below its own n = 10, no ranking, labels or cost of a mistake, and nothing AI-written. Plan it is never blocked. Times follow one display time-zone setting (Local by default, or UTC) while server day boundaries stay UTC until Phase 2. Phase 0 merged into main the same day, so Phase 1 code stacks on this contract on main; never push to or rebase Phase 0 branches. Every PR gets one adversarial Sol (Codex) review. The scored basis, decision 8, the ladder thresholds, pooled ladder, 20-decided window and exact-zero scratch rule are unchanged.

Superseded by: the merge of Phase 0 recorded in this entry, in part: the rule against pushing to or rebasing Phase 0 branches no longer applies.

## D49 · 2026-10-20 · Phase 0 pull request answers

October 20, 2026: the owner answered the Phase 0 pull request questions. The Overview incident row stays unscoped, the sizing sign-difference line stays hidden at zero, and Lighter keeps one counted omission sentence ("Omitted executions: 1 liquidation."). Initial R follows the current first entry fill, so correcting a manual fill's time recalculates it. A stop set while planning goes below a long's entry (above a short's): a `0 %` (break-even) stop needs a fill on its entry, partial included, like a price stop at the entry, and a stop kept unchanged from the stored plan still saves. A stop that is not set is no stop, never break-even. See the 0.5b section of `phase0-trust-correctness-state.md`.

## D48 · 2026-10-19 · GitHub Actions only on release tags

October 19, 2026: the owner restricted GitHub Actions to release tags to conserve
runner minutes. This supersedes the earlier branch/PR foundation checks and
packaging rehearsal policy. `checks.yml` is reusable only; Release calls it once
for a release tag, alongside both storage verifications before publishing.
Branch pushes and PRs do not start CI. Manual Release reruns must select a
release tag; branch dispatches skip before allocating a runner. Run local checks
before merging. Existing branches must incorporate the updated workflow files
to stop their older branch-triggered runs.

## D47 · 2026-10-19 · Phase 0: trust and correctness

October 19, 2026: the owner asked to deliver Phase 0 ("trust and correctness") of the October 18 expert-trader review as small PRs. Follow `docs/architecture/phase0-trust-correctness-contract.md` and record verified progress in `phase0-trust-correctness-state.md`. The owner accepted: protective stops at or beyond a filled entry with a signed locked-in/at-risk payoff, initial R frozen at the first-fill revision and an atomic version-checked rebind of a linked level (decision 2); the draft budget from normalized `availableBalanceUsd` with its source, a known zero kept as zero, and no rule never to raise leverage to fit a budget (decision 6); every import, Refresh included, recording fill continuity, with Refresh able to set but never clear a history gap (decision 10); consecutive recovery wins, exit-time ordering with ties disclosed rather than ordered (decision 7); and RISEx labelled "current book not read" instead of building `/v1/orders/open`. The scored result basis, sizing thresholds, pooled ladder, 20-decided window and exact-zero scratch rule are unchanged (decisions 1 and 8 remain open).

## D46 · 2026-10-18 · Position leverage and sizing from Activity

October 18, 2026: the owner asked Activity to recover and show the leverage of open and closed positions, and to start the sizing statistics from closed positions when nothing else exists. Follow the October 18 sections of `docs/architecture/activity-operations.md` and `sizing-suggestions.md`. Only venue-reported leverage counts: RISEx fills (`ImportedFill.Leverage`) and refresh observations retained in `account_leverage_observations` (migration `LeverageObservations`, recorded when a position appears or changes or its market receives newly imported executions, backfilled from current positions); Hyperliquid fills/orders and Lighter trades report none usable. Operations expose latest/min/max for observations on their account/native partition and direction within their lifetime; observations are never grouping evidence (one uniquely observed native market reaches ID-less legacy partitions; ID-less observations beside several known native markets stay unplaced); conflicting values at the latest time leave the latest null with the range kept; unknown stays null and is shown as unknown, never inferred from margin, notional, plan or venue maximum. The sizing record falls back to closed, complete Activity operations (exact net rule, unlevered return, null R, same window and ladder; operations with known missing executions by the shared `OrderKey`/`MissingExecutions` rule or an out-of-range return or an entry notional (unrounded quantity × price) beyond exact decimal precision are left out) only while no closed Play/manual outcome is decided, never mixes sources, states `record.source` and labels it "From Activity"; operations never become Plays or links. Apply the migration explicitly, never to the owner's database during tests.

## D45 · 2026-10-17 · Notification Hub

October 17, 2026: the owner asked to prepare the Notification Hub with in-app notifications. `docs/architecture/notification-hub-plan.md` is the plan; the owner accepted its recommendations provisionally, to revisit after seeing it running, and authorized implementation the same day with Sol (Codex) for design discussion and verification, as stacked PRs N1–N4; record verified progress in `notification-hub-state.md`. It covers one `notifications` subscription (filter `#`) in its own worker deployment, per-owner rules, run grouping, relevance checks and withdrawal, channel-neutral content, an in-app channel written in the hub's transaction and a commit-ordered notification feed with the unread count on the existing event stream. The owner added a Notifications page (sidebar entry above Settings with a red unread-count badge from theme tokens, a bell in the narrow-screen header) and timed popups that close by themselves, critical longest, without marking anything read; a notification pops up once across tabs and reloads. Multi-user integration follows the delivery contract §16: server-wide registration with per-owner progress/receipts, owner-scoped notifications/API/preferences/claims/retention, suspended-owner live events acknowledged without notifications, and identity-directory scopes for every Wallet worker module. Notification health is per deployment via `NotificationWorkerState`/`server_notification_heartbeats`, never owner liveness or monitor health. Test events are capped at 6/minute/user/API-process in addition to the owner cooldown; the browser uses session transport and the server owner-scoped popup claim. Keep the notification worker, module-aware health and release/e2e checks in both auth modes. External channels, browser system notifications and price alerts remain out of scope.

Superseded by: D55, in part: Wallet is the only sign-in, so "both auth modes" no longer applies.

## D44 · 2026-10-17 · Internal and external order identities

October 17, 2026: the owner asked for internal and external order identities as a breaking change (nothing deployed, no backfill). Follow `docs/architecture/order-identity.md`: Play order links reference the internal `ImportedOrderId`; a venue order is unique by owner, account, canonical contract and `ExternalOrderId`; fills belong to an order only through the shared `OrderKey`/`LinkedFills` rule (never the external ID alone); a known order reported on another native market fails closed; the `execution.filled` dedup key uses the internal order ID; API and event payloads keep the venue `orderId`. The `OrderIdentity` migration refuses databases that hold orders, fills or links, so recreate development databases.

## D43 · 2026-10-17 · Backend improvement pass behaviour changes

October 17, 2026: during the backend improvement pass (`docs/architecture/backend-review.md`) the owner approved three behaviour changes. A Check returns 503 when the worker heartbeat is stale and records nothing, and unclaimed pending check work older than `Lease + HeartbeatTimeout` returns to idle at admission (still due), so it never blocks Refresh. Credential verification runs outside database transactions and locks; a short locked recheck saves or returns 409 if the account or its stored credential changed (the absent-created-deleted ABA case is an accepted limitation). The event SSE stream ends after `Vessel:Events:StreamMaxLifetime` (30 minutes by default) and the browser resumes from its cursor.

## D42 · 2026-10-17 to 2026-10-18 · Multi-user wallet sign-in

October 17–18, 2026: multi-user EOA wallet sign-in is implemented in the verified A1/B1/A2/B2/C1/D1 stack, with P4 deployment checks/runbooks; follow `docs/architecture/multi-user-delivery-contract.md`, `multi-user-review-log.md` and `multi-user-state.md`, not the original draft as implementation authority. D1–D12 are adopted working defaults, owner-overridable, not recorded owner answers. Token remains the default; Wallet is explicit opt-in with a separate Identity module/schema, HTTPS `__Host-` session cookies, invitation registration, linked wallets/step-up, offline operator commands and per-user journals/preferences. User ID equals the existing owner GUID (credential encryption binds it); operator role grants no journal bypass. Background work uses assigned owner scopes and the identity directory; subscriptions register server-wide with per-owner progress, venue deadlines/capacity are shared in PostgreSQL and heartbeats are per deployment. Stop all API/worker hosts and replicas, including `worker-notifications`, and back up both schemas before identity → journal (`20261018100000_ServerEventSubscriptions`, `20261018110000_ServerMonitorState`, then `20261018120000_ServerNotificationState`) → owner bootstrap → provisioning; the first two replace unshipped October 17 IDs (recreate those development databases), and the last drops/replaces `notification_heartbeats` with empty `server_notification_heartbeats`. No rolling upgrade; rollback restores the pre-upgrade backup. Restore requires identity reset and trusted-record reconciliation plus event epoch rotation before any host starts. §10 is not signed off: Firefox 146.0.1 Wallet writes PASS through the official Playwright 1.58.2 container (exact command/evidence in `multi-user-state.md`), but the real-wallet/non-mainnet EOA check is owner-pending; Wallet is a documented opt-in but not activated. Keep registration `Closed` until both pass and are recorded in `multi-user-state.md`; unavailable browser checks are never passes. No WalletConnect, smart-contract wallets, user deletion, deployment, live migration or publication is implied. Original analysis/screens remain in `multi-user-wallet-auth.md` and `prototype/wallet-sign-in.html`.

Superseded by: D55, in part: Token sign-in was removed; Wallet is the only sign-in, not an opt-in.

## D41 · 2026-10-16 · Account identity capsules and account picker

October 16, 2026: the owner chose identity capsules for Allocation legends and a searchable account picker for account filters (`docs/design/account-identity/`). Follow the account identity section of `docs/architecture/core-workspace-contract.md`: accounts show venue logo, a venue tag tinted by the bundled logo's `accent`, and a short-source chip coloured by a hash of the address, so the same wallet keeps one colour. `AccountPicker` replaces the native select for the Activity and Review account filters and the Overview scope. October 18: the Play editor's Account field uses `AccountSelect`, the same picker restricted to choosing one account; other selects stay `NativeSelect`. Brand accents only tint marks through theme tokens and never replace text contrast.

## D40 · 2026-10-16 · Venue funding

October 16, 2026: the owner requested funding retrieval per venue, storage,
display and operation aggregation. Follow `docs/architecture/venue-funding.md`
and the four venue funding research notes. Funding is a signed actual settlement,
not a rate estimate; refresh covers a bounded 30-day window under account locking.
Retain native identities, exact amounts and RISEx native nanoseconds. Activity
shows attributable and unassigned payments; ambiguous timestamp buckets stay
unassigned. Preserve the existing execution net and expose a separate combined
total only with verified coverage and a proven execution-P&L funding basis.
All current venue execution-field bases remain Unknown; never force a double-counted
total. Review, sizing and Play attribution are unchanged. Apply the new migration
explicitly, never to the owner's database during tests.

## D39 · 2026-10-16 · Initial account refresh on creation

October 16, 2026: account creation now queues one initial bounded refresh in the browser, superseding the original no-automatic-refresh rule above. Follow the initial account refresh section of `docs/architecture/account-management-contract.md`: capability-driven, sequential and shell-owned, after any optional credential save attempt; failures keep the account. Disconnect, unmount or API replacement discards the session queue. No durable jobs, retries, broader history coverage or deployment is implied.

## D38 · 2026-10-16 · Activity and Plays list paging

October 16, 2026: the owner asked that Activity and Plays stay usable as history grows. Follow `docs/architecture/list-paging.md`: Activity filters and numbered pages run on the server after full aggregation (25 default, 25/50/100), executions load on expand, and a version token flags changed data. Plays tabs are Drafts, In progress, Needs review, Reviewed, Closed, Cancelled and All with server counts and title/instrument search; Drafts and In progress are unpaged (≤200), the rest use the same pager. The unscoped Plays page still lists Plays on disabled accounts; explicit scopes (Overview) keep enabled accounts only. The list reads a `Direction` column and never the plan, drawings or review text. Skeletons are delayed, geometry-matched and motionless under reduced motion.

## D37 · 2026-10-15 · Monitor delivery design: topics and subscriptions

October 15, 2026, before the monitor stack (#43–#47) merged: the owner replaced its delivery design and accepted the review corrections; follow the October 15 entries in `docs/architecture/play-monitor-plan.md`. Delivery uses Azure Service Bus–style topics and subscriptions on RabbitMQ through Wolverine: publishers append the event and outbox envelope in the unit of work and publish once to the `vessel.events` topic (routing key = event type), knowing nothing about subscribers. Each subscription is a module-declared quorum queue `vessel.events.sub.<name>` with immutable filter bindings, a transport delivery limit and its own `.dlq`, provisioned only by the explicit, insert-only provision step, with its registration, low-water mark and receipts in PostgreSQL. Listeners run inline (no durable inbox; the outbox stays) and one dispatcher settles live and catch-up deliveries through the receipt, which is the business retry limit; DLQs are diagnostic only. Recovery is the subscriber's own catch-up from the database, never a producer republish. Retention never extends past `Vessel:Events:RetentionDays`: only pending receipts hold the floor, and a subscription that falls behind becomes lagging with a visible gap (deregister removed subscriptions so their pending receipts stop holding it). Commands use module-owned queues such as `vessel.commands.monitor`; PostgreSQL stays the record. The browser stream stays a database-cursor reader with a stream epoch; the restore procedure must run `rotate-event-epoch` before any host starts. At that point no production subscription existed (tests used a verification subscription); the October 17 Notification Hub is the first, with per-provider `vessel.notify.<provider>` queues. Wolverine/RabbitMQ code lives in one `Vessel.Messaging` adapter; feature modules register their own topology and hosted services, and the worker runs `Vessel:Worker:Modules` (default `["monitor"]`). `PlayEvent` types and tables become neutral `VesselEvent`/`events…` names with unchanged type strings. The stack's migrations change in place; recreate any development database that applied them. October 16: the stack was restacked into one linear chain and its isolated packaged checks rerun against this design (see `play-monitor-state.md`); the owner installation has not been deployed or migrated and no image was published. Discrepancies follow one lifecycle with revisioned announcements and an `unverifiable` outcome after `Vessel:Monitor:UnobservableLifetime`; browser cursors are opaque `{epoch}.{sequence}` strings owned by `frontend/src/api/event-cursor.ts`. The durable developer/operator reference (module, subscription and deployment how-tos, configuration and runbook) is `docs/architecture/messaging-and-workers.md`, with a diagram overview in `docs/architecture/play-monitor-overview.html`.

Superseded by: D61, in part: topics, quorum queues, dead-letter queues, envelope storage and the broker are gone; events and commands wake workers through PostgreSQL notifications. Subscriptions, receipts, catch-up, retention and the provision step's insert-only registrations stay.

## D36 · 2026-10-15 · Visual refresh

October 15, 2026: the owner asked for a more modern design with more "soul" without changing functionality, then reviewed it on a LAN preview with synthetic data and requested follow-ups, verified by two Sol (Codex) reviews before the PR. Follow `docs/design/visual-refresh/README.md`: design tokens in `styles.css` derive from theme tokens (type scale with nothing below 11px, `--brand*` from `--ring`, `--line`, elevations, contour texture); Graphite's accent is `#9ab5f2`; themes still change only colours and radius and the approved section positions stay. Helper text is reduced: use pills, `InfoTip` on the thing it concerns, `CoverageBadge` only when coverage is incomplete, or one "About these numbers" disclosure with API notices verbatim; keep required notices (plaintext-HTTP token warning, never a private key, manual-ledger limits, sizing reasoning and "not advice", nominal USD, incomplete coverage, destructive consequences, validation). A trigger's accessible name starts with its visible text. Every select uses `NativeSelect`, except account selectors (below). The journal has an Expand dialog over shared live state and shows Review only once a Play is Open, Closed or Cancelled; blank titles save as `<asset> <Direction> · <D Mon YYYY>`; Play lists show asset chip, venue logo and account separately; Accounts can group by venue or address (Lighter accounts have no stored owner address yet). See the October 15 sections of the plays workspace, core workspace and account management contracts.

Superseded by: D50 and D53, in part: "two Sol (Codex) reviews" became one adversarial Sol (Codex) review per pull request.

## D35 · 2026-10-15 · Overview Allocation panel

October 15, 2026: the owner made the Overview Allocation panel permanent, between the metric tiles and Summary, with minimal helper text, verified by two Sol (Codex) reviews before merging. It draws portfolio shares of the total and account shares within each portfolio from enabled accounts' `balanceUsd` with exact decimal sums; missing, zero and negative balances are listed, not drawn; more than six slices fold into Other; colours come from `--series-*` theme tokens and follow the entity, not its size. See the Overview allocation section of `docs/architecture/core-workspace-contract.md`.

Superseded by: D50 and D53, in part: "two Sol (Codex) reviews" became one adversarial Sol (Codex) review per pull request.

## D34 · Undated (placed with 2026-10-15) · Evidence export from S3 to a local folder

The reverse `evidence-copy-to-local --destination /absolute/root [--apply]`
command exports verified database-referenced originals from the configured S3
to a trusted private local folder, preserving the same keys. It is dry-run by
default, refuses conflicts/symlinks and never deletes S3 originals or changes
metadata/configuration. Use the local export with `evidence-copy-to-s3` pointed
at another provider for a staged switch; keep all writers stopped through both
copies and cutover. Exported images are not a complete database/bucket backup.

## D33 · 2026-10-15 · S3-compatible evidence storage

October 15, 2026: evidence storage supports S3-compatible services, with private RustFS explicitly selected in the deployment Compose example. The owner subsequently clarified backward compatibility: with no storage settings the API stays `Local` at its original root; only `Provider=S3` opts in, and invalid S3 settings/outages never fall back. Follow `docs/architecture/evidence-storage.md` and `deploy/README.md`. Local/external storage overlays omit embedded RustFS. Preserve generated keys, conditional no-overwrite writes, private API-proxied reads and server-only credentials. Existing files are never moved automatically: the explicit `evidence-copy-to-s3 --source /absolute/root [--apply]` offline API command reads metadata in a read-only transaction, dry-runs by default and copies/download-verifies size/SHA-256 without deleting originals, changing metadata or switching providers. Stop writers, back up and retain the local overlay until cutover is verified. No schema migration is needed. Credential key-ring files remain separate secret mounts, not S3 objects. RustFS backups must include its entire stopped data volume; use the S3 API for cross-provider migration. The isolated check is `scripts/verify-evidence-storage.py`; release checks explicitly use S3 and support `--storage local`. Do not apply the S3 Compose file to an older API image without the adapter.

## D32 · 2026-10-15 · Release notes and tag-driven CI/CD publishing (v0.1.2)

October 15, 2026, for v0.1.2: the owner asked for release notes and automated CI/CD publishing, superseding the manual-only rule above. `.github/workflows/release.yml` runs on an annotated `vX.Y.Z` tag that is on `main`: `scripts/release.py check` (all packaged versions agree, a dated changelog section and `docs/releases/vX.Y.Z.md` exist), the foundation checks, `verify-release.py` for S3 and local storage, then `scripts/release.py publish` (both versioned images, latest only after both are verified, never overwriting a version from another revision) and a GitHub Release from the notes file. Docker Hub credentials are the `DOCKERHUB_TOKEN` secret (optional `DOCKERHUB_USERNAME` variable, default `skorcius`) on the `docker-hub` environment, which only `v*` tags may use; never ask for, print or store the token. Pull requests touching packaging rehearse publication against a local registry. Release work is now: release PR (version bump, changelog, notes), merge, then tag `main` and push the tag; the agent's manual Docker pushes are only a fallback the owner asks for.

Superseded by: D48, in part: CI runs only on release tags, so pull requests no longer rehearse publication.

## D31 · 2026-10-15 · Manual releases with the vessel-release skill

October 15, 2026: releases remain manual to the Docker Hub repository `skorcius/vessel`. Use the repository-local `vessel-release` skill at `.agents/skills/vessel-release/SKILL.md` for version bumps, checks, annotated Git tags and API/web publication. The owner clarified that a request to create or deliver a release includes the agent running the manual Docker pushes for both versioned images, then both moving latest tags, and verifying them remotely. Manual means no CI publishing automation, not handing publication back to the owner. Only explicit prepare-only, local-only or no-push instructions leave images unpublished. Do not add automated publishing or create a GitHub Release unless requested. A release does not authorize deployment or changes to the owner's database.

Superseded by: D32: releases are published by CI from an annotated tag.

## D30 · 2026-10-14 · Background Play monitor

October 14, 2026: the owner shaped the background Play monitor (lifecycle step 4) and its event contract for later notifications, then authorized implementation with Sol implementers, independent Sol verification, final isolated end-to-end checks and stacked PRs; follow `docs/architecture/play-monitor-plan.md` and record verified progress in `play-monitor-state.md`. Owner decisions: periodic checks (configurable, 10 minutes to start, not real time) in a separate worker shipped in the API image with its own entrypoint like `migrate`; events written in PostgreSQL in the same transaction as the change and relayed to RabbitMQ through Wolverine (W0: conditional go; see `docs/architecture/wolverine-fit-research.md`); venue positions compared with open Plays; late events delivered and marked; configurable protection grace (10 minutes) and event retention (90 days, with Play history, imported facts and dedup records separate and pending work protected); browser checks only on demand through a Check button blocked while running and for a server-enforced cooldown (60 seconds from completion, failures included); the RabbitMQ management page on loopback. Linked exits and entries of closed or cancelled Plays stay checked until fresh venue evidence shows they no longer rest; dismissing a warning does not stop checks, and account-disable and credential guards still apply. A bounded Application-owned `IUnitOfWork` owns saves and the one commit; nested stores never commit or dispatch, and object-storage I/O refuses inside any unit or transaction. PostgreSQL is the record and RabbitMQ is transport; events come from Vessel state changes, never re-read rows; discrepancies are flagged, never corrected; Domain and Application never reference Wolverine or RabbitMQ. Notifications and drawing alerts remain out of scope.

Superseded by: D37, in part: the owner replaced the delivery design before the stack merged. D45, in part: in-app notifications are in scope through the Notification Hub; external channels, browser system notifications and price alerts remain out of scope.

Superseded by: D61, in part: RabbitMQ and Wolverine were removed; PostgreSQL is the record and the transport (`LISTEN/NOTIFY`), and there is no management page.

## D29 · 2026-10-14 · Repository-only tracking

October 14, 2026: the owner no longer uses Plane or Outline for Vessel. Track work in the repository only (plans and state documents under `docs/`, pull requests); do not use the manage-project skill or update Plane/Outline. The Plane and Outline references above are historical.

## D28 · 2026-10-13 · Overview scope and Summary

October 13, 2026: Overview now has an All/portfolio/Unassigned/account scope and a Summary grouped by portfolio or account, with 7/30/90-day or all-retained realized results. Follow the Overview summary section in `docs/architecture/core-workspace-contract.md` and `core-workspace-state.md`: reuse workspace balance/availability and Activity operations, preserve exact strings and ratio shares, expose missing-account/operation coverage, exclude disabled and foreign accounts, and scope the metric tiles, recent operations and saved Plays together. Selection stays in shell memory and missing scopes fall back to All. Summary responses are no-store and bounded; no migration or inferred retrospective Play is involved.

## D27 · 2026-10-13 · Bulk portfolio membership

October 13, 2026: portfolio membership adds atomic owner-scoped bulk move/unlink and create-with-accounts (1–200 distinct IDs), using existing management/account locks and revisions without a migration. Both endpoints accept optional complete per-account `expected` settings revisions, checked against locked current rows before mutation; any mismatch returns 409 with no partial membership change or portfolio creation. New/Manage portfolio checklists and Accounts bulk selection send displayed/selected revisions, retain them for pending edits across reloads, and reload/review on conflict without replaying stale selections. Unconditional API moves remain valid only for deliberate final-assignment semantics, not these UI flows. Tiles offer Add accounts; New account and Lighter import can create a portfolio inline. Keep confirmed portfolios on later account/import failure and reuse them on retry. Manage membership saves separate add/remove calls and requires a current read after partial failure. Follow the account-management contract/state; preserve null Unassigned, disabled records, history and common shell reloads.

## D26 · 2026-10-13 · P1 diary must-haves

October 13, 2026: the owner authorized all P1 diary must-haves from the product
review, delegated Sol implementation, two independent adversarial Sol reviews,
a pull request and synthetic browser captures. Follow
`docs/architecture/diary-completion-contract.md` for manual execution provenance,
correction history, retrospective eligibility and atomic linking, structured
review, exclusion drill-down and whole-position estimates. Preserve the six
execution/evidence integrity fixes. This work does not authorize P2/P3,
deployment or migration of the owner's database.

Superseded by: D50 and D53, in part: "two independent adversarial Sol reviews" became one adversarial Sol (Codex) review per pull request.

## D25 · 2026-10-13 · First release packaging (v0.1.0)

October 13, 2026: first manual release packaging targets v0.1.0 on Linux amd64. API and web images share `skorcius/vessel` with `api-0.1.0`/`web-0.1.0` and moving `api-latest`/`web-latest` tags. Follow `deploy/README.md` and its Compose example for explicit one-shot migrations, private PostgreSQL/evidence volumes, HTTPS and optional mode-600 credential-key mounts. The API never migrates at startup. The default Compose API trusts only the pinned web IP with one hop; nginx overwrites forwarded claims. The opt-in Caddy TLS overlay unpublishes web and trusts only Caddy's pinned IP. Explicit API trust replaces loopback defaults. Host-local gateway trust is a weaker documented opt-in that permits local-process spoofing. Static CSP/headers, restricted API compression and isolated backup/restore checks are in `scripts/verify-release.py`. Never bake secrets into images or expose plain HTTP to the internet. Publication remains the owner's manual step.

Superseded by: D32, in part: publication is the tag-driven Release workflow; a manual push is only a fallback the owner asks for.

## D24 · 2026-10-12 · Workspace fixes: Refresh all and account filters

October 12, 2026: workspace fixes add sequential capability-driven Refresh all with progress and one failure summary, plus account name/source, portfolio, venue and status filters. Refresh scheduling and HTTP requests stop on disconnect, unmount or API replacement; cancelled work never notifies or reloads. Account detail separates global refresh busy state from its own spinner, and account filters stay in shell memory across detail/page navigation. Unassigned remains null membership with its own filter, never a portfolio tile. Tiles and Overview headline exact enabled-account balances with coverage, including unassigned in Overview; availability uses wallet funds for wallet-capable venues, otherwise the venue-reported available margin (Lighter `available_balance`, RISEx `free_collateral`, snapshot column `AvailableMarginUsd`, migration `AvailableMargin`) or else reported withdrawal, one figure per account, never inferred from equity minus margin or manual value. Common reloads update grouping, counts and Plays capital context; owner financial data remains uncached. Overview New play preserves unsaved work and Add reuses the account/portfolio dialogs. EMA defaults are 9 purple, 50 red, 100 yellow and 200 green; only untouched legacy stored period/color slots migrate once, with a persisted preference schema marker; later deliberate customizations survive reload. See the core/account contracts and chart plan.

## D23 · 2026-10-12 · Activity position operations

October 12, 2026: Activity now reports venue-neutral position operations from all retained enabled-account fills, with expandable executions and account/portfolio/instrument/direction/status/date filters; Overview shows five recent operations and account detail shows its own. Follow `docs/architecture/activity-operations.md`: signed-position round trips partitioned by account/native contract, safe legacy snapshot identity matching, unknown peak quantity when timestamp orders disagree, exact flip quantity splits with full fee/P&L attributed to the closing part, USDC-only gross-fee subtraction matching sizing, explicit incomplete-history and snapshot-disagreement coverage, bounded responses and unchanged original fill facts. Operations are not retrospective Plays or inferred intent; disabled and foreign accounts remain hidden, and colours use theme tokens. Snapshot comparisons are indexed and only returned constituent rows become DTOs. Activity filters stay in shell memory across navigation, validate disappearing options and advance rolling periods on accepted reloads.

## D22 · 2026-10-11 · Chart performance (PR A and PR B)

October 11, 2026: the owner asked for faster chart loading and smoother chart work and authorized PR A (session-only browser candle cache, server tail/historical candle TTLs, catalogue single-flight, restricted compression) and PR B (frame-batched drags, incremental chart rendering) with Sol agents; follow `docs/architecture/performance-plan.md`. Never cache authorization; candles are never stored in the browser across reloads. A TimescaleDB candle archive for longer history and later backtesting is the owner's direction but needs its own plan.

## D21 · 2026-10-10 · Portfolio icons

October 10, 2026: the owner asked for custom portfolio icons, verified by two Sol (Codex) reviews before merging. Portfolios carry an icon key from a fixed, server-validated set (default `folder`); see the Portfolio icons section of `docs/architecture/account-management-contract.md`. Keep the backend `PortfolioIcons` list and the frontend `portfolio-icons.ts` in step; never accept uploaded images or markup as icons.

Superseded by: D50 and D53, in part: "two Sol (Codex) reviews" became one adversarial Sol (Codex) review per pull request.

## D20 · 2026-10-09 · Settings page and theme customizer

October 9, 2026: the owner asked for a Settings page with a theme customizer and built-in dark and light themes. Follow `docs/architecture/appearance-settings.md`: themes change colours and radius only, never layout; the theme builder rolls random readable palettes that the owner can save by name in the browser; component CSS must read theme tokens rather than hard-coded colours; built-in themes must keep passing the contrast test.

## D19 · 2026-10-09 · Portfolio review

October 9, 2026: the owner approved the portfolio-review proposal and requested implementation with two Sol verifications. Review now follows Plays in the shell and reads authenticated `/api/review`; see `docs/architecture/portfolio-review.md`. It scores saved closed Plays from linked imported executions, with rolling periods, pooled portfolios/accounts/assets, exact decimal strings and explicit coverage. Unassigned fills are not retrospective Plays; that grouping workflow is still absent. Use actual exit times, reject known missing order executions and incomplete fees, do not infer retrospective initial risk, and do not promise funding-free RISEx P&L. The sizing arithmetic/window remains unchanged. The standalone mock proposal is not a production fallback. Production captures use an isolated synthetic database.

Superseded by: D50 and D53, in part: "two Sol verifications" became one adversarial Sol (Codex) review per pull request. Retrospective Plays from unassigned fills arrived with D26, and imported positions in Review with D52.

## D18 · 2026-10-07 · Lighter account integration and token entry

October 7, 2026: the owner authorized Lighter account integration and a pull request, with secure token entry and main/subaccount selection. Follow `docs/architecture/lighter-delivery-contract.md` and `venue-credentials.md`. Discovery is read-only; each selected account index becomes a separate Vessel account with a string `SourceId`. Token entry uses verified read-only `ro:` tokens, encrypted per owner/account/purpose with a server-only AES-GCM key ring. Never put keys in Vite, request URLs, logs or browser storage. Non-loopback token entry requires HTTPS outside explicit development. October 12: the owner allowed HTTP token entry in the Vite development build with the API in Development; show a plaintext-transport warning and retain the HTTPS guard in production, staging and other API environments. Importing an account does not refresh history automatically. Lighter candles are manual-refresh only; market context and streaming are not advertised. History excludes fee-bearing/unverified-fee fills and fills missing reported PnL with an explicit notice. Canonical Hyperliquid `k…` aliases now use `1000…` keys; preserve native venue IDs and use the native trade-link placeholder. Apply migrations explicitly, never to the owner's live database as part of tests.

Superseded by: D39, in part: account creation queues one initial bounded refresh. D53, in part: fee-bearing Lighter fills leave durable omission markers, and liquidations, deleverages and settlements are kept as forced events.

## D17 · 2026-10-05 · Strategy discovery prototypes

October 5, 2026: strategy discovery produced disposable prototypes (`prototype/strategies-*.html`, `strategies-capture.mjs`, `strategies-shape-*`; record in `docs/design/strategy-alternatives.md`). The owner settled that definition and behaviour are separate concepts, strategies are generic (no concrete assets) and pictures drawn on charts explain the idea. `docs/architecture/strategies-plan.md` is a draft development plan that reuses the existing Play, chart, markup and evidence code; it is for owner refinement and does not authorize implementation. The prototypes call Hyperliquid's public API directly from the browser; production must not.

## D16 · 2026-10-05 · Lighter plan, RISEx and venue generalization slices

October 5, 2026: the owner asked to plan the Lighter integration. Follow `docs/architecture/lighter-integration.md`: one Vessel account per Lighter account index, a canonical instrument (asset × multiplier, e.g. `kPEPE`/`1000PEPE` → `1000PEPE`) that each venue module maps to and from, and Standard-account Lighter fills recorded fee-free with a guard against hidden fees. Lighter orders need a read-only `ro:` token, stored encrypted per `docs/architecture/venue-credentials.md` (AES-GCM, master key outside the database, write-only API; trading-capable tokens are never accepted). Work proceeds in phases: L0 generalizes the Hyperliquid code without behaviour change, L1 adds Lighter public reads, L2 adds the token and order linking. Implementation awaits authorization. RISEx was investigated the same day (`docs/architecture/risex-integration.md`): all its account, order and fill reads are public and keyed by an EVM address, so it needs no credential and no vault; it reuses L0, adds a net-of-fee `PnlBasis`, a tick-size price rule, native-interval checks and retired-market handling, and has no candle WebSocket channel. The owner then chose to include all RISEx categories with a category tag, manual chart refresh first, and to build RISEx before Lighter, generalizing in slices as needed (S1 registry/descriptor, S2 normalized facts, S3 canonical instruments, S4 RISEx module); stream relay, generic source identity and the `k…` migration wait for Lighter. The owner authorized starting this implementation. Slice S1 (venue registry, descriptors and capability-driven frontend) is implemented: see `docs/architecture/venue-registry.md`; use cases and the browser must check capabilities, never venue names. Slice S2 normalizes execution facts (`docs/architecture/execution-facts.md`): adapters translate sides to buy/sell and add position effect, fee basis and PnL basis; matching, lifecycle and sizing never read a venue's encoding, and net-of-fee PnL is never reduced by its fee twice. Slice S3 (`docs/architecture/venue-instruments.md`) adds instrument ticks, categories and venue contract IDs, tick-aware matching and chart rounding, and descriptor-driven candle intervals and notices. Slice S4 adds the read-only RISEx module (see the implementation state in `docs/architecture/risex-integration.md`); shared strict JSON and bounded HTTP helpers live in `Venues/Common`, and each venue's HTTP clients are registered under their own names. October 7: shared code is venue-neutral (catalogue scope `venue-perpetuals`, instruments may state `MaintenanceMarginFraction`, suggestions round to the tick); what stays Hyperliquid-shaped until Lighter is listed in `docs/architecture/venue-instruments.md`. October 8: the chart has indicators (four configurable EMAs on the price pane, default EMA 9 purple, 50 red, 100 yellow and 200 green; Volume and RSI in their own panes with on-chart bars to minimize, maximize and hide); see the indicators section of the chart plan.

Superseded by: D18, in part: Lighter implementation was authorized and delivered, with generic source identity (string `SourceId`) and the `k…` → `1000…` migration. Lighter streaming and the generic stream-relay refactor are still deferred (`docs/architecture/lighter-delivery-contract.md`).

## D15 · 2026-10-05 · Sizing suggestions

October 5, 2026: the owner asked for Minervini-style sizing suggestions. Follow `docs/architecture/sizing-suggestions.md`: the backend derives the track record from linked fills of closed Plays (all enabled accounts), the exposure ladder (3 losses → 50%, 2 more → 25%, back up after 2 wins with a positive result) and limits; the frontend suggests size (1.25% default of the account balance), maximum stop, minimum target and leverage in one yellow Suggestions block between capital context and the workspace, each with Accept and its reasoning; fields only carry a dashed yellow marker. Nothing is applied automatically; these are estimates, not advice.

## D14 · 2026-10-03 · Play lifecycle, saved Plays and order linking

October 3, 2026, after PR #4 merged: the owner agreed the Play lifecycle in `docs/architecture/play-lifecycle.md`: status (Draft, Planned, Paused, Open, Closed, Cancelled), derived execution progress and a separate review are independent tracks. Plan changes after planning are revisions with reasons. Order/fill linking is automatic when unambiguous and asks only otherwise. Saved Plays (step 1) and order/fill linking (step 2) are implemented: orders link by price and side within the fifth-significant-figure step, ambiguous ones wait for the owner, and linked fills drive Planned→Open→Closed. The browser polls while a play is open until the step 4 monitor exists. The owner asked to skip Plane and Outline updates for this work and build directly in the repository. After PR #6 merged, entries gained several stops, percentage levels became returns at the play's leverage, the chart gained plan tools and range tools, leverage follows the venue maximum, a leverage change asks how % levels follow it, and the editor shows margin, position size and quantity; see the October 3 sections of the plays workspace contract and chart plan.

Superseded by: D30 and D37, in part: the monitor worker replaced browser polling. D29: Plane and Outline are no longer used at all.

## D13 · Undated (placed after 2026-10-01) · Stablecoin balance scope

Stablecoin balance scope is in `docs/architecture/stablecoin-wallet.md`. Perps-first still applies to instruments/executions; spot/unified wallet reads are allowed for supported stablecoins only. Keep wallet total/held/available distinct from primary perps equity, withdrawal and collateral, and never double-count ledgers. Validate token identities against metadata and preserve exact values/nominal caveats. Do not implicitly add EVM, lending or non-stable valuation.

## D12 · 2026-10-01 · Chart first pass, drawings, live updates and captures

October 1, 2026, after PR #2 merged: the owner chose Lightweight Charts with Vessel-built tools and authorized the chart first pass. Follow `docs/architecture/chart-plan.md`. Candles are bounded, owner-scoped Hyperliquid trade candles with manual refresh; manual instruments keep the placeholder; dragged SL/TP levels switch to price units (October 5 owner correction). October 2: drawing tools are implemented as time/price-anchored drawings kept per instrument in the in-memory draft. Live updates stream through a backend SSE relay over one shared Hyperliquid WebSocket (observations only, never fills). October 2, after PR #3 merged: chart captures and uploaded images with notes live in the draft (browser memory) until Plays can be saved; the server stores evidence only for saved Plays through a configurable `IEvidenceObjectStore` (local filesystem now, S3-compatible later), configured under `Vessel:Evidence` in the API appsettings. Images can be marked up with vector shapes (pen, marker, arrow, box, text) kept beside the untouched original; marked is the default view. See the captures section of the chart plan.

## D11 · Undated (placed after 2026-10-01) · Account and portfolio management

Account/portfolio management is specified in `docs/architecture/account-management-contract.md` and verified in `account-management-state.md`. Unassigned accounts use null portfolio and exist only in All accounts, not a seeded default tile. Disable preserves imports but hides their activity/positions and blocks sync. Portfolio deletion unlinks without data loss; account deletion removes retained facts only after explicit confirmation and is blocked by linked Plays. Preserve owner scope and account/sync locking. The owner requested a first-part PR before starting Play implementation.

Superseded by: D10, in part: the requested first-part pull request merged.

## D10 · 2026-10-01 · Plays page as an in-memory draft workspace

October 1, 2026, after PR #1 merged: the owner authorized the Plays page, components and approved layout with delegated Sol work. Follow `docs/architecture/plays-workspace-contract.md`. Plays is an editable in-memory draft workspace, not persisted Play CRUD. Preserve the approved section positions and bounded/expanded entry editor. Chart rendering and research are deferred to the last step; no sample candles, financial calculation claims, automatic budget derivation or fill assignment. The owner subsequently requested a read-only Hyperliquid primary-perpetual catalogue, explicit manual fallback, green/up Long and red/down Short, whole-number leverage and closer prototype fidelity; these refinements are in the same contract. Shell navigation retains drafts; reload and disconnect discard them.

Superseded by: D14 and D12, in part: Plays are saved rather than kept only in memory, and the chart was delivered. No fill assignment: D14 links orders and fills automatically when unambiguous and asks the owner otherwise, and D26 adds atomic retrospective linking. No budget derivation or financial calculation claims: D14 shows margin, position size and quantity, D15 suggests sizing without applying it, and D47 derives the draft budget from the normalized available balance with its source. Disconnect became sign-out (D55).

## D09 · 2026-10-01 · Application shell and core account work

October 1, 2026: the owner authorized the main application shell without mounting the Play page, plus core account/portfolio and read-only Hyperliquid work. Follow `docs/architecture/core-workspace-contract.md` and `core-workspace-state.md`. Overview uses real core API data; Plays was initially disabled pending separate authorization. First refresh covers bounded primary-perpetual state and recent fills, not full history or a background job. Keep unknown values null, exact strings intact, currency/coverage limits visible and fills unassigned. The mounted local database and ignored `.env` are development-only; never expose their values through Vite, logs or chat.

Superseded by: D10, in part: Plays was enabled. Refresh is also no longer only an owner action: see D39 (initial refresh on creation), the monitor worker (D30, with the funding schedule of D53) and the paper worker (D51).

## D08 · 2026-09-30 · Stack direction and scaffolding authorization

The owner's React/Vite/TypeScript and ASP.NET Core 10/PostgreSQL direction is specified in `docs/architecture/proposal.md`, supported by `docs/architecture/runtime-persistence-research.md`. `docs/architecture/mvp-alignment.md` records confirmed self-hosted single-user/token scope, Hyperliquid-first integration, manual venues, retrospective reviews and notification direction. On September 30, 2026 the owner authorized scaffolding with Sol agents, confirmed perpetuals-first for all venues and allowed multiple simultaneous active plays on the same account/instrument. Follow `docs/architecture/scaffold-contract.md` for the bounded foundation step and shared API contract. Frontend and backend workers have disjoint write scopes. Later jobs/broker, chart renderer, monitoring/matching and media implementations still need specification. Do not treat a price touch as a fill, invent a thesis for imported history, enforce a unique active play per account/instrument, or reverse dependencies by putting business-facing contracts in concrete infrastructure.

Superseded by: later entries, in part: the single-user/token scope became multi-user sign-in (D42) with wallets only (D55). The steps it left unspecified were specified by D12 (chart), D14 (lifecycle and matching), D30 and D37 (monitor, jobs and broker) and D33 (media storage).

## D07 · 2026-09-30 · Graphite default and the final baseline

September 30, 2026: the owner approved Graphite as the default and configurable themes as a future product capability. The final baseline enlarges the journal, bounds the scrolling entry sidebar and adds an expanded entry editor. Read `docs/design/approved-baseline.md` before revisiting those decisions. Backend and frontend direction now follows the MVP alignment record, not the disposable prototype. The browser smoke checks are in `prototype/tests/browser-smoke.mjs`.

Superseded by: D20, in part: configurable themes are implemented in Settings.

## D06 · Undated · Package manager: pnpm

Use pnpm for all JavaScript/TypeScript package operations, never npm or yarn. The exact pnpm version is pinned in root `package.json`; the workspace uses one root `pnpm-lock.yaml`. Use Corepack if pnpm is not installed. .NET packages continue to use the .NET CLI and NuGet lockfiles.

## D05 · Undated · Separate from the Trading Diary project

The existing Trading Diary project points to a different GitLab repository. Do not carry its architecture, requirements, or task states into Vessel.

## D04 · Undated · Repository and project tracking links

- Repository: https://github.com/jcarcaboso/vessel
- Plane origin: https://kanban.testing.alpetxino.com
- Plane workspace: working-projects
- Plane project ID: `5eb5e953-f5ab-45c4-8b44-57c19512520d`
- Plane identifier: `VESSEL`
- Plane project: https://kanban.testing.alpetxino.com/working-projects/projects/5eb5e953-f5ab-45c4-8b44-57c19512520d/issues
- Outline origin: https://outline.testing.alpetxino.com
- Outline collection ID: `e8abc489-516e-44ac-8bf7-73c0d6a3f5be`
- Outline document ID: `0301d392-9dde-417c-93f9-72cf72f35325`
- Outline document: https://outline.testing.alpetxino.com/doc/vessel-edURkJD0Hp

Superseded by: D60: the active repository is `sloppitty/vessel`. D29: Plane and Outline are no longer used.

## D03 · Undated · Side-by-side layout locked; dark skins

The owner has now locked the side-by-side desktop layout. Preserve the positions of the chart, position editor, journal, capital context and summary while exploring visual design. The responsive stack is shared by all variants. Ten dark skins live in `prototype/themes.mjs` and `prototype/themes.css`, with a comparison page at `/designs.html`. Do not create separate app implementations or move sections merely to differentiate themes. Check both palette contrast and rendered controls after changing styles.

## D02 · Undated · Foundation phase and the disposable prototype

The current phase is core application development following foundation scaffolding, architecture alignment and visual discovery. The owner initially approved a static image, then requested a browser prototype served on the LAN. The disposable implementation lives in `prototype/`; see `docs/prototype.md` for scope and operation. Do not treat sample interactions as production features. Play is provisional terminology.

Superseded by: D25 and the releases after it, in part. The phase it describes is over: Vessel ships tagged releases (see `CHANGELOG.md`). The prototype rules still apply.

## D01 · Undated · Read the brief and glossary first

Read `docs/project-brief.md` and `CONTEXT.md` before changing product terminology or scope.
