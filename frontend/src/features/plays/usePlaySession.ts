import { useCallback, useEffect, useRef, useState, useSyncExternalStore, type RefObject } from 'react'
import { errorMessage } from '@/api/errors'
import type { WorkspaceApi } from '@/api/workspace'
import type { SavedPlay, StatusRequest, UnresolvedReason } from '@/api/plays'
import { useNotifications } from '@/components/notifications/notifications'
import { emptyManualDraft } from './manual'
import type { PlayLogChange } from './log-draft'
import type { ReviewAction } from './ReviewCompletion'
import {
  createPlaysSession, draftFromSaved, fieldsToSave, hasUnsavedPlayWork, isDirty, loadSavedPlay, mergeSavedEvidence, observedPlayVersion,
  savedState, syncEvidence, type PlaysSession, type SavedState,
} from './saved'
import { adoptPlay, createPlaySessionStore, isCurrent, ownsDialog, ticketOf, type DialogKind, type PlaySessionTicket, type WorkKind } from './play-session'

const failed = 'The change could not be completed. Try again.'
const playOf = (session: PlaysSession) => session.saved?.summary.id ?? null

export type ResolutionRequest = { kind: 'declare'; reason: UnresolvedReason; note: string } | { kind: 'return'; note: string }

/** The shell's request to open a Play, from another page or the breadcrumb. */
export interface PlayRequest {
  id: string | null | undefined
  /** Breadcrumb restoration waits for this owner to confirm any discard before the shell changes location. */
  restore: boolean
  /** The shell's identity for this request: asking for the same Play again is a new request. Returned when handled. */
  key: unknown
  onHandled: ((opened?: boolean, key?: unknown) => void) | undefined
}

/**
 * The Plays editor's owner actions and the session they change (frontend review P6). State and transitions are the
 * reducer in `play-session.ts`; this hook adds what needs React or the API: the shared work guard, the shell session,
 * the open request's abort, and the shell's open requests.
 *
 * Unmount and API replacement cancel the session: reads in flight abort, and no response from before notifies,
 * closes a dialog or changes the session.
 */
