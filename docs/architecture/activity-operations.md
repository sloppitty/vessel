# Activity operations

October 13 diary completion adds **Review this activity** to the drill-down.
The server previews original facts, current associations and eligibility.
Confirmation creates a retrospective Play only for a complete unassigned
round trip whose entire orders fit the selection. Split/flip, mixed,
already-linked and incomplete operations stay inspectable but are rejected
for this bounded workflow. Stale fingerprints return conflict, and identical
request retries do not duplicate Plays. Operations still describe position
facts, not inferred intent. Manual execution ledgers do not enter this feed.
See [the diary contract](diary-completion-contract.md).

October 12, 2026. Activity groups retained imported fills into position operations. This is a read-only report, not a Play creation, a thesis, an order link or a retrospective review. Overview shows the latest five operations, Activity adds filters, and account detail shows that account's operations. Every row can expand into constituent executions.

## Round trips

The Application-layer `OperationAggregator` uses normalized `side`, `positionEffect`, `feeBasis` and `pnlBasis`, retained quantities/prices and latest account snapshots. Venue direction text is display-only. Fills group by account and resolved contract identity, then walk chronologically. The canonical key remains the display/filter key. RISEx retired and replacement markets with the same canonical key are separate operations. Buy adds quantity and sell subtracts it. A snapshot observed at or after the resolved contract's last retained fill anchors the final signed position, with zero for an absent, resolved contract. Subtracting every signed fill derives the position before the first fill, equivalent to walking backward. The forward walk then uses side and quantity for boundaries, with effect labels as a cross-check.

Grouping, anchoring and snapshot comparison share one indexed identity rule. For each account and canonical key, collect distinct non-null native IDs across its retained fills and latest snapshot positions. With exactly one native ID, ID-less fills and legacy snapshot positions resolve to that native partition; all its fills keep their chronological walk. With no native IDs, retain the canonical-only partition and its normal snapshot comparison. With several native IDs, ID-less fills remain in a separate unresolved canonical partition. Native and canonical partition keys are distinct even if their identifier strings match. The unresolved partition always uses the no-snapshot forward walk: an absent snapshot row must not anchor or compare it as zero. Every operation in that partition and the report receive explicit native-identity uncertainty coverage, including closed operations and reports without a snapshot. A legacy snapshot position with several candidates makes every candidate's snapshot quantity unknown; it cannot anchor any candidate and receives identity coverage. It is never copied into several markets or treated as flat. Snapshot-only positions still receive comparison coverage. These read-time rules never rewrite stored fills or snapshots.

The adapters support this rule without venue-specific guesses: Hyperliquid leaves ordinary coin IDs null on both fills and positions, and stores the native coin name on both when a canonical alias differs. Lighter uses market indices on both; current RISEx fills and positions use market IDs. Older RISEx snapshot positions may lack that ID, and any retained ID-less fill follows the same conservative rule. An observed single native candidate does not prove lifetime market uniqueness; the rule is bounded to retained facts, never selects a replacement because it is active, and never uses another account or canonical key as evidence.

Without a usable snapshot, an initial unambiguous opening starts the bounded forward walk at zero, not a claim of lifetime coverage. An operation begins when position leaves zero and closes when it returns to zero. Partial closes and later increases remain one operation until flat. An operation still holding a position is open.

Quantity means maximum absolute position, not cumulative entry quantity or notional. Total entered, total exited and remaining quantities are separate. Entry and exit prices are quantity-weighted over their respective allocated fills. Distinct nonempty order IDs count once on each side; missing IDs produce a coverage warning and never receive fabricated identities. Fill count counts constituent retained fills in this operation. One flip belongs to both adjacent operations.

Fills sharing a timestamp are ordered consistently with their normalized effects and the position entering that timestamp. For example, a sell-close of a long must precede a sell-open of a short. The search compares fill membership, split quantities and per-operation peak position across consistent orders, not arbitrary display order within one operation. Peak position is also part of the memoized search state. If all orders preserve those boundaries, database IDs provide a stable display tie-breaker. If orders preserve boundaries and allocations but disagree on peak, only maximum quantity becomes null with explicit peak/timestamp coverage. Direction, status, times, entered/exited quantities, weighted prices and money totals remain known. A prior peak that exceeds all peaks in the tied burst remains known.

If no consistent order exists, or different consistent orders move a boundary, only operations touching that timestamp have unknown boundaries. The next known zero boundary recovers normal operations. Same-side bursts that cannot cross an internal boundary use a linear path, including unknown effects under an anchor. Same-side close/open bursts that must close exactly to zero before opening the opposite position also bypass the search. Mixed bursts over twelve fills or over 4,096 search states receive conservative timestamp-ambiguity coverage rather than unbounded permutation work.

Without a known starting size, opposing-side ties stay ambiguous; same-side closes before opens can still prove a direction change.

## Flip allocation

A valid flip must oppose the computed position and exceed its absolute quantity. The closing allocation is exactly the current absolute position. The opening allocation is exactly the fill quantity minus that closing quantity, at the same price and time. The closing operation gets **the full reported fee and closed P&L**, including any net-of-fee amount. The new operation gets zero fee and zero closed P&L from that fill. This attribution avoids a proportional fee division that could repeat indefinitely, and preserves the original reported sum across both operations. It is an allocation convention, not a claim that the opening portion traded without a fee.

