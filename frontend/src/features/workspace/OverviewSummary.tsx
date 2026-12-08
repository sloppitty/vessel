import type { ReactNode } from 'react'
import type { Overview, WorkspaceApi } from '@/api/workspace'
import type { OverviewQuery, OverviewSummaryDocument } from '@/api/overview-summary'
import { useVenues } from '@/api/venues'
import { Button } from '@/components/ui/button'
import { useApiRead } from '@/lib/use-api-read'
import { decimalSign } from '@/lib/decimal'
import { PortfolioIcon } from './PortfolioIcon'
import { VenueLogo } from '@/components/venues/VenueBadge'
import { balanceShare } from './overview-share'
import { money, unknownPositionsNote } from '@/lib/format'
import './overview-summary.css'
import { NativeSelect } from '@/components/ui/native-select'
import { CoverageBadge, NominalUsdTag, SummaryCoverageBadge } from './CoverageBadge'
import { Time } from '@/components/ui/time'
import { InfoTip } from '@/components/ui/info-tip'



const signClass = (value: string | null) => {
  const sign = decimalSign(value)
  return sign === 0 ? '' : sign < 0 ? 'overview-negative' : 'overview-positive'
}
/** `beforeSummary` renders between the metric tiles and the Summary table. `workspaceNote` is the workspace API's scope note,
 * shown verbatim in the Summary's one disclosure. */
