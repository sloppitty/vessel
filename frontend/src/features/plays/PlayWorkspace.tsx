import { priceStepOf, type PriceStep } from '@/lib/price-step'
import type { RuleControls } from './IfThenRule'
import type { PlayRuleSeen } from '@/api/plays'
import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react'
import type { BrokerAccount, Portfolio, WorkspaceApi } from '@/api/workspace'
import type { SizingDocument } from '@/api/sizing'
import { ExternalLink, PencilLine, RefreshCw, TriangleAlert } from 'lucide-react'
import { isEndedStatus, statusLabels, type NextAction, type PlayStatus, type PreflightCheck } from '@/api/plays'
import { useVenues } from '@/api/venues'
import { AccountSelect } from '@/components/accounts/AccountSelect'
import { Input } from '@/components/ui/input'
import { InfoTip } from '@/components/ui/info-tip'
import { OpenRiskLine } from './OpenRiskLine'
import { LossLimitLine } from './LossLimitLine'
import { lossLimitBreach, lossLimitCheck, useLossLimits } from './loss-limits'
import type { DraftEvidence, PlayDraft } from './draft'
import { captureFileName, createEvidence, evidenceLimits } from './evidence'
import { DirectionToggle } from './DirectionToggle'
import { InstrumentPicker } from './InstrumentPicker'
import { assetName } from './instruments-cascade'
import { pairLabel, useInstrumentCatalog } from './instruments'
import { leverageOf, type StopEvidenceOf } from './levels'
import { positivePlanNumber } from './numbers'
import { useLeverageChange } from './useLeverageChange'
import { availableOf, budgetSourceLabel, defaultSizeUnits, estimatedLiquidation, playBudget, type SizeUnits } from './sizing'
import { planSuggestions } from './suggestions'
import { SuggestionsPanel } from './Suggestions'
import type { SizingStatus } from './useSizing'
import { PlanNotices } from './PlanNotices'
import { PositionEditor, defaultMaxLeverage, type SuggestionMarks } from './PositionEditor'
import { ChartPanel } from './PlayChart'
import type { ChartFill } from './chart-fills'
import { CapitalContext, PlayJournal, PositionSummary } from './WorkspacePanels'
import { noFilledEntries } from './planChecks'
import { noEntryFills, positionRiskSummary, type EntryFills } from './position-risk-summary'
import { preflightChecks, withIfThen } from './preflight'
import type { EvidenceImages } from './evidence-images'
import { isNominalUsdQuote } from './stablecoins'
import { defaultPlayTitle } from './default-title'
import { PostHocBadge } from './PostHocBadge'
import type { EntryStopHistory } from './stop-history'
import { useCostAssumptions } from './cost-assumptions'
import './plays-workspace.css'
import { NativeSelect } from '@/components/ui/native-select'
import { pickerAccounts } from '@/features/workspace/account-picker-options'
import { incidentSummary, topTone, type IncidentCounts } from '@/features/monitor/incidents'
import '@/features/monitor/incidents.css'


/** The sizing record and risk settings behind the suggestions, which only apply to editable plays. */
export interface PlayWorkspaceSizing {
  /** Risk settings and record for sizing suggestions. */
  document?: SizingDocument | null | undefined
  /** Whether `document` is current; a stale or failed record offers no Accept and marks no field. */
  status?: SizingStatus | undefined
  onRetry?: (() => void) | undefined
  onRiskChange?: ((riskPercent: string) => Promise<void>) | undefined
}

/** A saved Play's execution: the journal's Execution tab and the fills the plan checks and Summary use. */
export interface PlayWorkspaceExecution {
  /** Execution tab content for a saved play. */
  panel?: ReactNode
  /** This Play's open monitor incidents, from the shell's monitor summary; shown in the header with a way to the Execution tab. */
  incidents?: IncidentCounts | undefined
  /**
   * Entries with a linked or manual fill (`'all'` when one has filled but not which): no size or leverage suggestions,
   * and their stops may sit at or beyond the entry.
   */
  filledEntries?: ReadonlySet<string> | 'all' | undefined
  /**
   * Which entries have filled and each one's average fill, from the execution or the manual ledger, or `'unknown'` while it
   * loads. Their stops may sit at or beyond the entry, and the Summary measures them from the fill. Without it, the entries
   * in `filledEntries` count as filled with no known average.
   */
  fills?: EntryFills | 'unknown' | undefined
}

