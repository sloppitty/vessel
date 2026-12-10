import { useEffect, useRef, useState } from 'react'
import type { BrokerAccount, WorkspaceApi } from '@/api/workspace'
import { ApiError, errorMessage } from '@/api/errors'
import type { NotificationInput } from '@/components/notifications/notifications'

type RefreshAccount = Pick<BrokerAccount, 'id' | 'name'>

/** How often one account's refresh is retried after the API answers "venue busy" (trk #210). */
export const VENUE_BUSY_RETRIES = 3

/**
 * Milliseconds to wait before retrying a refresh that Vessel's own venue request budget refused (429 `venue-busy`), or null
 * for any other failure. Other 429s (a running check or the cooldown) are not retried.
 */
function venueBusyWait(cause: unknown): number | null {
  if (!(cause instanceof ApiError) || cause.status !== 429 || cause.code !== 'venue-busy') return null
  const wait = Date.parse(cause.retryAtUtc ?? '') - Date.now()
  return Number.isFinite(wait) ? Math.min(60_000, Math.max(1_000, wait)) : 5_000
}

/** Resolves after `ms`, or at once when `signal` aborts; either way it leaves no timer or listener behind. */
function pause(ms: number, signal: AbortSignal) {
  return new Promise<void>(resolve => {
    const abort = () => { clearTimeout(timer); resolve() }
    const timer = setTimeout(() => { signal.removeEventListener('abort', abort); resolve() }, ms)
    signal.addEventListener('abort', abort, { once: true })
  })
}

export function useAccountRefresh({ api, refreshable, reload, notify }: {
  api: WorkspaceApi; refreshable: BrokerAccount[]; reload: () => void; notify: (input: NotificationInput) => string
}) {
  const sessionRef = useRef<{
    api: WorkspaceApi; controller: AbortController; busy: boolean; queued: RefreshAccount[]; activeIds: Set<string>
  } | null>(null)
  const [state, setState] = useState<{
    api: WorkspaceApi; accountId: string; progress: { current: number; total: number } | null
  } | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    sessionRef.current = { api, controller, busy: false, queued: [], activeIds: new Set() }
    return () => controller.abort()
  }, [api])
  const cancel = () => sessionRef.current?.controller.abort()

  async function run(accounts: RefreshAccount[], batch: boolean) {
    const session = sessionRef.current
    if (!session || session.api !== api || session.busy || session.controller.signal.aborted || !accounts.length) return
    session.busy = true
    session.activeIds = new Set(accounts.map(account => account.id))
    const { signal } = session.controller
    const current = () => !signal.aborted && sessionRef.current === session
    const failures: string[] = []
    // Accounts the venue budget still refused after every retry: not failures, so a batch lists them apart.
    const busy: string[] = []
    let retried = false
    try {
      for (const [index, account] of accounts.entries()) {
        if (!current()) return
        setState({ api, accountId: account.id, progress: batch ? { current: index + 1, total: accounts.length } : null })
        for (let attempt = 0; ; attempt++) {
          try { await api.sync(account.id, signal); break }
          catch (cause) {
            if (!current()) return
            const wait = venueBusyWait(cause)
            if (wait !== null && attempt < VENUE_BUSY_RETRIES) {
              // Vessel's own venue budget is spent: nothing failed, so wait for it to refill and try again.
              retried = true
              const seconds = Math.ceil(wait / 1000)
              notify({ tone: 'warning', key: 'account-refresh',
                message: `${account.name ? `${account.name}: ` : ''}The venue is busy. Retrying the refresh in ${seconds} second${seconds === 1 ? '' : 's'}.` })
              await pause(wait, signal)
              if (!current()) return
              continue
            }
            if (wait !== null) busy.push(account.name)
            else failures.push(account.name)
            if (!batch) notify(wait !== null
              ? { tone: 'warning', key: 'account-refresh', message: 'The venue is still busy. Try the refresh again shortly.' }
              : { tone: 'error', key: 'account-refresh', message: errorMessage(cause, 'The venue refresh did not complete.') })
            break
          }
        }
      }
      if (current()) {
        if (batch) notify({ tone: failures.length ? 'error' : busy.length ? 'warning' : 'success', key: 'account-refresh',
          message: `${accounts.length - failures.length - busy.length} of ${accounts.length} accounts refreshed.` +
            (failures.length ? ` Failed: ${failures.join(', ')}.` : '') + (busy.length ? ` Venue busy: ${busy.join(', ')}.` : '') })
        else if (!failures.length && !busy.length) notify({ tone: 'success', ...retried ? { key: 'account-refresh' } : {},
          message: 'Account refreshed. Recent execution facts remain unassigned to plays.' })
      }
    } finally {
      session.busy = false
      session.activeIds.clear()
      if (current()) {
        setState(null); reload()
        if (session.queued.length) void run(session.queued.splice(0), true)
      }
    }
  }
  function enqueue(account: RefreshAccount) {
    const session = sessionRef.current
    if (!session || session.api !== api || session.controller.signal.aborted ||
      session.activeIds.has(account.id) || session.queued.some(queued => queued.id === account.id)) return
    session.queued.push(account)
    if (!session.busy) void run(session.queued.splice(0), true)
  }
  return {
    refreshing: state?.api === api ? state.accountId : null,
    refreshProgress: state?.api === api ? state.progress : null,
    sync: (id: string) => run([{ id, name: '' }], false),
    refreshAll: () => run(refreshable, true),
    enqueue,
    cancel,
  }
}
