# Normalized execution facts

October 13 diary completion adds explicit manual facts in separate play-owned
records, never in imported order/fill tables. The ledger preserves submitted
decimal strings and correction history. Its normalized in-memory projection
reuses lifecycle/result validation while retaining manual provenance and
unknown-cost coverage. Whole-order retrospective linking never changes the
imported facts. See [the diary contract](diary-completion-contract.md).

October 5, 2026, slice S2 of the RISEx-first plan ([risex-integration.md](risex-integration.md)). Builds on the [venue registry](venue-registry.md) (S1). Behaviour for Hyperliquid is unchanged; stored Hyperliquid rows are converted once by a migration.

## Why

Matching, lifecycle and sizing used to read Hyperliquid's encoding directly: `"B"`/`"A"` for sides and `Direction` text starting with `"Close"` for reducing fills. RISEx (and later Lighter) report the same facts differently: RISEx uses `BUY`/`SELL` with a `position_side`, and its `realized_pnl` already has the fee taken off. Each adapter now translates into one vocabulary, and the business logic reads only that.

## Vocabulary (`Vessel.Domain.Workspace.ExecutionFacts`)

| Fact | Values | Meaning |
| --- | --- | --- |
| `Side` (fills and orders) | `buy`, `sell` | Direction of the execution or order. |
| `PositionEffect` (fills) | `open`, `close`, `flip`, `unknown` | Opened or increased, reduced or closed, or flipped the position. `unknown` when the venue's wording does not say; never guessed. |
| `FeeBasis` (fills) | `reported`, `standard-account-free` | The venue's fee amount, or zero because the account tier is fee-free (Lighter Standard). A fee-free basis with a non-zero fee is rejected. |
| `PnlBasis` (fills) | `gross`, `net-of-fee` | Closed PnL before fees (fee reported separately; Hyperliquid) or with the fee already taken off (RISEx). |

`Direction` keeps the venue's own wording for display.

## Rules

- **Adapters** translate. Hyperliquid: `B`→`buy`, `A`→`sell`; `dir` "Open Long/Short" → `open`, "Close Long/Short" → `close`, "Long > Short"/"Short > Long" → `flip`, anything else (liquidation or settlement wording) → `unknown`; closed PnL is `gross`, fees `reported`.
- **Validation:** `VenueFactChecks` rejects adapter output outside the vocabulary before anything is stored. Sync treats it as a venue failure (the account keeps its previous facts and reports a refresh error); an order read answers the usual 502.
- **Matcher:** plan levels carry `buy`/`sell`; a long entry buys and its exits sell. Retained fills must not contradict the assigned role. Entry links reject close/flip effects, and exit links reject open/flip effects. Owner linking uses the same compatibility rule.
- **Lifecycle:** unknown effect does not assert a contradiction, but a known flip cannot settle a Play without split attribution. Compatible exits must equal entries in valid chronology, with no known missing fixed-size filled-order executions or resting entry order, before closure. Review retains its stricter requirement for explicit open/close effects.
- **Sizing:** a Play's net result is the sum of closed PnL minus the listed nominal stablecoin fees of `gross` fills only. `net-of-fee` fills already include their fee, and a fee paid in another token on such a fill does not make the result incomplete.
- **Execution totals** report `closedPnlBasis`: `gross`, `net-of-fee` or `mixed`. The panel labels net-of-fee totals "after fees". Since October 19 they also carry the scored `venueNetUsd` and the Play-local result `local` (see below).

## Persistence

Migration `NormalizedExecutionFacts` adds `PositionEffect`, `FeeBasis` and `PnlBasis` to `imported_fills`, converts existing rows (`B`→`buy`, `A`→`sell`, effect from the stored direction; fees `reported`, PnL `gross`) and only then adds check constraints for all four columns and for `imported_orders.Side`. `Down` converts sides back before dropping the columns.

## Fill identity (December 9, 2026)

