import type { MonitorEvent } from '@/api/monitor'

/**
 * The groups of stored reads the shell reloads apart. `overview`: the Overview document and summary (accounts, balances,
 * totals, recent fills). `monitor`: the monitor summary. `plays`: Play lists and counts, the open Play, its execution and
 * open risk. `activity`: position operations and their fills, import conflicts and history coverage. `review`: Review.
 */
export type ReadArea = 'overview' | 'monitor' | 'plays' | 'activity' | 'review'
export const readAreas: readonly ReadArea[] = ['overview', 'monitor', 'plays', 'activity', 'review']

/** Stored reads one change made stale: some areas, for one account (and Play) or, with a null account, for every one. */
export interface ReadScope { areas: readonly ReadArea[]; accountId: string | null; playId: string | null }

/** Everything, for every account: the owner's Reload, a stream reset, a missed window or an event type not known here. */
export const everything: ReadScope = { areas: readAreas, accountId: null, playId: null }

const execution: readonly ReadArea[] = ['overview', 'plays', 'activity', 'review']
/**
 * The reads each event type can change; a type missing here reloads everything. A monitor run can import fills that no
 * event announces (unlinked ones) and update balances, so the account's run events reload all of its reads. Only owner
 * Checks emit `monitor.run-completed`: a scheduled run that imports only unlinked fills still announces nothing, and
 * those fills appear on the next reload.
 */
const eventAreas: Readonly<Record<string, readonly ReadArea[]>> = {
  'execution.filled': execution,
  'execution.link-changed': execution,
  'link.needs-confirmation': execution,
  'play.opened': readAreas,
  'play.closed': readAreas,
  'play.status-changed': readAreas,
  'discrepancy.opened': ['monitor', 'plays'],
  'discrepancy.unverifiable': ['monitor', 'plays'],
  'discrepancy.resolved': ['monitor', 'plays'],
  'credential.expiring': ['monitor', 'overview'],
  'monitor.state-changed': readAreas,
  'monitor.run-completed': readAreas,
}

/** The stored reads one monitor event can change, for its account and Play when it names them. */
export function eventScope(event: Pick<MonitorEvent, 'type' | 'subject'>): ReadScope {
  const areas = Object.hasOwn(eventAreas, event.type) ? eventAreas[event.type]! : null
  // An unknown type, or an event without an account, may concern anything.
  if (!areas || !event.subject.accountId) return everything
  return { areas, accountId: event.subject.accountId, playId: event.subject.playId }
}

/** Merges scopes into the fewest distinct ones; a scope for every account covers the same areas for one account. */
export function mergeScopes(scopes: readonly ReadScope[]): ReadScope[] {
  const merged = new Map<string, ReadScope>()
  for (const scope of scopes) {
    const id = JSON.stringify([scope.accountId, scope.playId])
    const known = merged.get(id)
    merged.set(id, known ? { ...known, areas: readAreas.filter(area => known.areas.includes(area) || scope.areas.includes(area)) } : scope)
  }
  const global = merged.get(JSON.stringify([null, null]))
  if (global?.areas.length === readAreas.length) return [global]
  return [...merged.values()]
}

type Counts = Readonly<Record<ReadArea, number>>
const zero: Counts = { overview: 0, monitor: 0, plays: 0, activity: 0, review: 0 }

/**
 * Reload generations by area. A view passes the generation of its scope to its reads as their reload key, so a change
 * to another account or Play leaves it alone. Generations only grow.
 */
export interface ReadGenerations {
  /** Every change: for views over every account. */
  total: Counts
  /** Changes for every account. */
  global: Counts
  /** Changes for one account, with or without a Play. */
  accounts: Readonly<Record<string, Counts>>
  /** Changes for one account that name no Play. */
  accountWide: Readonly<Record<string, Counts>>
  /** `plays` changes for one Play. */
  plays: Readonly<Record<string, number>>
}
export const initialGenerations: ReadGenerations = { total: zero, global: zero, accounts: {}, accountWide: {}, plays: {} }

const add = (counts: Counts | undefined, areas: readonly ReadArea[]): Counts => {
  const next = { ...counts ?? zero }
  for (const area of areas) next[area] += 1
  return next
}

/** The generations after `scopes` changed. */
export function invalidate(state: ReadGenerations, scopes: readonly ReadScope[]): ReadGenerations {
  let next = state
  for (const { areas, accountId, playId } of scopes) {
    if (areas.length === 0) continue
    next = { ...next, total: add(next.total, areas) }
    if (accountId === null) { next = { ...next, global: add(next.global, areas) }; continue }
    next = { ...next, accounts: { ...next.accounts, [accountId]: add(next.accounts[accountId], areas) } }
    if (playId === null) next = { ...next, accountWide: { ...next.accountWide, [accountId]: add(next.accountWide[accountId], areas) } }
    else if (areas.includes('plays')) next = { ...next, plays: { ...next.plays, [playId]: (next.plays[playId] ?? 0) + 1 } }
  }
  return next
}

/** The generation of each area for a view of one account, or of every account when `accountId` is null. */
export function generationsFor(state: ReadGenerations, accountId: string | null = null): Counts {
  if (accountId === null) return state.total
  const own = state.accounts[accountId] ?? zero
  return { overview: state.global.overview + own.overview, monitor: state.global.monitor + own.monitor, plays: state.global.plays + own.plays,
    activity: state.global.activity + own.activity, review: state.global.review + own.review }
}

/**
 * The generation of an open Play's execution read. It changes with any `plays` change on the Play's account, another
 * Play's included: the read also shows the account's unlinked orders, venue position and fill allocations.
 */
export function executionGeneration(state: ReadGenerations, accountId: string) {
  return generationsFor(state, accountId).plays
}

/** The `plays` generation of one saved Play's stored record: changes for every account, for its account without a Play, and for itself. */
export function playGeneration(state: ReadGenerations, accountId: string, playId: string) {
  return state.global.plays + (state.accountWide[accountId]?.plays ?? 0) + (state.plays[playId] ?? 0)
}

/** The account a scope filter names (`account:{id}`), or null for every account, a portfolio or unassigned accounts. */
export function scopeAccount(scope: string | undefined): string | null {
  return scope?.startsWith('account:') ? scope.slice('account:'.length) : null
}
