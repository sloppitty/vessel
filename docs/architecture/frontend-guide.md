# Frontend guide

Start here if you are new to the Vessel frontend. This guide explains how the code is organised, what each module does, who owns which state and which rules hold everywhere. It describes the code as of October 18, 2026 (including D1 multi-user identity). The contract documents in this folder hold the detailed rules for each feature. Where this guide and the code disagree, the code wins; please fix the guide.

Read [`CONTEXT.md`](../../CONTEXT.md) first for the product vocabulary (Play, Plan, Order link, Fill, Portfolio, Account and so on). The [backend guide](backend-guide.md) explains the API this client talks to. Improvement work is tracked in [`frontend-review.md`](frontend-review.md).

## What the frontend is

A single-page React 19 application built with Vite 8 and TypeScript 6, styled with Tailwind 4 plus hand-written CSS, using Radix primitives (through editable shadcn-style components) and Lightweight Charts 5 for candles. There is no router, global state library or form library: hash navigation and React state cover everything.

It talks to one same-origin API (`/api`, proxied by Vite in development and by nginx in the release image). It:

- signs in with an Ethereum wallet (the only sign-in since October 25, 2026) and uses a same-origin HttpOnly session cookie;
- shows Overview, Plays, Review, Portfolios, Accounts, Activity, Notifications and Settings;
- edits Plays as an in-memory draft and saves them through the API;
- draws venue candles with planned levels, drawings and indicators, and captures the chart as evidence;
- asks the wallet to sign identity messages only; never sends orders, signs venue requests or treats a price touch as a fill.

## Layout

```text
frontend/
  index.html                 the app
  vite.config.ts             dev proxy for /api and /health, Vitest settings
  eslint.config.js           TypeScript, React hooks and refresh rules, zero warnings
  Dockerfile, nginx.conf.template, static-security.conf, 19-trusted-proxy.sh   release image
  src/
    main.tsx                 applies the stored theme, then renders WorkspacePage
    styles.css               Tailwind entry, Graphite fallback tokens, base styles
    pages/WorkspacePage.tsx  SignInGate around ApplicationShell
    api/                     typed requests, runtime guards and safe errors (one file per API area)
    features/
      identity/              wallet sign-in, profile, linked wallets and sessions
      workspace/             the shell, Overview, Portfolios, Accounts, Activity and their dialogs
      plays/                 the Plays list and editor: draft, plan maths, chart integration, journal, evidence, execution
      market/                candle cache, candle/market-context/live-stream hooks, chart preferences
      review/                the Review page
      settings/              appearance: themes, customizer, theme builder
    components/
      chart/                 renderer-neutral chart, Lightweight Charts adapter, drawings, indicators, chart chrome
      notifications/         popup notification stack
      ui/                    Button, Input, Dialog, Tabs (shadcn-derived, MIT notice kept)
    lib/                     exact decimal helpers, cross-feature formatters, cn() for class names
    test/                    Vitest setup, render helper, fakeWorkspaceApi and shared fixtures
```

Dependencies point downward: `features` use `components`, `api` and `lib`;
`components` does not import `features`; `api` imports neither `features` nor
`components`. `src/test/architecture.test.ts` checks those boundaries and
synchronous import cycles. Shared contract types and values live in leaf API
modules, rather than feature components.

## How the application starts

1. `WorkspacePage` fetches public `/api/auth/config?origin=…` (registration
   policy and an origin hint).
2. It mounts `SignInGate`: probe a session, or show `SignInScreen` and
   discover EIP-6963 providers (500 ms fallback to `window.ethereum`). Provider
   metadata is untrusted; only account access and `personal_sign` are called.
   Only a bounded 65-byte EOA signature goes to the API; oversized `0x` answers
   are classified unsupported without scanning. WalletConnect is absent.
3. A valid cookie/session creates the session-bound `WorkspaceApi` and shell.
   An unknown address follows verify → invitation registration → create journal.
   Profile, linked wallets, step-up and sessions live in `features/identity`.

A session is both a user and a **generation**. A new same-user session aborts
old-generation requests, reissues reads under the current generation and never
replays a stale write (it may already have committed). Stale responses, errors,
streams and side effects cannot publish. A terminal session lifetime aborts all
work; pending/later session calls deliberately **never settle**, while streams
settle quietly. No request retries, stream reopens, toast or reload callbacks
may escape after teardown; this prevents abandoned hooks from reporting errors.

Wallet 401 forces teardown without the unsaved-work prompt: set the one-shot
session-ended notice and landing flag, clear shell exit state, then
`location.replace`. The landing flag skips the next cookie probe, avoiding an
invalid-cookie reload loop. A step-up-required 403 opens the linked-wallet
confirmation and retries once; suspension has its own screen; other 403s stay
local. Voluntary sign-out keeps the unsaved-work confirmation, then sends the
expected session ID and reloads. A session-changed 409 reloads without a false
sign-out broadcast. API replacement/disconnect aborts shell refreshes, chart
requests, draft work and owned probe attempts; cancellation is not a failure.