/** What the chart draws besides the plan. */
export interface PlayWorkspaceChart {
  /** The Play's fills to mark on the chart (phase 1, 1.1b). */
  fills?: readonly ChartFill[] | undefined
  /** Venue evidence for the planned stops of a saved, Open Play; the chart draws unconfirmed stops apart. */
  stopEvidence?: StopEvidenceOf | undefined
  /** A closed Play's stop history; the chart draws original stops it no longer has. */
  stopHistory?: readonly EntryStopHistory[] | undefined
}

/** The journal's Thesis, Log and Evidence content that the page owns. */
export interface PlayWorkspaceJournal {
  /** Saved originals of the open Play, which load after it opens. */
  evidenceImages?: EvidenceImages | undefined
  /** A Save inside the journal while there is something to save. */
  save?: ReactNode
  /** The saved Play's in-trade log, as a journal tab (phase 1, 1.2). */
  log?: ReactNode
  /** The owner's recent next actions, offered in the Thesis tab while the Play is not yet under way. */
  nextActions?: readonly NextAction[] | null | undefined
  /** Opens a next action's source Play. */
  onOpenPlay?: ((id: string) => void) | undefined
  /** The mode's if-then rule and its actions, for the Thesis tab (Phase 2, item 3). */
  ruleControls?: RuleControls | undefined
}

/** The review and what it is measured against. */
export interface PlayWorkspaceReview {
  /** The outcome at the top of the journal's Review tab. */
  receipt?: ReactNode
  /** Review completion under the review. */
  completion?: ReactNode
  /** A retrospective Play's trade facts, in its "No original plan" panel. */
  retrospectiveReceipt?: ReactNode
  /** The plan was written after the Play's first execution (D-17), as the server's receipt says. */
  plannedAfterExecution?: boolean | undefined
  mistakeTags?: readonly string[] | undefined
  /** The rule this Play was planned under, for its review. */
  planRule?: PlayRuleSeen | null | undefined
}

/** What the workspace reports back about the plan, and the saved Play its open risk counts. */
export interface PlayWorkspacePlan {
  /** The size units in use, so the page can word its own messages in the instrument's quote asset. */
  onUnits?: ((units: SizeUnits) => void) | undefined
  /** The instrument's tick, or null, so the page can match order prices as the server does. */
  onPriceStep?: ((step: PriceStep) => void) | undefined
  /** Receives a Draft's pre-flight checks as the plan changes, for Plan it to show and record (phase 1, 1.5). */
  onPreflight?: ((checks: PreflightCheck[], lossLimit: string | null) => void) | undefined
  /** The saved Play, whose executions its open risk counts; null for an unsaved Draft. */
  playId?: string | null | undefined
  /** Changes when the saved Play or the page reloads, so open risk is read again. */
  openRiskKey?: unknown
}