`OperationFillDto` keeps the untouched `FillDto` and separate `role`, allocated `quantity`, `fee` and `closedPnlUsd`. Expanded execution rows show the allocation; a separate Original flip facts disclosure shows the original. No fill, order link, account snapshot or Play is modified.

## Exact values and results

All API monetary values, prices and quantities are decimal strings. The aggregator converts retained .NET decimals into signed `BigInteger` coefficients at scale 28. Sums, subtraction, maximum positions and flip splits remain exact even when differing decimal scales would round during normal decimal addition. Price-times-quantity products retain scale 56. Weighted averages round only at the division boundary, to 28 decimal places, halfway away from zero. Nonterminating averages cannot have a finite exact decimal representation. The scope notice names this precision limit.

Reported closed P&L sums allocated venue facts. The P&L basis is gross, net-of-fee or mixed. Net result follows the existing sizing rule: subtract listed nominal stablecoin fees on gross fills only. Net-of-fee fills already include their fees, so no fee is subtracted again. A nonzero gross fee in another token makes net result null, with a coverage reason, rather than converting it or claiming a complete result.

October 14, 2026: the operation summary displays before-fee closed P&L from
`grossClosedPnlUsd`, followed by fees and the existing net result. The aggregator
adds back allocated listed stablecoin fees only for net-of-fee facts, including negative-fee
rebates; gross facts stay unchanged. Before-fee P&L is null with coverage when a
net-of-fee fact has a nonzero fee in another token. `reportedClosedPnlUsd` and the
original executions retain the venue's reported values. RISEx net results must
not have their fees deducted a second time.

The adjacent percentage is the direction-adjusted change from weighted average
entry to weighted average exit, not a leveraged, margin or account return.
It excludes fees and is labelled as price return in its tooltip and drill-down.
Integer arithmetic rounds only the displayed percentage to two decimals.
Incomplete operations, unknown prices/direction and zero entry prices have no
percentage. Reentries can make this price comparison differ from realized
return on capital; it is not used in sizing or Review.

The display sums USDC, USDT, USDT0, USDE, USDe and USDH fees as nominal stablecoin units. These are explicit symbol labels from normalized execution facts, not a wallet token-identity validation or FX conversion. All other fee tokens stay in separate exact token totals. Since October 14, 2026 the display and the net result use the same list (see below), so a USDT or USDG gross fee is deducted nominally. Negative reported fees, such as rebates, retain their sign. Unsupported fees on net-of-fee fills do not make net result unknown because that P&L already accounts for them. October 16 adds a separate settled-funding ledger and sum; the existing execution net remains unchanged. A separate combined total is gated on coverage and a verified funding-P&L basis, which remains unverified for every current venue. See [settled venue funding](venue-funding.md).

The frontend does not total money. Sign colouring examines decimal strings directly; display formatting reuses the existing decimal-string formatter. Exact API values remain available in numeric-cell titles.

## Coverage

Retained imports are not complete lifetime history. `WorkspaceStore.SaveRefreshAsync` appends new fills and deduplicates existing source identities; it does not trim them to the overview route's 100-row display limit. Activity reads all retained facts, on enabled owner accounts only, in one repeatable-read transaction with the latest snapshots and confirmed order links.

With snapshot anchoring, a nonzero position before the first retained fill means only the earliest operation lacks its opening entries. It remains Incomplete, but keeps the known direction, exits, weighted exit price, remaining quantity and any known closing time. Opening time, peak quantity, full entered quantity and entry average stay null, even if later increases are retained. No entry average is fabricated. Following round trips are complete.

Unknown effects, including liquidation or settlement wording, do not invalidate anchored quantities. A contradictory open/close/flip label receives coverage on the affected operation, or both allocations of a flip, without discarding quantity-derived boundaries or marking later operations incomplete.

Without a snapshot, or when it predates the last retained fill, missing initial reductions, unknown effects and contradictory facts make the current size unknown. Those fills stay in an incomplete operation until facts prove flatness.

A close establishes the reduced position's direction but not its size. A subsequent open of the opposite position proves a reset before that open, which starts a normal operation. In execution-side terms, sell-close then sell-open proves a long-to-short reset; buy-close then buy-open proves short-to-long. Sell-close then buy-open may just increase the remaining long and is not a reset.

An open or flip can also establish direction while its initial size remains unknown. A flip does not establish its remaining quantity or start a complete operation; a later opposite-position open is still needed. Unknown effects and ambiguous timestamp order erase that direction proof; later reductions can establish a new one. A contradictory label in the known walk is not itself a direction proof. Unanchored unknown-boundary operations have null position-derived fields, but keep reported money and original fills. Completed operations before the uncertainty remain intact.

Missing entries do not make an anchored final position unknown. The service still reports genuine snapshot disagreements, including snapshot-only positions absent from retained fills. Missing snapshot rows mean zero only for resolved identities, not unresolved canonical-only facts or native candidates affected by an ambiguous legacy row. An older snapshot is explicitly not comparable with newer fills; an absent snapshot is reported, and so is a snapshot from an incomplete position read, which anchors and compares nothing (November 17, 2026). An unknown-boundary operation cannot be compared. Neither snapshots nor retained facts are mutated or corrected. Provider history notices remain visible.