Issue #186. An imported fill is unique on `(OwnerId, AccountId,
NativeContractId, SourceFillId)`: the venue's trade ID on the venue-native
market within the account (migration `FillSourceIdentity`).
`NativeContractId` is a stored generated column,
`COALESCE("VenueContractId", "ContractId")`, and the store uses the same rule
(`FillIdentity`). The canonical `ContractId` is Vessel's derived reading of the
native market (for example Hyperliquid `kPEPE` → `1000PEPE`), so it is not part
of the identity. Under the earlier key `(…, ContractId, SourceFillId)`, a changed
native-to-canonical mapping imported the same trade again as a second fill.

The coalesce is the native market for every row ever stored. RISEx and Lighter
have set `VenueContractId` to the venue market ID on every fill since each
adapter's first commit (both added after the column, migration
`VenueContractIds`). Hyperliquid sets it to the native coin only when the
canonical name differs (`HyperliquidInstruments.Canonical`), and otherwise
`ContractId` is the native coin itself; migration
`HyperliquidCanonicalInstruments` set it on every row it remapped. So a stored
copy without a venue contract and a later report naming one compare as the same
market, and no stored fact is rewritten.

| Venue | Fill ID | Evidence for its scope | Key |
| --- | --- | --- | --- |
| Hyperliquid | `tid` | Exchange-wide trade ID. The adapter reads primary and builder perpetuals only (spot is out of scope), and Hyperliquid documents self-trade prevention, so one address never holds both sides of a trade. Repo evidence covers the scope filter; the self-trade rule is the venue's documentation. | Native coin and `tid` |
| Lighter, Robinhood Lighter | `trade_id` (exact string) | Exchange-wide trade ID read account-wide. A self-trade, the only row where one account holds both roles, is dropped by the adapter (`LighterReader.Account.cs`, `if (ask && bid)`). Each account index lives on one exchange. | Market ID and `trade_id` |
| RISEx | `id` | No evidence in the repo that the ID is unique across markets: orders reuse an ID across markets (`RisexOrderIdentityTests`), and a retired and a live market can share a canonical key. Uncertain, so the market stays in the key. | Market ID and `id` |
| Manual | — | Manual executions are Play-owned records, never `imported_fills`. | — |

The native market costs nothing for Hyperliquid and Lighter, whose trade IDs do
not repeat across markets, and keeps two RISEx fills with one `id` on two
markets as two facts instead of silently keeping one. Refresh and backfill load
the retained fills by trade ID and skip any report of a trade already stored
(`FillIdentity.SameTrade`): the same native market, or, where either copy states
no venue contract, the same canonical contract, so a venue contract newly stated
where none was is never a second fill. The unique index enforces the native-market
identity. A trade reported again under another canonical
contract on the same native market keeps its first copy and is a fill conflict
on `contract` (see below); it is never stored twice or rewritten. A venue that
renamed its own native market for past trades would import them again, as under
the earlier key; no supported venue is known to do so.

The migration refuses to run when a trade is already stored more than once on
one native market of an account (from past mapping changes). It names the count,
changes nothing, and leaves the repair to the owner (`deploy/README.md`,
"Duplicate imported fills"). Its rollback refuses, changing nothing, when one
trade ID is stored on two native markets that share a canonical contract, which
the earlier index cannot hold.

Issue #207: event capture claims a fill under the same identity
(`event_fills(owner_id, account_id, native_contract_id, source_fill_id)`,
migration `EventFillNativeIdentity`), so each of two RISEx fills with one `id`
on two markets that share a canonical contract gets its own `execution.filled`.
Before it, claims named the canonical contract and only the first was announced.
The migration keeps the earlier rows and claims, under its native market, every
stored copy of an already claimed trade whose order has a Linked or Dismissed
link: capture already tried to claim those, so the earlier key may have hidden
them, and claiming them keeps the upgrade from announcing a historical fill or
announcing one again. A Dismissed link may also be a declined suggestion; such an
order, if linked later, still announces nothing, as before the upgrade. A copy in
an order that was never linked (no link, or only a suggestion or a rejection)
stays unclaimed, so linking it later announces it like any fill after the
monitoring baseline. Copies the baseline claimed occurred before it and are never
announced either way.

## API

- `FillDto` (account activity) adds `positionEffect`, `feeBasis` and `pnlBasis`; `side` is `buy`/`sell`.
- Execution fills add `side`, `positionEffect` and `pnlBasis`; execution orders use `buy`/`sell`; totals add `closedPnlBasis`.
- October 13 integrity corrections add execution `issues`. Contradictory linked fills remain visible on their original links, but do not contribute to progress/P&L totals; the issues explain the exclusion.
- The browser validates these values and stops treating `A`/`B` as sides.

## Tests

`ExecutionFactsTests` (Hyperliquid mapping, vocabulary checks), the net-of-fee cases in `SizingTests`, `NormalizedExecutionFactsMigrationTests` (Postgres: conversion, constraints, no pending model changes) and the execution panel's net-of-fee label. Existing matcher, lifecycle and sizing tests run on the normalized values.

## Nominal stablecoin fee tokens (October 14, 2026)

`FeeToken` is still stored exactly as the venue reports it. Fee deduction checks it against the single Application list `NominalStablecoins` (USDC, USDG, USDT, USDT0, USDE, USDe and USDH; ordinal match, so `usdg` is not listed). Listed tokens count one-for-one in USD, without FX or depeg valuation; all other tokens leave gross-basis results unknown. Manual executions use the same list for their fee currency, and the frontend `features/plays/stablecoins.ts` mirrors it (a backend test checks they match).

## Reported fill leverage (October 18, 2026)

`VenueFill.Leverage` and `ImportedFill.Leverage` are an optional fact: the position leverage the venue reports on an execution, whole numbers 1–1000, null otherwise. Only RISEx reports it today; `VenueFactChecks` rejects other values. It is display evidence for Activity operations ([observed leverage](activity-operations.md#observed-leverage-october-18-2026)), never used by matching, lifecycle, Review or sizing.

## Derived results beside the facts (October 19, 2026)

Phase 0 item 0.3 ([contract](phase0-trust-correctness-contract.md#03-result-basis-receipt)).
Two derived results now sit beside the facts; neither changes a fact.

- **Venue net** (`PlayOutcomeCalculator.VenueNet`), the scored basis: Σ
  closed PnL less listed nominal stablecoin fees of `gross` fills only. The
  execution totals expose it as `venueNetUsd` over the fills they count
  (contradicting fills are left out), so far while the Play is open; null when
  a fee basis is missing or a gross-basis fee is in another token. Review and
  sizing score this basis only for a closed Play whose fills settle it, each
  with its own eligibility rules, and retrospective Plays are not in sizing.
  Whether the venue's execution P&L includes funding is unverified
  ([venue funding](venue-funding.md)). `PlayOutcomeCalculator.VenueGross`
  is the same basis before trading fees (closed PnL plus the listed fees
  already inside `net-of-fee` PnL; unknown for an unlisted one), kept exact,
  and feeds the fee-only-loss counts.
- **Play-local result** (`PlayLocalResult`): the Play's own fills, sell
  proceeds minus buy costs (direction × (exits − entries)) at exact
  quantity × price, less the fee of every linked fill whatever
  its `PnlBasis`, so each fee is charged once. It needs verified fees: a
  `FeeBasis`, a non-blank token, and a listed stablecoin or a zero fee. The
  totals expose it as `local` with `netUsd`, `basis`, `reason` and
  `signDiffers`. The Execution panel shows "Venue net" and "Play-local result"
  with a "Sign differs by basis" pill. Gates and reasons are in
  [Review's result bases](portfolio-review.md#result-bases-october-19-2026).

## Position risk context (October 21, 2026)

Phase 2, item 8a (see `phase2-risk-coverage-contract.md`). `VenuePosition` carries
the venue's own `LiquidationPrice` and `MarginMode` (`cross` or `isolated`). Both
are null when the venue reports none, and a reported zero price is null too. A
negative price is an invalid response, never unknown.
- **What each venue reports.**

  | Venue | Liquidation price | Margin mode |
  | --- | --- | --- |
  | Hyperliquid | `liquidationPx` | `leverage.type` |
  | Lighter | `liquidation_price` | `margin_mode` (0 cross, 1 isolated) |
  | RISEx | `liquidation_price` | `margin_mode` (0 cross, 1 isolated) |

  An unfamiliar mode value stays null. No venue reports a per-position
  maintenance requirement, so none is stored; Hyperliquid and RISEx report
  account totals only.
- **Where they are kept.**
  - The current snapshot (`account_positions`) always holds the latest
    report.
  - `account_risk_observations` keeps them when a position appears, when its
    quantity, entry price or margin mode changes, when an isolated position's
    liquidation price changes, or when its market has executions since the
    last observation, newly imported or already retained. History can arrive
    before the snapshot that observes a reopening, as for leverage.
  - A cross-margin liquidation price that only drifts with the account is not
    kept again.
  - Positions reporting neither field are skipped.
  - Account deletion removes the observations. Migration
    `20261021164349_RiskContext`, applied explicitly.
- **Where they show.**
  - Account detail lists each position's venue liquidation price and mode.
  - The Play execution read adds `venuePosition` and `riskAtFirstFill`. Both
    are limited to the Play's own position:
    - its direction;
    - the one native market its linked fills name (several make it unknown);
    - from its first entry fill to its last fill once it is flat;
    - an enabled account. A disabled account shows neither, as in the
      workspace.
  - `venuePosition` is the current one, and `riskAtFirstFill` is the first
    observation kept after the first entry fill.
  - The Execution panel shows each with the time it was read, for example
    "Venue liquidation 82.5 (cross) read … · first read after entry …".
    After the position is flat it keeps the first-read value ("Flat now").
  - These are the venue's figures, never mixed with the plan's isolated
    estimate.

## Fill conflicts (October 21, 2026)

Phase 2, item 14c (F-12, probe V10; see `phase2-risk-coverage-contract.md`).
A retained fill ID that a venue reports again with different venue facts keeps
its first stored copy, which is never overwritten. The report is recorded in
`fill_import_conflicts` (migration `20261021180627_FillImportConflicts`): one
row per fill, the names of the fields that differed, first and last seen, and a
report count. Neither value and no payload is stored.
- **Compared.** The canonical contract (issue #186: the fill identity uses
  the native market instead, so a remapped contract shows here), side, the
  adapter's wording of the venue's direction
  (Hyperliquid's `dir`, RISEx's position side), price, quantity, fee and its
  asset, closed P&L, time at stored precision, order ID and transaction. A
  venue contract or leverage counts only when both copies state one.
- **Not compared.** What Vessel derives: position effect and fee and P&L
  bases.
- **Within one read.** A changed later copy of a fill new in that read is
  compared with the copy stored from it (Sol round 1 on 14c). Adapters collapse
  only identical copies, so a changed one reaches the store.
- **Reading them.** `GET /api/accounts/{id}/import-conflicts` returns the count
  and the latest 50 for an enabled real account; a disabled account returns
  none, and a paper request gets 409. Account detail shows them only when
  there are some. Account deletion removes them, and they cascade with their
  fill.

## Omission markers and forced events (October 22, 2026)

Phase 2, item 7a of the [risk and coverage contract](phase2-risk-coverage-contract.md), decision 11.
- **Markers.** Every in-scope row an import leaves out leaves a durable marker in
  `execution_omissions` (migration `ExecutionOmissions`): its native trade ID,
  kind, plain reason, canonical and native market, native order ID and time. It
  carries no money.
  - The kinds are `forced`, `fee` (Lighter fee-bearing or unverified fee, or
    a RISEx negative fee), `missing-pnl` (a Lighter close or flip, or any RISEx
    trade, without reported realized P&L), `unrecognized-market` (a
    Hyperliquid or RISEx market the catalogue does not list, so its canonical
    contract is null) and `unrecognized-row` (a well-formed row with a value
    Vessel does not recognize; see below).
  - Markers are deduplicated by kind and trade ID. A row seen again only moves
    its last-seen time; a later read that no longer returns it erases nothing.
  - Without a reported time, the marker records the read's window instead:
    from its oldest raw fill to when the read was recorded, which can be after
    its snapshot (Lighter reads its trades later). A time reported later fills
    it in.
  - A Hyperliquid row on an unlisted primary market needs its trade ID, like
    any in-scope fill: without one the read fails rather than count an
    omission it cannot mark.
  - Every import writes them: Refresh, checks and backfill pages.
- **Known missing executions.** A marker naming an order marks that retained
  order `ExecutionsOmitted`, whether the marker or the order arrived first.
  `ExecutionOmission.Names` applies the order identity rule: on a recognized
  market, the same canonical contract and venue order ID, with native markets
  agreeing when both are known; on a market Vessel does not recognize, the
  order on that native market; with no market at all, every order with that ID.
  A marker naming a known order on another native market fails the import
  closed, as an order reported on another market does, and saves nothing. The
  shared rule (`ExecutionIntegrity.MissingExecutions`) then treats the order as
  missing executions whatever its status, so its Play can neither settle nor be
  scored, everywhere the rule is used. A later read never clears it. The scored
  basis is unchanged.
- **Forced events.** Lighter liquidations, deleverages and market settlements
  are also kept in `imported_forced_events`: kind, the account's side, quantity,
  price when reported, time, native trade, market and order IDs, an exclusion
  reason, and nullable money. Lighter reports fee rates, not amounts, so the
  fee stays null; an unreported P&L stays null, never zero. They are never
  fills, links or scored results. Ordinary fee-bearing trades stay omitted as
  before; the Standard-account fee policy is unchanged.
- **RISEx D-22.** A trade with an empty `realized_pnl` is set aside once its
  other fields validate, with a counted reason ("Omitted executions: 1 without
  reported P&L.") and a marker keeping its order. The rest of the read
  applies; before, the whole read failed. It is never zero.
- Deleting an account deletes its markers and forced events. Activity becoming
  gap-aware with them is item 7b.

## Row-level and response-level failures (November 17, 2026)

Issue #118. One unrecognized row used to fail an account's whole import, and
kept failing it while the row stayed in the venue's newest window. Adapters now
separate two cases:
- **Response-level: the read fails, as before.** Wrong JSON shape or types,
  duplicate keys, a row without a usable native identity or time, a number a
  decimal cannot hold exactly, and anything else the strict helpers in
  `Venues/Common` reject. A row is validated in full before it can count as
  row-level, so a malformed field still fails the read.
- **Row-level: the row is left out with a marker.** A well-formed row with its
  native identity, time and contract whose enum-like value Vessel does not
  recognize, or whose fee has a sign Vessel does not support:
  - a Lighter trade `type` other than `trade`, `liquidation`, `deleverage`
    and `market-settlement` (`unrecognized-row`, "unrecognized trade type");
  - a Hyperliquid fill `side` other than `A` or `B` (`unrecognized-row`,
    "unrecognized side"); an unknown `dir` already imports with an unknown
    position effect, as before;
  - a RISEx `side` or `position_side` other than `BUY` or `SELL`
    (`unrecognized-row`), or a negative `fee` such as a maker rebate (`fee`,
    "negative fee").
- **What the marker does.** It carries the native trade ID, kind, canonical and
  native market, order and time, and counts in `OmittedExecutions`. It goes
  through the same store, deduplication and order rule as every other marker,
  so the order it names has known missing executions and the operation it lies
  in is incomplete for Activity, Review, Sizing, Overview and the monitor. No
  side, fee or P&L is guessed, and the row is never imported as a fill.
- **Notices.** Lighter's one counted sentence adds "N of an unrecognized
  type"; RISEx's adds "N with a negative fee" and "N with an unrecognized
  side". Hyperliquid has no omission sentence and counts them only.
- **Migration `UnrecognizedRowOmissions`.** It adds the kind to the check
  constraint and widens `accounts.HistoryNotice` from 1,000 to 1,200
  characters. Lighter's worst-case combined notice was already 997 characters,
  so the extra count would not fit. Its down migration refuses to run once
  such markers or a longer notice exist.
