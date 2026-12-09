// Real API JSON written by backend ApiContractFixtureTests (Vessel.Integration.Tests) from the synthetic golden journal
// and a delivered test notification. The backend test fails when its responses drift from these files; this test fails
// when the browser's request paths or guards disagree with them. Regenerate with VESSEL_UPDATE_CONTRACT_FIXTURES=1.
import { describe, expect, it } from 'vitest'
import { activityFillsPath, activityPath, isActivityFills, isActivityPage, type ActivityQuery } from '@/api/activity'
import { isInAppNotification, isNotificationClaim, isNotificationFrame, isNotificationHead, isNotificationPage, isNotificationPreferences,
  isNotificationReadAll, isNotificationsStatus, notificationPagePath, type NotificationQuery } from '@/api/notifications'
import { isOverviewSummary, overviewSummaryPath, type OverviewQuery } from '@/api/overview-summary'
import { isPlayCounts, isPlayExecution, isPlayHistory, isPlayList, isSavedPlay, playCountsPath, playListPath, type PlayListQuery } from '@/api/plays'
import { isReviewDocument, isReviewExclusions, isReviewProcessPage, reviewExclusionsPath, reviewPath, reviewProcessPath, type ReviewQuery } from '@/api/review'
import activityRaw from './activity-api.json?raw'
import notificationsRaw from './notifications-api.json?raw'
import overviewRaw from './overview-summary-api.json?raw'
import playsRaw from './plays-api.json?raw'
import reviewRaw from './review-api.json?raw'

/** A recorded request: the path the backend test requested and the response body. */
interface Exchange { path: string; body: Record<string, unknown> }
/** The named recordings of one file; a missing name fails here rather than as an undefined body later. */
function load<K extends string>(raw: string, names: readonly K[]): Record<K, Exchange> {
  const fixture = JSON.parse(raw) as Record<string, Exchange>
  for (const name of names) if (typeof fixture[name]?.path !== 'string') throw new Error(`The fixture has no recorded ${name}.`)
  return fixture as Record<K, Exchange>
}
const plays = load(playsRaw, ['listAll', 'listProgress', 'counts', 'closedPlay', 'openPlay', 'closedExecution', 'openExecution', 'history'])
const activity = load(activityRaw, ['page', 'accountPage', 'linkedFills', 'openFills'])
const review = load(reviewRaw, ['document', 'exclusions', 'unanswered', 'currentWeek'])
const overview = load(overviewRaw, ['byPortfolio', 'byAccount'])
const notifications = load(notificationsRaw, ['head', 'unreadPage', 'claim', 'read', 'allPage', 'preferences', 'readAll'])
// Stream frames carry no request path of their own.
const notificationFrames = JSON.parse(notificationsRaw) as { streamStatus: unknown; streamNotification: unknown }
const param = (path: string, name: string) => new URL(path, 'http://vessel.test').searchParams.get(name) ?? ''
const id = (path: string) => /\/api\/plays\/([\da-f-]{36})/.exec(path)?.[1] ?? ''