Confirmed order links supply fill Play IDs. Only an operation whose **every** fill links to the same Play gets that Play ID. All-unlinked is Unassigned; multiple Plays or linked/unlinked mixtures are Mixed with a null operation Play ID. Suggested/dismissed links are not assignments. Multiple simultaneous Plays on a contract still form the one venue position operation, and their separate intent remains untouched.

## Endpoint and bounds

Authenticated `GET /api/activity` returns one page of newest-last-fill-first operations (October 16, 2026; see [list paging](list-paging.md)). Page rows carry every operation metric and coverage but no constituent rows. The response adds `page` (1-based, clamped to the last page or 1 when empty), `pageSize` (1 to 100, default 25), `totalCount` after filters, `scopeCount` before filters, retained fill count, `asOfUtc`, an opaque `version`, `facets` (sorted account IDs and contracts of the scoped operations), scope note and account/contract coverage for the accounts in scope. `scope` (`all` default, `unassigned`, `portfolio:{id}` or `account:{id}`) and the optional account-detail `accountId` select enabled owner accounts; both apply together. An unknown or foreign portfolio or account returns 404, and a disabled account has an empty scope. Order is latest execution descending, then account ID, then operation ID (ordinal), so pages are deterministic. Responses use `Cache-Control: no-store` and never cache authorization.

Aggregation runs over every retained fill of the scoped enabled accounts before filters and pages, so every metric and coverage notice is unchanged by them. There is no operation or fill-row cap on the list. Snapshot identities and latest-operation comparisons are indexed once by account/native contract rather than rescanning all operations per contract. Allocation records retain original fill references and exact amounts; page rows build no constituent DTOs. Expanding a row calls `GET /api/activity/fills?accountId={id}&operationId={id}`, which re-aggregates only that account and returns `{ operationId, fills, omittedFillCount }`: constituent rows in chronological order, at most 1,000, keeping the earliest, with the count of omitted rows. A missing, foreign or disabled account, or an operation that no longer exists because history changed, returns 404; a missing account or operation ID is 400. `version` hashes the scoped operation set and changes when any scoped operation's identity, fill count, last execution, open quantity or Play association changes, regardless of filters or page. A client compares it with page 1 to notice that later pages describe changed history. It is not a security token. The retrospective preview keeps its own 200-row whole-order limit.

## UI filters and colours

Activity filters run on the server after aggregation (October 16, 2026): enabled `account`, current `portfolio` membership including `unassigned`, canonical `contract` (exact, at most 128 characters), `direction` long or short, `status` open, partial, closed or incomplete, and `period` all (default), rolling 7/30/90 days or `custom` with `from`/`to` days (`yyyy-MM-dd`). Open includes partially closed operations; `partial` is an open operation with positive exited and remaining quantities, as the browser's status display defines it. Date filters use the latest constituent fill timestamp, not only opening time, so an operation opened earlier but active within the period remains visible. Rolling periods count back from the response's `asOfUtc`, so each accepted activity response advances the window, including Reload and retry. Custom dates include both selected UTC calendar days; either may be omitted. Unknown values, malformed GUIDs or dates, dates without `custom` and over-long contracts are 400; an empty value means no filter. Instrument options come from `facets`. The shell keeps account and Activity filters, page and page size in memory across detail views and page navigation; disconnect/reload discards them. Missing portfolio, enabled-account and instrument options resolve to All for both controls and filtering. Reset restores all operations in scope.

Long uses the positive green token and an up arrow; Short uses the negative red token and a down arrow. October 13, 2026 owner refinement: an expanded operation lists its executions by their own trade side from the normalized side, never venue wording: a buy is Long and a sell is Short, so a long's closing sells show as Short and a short's closing buys as Long. Open/close wording, the instrument and the account are not repeated on each execution because the operation row already states them. Order and fill counts are not displayed (the response still carries them); per-operation display omissions are stated without a count. Reported P&L and net result colour by sign. All CSS reads appearance tokens; direction badge text sits on the theme's card background, covered by built-in contrast tests. Controls have native labels, table headings and expanders with `aria-expanded`. Loading and failures never fall back to raw overview fills or synthetic operations.

October 14, 2026: the whole operation summary row toggles its executions; the
expander remains a native keyboard-operable button and expanded actions do not
toggle the row. Instrument, direction and status have distinct treatments.
Open is green, Partially closed is amber, Closed is muted, and Incomplete is
amber with a dashed border. Partially closed is display/filter progress for an
open operation with positive exited and remaining quantities, not a new API
status. Open filtering still includes partial operations. Pending is not
invented from executed activity. The summary retains peak size and shows
Remaining only above zero; cumulative entered/exited values and reporting-basis
notes move into the drill-down. Entry and exit have separate columns; the exit
colour follows the direction-adjusted price return. Times are shortened in UTC,
with full timestamps in a tooltip. Every dropdown in the app uses the shared
`NativeSelect` (except the account filter, which became the searchable
`AccountPicker` on October 16, 2026) (`components/ui/native-select`) for one chevron, one right inset,
text kept clear of it and native keyboard behaviour; density `compact` (32px) and
`bare` (borderless field bars) keep the same arrow.

## Nominal stablecoin fees (October 14, 2026)

