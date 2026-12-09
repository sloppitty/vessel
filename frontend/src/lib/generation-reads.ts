/**
 * One read at a time for a view whose stored data a reload generation marks stale.
 *
 * The returned `request()` starts a read when the generation moved since the last read started. A read in flight is never
 * aborted for a new generation: it finishes, and if the generation moved meanwhile one more read follows, however many
 * generations passed. Nothing starts once `signal` is aborted; the caller aborts it on unmount, sign-out or a replaced API.
 *
 * `read` runs synchronously inside `request()`, with the generation it reads for. `answered` names a generation the caller
 * already holds an answer for, so the first `request()` for it reads nothing.
 */
export function generationReads<G>(signal: AbortSignal, generation: () => G, read: (generation: G) => Promise<unknown>,
  answered?: { generation: G }) {
  let last = answered
  let running = false
  const request = () => {
    if (signal.aborted || running) return
    const value = generation()
    if (last && Object.is(last.generation, value)) return
    last = { generation: value }
    running = true
    const settle = () => { running = false; request() }
    let pending: Promise<unknown>
    try { pending = read(value) } catch (cause) { pending = Promise.reject(cause) }
    pending.then(settle, settle)
  }
  return request
}
