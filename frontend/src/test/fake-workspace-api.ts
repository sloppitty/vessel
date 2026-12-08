import { vi } from 'vitest'
import { createWorkspaceApi, type WorkspaceApi } from '@/api/workspace'
import type { TradingMode } from '@/api/paper'
import { credentialsFixture } from './identity-fixture'

/** Every member the real client has, read from it so the fake follows the interface. */
const members = Object.keys(createWorkspaceApi(credentialsFixture)) as (keyof WorkspaceApi)[]

/**
 * A complete `WorkspaceApi` test double. Each member a test does not override is a mock that rejects with "<name> is not
 * stubbed", so a read the test does not care about fails like an unavailable endpoint and never reaches the network.
 * `forTradingMode` returns this fake for its own mode and a fake with the same overrides for the other.
 */
export function fakeWorkspaceApi(overrides: Partial<WorkspaceApi> = {}): WorkspaceApi {
  const unstubbed = Object.fromEntries(members.map(name => [name, vi.fn(() => Promise.reject(new Error(`${name} is not stubbed`)))])) as unknown as WorkspaceApi
  const mode: TradingMode = overrides.tradingMode ?? 'real'
  const fake: WorkspaceApi = {
    ...unstubbed,
    forTradingMode: vi.fn((next: TradingMode) => next === mode ? fake : fakeWorkspaceApi({ ...overrides, tradingMode: next })),
    ...overrides,
    tradingMode: mode,
  }
  return fake
}
