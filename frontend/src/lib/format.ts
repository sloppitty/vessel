import type { BrokerAccount } from '@/api/workspace'
import type { DisplayZone } from './display-zone'
import { formatIn, zoneLabel } from './time'
// Formatting only. Authoritative amounts and aggregates arrive as decimal strings.
// Intl formats the original decimal string exactly; Number only estimates magnitude
// so tiny prices keep a few significant digits instead of rounding to zero.
const fractionDigits = (value: string, standard: number) => {
  const magnitude = Math.abs(Number(value))
  return magnitude !== 0 && magnitude < 10 ** -standard ? Math.min(100, Math.ceil(-Math.log10(magnitude)) + 4) : standard
}
const decimalString = (value: string) => value as Intl.StringNumericLiteral

const numberFormats = new Map<string, Intl.NumberFormat>()
/**
 * The one number formatter (phase 1, 1.6e): en-US grouping and decimals whatever the browser's language, cached per
 * option set. Display only; exact strings are never rewritten.
 */
export function numberFormat(options: Intl.NumberFormatOptions = {}) {
  const key = JSON.stringify(options)
  let found = numberFormats.get(key)
  if (!found) { found = new Intl.NumberFormat('en-US', options); numberFormats.set(key, found) }
  return found
}
export function money(value: string | null): string {
  if (value === null) return '—'
  return numberFormat({ style: 'currency', currency: 'USD', maximumFractionDigits: fractionDigits(value, 2) }).format(decimalString(value))
}
/** Prices keep the tick's decimals, or five significant digits with at least two decimals. Never coerce the value to Number. */
export function price(value: string | null, tick?: string | number | null): string {
  if (value === null) return '—'
  const tickParts = tick == null ? null : /^(\d+)(?:\.(\d+))?(?:e([+-]?\d+))?$/i.exec(String(tick))
  const tickCoefficient = tickParts ? tickParts[1]! + (tickParts[2] ?? '') : ''
  const tickDigits = /[1-9]/.test(tickCoefficient)
    ? Math.max(0, (tickParts![2]?.length ?? 0) - (tickCoefficient.match(/0+$/)?.[0].length ?? 0) - Number(tickParts![3] ?? 0)) : null
  const [, whole = '', fraction = '', exponent = '0'] = /^[+-]?(\d+)(?:\.(\d+))?(?:e([+-]?\d+))?$/i.exec(value) ?? []
  const first = (whole + fraction).search(/[1-9]/)
  const digits = Math.min(100, tickDigits ?? Math.max(2, first < 0 ? 2 : 5 - (whole.length - first + Number(exponent))))
  return numberFormat({ style: 'currency', currency: 'USD', minimumFractionDigits: tickDigits === null ? 2 : digits,
    maximumFractionDigits: digits }).format(decimalString(value))
}
export function amount(value: string): string {
  return numberFormat({ maximumFractionDigits: fractionDigits(value, 8) }).format(decimalString(value))
}
export const shortAddress = (value: string | null) => value === null ? 'Manual record' : `${value.slice(0, 6)}…${value.slice(-4)}`

// Review keeps its compact money precision, N/A label and UTC date profile.
/**
 * Review money: compact (two decimals, four below $1), but a non-zero value that would round to "$0" keeps its leading
 * digits, so its colour, which follows the exact value, never sits on a "$0" and a tiny loss never reads "-$0". Only exact
 * zero is "$0".
 */
export function reviewMoney(value: string | null, signed = false): string {
  if (value === null) return 'N/A'
  const standard = Number(value) !== 0 && Math.abs(Number(value)) < 1 ? 4 : 2
  return numberFormat({ style: 'currency', currency: 'USD', maximumFractionDigits: fractionDigits(value, standard),
    minimumFractionDigits: 0, signDisplay: signed ? 'exceptZero' : 'auto' }).format(decimalString(value))
}
/** One Play's signed result (venue net or Play-local) in Review. */
export const reviewResult = (value: string | null) => reviewMoney(value, true)
/** Review percent to one decimal. A value that rounds to zero reads "0.0%", never a signed zero. */
export function reviewPercent(value: string | null, fraction = false): string {
  if (value === null) return 'N/A'
  const formatted = numberFormat({ maximumFractionDigits: 1, minimumFractionDigits: 1, signDisplay: 'negative',
    ...(fraction ? { style: 'percent' as const } : {}) }).format(decimalString(value))
  return fraction ? formatted : `${formatted}%`
}
export const reviewMultiple = (value: string | null) => value === null ? 'N/A'
  : `${numberFormat({ maximumFractionDigits: 2, minimumFractionDigits: 2 }).format(decimalString(value))}×`
export const reviewDate = (at: string, year = false) => new Date(at).toLocaleDateString('en-GB', {
  day: 'numeric', month: 'short', ...(year ? { year: 'numeric' as const } : {}), timeZone: 'UTC',
})
/** A short, recognizable form of a venue source identity (public address or account index). Keep the full value in a title. */
export function shortSource(value: string | null | undefined): string | null {
  if (!value) return null
  if (/^0x[\da-f]{40}$/i.test(value)) return `${value.slice(0, 6)}…${value.slice(-4)}`
  if (/^\d+$/.test(value)) return value.length > 10 ? `#${value.slice(0, 4)}…${value.slice(-4)}` : `#${value}`
  return value.length > 16 ? `${value.slice(0, 8)}…${value.slice(-4)}` : value
}
/** Why a venue account's position count is unknown: as account detail says, no snapshot is not proof of zero exposure. */
export const unknownPositionsNote = 'No snapshot yet, or the latest read was incomplete; that is not proof of zero exposure.'
/** Where an account's normalized available balance comes from, in the words account pages use. */
export const availableSourceLabels = { paper: 'paper · virtual', wallet: 'wallet', margin: 'reported margin', withdrawable: 'reported withdrawal' } as const
/** When a reported figure was read, in the display zone: "as of 14:02 CEST", or "as of 18 Oct 14:02 CEST" on an earlier day. */
export function asOf(value: string, zone: DisplayZone, now = new Date()): string {
  const clock = `${formatIn(value, zone, 'time')} ${zoneLabel(value, zone)}`
  return `as of ${formatIn(value, zone, 'date') === formatIn(now, zone, 'date') ? clock : `${formatIn(value, zone, 'day')} ${clock}`}`
}
/** The account state shown in rows and detail. */
export const accountStatus = (account: BrokerAccount) => !account.isEnabled ? 'Disabled' : account.tradingMode === 'paper' ? 'Enabled' : account.syncStatus === 'manual' ? 'Manual' :
  account.syncStatus === 'synced' ? 'Read-only' : account.syncStatus === 'error' ? 'Refresh failed' : 'Not refreshed'

export const accountStatusTone = (account: BrokerAccount) => !account.isEnabled || account.syncStatus === 'error' ? 'warning-badge' :
  account.syncStatus === 'synced' ? 'positive-badge' : ''