export function PlayWorkspace({ accounts, portfolios, api, draft, onChange, onReload, loading = false, status = 'draft', actions, revision = null,
  lockInstrument = false, lockDirection = false, readOnly = false, retrospective = false,
  sizing: sizingSlot, execution: executionSlot, chart = {}, journal = {}, review = {}, plan = {} }: {
  accounts: BrokerAccount[]
  portfolios: Portfolio[]
  api: WorkspaceApi
  draft: PlayDraft
  onChange: (draft: PlayDraft) => void
  onReload?: () => void
  loading?: boolean
  status?: PlayStatus
  /** Save and lifecycle controls; without them the page is an unsaved local draft. */
  actions?: ReactNode
  /** Plan revision of a saved, planned Play once it has been revised. */
  revision?: number | null
  /** Account and instrument are fixed once a Play is planned. */
  lockInstrument?: boolean
  /** Direction is fixed once an entry has filled: it decides which side closes that position. */
  lockDirection?: boolean
  /** Closed and cancelled Plays keep their plan; only the review and evidence change. */
  readOnly?: boolean
  retrospective?: boolean
  sizing?: PlayWorkspaceSizing | undefined
  execution?: PlayWorkspaceExecution | undefined
  chart?: PlayWorkspaceChart
  journal?: PlayWorkspaceJournal
  review?: PlayWorkspaceReview
  plan?: PlayWorkspacePlan
}) {
  const { document: sizing = null, status: sizingStatus = 'ready', onRetry: onRetrySizing, onRiskChange } = sizingSlot ?? {}
  const { panel: execution, incidents, filledEntries, fills: entryFills } = executionSlot ?? {}
  const { fills: chartFills, stopEvidence, stopHistory } = chart
  const { evidenceImages, save: journalSave, log, nextActions, onOpenPlay, ruleControls } = journal
  const { receipt: reviewReceipt, completion: reviewCompletion, retrospectiveReceipt, plannedAfterExecution = false, mistakeTags, planRule } = review
  const { onUnits, onPriceStep, onPreflight, playId = null, openRiskKey } = plan
  const paper = api.tradingMode === 'paper'
  const fieldId = useId()
  const [selectedId, setSelectedId] = useState(draft.entries[0]?.id ?? '')
  const [selectionRequest, setSelectionRequest] = useState(0)
  const [portfolioFilter, setPortfolioFilter] = useState('')
  const [evidenceRequest, setEvidenceRequest] = useState(0)
  const enabledAccounts = accounts.filter(account => account.isEnabled)
  const account = enabledAccounts.find(account => account.id === draft.accountId)
  const accountId = account?.id ?? ''
  const matchesFilter = (account: BrokerAccount, filter: string) => !filter ||
    (filter === 'unassigned' ? account.portfolioId === null : account.portfolioId === filter)
  const filterExists = portfolioFilter === 'unassigned' ? enabledAccounts.some(account => account.portfolioId === null) :
    portfolios.some(portfolio => portfolio.id === portfolioFilter)
  const effectiveFilter = filterExists && (!account || matchesFilter(account, portfolioFilter)) ? portfolioFilter : ''
  if (portfolioFilter !== effectiveFilter) setPortfolioFilter(effectiveFilter)
  const filteredAccounts = enabledAccounts.filter(account => matchesFilter(account, effectiveFilter))
  const accountChoices = pickerAccounts(filteredAccounts, portfolios)

  // A reload can disable or delete the chosen account. Clear it like an account change so a
  // venue contract is never shown as a manual label. Loading keeps the last known list.
  const accountGone = draft.accountId !== '' && !loading && !account && !lockInstrument
  useEffect(() => {
    if (accountGone) onChange({ ...draft, accountId: '', instrument: '', instrumentSource: 'manual', budgetOverride: null })
  }, [accountGone, draft, onChange])

  // Drawings follow the venue instrument, so switching away and back keeps them.
  const drawingKey = account && draft.instrument && draft.instrumentSource === 'venue' ? `${account.venueId}:${draft.instrument}` : ''

  const venues = useVenues()
  const [costAssumptions] = useCostAssumptions()
  const catalog = useInstrumentCatalog(api, account)
  const instrumentInfo = draft.instrumentSource === 'venue' ? catalog.catalog?.instruments.find(item => item.contractId === draft.instrument) : undefined
  const instrumentName = instrumentInfo ? pairLabel(instrumentInfo) : draft.instrument
  const maxLeverage = instrumentInfo?.maxLeverage ?? null
  const maintenanceMargin = instrumentInfo?.maintenanceMarginFraction ?? null
  // The tick, or a significant-figure venue's decimal cap (Phase 2, item 14b); one stable value per instrument.
  const priceStep = priceStepOf(instrumentInfo?.priceStep, instrumentInfo?.maxPriceDecimals)
  const manualUsd = !!account && venues.can(account.venueId, 'manualExecutions')
  const units: SizeUnits = instrumentInfo
    ? { quote: instrumentInfo.quoteAsset, base: assetName(instrumentInfo.contractId), quantityDecimals: instrumentInfo.quantityDecimals }
    : manualUsd ? { quote: 'USD', base: draft.instrument, quantityDecimals: null } : defaultSizeUnits
  // The Summary's risk share divides by the same account balance the size suggestion uses; an explicit
  // manual budget is a labelled fallback. Without either the share stays unknown.
  const balanceText = account?.balanceUsd != null && Number(account.balanceUsd) > 0 ? account.balanceUsd : null
  const riskAmount = balanceText ?? (draft.budgetOverride && positivePlanNumber(draft.budgetOverride) !== null ? draft.budgetOverride : null)
  const riskName = balanceText ? `${account!.name} balance` : 'Explicit manual budget'
  // Listed stablecoins count as nominal USD at 1:1, with no FX or depeg valuation.
  const riskReference = riskAmount && isNominalUsdQuote(units.quote)
    ? { name: units.quote === 'USD' ? riskName : `${riskName} · nominal USD/${units.quote} at 1:1`, amount: riskAmount, quote: units.quote } : null
  const { quote, base, quantityDecimals } = units
  useEffect(() => { onUnits?.({ quote, base, quantityDecimals }) }, [onUnits, quote, base, quantityDecimals])
  useEffect(() => { onPriceStep?.(priceStep) }, [onPriceStep, priceStep])

  // Manual instruments are labels: say what Vessel assumes about them beside the Instrument label.
  const manualNote = retrospective ? undefined : manualUsd
    ? 'Manual label, not venue-validated. Manual plans assume a linear USD quote and one base unit per quantity. Other quote currencies, inverse contracts and implicit multipliers are unsupported.'
    : undefined

  const tradeUrl = account && account.tradingMode !== 'paper' ? venues.tradeUrl(account.venueId, draft.instrument, draft.instrumentSource, instrumentInfo?.venueContractId) : null
  // In a read-only Play, the chart can still be viewed but not edited.
  const planChange = readOnly ? () => {} : onChange

  // Captures and uploads finish asynchronously, so they apply to the latest draft, not the one from the click.
  const latest = useRef({ draft, onChange })
  useEffect(() => { latest.current = { draft, onChange } })
  const updateEvidence = (update: (evidence: DraftEvidence[]) => DraftEvidence[]) => {
    const { draft: current, onChange: change } = latest.current
    change({ ...current, evidence: update(current.evidence) })
  }
  function addCapture(image: Blob, context: string) {
    if (latest.current.draft.evidence.length >= evidenceLimits.maxItems) return `A play can hold at most ${evidenceLimits.maxItems} images.`
    if (image.size > evidenceLimits.maxBytes) return `The capture is larger than ${evidenceLimits.maxBytes / 1024 / 1024} MB.`
    const now = new Date()
    updateEvidence(evidence => [...evidence, createEvidence('capture', image, captureFileName(now), context, now)])
    setEvidenceRequest(current => current + 1)
    return null
  }

  const leftColumn = useRef<HTMLDivElement>(null)
  // Runs after the expanded chart closes, so the journal is in the page again.
  const showEvidence = () => requestAnimationFrame(() =>
    leftColumn.current?.querySelector('[data-testid="journal-panel"]')?.scrollIntoView?.({ behavior: 'smooth', block: 'start' }))
  const [executionRequest, setExecutionRequest] = useState(0)
  const incidentTone = incidents ? topTone(incidents) : null
  const showExecution = () => { setExecutionRequest(current => current + 1); showEvidence() }

  // Phase 2, item 10b: today's and this week's loss against the soft limits, for real Plays still to be traded.
  const lossReadable = !paper && !retrospective && ['draft', 'planned', 'paused', 'open'].includes(status)
  const loss = useLossLimits(api, lossReadable, openRiskKey)
  const fills = useMemo<EntryFills | 'unknown'>(() => entryFills ?? { ...noEntryFills, filled: filledEntries instanceof Set ? filledEntries : noFilledEntries },
    [entryFills, filledEntries])
  // While the fills load, every stop keeps the wrong-side rule; the server decides per entry from its own facts.
  const filled = fills === 'unknown' ? noFilledEntries : fills.filled
  // The Draft's pre-flight, from the same Summary risk and liquidation estimate the page shows. It reaches the page only
  // when a check's outcome changes, so the page's copy is never older than what the owner sees.
  const preflight = status === 'draft' && onPreflight && !retrospective ? JSON.stringify(preflightChecks({ draft,
    sizing: sizingStatus === 'ready' ? sizing : null, lossLimit: lossLimitCheck(loss),
    risk: positionRiskSummary(draft, units, riskReference, fills),
    liquidation: estimatedLiquidation(draft.entries, draft.direction, leverageOf(draft.leverage), maxLeverage, maintenanceMargin) })) : null
  // A reached loss limit's own words travel with the checks, for the dialog (Phase 2, item 10b).
  const lossMessage = loss && 'value' in loss ? lossLimitBreach(loss.value) : null
  useEffect(() => { if (preflight) onPreflight?.(JSON.parse(preflight) as PreflightCheck[], lossMessage) }, [preflight, lossMessage, onPreflight])
  // A next action is copied only on the owner's click, as an if-then the owner completes.
  const copyNextAction = (action: NextAction) => onChange({ ...draft, notes: { ...draft.notes, thesis: withIfThen(draft.notes.thesis, action) } })
  const offeredActions = !readOnly && !retrospective && (status === 'draft' || status === 'planned' || status === 'paused') && nextActions?.length
    ? { actions: nextActions, onCopy: copyNextAction, ...(onOpenPlay ? { onOpen: onOpenPlay } : {}) } : undefined

  // Suggestions sit in their own panel above the workspace; the fields only carry a marker.
  const leverage = leverageOf(draft.leverage)
  const leverageChange = useLeverageChange(draft, onChange, units)
  const balance = account?.balanceUsd != null && Number(account.balanceUsd) > 0 ? Number(account.balanceUsd) : null
  const available = availableOf(account)
  const budget = status === 'draft' ? playBudget(draft, available) : null
  const suggestions = sizing && !readOnly ? planSuggestions({ draft, leverage, maxLeverage, maintenanceMargin, priceStep, sizing, units, balance,
    budget: budget?.amount ?? null, budgetSource: budget ? budgetSourceLabel(budget) : null, ...(filledEntries ? { filledEntries } : {}),
    defaultMaximum: defaultMaxLeverage }) : null
  // A stale or missing record cannot back a suggestion, so no field is marked for one.
  const sizingCurrent = sizingStatus === 'ready' || sizingStatus === 'loading'
  const marks: SuggestionMarks | null = suggestions && sizingCurrent ? {
    size: !!suggestions.size, leverage: !!suggestions.leverage,
    levels: new Set([...suggestions.stops, ...suggestions.targets].map(level => level.levelId)),
  } : null
  function acceptLevel(entryId: string, kind: 'stop' | 'target', levelId: string, value: string) {
    onChange({ ...draft, entries: draft.entries.map(entry => entry.id !== entryId ? entry : kind === 'stop'
      ? { ...entry, stops: entry.stops.map(stop => stop.id === levelId ? { ...stop, value } : stop) }
      : { ...entry, targets: entry.targets.map(target => target.id === levelId ? { ...target, value } : target) }) })
  }

  function chooseAccount(id: string) {
    const next = enabledAccounts.find(account => account.id === id)
    onChange({ ...draft, accountId: id, instrument: '',
      instrumentSource: next && venues.can(next.venueId, 'instruments') ? 'venue' : 'manual', budgetOverride: null })
  }

  return <section className="plays-page" aria-label="Play draft workspace">
    <h1 className="sr-only">Plays</h1>
    <div className="plays-draft-heading">
      <div className="page-heading-copy">
        <input className="plays-title-input" aria-label="Play title" value={draft.title} maxLength={200}
          placeholder={readOnly ? 'Name this play' : defaultPlayTitle(draft)} disabled={readOnly} onChange={event => onChange({ ...draft, title: event.target.value })} />
      </div>
      <div className="plays-heading-actions">
        {incidents && incidentTone && <button type="button" className="play-incidents" data-tone={incidentTone} disabled={!execution}
          title={execution ? 'Show in the Execution tab' : undefined} onClick={showExecution}>
          <TriangleAlert size={14} aria-hidden="true" />Needs attention · {incidentSummary(incidents)}</button>}
        {tradeUrl && <a className="plays-venue-link" href={tradeUrl} target="_blank" rel="noopener noreferrer"
          title="Place the planned orders on the venue. Vessel never sends orders.">
          <ExternalLink size={14} aria-hidden="true" />Open {instrumentName} on {venues.name(account!.venueId)}</a>}
        {actions ?? <span className="workspace-badge"><PencilLine size={13} />Local draft</span>}
      </div>
    </div>
    <fieldset className="plays-draft-fields" disabled={readOnly}>
      <legend className="sr-only">Play context</legend>
      <label className="plays-portfolio-field">Portfolio<NativeSelect density="bare" value={effectiveFilter} disabled={lockInstrument} onChange={event => {
        const next = event.target.value
        setPortfolioFilter(next)
        if (account && next && (next === 'unassigned' ? account.portfolioId !== null : account.portfolioId !== next)) chooseAccount('')
      }}>
        <option value="">All accounts</option>
        {portfolios.map(portfolio => <option key={portfolio.id} value={portfolio.id}>{portfolio.name}</option>)}
        {enabledAccounts.some(account => account.portfolioId === null) && <option value="unassigned">Unassigned accounts</option>}
      </NativeSelect></label>
      <div className="plays-account-field">
        <div className="plays-field-heading plays-account-heading"><span id={`${fieldId}-account-label`} className="plays-field-label">Account</span></div>
        <div className="plays-select-row">
          <AccountSelect density="bare" id={`${fieldId}-account`} labelledBy={`${fieldId}-account-label`} value={lockInstrument ? draft.accountId : accountId}
            accounts={accountChoices} onChange={chooseAccount} disabled={lockInstrument || (loading && !accounts.length)}
            placeholder={!loading && !enabledAccounts.length ? 'No enabled accounts' : 'Choose an account'}
            missingLabel={lockInstrument ? 'Unavailable or disabled account' : undefined} />{onReload && <button type="button" className="plays-reload-accounts" aria-label="Reload accounts" title="Reload accounts"
            onClick={onReload} disabled={loading} aria-busy={loading}>
            <RefreshCw size={13} className={loading ? 'is-spinning' : ''} aria-hidden="true" /></button>}
        </div>
      </div>
      {lockInstrument ? <div className="plays-instrument-field"><div className="plays-field-heading"><label htmlFor="plays-fixed-instrument">Instrument</label>
          {manualNote && <InfoTip label="About manual instruments">{manualNote}</InfoTip>}</div>
        <Input id="plays-fixed-instrument" aria-label="Perpetual instrument" value={instrumentName} readOnly title="Fixed once planned" />
      </div> : <InstrumentPicker key={accountId} allowManual={!paper} catalog={catalog} value={draft.instrument} source={draft.instrumentSource} manualNote={manualNote}
        onChange={(instrument, instrumentSource) => {
          // A new contract can allow less leverage than the plan uses; keep the plan within the venue maximum.
          const max = instrumentSource === 'venue' ? catalog.catalog?.instruments.find(item => item.contractId === instrument)?.maxLeverage : undefined
          const leverage = max !== undefined && leverageOf(draft.leverage) > max ? String(max) : draft.leverage
          onChange({ ...draft, instrument, instrumentSource, leverage })
        }} />}
      <div className="direction-field"><span className="field-label">Direction</span>
        <DirectionToggle value={draft.direction} onChange={direction => onChange({ ...draft, direction })} disabled={lockDirection}
          title={lockDirection ? 'An entry has filled, so the direction stays. Start a new play for the opposite idea.' : undefined} />
      </div>
      <div className="plays-context-status"><span className="field-label">Status</span><span className="plays-status-pills">
        <span className={`badge play-status-${status}`} title={readOnly && !retrospective ? 'The plan is kept as it was; review and images can change' : undefined}>{statusLabels[status]}</span>
        {revision !== null && <span className="badge play-revision" title="Saved plan changes ask for a reason">Revision {revision}</span>}
        {retrospective && <InfoTip className="badge play-retrospective" trigger="Retrospective">
          Recorded after execution: no original plan, thesis, initial stop or initial-risk R.</InfoTip>}
        {plannedAfterExecution && !retrospective && <PostHocBadge />}
      </span></div>
    </fieldset>
    {!retrospective && <PlanNotices draft={draft} onChange={onChange} readOnly={readOnly} lockDirection={lockDirection} maxLeverage={maxLeverage} maintenanceMargin={maintenanceMargin}
      filledEntries={filled} />}
    <CapitalContext accounts={enabledAccounts} portfolios={portfolios} draft={{ ...draft, accountId }} retrospective={retrospective}
      {...(!paper && !retrospective && ['draft', 'planned', 'paused', 'open'].includes(status) ? { openRisk: (scope: string, reference: string) =>
        <><OpenRiskLine api={api} scope={scope} reference={reference} playId={playId} accountId={accountId} draft={draft} reloadKey={openRiskKey} />
          <LossLimitLine load={loss} /></> } : {})} />
    {!readOnly && (onRiskChange || paper) && (suggestions || sizingStatus === 'failed') && <SuggestionsPanel plan={suggestions} sizing={sizing}
      status={sizingStatus} onRetry={onRetrySizing} draft={draft} leverage={leverage} units={units}
      lossLimit={lossMessage}
      onSize={size => onChange({ ...draft, size })} onLevel={acceptLevel} {...(onRiskChange && !paper ? { onRiskChange } : {})}
      onLeverage={next => leverageChange.request(String(next))} />}
    {leverageChange.dialog}
    <div className="workspace" data-testid="workspace">
      <div ref={leftColumn} className="left-column" data-testid="left-column">
        <ChartPanel entries={retrospective ? [] : draft.entries} selectedId={selectedId} onSelect={id => {
          setSelectedId(id)
          setSelectionRequest(current => current + 1)
        }} instrument={draft.instrument} instrumentName={instrumentName} venue={account ? venues.name(account.venueId) : null} direction={draft.direction}
        intervals={account ? venues.find(account.venueId)?.intervals : undefined} priceStep={priceStep}
        streamable={!paper && account ? venues.can(account.venueId, 'stream') : false}
        marketContext={!paper && account ? venues.can(account.venueId, 'marketContext') : false}
        leverage={retrospective ? 1 : leverageOf(draft.leverage)} liquidation={retrospective ? null : estimatedLiquidation(draft.entries, draft.direction, leverageOf(draft.leverage), maxLeverage, maintenanceMargin)}
        source={account && venues.can(account.venueId, 'candles') && draft.instrumentSource === 'venue' ? { api, accountId: account.id } : null}
        onEntriesChange={entries => planChange({ ...draft, entries })}
        drawings={drawingKey ? draft.drawings[drawingKey] : undefined}
        onDrawingsChange={drawings => { if (drawingKey) planChange({ ...draft, drawings: { ...draft.drawings, [drawingKey]: drawings } }) }}
        editable={!readOnly} onCapture={addCapture} onShowEvidence={showEvidence} stopEvidence={retrospective ? undefined : stopEvidence}
        fills={chartFills} tradeDates={isEndedStatus(status) && !!chartFills?.length} stopHistory={retrospective ? undefined : stopHistory} />
        <PlayJournal notes={draft.notes} onChange={notes => onChange({ ...draft, notes: readOnly ? { ...draft.notes, review: notes.review } : notes })}
          execution={execution} keepExecutionMounted={paper} readOnly={readOnly} retrospective={retrospective} status={status}
          structuredReview={draft.structuredReview}
          onStructuredReviewChange={structuredReview => onChange({ ...draft, structuredReview })}
          evidence={draft.evidence} onEvidenceChange={updateEvidence} evidenceImages={evidenceImages} evidenceRequest={evidenceRequest} executionRequest={executionRequest}
          reviewReceipt={reviewReceipt} journalSave={journalSave} nextActions={offeredActions} log={log} reviewCompletion={reviewCompletion} mistakeTags={mistakeTags}
          rule={!readOnly && !retrospective && (status === 'draft' || status === 'planned' || status === 'paused') ? ruleControls : undefined} planRule={planRule ?? null} />
      </div>
      {retrospective ? <section className="panel retrospective-position" aria-label="No original plan"><h2>No original plan</h2>{retrospectiveReceipt}</section>
        : readOnly ? <fieldset className="plays-readonly-position" disabled><legend className="sr-only">Position (read-only)</legend>
        <PositionEditor onLeverageChange={leverageChange.request} draft={draft} onChange={planChange} selectedId={selectedId} selectionRequest={selectionRequest} onSelect={setSelectedId} maxLeverage={maxLeverage} maintenanceMargin={maintenanceMargin} units={units} availableBudget={available} checkBudget={false} filledEntries={filled} />
      </fieldset> : <PositionEditor onLeverageChange={leverageChange.request} draft={draft} onChange={onChange} selectedId={selectedId} selectionRequest={selectionRequest} onSelect={setSelectedId}
        maxLeverage={maxLeverage} maintenanceMargin={maintenanceMargin} instrumentName={instrumentName} units={units} availableBudget={available} checkBudget={status === 'draft'}
        marks={marks} filledEntries={filled} />}
    </div>
    {!retrospective && <PositionSummary draft={draft} units={units} instrumentName={instrumentName} riskReference={riskReference} fills={fills}
      costs={!paper && account && !venues.isManual(account.venueId) ? costAssumptions[account.venueId] ?? null : null} />}
  </section>
}
