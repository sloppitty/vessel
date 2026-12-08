# Play lifecycle

October 3, 2026. After PR #4 merged, the owner asked to save Plays, link the instrument on its venue and settle the Play lifecycle. The owner agreed to the model below and asked to build it directly in the repository, without Plane or Outline updates for now.

## Three independent tracks

October 13 diary completion adds explicit manual executions and retrospective
origin. Read [the bounded diary contract](diary-completion-contract.md).
Manual execution records on manual accounts can move a Planned Play through
Open to Closed. Corrections retain their before/after history and cannot reopen
a terminal Play. Retrospective Plays are created Closed after the owner
confirms eligible imported facts; they do not manufacture a Planned transition.
Structured review and all later review amendments preserve frozen plans.

Execution/link/plan mutations now serialize through account, execution advisory
and Play locks. Fresh plan/fill checks happen under those locks. This protects
terminal links and filled or linked plan references from stale concurrent
changes. The existing sync operation still holds its account transaction while
reading the venue; the new diary paths do not make venue HTTP requests.

A Play's lifecycle is split into three tracks rather than one combined status:

| Track | Driven by | Values |
|---|---|---|
| Status | The owner, and later linked venue facts | Draft, Planned, Paused, Open, Closed, Cancelled |
| Execution progress | Linked venue orders and fills, derived | e.g. "2 of 3 entries filled · 65% of planned quantity in · 30% out" |
| Review | The owner | none, reviewed, amended; every revision kept |

Partial entries and partial exits are progress within Open, not extra statuses. An entry can fill and reach its first target while another entry is still resting, so status values such as "partially in" would multiply. Waiting for a review is not a stage of the trade either. Reviews are their own record, available for Closed and Cancelled Plays ("why didn't I take it?").

## Status

```
Draft ──► Planned ◄──► Paused
  │          │            │
  ├──────────┴────────────┴──► Cancelled (reason)
  │          ▼
  │        Open ──► Closed
  │          ▲ │       ▲
  │          │ ▼       │ (its fills settle it)
  │        Unresolved ─┘ (declared by the owner)
  └──► deleted (Drafts only)
```

- **Draft**: the idea. Freely editable, saved on the server, not yet committed. Only Drafts can be deleted; deleting one removes its evidence.
- **Planned**: committed to the plan, orders expected on the venue. Planning records plan revision 1. The account and instrument are fixed from here on.
- **Paused**: orders withdrawn while the idea stays valid. Only reachable before any fill. Resuming returns to Planned. A fill that arrives while paused still wins: the Play becomes Open and is flagged for review.
- **Open**: at least one linked entry fill.
- **Closed**: compatible linked exit quantity equals linked entry quantity, execution chronology is valid, no fixed-size filled order has known missing executions, and no linked entry order is still resting. Over-exits and contradictory fills prevent closure. A flat venue position is not enough, because concurrent Plays can share one account and instrument.
- **Cancelled**: never filled. Keeps a reason (invalidated, missed, changed mind, expired, mistake, other) and an optional note. Missed and abandoned ideas are review material.
- **Unresolved** (October 20, 2026): an Open Play the owner declares its venue executions can never settle. It has no result. See below.

Closed and Cancelled are final. A follow-up idea is a new Play rather than a reopened one. Imported history without a plan will enter as Open or Closed, marked retrospective, with no invented thesis.

## Plan revisions

Stops, targets and entries that have not been taken can always change, because conditions change. Each change after planning is a new **plan revision** with the reason the owner gives, so analysis can compare the original plan with what was done ("the stop moved twice").

- Draft edits are free and create no revision.
- Planning saves revision 1, reason "Planned".
- In Planned, Paused and Open, a plan change requires a reason and creates the next revision. Title, drawings and the review note do not create revisions.
- Revisions are append-only snapshots of the plan: direction, sizing, leverage, budget override, entries with stops and targets, thesis, invalidation, strategy and evidence notes.
- Once entry fills are linked, direction stays fixed. Only entries without fills can change their entry price or share. Stops and targets can still change with a revision reason. Since October 19, 2026, a filled entry's stops may sit at or beyond it (see [Managed stops](#managed-stops)).

### Pre-flight at Plan it (October 20, 2026)

