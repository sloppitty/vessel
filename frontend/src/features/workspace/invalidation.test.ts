import { describe, expect, it } from 'vitest'
import { monitorEventFixture } from '@/test/monitor-fixture'
import {
  eventScope, everything, executionGeneration, generationsFor, initialGenerations, invalidate, mergeScopes, playGeneration, readAreas, scopeAccount,
} from './invalidation'

const subject = { ...monitorEventFixture.subject, accountId: 'a', playId: 'p' }
const filled = { type: 'execution.filled', subject }

describe('event-scoped invalidation', () => {
  it('reloads what a fill can change, for its account and Play only', () => {
    expect(eventScope(filled)).toEqual({ areas: ['overview', 'plays', 'activity', 'review'], accountId: 'a', playId: 'p' })
    expect(eventScope({ type: 'discrepancy.opened', subject })).toEqual({ areas: ['monitor', 'plays'], accountId: 'a', playId: 'p' })
    expect(eventScope({ type: 'monitor.state-changed', subject: { ...subject, playId: null } }))
      .toEqual({ areas: readAreas, accountId: 'a', playId: null })
  })

  it('reloads everything for an unknown type or an event without an account', () => {
    expect(eventScope({ type: 'something.new', subject })).toBe(everything)
    expect(eventScope({ type: 'toString', subject })).toBe(everything)
    expect(eventScope({ ...filled, subject: { ...subject, accountId: null } })).toBe(everything)
  })

  it('merges a burst into one scope per account and Play, and anything into a full reload', () => {
    const burst = Array.from({ length: 20 }, () => eventScope(filled))
    expect(mergeScopes(burst)).toEqual([eventScope(filled)])
    const discrepancy = eventScope({ type: 'discrepancy.opened', subject })
    expect(mergeScopes([eventScope(filled), discrepancy])).toEqual([{ areas: readAreas, accountId: 'a', playId: 'p' }])
    expect(mergeScopes([...burst, everything])).toEqual([everything])
  })

  it('moves only the generations of the scope it names', () => {
    const state = invalidate(initialGenerations, [eventScope(filled)])
    expect(generationsFor(state)).toEqual({ overview: 1, monitor: 0, plays: 1, activity: 1, review: 1 })
    expect(generationsFor(state, 'a')).toEqual({ overview: 1, monitor: 0, plays: 1, activity: 1, review: 1 })
    expect(generationsFor(state, 'b')).toEqual({ overview: 0, monitor: 0, plays: 0, activity: 0, review: 0 })
    expect(playGeneration(state, 'a', 'p')).toBe(1)
    expect(playGeneration(state, 'a', 'other')).toBe(0)
    // An account-wide change concerns every Play of the account; a full reload concerns everything.
    const accountWide = invalidate(state, [{ areas: readAreas, accountId: 'a', playId: null }])
    expect(playGeneration(accountWide, 'a', 'other')).toBe(1)
    expect(playGeneration(accountWide, 'b', 'other')).toBe(0)
    const full = invalidate(accountWide, [everything])
    expect(generationsFor(full, 'b')).toEqual({ overview: 1, monitor: 1, plays: 1, activity: 1, review: 1 })
    expect(playGeneration(full, 'b', 'other')).toBe(1)
  })

  it('moves the open Play\'s execution generation for another Play of its account, not its stored-Play generation', () => {
    const other = invalidate(initialGenerations, [eventScope({ ...filled, subject: { ...filled.subject, playId: 'other' } })])
    expect(playGeneration(other, 'a', 'p')).toBe(0)
    expect(executionGeneration(other, 'a')).toBe(1)
    expect(executionGeneration(other, 'b')).toBe(0)
  })

  it('reads the account of an account scope only', () => {
    expect(scopeAccount('account:a')).toBe('a')
    expect(scopeAccount('portfolio:x')).toBeNull()
    expect(scopeAccount('all')).toBeNull()
    expect(scopeAccount(undefined)).toBeNull()
  })
})
