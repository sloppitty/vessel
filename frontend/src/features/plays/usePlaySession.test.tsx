import { act, renderHook, waitFor } from '@testing-library/react'
import { useState, type ReactNode } from 'react'
import { describe, expect, it, vi } from 'vitest'
import type { SavedPlay } from '@/api/plays'
import type { WorkspaceApi } from '@/api/workspace'
import { NotificationProvider } from '@/components/notifications/NotificationProvider'
import { savedPlayFixture } from '@/test/workspace-fixture'
import { draftFromSaved, savedState, type PlaysSession } from './saved'
import { usePlaySession } from './usePlaySession'

const wrapper = ({ children }: { children: ReactNode }) => <NotificationProvider>{children}</NotificationProvider>

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>(done => { resolve = done })
  return { promise, resolve }
}

function sessionFor(play: SavedPlay, title = play.summary.title): PlaysSession {
  const draft = draftFromSaved(play, [])
  return { view: 'editor', draft: { ...draft, title }, saved: savedState(play, draft), observedPlay: null }
}

const playA = savedPlayFixture
const playB: SavedPlay = { ...savedPlayFixture, summary: { ...savedPlayFixture.summary, id: '33333333-4444-5555-6666-777777777777', title: 'Other idea' } }
const noRequest = { id: null, restore: false, key: undefined, onHandled: undefined }

function renderSession(initialApi: WorkspaceApi, initial: PlaysSession) {
  const published: PlaysSession[] = []
  const view = renderHook(({ api }: { api: WorkspaceApi }) => {
    const [session, setSession] = useState(initial)
    const editor = usePlaySession({ api, session, onSession: next => { published.push(next); setSession(next) }, workRef: undefined,
      visible: true, unsaved: false, planBlocked: () => false, request: noRequest })
    return { editor, session, setSession }
  }, { wrapper, initialProps: { api: initialApi } })
  return { ...view, published }
}

describe('usePlaySession', () => {
  it('ignores a late save response after the shell switched the editor to another Play', async () => {
    const response = deferred<SavedPlay>()
    const api = { tradingMode: 'live', updatePlay: vi.fn(() => response.promise), uploadEvidence: vi.fn(), deleteEvidence: vi.fn() } as unknown as WorkspaceApi
    const { result, published } = renderSession(api, sessionFor(playA, 'Edited title'))
    let saved: Promise<unknown> = Promise.resolve()
    act(() => { saved = result.current.editor.save() })
    expect(result.current.editor.busy).toBe('save')
    expect(api.updatePlay).toHaveBeenCalledWith(playA.summary.id, expect.objectContaining({ expectedVersion: 1 }))
    // Another screen replaces the session while the save is in flight.
    act(() => result.current.setSession(sessionFor(playB)))
    await act(async () => {
      response.resolve({ ...playA, summary: { ...playA.summary, title: 'Edited title', version: 2 } })
      await expect(saved).resolves.toBeNull()
    })
    expect(result.current.session.saved?.summary.id).toBe(playB.summary.id)
    expect(result.current.session.observedPlay).toBeNull()
    expect(published).toEqual([])
    expect(result.current.editor.busy).toBeNull()
  })

  it('applies a save response on the same Play, keeping the edits made while it saved', async () => {
    const response = deferred<SavedPlay>()
    const api = { tradingMode: 'live', updatePlay: vi.fn(() => response.promise) } as unknown as WorkspaceApi
    const { result } = renderSession(api, sessionFor(playA, 'Edited title'))
    let saved: Promise<unknown> = Promise.resolve()
    act(() => { saved = result.current.editor.save() })
    act(() => result.current.editor.update({ draft: { ...result.current.session.draft, title: 'Typed meanwhile' } }))
    await act(async () => {
      response.resolve({ ...playA, summary: { ...playA.summary, title: 'Edited title', version: 2 } })
      await saved
    })
    expect(result.current.session.saved?.summary.version).toBe(2)
    expect(result.current.session.draft.title).toBe('Typed meanwhile')
  })

  it('aborts an open on unmount and never publishes its answer', async () => {
    let signal: AbortSignal | undefined
    const play = deferred<SavedPlay>()
    const api = {
      tradingMode: 'live',
      play: vi.fn((_id: string, given?: AbortSignal) => { signal = given; return play.promise }),
      evidence: vi.fn(() => Promise.resolve([])),
    } as unknown as WorkspaceApi
    const { result, unmount, published } = renderSession(api, { ...sessionFor(playA), view: 'list' })
    let opened: Promise<boolean> = Promise.resolve(true)
    act(() => { opened = result.current.editor.open(playB.summary.id) })
    expect(signal?.aborted).toBe(false)
    unmount()
    expect(signal?.aborted).toBe(true)
    play.resolve(playB)
    await expect(opened).resolves.toBe(false)
    expect(published).toEqual([])
  })

  it('drops a status change answered after the API was replaced and frees the work guard for the new API', async () => {
    const answer = deferred<SavedPlay>()
    const first = { tradingMode: 'live', changePlayStatus: vi.fn(() => answer.promise) } as unknown as WorkspaceApi
    const second = { tradingMode: 'live' } as unknown as WorkspaceApi
    const { result, rerender, published } = renderSession(first, sessionFor(playA))
    let changed: Promise<void> = Promise.resolve()
    act(() => { changed = result.current.editor.changeStatus({ status: 'paused' }) })
    expect(result.current.editor.busy).toBe('status')
    rerender({ api: second })
    await waitFor(() => expect(result.current.editor.busy).toBeNull())
    expect(result.current.editor.working()).toBe(false)
    await act(async () => {
      answer.resolve({ ...playA, summary: { ...playA.summary, status: 'paused', version: 2 } })
      await changed
    })
    expect(published).toEqual([])
    expect(result.current.session.saved?.summary.status).toBe('draft')
  })
})