export function OverviewSummary({ api, query, onQuery, reloadGeneration, fallback, accountCount, beforeSummary, workspaceNote, extraMetric }: {
  api: WorkspaceApi; query: OverviewQuery; onQuery: (query: OverviewQuery) => void; reloadGeneration: number; fallback: Overview; accountCount: number
  beforeSummary?: ReactNode; workspaceNote?: string
  /** One more tile after the metric tiles, such as open risk. */
  extraMetric?: ReactNode
}) {
  const venues = useVenues()
  // A reload of the same grouping, period and scope keeps the last good summary on screen until the new one arrives.
  const summary = useApiRead(api, JSON.stringify([query.groupBy, query.period, query.scope]), (client, signal) => client.overviewSummary(query, signal),
    { fallback: 'The change could not be completed. Try again.', reloadKey: reloadGeneration, keepPrevious: 'reload' })
  const document: OverviewSummaryDocument | null = summary.data
  const current = document ? { document } : summary.error ? { error: summary.error } : null
  const totals = document?.totals
  // The existing owner-wide endpoint is a fallback only while the All read loads. Never show All amounts under a narrower scope.
  const loadingAll = !current && query.scope === 'all'
  const balance = totals?.balance.amountUsd ?? (loadingAll ? fallback.totals.totalBalanceUsd : null)
  const available = totals?.available.amountUsd ?? (loadingAll ? fallback.totals.availableBalanceUsd : null)
  return <>
    <section className="workspace-stat-grid overview-metrics" aria-label="Scoped overview totals" aria-busy={summary.loading}>
      <div className="shell-panel metric"><span className="metric-label">Total balance<NominalUsdTag /></span><strong>{money(balance)}</strong>
        {totals ? <SummaryCoverageBadge value={totals.balance} label="Balance" /> : loadingAll && <CoverageBadge label="Balance" noun="enabled account"
          covered={fallback.totals.balanceAccountCount} total={accountCount} status={fallback.totals.balanceCoverage} />}</div>
      <div className="shell-panel metric"><span className="metric-label">Available balance</span><strong>{money(available)}</strong>
        {totals ? <SummaryCoverageBadge value={totals.available} label="Availability" /> : loadingAll && <CoverageBadge label="Availability" noun="enabled account"
          covered={fallback.totals.availableBalanceAccountCount} total={accountCount} status={fallback.totals.availableBalanceCoverage} />}</div>
      <div className="shell-panel metric"><span className="metric-label">Enabled accounts</span><strong>{totals?.accountCount ?? accountCount}</strong></div>
      <div className="shell-panel metric"><span className="metric-label">Perpetual positions</span><strong>{totals?.openPositionCount ?? (loadingAll ? fallback.totals.openPositionCount ?? '—' : '—')}</strong>
        {(totals ? totals.openPositionCount === null : loadingAll && fallback.totals.openPositionCount === null) && <small title={unknownPositionsNote}>Positions unknown: no complete snapshot</small>}
        <small className={signClass(totals?.unrealizedPnl.amountUsd ?? null)}>{money(totals?.unrealizedPnl.amountUsd ?? null)} unrealized</small>
        {totals?.unrealizedPnlAsOfUtc && <small>at last refresh <Time at={totals.unrealizedPnlAsOfUtc} /><InfoTip label="About unrealized at last refresh">
          Venue-reported figures from each account's latest refresh, not live prices; the time is the oldest refresh included. Activity marks open positions at current prices.</InfoTip></small>}
        {totals && <SummaryCoverageBadge value={totals.unrealizedPnl} label="Unrealized" />}</div>
      <div className="shell-panel metric"><span className="metric-label">{api.tradingMode === 'paper' ? 'Simulated executions' : 'Imported executions'}</span><strong>{api.tradingMode === 'paper' ? totals?.paperExecutionCount ?? '—' : totals?.importedFillCount ?? (loadingAll ? fallback.totals.importedFillCount : '—')}</strong></div>
      {extraMetric}
    </section>
    {beforeSummary}
    <section className="shell-panel overview-summary" aria-label="Overview summary">
      <header className="shell-panel-heading"><h2>Summary</h2><div className="overview-summary-controls">
        <div className="overview-group-toggle" role="group" aria-label="Summary grouping">{(['portfolio', 'account'] as const).map(group => <Button key={group} variant={query.groupBy === group ? 'secondary' : 'ghost'} size="sm" aria-pressed={query.groupBy === group} onClick={() => onQuery({ ...query, groupBy: group })}>By {group}</Button>)}</div>
        <label>Result period<NativeSelect value={query.period} autoComplete="off" onChange={e => onQuery({ ...query, period: e.target.value as OverviewQuery['period'] })}><option value="7">Last 7 days</option><option value="30">Last 30 days</option><option value="90">Last 90 days</option><option value="all">All retained history</option></NativeSelect></label>
      </div></header>
      {!current && <div className="workspace-loading" role="status">Loading summary…</div>}
      {current?.error && <div className="workspace-alert" role="alert">{current.error}<Button variant="ghost" size="sm" onClick={summary.reload}>Retry summary</Button></div>}
      {current?.document && <>
        {!current.document.rows.length ? <p className="workspace-empty small-empty">No enabled accounts in this scope.</p> : <div className="overview-summary-scroll"><table className="overview-summary-table"><caption className="sr-only">Overview summary by {query.groupBy}</caption><thead><tr><th scope="col">Name</th><th scope="col">Balance</th><th scope="col">Available</th><th scope="col">Share of total</th><th scope="col">Open positions</th><th scope="col">Realized result</th></tr></thead><tbody>
          {current.document.rows.map(row => {
            const share = balanceShare(row.shareOfBalance)
            return <tr key={row.id} onClick={() => onQuery({ ...query, scope: row.id })}>
              <th scope="row"><button className="overview-summary-name" aria-label={`Scope overview to ${row.name}`} onClick={e => { e.stopPropagation(); onQuery({ ...query, scope: row.id }) }}>
                {row.icon ? <PortfolioIcon icon={row.icon} /> : row.venueId ? <VenueLogo venueId={row.venueId} size="md" /> : null}<span>{row.name}<small>{row.venueId ? venues.name(row.venueId) : `${row.totals.accountCount} ${row.totals.accountCount === 1 ? 'account' : 'accounts'}`}</small></span>
              </button></th>
              <td><span>{money(row.totals.balance.amountUsd)}</span><SummaryCoverageBadge value={row.totals.balance} label={`${row.name} balance`} /></td>
              <td><span>{money(row.totals.available.amountUsd)}</span><SummaryCoverageBadge value={row.totals.available} label={`${row.name} availability`} /></td>
              <td><span title={row.shareOfBalance ? `${row.shareOfBalance.numerator} / ${row.shareOfBalance.denominator} · rounded for display` : 'Share unavailable'}>{share.label}</span><span className="overview-share-track" aria-hidden="true"><span style={{ width: share.width }} /></span></td>
              <td>{row.totals.openPositionCount === null ? <span title={unknownPositionsNote}>Positions unknown</span> : <span>{row.totals.openPositionCount}</span>}<span className={signClass(row.totals.unrealizedPnl.amountUsd)}>{money(row.totals.unrealizedPnl.amountUsd)} unrealized</span><SummaryCoverageBadge value={row.totals.unrealizedPnl} label={`${row.name} unrealized`} /></td>
              <td><span className={signClass(row.totals.realizedResult.amountUsd)}>{money(row.totals.realizedResult.amountUsd)}</span><SummaryCoverageBadge value={row.totals.realizedResult} operations label={`${row.name} realized`} /></td>
            </tr>
          })}
        </tbody></table></div>}
        {current.document.omittedGroupCount > 0 && <p className="overview-omitted">+{current.document.omittedGroupCount} {current.document.omittedGroupCount === 1 ? 'group' : 'groups'}, included in totals</p>}
        <div className="overview-realized-total">Scope realized result <strong className={signClass(current.document.totals.realizedResult.amountUsd)}>{money(current.document.totals.realizedResult.amountUsd)}</strong><SummaryCoverageBadge value={current.document.totals.realizedResult} operations label="Realized" /></div>
      </>}
      {(current?.document || workspaceNote) && <details className="operation-scope"><summary>About these numbers</summary>
        {current?.document && <p className="workspace-scope-note">{current.document.scopeNote}</p>}
        {workspaceNote && workspaceNote !== current?.document?.scopeNote && <p className="workspace-scope-note">{workspaceNote}</p>}
        {current?.document && <><p className="workspace-scope-note">Window ends <Time at={current.document.asOfUtc} style="datetime-seconds" />{current.document.fromUtc
          ? <>, starts <Time at={current.document.fromUtc} style="datetime-seconds" /></> : ', all retained history'}.</p>{(['balance', 'available', 'unrealizedPnl', 'realizedResult'] as const).flatMap(name => current.document!.totals[name].coverage.reasons.map((r, i) => <p className="workspace-scope-note" key={`${name}-${i}`}>{name}: {r.count} · {r.reason}</p>))}</>}
      </details>}
    </section>
  </>
}