Phase 1.5 of the [learning-loop contract](phase1-learning-loop-contract.md).
- **The checks.** Planning a Draft may carry the pre-flight the owner saw.
  Each check is passed, skipped or unknown:
  - a priced stop for every priced entry;
  - entry, stop and target shares each total 100%;
  - thesis and invalidation are written;
  - risk is within the sizing setting at the current ladder level;
  - the estimated liquidation lies beyond every stop.
- **Storage.** The server accepts only those codes and outcomes, each at
  most once. It stores them in a fixed order on plan revision 1, in the
  nullable `Preflight` column added by the explicit `PlanPreflight`
  migration. History shows them.
- **Never blocking.** The checklist never blocks planning. Plan it always
  shows it first, with **Plan it anyway** and **Back to the plan**, also when
  every check is met.
- **Limits.** Resuming a Paused Play is not planning a Draft, so a pre-flight
  sent then is refused with 400. Older plans have none, and nothing is
  backfilled.

## Review completion and the in-trade log (October 20, 2026)

Phase 1.2 of the [learning-loop contract](phase1-learning-loop-contract.md),
decision 3. It covers D-14 and G-04.
- **Completion is explicit.** A Play's review is complete only after one of
  these:
  - **Complete review** on a Closed or Cancelled Play
    (`POST /api/plays/{id}/review/complete`). It works with unchanged or
    empty text.
  - **A save that changes structured answers** on such a Play.
  - **No review needed** (`/review/not-needed`) on a Cancelled Play. The
    server checks the Play has no linked or manual fill.
- **What never completes it.** Writing or editing review text never
  completes it, at any status. `reviewedAtUtc` keeps meaning "review last
  edited".
- **Review again.** `/review/reopen` clears the completion. Text, answers and
  history stay.
- **History.** Each action takes `expectedVersion` (409 when stale). Each is
  kept in review history as `completed`, `reopened` or `not-needed` beside
  `edited`.
- **Lists.** Needs review and Reviewed read the completion, and so does
  Review's completed-review count. Summaries carry `reviewCompletion`
  (`completed`, `not-needed`, `legacy`) and `reviewCompletedAtUtc`.
- **Legacy.** The explicit `ReviewCompletion` migration records a `legacy`
  completion for exactly the Plays the old Reviewed view listed: ended, with
  review text, answers or a review time. It uses their review time, else their
  end time. Nothing else is reclassified, and no text moves.
  - An Open Play with a note in its Review box needs review once it closes.
- **In-trade log.** `GET` and `POST /api/plays/{id}/notes` hold append-only,
  timestamped entries on any saved Play, retrospective ones included.
  - An entry is up to 2,000 characters, with an optional state: calm,
    rushed, FOMO, tired or after a loss.
  - Entries cannot be edited or deleted.
  - An entry is idempotent by its request ID. It does not take the Play's
    version, because it changes nothing the Play holds.
  - An entry never counts as a review and never feeds Review.
  - The journal shows them in a Log tab after Evidence.

## Unresolved (October 20, 2026)

Phase 1.3a of the [learning-loop contract](phase1-learning-loop-contract.md),
decision 4. It covers D-06.
- **Declared by the owner only.** `POST /api/plays/{id}/unresolved` takes
  `expectedVersion`, a reason (`shared-close`, `flip`,
  `forced-exit-not-retained` or `other`) and a note.
  - The Play must be Open and have imported executions on its linked orders.
  - The monitor never sets it, and account flatness never does.
  - The browser offers **Declare unresolved** only on an Open venue Play
    whose linked orders hold fills.
- **Evidence.** The status change keeps a snapshot of the Play's execution
  facts at that moment:
  - entered and exited quantity, and entered minus exited, which is negative
    when exits exceed entries;
  - its linked orders (up to 200 listed, all counted), each with its role,
    level, status and filled quantity;
  - the integrity problems that kept it from settling.
- **No result.** Its result stays null and no sign is inferred. The receipt's
  estimated R says why.
- **An ended Play.** It is reviewed like a Closed Play. It keeps its plan,
  and the account and lists treat it as ended:
  - Needs review or Reviewed by its completion, and All;
  - the Closed tab stays Closed only;
  - counts carry `unresolved`.
