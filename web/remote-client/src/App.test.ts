// @vitest-environment jsdom
import { createApp, nextTick, type App as VueApp } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from './App.vue'
import overview from '../../../winui3/tests/fixtures/remote-web-overview.json'

class Stream {
  static all: Stream[] = []
  onmessage?: (event: { data: string }) => void
  onclose?: (event: { code: number }) => void
  close = vi.fn()
  constructor(readonly url: string) { Stream.all.push(this) }
  send(data: unknown, resync = false) { this.onmessage?.({ data: JSON.stringify({ kind: 'snapshot', data, resync }) }) }
}

let app: VueApp
let host: HTMLElement
const status: { ready: boolean; paired: boolean; pending: boolean; capabilities?: unknown } = { ready: true, paired: true, pending: false }
const localRun = { ...overview.active, channels: [...overview.active.channels, { ...overview.active.channels[0], channel: '' }] }
const sample = { ...overview, active: localRun, channels: [...overview.channels,
  { id: '', name: '本机', enabled: true, online: true, readiness: 'local' }] }
const observableSample = { ...sample, capabilities: { observation: { enabled: true } }, channels: sample.channels.map((channel, index) =>
  index === 0 ? { ...channel, capabilities: { observation: true } } : channel) }
const event = { name: '本机记录', channel: '', index: 1, at: overview.serverTime, state: 'completed' }
const request = vi.fn<typeof fetch>()
const paths = () => request.mock.calls.map(([path]) => String(path))
const response = (value: unknown) => Promise.resolve(Response.json(value))
const text = () => host.textContent ?? ''
const testId = (id: string) => host.querySelector<HTMLElement>('[data-testid="' + id + '"]')
async function settle(ms = 0) {
  await vi.advanceTimersByTimeAsync(ms)
  await nextTick()
}
async function mount() {
  app = createApp(App)
  app.mount(host)
  await settle()
}
async function navigate(title: string) {
  const button = Array.from(host.querySelectorAll<HTMLButtonElement>('.desktop-nav button')).find(el => el.textContent === title)
  expect(button).toBeDefined()
  button!.click()
  await settle()
}
function standard(path: RequestInfo | URL) {
  if (path === '/api/v1/status') return response(status)
  if (path === '/api/v1/overview') return response(sample)
  if (path === '/api/v1/runs?offset=0') return response({ runs: [localRun], more: false })
  if (path === '/api/v1/runs/batch-a/events?offset=0') return response({ events: [event], more: false })
  throw new Error('Unexpected route')
}

