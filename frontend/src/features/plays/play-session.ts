/**
 * The Plays editor's session state (frontend review P6): which owner action runs, which dialog is open, and the
 * generation that decides whether a late response may still change the editor.
 *
 * Owner actions (save, status changes, review, open, delete) take a ticket when they start. A response applies only
 * while the ticket is current: no unmount or API replacement cancelled the session since (`epoch`), and the editor
 * still holds the Play the action started on (`play`). An action that itself moves the editor to another Play, a
 * first save, adopts it. A dialog an action started from closes, or shows its error, only if no other dialog was
 * opened or closed meanwhile (`dialog.token`).
 */
export type WorkKind = 'save' | 'status' | 'open' | 'delete' | 'manual'
export type DialogKind = null | 'revision' | 'pause' | 'cancel' | 'delete' | 'history' | 'preflight' | 'unresolved' | 'return-open'

export interface PlaySessionState {
  /** Moves on every cancellation; a ticket from an earlier epoch never applies. */
  epoch: number
  /** The saved Play the editor holds, or null for an unsaved draft or the list. */
  play: string | null
  busy: WorkKind | null
  /** Every open or close is a new token, so an action can tell whether its dialog is still the one shown. */
  dialog: { kind: DialogKind; token: number }
  dialogError: string | null
  navigationError: string | null
}

export type PlaySessionAction =
  /** Unmount or API replacement: work in flight stops applying and nothing shows as busy. */
  | { type: 'cancel' }
  /** The editor now holds this saved Play (or none). */
  | { type: 'play'; id: string | null }
  | { type: 'begin'; kind: WorkKind }
  | { type: 'finish' }
  | { type: 'dialog'; kind: DialogKind }
  /** Closes the dialog only if it is still the one with this token. */
  | { type: 'close-dialog'; token: number }
  | { type: 'dialog-error'; message: string | null }
  | { type: 'navigation-error'; message: string | null }

export const initialPlaySessionState: PlaySessionState = {
  epoch: 0, play: null, busy: null, dialog: { kind: null, token: 0 }, dialogError: null, navigationError: null,
}

export function reducePlaySession(state: PlaySessionState, action: PlaySessionAction): PlaySessionState {
  switch (action.type) {
    case 'cancel': return { ...state, epoch: state.epoch + 1, busy: null }
    case 'play': return state.play === action.id ? state : { ...state, play: action.id }
    case 'begin': return state.busy === action.kind ? state : { ...state, busy: action.kind }
    case 'finish': return state.busy === null ? state : { ...state, busy: null }
    case 'dialog': return { ...state, dialog: { kind: action.kind, token: state.dialog.token + 1 }, dialogError: null }
    case 'close-dialog': return state.dialog.token === action.token ? reducePlaySession(state, { type: 'dialog', kind: null }) : state
    case 'dialog-error': return state.dialogError === action.message ? state : { ...state, dialogError: action.message }
    case 'navigation-error': return state.navigationError === action.message ? state : { ...state, navigationError: action.message }
  }
}

/** What an owner action started from. */
export interface PlaySessionTicket {
  epoch: number
  play: string | null
  dialog: { kind: DialogKind; token: number }
}

export const ticketOf = (state: PlaySessionState): PlaySessionTicket => ({ epoch: state.epoch, play: state.play, dialog: state.dialog })

/** The action moved the editor to `play` itself (a first save); its later steps still apply there. */
export const adoptPlay = (ticket: PlaySessionTicket, play: string | null): PlaySessionTicket => ({ ...ticket, play })

/** A response may change the editor only if nothing cancelled the session and it still holds the same saved Play id. Switching between unsaved drafts (or A to B to A) is not detected here: the shared work lock prevents it. */
export const isCurrent = (state: PlaySessionState, ticket: PlaySessionTicket) => state.epoch === ticket.epoch && state.play === ticket.play

/** An action's error belongs in its dialog only while that dialog is still the one shown (History shows none). */
export const ownsDialog = (state: PlaySessionState, ticket: PlaySessionTicket) =>
  state.dialog.token === ticket.dialog.token && ticket.dialog.kind !== null && ticket.dialog.kind !== 'history'

/**
 * A synchronous store around the reducer: async actions read the state as it is now, not as their render saw it,
 * and React reads it through `useSyncExternalStore`.
 */
export interface PlaySessionStore {
  get: () => PlaySessionState
  dispatch: (action: PlaySessionAction) => void
  subscribe: (listener: () => void) => () => void
}

export function createPlaySessionStore(initial: PlaySessionState = initialPlaySessionState): PlaySessionStore {
  let state = initial
  const listeners = new Set<() => void>()
  return {
    get: () => state,
    dispatch(action) {
      const next = reducePlaySession(state, action)
      if (next === state) return
      state = next
      for (const listener of [...listeners]) listener()
    },
    subscribe(listener) {
      listeners.add(listener)
      return () => { listeners.delete(listener) }
    },
  }
}