`OperationAggregator`, sizing, Review, Overview and manual ledgers share the Application `NominalStablecoins` list (USDC, USDG, USDT, USDT0, USDE, USDe and USDH; exact, case-sensitive). Its fees are summed with exact integer arithmetic and deducted one-for-one, also when one operation mixes them; any other token stays in `otherFees` and makes the affected result unknown, never converted. The scope note and Overview summary carry the "nominal 1:1, no FX or depeg valuation" caveat because venues settling in USDC and USDG are pooled.

## Observed leverage (October 18, 2026)

The owner noticed that Activity did not recover the leverage of open or closed positions and asked to retrieve and show it. Each operation now carries `leverage` (the latest observed), `leverageMin` and `leverageMax` (whole numbers 1–1000), all null when nothing was observed. A range means the leverage changed during the operation; it is never averaged. When the latest observation time reports conflicting values (for example a snapshot and a fill at the same instant), `leverage` is null (latest unknown) while `leverageMin`/`leverageMax` keep the range; no value is picked from the tie.

**Sources, checked October 18, 2026.** Only venue-reported values count:

- **RISEx** `GET /v1/trade-history` documents `leverage` ("Leverage of position") on every account trade. `RisexReader` normalizes it onto `VenueFill.Leverage` and `ImportedFill.Leverage` (`imported_fills."Leverage"`, check 1–1000) only as a whole number from 1 to 1000; absent, null, empty, zero, negative, fractional or larger values are null, and non-decimal text is an invalid response. Fills retained before this change keep null: Vessel never stored the raw payload and never rewrites facts.
- **Hyperliquid** `userFills`, `historicalOrders` and `orderStatus` report no leverage. Only the snapshot (`clearinghouseState` position `leverage.value`) does.
- **Lighter** trades report `taker/maker_initial_margin_fraction_before`, an undocumented `uint16` whose unit and opening-from-flat meaning are unverified, so it is not normalized. Lighter leverage comes from the snapshot (`100 / initial_margin_fraction` when whole).

**Retained observations.** The latest snapshot still replaces its positions on every newer refresh. Before replacing them, `WorkspaceStore.SaveRefreshAsync` appends an `account_leverage_observations` row (owner, account, canonical and native contract, snapshot observation time, signed quantity, entry price and leverage) for each position with reported leverage that is new to the replaced snapshot, or whose signed quantity, entry price or leverage differs from the latest retained observation of that account and native contract, or whose market received newly imported executions in the same refresh, or has retained executions from its previous observation through the incoming snapshot (inclusive; a fill without a native ID matches every native market of its canonical contract). A position can close and reopen with identical quantity, entry price and leverage between two refreshes; its new executions are the only trace of that boundary, so they always add an observation of the reopened position. The snapshot can precede the history read: if the history already contains a later close/reopen, the next snapshot that observes it records leverage even though those fills were imported earlier. An execution tied with the previous observation causes one more observation because their ordering is unknown. Once the observation advances past those executions, idle refreshes add nothing; an older observation never writes one. When the executions arrive in a later refresh than the reopening, the observation is recorded at that later refresh and still belongs to the reopened position if it is still open; a position that opened and closed entirely between refreshes was never observed and stays unknown. Rows are owner-scoped, are deleted with the account by explicit account deletion, run under the existing account lock and refresh unit of work, and are hidden with disabled accounts. The `LeverageObservations` migration also copies current snapshot positions that have a leverage, so a position open at upgrade keeps its leverage if it closes before the next refresh. Apply it explicitly like every journal migration.

**Attribution** (`OperationLeverage`, after aggregation and before funding): an observation, the latest snapshot position or a fill's reported leverage counts for an operation only when it shares the operation's account and resolved native-contract partition (the same `ActivityPositions` identity rule as grouping and anchoring), its signed quantity has the operation's direction, and its time lies from the opening (or the first retained execution when opening entries are missing) through the close; open operations use all retained observations since opening. Attribution does not read the request clock, so the same facts produce the same leverage when an aggregate is reused. Operations with unknown boundaries or in an ambiguous native-identity partition stay null. Observations are never grouping evidence: they do not change how fills partition. When fills, the latest snapshot and funding carry no native ID for a canonical contract (ID-less legacy fills), operations use the canonical partition, and an observation of the one native market ever observed for it is placed there too; when observations name several native markets for it, none is placed (null). An ID-less observation or latest-snapshot position is placed only while at most one native market is known for its canonical contract (from observations, fills, the latest snapshot or funding); beside several it could belong to any of them, so it is not placed either and fill grouping is unchanged. Observations are sorted once per partition and each operation reads only its own interval (binary search), so attribution stays linear in the history. A flip fill's reported leverage is assigned to neither split allocation. Snapshot observation times are Vessel's read times, not execution times. Leverage is never inferred from margin, notional, the plan or the venue maximum, and planned Play leverage is not shown here (owner-review recommendation adopted October 18). Lighter's `*_initial_margin_fraction_before` stays unused. Older operations closed before the owner refreshed with this change mostly show unknown.

The page `version` hash includes the three fields. The scope note says leverage is observed, may be a range and is never inferred. The browser shows a compact badge beside the direction in Activity, Overview's recent operations and account detail: `10×`, `3–10×` (dashed, with the latest in its tooltip, or "latest unknown" when the latest observation conflicted) or a muted `—×` "Leverage unknown". It uses theme tokens only; no section moves.