beforeEach(() => {
  vi.useFakeTimers()
  host = document.createElement('div')
  document.body.append(host)
  Stream.all = []
  delete status.capabilities
  request.mockReset().mockImplementation(standard)
  vi.stubGlobal('fetch', request)
  vi.stubGlobal('WebSocket', Stream)
  vi.stubGlobal('location', new URL('https://example.invalid:9443/'))
})
afterEach(() => {
  app?.unmount()
  host.remove()
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

describe('production workspace', () => {
  it('never requests protected data while pending, and cancels without replaying a code', async () => {
    request.mockImplementation(path => path === '/api/v1/session/revoke' ? Promise.resolve(new Response(null, { status: 204 }))
      : response({ ...status, paired: false, pending: true }))
    await mount()
    expect(testId('pending')).toBeTruthy()
    expect(testId('confirmation')).toBeNull()
    await settle(1500)
    testId('revoke')!.click()
    await settle(5000)
    expect(paths()).toEqual(['/api/v1/status', '/api/v1/status', '/api/v1/session/revoke'])
    expect(testId('pair-form')).toBeTruthy()
    expect(Stream.all).toHaveLength(0)
  })

  it('accepts full coalesced frames, ignores stale ones and revalidates on resync and epoch change', async () => {
    await mount()
    const stream = Stream.all[0]
    expect(stream.url).toBe('wss://example.invalid:9443/api/v1/events')
    stream.send({ ...sample, position: { ...sample.position, sequence: 49 }, todayKey: '2027-01-02' })
    stream.send(sample)
    await settle()
    expect(text()).toContain('2027-01-02')
    expect(Stream.all).toHaveLength(1)
    stream.send(sample, true)
    await settle()
    expect(Stream.all).toHaveLength(2)
    Stream.all[1].send({ ...sample, position: { ...sample.position, epoch: sample.position.epoch + '-next' } })
    await settle()
    expect(paths().filter(path => path.endsWith('/status'))).toHaveLength(3)
    expect(paths().filter(path => path.endsWith('/overview'))).toHaveLength(3)
    expect(stream.close).toHaveBeenCalledOnce()
  })

  it('retains the last snapshot for transport loss, reconnects and clears it on a revoked normal close', async () => {
    await mount()
    Stream.all[0].send(sample)
    request.mockRejectedValueOnce(new Error('offline'))
    Stream.all[0].onclose?.({ code: 1000 })
    await settle()
    expect(testId('offline')).toBeTruthy()
    expect(text()).toContain('通道 A')
    await settle(1000)
    expect(testId('offline')).toBeNull()
    expect(Stream.all).toHaveLength(2)
    request.mockResolvedValueOnce(Response.json({ ...status, paired: false }))
    Stream.all[1].onclose?.({ code: 1000 })
    await settle()
    expect(testId('pair-form')).toBeTruthy()
    expect(text()).not.toContain('通道 A')
    Stream.all[0].send(sample)
    await settle(5000)
    expect(testId('overview')).toBeNull()
  })

  it('clears all views on 401 while reading history and discards delayed activity', async () => {
    let finish!: (value: Response) => void
    request.mockImplementation(path => {
      if (String(path).includes('/events?')) return new Promise<Response>(resolve => { finish = resolve })
      if (String(path).includes('/runs?')) return Promise.resolve(new Response(null, { status: 401 }))
      return standard(path)
    })
    vi.stubGlobal('location', new URL('https://192.168.20.4:9443/'))
    await mount()
    await navigate('运行记录')
    expect(testId('pair-form')).toBeTruthy()
    finish(Response.json({ events: [event], more: false }))
    await settle()
    expect(text()).not.toContain('本机记录')
    expect(testId('runs')).toBeNull()
    expect(Stream.all[0].close).toHaveBeenCalledOnce()
  })

  it('does not reopen a failed logout on resume, and allows retry after clearing data', async () => {
    await mount()
    await navigate('设备与权限')
    request.mockRejectedValueOnce(new Error('offline'))
    testId('revoke')!.click()
    await settle()
    window.dispatchEvent(new Event('online'))
    await settle(30000)
    expect(testId('overview')).toBeNull()
    expect(text()).not.toContain('通道 A')
    expect(text()).toContain('重试退出')
    expect(paths().at(-1)).toBe('/api/v1/session/revoke')
    request.mockResolvedValueOnce(new Response(null, { status: 204 }))
    host.querySelector<HTMLButtonElement>('.pairing-card button')!.click()
    await settle()
    expect(testId('pair-form')).toBeTruthy()
  })

  it('advances past filtered empty pages and filters the explicit empty channel independently', async () => {
    request.mockImplementation(path => {
      if (path === '/api/v1/runs?offset=0') return response({ runs: [], more: true })
      if (path === '/api/v1/runs?offset=50') return response({ runs: [localRun], more: false })
      if (path === '/api/v1/runs/batch-a/events?offset=0') return response({ events: [], more: true })
      if (path === '/api/v1/runs/batch-a/events?offset=50') return response({ events: [event,
        { ...event, channel: 'channel-a', name: '其他记录', state: 'failed' }], more: false })
      return standard(path)
    })
    await mount()
    await navigate('运行记录')
    testId('more-runs')!.click()
    await settle()
    testId('more-events')!.click()
    await settle()
    expect(text()).toContain('本机记录')
    expect(text()).toContain('其他记录')
    const selector = host.querySelector<HTMLSelectElement>('#run-channel')!
    selector.selectedIndex = 2
    selector.dispatchEvent(new Event('change'))
    await settle()
    expect(text()).toContain('本机记录')
    expect(text()).not.toContain('其他记录')
    expect(paths().some(path => path.includes('/logs'))).toBe(false)
  })

  it('keeps observation hidden when the optional capability fields are absent', async () => {
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value(this: HTMLDialogElement) { this.open = true } })
    await mount()
    host.querySelector<HTMLButtonElement>('.channel-card')!.click()
    await settle()
    expect(testId('observe-open')).toBeNull()
  })

  it('requires the overview gate and rechecks a same-cursor grant without applying a delayed status after withdrawal', async () => {
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value() {} })
    const capabilities = { observation: { enabled: true }, input: { enabled: true } }
    const granted = { ...sample, capabilities, channels: sample.channels.map(c => ({ ...c, capabilities })) }
    status.capabilities = capabilities
    request.mockImplementation(path => path === '/api/v1/overview' ? response({ ...granted, capabilities: undefined }) : standard(path))
    await mount()
    host.querySelector<HTMLButtonElement>('.channel-card')!.click()
    await settle()
    expect(testId('observe-open')).toBeNull()
    const stream = Stream.all[0]
    let finish!: (value: Response) => void
    request.mockImplementation(path => path === '/api/v1/status' ? new Promise(resolve => { finish = resolve }) : standard(path))
    stream.send(granted)
    await settle()
    expect(testId('observe-open')).toBeNull()
    stream.send(sample)
    finish(Response.json(status))
    await settle()
    expect(testId('observe-open')).toBeNull()
    request.mockImplementation(standard)
    stream.send(granted)
    await settle()
    expect(text()).toContain('每次输入都需另行申请')
    stream.send({ ...granted, capabilities: { observation: { enabled: true } } })
    await settle()
    expect(text()).toContain('键鼠输入未启用')
    stream.send({ ...granted, capabilities: { input: { enabled: true } } })
    await settle()
    expect(testId('observe-open')).toBeNull()
    expect(Stream.all).toHaveLength(1)
  })

  it.each([
    [undefined, { enabled: true }, false], [{ enabled: true }, undefined, false],
    [{ enabled: false }, { enabled: true }, false], [{ enabled: true }, { enabled: false }, false],
    [true, { enabled: true }, false], [{ enabled: true }, { enabled: 'true' }, false],
    [{ enabled: true }, { enabled: true }, true],
  ])('requires separate explicit device and channel input capabilities %#', async (device, channel, shown) => {
    status.capabilities = { observation: true, input: device }
    const data = { ...observableSample, capabilities: { observation: { enabled: true }, input: { enabled: true } },
      channels: observableSample.channels.map(row => ({ ...row,
      capabilities: { observation: true, input: channel } })) }
    request.mockImplementation(path => path === '/api/v1/overview' ? response(data) : standard(path))
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value() {} })
    await mount()
    host.querySelector<HTMLButtonElement>('.channel-card')!.click()
    await settle()
    expect(testId('observe-open')).toBeTruthy()
    expect(text().includes('每次输入都需另行申请')).toBe(shown)
    Stream.all[0].send(observableSample)
    await settle()
    expect(text()).toContain('键鼠输入未启用')
    expect(testId('observe-open')).toBeTruthy()
    expect(Stream.all).toHaveLength(1)
  })

  it('opens observation only with both explicit capability gates and retains a readable failure until the view changes', async () => {
    vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => {})
    vi.spyOn(HTMLMediaElement.prototype, 'load').mockImplementation(() => {})
    status.capabilities = { observation: { enabled: true }, input: { enabled: false } }
    request.mockImplementation(path => {
      if (path === '/api/v1/status') return response(status)
      if (path === '/api/v1/overview') return response(observableSample)
      return standard(path)
    })
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value(this: HTMLDialogElement) { this.open = true } })
    Object.defineProperty(HTMLDialogElement.prototype, 'close', { configurable: true, value(this: HTMLDialogElement) { this.open = false; this.dispatchEvent(new Event('close')) } })
    await mount()
    host.querySelector<HTMLButtonElement>('.channel-card')!.click()
    await settle()
    expect(testId('observe-open')).toBeTruthy()
    testId('observe-open')!.click()
    await settle()
    expect(testId('observation-fallback')?.textContent).toContain('已关闭查看')
    await navigate('今日安排')
    expect(testId('observation-fallback')).toBeNull()
  })
})