- **Review and sizing.** Review leaves it out with the reason "unresolved",
  counts it in coverage and lists it in the exclusion drill-down with its
  reason, note and facts. The sizing record says "N unresolved not counted"
  beside the ladder; the ladder, the window and the Activity fallback rule do
  not change.
- **Matching and settlement.**
  - It takes no new links or suggestions; linking another order needs a
    return to Open first.
  - Fills on its existing linked orders are still reconciled under the
    account lock. If they settle it, it closes from venue facts by the Open
    rule, with the same `play.closed` event. The declaration stays in
    history.
- **Monitor.** It leaves the open-Play position comparison, so a position
  still at the venue shows as unexplained, never as this Play's. Its linked
  orders are watched by the Closed and Cancelled rule, from the declaration.
  A later declaration starts a new window.
- **Return to Open.** `POST /api/plays/{id}/return-to-open` takes
  `expectedVersion` and a reason.
- **Leaving a final state** (1.2). Returning to Open, or venue facts closing
  it, clears a completed review. A `cleared` review revision records it beside
  the status change. Text and answers stay. While Open again, stored answers
  save unchanged but cannot change.
- **Events.** The declaration and the return are `play.status-changed`, with
  the unresolved reason as `reason`. A return keeps the reason of the
  declaration it undoes on its own status change, bound under the Play lock,
  and History shows it there. Each status change keeps the Play version it
  produced (`PlayVersion`), and the current declaration is the one with the
  highest, so a tied or stepped-back clock never picks an earlier one. No
  notification rule is added.
- **Migration.** The explicit `UnresolvedStatus` migration adds the nullable
  `UnresolvedReason`, `Evidence` and `PlayVersion` columns to
  `play_status_changes`; older changes keep a null version. It changed in
  place on October 20, before shipping: recreate a development database that
  applied the earlier version. Rolling
  it back is refused while any Play or history row names Unresolved; restore
  the pre-upgrade backup instead.

## Shared-exit allocation (October 23, 2026)

Phase 2, item 11 of the [risk and coverage contract](phase2-risk-coverage-contract.md)
(G-18, C2). The owner accepted it. It is the remedy for Plays declared
Unresolved with the reasons `shared-close` and `flip`.
- **What it is.** The owner splits one imported fill between Plays:
  - a **shared exit** gives every line the `exit` role, on Plays of the
    direction the fill closes (a sell closes longs). The fill's effect is
    `close` or `unknown`;
  - a **flip** has exactly one `exit` line, on a Play the fill closes, and
    one `entry` line, on a Play of the other direction, naming one of its
    plan entries. The fill's effect is `flip`. The exit line must equal the
    exit Play's open quantity exactly: what its other counted fills entered
    minus what they exited;
  - **entries alone** (Sol round 1) are only for a later execution of an
    order a flip split (below): `entry` lines on Plays of the direction the
    fill opens, on an opening fill (`open` or `unknown`). Any other fill is
    refused with 409.
- **The record.** One allocation per fill (`fill_allocations`, unique by
  owner and fill): owner, account, fill, reason (`shared-close`, `flip` or
  `other`), note, revision, created and updated times, and the fee
  remainder. Its lines (`fill_allocation_lines`) each hold a Play, a role,
  the entry for an entry line, an exact quantity, an exact fee share, and
  whether that line took the remainder. Every change appends a snapshot to
  `fill_allocation_revisions`, so earlier revisions stay.
- **Conservation.** Line quantities are positive plain decimals, one line per
  Play, at most 20. They sum exactly to the fill's quantity, compared as
  28-place integers; off by any amount is refused with 400. `flip` needs the
  flip shape or entries alone, `shared-close` the shared-exit shape; `other`
  fits any.
- **Fees.** Each line's share is the fee × its quantity ÷ the fill's quantity,
  truncated toward zero to the fee's precision: the decimals the venue
  reported, and at least 6 (the USDC unit). The remainder, the fee minus
  the shares, goes to the line with the largest quantity; a tie goes to the
  lowest Play ID as lowercase text. The record and the panel say which line
  took it and how much. A fee without a known basis is unknown on every
  line, never split.