## Verification follow-up (October 19, 2026)

Independent Sol review found and regression-tested the snapshot/history timing gap described above. Open-operation leverage is now determined solely by retained observations, so reusing an aggregate does not depend on a request clock; closed-operation bounds are unchanged. The Activity sizing tooltip uses the backend notice verbatim to preserve net-of-fee and nominal-stablecoin qualifications. The API performance PR is tested on top of this change, including observation cache invalidation and memory accounting.

## Play column and journalling (October 20, 2026)

Phase 1.6a of the [learning-loop contract](phase1-learning-loop-contract.md),
covering F-05 and the F-06 preview:
- **Play column.** A linked operation shows its Play's title as a link that
  opens the Play.
  - Page rows carry `playTitle`. It is read with the owner filter for the shown
    linked rows only, after the cached aggregate, so a renamed Play shows its
    current title.
  - `version` does not hash titles: renaming a Play does not flag Activity as
    changed.
  - A title the owner cannot read stays null, and the browser shows "Untitled
    play".
  - Long titles are shortened with an ellipsis, with the full title as the
    tooltip.
- **Journal this trade.** A closed, unassigned operation offers this button in
  its Play cell. It opens the same server preview, which still decides
  eligibility. Open and incomplete operations still say "Unassigned", and mixed
  ones say "Mixed". The expanded row keeps "Inspect retrospective
  eligibility".
- **Retrospective preview.** It leads with the trade in plain terms:
  quantity, average entry and exit, net execution result, and the dates in UTC
  with the duration. The original fills, with their IDs and transaction hashes,
  follow in a collapsed disclosure.
- **Default title.** The title field starts with the blank-title rule on the
  operation's opening day in UTC, for example `BTC Long · 12 Oct 2026`. A
  cleared field saves that default.

## Omitted executions (October 22, 2026)

Phase 2, item 7b of the [risk and coverage contract](phase2-risk-coverage-contract.md), decision 11. It uses item
7a's durable omission markers and forced events (see [execution facts](execution-facts.md)). Every forced event also
leaves a marker, so markers alone break the walk.
- **Partitions.** A marker breaks every partition it could belong to, and never moves a fill between partitions:
  markers are not grouping evidence. An ID-less fill's native market is unknown, so a marker on its canonical
  contract may lie in its partition whatever native market the marker names. Unlike leverage observations, which
  are placed only when unambiguous, an ambiguous marker breaks every candidate.
  - No market at all: every partition of its account.
  - A canonical contract only: every partition with a fill of that contract, native ones included.
  - A native market: that native partition, and every partition with an ID-less fill of its canonical contract. A
    marker on a market Vessel does not recognize has no canonical contract; its native ID is then the market's
    identity, as in 7a's order rule, so an ID-less fill keyed by that ID is included.
- **Never across an omission.** A marker at or after the partition's first retained fill breaks the walk there.
  - An operation still open at it ends with unknown boundaries: direction, boundaries and position-derived
    fields are null, the status is incomplete, and it reads "Direction unknown: executions omitted". This
    replaces the phantom opposite operation an anchor across the omission used to produce (probe
    `correctness-dotnet/Activity.cs` C6).
  - The walk after it starts from an unknown position. It needs a new proof of flatness, or the snapshot anchor.
    Every unknown operation from the marker on carries the same explanation until then, including one that starts
    unknown because a marker lies at the first retained fill's time.
  - Inside a marker's window nothing proves flatness or direction, since the omitted execution can lie between any
    two of its fills. Only evidence strictly after the window's end counts (Sol round 1, finding 1). For a marker with
    a reported time, the window is that instant, so fills sharing it prove nothing either.
  - The snapshot anchors only the fills after the partition's last marker. Earlier fills use the unanchored walk.
  - A marker after the last retained fill leaves that fill's open operation unknown too.
  - A marker before the first retained fill changes nothing.
- **No reported time.** The marker's read window bounds it on both sides: the walk loses its position from the
  window's start and stays uncertain to its end, and the snapshot can anchor only fills after its end. An unknown
  start or end is unbounded on that side, so an unknown end never lets the walk recover or anchor.
- **One set of inputs.** Activity, Overview, the sizing fallback, Review's imported positions, the expanded
  executions, and the retrospective preview, confirmation and fingerprint all aggregate the same markers (Sol round
  1, finding 4). The preview's diary read loads them like the Activity read, so a preview never rebuilds a round
  trip across a gap Activity reports, and the omission notice is one of its ineligibility reasons. Both reads keep
  only what the walk needs: each marker's ID, account, canonical and native market, and time or window.
- **Forced events.** Each venue-forced execution is a coverage row on the page with its facts as reported and its
  exclusion, for example "Liquidation on … UTC: sell 1 at 80; realized P&L unknown, fee unknown. Excluded:
  venue-forced, kept beside the fills, never linked or scored." The newest 50 are rows. The read loads only those
  (one more to detect the cap) and, past the cap, counts each account's forced events in SQL; the rest read
  "N more venue-forced executions are retained and excluded" per account.
- **Freshness.** Markers and forced events move the cached facts revision (migration triggers), and markers (their
  IDs, markets and times) are part of the version token, so a page with a new omission is flagged as changed.