describe('Plays API contract fixture', () => {
  it('builds the recorded paths and accepts every response with the browser guards', () => {
    const all: PlayListQuery = { view: 'all' }, progress: PlayListQuery = { view: 'progress' }
    expect(playListPath(all)).toBe(plays.listAll.path)
    expect(playListPath(progress)).toBe(plays.listProgress.path)
    expect(playCountsPath({})).toBe(plays.counts.path)
    expect(isPlayList(plays.listAll.body, all)).toBe(true)
    expect(isPlayList(plays.listProgress.body, progress)).toBe(true)
    expect(isPlayCounts(plays.counts.body)).toBe(true)
    expect(isSavedPlay(plays.closedPlay.body)).toBe(true)
    expect(isSavedPlay(plays.openPlay.body)).toBe(true)
    expect(isPlayExecution(plays.closedExecution.body)).toBe(true)
    expect(isPlayExecution(plays.openExecution.body)).toBe(true)
    expect(isPlayHistory(plays.history.body)).toBe(true)
  })
  it('records the golden journal rows, so an empty or renamed response cannot pass', () => {
    expect(plays.listAll.body).toMatchObject({ view: 'all', page: 1, totalCount: 9 })
    expect(plays.listAll.body.plays).toHaveLength(9)
    expect(plays.listProgress.body.plays).toEqual([expect.objectContaining({ status: 'open', direction: 'short', instrument: 'ETH' }),
      expect.objectContaining({ status: 'planned', direction: 'long', instrument: 'BTC' })])
    expect(plays.listAll.body.plays).toContainEqual(expect.objectContaining({ id: id(plays.closedPlay.path), status: 'closed',
      outcome: { state: 'scored', exitAtUtc: expect.any(String), resultUsd: '9.8', estimatedR: '1.96', reason: null } }))
    expect(plays.counts.body).toEqual({ drafts: 0, progress: 2, review: 7, reviewed: 0, closed: 7, cancelled: 0, all: 9, unresolved: 0 })
    expect(plays.closedPlay.body).toMatchObject({ summary: { id: id(plays.closedPlay.path), status: 'closed', instrument: 'BTC', venueId: 'hyperliquid',
      tradingMode: 'real' }, plan: { direction: 'long', entries: [{ id: 'e1', stops: [{ id: 's1', value: '95' }] }] } })
    expect(plays.openPlay.body).toMatchObject({ summary: { id: id(plays.openPlay.path), status: 'open', direction: 'short' } })
    expect(plays.closedExecution.body).toMatchObject({ playId: id(plays.closedExecution.path), status: 'closed',
      totals: { enteredQuantity: '1', exitedQuantity: '1', openQuantity: '0', closedPnlUsd: '10', venueNetUsd: '9.8', local: { netUsd: '9.8' } } })
    expect(plays.closedExecution.body.links).toHaveLength(2)
    expect(plays.openExecution.body).toMatchObject({ playId: id(plays.openExecution.path), status: 'open',
      totals: { enteredQuantity: '2', openQuantity: '2', local: { netUsd: null } } })
    expect(plays.history.body).toMatchObject({ revisions: [{ number: 1 }] })
  })
})

describe('Activity API contract fixture', () => {
  const accountId = param(activity.accountPage.path, 'accountId')
  it('builds the recorded paths and accepts every response with the browser guards', () => {
    const page: ActivityQuery = { page: 1, pageSize: 50 }, account: ActivityQuery = { accountId, page: 1, pageSize: 5 }
    expect(activityPath(page)).toBe(activity.page.path)
    expect(activityPath(account)).toBe(activity.accountPage.path)
    expect(isActivityPage(activity.page.body, page)).toBe(true)
    expect(isActivityPage(activity.accountPage.body, account)).toBe(true)
    for (const fills of [activity.linkedFills, activity.openFills]) {
      const operationId = param(fills.path, 'operationId')
      expect(activityFillsPath(accountId, operationId)).toBe(fills.path)
      expect(isActivityFills(fills.body, accountId, operationId)).toBe(true)
    }
  })
  it('records linked, unassigned and marked operations and their execution rows', () => {
    expect(activity.page.body).toMatchObject({ page: 1, pageSize: 50, totalCount: 13, scopeCount: 13,
      facets: { contracts: ['AVAX', 'BTC', 'DOGE', 'ETH', 'SOL', 'XRP'] } })
    const operations = activity.page.body.operations as Record<string, unknown>[]
    expect(operations.filter(op => op.playAssociation === 'linked')).toHaveLength(8)
    // AVAX is marked by the journal's fixed mark (130), never a live venue price.
    expect(operations[0]).toMatchObject({ contractId: 'AVAX', direction: 'long', status: 'open', playAssociation: 'unassigned', playId: null,
      unrealizedPnlUsd: '200', unrealizedPnlSource: 'mark', unrealizedPnlMarkPrice: '130' })
    // One account's first page of five of its nine operations.
    expect(activity.accountPage.body).toMatchObject({ page: 1, pageSize: 5, totalCount: 9 })
    expect(activity.accountPage.body.operations).toHaveLength(5)
    expect((activity.accountPage.body.operations as Record<string, unknown>[]).every(op => op.accountId === accountId)).toBe(true)
    expect(activity.linkedFills.body).toMatchObject({ omittedFillCount: 0, fills: [{ role: 'entry', quantity: '1' }, { role: 'exit', quantity: '1' }] })
    expect(activity.openFills.body.fills).toHaveLength(3)
  })
})

