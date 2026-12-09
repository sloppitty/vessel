import { describe, expect, it, vi } from 'vitest'
import {
  adoptPlay, createPlaySessionStore, initialPlaySessionState, isCurrent, ownsDialog, reducePlaySession, ticketOf, type PlaySessionAction, type PlaySessionState,
} from './play-session'

const run = (...actions: PlaySessionAction[]) => actions.reduce<PlaySessionState>(reducePlaySession, initialPlaySessionState)

describe('Plays session reducer', () => {
  it('marks one kind of work busy until it finishes, and unchanged actions keep the same state', () => {
    const saving = run({ type: 'begin', kind: 'save' })
    expect(saving.busy).toBe('save')
    expect(reducePlaySession(saving, { type: 'begin', kind: 'save' })).toBe(saving)
    const done = reducePlaySession(saving, { type: 'finish' })
    expect(done.busy).toBeNull()
    expect(reducePlaySession(done, { type: 'finish' })).toBe(done)
  })

  it('cancels work in flight: a new epoch, nothing busy, dialog and navigation error kept', () => {
    const before = run({ type: 'play', id: 'a' }, { type: 'begin', kind: 'status' }, { type: 'dialog', kind: 'cancel' },
      { type: 'navigation-error', message: 'Retry' })
    const after = reducePlaySession(before, { type: 'cancel' })
    expect(after).toEqual({ ...before, epoch: before.epoch + 1, busy: null })
  })

  it('gives every dialog open and close a new token and clears the dialog error', () => {
    const open = run({ type: 'dialog', kind: 'revision' }, { type: 'dialog-error', message: 'Refused' })
    expect(open.dialog).toEqual({ kind: 'revision', token: 1 })
    expect(open.dialogError).toBe('Refused')
    const reopened = reducePlaySession(open, { type: 'dialog', kind: 'revision' })
    expect(reopened).toMatchObject({ dialog: { kind: 'revision', token: 2 }, dialogError: null })
    const closed = reducePlaySession(reopened, { type: 'dialog', kind: null })
    expect(closed.dialog).toEqual({ kind: null, token: 3 })
  })

  it('closes a dialog for an action only while it is still the one the action started from', () => {
    const open = run({ type: 'dialog', kind: 'pause' })
    expect(reducePlaySession(open, { type: 'close-dialog', token: open.dialog.token }).dialog.kind).toBeNull()
    const other = reducePlaySession(open, { type: 'dialog', kind: 'cancel' })
    expect(reducePlaySession(other, { type: 'close-dialog', token: open.dialog.token })).toBe(other)
  })

  it('shows an action error in its dialog only while that dialog is shown, never in History', () => {
    const pause = run({ type: 'dialog', kind: 'pause' })
    expect(ownsDialog(pause, ticketOf(pause))).toBe(true)
    expect(ownsDialog(reducePlaySession(pause, { type: 'dialog', kind: 'pause' }), ticketOf(pause))).toBe(false)
    const history = run({ type: 'dialog', kind: 'history' })
    expect(ownsDialog(history, ticketOf(history))).toBe(false)
    expect(ownsDialog(initialPlaySessionState, ticketOf(initialPlaySessionState))).toBe(false)
  })
})

describe('Plays session stale-response guard', () => {
  it('ignores a late save response after the editor switched to another Play', () => {
    const editing = run({ type: 'play', id: 'play-a' }, { type: 'begin', kind: 'save' })
    const ticket = ticketOf(editing)
    expect(isCurrent(editing, ticket)).toBe(true)
    const switched = reducePlaySession(editing, { type: 'play', id: 'play-b' })
    expect(isCurrent(switched, ticket)).toBe(false)
    // Back on the same Play, a response from the same epoch applies again.
    expect(isCurrent(reducePlaySession(switched, { type: 'play', id: 'play-a' }), ticket)).toBe(true)
  })

  it('ignores every response from before an unmount or API replacement', () => {
    const editing = run({ type: 'play', id: 'play-a' }, { type: 'begin', kind: 'open' })
    const ticket = ticketOf(editing)
    const cancelled = reducePlaySession(editing, { type: 'cancel' })
    expect(isCurrent(cancelled, ticket)).toBe(false)
    expect(isCurrent(reducePlaySession(cancelled, { type: 'play', id: 'play-a' }), ticket)).toBe(false)
  })

  it('lets a first save adopt the Play it created, so planning that follows still applies', () => {
    const draft = run({ type: 'begin', kind: 'status' })
    const ticket = ticketOf(draft)
    const saved = reducePlaySession(draft, { type: 'play', id: 'created' })
    expect(isCurrent(saved, ticket)).toBe(false)
    expect(isCurrent(saved, adoptPlay(ticket, 'created'))).toBe(true)
  })
})

describe('Plays session store', () => {
  it('reads the state synchronously and notifies only on a change', () => {
    const store = createPlaySessionStore()
    const listener = vi.fn()
    const unsubscribe = store.subscribe(listener)
    store.dispatch({ type: 'begin', kind: 'delete' })
    expect(store.get().busy).toBe('delete')
    store.dispatch({ type: 'begin', kind: 'delete' })
    expect(listener).toHaveBeenCalledTimes(1)
    unsubscribe()
    store.dispatch({ type: 'finish' })
    expect(store.get().busy).toBeNull()
    expect(listener).toHaveBeenCalledTimes(1)
  })
})