- Review, sizing and the ladder are otherwise unchanged. They read only closed, complete operations, which an
  operation with unknown boundaries never is, and they already treat an order with an omitted execution as missing
  executions (7a).

## Unrealized P&L column (October 27, 2026)

The owner judged the Play column to add nothing to the Activity table and
asked for unrealized P&L in its place, in both real and Paper modes.
- **Column.** The last full-table column is now "Unrealized P&L". The compact
  Overview and account tables are unchanged. Values colour by sign. A closed
  operation shows "—". An open one without a usable value shows "—" with
  "Unavailable", never zero. The tooltip gives the exact value, its source and
  time, and "Before fees and funding".
- **Mark source.** Page rows carry `unrealizedPnlUsd`, `unrealizedPnlSource`
  (`mark` or `snapshot`), `unrealizedPnlMarkPrice` and
  `unrealizedPnlAsOfUtc`. They are set only for `open` operations with a
  direction, positive remaining quantity and known remaining cost. Venues
  with market context (Hyperliquid, RISEx, and Paper through its Hyperliquid
  account) mark the remainder at the venue's current `markPx`:
  direction × remaining × (mark − remaining cost), exact and rounded once to 28
  places. The read goes through the shared 10-second `MarketContextCache`,
  once per venue per page. Paper mode reads this server-side; the browser's
  Paper market-stream deny-list is unchanged. A venue without market context
  (Lighter) uses the latest snapshot's venue-reported figure. That snapshot
  must come from a complete position read, be no older than the operation's
  latest execution, and must hold
  exactly the remaining signed quantity on the same native contract. A failed
  or timed-out venue read, an unknown or ambiguous market, or a mismatch leaves
  the fields null without failing the page.