`BroadcastChannel("vessel-session")` announces only user/session IDs. A matching
sign-out ends that session; another user's sign-in reloads **before** adopting
state and shows a one-shot notice (also after successful reload). Same-user
sign-in advances the generation. No token or cookie enters browser storage.

### Preference scope

Wallet preferences use `vessel:u:{userId}:appearance` and
`vessel:u:{userId}:chart.preferences.v1`. `vessel:device:theme` contains only a
built-in theme ID; `vessel:device:last-wallet` remembers provider rdns, not a
trusted identity. Only the configured legacy owner's session has
`adoptsLegacyPreferences`: copy each old key only when its user key is absent,
then remove the old key. The in-memory stores switch keys after sign-in, and
user changes always reload. Theme and chart settings are not journal/financial
data.

## Notifications and user sessions

`useInAppNotifications` and every notification API call use the current session
transport (`X-Vessel-User`, cookie, generation/terminal-session rules), never a
client captured before sign-in. Preferences, page rows, feed cursors, unread counts and
popup claims belong to the authenticated owner. The server's owner-scoped claim
is the authoritative "shown once" marker across tabs/reloads; never persist a
device-global marker. User change reloads before adopting another journal's state.
Suspension ends the session, while the worker acknowledges that owner's live
events without creating notifications; operators cannot inspect another feed.

