# Venue registry and capabilities

October 5, 2026, slice S1 of the RISEx-first plan ([risex-integration.md](risex-integration.md)). Behaviour for Hyperliquid and manual accounts is unchanged. This is the seam through which every further venue (RISEx, then Lighter) plugs in.

## Contract

**Application** (`Vessel.Application.Venues`):

- `VenueDescriptor(Id, Name, Status, Source, Capabilities, QuoteAsset?, TradeUrlTemplate?)` describes a venue. `Source` is how an account is identified: `evm-address` or `none` (manual and planned venues). `TradeUrlTemplate` contains an `{instrument}` placeholder.
- `VenueCapabilities(Sync, Instruments, Orders, Candles, MarketContext, Stream, StablecoinWallet)`, with optional `AccountDiscovery`, `ReadOnlyCredential`, `ManualExecutions`, `CurrentOrderBook` and `FillHistory` (Phase 2, item 6b: executions by time window, for a gap backfill; Hyperliquid only). Use cases and the browser check these, never a venue name.
- `IVenueRegistry` returns a venue's descriptor and its adapters: `Reader`, `Orders`, `Candles`, `MarketContext`, `Stream`. A missing adapter means the venue does not offer that capability. Each service turns that into its own safe error (502 or 503, with the same messages as before). When one venue has several registrations of a port, the last wins, as with a single injected service.
- `WorkspaceService`, `CandleService`, `MarketContextService`, `MarketStreamService` and the Play execution services (`PlayExecutionQueries`, `ExecutionReconciler`) resolve adapters through the registry. No `"hyperliquid"` literal remains in `Vessel.Application` except the two Hyperliquid-specific notices and comments scheduled for slice S3 (candle limit text and the matcher's price rule).

**Infrastructure:** each venue module registers its `VenueDescriptor` and adapters in `DependencyInjection`. Hyperliquid owns `HyperliquidPerpetualReader.Descriptor`; the manual venue is `VenueDescriptor.Manual`. `IVenueRegistry` is scoped.

## API: `GET /api/system`

`venues` is built from the registry, then the named-but-unbuilt venues (Quantfury `candidate`) that have no adapter, with manual last. Since October 14, 2026 the stale planned Lighter entry is gone: `lighter` and `lighter-rh` are registered venues.

```json
{ "id": "hyperliquid", "name": "Hyperliquid", "status": "read-only", "source": "evm-address",
  "capabilities": { "sync": true, "instruments": true, "orders": true, "candles": true,
                    "marketContext": true, "stream": true, "stablecoinWallet": true,
                    "accountDiscovery": false, "readOnlyCredential": false, "manualExecutions": false,
                    "currentOrderBook": true },
  "quoteAsset": "USDC", "tradeUrlTemplate": "https://app.hyperliquid.xyz/trade/{instrument}", "logo": "hyperliquid" }
```

`logo` is an optional key from the fixed backend set `VenueLogos` (`hyperliquid`, `lighter`, `lighter-rh`, `risex`, `manual`). `VenueRegistry` refuses to build when a registered descriptor uses any other key, so an unknown key fails at the first registry use rather than reaching the browser. Planned venues have no logo (`null`). The browser maps the key to a bundled same-origin asset (`venue-logos.ts`, kept in step like portfolio icons) and falls back to a generic icon.

Planned venues report every capability `false`. The browser accepts any number of venues as long as each states its capabilities, IDs are unique, `manual` is present and trade links are `https://` with an `{instrument}` placeholder.

## Current order book (October 19, 2026)

Phase 0 item 0.4c (review defect D-09, the owner chose the label). `CurrentOrderBook` says whether the venue's order reader returns the current open order book: open rows observed with the read, and an `OpenOrdersComplete` that means something. It defaults to false, so a venue opts in. Hyperliquid and both Lighter instances say true. RISEx says false: its reader reads bounded order history and TP/SL records, not `/v1/orders/open`.

Without it, the monitor:
- records protection coverage as **unsupported: current book not read** (reason `current-book-not-read`);
- does not run the book-dependent checks (missing, short and cancelled stops, excess exits, orphaned exits and entries, level drift). They are undecidable by design, never missing evidence;
- does not degrade a run because the order read is incomplete. Other degradation reasons (a gap, omitted executions, partial positions, an order-read failure) still apply.

The browser reads the same flag (`capabilities.currentOrderBook`, optional; `Venues.readsCurrentBook` is false only when an order-reading venue states false) and says that those checks do not run there. Exit and entry watches are unchanged: a reported terminal order still ends a watch, and absence still needs a complete current read. See the [monitor plan](play-monitor-plan.md#stop-coverage).

## Incremental refresh (#184, December 9, 2026)

`IPerpetualVenueReader.ReadAsync(account, fillsFromUtc, ct)` is the monitor's account read (Check and Refresh). The
monitor passes the continuity boundary (the newer of its fill watermark and the newest retained fill) minus
`Vessel:Monitor:FillReadOverlap` (default ten minutes, validated from ten minutes to thirty days, wider than the
adapters' five-minute future-time allowance). It passes null, the full newest-window read, for a first import, while a
history gap is open, and while a recent omission marker may still be imported (below). The default implementation
ignores the start, so an adapter without a time-window read keeps its full read.

| Venue | With a start | Falls back to the full read |
| --- | --- | --- |
| Hyperliquid | `userFillsByTime` from the start to now | when the window returns 2,000 rows; `userFills` is then read and judged as before |
| RISEx | one `/v1/trade-history` page with `start_time` and the usual `end_time` cut | when that page has a next page or 1,000 rows; the two newest-window pages are then read without `start_time` |
| Lighter | trade pages (newest first) stop once a page reaches back before the start | when the rows cannot be shown to run newest first, or the start is not reached within the page budget |

A window read below its bound reports `FillHistoryTruncated` false and its oldest raw row, so the existing continuity
rule records coverage from the boundary and never a gap. Lighter's early stop leaves a page unread, so it stays
truncated, but its oldest row is before the start and the boundary, so no gap is recorded; it adds no page-limit notice.
A fallback returns exactly the full read: the same truncation, boundary, history notice and omission markers. Fills the
window re-reads inside the overlap are deduplicated by the store's fill identity, as on any repeated read.

**Anchor check.** The window starts before the continuity boundary, so a venue that honours the start returns the newest
stored fill again. The monitor trusts a window read only when it does: its oldest raw row is at or before the boundary,
and the newest retained fill, when it lies inside the window, is among its fills or omissions by source fill ID. A read
that fails the check (nothing back, or only rows after the start, as a venue ignoring or misreading `start_time` would
return) is replaced in the same run by the full newest-window read, and the run logs a warning
(`WindowReadUnanchored`, request, trigger and account only). That full read is then judged by the usual continuity rule:
capped past the boundary it records a gap, below its cap it records coverage, as before #184. A read whose continuity is
unknown (`FillHistoryTruncated` null) or that already shows a gap records no false coverage and is kept. RISEx's
`start_time` on `/v1/trade-history` is not verified live (it is ignored on candles); this check is what keeps a misread
start from losing fills silently.

**Omitted rows.** The full read re-read a set-aside row on every check, so a row the venue fixed later (RISEx D-22 empty
`realized_pnl`, a Lighter fee fact, a market added to the catalogue later) was imported once it parsed. The monitor keeps
the full read while the account has an omission marker first recorded within `Vessel:Monitor:OmissionRereadPeriod`
(default three days, validated from one hour to thirty days) that may still be imported: not venue-forced (a liquidation,
deleverage or settlement never becomes a fill) and with no retained fill carrying its source ID. A marker resolves as soon
as a read imports its row, and windows resume on the next check. Markers are never deleted (only with the account), so
the period, counted from `FirstSeenAtUtc`, is what ages them out of this rule. The period is counted from first record
rather than from the row's own time because an omitted row's time can be unknown, and it bounds the extra cost per
marker regardless of the venue's clock.

Steady-state cost: an account with no new omissions reads windows. An account whose trades are omitted for a lasting
reason (Lighter fee-bearing trades on a non-zero fee tier, RISEx negative fees, unrecognized rows) reads the full window
for three days after each such trade, which is the cost every check had before #184; it returns to windows three days
after its last one. Forced markers never cost a full read.

**Remaining risk.** A fill the venue publishes more than `FillReadOverlap` after its own timestamp, older than the
newest stored fill by more than the overlap, is outside every later window and is read only by a later full read (a
first import, an open gap, a recent omission or an anchor-check failure). The anchor check cannot see it, since the
anchor is returned. Raise the overlap on a venue known to publish late; nothing currently forces a periodic full read.

The account read also keeps the shared catalogue cache (60 seconds) instead of forcing a reload. It reloads the
catalogue once, before parsing, only when the cached copy was not loaded by this read and a position or fill names a
market the copy does not list (Hyperliquid: a primary contract; RISEx and Lighter: a market ID that is neither listed
nor known as out of scope or spot). A failed reload fails the read; stale mappings are never used for an unknown
market. Hyperliquid's `spotMeta` stablecoin metadata is cached for five minutes beside the catalogue. Order, funding
and fill-history reads still force a catalogue reload.

## Request budget (#185, December 9, 2026)

Every request an adapter sends goes through `BoundedJsonHttp.SendAsync(request, weight, …)`, which first takes the
endpoint's weight from the venue's shared bucket in PostgreSQL (`VenueRequestBudget`; settings and mechanics in
[messaging and workers](messaging-and-workers.md#vesselvenuebudget-venuebudgetoptions-trk-185)). Each module registers a
`VenueRequestLimit` with its default and declares its weights:

| Venue | Documented limit | Default per minute | Weights |
| --- | --- | --- | --- |
| Hyperliquid | 1,200 weight per minute per IP ([hyperliquid-capabilities-research.md](hyperliquid-capabilities-research.md#limits-and-execution-evidence)) | 780 | `clearinghouseState`, `spotClearinghouseState` 2; every other `/info` type 20; `userFills`, `userFillsByTime`, `historicalOrders`, `userFunding` add 1 per 20 returned items and `candleSnapshot` 1 per 60, charged to the bucket as soon as the response arrives (`HyperliquidRequestWeights`) |
| RISEx | 500 requests per 10 seconds per IP ([risex-integration.md](risex-integration.md)) | 720 | every request 1 |
| Lighter, Lighter · Robinhood | 60 requests per rolling minute, unweighted, on a standard account ([lighter-integration.md](lighter-integration.md#rate-limits)) | 38 each | every request 1 |

The bucket holds 30 seconds of the per-minute weight, so the weight taken before requests in the worst rolling minute is
1.5 times the default (Hyperliquid 1,170, Lighter 57) and in the worst ten seconds two thirds of it (RISEx 480).
Hyperliquid's size weight is known only after a response and may take the bucket below zero, so a minute with large pages
can exceed 1,170 by their size weight (up to 100 per 2,000-fill page) until later requests have waited it back. A 429 from any port stores the venue's
`Retry-After` deadline, clamped to one hour, for every port and replica. The budget replaced Lighter's per-process gate of
two concurrent reads. A new venue registers its limit beside its descriptor; without one it has no bucket.

## Behaviour that follows from the descriptor

- **Creating an account:** the venue must be registered (`Choose manual, hyperliquid or … .` otherwise). A venue with an `evm-address` source requires a 42-character hexadecimal address, with the venue's name in the message.
- **Refreshing:** needs `Sync`; otherwise `Only <sync venues> accounts can be refreshed.` A registered `Sync` venue without an adapter answers 503.
- **Order tracking:** a Play is tracked only when its account's venue has `Orders`.
- **Frontend:** account rows, the sync button, wallet panels, the account dialog (venue list, address field), the instrument catalogue, trade links and instrument labels read `useVenues()`. `VenuesProvider` is mounted by `ApplicationShell`; components outside it see no venues.

## Adding a venue

1. Implement the ports it supports in `Infrastructure/Venues/<Venue>/` and expose a `Descriptor`.
2. Register the descriptor and adapters in `DependencyInjection`. Read the host from `VenueHostOptions` (`Vessel:Venues:<Section>`), never a literal: add a section with today's host as its default and let `VenueHostValidation` cover it.
3. If it has a logo, add the key to `VenueLogos` and the frontend `venue-logos.ts` together.
4. Nothing else in Application or the frontend should need to name the venue. If it does, generalize that code first.

## Hosts and several instances of one module

Venue hosts are configuration under `Vessel:Venues` (`Hyperliquid:BaseUrl`, `Hyperliquid:StreamUrl`, `Risex:BaseUrl`, `Lighter:BaseUrl`, `LighterRh:BaseUrl`), defaulting to the production hosts in `appsettings.json` and `VenueHostOptions`. `ValidateOnStart` requires absolute `https://` origins for REST (adapters send absolute request paths, so a base path would be silently dropped) and `wss://` for streams, with no user info, query or fragment; an origin without a trailing slash is normalized. Failures name the key, never the value. Tests override hosts through ordinary configuration. Operator settings are in [deploy/README.md](../../deploy/README.md#optional-venue-hosts).

One module may register several venues. The Lighter module registers one instance per `LighterExchange` (`lighter`, `lighter-rh`): each has its own descriptor, named `HttpClient`, keyed catalogue cache, keyed scoped reader and request budget, and registers each port once, so the registry and the `SingleOrDefault(v => v.VenueId == …)` lookups for discovery and credential verification find exactly one adapter per venue ID. See [robinhood-lighter-integration.md](robinhood-lighter-integration.md#implementation-state).

## Tests

`MonitorCoverageTests` pins which descriptors read the current book and the monitor behaviour without it. `VenueRegistryTests` covers lookup (including last-wins), a fake second venue through create, catalogue and sync rules, capability-driven order tracking, the metadata order and logo-key validation. `ApiTests` checks the contract shape, including `logo` and the `lighter-rh` descriptor. `LighterRobinhoodTests` covers host validation, configured hosts per named client and one registration per Lighter instance. Frontend `venues.test.tsx` and `system.test.ts` cover lookups and contract validation. Tests that need venues in the browser tree use `@/test/render`.