export function usePlaySession({ api, session, onSession, workRef, visible, unsaved, planBlocked, request }: {
  api: WorkspaceApi
  session: PlaysSession
  onSession: (session: PlaysSession) => void
  /** Shared with shell actions that could replace the session, before disabled controls render. */
  workRef: RefObject<symbol | null> | undefined
  visible: boolean
  /** The editor has work that opening another Play would discard. */
  unsaved: boolean
  /** Says why the plan cannot be saved or planned, if it cannot; true when blocked. */
  planBlocked: (current: PlaysSession) => boolean
  request: PlayRequest
}) {
  const [store] = useState(createPlaySessionStore)
  const state = useSyncExternalStore(store.subscribe, store.get)
  const latest = useRef(session)
  useEffect(() => {
    latest.current = session
    store.dispatch({ type: 'play', id: playOf(session) })
  })
  const replace = useCallback((next: PlaysSession) => {
    latest.current = next
    store.dispatch({ type: 'play', id: playOf(next) })
    onSession(next)
  }, [onSession, store])
  const update = useCallback((next: Partial<PlaysSession>) => replace({ ...latest.current, ...next }), [replace])
  const current = useCallback(() => latest.current, [])

  const activeWork = useRef(workRef ?? { current: null as symbol | null })
  const liveApi = useRef<WorkspaceApi | null>(null)
  const openController = useRef<AbortController | null>(null)
  const requestAttempt = useRef<number | null>(null)
  // Every shell request is its own generation, a repeat of the same Play or a new connection included: a response, the
  // discard confirmed for it and its acknowledgement belong to the request that started them, never to a later one.
  // Declared before the request effect below.
  const requestGeneration = useRef(0)
  useEffect(() => { requestGeneration.current++ }, [request.id, request.restore, request.key, api])
  useEffect(() => {
    const controllerRef = openController
    const work = activeWork.current
    liveApi.current = api
    work.current = null
    requestAttempt.current = null
    store.dispatch({ type: 'cancel' })
    return () => { liveApi.current = null; store.dispatch({ type: 'cancel' }); work.current = null; controllerRef.current?.abort() }
  }, [api, activeWork, store])
  /** Whether this render's API is still the page's, and the page is mounted. */
  const live = useCallback(() => liveApi.current === api, [api])
  const mounted = useCallback(() => liveApi.current !== null, [])
  /** Whether any owner action holds the shared work guard right now. */
  const working = useCallback(() => activeWork.current.current !== null, [])

  // Acquire synchronously, before React renders disabled controls. Only the owner may release.
  const beginWork = useCallback((kind: WorkKind) => {
    if (!live() || activeWork.current.current) return null
    const owner = Symbol(kind)
    activeWork.current.current = owner
    store.dispatch({ type: 'begin', kind })
    return () => {
      if (activeWork.current.current !== owner) return
      activeWork.current.current = null
      if (live()) store.dispatch({ type: 'finish' })
    }
  }, [live, store])
  const ticket = () => ticketOf(store.get())
  const applies = (taken: PlaySessionTicket) => isCurrent(store.get(), taken)

  // Errors appear as popup notifications; a newer one replaces the last, and starting another action clears it.
  const { notify, dismiss } = useNotifications()
  const setError = useCallback((message: string | null) => {
    if (message) notify({ tone: 'error', key: 'plays-error', message })
    else dismiss('plays-error')
  }, [notify, dismiss])
  const openDialog = (kind: DialogKind) => store.dispatch({ type: 'dialog', kind })
  const closeDialog = () => store.dispatch({ type: 'dialog', kind: null })
  const setDialogError = (message: string | null) => store.dispatch({ type: 'dialog-error', message })
  const setNavigationError = (message: string | null) => store.dispatch({ type: 'navigation-error', message })
  const closeIntended = (taken: PlaySessionTicket) => store.dispatch({ type: 'close-dialog', token: taken.dialog.token })
  const actionError = (cause: unknown, taken: PlaySessionTicket) => {
    const message = errorMessage(cause, failed)
    if (ownsDialog(store.get(), taken)) setDialogError(message)
    else setError(message)
  }

  // A version identifies the whole saved document, not just its lifecycle.
  const accept = useCallback((play: SavedPlay) => {
    if (!live()) return false
    const { draft: currentDraft, saved: before } = latest.current
    if (!before || before.summary.id !== play.summary.id || before.summary.accountId !== play.summary.accountId ||
      play.summary.version < observedPlayVersion(latest.current, api)) return false
    const observedPlay = { api, id: play.summary.id, accountId: play.summary.accountId, version: play.summary.version, conflict: false }
    const stored = draftFromSaved(play, currentDraft.evidence)
    const next = { ...savedState(play, stored), evidenceIds: before.evidenceIds }
    if (next.fieldsKey !== before.fieldsKey) {
      if (isDirty(currentDraft, before)) {
        update({ observedPlay: { ...observedPlay, conflict: true } })
        return true
      }
      update({ saved: next, draft: stored, observedPlay })
    } else {
      update({ saved: next, observedPlay })
    }
    return true
  }, [api, live, update])

  // While mounted, every log change, a departed page's included, applies to this page's current session (1.2).
  const applyLog = useCallback((change: PlayLogChange) => update({ log: change(latest.current.log) }), [update])

  /** Saves the draft and its evidence. Returns the saved state, or null when the save failed. */
  async function save(reason?: string): Promise<SavedState | null> {
    const finish = beginWork('save')
    if (!finish) return null
    try { return await saveDraft(reason) } finally { finish() }
  }

  /** The caller owns the shared work guard, including a save followed by planning. */
  async function saveDraft(reason?: string): Promise<SavedState | null> {
    const taken = ticket()
    const { draft: sent, saved: before } = latest.current
    if (!sent.accountId) { setError('Choose an account before saving.'); return null }
    if (api.tradingMode === 'paper' && sent.instrumentSource !== 'venue') { setError('Paper plays require a supported venue instrument. Manual labels cannot be simulated.'); return null }
    if (planBlocked(latest.current)) return null
    setError(null); setDialogError(null)
    try {
      const fields = fieldsToSave(sent, before?.summary.status, new Date(), before?.plan ?? null)
      const play = before
        ? await api.updatePlay(before.summary.id, { ...fields, expectedVersion: before.summary.version, ...(reason ? { revisionReason: reason } : {}) })
        : await api.createPlay(fields)
      if (!applies(taken)) return null
      if (before && play.summary.version < observedPlayVersion(latest.current, api)) {
        setError('The Play was saved, but this response is older than the latest known Play. Reload the current saved Play before saving again.')
        return null
      }
      update({ observedPlay: { api, id: play.summary.id, accountId: play.summary.accountId, version: play.summary.version,
        conflict: latest.current.observedPlay?.conflict ?? false } })
      const synced = await syncEvidence(api, play.summary.id, sent.evidence, before?.evidenceIds ?? [])
      if (!applies(taken)) return null
      if (play.summary.version < observedPlayVersion(latest.current, api)) {
        setError('The Play changed again while saving. Reload the current saved Play before saving again.')
        return null
      }
      const stored = draftFromSaved(play, synced.evidence)
      const saved = savedState(play, stored)
      const next = { ...saved, evidenceIds: [...saved.evidenceIds, ...synced.pendingDeletes] }
      // Edits made while saving stay; only their evidence learns its server identity.
      // A name the save generated reaches the heading too, unless the owner started typing one meanwhile.
      const draft = latest.current.draft
      const named = !sent.title.trim() && !draft.title.trim() && play.summary.title ? { title: play.summary.title } : {}
      update({
        saved: next,
        observedPlay: { api, id: play.summary.id, accountId: play.summary.accountId, version: play.summary.version, conflict: false },
        draft: draft === sent ? stored : { ...draft, ...named, evidence: mergeSavedEvidence(draft.evidence, synced.evidence) },
      })
      if (synced.error) setError(`The play was saved, but an image did not sync: ${errorMessage(synced.error, failed)} Save again to retry.`)
      closeIntended(taken)
      return next
    } catch (cause) {
      if (!applies(taken)) return null
      actionError(cause, taken)
      return null
    }
  }

  async function changeStatus(change: StatusRequest) {
    const finish = beginWork('status')
    if (!finish) return
    let taken = ticket()
    try {
      let saved = latest.current.saved
      if (change.status === 'planned' && planBlocked(latest.current)) return
      if (change.status === 'planned' && (saved?.summary.status ?? 'draft') === 'draft' && (!saved || isDirty(latest.current.draft, saved))) {
        saved = await saveDraft()
        if (!saved) return
        // The save moved the editor to the Play it created.
        taken = adoptPlay(taken, saved.summary.id)
        if (isDirty(latest.current.draft, saved)) { setError('Changes made during saving are still unsaved. Save them before planning.'); return }
      }
      if (!saved) return
      setError(null); setDialogError(null)
      const play = await api.changePlayStatus(saved.summary.id, saved.summary.version, change)
      if (!applies(taken)) return
      accept(play)
      closeIntended(taken)
    } catch (cause) {
      if (!applies(taken)) return
      actionError(cause, taken)
    } finally {
      finish()
    }
  }

  /** Complete review, Review again or No review needed, on the version the owner sees (phase 1, 1.2). */
  async function reviewAction(action: ReviewAction) {
    const saved = latest.current.saved
    if (!saved) return
    const finish = beginWork('status')
    if (!finish) return
    const taken = ticket()
    try {
      setError(null)
      const send = action === 'complete' ? api.completeReview : action === 'reopen' ? api.reopenReview : api.noReviewNeeded
      const play = await send(saved.summary.id, saved.summary.version)
      if (!applies(taken)) return
      accept(play)
    } catch (cause) {
      if (!applies(taken)) return
      setError(errorMessage(cause, 'The review could not be updated. Try again.'))
    } finally {
      finish()
    }
  }

  /**
   * Declare an Open Play unresolved, or return an Unresolved one to Open (phase 1, 1.3a), on the version the owner sees.
   * Only the owner does this; nothing here reads account flatness or the monitor.
   */
  async function resolution(change: ResolutionRequest) {
    const saved = latest.current.saved
    if (!saved) return
    const finish = beginWork('status')
    if (!finish) return
    const taken = ticket()
    try {
      setError(null); setDialogError(null)
      const play = change.kind === 'declare'
        ? await api.declareUnresolved(saved.summary.id, saved.summary.version, change.reason, change.note)
        : await api.returnToOpen(saved.summary.id, saved.summary.version, change.note)
      if (!applies(taken)) return
      accept(play)
      closeIntended(taken)
    } catch (cause) {
      if (!applies(taken)) return
      actionError(cause, taken)
    } finally {
      finish()
    }
  }

  async function remove() {
    const saved = latest.current.saved
    if (!saved) return
    const finish = beginWork('delete')
    if (!finish) return
    const taken = ticket()
    setDialogError(null)
    try {
      await api.deletePlay(saved.summary.id)
      if (!applies(taken)) return
      closeDialog()
      update({ ...createPlaysSession(), manual: emptyManualDraft() })
    } catch (cause) {
      if (!applies(taken)) return
      setDialogError(errorMessage(cause, failed))
    } finally {
      finish()
    }
  }

  /** `wanted` is checked after loading: a request the shell cleared or superseded meanwhile never replaces the editor. */
  async function open(id: string, restore = false, wanted: () => boolean = () => true): Promise<boolean> {
    const before = latest.current
    const discarding = hasUnsavedPlayWork(before)
    if (discarding) {
      if (!restore) {
        setNavigationError('Keep your current work. Save or explicitly discard it before opening the requested Play.')
        return false
      }
      if (working() || !window.confirm('Discard unsaved Play work and open this Play?')) return false
    }
    const finish = beginWork('open')
    if (!finish) return false
    const taken = ticket()
    openController.current?.abort()
    const controller = new AbortController()
    openController.current = controller
    setError(null)
    try {
      const loaded = await loadSavedPlay(api, id, controller.signal)
      if (!applies(taken) || controller.signal.aborted || !wanted()) return false
      if (latest.current.draft !== before.draft || latest.current.manual !== before.manual || latest.current.log !== before.log) {
        setNavigationError('Your edits made while loading were kept. Save them before trying the requested Play again.')
        return false
      }
      if (before.saved?.summary.id === id && loaded.saved.summary.version < observedPlayVersion(latest.current, api)) {
        setNavigationError('This response is older than the latest known Play. Retry opening the current saved Play.')
        return false
      }
      // A confirmed discard covers the previous Play's log entry too, so returning to it never resurrects that entry.
      update({ view: 'editor', ...loaded, manual: emptyManualDraft(), ...(discarding ? { log: undefined } : {}), observedPlay: {
        api, id, accountId: loaded.saved.summary.accountId, version: loaded.saved.summary.version, conflict: false,
      } })
      setNavigationError(null)
      return true
    } catch (cause) {
      if (applies(taken) && !controller.signal.aborted) { setError(errorMessage(cause, failed)); setNavigationError(errorMessage(cause, failed)) }
      return false
    } finally {
      controller.abort()
      finish()
    }
  }

  const { id: requestedPlayId, restore: requestedPlayRestore, key: requestedPlayKey, onHandled: onRequestedPlayHandled } = request
  const { busy } = state
  const savedId = session.saved?.summary.id
  useEffect(() => {
    if (!requestedPlayId) { requestAttempt.current = null; return }
    if (!visible && !requestedPlayRestore) return
    const generation = requestGeneration.current, key = requestedPlayKey
    const wanted = () => mounted() && requestGeneration.current === generation
    if (requestAttempt.current === generation || busy) return
    if (savedId === requestedPlayId) {
      update({ view: 'editor' })
      requestAttempt.current = generation
      onRequestedPlayHandled?.(true, key)
      return
    }
    if (unsaved && !requestedPlayRestore) return
    let active = true
    // Claimed when it starts, not when queued: a rerun that cancels the queued start must be able to queue it again.
    queueMicrotask(() => {
      if (!active || requestAttempt.current === generation) return
      requestAttempt.current = generation
      void open(requestedPlayId, requestedPlayRestore, wanted).then(success => {
        if ((success || requestedPlayRestore) && wanted()) onRequestedPlayHandled?.(success, key)
      })
    })
    return () => { active = false }
    // open reads the live session and guards edits made during loading.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [visible, requestedPlayId, requestedPlayRestore, requestedPlayKey, busy, unsaved, savedId, onRequestedPlayHandled, api, update])

  /** Opens the requested Play again after a failed attempt, as the same shell request. */
  function retryRequested() {
    if (!requestedPlayId) return
    const generation = requestGeneration.current, key = requestedPlayKey
    const wanted = () => mounted() && requestGeneration.current === generation
    void open(requestedPlayId, false, wanted).then(success => { if (success && wanted()) onRequestedPlayHandled?.(undefined, key) })
  }

  return {
    busy: state.busy, dialog: state.dialog.kind, dialogError: state.dialogError, navigationError: state.navigationError,
    current, update, replace, live, mounted, working, beginWork, accept, applyLog, setError, openDialog, closeDialog,
    save, changeStatus, reviewAction, resolution, remove, open, retryRequested,
  }
}