- **The request.** `POST /api/plays/{id}/execution/allocations` with
  `requestId`, `fillId` (the internal fill ID), `expectedRevision` (0 when
  there is none), `reason`, `note`, `plays` (each `playId` and
  `expectedVersion`) and `lines` (`playId`, `role`, `entryId`, `quantity`).
  Empty `lines` removes the allocation, as a revision with no lines; a
  later allocation continues its numbering.
  - **Real-only.** A `?tradingMode=paper` request is refused with 409 before
    any read, and a paper Play with 409 in the service.
  - **Atomic.** One unit of work under the account lock, which every Play
    write takes first, with the account's active Plays locked. A retry with
    the same `requestId` returns the current execution view without writing
    again; the same ID with another payload is 409.
  - **Versions.** Every Play on the current or the new lines is listed once
    with its `expectedVersion`. A stale version or revision is 409 and
    nothing is written. The route's Play must be on the lines or hold the
    fill's order link. Plays whose line changes get a new version.
  - **Plays.** The owner's real venue Plays, planned origin, on the fill's
    account and contract. Exit lines need Open or Unresolved, an entry line
    Planned, Paused or Open.
  - **The final ledger,** as the manual correction batch checks it. A Closed
    Play on the current lines keeps an identical line (role, entry, quantity
    and fee share), so it stays closed. Removing an allocation with a line
    on a Closed Play is refused. No Open or Unresolved Play may be left
    without a counted entry.
  - The answer is the route Play's execution view.
- **Order links.** An allocation never creates, changes or removes an order
  link, and an order still belongs to at most one Play. The fill's order
  must be retained. When it is linked, its Play must be on the lines with a
  matching role: an entry link takes an entry line, a stop, target or exit
  link an exit line. It may be unlinked: a flip order cannot be linked,
  since its fills contradict both roles. **The read rule:** an allocated
  fill counts for a Play only through its own line, whatever the links say;
  fills without an allocation count through links as before. The matcher,
  suggestions and the link endpoint are unchanged.