The head's `workerOnline` is **deployment** health from `NotificationWorkerState`
(`server_notification_heartbeats`), not the signed-in user's activity and not the
monitor's heartbeat. `20261018120000_ServerNotificationState` drops/replaces the
old owner-heartbeat table; all hosts stop before upgrading. It follows the renamed
`20261018100000_ServerEventSubscriptions` and `20261018110000_ServerMonitorState`
after the separate identity bundle. See [upgrade order](../../deploy/README.md#multi-user-wallet-sign-in-this-delivery).
The test button uses `/api/notifications/test`: **6 requests/minute/user/API-process**,
plus the stored owner cooldown; honor 429/`Retry-After`, do not retry automatically.

## Routing and the shell

`useHashPage` owns the current hash page and navigation listener for
`#overview`, `#plays`, `#review`, `#portfolios`, `#accounts`, `#activity` and
`#settings`. Unknown hashes fall back to Overview. There is no router library;
account detail remains shell state on the Accounts page, not a URL.

The shell owns:

- **Navigation**: the sidebar (collapsible to a 78-pixel rail on desktop, a focus-trapped drawer at 800 pixels and below), the page heading and its actions.
- **Workspace data**: the `Overview` document (portfolios, accounts, totals), reloaded after every change through `reload()`. The shell keeps reload generations by read area (`overview`, `monitor`, `plays`, `activity`, `review`), account and Play (`features/workspace/invalidation.ts`). `reload()` (the owner's Reload and every finished change) moves all of them. A monitor event moves only the areas its type can change, for its account and Play (`eventScope`); an unknown type, a stream reset, a missed window or an unknown head still reloads everything. The stream hook collects events for one second and reloads once for all of them (`reloadCoalesce`), so an import of many fills reloads at most once a second. Pages receive the generation of their area and scope as `reloadGeneration` (Overview gets one per area as `reloadKeys`; the Plays editor gets its open Play's as `playGeneration`) and refetch their own data when it changes.
- **Account refresh**: `useAccountRefresh` exposes `sync(id)` and `refreshAll()`. They share one abortable session, show progress and report failures as one notification.
- **Dialogs**: create and manage portfolio or account.
- **Shell memory** (see [State ownership](#state-ownership)).

`OverviewPage`, `PortfoliosPage` and `SettingsPage` keep page bodies outside the
shell. Management dialogs report typed `ManagementEvent` values; the shell
clears selections using the event kind and IDs, never by parsing notification
text.

Plays, Review and Settings load through `lazyPage` and `Suspense`. After the
first Plays visit, its healthy component stays mounted while hidden. This
preserves local work owners as well as the shell-owned draft. Replacing the API
starts a new Plays lifetime.

Page error boundaries isolate render failures from the shell and offer Try
again. A rejected page import uses a different fallback with an explicit reload
action, not a misleading retry. Browser module failures may stay cached for
the document's lifetime. The fallback preserves other pages and tells the
owner to save accessible work first. Nothing reloads automatically or stores
the draft to recover it. The root boundary is only a last resort; it cannot
preserve a shell that has itself failed.

## The API client

`api/workspace.ts` defines the `WorkspaceApi` interface and `createWorkspaceApi(credentials)`, which returns an object of methods closing over the selected transport credentials. Feature code only ever calls these methods.

`api/request.ts` implements the shared transport through `createApiCall`.
`ApiCredentials` has exactly two kinds: `session` (same-origin cookies plus
`X-Vessel-User`, generation/lifetime) and `public` (auth config/challenge/verify/
register and the session probe, with `X-Vessel-Request: 1` on unsafe public
writes). Both provide Origin on unsafe requests even under `no-referrer`; never
put credentials in URLs.
JSON, bodyless DELETE, multipart evidence and SSE share the same auth transport.
Endpoints supply their timeout, response decoder or guard, and error-message
options. `getSystem` uses the same transport. API events notify the candle cache
of unauthorized responses and removed or disabled accounts without importing the
cache into the API layer.

Ordinary JSON requests:

- send `X-Vessel-User`, `credentials: 'same-origin'`, `referrerPolicy: 'same-origin'`, `redirect: 'error'` and `cache: 'no-store'`;
- combine the caller's `AbortSignal` with a timeout (10 to 60 seconds depending on the endpoint);
- turn network failures, timeouts and caller aborts into `ApiError('unavailable', …)`, so callers check `signal.aborted` before showing an error;
- map HTTP failures to safe messages: 401/403 follow the session lifecycle above (a session-ending answer also clears the candle cache); 400, 409, 413 and 415 may show the server's Problem Details `detail` (at most 500 characters); 502, 503 and 404 use fixed texts; 5xx adds `Reference: <trace id>` only when `X-Correlation-ID` is 32 hex characters;
- parse JSON and run a **runtime guard** before returning. A body that fails its guard is an `ApiError('invalid-response')`.

Binary and streaming requests differ. `evidenceImage` returns a `Blob`, not a
guarded JSON document. `marketStream` validates individual SSE events. Its
25-second connection timeout ends when response headers arrive, so an established
stream has no overall timeout. Caller cancellation ends the stream without
reporting an error. Endpoints without a response body also skip JSON parsing.

`ApiError` in `api/errors.ts` carries a `kind` (`missing-token`, `unauthorized`,
`unavailable`, `invalid-response`, `http`), the message to show and the status.
`errorMessage(cause, fallback)` returns that safe message or the caller's fixed
fallback, never an arbitrary exception message.

| File | Covers |
| --- | --- |
| `system.ts` | `/api/system`, venue descriptors and capability validation |
| `request.ts`, `errors.ts`, `events.ts` | shared transport, safe errors and per-client cache-invalidation events |
| `guards.ts` | named primitives for text, decimal, date and collection validation |
| `fills.ts`, `markup.ts` | shared imported-fill and image-markup contracts and guards |
| `candles.ts`, `portfolio-icons.ts` | shared interval and portfolio-icon keys without UI dependencies |
| `venues.ts` | `Venues` lookups and `VenuesProvider`/`useVenues()` |
| `venue-logos.ts` | Fixed logo-key type, allowlist and guard shared with the UI |
| `workspace.ts` | the client, portfolios, accounts, snapshots, fills, instruments, candles, market context, the live stream, account sync |
| `account-access.ts` | Lighter discovery and read-only token metadata, token transport rules and messages |
| `plays.ts` | Play documents, plans, history, status changes, evidence, execution and order links |
| `diary.ts` | manual executions and the request ID generator |
| `retrospective.ts` | retrospective preview and creation |
| `activity.ts` | Activity operations |
| `overview-summary.ts` | the scoped Overview summary |
| `review.ts` | Review report and exclusions |
| `sizing.ts` | sizing record, exposure and limits |
| `sse.ts` | an incremental, bounded server-sent-events parser |

Venue descriptors may carry a bundled logo key. Unknown or malformed keys are
dropped, so the UI uses its generic icon without rejecting an otherwise valid
venue. `components/venues/venue-logos.ts` maps accepted keys to local SVG assets
or an icon; API code never imports that component module. Venue quote-unit
lookups also come from descriptors, including USDG for Lighter on Robinhood.

**Guards** are hand-written to mirror the C# DTOs: exact decimal strings by regular expression, GUIDs, ISO dates, counts, enumerations, length limits and cross-field invariants (for example an Overview summary's totals must match its rows). `guards.ts` names the differing acceptance profiles, including plain and diary decimals and ISO and strict UTC timestamps. Endpoint guards choose the profile required by their contract. The API and web images ship together, so there are no fallbacks for older servers, and every `WorkspaceApi` member is required: code calls it without checking that it exists. When a backend DTO changes, update the TypeScript type, its guard and the fixtures in `src/test/` together.

**The live stream** (`marketStream`) uses the shared `fetch` transport (same-origin session), never `EventSource` and never a credential in the URL. `SseParser` handles split chunks and bounds memory; each event is validated with the same candle and context guards as the REST endpoints.

## Feature modules

| Module | Entry points | What it does | Contract |
| --- | --- | --- | --- |
| identity | `SignInGate`, `SignInScreen`, `WalletSignFlow`, `ProfileSettings`, `AccountMenu` | EOA sign-in, invitation registration, step-up, linked wallets, session lifetime and account menu. | [multi-user-delivery-contract](multi-user-delivery-contract.md) |
| workspace | `ApplicationShell`, `TradingModeSwitch`, `AccountsPanel`, `AccountDetail`, `ActivityOperations`, `OverviewSummary`, `OverviewPlays`, `CreateDialogs`, `ManageDialogs`, `WalletAccountImport`, `AccountCredential`, `RetrospectivePreview` | The shell and the Overview, Portfolios, Accounts and Activity pages; portfolio and account management, Lighter discovery and tokens, retrospective Play creation from an operation. | [core-workspace-contract](core-workspace-contract.md), [account-management-contract](account-management-contract.md), [activity-operations](activity-operations.md), [lighter-delivery-contract](lighter-delivery-contract.md), [diary-completion-contract](diary-completion-contract.md) |
| plays | `PlaysPage`, `PlayWorkspace` | The list of saved Plays and the editor: context fields, capital context, suggestions, chart, journal, position editor and summary; save, status changes, revisions, history, evidence, execution and manual executions. | [plays-workspace-contract](plays-workspace-contract.md), [play-lifecycle](play-lifecycle.md), [sizing-suggestions](sizing-suggestions.md), [diary-completion-contract](diary-completion-contract.md) |
| market | `useCandles`, `useMarketContext`, `useLiveMarket`, `candleCache`, `useChartPreferences` | Candles with a per-connection cache, header statistics, the live stream with reconnect and polling fallback, chart view preferences. | [chart-plan](chart-plan.md), [performance-plan](performance-plan.md) |
| review | `ReviewPage` | Scored closed Plays: periods, scorecard, equity chart, breakdowns, drill-down and exclusions. | [portfolio-review](portfolio-review.md) |
| notifications | `useInAppNotifications`, `NotificationsPage`, `NotificationBadge`, `NotificationSettings` | Session-bound feed, unread count, server-claimed popups, owner preferences and test event. | [notification-hub-api-contract](notification-hub-api-contract.md), [multi-user-delivery-contract §16](multi-user-delivery-contract.md#16-implementation-round-clarifications) |
| settings | `AppearanceSettings`, `appearance.ts`, `themes.ts`, `generator.ts` | Built-in themes, per-theme overrides, the theme builder and the contrast checks. | [appearance-settings](appearance-settings.md) |

Inside **plays**, the pure modules carry the rules and the components stay thin:

| File | Holds |
| --- | --- |
| `draft.ts` | `PlayDraft`, entry and exit creation, share splitting, renumbering |
| `saved.ts` | `PlaysSession`, saved state and dirty checks, draft ↔ document conversion, evidence sync, plan change descriptions |
| `levels.ts` | level prices (percentages are returns at the leverage), chart overlays, drag and pick placement, price rounding |
| `sizing.ts` | position size, exit estimates, liquidation estimate, budget checks, formatting in quote/base units |
| `position-risk-summary.ts` | the summary's money, coverage and R:R figures; the signed, exact all-stops result |
| `planChecks.ts` | wrong-side stops and targets (a filled entry's stops are exempt; kept stops are warnings), the fixes offered, stops past liquidation |
| `entry-fills.ts` | which entries have filled and their average fill, from the execution or the manual ledger |
| `suggestions.ts` | sizing suggestions from the sizing document |
| `execution.ts`, `manual.ts` | order and level names for the Execution tab, the drifted levels a `level.drift` record names; manual execution drafts and requests |
| `evidence.ts`, `markup.ts` | image limits and signature checks; vector markup and its SVG/PNG rendering |
| `instruments.ts` | the venue catalogue hook and instrument search |

### How the modules work together

```mermaid
flowchart TD
    Gate[SignInGate] -->|SystemInfo + WorkspaceApi + identity| Shell[ApplicationShell]
    Shell -->|Overview: accounts, portfolios| Pages
    Shell -->|reloadGeneration| Pages
    Shell -->|PlaysSession, onSession| Plays[PlaysPage]
    subgraph Pages[Pages]
        Overview[Overview: OverviewSummary, OverviewPlays, ActivityOperations]
        Accounts[AccountsPanel / AccountDetail]
        Activity[ActivityOperations]
        Review[ReviewPage]
        Settings[AppearanceSettings]
    end
    Overview -->|viewPlay| Shell
    Review -->|onOpenPlay| Shell
    Activity -->|retrospective created| Shell
    Plays --> Workspace[PlayWorkspace]
    Workspace --> Chart[ChartPanel / LiveChart]
    Chart --> Market[useCandles, useMarketContext, useLiveMarket]
    Market --> Cache[(candleCache per WorkspaceApi)]
    Chart --> Candle[components/chart CandleChart]
    Candle --> Adapter[Lightweight Charts adapter]
    Pages --> API[WorkspaceApi]
    Plays --> API
    Market --> API
```

Pages talk to each other only through the shell: opening a Play from Overview or Review sets `requestedPlay` and navigates to Plays, where `PlaysPage` opens it unless that would replace unsaved work. Any change that affects accounts or totals calls the shell's `reload()`.

## State ownership

| State | Owner | Lifetime |
| --- | --- | --- |
| Wallet session/generation | `SignInGate` and the session transport; raw cookie only in the browser's HttpOnly cookie jar | Server expiry/revocation; forced teardown clears shell exit state and reloads. Nothing is put in local/session storage. |
| `SystemInfo`, venues | `SignInGate`, `VenuesProvider` | The session. |
| Overview document (accounts, portfolios, totals) | `ApplicationShell` | Reloaded on demand; pages read it as props. |
| Shell memory: account filters, portfolio filter, Activity filters, Overview scope and grouping, selected account | `ApplicationShell` | Survives navigation; resets on a new API identity. Missing scopes and options fall back to "All". |
| Trading mode, sidebar collapsed, the last mode switch (for focus, the mark animation and the announcement) | `ApplicationShell` (`TradingWorkspace`, above the per-mode shell) | Survives a trading mode switch, which remounts the rest of the shell; reload starts in Real, expanded, with no animation. |
| Plays session: list or editor view, the draft, the saved state, the manual execution form, the observed version | `ApplicationShell` (`playsSession`), edited by `PlaysPage` | Survives navigation. Reload and confirmed sign-out discard it; unsaved work triggers an exit warning. |
| Plays mutation guard (`workRef`) | `ApplicationShell`, acquired through `usePlaySession` | One save, status change, open, delete or manual write at a time. |
| Page data (Activity, Review, account detail, Overview summary, Plays list) | Each page component | Refetched when its key or its area's `reloadGeneration` changes. |
| Candles | `candleCache` (`features/market`), one per `WorkspaceApi` | The session, at most 20 series of 5,000 candles; never stored in the browser. |
| Chart undo/redo, drawing tool and selection | `useChartHistory`, `useDrawingEditor` | Per account and instrument; reset when it changes. |
| Theme choice, overrides, saved themes | `appearanceStore` → current user's appearance key | Persistent; a browser preference, not workspace data. |
| Chart preferences (interval, favourites, magnet, live, indicators) | Shared `useSyncExternalStore` store in `chartPreferences.ts`, exposed by `useChartPreferences` | Persistent in the current user's chart key; view preferences only. All mounted charts observe the same value. |

Credentials and financial data are never put in local/session storage. The
HttpOnly session cookie is browser-managed (persistent only when remembered);
its server-side idle/absolute bounds remain authoritative. Session metadata
and financial reads remain in memory for the active session.

`hasUnsavedPlayWork` in `plays/saved.ts` checks dirty saved Plays, populated new
drafts and manual execution drafts. Both New play and the shell's exit guard use
it. The shell also checks the current in-flight work ref. Its `beforeunload`
listener stays attached for the connection lifetime because that ref can change
without a shell render. It reads the current session only at exit, rather than
serializing drafts during chart frames. Browsers control whether they show the
native warning and its wording; this is not a persistence guarantee. Cancelling
sign-out leaves the draft and account refresh untouched. Confirming keeps the
existing cleanup, but cannot promise rollback of a request already sent.

**Patterns you will see.**

- *Keyed request state.* Reads go through `useApiRead` (`lib/use-api-read.ts`): it stores each result with the key it was requested for (API identity, IDs, a retry counter) and its `reloadKey` (the reload generation), treats any other key as loading, and aborts the read when the key or API changes, when it is disabled or when the component unmounts. A new `reloadKey` alone never aborts: the read in flight finishes and one more read follows for the latest generation (`lib/generation-reads.ts`), so a burst of reloads cannot starve a slow read. Pass generations as `reloadKey`, not inside the key. The shell's Overview read, the monitor summary and `usePlayExecution` follow the same rule. Mutations that can outlive their screen keep their own `AbortController` and check `signal.aborted` before setting state. Mutation cancellation is not evidence of rollback.
- *Opening a Play is synchronous.* `onOpenPlay(id)` and the shell's `viewPlay` only hand the request to the Plays page, which owns draft protection, loading and its errors; callers keep no opening, error or abort state.
- *Latest refs.* Async work that finishes later reads `latest.current` (updated in an effect) instead of the render's props, so it applies to the current draft, not the one from the click.
- *Adjusting state during render.* A few components compare a source prop with stored state and call `setState` during render (React's documented pattern for derived resets), for example when a selection must drop rows that are no longer shown.

## The Plays editor

`PlaysPage` shows the list or the editor. The editor (`PlayWorkspace`) keeps the approved layout from [the baseline](../design/approved-baseline.md): play fields and plan notices on top, capital context and suggestions above the workspace, the chart and journal on the left, the bounded position editor on the right, the summary below. Themes and responsive widths never move these sections.

- Every edit produces a new `PlayDraft` through `onChange`; `PlaysPage` writes it into the shell session.
- **Owner actions** (save, status changes, review completion, Unresolved and Return to Open, open, delete) live in `usePlaySession`. Its state is the reducer in `play-session.ts`: the busy work, the open dialog and its error, the navigation error, the epoch and the saved Play the editor holds. Each action takes a ticket when it starts; its response changes the session, closes its dialog or shows an error only while the ticket is current: no unmount or API replacement since (both abort the open request and bump the epoch) and the editor still holds the same saved Play id (switching drafts while work runs is prevented by the work lock, not by this check). A first save adopts the Play it created, so planning that follows still applies. An error goes to the action's dialog only if no other dialog was opened or closed meanwhile. The shared `workRef` stays the synchronous guard; the reducer only shows it. The hook also serves the shell's open requests (`requestedPlayId`).
- `PlayWorkspace` takes the plan and its locks as plain props, and everything the page owns in slots: `sizing` (record, status, retry, risk change), `execution` (the Execution tab panel, incidents, filled entries and fills), `chart` (fills, stop evidence, stop history), `journal` (evidence images, journal save, log, next actions, if-then rule), `review` (receipt, completion, retrospective receipt, post-hoc flag, mistake tags, plan rule) and `plan` (units, tick and pre-flight reports, open-risk Play and key). Slots change no layout.
- **Saving** sends `fieldsFromDraft(draft)` with the expected version (and a revision reason after planning), then syncs evidence (deletes, uploads, note and markup updates). Edits made while saving stay in the draft.
- **Status** changes (`Plan it`, `Pause`, `Resume`, `Cancel play`) go through `POST /status`; planning a dirty draft saves it first.
- A **saved Play** is tracked by `usePlayExecution`: it reads `/execution`, runs `/execution/check` when opened and every 60 seconds while visible, and offers order links. Busy state counts all current-session requests, and polling skips ticks while work is in flight. Responses cannot overwrite a newer applied result. A status that moved on the server (Open, Closed) reloads the Play.
- **Manual accounts** show `ManualExecutionPanel` instead, with idempotent request IDs.
- **Filled entries** (October 19, 2026, Phase 0 0.5b). `PlaysPage` derives the per-entry fills (`entry-fills.ts`): the execution's linked entry fills for a venue Play, averaged exactly, and the manual ledger, which it reads for every saved manual Play past Draft, for a manual one. Loaded facts count whatever the saved status says. They are `'unknown'` until loaded, while the execution is `stale` (`usePlayExecution`: one counter numbers reads as they start and mutations as they complete; a read applies only if it started after the facts shown; a mutation's own answer, built at an unknown moment before it arrived, is shown only if no read started after the mutation has been shown, and it never counts as fresh; the execution is fresh only with no mutation in flight, facts from a read started after the last mutation completed, and no failed read started after them, so after a link or unlink the all-stops row briefly reads unknown until the follow-up read returns; a read that is only pending does not count; `usePlayExecution.interleavings.test.tsx` checks every ordering of reads, an import and one mutation whose commit, answer and delivery are separate steps), and until the current ledger read succeeds, since every ledger read drops the previous answer; an Open status alone never marks an entry filled (Suggestions alone still hide size and leverage then). Plan checks let a filled entry's stops sit at or beyond it and show a stop kept unchanged from the saved plan as a warning; the Summary measures stops from the average fill and waits while the fills load. A `level.drift` record in the Execution tab offers `LevelDriftAction` for the orders away from their level, matched as the server matches (`pricesMatch` in `levels.ts`): with a reason, `POST …/execution/links/{linkId}/rebind` moves the linked level to its order's price as one revision. The answer is the saved Play, adopted like any stored Play. The action waits while plan edits are unsaved or other Play work runs.
- **Unsaved work** is protected: opening another Play or starting a new one never replaces a dirty draft.
- `useLeverageChange` owns one confirmation for the position controls and Suggestions. Controls keep showing the committed leverage while the dialog previews the pending value.
- `useObjectUrl` acquires evidence image URLs in effects and releases them on Blob replacement or unmount. A thumbnail and viewer own separate URLs, so closing either cannot invalidate the other.
- **Saved images** open as metadata. `useEvidenceImages` (owned by `PlaysPage`) then reads each original, three at a time, and keeps the Blobs outside the draft by server ID, so a late original is never an edit. Unavailable originals offer Retry, a 404 shows Missing from storage, and Save neither deletes nor uploads an image that has not loaded.

## The chart stack

```text
features/plays/PlayChart.tsx      ChartPanel: plan overlays, plan tools, drawings, history, rail and favourites
  └ LiveChart                     candles + market context + live stream, toolbar, capture, expanded dialog
      └ components/chart/CandleChart.tsx   renderer-neutral React component (memoized)
          └ lazy.ts → lightweight.ts       Lightweight Charts adapter, loaded as its own chunk
              ├ LevelsPrimitive            planned levels, tags and drag handles on the canvas
              ├ DrawingsPrimitive + DrawingController   drawings, hit testing and gestures
              └ paneLayout.ts + indicators.ts           EMA lines, Volume and RSI panes
```

- `CandleChart` receives display candles, `PriceOverlay`s, drawings, the active tool and callbacks. It never sees a Play. Its `ChartAdapter` interface (`types.ts`) is the only way into the renderer, and tests replace it with a fake (`src/test/setup.ts` mocks `lightweight`).
- **Data**: `useCandles` reads from `candleCache`, which shows cached candles immediately, revalidates the latest window, pages older windows, merges live candles and drops entries on 404/409. `useLiveMarket` reads the SSE stream, reconnects with backoff, falls back to 15-second polling and pauses when the tab is hidden. Prices are observations, never fills.
- **Levels**: `planOverlays` (in `features/plays/levels.ts`) turns entries into overlays. Dragging previews on the canvas only and commits once on release; a percentage level dragged on the chart becomes a price. The level popover retains explicitly typed price strings exactly. Generated prices use `priceStep`, with the existing precision fallback when no tick is available.
- **Stop evidence** (October 19, Phase 0 item 0.4c): for a saved, Open, tracked Play, `stopEvidenceFor` (`features/monitor/coverage.ts`) reads the monitor's recorded stop coverage and gives each planned stop the evidence's words, times in UTC like the axis because the tag is captured with the canvas ("resting as of Oct 14, 14:02 UTC", "resting at 95 as of …", "not seen at the venue", "unknown", "not read"). `planOverlays` asks at the price the line is drawn, so a stop the unsaved draft moved off its saved level is never confirmed there; it appends the words to the stop's tag and marks a stop without a confirmed resting order `unconfirmed`, which the renderer draws with a hollow tag and a fainter line in the same theme colour and place. The same module heads the monitor panel with coverage that is not plainly covered, so it never says "Monitored" beside it.
- **Drawings** are anchored to UTC time and price, stored in the draft per `venueId:contractId`, and drawn on the canvas so captures include them.
- **Captures** use `takeScreenshot` plus a caption footer and go into the draft's evidence.
- **Theme**: the adapter reads tokens (`--background`, `--chart-candle-*`, `--positive`, …) from computed styles and re-reads them when `<html>` changes.
- Lightweight Charts requires its attribution logo; level tags keep clear of it.

## Theming

- `features/settings/themes.ts` defines ten built-in themes (seven dark, three light). A theme sets sixteen colours and a radius; nothing else.
- `appearance.ts` resolves the selected theme plus overrides into CSS custom properties on `<html>` (`themeTokens`), and stores the choice in `localStorage`. It also synchronizes the `dark` class, `data-scheme`, `color-scheme` and browser `theme-color` with the selected theme.
- `styles.css` keeps the Graphite values as the fallback and maps tokens into Tailwind (`@theme inline`).
- **Component CSS reads tokens only**: `var(--card)`, `var(--positive)`, or `color-mix` of tokens. Do not write a literal colour in component CSS.
- Every built-in theme must pass `contrastChecks` (WCAG AA for text and signals on every surface, 3:1 for the focus ring); `appearance.test.tsx` enforces it.
- Feature CSS files are imported by the component that uses them (`application-shell.css`, `plays-workspace.css`, `review.css`, `chart.css`, …). Review styles use a `pr-` prefix and alias tokens (`--pr-green: var(--positive)`).

## Conventions

- **Exact numbers.** API amounts are decimal strings. Format them with `Intl.NumberFormat` on the original string (`money`, `amount`, `reviewMoney`); use `Number` only for chart geometry, sorting or display estimates. Compare or sum exactly with `BigInt` when it matters. `lib/decimal.ts` has exact fractions (`Exact`) for money derived from plan text, such as the Summary's all-stops result: they round once for display, and the sign comes from the exact value.
- **Unknown stays unknown.** Null is shown as "—", "Unavailable" or "Unknown", never as zero.
- **Notices are part of the API.** Server notices and scope notes are shown verbatim.
- **Capabilities, not names.** Use `useVenues().can(venueId, 'candles')` and friends, never `venueId === 'hyperliquid'`.
- **Errors.** Show `ApiError.message` or a fixed fallback; never a raw response body.
- **Accessibility.** Every icon button has an accessible name; dialogs restore focus to their trigger; the expanded entry editor and chart are in-page dialogs closed with Escape.
- **IDs** for entries, exits, evidence and drawings are generated locally without `crypto.randomUUID` (unavailable on plain-HTTP LAN previews).
- **Package manager.** pnpm only, from the repository root.

## Testing

```sh
pnpm --filter vessel-frontend typecheck
pnpm --filter vessel-frontend lint
pnpm --filter vessel-frontend test
pnpm --filter vessel-frontend build
```

- Vitest with jsdom and Testing Library; tests sit next to the code (`*.test.ts(x)`). The default timeout is 15 seconds for slow CI runners.
- `src/test/setup.ts` adds jest-dom matchers, stubs `scrollTo` and object URLs, and replaces the Lightweight Charts adapter with a fake, because jsdom has no canvas.
- `src/test/render.tsx` renders inside the shared `Tooltip.Provider` and `VenuesProvider` with `systemFixture`. Fixtures for accounts, Plays, Activity, Review and the Overview summary are in `src/test/`, along with retrospective fixtures and chart frame helpers.
- **Recorded API fixtures** in `src/test/contracts/` are real HTTP JSON written by backend tests, so a field renamed on one side fails a check instead of an `invalid-response` at runtime. `monitor-api.json` comes from `MonitorEndToEndTests`; `plays-api.json` (list pages, counts, a Closed and an Open Play, their executions, history), `activity-api.json` (pages, operation fills), `review-api.json` (document, a reporting week, exclusions, a process lane), `overview-summary-api.json` (grouped by portfolio and by account) and `notifications-api.json` (head, pages, stream frames, claim, read, read all, preferences) come from `ApiContractFixtureTests` in `Vessel.Integration.Tests`. Those record the synthetic golden journal ([golden-journal.md](golden-journal.md)) on its fixed clock, with fixed marks and every venue request refused, and one delivered test notification. Each entry holds the request `path` and the response `body`. `monitor-contract.test.ts` and `api-contract.test.ts` rebuild the paths that have `api/*` path functions (the play detail, execution and history routes, the notification head, claim, read and preferences routes and the stream URL are built inline in `api/workspace.ts` and are not compared), parse each body with the real guards and assert key values, so neither an empty response nor a vacuous guard passes. The backend test normalizes GUIDs (by first appearance), cursor epochs, sequences and worker liveness, and times unless the recording ran on a fixed clock; it fails when the committed file differs. After a deliberate DTO change, regenerate with the throwaway database (`bash scripts/test-db.sh`): `VESSEL_UPDATE_CONTRACT_FIXTURES=1 dotnet test backend/tests/Vessel.Integration.Tests -c Release --filter "FullyQualifiedName~ApiContractFixtureTests|FullyQualifiedName~Monitor_http_json_matches"`, review the diff, then update the guards and these tests. `plan-numbers.json` is a shared list of accepted and refused plan numbers, read by both test suites.
- API tests stub `fetch` and check both requests (headers, bodies, paths) and guards. Feature tests that need a whole client use `fakeWorkspaceApi(overrides)` from `src/test/fake-workspace-api.ts`: a complete, typed `WorkspaceApi` whose members a test does not override reject as unavailable. Components that take a `Pick<WorkspaceApi, …>` can be given just those members.
- Canvas rendering, real layout and gestures are checked in a browser, not jsdom. Use synthetic data only; see [`docs/product-review/verification/`](../product-review/verification/) and `scripts/release-browser-smoke.cjs`, which intercepts venue market-data routes so no venue is called.

## Recipes

### Add a page

1. Add the route ID to `pageIds` in `useHashPage.ts` and `{ id, label, icon, description }` to `pages` in `ApplicationShell.tsx`.
2. Create the page component in its feature folder. Take `api`, `reloadGeneration` and the shell data it needs as props; read through `useApiRead`.
3. Render it inside the shell's page error boundary for `page === '<id>'`. Use `lazyPage` with a `Suspense` loading state for a deferred page. Anything that must survive navigation goes into shell memory; do not use a route key to remount an active work owner.
4. Add a feature CSS file that reads theme tokens, and tests next to the component.

### Add an API call

1. Add the response type and a guard in the matching `api/*.ts` file. Mirror the C# DTO exactly: decimal strings, nullable fields, limits.
2. Add the method to the `WorkspaceApi` interface and implement it in `createWorkspaceApi` through the existing request helpers, with a timeout and any endpoint-specific error message.
3. Test the request shape and the guard in `api/*.test.ts` with a stubbed `fetch`, including a rejected body. For a read the pages depend on, also record its real response in `ApiContractFixtureTests` and check it in `test/contracts/api-contract.test.ts`.
4. Read it from a component with `useApiRead`, which passes the abort signal and shows `ApiError.message` (or your fallback) as `error`. For a mutation, pass an `AbortController` signal, check `signal.aborted` before setting state, and show `ApiError.message`.

### Add a theme token

1. Add the colour to `ThemeColors` in `themes.ts` and give every built-in theme a value (the dark and light helpers can derive it).
2. Emit it in `themeTokens` (`appearance.ts`) and add the Graphite fallback to `:root` in `styles.css`.
3. If it is text or a signal, add it to `contrastChecks`; the built-in theme test must keep passing.
4. If owners should edit it, add it to `colorGroups` in `AppearanceSettings.tsx`.
5. Use it in CSS as `var(--token)`.

### Add a drawing tool

1. Add the kind to `DrawingKind` and `pointCount` in `components/chart/drawings.ts`.
2. Teach `DrawingController` to build, hit-test and render it.
3. Add its label, hint, icon and group in `drawingTools.tsx` and `toolIcons.tsx`.
4. Test the model in `drawings.test.ts` and the interaction in `drawingInteraction.test.tsx`; check it in a browser.

## Where to read more

- Product and scope: [`project-brief.md`](../project-brief.md), [`app-status.md`](../app-status.md); the original [`mvp-alignment.md`](../archive/mvp-alignment.md) is archived
- Approved layout: [`approved-baseline.md`](../design/approved-baseline.md), [`plays-workspace-contract.md`](plays-workspace-contract.md)
- Chart, captures and indicators: [`chart-plan.md`](chart-plan.md); performance: [`performance-plan.md`](performance-plan.md)
- Themes: [`appearance-settings.md`](appearance-settings.md)
- Venues in the browser: [`venue-registry.md`](venue-registry.md), [`venue-instruments.md`](venue-instruments.md)
- The API: [`backend-guide.md`](backend-guide.md)
- Improvement backlog: [`frontend-review.md`](frontend-review.md)
