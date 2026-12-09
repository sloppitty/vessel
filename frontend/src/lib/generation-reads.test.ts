import { describe, expect, it } from 'vitest'
import { generationReads } from './generation-reads'

function deferred() {
  const reads: { generation: number; finish: () => void }[] = []
  const read = (generation: number) => new Promise<void>(resolve => { reads.push({ generation, finish: resolve }) })
  return { reads, read }
}
const settle = () => new Promise(resolve => setTimeout(resolve, 0))

describe('generationReads', () => {
  it('reads once per generation and lets a read finish before the next, however many generations pass meanwhile', async () => {
    const { reads, read } = deferred()
    let generation = 0
    const request = generationReads(new AbortController().signal, () => generation, read)
    request()
    request()
    expect(reads.map(r => r.generation)).toEqual([0])
    generation = 1; request()
    generation = 2; request()
    expect(reads).toHaveLength(1)
    reads[0]!.finish()
    await settle()
    expect(reads.map(r => r.generation)).toEqual([0, 2])
    reads[1]!.finish()
    await settle()
    expect(reads).toHaveLength(2)
  })

  it('starts nothing once aborted, and nothing for a generation already answered', async () => {
    const { reads, read } = deferred()
    const controller = new AbortController()
    let generation = 4
    const request = generationReads(controller.signal, () => generation, read, { generation: 4 })
    request()
    expect(reads).toHaveLength(0)
    generation = 5; request()
    controller.abort()
    generation = 6
    reads[0]!.finish()
    await settle()
    request()
    expect(reads.map(r => r.generation)).toEqual([5])
  })
})