- **Split orders** (Sol round 1). An order whose allocated fill opened a Play
  (an entry line) is split, and its other fills count for no Play, not even
  through a link, until the owner allocates them:
  - every Play with a line on it shows "Not reconciled" ("Order … has an
    execution that is not allocated yet"), which keeps it from settling;
  - the Play it opened offers each such execution under **Allocate** as
    entries alone; the link rule above does not apply to a split order;
  - while the order still rests, the Play it opened cannot close, as with a
    resting linked entry order, and its entry progress counts it as a
    resting order.
- **Effect on each Play.** Every reader of a Play's executions applies the
  read rule: execution totals and entry progress, the integrity problems
  (over-exit, chronology, contradiction), settlement, the exit time, the
  Play-local result and the receipt, the Unresolved evidence, open risk, the
  plan-edit checks on filled entries, the `play.closed` event's data and
  source time, Review, sizing and search.
  - A line counts as the fill with the line's quantity and fee share. A
    flip's exit line closes and its entry line opens. The venue's closed P&L
    is not carried.
  - When the fill's order is known to miss executions, every Play on its
    lines is incomplete.
  - After the write, the existing transitions run for the active Plays on
    the lines: Planned or Paused → Open from an entry line, Open → Closed,
    and Unresolved → Closed when the lines settle it. They use the same
    events, and a completed review is cleared as before.
  - Nothing moves a Play backwards. An Unresolved Play that an allocation
    does not settle stays Unresolved; the owner can return it to Open.
  - Settled funding beside a Play (item 9b) reads `shared` (`allocated`)
    whenever an allocated fill lies in its holding window or in a span its
    proof walks, its own or another Play's ([venue funding](venue-funding.md#beside-a-play-phase-2-item-9b)).
  - **The monitor's protection checks** (Sol round 1) compare stops with the
    Play's quantity by the read rule, so a Play a flip opened without an
    entry link is checked for `protection.missing` after its grace, and a
    shared exit leaves `protection.short` and `protection.excess` the Play's
    own part. A split order's unallocated execution leaves that quantity
    unknown. An allocated fill is never `fill.unlinked`. The position
    comparison (`position.*`) still reads linked fills only, as accepted: a
    Play reached only through lines leaves it unknown rather than showing a
    false mismatch. See [messaging and workers](messaging-and-workers.md#coverage-signals).
  - **Imported positions** (Sol round 1). Review's imported positions and
    the sizing fallback, which share one eligibility rule, leave out every
    Activity operation that holds a fill with a current allocation: it is
    those Plays' trade, though Activity, whose aggregation is unchanged, may
    still show it unassigned.
- **Scoring.** The venue's average-cost P&L cannot be split, so a Play with an
  allocated fill has no venue result: "not allocated".
  - Review leaves a settled one out with the code `not-allocated` and a
    reason, counts it in `coverage.notAllocated` and lists it in the
    exclusion drill-down and the CSV.
  - Sizing leaves it out of the record and the ladder, and
    `record.notAllocated` counts it beside them.
  - Search shows the state `not-allocated`.
  - The Play-local result is shown. The scored basis, decision 8, the ladder
    and the 20-decided window are unchanged.
- **Events.** No new event type. Transitions emit the existing `play.opened`
  and `play.closed`. The `play.closed` data uses the allocated quantities
  and fees, with `closedPnlUsd` null for a Play with an allocated fill (the
  execution totals' `closedPnlUsd` is null too, since December 2026). An
  allocation that changes no status emits nothing, as manual corrections do.
- **Unchanged.** The automatic matcher, order retention, Activity operations
  (venue position facts, not Plays), the monitor's position comparison and
  every P&L basis.
- **Browser.** The Execution panel gains a "Shared fills" section. It lists
  this Play's allocated fills, the exit fills of its linked orders when they
  over-exit, unallocated flip fills that close its direction after its first
  entry, and a split order's unallocated executions, with **Allocate**,
  **Split flip** or **Edit**. The dialog takes a quantity per Play with the
  remainder live, a reason and a note. It shows the fee split and where the
  remainder went, and the server's error when it refuses.
- **Bounds** (Sol round 1). The execution view lists the newest 20 allocated
  fills (`sharedFills`, with `sharedFillCount` and `sharedFillsNextOffset`)
  and at most 20 offered ones. `GET /api/plays/{id}/execution/allocations?offset=`
  (real-only, paper 409) returns the next 20, newest first, so every
  allocation stays reachable for editing; the panel's **Show older
  allocations** reads them. Each page lists up to 200 Plays that may take a
  new line, plus every Play on its lines and the Play itself; the browser
  accepts exactly those bounds.
- **Migration.** The explicit `FillAllocations` migration adds the three
  tables. Apply it explicitly, never at startup.

## Managed stops

October 19, 2026, Phase 0 item 0.5b of the [trust and correctness contract](phase0-trust-correctness-contract.md#05-managed-stops), under the owner's decision 2.

- **Stops at or beyond a filled entry.** Once an entry has a linked fill (one that does not contradict the entry side) or a manual entry execution, its price stops may sit at or beyond the entry: break-even or locked-in profit. It is a plan change after planning, so it is a revision with a reason. Entries without fills keep the wrong-side rule, and targets always do. Percent stops cannot reach past the entry: use a price. `0 %` is break-even at the planned entry, so, like a price stop at the entry, it needs a fill on the entry (the owner's decision of October 20, 2026): before any fill it is refused, priced entry or not, and a stop kept unchanged from the stored plan still saves. A stop that is not set is no stop, not break-even. Negative percentages stay refused. The server checks this per entry under the Play lock; the browser mirrors it. A stop unchanged from the stored plan (the same text, unit, entry price and direction, which is everything the side check reads) is not checked again, so a Play whose entry fill is unlinked after a stop moved beyond it still saves, and its other levels still rebind.
- **Frozen initial risk.** Initial risk and R come from the plan revision in force at the first entry fill, so moving a stop afterwards never changes them. The distance to a stop is signed by the direction: a stop at or beyond its entry adds no risk and offsets the others, and a plan whose stops are not a loss in total has no planned risk and no R. The scored result, win, loss and scratch, the sizing thresholds, the ladder and the window do not change.
- **Rebind of a linked level.** A linked stop or target cannot be edited in a save. When the monitor reports `level.drift`, the owner can move it to the price its order rests at, with a reason: `POST /api/plays/{id}/execution/links/{linkId}/rebind` with `expectedVersion`, `orderId`, `observedPrice` and `reason`. Under the account and Play locks it checks the Play version and that the retained order still rests at the observed acting price (trigger, else limit), or returns 409 and changes nothing. As in a save, it refuses (409) when another linked order still references the level. One unit of work then writes one plan revision (the level becomes that price) and, when the observed order is another order, dismisses the old link and links that order through its internal ID; it refuses (409) to replace a link whose order already has fills, which would drop executed exits from the Play. The answer is the saved Play. Vessel still never edits the order.
- No migration is needed.

## Venue link

Vessel stays read-only and never places orders. The workspace links to the instrument's trading page on the venue (Hyperliquid: `https://app.hyperliquid.xyz/trade/{contractId}`) so the owner can place the planned orders there. Manual instruments have no link.

## Order and fill linking

The owner's policy is **automatic where possible, manual only when it cannot be**:

- Vessel reads the account's open orders and fills for the Play's instrument and links them to entries and exits automatically when the match is unambiguous: same account, instrument and side; price equal to the planned level within the instrument's tick; size consistent with the planned quantity; and only one Planned, Paused or Open Play that could claim it.
- Ambiguous candidates, for example two concurrent Plays with the same level, are shown for the owner to confirm. They are never assigned silently.
- Linked order IDs drive the status: the first linked entry fill moves Planned to Open, and the last exit fill with no linked entry order still resting moves Open to Closed. Each automatic transition records its source facts.
- A price touching a level is an observation, never a fill.

## Monitoring and notifications

The later monitor watches linked order IDs and plan levels server-side. It drives the automatic transitions above and creates notifications when an entry, stop or target fills, or when a level is approached without a linked order. It changes who triggers the transitions, not the model.

## Delivery order

1. **Saved Plays** (this step): Draft, Planned, Paused and Cancelled with manual transitions, plan revisions with reasons, a history view, saved evidence and the venue link.
2. **Order and fill linking**: automatic matching with manual confirmation of ambiguous cases, Open and Closed with execution progress.
3. **Review**: a separate record with revisions and a "needs review" list.
4. **Monitoring and notifications**: server-side tracking that drives transitions and alerts.

## Saved Plays contract

Authenticated, owner-scoped routes under `/api`:

| Route | Purpose |
|---|---|
| `GET /plays` | Summaries, most recently updated first |
| `POST /plays` | Create a Draft |
| `GET /plays/{id}` | Full Play: head, plan, drawings, review note |
| `PUT /plays/{id}` | Save. Requires `expectedVersion`. A plan change after planning requires `revisionReason` |
| `POST /plays/{id}/status` | `{ expectedVersion, status, reason?, note? }` for plan, pause, resume and cancel |
| `GET /plays/{id}/history` | Plan revisions and status changes |
| `DELETE /plays/{id}` | Drafts only, with their evidence |

- The account must be the owner's and enabled to create or plan a Play. The instrument belongs to the account's venue; venue instruments use contract IDs, manual accounts use a manual label.
- Planning requires an instrument and at least one entry with a positive price.
- `version` increases on every write; a stale `expectedVersion` returns 409 so two tabs cannot overwrite each other.
- Number fields keep the exact text the owner entered. Draft values may be blank or incomplete.
- Drawings are stored per instrument as the chart's own JSON, bounded in size, and are not part of plan revisions.
- Evidence uses the existing evidence routes once the Play exists. The browser uploads draft images on the first save and synchronizes notes, markup and removals on later saves.

## Saved Plays state

October 3, 2026. Step 1 is implemented on branch `t3code/603adfcf`.

- Backend: `Play` (Domain) holds status, plan JSON, drawings, review, plan revision and version. `PlayPlanRevision` and `PlayStatusChange` are append-only, owner-scoped, `Restrict` foreign keys. `PlayDocuments` (Application) validates the plan (≤20 entries, ≤10 targets each, decimal-text numbers, whole leverage 1–100, unique item IDs, notes ≤20,000 characters) and bounds drawings (≤100 instruments, ≤200 drawings each, ≤1 MB). `PlayService` applies the transitions; `PlayStore` (Persistence) maps a concurrent EF write to 409. Routes are in `PlayEndpoints.cs`.
- Migration `SavedPlays` turns earlier `Active` heads into `Planned` with a blank plan, sets manual sources for manual venues and keeps closed heads closed. The API still does not migrate on start; run `pnpm db:migrate`.
- Cancel is also allowed from Draft in the API; the UI offers Delete for Drafts and Cancel for Planned and Paused.
- Frontend: Plays opens a list (In progress, Closed and cancelled, All) with New play. The shell keeps the open play and its unsaved edits while navigating; another play cannot be opened until they are saved or discarded. The editor reuses the approved workspace and adds Save, Plan it, Pause, Resume, Cancel play, Delete (drafts), History and the venue link. Planned plays fix the account and instrument. Closed and cancelled plays disable the plan and keep the review and evidence editable.
- Saving a planned plan change asks for a reason. Title, drawings, review and evidence changes save without one. History lists revisions with a readable diff by entry and target identity, and status changes with cancel reasons.
- Evidence: the first save uploads draft images through the existing evidence routes; later saves sync note and markup edits and removals. A failed image sync keeps the Play saved and retries on the next save. Capture context text and file names are not stored on the server, so reopened images get generated names.
- Draft item IDs now combine time and randomness instead of a per-page counter, because saved plans keep them across page loads.

Verification:

- `pnpm check` passes 573 backend tests (PostgreSQL tests run against a disposable test database, none skipped), 288 frontend tests, both builds, lint and the prototype tests.
- A headless Chromium 151 run against a real API and a scratch PostgreSQL database covered: save draft, the Hyperliquid catalogue and the link `https://app.hyperliquid.xyz/trade/HYPE`, Plan it, stop change with a revision reason, history diff ("Entry 1 stop: 37 → 38"), reload and reopen, cancel with reason, and evidence upload, note change, reload, removal and draft deletion. No console errors; no horizontal overflow at 1402, 1001 and 390 pixels.
- Not covered: Open and Closed (they need order linking), concurrent edits from two browsers beyond the version check, and very large drawing sets.

## Order and fill linking state

October 3, 2026. Step 2 is implemented on branch `t3code/play-execution`, stacked on the saved-Plays branch.

### Rules

- **Sources**: Hyperliquid `frontendOpenOrders` (current book) and `historicalOrders` (latest 2,000 status updates, latest per order kept), plus the existing `userFills` sync. Only primary perpetual contracts; rejected orders are never stored.
- **Relevance**: orders are stored in `imported_orders` only for contracts with a Planned, Paused or Open venue Play on that account, placed at or after the earliest such Play was created. Account deletion removes them with the other venue facts.
- **Price match**: within one step of the fifth significant figure of the plan level, the precision Hyperliquid accepts (1 at 84,541; 0.01 at 100). Percentage stops and targets are returns on margin at the plan's leverage, so they resolve to a price move of percentage ÷ leverage from the entry. A trigger order is compared at its trigger price, a limit order at its limit price.
- **Level fit**: entries need the entry side and an order that is neither reduce-only nor a position TP/SL. Stops need a trigger order that is not a take profit. Targets accept limit or take-profit orders, not stop orders. Orders placed before the Play was created never match it.
- **Unplanned exit**: when no level matches, an exit-side order on an Open Play links as an unplanned exit if it reduces the position (reduce-only, position TP/SL, or its fills close) and was placed after the Play's first linked entry fill.
- **Automatic vs. confirmation**: one candidate links automatically. Several (concurrent Plays, or several levels of one Play) become suggestions; the owner links one ("Link as <level>") or declines ("Not this play"). Unlinking is remembered as dismissed and never re-proposed for that level; other suggestions for the order return if it is unlinked.
- **Confirm rows** (phase 1, 1.6d): the execution groups suggestions by order, so each order is listed once with a button per level it matches. "Not this play" is one request, `POST /api/plays/{id}/execution/rejections` with the venue `orderId`: under the account lock it declines every suggestion of that order to this Play and keeps one `Rejected` link record for the Play and order, so no later check offers it to this Play, at a level of any plan revision or as an unplanned exit. Its `execution.link-changed` event says `rejected`. The owner can still link it by hand. An order linked to this Play is refused (unlink it instead); other Plays keep their suggestions. A suggestion's `otherPlay` says whether the same order is also suggested to another Planned, Paused or Open Play of the account; only then does the row say "another play". Otherwise several levels read "Matches several levels of this play".
- **Earlier orders** (Phase 2, item 4): the Execution panel also lists compatible orders placed in the lookback before the Play was created (`Vessel:Plays:EarlierOrderLookback`, 24 hours by default, at most 7 days) under "Placed before this Play was saved": on the Play's contract, open, filled or triggered, not linked to any Play, and fitting at least one of its roles by side, reduce-only and take-profit mechanics and retained fills (checked before the cap of 20, so unusable orders cannot crowd out the fast entry; the price is not required to match, since a market entry rarely fills at the planned price). Every order a read returns was already retained; only the panel's read reaches back. The automatic matcher still never offers an order placed before the Play was created. The owner links one through the existing link endpoint. The badge and R rules follow the actual fill times: an entry that filled before the plan was written shows "plan written after first execution", while an order placed before the Play but filled after planning keeps a contemporaneous plan.
- **Manual fallback**: other live or filled orders on the instrument since the Play was created (latest 20) can be linked by hand to a compatible level or as an unplanned exit. Side, reduce-only/position-TP/SL flags and retained fill effects constrain the role; owner attribution cannot reinterpret an execution. An order belongs to at most one level of one Play (unique index on linked orders).
- **Status**: the first compatible linked entry fill moves Planned or Paused to Open (the note names the fill; a paused Play is flagged "Filled while paused"). Open becomes Closed only when compatible exits equal entries, chronology is valid, no fixed-size filled order has known missing executions and no linked entry order is still open. These changes are recorded with source `venue`. There is no automatic reverse transition.
- **Edits**: after planning, an entry with linked fills keeps its price and share and cannot be removed. The Play also keeps its direction. Its stops and targets, and untaken entries, can still change with a revision reason.
- **Several stops**: each stop of an entry is its own level, like each target. Stop and target links carry the level ID (`levelId`, formerly `targetId` for targets only).

### Checking

`POST /api/plays/{id}/execution/check` runs the existing account sync (fills and snapshot), reads orders, then matches and applies transitions under a per-account advisory lock. It repeats matching while statuses move, so an entry and its exit in the same window settle in one check. `GET /api/plays/{id}/execution` returns the stored state; `POST …/execution/links` and `DELETE …/execution/links/{linkId}` link and unlink.

The browser checks a tracked Play when it is opened or its status changes, and every 60 seconds while the tab is visible. The server-side monitor (step 4) will replace this polling. The editor shows linked orders and fills, suggestions and other orders in an Execution journal tab, so the locked layout is unchanged.

### October 13 integrity corrections

Automatic matching checks retained fill side/effect and the time of an exit's first execution against this Play's first compatible entry fill. A resting bracket may be placed before entry and execute afterward. Existing incompatible links remain inspectable, but their fills are excluded from progress totals and block closure. A flip cannot be assigned wholly to an entry or exit; since October 23, 2026 the owner can split it, and a shared exit, through an allocation (see [Shared-exit allocation](#shared-exit-allocation-october-23-2026)).

Execution responses include an `issues` list, displayed as "Not reconciled". The shared integrity checks cover role contradictions, chronology, over-exits and known missing fixed-size filled-order executions. Cancelled/rejected remaining quantity does not prove an execution, and position-sized TP/SL orders do not establish a fixed missing-fill bound.

Closed and Cancelled Plays retain actual order links. Declining an old suggestion does not alter execution facts and remains allowed. Existing inconsistent terminal records are not automatically repaired or reopened. Sizing excludes newly ineligible historical records, so its displayed track record can change without a migration.

### Verification

- `pnpm check` passes 598 backend tests (PostgreSQL tests run, none skipped) and 291 frontend tests, lint, builds and prototype tests.
- Live read-only check against a public Hyperliquid market-maker address on a scratch database (Play creation time moved back three days to cover existing history): the BTC entry at 84,541 linked exactly one filled order automatically and the Play moved to Open with the venue note; an exit placed after the entry fill linked as an unplanned exit; a manual link from the "other orders" list worked; one check took about 6 seconds. Headless Chromium showed the Execution tab with one automatic check on open, no Pause/Cancel for Open, the history entry "Planned → Open · from linked venue fills", no console errors and no overflow at 390 pixels.
- The first live run found two problems, both fixed and covered by tests: a 2 bps tolerance (about $17 on BTC) linked neighbouring orders, and exits placed before the entry fill closed the Play.
- Not covered: Open → Closed against live data (the sample account kept a position), Hyperliquid builder-deployed (HIP-3) markets, and history older than the latest 2,000 orders or fills.
