import { afterEach, describe, expect, expectTypeOf, it, vi } from 'vitest'
import overview from '../../../../winui3/tests/fixtures/remote-web-overview.json'
import type { DeviceInfo, RemoteSnapshot } from '../domain'
import { HttpRemoteApi } from './remoteApi'

const api = new HttpRemoteApi('')

function respond(body: unknown, status = 200) {
  const request = vi.fn<typeof fetch>().mockResolvedValue(Response.json(body, { status }))
  vi.stubGlobal('fetch', request)
  return request
}

afterEach(() => vi.unstubAllGlobals())

describe('HttpRemoteApi', () => {
  it('maps the WebSnapshot fixture checked by WebBridgeChecks to the active batch', async () => {
    const request = respond(overview)
    const result = await api.readSnapshot()
    expectTypeOf(result).toEqualTypeOf<RemoteSnapshot>()
    expect(request).toHaveBeenCalledWith('/api/v1/overview', expect.objectContaining({ credentials: 'include' }))
    expect(result).toMatchObject({ serverTime: overview.serverTime, epoch: overview.position.epoch, sequence: 42 })
    expect(result.batches[0]).toMatchObject({ id: 'batch-a', at: '09:00', mode: '自动执行' })
    const [first, second] = result.batches[0].channels
    expect(first).toMatchObject({ id: 'channel-a', name: '通道 A', status: 'running', completed: 0,
      steps: [{ label: '任务 A', state: 'pending' }] })
    expect(second).toMatchObject({ online: false, status: 'offline', completed: 0, currentStep: '代理离线',
      steps: [{ label: '任务 B', state: 'pending' }] })
  })

  it('keeps distinct Host epochs that share their first eight characters', async () => {
    const epoch = 'ad120001-0000-4000-8000-000000000002'
    respond({ ...overview, position: { ...overview.position, epoch } })
    const snapshot = await api.readSnapshot()
    expect(snapshot.epoch).toBe(epoch)
    expect(snapshot.epoch).not.toBe(overview.position.epoch)
  })

  it.each(['uncertain', 'incomplete', undefined])('does not infer a result from %s or online presence', async state => {
    const active = state ? { ...overview.active, channels: [{ ...overview.active.channels[0], state }] } : null
    respond({ ...overview, active })
    const [first, second] = (await api.readSnapshot()).batches[0].channels
    expect(first).toMatchObject({ status: 'unknown', online: true, completed: 0, steps: [{ state: 'pending' }] })
    expect(second).toMatchObject({ status: 'offline', online: false, completed: 0 })
  })

  it('preserves an explicit terminal result when the agent goes offline', async () => {
    const latest = { ...overview.active, channels: [{ ...overview.active.channels[0], channel: 'channel-b', state: 'completed' }] }
    respond({ ...overview, active: null, latest })
    expect((await api.readSnapshot()).batches[0].channels[1]).toMatchObject({ status: 'done', online: false, completed: 0 })
  })

  it.each([['failed', 'failed'], ['cancelled', 'stopped'], ['completed', 'done']])(
    'falls back to the latest run and maps %s to %s', async (state, expected) => {
      const latest = { ...overview.active, state, finished: overview.serverTime,
        channels: [{ ...overview.active.channels[0], state, finished: overview.serverTime, reason: '测试结果' }] }
      respond({ ...overview, active: null, latest })
      const [batch] = (await api.readSnapshot()).batches
      expect(batch.id).toBe(latest.batch)
      expect(batch.channels[0]).toMatchObject({ status: expected, currentStep: '测试结果' })
    })

  it('keeps an empty grant empty when the host has no visible runs', async () => {
    respond({ ...overview, automatic: false, channels: [], today: [], tasks: [], active: null, latest: null })
    const result = await api.readSnapshot()
    expect(result.batches.flatMap(batch => batch.channels)).toEqual([])
    expect(result.batches.flatMap(batch => batch.events)).toEqual([])
  })

  it.each([true, false])('returns read-only status for paired=%s', async paired => {
    const request = respond({ ready: true, paired, pending: !paired })
    const device = await api.readDevice()
    expectTypeOf(device).toEqualTypeOf<DeviceInfo>()
    expect(request).toHaveBeenCalledWith('/api/v1/status', expect.objectContaining({ credentials: 'include' }))
    expect(device.permission).toBe('read')
  })

  it('propagates a revoked session without falling back to demo data', async () => {
    const request = respond({}, 401)
    await expect(api.readSnapshot()).rejects.toThrow()
    expect(request).toHaveBeenCalledTimes(1)
  })

  it('keeps control calls local while the Web role is read-only', async () => {
    const request = respond({})
    expect((await api.preflightStart()).allowed).toBe(false)
    expect((await api.start('op-a')).status).toBe('failed')
    expect((await api.stop('batch-a', 'channel-a')).status).toBe('failed')
    expect((await api.queryOperation('op-a')).status).toBe('failed')
    expect(request).not.toHaveBeenCalled()
  })
})
