import { afterEach, describe, expect, it, vi } from 'vitest'
import overview from '../../../../winui3/tests/fixtures/remote-web-overview.json'
import { createRemoteApi, HttpRemoteApi, validCode, validDevice } from './remoteApi'
import { projectEvent, projectSnapshot } from './projection'

const sample = { ...overview, today: [{ ...overview.today[0], channels: ['channel-a', 'channel-b'], tasks: ['t-a', 't-b'],
  queues: [{ channel: 'channel-a', tasks: ['t-a', '', 't-a'] }, { channel: 'channel-b', tasks: ['t-b'] }] }] }

afterEach(() => { vi.unstubAllGlobals(); vi.unstubAllEnvs() })

describe('production transport', () => {
  it('uses only HTTPS on the page origin, including when legacy environment settings exist', async () => {
    const request = vi.fn()
    vi.stubGlobal('fetch', request)
    vi.stubGlobal('location', new URL('http://test.invalid/'))
    vi.stubEnv('VITE_REMOTE_API_BASE', 'https://other.invalid')
    vi.stubEnv('VITE_REMOTE_DEMO', 'true')
    const api = createRemoteApi()
    expect(api).toBeInstanceOf(HttpRemoteApi)
    expect(() => new HttpRemoteApi('https://other.invalid')).toThrow()
    await expect(api.status()).rejects.toThrow('HTTPS')
    expect(() => api.subscribe()).toThrow('HTTPS')
    expect(request).not.toHaveBeenCalled()
  })

  it('validates device names and six decimal digits without numeric conversion', () => {
    expect(validDevice('  ')).toBe(false)
    expect(validDevice('x'.repeat(49))).toBe(false)
    expect(validDevice('x' + String.fromCharCode(0x200b))).toBe(false)
    expect(validCode('0'.repeat(6))).toBe(true)
    expect(validCode('0'.repeat(5))).toBe(false)
    expect(validCode('0'.repeat(5) + 'a')).toBe(false)
  })

  it('posts only to session endpoints, supports no-content logout and rejects redirects', async () => {
    const code = '0'.repeat(6)
    const ticket = { pending: true, confirmation: '0'.repeat(4), expiresAt: overview.serverTime }
    const request = vi.fn<typeof fetch>().mockResolvedValueOnce(Response.json(ticket))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
    vi.stubGlobal('fetch', request)
    const api = createRemoteApi()
    expect(await api.exchange(code, '  测试设备  ')).toEqual(ticket)
    await api.revoke()
    expect(request.mock.calls.map(([path]) => path)).toEqual(['/api/v1/pairing/exchange', '/api/v1/session/revoke'])
    for (const [, init] of request.mock.calls) {
      expect(init).toMatchObject({ method: 'POST', mode: 'same-origin', redirect: 'error', credentials: 'include', cache: 'no-store' })
    }
    expect(JSON.parse(String(request.mock.calls[0][1]?.body))).toEqual({ code, deviceName: '测试设备' })
  })
})

describe('host schedule and activity', () => {
  it('keeps duplicate entries and waits in the correct queue', () => {
    const result = projectSnapshot(sample)
    expect(result.today?.[0].queues).toEqual([
      { channel: 'channel-a', tasks: ['任务 A', '等待', '任务 A'] },
      { channel: 'channel-b', tasks: ['任务 B'] },
    ])
    expect(result.batches[0].channels[1].steps.map(item => item.label)).toEqual(['任务 B'])
  })

  it.each([undefined, null, []])('keeps ambiguous legacy tasks at slot level with queues=%j', queues => {
    const result = projectSnapshot({ ...sample, today: [{ ...sample.today[0], queues }] })
    expect(result.today?.[0]).toMatchObject({ sharedTasks: ['任务 A', '任务 B'], queues: [] })
    expect(result.batches[0].channels.flatMap(channel => channel.steps)).toEqual([])
  })

  it('distinguishes a local grant from an empty grant without creating an agent', () => {
    const local = { ...overview, channels: [], active: null,
      today: [{ ...overview.today[0], channels: [''], queues: [{ channel: '', tasks: ['t-a'] }] }] }
    const channel = projectSnapshot(local).batches[0].channels[0]
    expect(channel).toMatchObject({ id: '', name: '本机', status: 'unknown' })
    expect(channel.currentStep).not.toContain('离线')
    expect(projectSnapshot({ ...local, today: [] }).batches[0].channels).toEqual([])
    expect(projectEvent({ channel: '', state: 'timeout', index: 0, at: overview.serverTime, name: '测试' }, [channel]))
      .toMatchObject({ channelId: '', kind: 'failed', detail: '本机 · 超时' })
  })

  it.each(['slot-a', 'slot-b', 'old-slot'])('does not assign a previous run in %s to today’s queue', slot => {
    const latest = { ...overview.active, slot, channels: [{ ...overview.active.channels[0], state: 'completed' }] }
    const result = projectSnapshot({ ...overview, todayKey: '2027-01-02', active: null, latest })
    expect(result.todayKey).toBe('2027-01-02')
    expect(result.batches[0].channels[0]).toMatchObject({ status: 'done', completed: 0 })
    expect(result.today?.[1].automatic).toBe(false)
  })
})
