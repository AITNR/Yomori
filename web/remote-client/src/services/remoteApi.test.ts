import { describe, expect, it } from 'vitest'
import { MockRemoteApi } from './mockRemoteApi'

describe('MockRemoteApi', () => {
  it('keeps a timed-out operation queryable without resending it', async () => {
    const api = new MockRemoteApi()
    api.simulateReceiptTimeout = true

    const preflight = await api.preflightStart()
    const pending = await api.start(preflight.operationId)

    expect(pending.status).toBe('unknown')
    expect(pending.operationId).toBe(preflight.operationId)

    const resolved = await api.queryOperation(preflight.operationId)
    expect(resolved.status).toBe('accepted')
    expect((await api.readSnapshot()).batches[0].events[0].kind).toBe('running')
  })

  it('returns a failed receipt for an unknown operation', async () => {
    const receipt = await new MockRemoteApi().queryOperation('missing-operation')
    expect(receipt.status).toBe('failed')
  })
})