describe('Review API contract fixture', () => {
  const query: ReviewQuery = { period: 'all', portfolio: 'all' }
  it('builds the recorded paths and accepts every response with the browser guards', () => {
    expect(reviewPath(query)).toBe(review.document.path)
    expect(reviewExclusionsPath(query)).toBe(review.exclusions.path)
    expect(reviewProcessPath(query, { lane: 'unanswered' })).toBe(review.unanswered.path)
    expect(isReviewDocument(review.document.body)).toBe(true)
    expect(isReviewExclusions(review.exclusions.body)).toBe(true)
    expect(isReviewProcessPage(review.unanswered.body)).toBe(true)
    expect(reviewPath({ ...query, week: 'current' })).toBe(review.currentWeek.path)
    expect(isReviewDocument(review.currentWeek.body)).toBe(true)
    // The guard accepts a missing `week`; the recording must carry it, so a renamed field cannot pass unnoticed.
    expect(review.currentWeek.body).toHaveProperty('week')
    expect(review.currentWeek.body.week).toMatchObject({ start: expect.any(String), data: expect.any(String) })
  })
  it('records the golden journal figures', () => {
    expect(review.document.body).toMatchObject({ tradingMode: 'real', period: 'all', currency: 'USD',
      metrics: { count: 6, wins: 2, losses: 3, scratches: 1, net: '0.9' },
      coverage: { closedCandidates: 7, incompleteExecutions: 1, openPlays: 1, unassignedFills: 9 } })
    expect(review.document.body.plays).toHaveLength(6)
    expect(review.exclusions.body).toMatchObject({ total: 1, items: [{ instrument: 'ETH', reasons: [expect.stringContaining('not all of its executions')] }] })
    expect(review.unanswered.body).toMatchObject({ total: 6, nextOffset: null })
  })
})

describe('Overview summary API contract fixture', () => {
  const byPortfolio: OverviewQuery = { groupBy: 'portfolio', period: '30', scope: 'all' }
  const byAccount: OverviewQuery = { groupBy: 'account', period: 'all', scope: 'all' }
  it('builds the recorded paths and accepts every response with the browser guards', () => {
    expect(overviewSummaryPath(byPortfolio)).toBe(overview.byPortfolio.path)
    expect(overviewSummaryPath(byAccount)).toBe(overview.byAccount.path)
    expect(isOverviewSummary(overview.byPortfolio.body, byPortfolio)).toBe(true)
    expect(isOverviewSummary(overview.byAccount.body, byAccount)).toBe(true)
  })
  it('records enabled accounts only, grouped both ways, with each group share of the balance', () => {
    for (const summary of [overview.byPortfolio.body, overview.byAccount.body])
      expect(summary).toMatchObject({ tradingMode: 'real', totalGroupCount: 2, omittedGroupCount: 0,
        totals: { accountCount: 2, balance: { amountUsd: '1500' }, realizedResult: { amountUsd: expect.any(String) } } })
    expect(overview.byPortfolio.body.rows).toEqual([
      expect.objectContaining({ name: 'Swing', icon: 'folder', venueId: null, shareOfBalance: { numerator: '1000', denominator: '1500' } }),
      expect.objectContaining({ id: 'unassigned', shareOfBalance: { numerator: '500', denominator: '1500' } })])
    expect(overview.byAccount.body.rows).toEqual([expect.objectContaining({ name: 'Gross', venueId: 'hyperliquid', icon: null }),
      expect.objectContaining({ name: 'Net', venueId: 'risex', icon: null })])
  })
})