- **Remaining cost (November 17, 2026, #90).** The displayed average entry
  stays the quantity-weighted average of every entry. Unrealized P&L uses the
  remaining quantity's average cost instead, as Hyperliquid does: an exit
  removes quantity at the current average and leaves it unchanged, an entry
  re-averages, and a flip starts a new operation with a new cost. The average
  is carried as an exact fraction and only the final figure rounds. Example:
  buy 10 at 100, sell 5 at 110, buy 5 at 120. The displayed entry is
  1600 / 15 = 106.67, the remaining cost (5 × 100 + 5 × 120) / 10 = 110, so a
  mark of 130 gives 10 × (130 − 110) = +200, the venue's figure (not +233.33).
  The short mirror (sell 10 at 100, buy 5 at 90, sell 5 at 80, mark 70) gives
  −10 × (70 − 90) = +200. Fills sharing a timestamp are ordered by their
  position effects, as for operation boundaries. The cost stays known when
  those effects fix the order (from flat, buy 10 at 100 opening and sell 5 at
  110 closing leave 5 at 100) or when every effect-consistent order leaves the
  same cost; it is unknown, with the mark-path figure, only when they disagree
  (an add and a reduction of one operation at one timestamp, at different
  prices). A Paper minute bucket that both adds and removes stays unknown.
  Incomplete operations and missing opening entries have no remaining cost.
- **Native market (November 17, 2026, #90).** A mark counts only for the
  operation's own native market, as the snapshot path already requires. Mark
  contexts carry the venue's native ID by the fills' rule (RISEx `market_id`,
  Hyperliquid only for keys whose native name differs, such as `kPEPE`). A
  native partition takes only the mark with its own native ID, so a retired
  RISEx market shows unknown, never its successor's mark. A mark without a
  native ID names the market whose native ID is the canonical key, so when
  funding names a non-aliased Hyperliquid market natively (`BTC`, `xyz:GOLD`)
  and the fills resolve to that native partition, its mark still counts. A partition without
  a native ID (legacy fills, with no single native market named by the fills,
  snapshot or funding) takes only a mark that the venue also reports without
  a native ID; otherwise it is unknown. Paper operations have no native
  partition and use the canonical key's mark, the market they are simulated on.
- **Not part of history.** Marks are read after the cached aggregate, for the
  shown rows only. `version` does not hash them, so a moving price never flags
  Activity as changed. They are observations, not fills, and do not enter
  Review, sizing, Overview or Play results.
- **Play and journalling.** The Play line moves into the expanded row. It shows
  a linked Play's title as a link, "Journal this trade" for a closed,
  unassigned operation, or "Unassigned"/"Mixed". "Journal this trade" replaces
  that row's "Inspect retrospective eligibility", which opens the same preview,
  so the two never appear side by side. Other operations keep the inspection.

## November 17, 2026: incomplete position reads (#89)

A snapshot stored from an incomplete position read (`PositionsComplete` false; see the November 17 section of
`core-workspace-contract.md`) is not a current picture of the account's positions:

- It never anchors the walk. Operations of that account use the unanchored forward walk, as without a snapshot.
- It is never compared. The account gets the coverage notice "The latest position read was incomplete; positions are
  unknown and snapshot comparison is unavailable." and no disagreement is reported from it. Ambiguous-identity notices
  still apply.
- The snapshot path of unrealized P&L leaves open operations null, even when the read returned their position.
- A Play's funding proof does not use it to show a flat start.

Native identities its positions carry, their reported leverage and its observation time (the open end of a funding
window) are still used: those are facts about what the read returned, not claims about what it did not.

## November 20, 2026: read model (#108)

Activity pages, filters and counts are served from stored rows instead of the whole aggregate in memory. Nothing about
an operation changes: every stored figure is computed by the same `ActivityService.Aggregate`, and the rules above apply
unchanged.

- **One part per account.** The walk, comparison, funding attribution and leverage all partition by account, so each
  enabled real account's operations, its own coverage notices (history, snapshot, comparison and identity notices) and
  its unattributed funding depend on that account's facts alone. `activity_projection_accounts` keeps one part per
  account: what it was built from, its fill and operation counts, its contracts, those notices and that funding.
  `activity_operations` keeps what SQL counts, filters and orders its operations by (narrow rows, so a deep page sorts
  in memory), and `activity_operation_rows` what a page returns: the list row exactly as the version hashes it, and what
  the unrealized marks read beside it (the partition and the remaining cost basis).
- **When a part is current.** Deferred commit triggers move a per-account revision (`activity_account_revisions`) on
  the same changes that move the owner's execution revision (#107), once per transaction per account. A part is current
  while that revision, its observation key and its snapshot window hold. The observation key is issue #107's rebase rule,
  prefixed since #183 with the projection logic version (`ActivityProjection.LogicVersion`): the account's venue, history notice, enabled state and mode; whether it has a snapshot, its completeness and positions
  (market, native market, exact quantity, leverage); its funding coverage window, P&L basis and notice. The snapshot
  window is the interval in which the snapshot time passes no retained instant of the account (a fill, funding
  settlement, leverage observation, omission bound or funding coverage bound, widened by a millisecond).
- **Reads.** A page reads the scoped accounts' observations and parts in one repeatable-read snapshot, builds the
  parts that are missing (one account per transaction, its facts and revision read in one snapshot; an older build
  never replaces a newer one; since #182 a part that exists but is not current is rebuilt only if its claim is free,
  see below), and
  then counts, filters, orders and pages in SQL, in Activity's order (latest execution
  descending, then account ID and operation ID, both ordinal), then reads the page's rows by key. Account and portfolio
  filters become an account set from the same observation read. Forced-event rows, funding coverage notices and the
  list's order are assembled per read, as the aggregate assembles them. A read that keeps finding history changed under it falls back to the in-memory aggregate
  after three attempts.
- **Version.** The token is the aggregate's hash, computed from the stored rows in page order; it is remembered per
  exact set of account builds and funding attempt details, so another page, filter or a routine observation reads no
  operation again. Unrealized marks and Play titles are still read for the shown rows only, outside the version.
- **Monitor checks.** A check that changes no fill or other history moves no revision. When it moves only observation
  times, inside each snapshot window, it touches no stored row, and the next page rebuilds nothing. A check whose
  positions, completeness or funding coverage changed makes the worker rebuild that account only (#182); the check itself
  never writes the read model.
- **Coverage order.** An account's comparison notices are now listed in partition order (native or canonical market
  key, ordinal), and accounts' unattributed-funding counts in account order, instead of the unordered fill and funding
  reads' order, so each account's own part lists them as the aggregate over several accounts does. The version sorts
  coverage and is unaffected. Unattributed funding rows with the same time and source ID are ordered by ID.
- **Fallback and checks.** `Vessel:Activity:ReadModel` is `Projection` (default) or `Memory`, which keeps the in-memory
  aggregate (with #107's cache) for pages until `activity-verify` has passed on an installation's own data. The offline
  `activity-rebuild [--apply]` builds every owner's parts ahead of the first read (optional); `activity-verify` recomputes
  each owner's whole aggregate in memory and compares each stored operation, account part, the owner-wide version and
  coverage with it. See `deploy/README.md`.

### December 9, 2026: rebuilt by the worker (#182)

The worker rebuilds out-of-date parts ahead of reads; a read never waits for it.

- **Worker.** The monitor module's `ActivityRebuilder` sweeps every active owner once at start, then every
  `Vessel:Activity:RebuildInterval` (default 15 s), and early when an `activity.rebuild` notification arrives. It finds
  the enabled real accounts whose part is not current (revision, observation key or snapshot window, as above) and rebuilds
  each one. See [messaging and workers](messaging-and-workers.md#activity-rebuild-issue-182).
- **One builder per account.** A rebuild is one repeatable-read transaction whose first statement claims the account with
  `pg_try_advisory_xact_lock` on `vessel.activity-projection:{account}`: it never waits, so its snapshot is never older
  than the claim, and the claim ends with the transaction, also when the connection is lost. Another worker replica, API
  process or `activity-rebuild` skips the account or waits for it; two builders never write it at once. A builder whose
  snapshot predates a build that just committed fails on that build's row and leaves the account to the next sweep.
- **Incremental writes.** The account's part is still computed by the aggregate over all of the account's facts: its
  coverage notices, funding attribution and snapshot comparison are per account, and the revision does not record which
  contract changed, so recomputing less could not be shown equal. What is written is incremental: operations whose stored
  rows already equal the new build are left alone, changed ones are upserted by operation ID, vanished ones deleted, and the
  part's own row moves to a new build number. A part of another owner, or a change touching more than half of the
  account's operations, is replaced whole as before. An incremental rebuild stores exactly what a full rebuild stores
  (tests: a new fill on one contract, a new order, a new link and a removed link; and the two forced replacements).
- **Reads.** A read builds an account that has no part yet (a new account, or a database after the upgrade), waiting for
  another builder if one holds it. For a part that exists but is out of date it tries the same rebuild once without
  waiting, so the owner's own change (a linked order, a Play created from a row) shows on the next read even before the
  worker's sweep. Only when another builder holds the claim (the worker is building that account now) or the rebuild fails
  is the part served from its last build, with the coverage notice "Activity for this account is being updated with newer
  history or positions; the rows shown are from its last update. Reload in a moment." for that account, and the read sends
  `activity.rebuild` to wake the worker. The notice is added after the version is computed, so the version remains the
  hash of the rows served; it changes once the worker's build differs. A failed rebuild is logged with the account ID and
  exception type.
- **Failures.** The worker catches a failed build per account: it logs it, leaves the account to the next sweep and goes
  on with the owner's other accounts; the owner still counts as swept for the watchdog. A transient database error (an
  outage) fails the owner instead and is not progress.
- **Unchanged.** The in-memory fallback after three attempts that cannot settle, `Vessel:Activity:ReadModel=Memory`,
  `activity-rebuild` and `activity-verify`, and Paper Activity (never stored).

### December 9, 2026: summaries from the read model (#183)

Overview, the sizing fallback, Review's imported positions and an expanded row no longer aggregate an owner's whole
retained history. Their figures are unchanged (the recorded API fixtures are byte-identical, and tests compare every
Overview grouping, period and scope, sizing, Review's positions and every row's executions with the in-memory aggregate
on the golden journal and a synthetic journal with edge cases).

- **Stored columns.** `activity_operations` also keeps each operation's exit time and net result (an exact decimal
  string, summed as `numeric` and printed back through `ExactAmount`); `activity_operation_rows` keeps its exact entry
  notional (10^-56 units), the order keys (contract and external order ID) of its executions with each order's retained
  quantity across the account, and its fill IDs. Migration
  `20261209230000_ActivityOperationResults` adds them and marks every stored part out of date (revision -1), so the
  worker, a read or `activity-rebuild --apply` builds each account again; no fact changes.
- **Current parts only, never waiting.** These reads are financial totals and never use an out-of-date build. A part
  that is not current (never built or out of date) gets one rebuild attempt that does not wait, as a page's does. When
  another builder holds that account (the worker rebuilding it, as for every account right after the migration below) or
  the rebuild throws (a statement timeout, a deadlock, a projection error), the read returns at once, logs it, and the
  caller aggregates the scoped accounts in memory, as before the read model; an error is never a failed request. Pages,
  by contrast, serve the last build with a notice. After three attempts that cannot settle they fall back the same way.
- **Projection logic version.** `ActivityProjection.LogicVersion` is part of every part's observation key. Bump it in
  the same change whenever what a build stores for the same facts changes (a computed column, a list row's content, a
  rule of `ActivityService.Aggregate`): every stored part is then out of date and the worker or the next read rebuilds
  it, with no migration. A change that adds or drops columns still needs its migration.
- **Overview.** Per account and period, SQL counts the closed and incomplete operations placed by their exit (else their
  last execution), the closed ones whose exit or net result is unknown, the known ones, and the known ones holding an
  execution of an order with known missing executions, and sums the rest. The period's bounds are compared at
  PostgreSQL's microsecond precision. Coverage, snapshots and fill counts come from the parts and observations.
- **Missing executions in SQL.** `ExecutionIntegrity.MissingExecutions` is applied per candidate operation to its stored
  order keys: an order an import left an execution of out, or a filled order other than a position TP/SL whose size is
  unreported or larger than its retained executions (by the shared `OrderKey`). The retained quantity is stored with the
  key, since it moves only with the account's fills, which move its revision. An order's status, size and omission flag
  do not, so the order itself is read live, one unique-key lookup per key; no fill is read. On a synthetic journal of
  6,250 fills and 774 closed operations the Overview read and the closed-operation read take about 70 ms each, against
  about 150 ms for the in-memory aggregate alone; a first plan was quadratic on tables without statistics, which is why
  each order lookup is fenced (`OFFSET 0`) to use its whole key.
- **Sizing fallback and Review.** The closed operations with an exit time come from the stored rows with both rules
  (missing executions, allocated fills by `fill_ids && allocated`) applied in SQL; `SizingService.CompleteOperationsAsync`
  keeps the same candidate rule in Application.
- **Expanded row.** The operation is found by key in the account's current part (absent is 404 without any other
  read). Its executions come from an aggregate of the account's facts on the markets connected to its contract
  (`ActivitySlice`: the canonical contracts and native markets paired by any fill, funding settlement, leverage
  observation or snapshot position), with the account's observations and every omission marker. When that operation's
  list row differs from the stored one, the account's whole aggregate answers, as before.
- **Still in memory.** Paper (never stored), `Vessel:Activity:ReadModel=Memory`, a read that cannot settle, and a Play's
  funding proof, which reads its account's aggregate through #107's cache: its sole-exposure, identity and allocated-fill
  checks span the account's partitions and are fenced to the owner's facts revision, and a narrower read has not been
  shown equal for them. Sizing's Play record still reads every closed Play with its revisions and linked fills
  ([sizing](sizing-suggestions.md#bounded-reads-december-9-2026)).
