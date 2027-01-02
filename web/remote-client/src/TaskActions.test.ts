// @vitest-environment jsdom
import { createApp, nextTick, type App as VueApp } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from './App.vue'
import type { WebSnapshot } from './domain'
import type { Permissions, Ticket } from './services/taskPolicy'
import overview from '../../../winui3/tests/fixtures/remote-web-overview.json'

const batch = '1'.repeat(32)
const generation = '67d03010-0000-4000-8000-000000000001'
const operation = '67d03010-0000-4000-8000-000000000002'
const confirmation = '67d03010-0000-4000-8000-000000000003'
const slot = 'slot-a'
const epoch = overview.position.epoch
const nextDay = '2027-01-02'
const fixture = (): WebSnapshot => ({ ...overview, active: null, today: [{ ...overview.today[0],
  channels: ['channel-a', ''], queues: [{ channel: 'channel-a', tasks: ['t-a', 't-b', '', 't-a'] }, { channel: '', tasks: ['t-b'] }],
}] })
const expires = (ms = 60000) => new Date(Date.now() + ms).toISOString()
const permissions = (): Permissions => ({
  generation, epoch, expiresAt: expires(), revision: overview.revision, profileVersion: 'test-version', todayKey: overview.todayKey,
  control: ['channel-a', ''].map(channel => ({ slot, channel, preflight: true, start: true, stop: true })),
  arrangement: [{ scope: 'daily', slot, channel: 'channel-a', taskIds: ['t-a', 't-b'], move: true, toggle: true, undo: true,
    entries: [{ index: 0, taskId: 't-a', enabled: true }, { index: 1, taskId: 't-b', enabled: true },
      { index: 3, taskId: 't-a', enabled: false }] }],
})
const active = (id = batch) => ({ ...overview.active, batch: id, channels: [{ ...overview.active.channels[0] },
  { ...overview.active.channels[0], channel: '' }] })
class Stream {
  static last: Stream
  onmessage?: (event: { data: string }) => void
  onclose?: (event: { code: number }) => void
  constructor() { Stream.last = this }
  close = vi.fn()
  push(data = snapshot) { this.onmessage?.({ data: JSON.stringify({ kind: 'snapshot', data }) }) }
}

let app: VueApp
let root: HTMLElement
let grant: Permissions
let snapshot: WebSnapshot
let adjust: (ticket: Ticket) => Ticket
let write: (path: string, body: Record<string, unknown>) => Response | Promise<Response>
let read: () => Response | Promise<Response>
let hidden = false
const request = vi.fn<typeof fetch>()
const posts = () => request.mock.calls.filter(([, init]) => init?.method === 'POST')
  .map(([path, init]) => ({ path, body: JSON.parse(String(init!.body)) }))