describe('Notifications API contract fixture', () => {
  const unread: NotificationQuery = { tab: 'unread', page: 1, pageSize: 25 }, all: NotificationQuery = { tab: 'all', page: 1, pageSize: 25 }
  it('builds the recorded paths and accepts every response with the browser guards', () => {
    expect(notificationPagePath(unread)).toBe(notifications.unreadPage.path)
    expect(notificationPagePath(all)).toBe(notifications.allPage.path)
    expect(isNotificationHead(notifications.head.body)).toBe(true)
    expect(isNotificationPage(notifications.unreadPage.body, unread)).toBe(true)
    expect(isNotificationPage(notifications.allPage.body, all)).toBe(true)
    expect(isNotificationsStatus(notificationFrames.streamStatus)).toBe(true)
    expect(isNotificationFrame(notificationFrames.streamNotification)).toBe(true)
    expect(isNotificationClaim(notifications.claim.body)).toBe(true)
    expect(isNotificationReadAll(notifications.readAll.body)).toBe(true)
    expect(isInAppNotification(notifications.read.body)).toBe(true)
    expect(isNotificationPreferences(notifications.preferences.body)).toBe(true)
  })
  it('records one delivered notification from unread to read', () => {
    const item = { kind: 'test', category: 'test', severity: 'info', content: { title: 'Test notification' } }
    expect(notifications.head.body).toMatchObject({ unreadCount: 1, enabled: true })
    expect(notifications.unreadPage.body).toMatchObject({ total: 1, unreadTotal: 1, allTotal: 1, items: [{ ...item, state: 'unread', readAt: null }] })
    expect(notificationFrames.streamStatus).toMatchObject({ state: 'ready', unreadCount: 1 })
    expect(notificationFrames.streamNotification).toMatchObject({ unreadCount: 1, notification: { ...item, state: 'unread' } })
    expect(notifications.claim.body).toMatchObject({ more: 0, popups: [item] })
    expect(notifications.readAll.body).toEqual({ read: 1 })
    expect(notifications.read.body).toMatchObject({ ...item, state: 'read', readAt: expect.any(String) })
    expect(notifications.allPage.body).toMatchObject({ total: 1, unreadTotal: 0, items: [{ state: 'read' }] })
    expect(notifications.preferences.body).toMatchObject({ enabled: true, minimumSeverity: 'info', revision: 0 })
  })
})

describe('API contract fixtures and renamed fields', () => {
  /** The body with one field renamed, as a backend rename would send it. */
  const renamed = (body: Record<string, unknown>, from: string) => {
    const { [from]: value, ...rest } = body
    return { ...rest, [`${from}Renamed`]: value }
  }
  it('rejects a recorded response once one of its fields is renamed', () => {
    expect(isPlayList(renamed(plays.listAll.body, 'totalCount'), { view: 'all' })).toBe(false)
    expect(isSavedPlay(renamed(plays.closedPlay.body, 'summary'))).toBe(false)
    expect(isPlayExecution(renamed(plays.closedExecution.body, 'totals'))).toBe(false)
    expect(isActivityPage(renamed(activity.page.body, 'retainedFillCount'), { page: 1, pageSize: 50 })).toBe(false)
    expect(isReviewDocument(renamed(review.document.body, 'metrics'))).toBe(false)
    expect(isOverviewSummary(renamed(overview.byAccount.body, 'totals'), { groupBy: 'account', period: 'all', scope: 'all' })).toBe(false)
    expect(isNotificationHead(renamed(notifications.head.body, 'unreadCount'))).toBe(false)
  })
})