const buttons = (label: string) => Array.from(root.querySelectorAll('button')).filter(el => el.textContent?.trim() === label)
const click = (label: string, index = 0) => {
  const button = buttons(label)[index]
  expect(button, label).toBeDefined()
  button.click()
}
async function settle(ms = 0) { await vi.advanceTimersByTimeAsync(ms); await nextTick() }
async function mount(push = true) {
  app = createApp(App)
  app.mount(root)
  await settle()
  if (push) { Stream.last.push(); await settle() }
}
async function today() { await mount(); click('今日安排'); await settle() }
function advanceDay() {
  snapshot = { ...snapshot, todayKey: nextDay, position: { ...snapshot.position, sequence: snapshot.position.sequence + 1 } }
}
function delayNextGrant() {
  let release!: () => void
  read = () => {
    const response = Response.json(grant)
    read = () => Response.json(grant)
    return new Promise<Response>(resolve => { release = () => resolve(response) })
  }
  return () => release()
}
function expectReadOnlyDay() {
  expect(root.textContent).toContain(nextDay)
  for (const label of ['确认启动', '预检启动本队列', '预检启动整个时段', '停用', '启用', '上移', '下移', '撤销上一步编排'])
    expect(buttons(label), label).toHaveLength(0)
}
async function stopPreflight(index = 0) {
  snapshot.active = active()
  await mount()
  root.querySelectorAll<HTMLButtonElement>('.channel-card')[index].click()
  await settle()
  click('预检停止本通道')
  await settle()
}
function hide(value: boolean) {
  hidden = value
  document.dispatchEvent(new Event('visibilitychange'))
}
function respond(path: string, body: Record<string, unknown>) {
  if (path.endsWith('/preflight')) {
    const stop = path.includes('/stop/')
    const channel = stop ? (path.includes('/local/') ? '' : 'channel-a') : body.channel as string | null
    const queues = stop ? [] : snapshot.today[0].queues!.filter(q => channel === null || channel === q.channel)
      .map(q => ({ channel: q.channel, steps: q.tasks.map(taskId => ({ taskId, waitSeconds: taskId ? 0 : 8, beforeConnect: false })) }))
    return Response.json(adjust({ intent: String(body.intent), generation, slot, confirmation, operation,
      expiresAt: expires(30000), channel, queues, batch: stop ? batch : null }))
  }
  return Response.json({ operation, state: path.endsWith('/stop') ? 'stopRequested' : 'running', batch })
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.stubGlobal('location', new URL('https://example.invalid:9443/'))
  vi.stubGlobal('WebSocket', Stream)
  vi.stubGlobal('fetch', request)
  hidden = false
  vi.spyOn(document, 'hidden', 'get').mockImplementation(() => hidden)
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false; this.dispatchEvent(new Event('close')) } },
  })
  root = document.createElement('div')
  document.body.append(root)
  grant = permissions()
  snapshot = fixture()
  adjust = ticket => ticket
  write = respond
  read = () => Response.json(grant)
  request.mockReset().mockImplementation(async (path, init) => {
    if (init?.method === 'POST') return write(String(path), JSON.parse(String(init.body)))
    if (path === '/api/v1/status') return Response.json({ ready: true, paired: true, pending: false })
    if (path === '/api/v1/overview') return Response.json(snapshot)
    if (path === '/api/v1/permissions') return read()
    if (String(path).endsWith('/events?offset=0')) return Response.json({ events: [], more: false })
    if (path === '/api/v1/operations/' + operation) return Response.json({ operation, state: 'stopped', batch })
    throw new Error('Unexpected route')
  })
})
afterEach(() => {
  app.unmount()
  root.remove()
  vi.restoreAllMocks()
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('production task access', () => {
  it('does not treat an absent active field as an idle workspace', async () => {
    delete snapshot.active
    await today()
    expect(buttons('预检启动本队列')).toHaveLength(0)
    expect(buttons('停用')).toHaveLength(0)
    expect(posts()).toHaveLength(0)
  })

  it('can acquire and drop a separate grant while keeping the same read-only subscription', async () => {
    read = () => Response.json({ generation: null, control: [], arrangement: [] })
    await today()
    const socket = Stream.last
    expect(buttons('预检启动本队列')).toHaveLength(0)
    read = () => Response.json(grant)
    await settle(5100)
    expect(buttons('预检启动本队列')).toHaveLength(2)
    read = () => new Response(null, { status: 403 })
    await settle(2100)
    expect(buttons('预检启动本队列')).toHaveLength(0)
    expect(buttons('停用')).toHaveLength(0)
    expect(root.textContent).toContain('任务 A')
    expect(Stream.last).toBe(socket)
    expect(posts()).toHaveLength(0)
  })

  it('waits for the authorized stream and rejects malformed, expired or mismatched grants', async () => {
    await mount(false)
    click('今日安排'); await settle()
    expect(request.mock.calls.some(([url]) => url === '/api/v1/permissions')).toBe(false)
    expect(buttons('预检启动本队列')).toHaveLength(0)
    for (const value of [{}, { ...grant, epoch: operation }, { ...grant, expiresAt: expires(-1) },
      { ...grant, control: [{ ...grant.control[0], start: 'yes' }] }, { ...grant, revision: 99 },
      { ...grant, arrangement: [{ ...grant.arrangement[0], entries: [{ taskId: 't-a', index: 1, enabled: true }] }] }]) {
      read = () => Response.json(value)
      Stream.last.push(); await settle()
      expect(buttons('预检启动本队列')).toHaveLength(0)
      expect(buttons('停用')).toHaveLength(0)
    }
    expect(posts()).toHaveLength(0)
  })

  it('checks all queues, sends only fixed fields once and distinguishes local from whole-slot', async () => {
    await today()
    click('预检启动本队列', 1); await settle()
    expect(posts()[0].body.channel).toBe('')
    click('取消'); await settle()
    click('预检启动整个时段'); click('预检启动整个时段'); await settle()
    const intent = posts()[1].body.intent
    expect(intent).not.toBe(posts()[0].body.intent)
    expect(posts()[1]).toEqual({ path: '/api/v1/preflight', body: { generation, intent, epoch, todayKey: grant.todayKey,
      revision: grant.revision, profileVersion: grant.profileVersion, slot, channel: null } })
    const dialog = root.querySelector('dialog.task-confirm')!
    expect(dialog.querySelectorAll('section')).toHaveLength(2)
    expect(dialog.textContent).toContain('等待 8 秒')
    expect(dialog.textContent).toContain('本机')
    expect(dialog.textContent).not.toContain(confirmation)
    click('确认启动'); click('确认启动'); await settle()
    expect(posts()).toHaveLength(3)
    expect(posts()[2]).toEqual({ path: '/api/v1/starts', body: { generation, intent, epoch, confirmation } })
    for (const [, init] of request.mock.calls.filter(([, init]) => init?.method === 'POST')) {
      expect(init).toMatchObject({ mode: 'same-origin', credentials: 'include', redirect: 'error', cache: 'no-store',
        headers: { 'Content-Type': 'application/json', 'X-Yomori-CSRF': '1' } })
    }
    expect(root.textContent).toContain('批次已启动')
    expect(localStorage.length + sessionStorage.length).toBe(0)
  })

  it('does not offer whole-slot start for partial authorization or accept a substituted queue', async () => {
    grant.control.pop()
    adjust = ticket => ({ ...ticket, queues: [{ ...ticket.queues[0], channel: '' }] })
    await today()
    expect(buttons('预检启动整个时段')).toHaveLength(0)
    expect(buttons('预检启动本队列')).toHaveLength(1)
    click('预检启动本队列'); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    expect(posts()).toHaveLength(1)
  })

  it.each(['ticket', 'grant', 'withdraw', 'before-confirm', 'hidden', 'offline'])('drops confirmations on %s', async reason => {
    if (reason === 'grant') grant.expiresAt = expires(700)
    if (reason === 'ticket') adjust = ticket => ({ ...ticket, expiresAt: expires(700) })
    await today()
    click('预检启动本队列'); await settle()
    const old = buttons('确认启动')[0]
    expect(old).toBeDefined()
    if (reason === 'withdraw' || reason === 'before-confirm') {
      read = () => Response.json({ generation: null, control: [], arrangement: [] })
      if (reason === 'before-confirm') old.click()
    }
    if (reason === 'hidden') hide(true)
    if (reason === 'offline') window.dispatchEvent(new Event('offline'))
    await settle(reason === 'withdraw' ? 2200 : 750)
    expect(buttons('确认启动')).toHaveLength(0)
    if (reason !== 'ticket') expect(buttons('预检启动本队列')).toHaveLength(0)
    old.click()
    if (reason === 'hidden') hide(false)
    await settle(1200)
    expect(posts()).toHaveLength(1)
    expect(root.querySelector('#pair-code')).toBeNull()
  })

  it.each([401, 403, 409])('handles HTTP %s without repeating the write', async status => {
    await today()
    click('预检启动整个时段'); await settle()
    write = () => {
      if (status === 403) read = () => Response.json({ generation: null, control: [], arrangement: [] })
      return new Response(null, { status })
    }
    click('确认启动'); await settle(4000)
    expect(posts()).toHaveLength(2)
    expect(!!root.querySelector('#pair-code')).toBe(status === 401)
    if (status !== 401) {
      expect(root.textContent).toContain('任务 A')
      expect(request.mock.calls.filter(([path]) => path === '/api/v1/overview')).toHaveLength(2)
    }
    if (status === 403) expect(buttons('预检启动本队列')).toHaveLength(0)
    if (status === 409) expect(root.textContent).toContain('已变更')
  })

  it.each(['unknown', 'lost', 'foreign', 'timeout'])('only queries the original operation after %s', async mode => {
    await today()
    click('预检启动本队列'); await settle()
    write = () => {
      if (mode === 'lost') throw new Error('Transport failed')
      if (mode === 'timeout') return new Response(null, { status: 503 })
      return Response.json({ operation: mode === 'foreign' ? confirmation : operation, state: mode === 'foreign' ? 'completed' : 'unknown', batch })
    }
    click('确认启动'); await settle(5000)
    expect(root.textContent).toContain('结果待核实')
    expect(buttons('预检启动本队列')[0].disabled).toBe(true)
    click('回查原操作'); click('回查原操作'); await settle()
    expect(posts()).toHaveLength(2)
    expect(request.mock.calls.filter(([path]) => String(path).includes('/operations/')).map(([path]) => path))
      .toEqual(['/api/v1/operations/' + operation])
    expect(root.textContent).toContain('任务已停止')
  })

  it('discards late preflight after leaving the foreground', async () => {
    let finish!: () => void
    write = (path, body) => new Promise(resolve => { finish = () => resolve(respond(path, body)) })
    await today()
    click('预检启动本队列'); await settle()
    hide(true); hide(false); await settle()
    Stream.last.push(); finish(); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    expect(posts()).toHaveLength(1)
  })

  it('aborts a slow confirmation and never sends it again', async () => {
    await today()
    click('预检启动本队列'); await settle()
    write = () => new Promise((_, reject) => {
      const signal = request.mock.calls.at(-1)![1]!.signal!
      signal.addEventListener('abort', () => reject(new DOMException('Timeout', 'AbortError')))
    })
    click('确认启动'); await settle(10001)
    expect(root.textContent).toContain('结果待核实')
    click('回查原操作'); await settle()
    expect(posts().filter(row => row.path === '/api/v1/starts')).toHaveLength(1)
    expect(root.textContent).toContain('任务已停止')
  })

  it('does not dispatch a confirmation after the grant generation changes', async () => {
    await today()
    click('预检启动本队列'); await settle()
    grant.generation = crypto.randomUUID()
    click('确认启动'); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    expect(posts()).toHaveLength(1)
  })

  it('keeps only the operation for a disconnected confirmation, never the capability to submit again', async () => {
    await today()
    click('预检启动本队列'); await settle()
    let finish!: () => void
    write = (path, body) => new Promise(resolve => { finish = () => resolve(respond(path, body)) })
    click('确认启动'); await settle()
    Stream.last.onclose?.({ code: 1000 }); await settle(1200)
    expect(buttons('回查原操作')).toHaveLength(0)
    Stream.last.push(); finish(); await settle()
    expect(root.textContent).not.toContain('批次已启动')
    click('回查原操作'); await settle()
    expect(posts()).toHaveLength(2)
    expect(root.textContent).toContain('任务已停止')
  })

  it.each([[0, 'id-channel-a'], [2, 'local']] as const)('stops only the selected original channel %s', async (index, key) => {
    await stopPreflight(index)
    expect(root.querySelector('.task-confirm')?.textContent).toContain(batch)
    click('确认停止本通道'); await settle()
    const path = '/api/v1/runs/' + batch + '/channels/' + key + '/stop'
    const intent = posts()[0].body.intent
    expect(posts()).toEqual([{ path: path + '/preflight', body: { generation, epoch, intent } },
      { path, body: { generation, epoch, intent, confirmation } }])
    expect(root.textContent).toContain('已请求停止')
    snapshot.active = active('2'.repeat(32))
    Stream.last.push(); await settle()
    click('回查原操作'); await settle()
    expect(posts()).toHaveLength(2)
    expect(request.mock.calls.some(([url]) => url === '/api/v1/operations/' + operation)).toBe(true)
  })

  it('removes stop confirmation when the active batch changes', async () => {
    await stopPreflight()
    const old = buttons('确认停止本通道')[0]
    snapshot.active = active('2'.repeat(32))
    Stream.last.push(); await settle()
    expect(buttons('确认停止本通道')).toHaveLength(0)
    old.click(); await settle()
    expect(posts()).toHaveLength(1)
  })

  it('never retargets a drawer opened for a different batch', async () => {
    snapshot.active = active()
    await mount()
    root.querySelector<HTMLButtonElement>('.channel-card')!.click(); await settle()
    const old = buttons('预检停止本通道')[0]
    snapshot.active = active('2'.repeat(32))
    Stream.last.push(); await settle()
    expect(buttons('预检停止本通道')).toHaveLength(0)
    old.click(); await settle()
    expect(posts()).toHaveLength(0)
  })

  it('shows no stop for a channel with an unknown state or a missing stop bit', async () => {
    snapshot.active = active()
    snapshot.active.channels[0].state = 'unknown'
    grant.control[1].stop = false
    await mount()
    for (const index of [0, 2]) {
      root.querySelectorAll<HTMLButtonElement>('.channel-card')[index].click(); await settle()
      expect(buttons('预检停止本通道')).toHaveLength(0)
      root.querySelector<HTMLDialogElement>('dialog.channel-drawer')!.close()
    }
    expect(posts()).toHaveLength(0)
  })
})

describe('host date changes without a revision, epoch or grant generation change', () => {
  it('drops a pending confirmation and ignores an older frame and a late permission poll', async () => {
    await today()
    click('预检启动本队列'); await settle()
    const oldConfirm = buttons('确认启动')[0]
    const yesterday = snapshot
    const release = delayNextGrant()
    await settle(2000)
    advanceDay()
    Stream.last.push(); await settle()
    expectReadOnlyDay()
    Stream.last.push(yesterday); oldConfirm.click(); await settle()
    expectReadOnlyDay()
    expect(posts()).toHaveLength(1)

    grant.todayKey = nextDay
    await settle(5000)
    release(); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    oldConfirm.click(); await settle()
    click('预检启动本队列'); await settle()
    expect(posts().map(row => row.path)).toEqual(['/api/v1/preflight', '/api/v1/preflight'])
    expect(posts()[1].body).toMatchObject({ todayKey: nextDay, generation, epoch, revision: overview.revision })
    expect(posts()[1].body.intent).not.toBe(posts()[0].body.intent)
    expect(buttons('确认启动')).toHaveLength(1)
  })

  it('drops a stop confirmation even if the same channel and batch are still running', async () => {
    await stopPreflight()
    const oldConfirm = buttons('确认停止本通道')[0]
    advanceDay()
    grant.todayKey = nextDay
    Stream.last.push(); await settle()
    expect(buttons('确认停止本通道')).toHaveLength(0)
    oldConfirm.click(); await settle()
    expect(posts().map(row => row.path)).toEqual(['/api/v1/runs/' + batch + '/channels/id-channel-a/stop/preflight'])
  })

  it('rejects a late preflight even when the next day has the same queues', async () => {
    let finish!: () => void
    write = (path, body) => {
      const response = respond(path, body)
      return new Promise(resolve => { finish = () => resolve(response) })
    }
    await today()
    click('预检启动本队列'); await settle()
    advanceDay()
    Stream.last.push(); await settle()
    expectReadOnlyDay()
    grant.todayKey = nextDay
    finish(); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    expect(buttons('预检启动本队列')[0].disabled).toBe(false)
    expect(posts()).toHaveLength(1)
  })

  it('does not start if the day changes during the permission recheck for confirmation', async () => {
    await today()
    click('预检启动本队列'); await settle()
    const release = delayNextGrant()
    click('确认启动'); await settle()
    expect(buttons('确认启动')[0].disabled).toBe(true)
    advanceDay()
    Stream.last.push(); await settle()
    expectReadOnlyDay()
    release(); await settle()
    expectReadOnlyDay()
    grant.todayKey = nextDay
    Stream.last.push(); await settle()
    expect(buttons('确认启动')).toHaveLength(0)
    expect(buttons('预检启动本队列')[0].disabled).toBe(false)
    expect(posts().map(row => row.path)).toEqual(['/api/v1/preflight'])
  })

  it.each(['ready', 'rechecking'])('discards daily undo at rollover when %s', async phase => {
    write = () => {
      grant.arrangement[0].entries[0].enabled = false
      snapshot.revision = ++grant.revision
      return Response.json({ operation, state: 'applied', revision: grant.revision })
    }
    await today(); click('停用'); await settle()
    const undo = buttons('撤销上一步编排')[0]
    const release = phase === 'rechecking' ? delayNextGrant() : undefined
    if (release) { undo.click(); await settle() }
    advanceDay()
    grant.todayKey = nextDay
    Stream.last.push(); await settle()
    if (release) { expectReadOnlyDay(); release(); await settle() }
    expect(buttons('撤销上一步编排')).toHaveLength(0)
    expect(buttons('停用')[0].disabled).toBe(false)
    undo.click(); await settle()
    expect(posts().map(row => row.body.action)).toEqual(['toggle'])
  })

  it.each(['permission poll', 'in-flight query recheck'])('keeps only the original operation across a day change during %s', async phase => {
    await today()
    click('预检启动本队列'); await settle()
    write = () => new Response(null, { status: 503 })
    click('确认启动'); await settle()
    expect(buttons('回查原操作')).toHaveLength(1)
    if (phase === 'permission poll') {
      advanceDay()
      grant.todayKey = nextDay
      await settle(2000)
      Stream.last.push(); await settle()
    } else {
      const release = delayNextGrant()
      click('回查原操作'); await settle()
      advanceDay()
      grant.todayKey = nextDay
      Stream.last.push(); release(); await settle()
    }
    expect(buttons('回查原操作')).toHaveLength(1)
    expect(buttons('预检启动本队列')[0].disabled).toBe(true)
    click('回查原操作'); await settle()
    expect(request.mock.calls.filter(([path]) => String(path).includes('/operations/')).map(([path]) => path))
      .toEqual(['/api/v1/operations/' + operation])
    expect(posts().map(row => row.path)).toEqual(['/api/v1/preflight', '/api/v1/starts'])
    expect(root.textContent).toContain('任务已停止')
  })
})

describe('limited arrangement', () => {
  it('limits undo to the most recent 20 successful edits and ignores a rapid second click', async () => {
    const sent: string[] = []
    const undone: unknown[] = []
    const entry = grant.arrangement[0].entries[0]
    write = (_, body) => {
      const id = crypto.randomUUID()
      if (body.action === 'toggle') sent.push(id)
      else undone.push(body.original)
      entry.enabled = !entry.enabled
      snapshot.revision = ++grant.revision
      return Response.json({ operation: id, state: 'applied', revision: grant.revision })
    }
    await today()
    for (let index = 0; index < 21; index++) {
      click(entry.enabled ? '停用' : '启用'); await settle()
      buttons(entry.enabled ? '停用' : '启用')[0].dispatchEvent(new MouseEvent('click', { detail: 2 }))
      await settle()
    }
    expect(sent).toHaveLength(21)
    for (let index = 0; index < 20; index++) { click('撤销上一步编排'); await settle() }
    expect(undone).toEqual(sent.slice(1).reverse())
    expect(buttons('撤销上一步编排')).toHaveLength(0)
  })

  it('withdraws undo when the desktop publishes a newer revision', async () => {
    write = () => {
      snapshot.revision = ++grant.revision
      return Response.json({ operation, state: 'applied', revision: grant.revision })
    }
    await today(); click('停用'); await settle()
    const undo = buttons('撤销上一步编排')[0]
    snapshot.revision = ++grant.revision
    Stream.last.push(); await settle()
    expect(buttons('撤销上一步编排')).toHaveLength(0)
    undo.click(); await settle()
    expect(posts()).toHaveLength(1)
  })

  it('moves adjacent authorized entries only, toggles by original index and undoes in reverse order', async () => {
    const ids = [operation, confirmation, crypto.randomUUID(), crypto.randomUUID()]
    let i = 0
    write = (_, body) => {
      const entries = grant.arrangement[0].entries
      if (body.action === 'move' || body.original === operation) {
        const tasks = snapshot.today[0].queues![0].tasks
        ;[tasks[0], tasks[1]] = [tasks[1], tasks[0]]
        entries[0].taskId = tasks[0]; entries[1].taskId = tasks[1]
      } else entries[2].enabled = !entries[2].enabled
      snapshot.revision = ++grant.revision
      return Response.json({ operation: ids[i++], state: 'applied', revision: grant.revision })
    }
    await today()
    expect(buttons('下移')).toHaveLength(1)
    expect(buttons('上移')).toHaveLength(1)
    click('下移'); click('下移'); await settle()
    expect(posts()[0].body).toEqual({ generation, epoch, intent: expect.any(String), revision: 5, todayKey: grant.todayKey,
      profileVersion: grant.profileVersion, scope: 'daily', slot, channel: 'channel-a', action: 'move', taskId: 't-a', index: 0, destination: 1 })
    click('启用'); await settle()
    expect(posts()[1].body).toMatchObject({ revision: 6, action: 'toggle', index: 3, taskId: 't-a', enabled: true })
    click('撤销上一步编排'); await settle()
    expect(posts()[2].body).toMatchObject({ revision: 7, action: 'undo', original: confirmation })
    expect(posts()[2].body).not.toHaveProperty('taskId')
    click('撤销上一步编排'); await settle()
    expect(posts()[3].body).toMatchObject({ revision: 8, action: 'undo', original: operation })
    expect(buttons('撤销上一步编排')).toHaveLength(0)
    expect(posts().every(item => item.path === '/api/v1/arrangement')).toBe(true)
    expect(new Set(posts().map(item => item.body.intent)).size).toBe(4)
  })

  it.each(['unknown', 'conflict'])('refreshes instead of retrying an edit after %s', async kind => {
    write = () => kind === 'conflict' ? new Response(null, { status: 409 }) : Response.json({ operation, state: 'unknown' })
    await today()
    click('停用'); await settle(3000)
    expect(posts()).toHaveLength(1)
    expect(request.mock.calls.filter(([path]) => path === '/api/v1/overview')).toHaveLength(2)
    expect(root.textContent).toContain(kind === 'conflict' ? '已变更' : '编排结果待核实')
    expect(buttons('撤销上一步编排')).toHaveLength(0)
  })
})
