// @vitest-environment jsdom
import { createApp, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from './services/useSession'
import { useTaskActions } from './services/useTaskActions'
import type { Permissions } from './services/taskPolicy'
import overview from '../../../winui3/tests/fixtures/remote-web-overview.json'

const enabled = { observation: { enabled: true }, input: { enabled: true } }
const disabled = { observation: { enabled: false }, input: { enabled: false } }
const paired = { ready: true, paired: true, pending: false, capabilities: enabled }
const unpaired = { ...paired, paired: false, capabilities: disabled }
const workspace = { ...overview, active: null, capabilities: enabled }
const target = { slot: 'slot-a', channel: 'channel-a' }
const request = vi.fn<typeof fetch>()
const paths = () => request.mock.calls.map(([path]) => String(path).replace('/api/v1/', ''))
const writes = () => request.mock.calls.filter(([, init]) => init?.method === 'POST').map(([path]) => path)
const expires = () => new Date(Date.now() + 60000).toISOString()

class Stream {
  static all: Stream[] = []
  onmessage?: (event: { data: string }) => void
  onclose?: (event: { code: number }) => void
  onerror?: () => void
  close = vi.fn()
  constructor(readonly url: string) { Stream.all.push(this) }
  push(data: unknown = workspace) { this.onmessage!({ data: JSON.stringify({ kind: 'snapshot', data }) }) }
}

let app: App
let session: ReturnType<typeof useSession>
let actions: ReturnType<typeof useTaskActions>
let grant: Permissions
let hidden: boolean

// Deliberately let a response arrive even after the browser has received the abort.
const delayed = new Map<string, Promise<Response>>()
function defer(path: string) {
  let finish!: (response: Response) => void
  delayed.set('/api/v1/' + path, new Promise(resolve => { finish = resolve }))
  return finish
}

async function respond(path: RequestInfo | URL, init?: RequestInit) {
  const response = delayed.get(String(path))
  if (response) {
    delayed.delete(String(path))
    return response
  }
  switch (path) {
    case '/api/v1/status': return Response.json(paired)
    case '/api/v1/overview': return Response.json(workspace)
    case '/api/v1/permissions': return Response.json(grant)
    case '/api/v1/pairing/exchange':
      return Response.json({ pending: true, confirmation: '0'.repeat(4), expiresAt: expires() })
    case '/api/v1/session/revoke': return new Response(null, { status: 204 })
    case '/api/v1/preflight':
      return Response.json({ ...target, batch: null, generation: grant.generation,
        intent: JSON.parse(String(init?.body)).intent,
        confirmation: crypto.randomUUID(), operation: crypto.randomUUID(), expiresAt: expires(),
        queues: [{ channel: target.channel, steps: [{ taskId: 't-a', waitSeconds: 0, beforeConnect: false }] }] })
    default: throw new Error('Unexpected request ' + path)
  }
}

async function settle(ms = 0) { await vi.advanceTimersByTimeAsync(ms); await nextTick() }
function transition(type: 'pagehide' | 'pageshow', persisted = true) {
  window.dispatchEvent(new PageTransitionEvent(type, { persisted }))
}
function visibility(value: boolean) {
  hidden = value
  document.dispatchEvent(new Event('visibilitychange'))
}
async function mount() {
  app = createApp({ setup() {
    session = useSession()
    actions = useTaskActions(session)
    return () => null
  } })
  app.mount(document.createElement('div'))
  await settle()
}
async function connect() {
  await mount()
  const stream = Stream.all[0]
  expect(stream.url).toBe('wss://example.invalid:9443/api/v1/events')
  stream.push()
  await settle()
  expect(session.live.value).toBe(true)
  expect(session.capabilities.value).toEqual(enabled)
  expect(actions.canPrepare(target)).toBe(true)
  return stream
}
function expectCleared() {
  expect(session.snapshot.value).toBeUndefined()
  expect(session.ticket.value).toBeUndefined()
  expect(session.capabilities.value).toEqual(disabled)
  expect(session.live.value).toBe(false)
  expect(actions.grant).toBeUndefined()
  expect(actions.pending).toBeUndefined()
  expect(actions.canQuery).toBe(false)
}

beforeEach(() => {
  vi.useFakeTimers()
  hidden = false
  vi.spyOn(document, 'hidden', 'get').mockImplementation(() => hidden)
  vi.stubGlobal('location', new URL('https://example.invalid:9443/'))
  vi.stubGlobal('WebSocket', Stream)
  vi.stubGlobal('fetch', request.mockReset().mockImplementation(respond))
  Stream.all = []
  delayed.clear()
  grant = {
    generation: crypto.randomUUID(), epoch: overview.position.epoch, revision: overview.revision,
    todayKey: overview.todayKey, profileVersion: 'test-version', expiresAt: expires(),
    control: [{ ...target, preflight: true, start: true, stop: false }],
    arrangement: [{ ...target, scope: 'daily', taskIds: ['t-a'], move: false, toggle: true, undo: true,
      entries: [{ index: 0, taskId: 't-a', enabled: true }] }],
  }
})
afterEach(() => {
  app?.unmount()
  vi.restoreAllMocks()
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('workspace page lifecycle', () => {
  it.each([true, false])('clears session and confirmation synchronously on pagehide (persisted=%s)', async persisted => {
    const stream = await connect()
    await actions.prepare(target)
    expect(actions.pending).toBeDefined()
    const signal = session.signal.value
    const key = session.sessionKey.value
    const before = paths()
    transition('pagehide', persisted)
    expectCleared()
    expect(session.phase.value).toBe('checking')
    expect(session.sessionKey.value).toBeGreaterThan(key)
    expect(signal.aborted).toBe(true)
    expect(stream.close).toHaveBeenCalledOnce()
    await actions.confirm()
    await settle(30000)
    expect(paths()).toEqual(before)
    expect(writes()).toEqual(['/api/v1/preflight'])
  })

  it('waits for fresh status, overview and a new stream before restoring task access', async () => {
    await connect()
    transition('pagehide')
    const before = paths()
    const status = defer('status')
    const snapshot = defer('overview')
    transition('pageshow', false)
    await settle()
    expect(paths()).toEqual(before)
    transition('pageshow')
    await settle()
    expect(paths()).toEqual([...before, 'status'])
    expectCleared()
    const reduced = { ...enabled, input: { enabled: false } }
    status(Response.json({ ...paired, capabilities: reduced }))
    await settle()
    expect(paths()).toEqual([...before, 'status', 'overview'])
    expectCleared()
    expect(Stream.all).toHaveLength(1)
    const fresh = { ...workspace, position: { ...overview.position, sequence: 50 } }
    snapshot(Response.json(fresh))
    await settle()
    expect(session.snapshot.value?.sequence).toBe(50)
    expect(session.capabilities.value).toEqual(reduced)
    expect(session.live.value).toBe(false)
    expect(actions.grant).toBeUndefined()
    expect(paths()).toEqual([...before, 'status', 'overview'])
    expect(Stream.all).toHaveLength(2)
    grant.generation = crypto.randomUUID()
    const permissions = defer('permissions')
    Stream.all[1].push({ ...fresh, capabilities: reduced })
    await settle()
    expect(paths()).toEqual([...before, 'status', 'overview', 'permissions'])
    expect(session.live.value).toBe(true)
    expect(actions.canPrepare(target)).toBe(false)
    permissions(Response.json(grant))
    await settle()
    expect(actions.grant?.generation).toBe(grant.generation)
    expect(actions.canPrepare(target)).toBe(true)
  })

  it('does not reopen the workspace if the device was revoked while cached', async () => {
    await connect()
    transition('pagehide')
    const before = paths()
    request.mockResolvedValueOnce(Response.json(unpaired))
    transition('pageshow')
    await settle(30000)
    expectCleared()
    expect(session.phase.value).toBe('pair')
    expect(paths()).toEqual([...before, 'status'])
    expect(Stream.all).toHaveLength(1)
  })

  it('resumes pending approval without restoring the confirmation or exchanging the code again', async () => {
    request.mockResolvedValueOnce(Response.json(unpaired))
    await mount()
    await session.pair('0'.repeat(6), '测试设备')
    expect(session.phase.value).toBe('pending')
    expect(session.ticket.value?.confirmation).toBe('0'.repeat(4))
    transition('pagehide')
    expectCleared()
    await settle(5000)
    expect(paths()).toEqual(['status', 'pairing/exchange'])
    request.mockResolvedValueOnce(Response.json({ ...unpaired, pending: true }))
    transition('pageshow')
    await settle()
    expect(session.phase.value).toBe('pending')
    expectCleared()
    expect(Stream.all).toHaveLength(0)
    expect(paths()).toEqual(['status', 'pairing/exchange', 'status'])
    await settle(1500)
    expect(session.phase.value).toBe('connected')
    expect(paths()).toEqual(['status', 'pairing/exchange', 'status', 'status', 'overview'])
    expect(writes()).toEqual(['/api/v1/pairing/exchange'])
    expect(Stream.all).toHaveLength(1)
  })

  it('keeps logout closed through cache restores while leaving and after failure until manual retry', async () => {
    await connect()
    const before = paths()
    const finish = defer('session/revoke')
    const leaving = session.revoke()
    transition('pagehide')
    transition('pageshow')
    expect(session.phase.value).toBe('leaving')
    expectCleared()
    finish(new Response(null, { status: 503 }))
    await leaving
    expect(session.phase.value).toBe('logout-failed')
    transition('pagehide')
    transition('pageshow')
    visibility(true)
    visibility(false)
    window.dispatchEvent(new Event('online'))
    await settle(30000)
    expect(session.phase.value).toBe('logout-failed')
    expectCleared()
    expect(paths()).toEqual([...before, 'session/revoke'])
    expect(Stream.all).toHaveLength(1)
    await session.revoke()
    expect(session.phase.value).toBe('pair')
    expect(paths()).toEqual([...before, 'session/revoke', 'session/revoke'])
  })

  it.each(['status', 'overview', 'permissions'])('ignores a late %s response after a new session is live', async path => {
    const finish = defer(path)
    await mount()
    if (path === 'permissions') { Stream.all[0].push(); await settle() }
    expect(paths().at(-1)).toBe(path)
    const oldSignal = request.mock.calls.at(-1)![1]!.signal!
    const oldGrant = grant
    transition('pagehide')
    expect(oldSignal.aborted).toBe(true)
    grant = { ...grant, generation: crypto.randomUUID() }
    transition('pageshow')
    await settle()
    const stream = Stream.all.at(-1)!
    stream.push()
    await settle()
    const current = session.snapshot.value
    const before = paths()
    expect(actions.grant?.generation).toBe(grant.generation)
    finish(Response.json(path === 'status' ? unpaired : path === 'permissions' ? oldGrant
      : { ...workspace, position: { ...overview.position, sequence: 99 } }))
    await settle()
    expect(session.phase.value).toBe('connected')
    expect(session.live.value).toBe(true)
    expect(session.snapshot.value).toBe(current)
    expect(actions.grant?.generation).toBe(grant.generation)
    expect(paths()).toEqual(before)
    expect(stream.close).not.toHaveBeenCalled()
  })

  it('ignores queued messages, errors and revocations from the previous stream', async () => {
    const old = await connect()
    const { onmessage, onclose, onerror } = old
    transition('pagehide')
    transition('pageshow')
    await settle()
    Stream.all[1].push()
    await settle()
    const current = session.snapshot.value
    const before = paths()
    onmessage!({ data: JSON.stringify({ kind: 'snapshot', data: { ...workspace, capabilities: disabled,
      position: { ...overview.position, sequence: 99 } } }) })
    onerror!()
    onclose!({ code: 4403 })
    await settle(1500)
    expect(session.snapshot.value).toBe(current)
    expect(session.capabilities.value).toEqual(enabled)
    expect(session.live.value).toBe(true)
    expect(actions.canPrepare(target)).toBe(true)
    expect(paths()).toEqual(before)
    expect(Stream.all).toHaveLength(2)
    expect(Stream.all[1].close).not.toHaveBeenCalled()
  })

  it.each(['starts', 'arrangement'])('never replays an in-flight %s write after a visibility change', async path => {
    const old = await connect()
    const row = actions.arrangement(target.slot, target.channel)!
    if (path === 'starts') await actions.prepare(target)
    const operation = actions.pending?.ticket.operation
    const finish = defer(path)
    const writing = path === 'starts' ? actions.confirm() : actions.toggle(row, row.entries[0])
    await settle()
    expect(paths().at(-1)).toBe(path)
    const signal = request.mock.calls.at(-1)![1]!.signal!
    const sent = path === 'starts' ? ['/api/v1/preflight', '/api/v1/starts'] : ['/api/v1/arrangement']
    expect(writes()).toEqual(sent)
    visibility(true)
    expect(signal.aborted).toBe(true)
    expect(actions.grant).toBeUndefined()
    expect(actions.canQuery).toBe(false)
    const before = paths()
    old.push()
    await actions.prepare(target)
    await actions.toggle(row, row.entries[0])
    await settle(3000)
    expect(session.live.value).toBe(false)
    expect(paths()).toEqual(before)
    visibility(false)
    await settle()
    expect(old.close).toHaveBeenCalledOnce()
    expect(paths()).toEqual([...before, 'status', 'overview'])
    expect(actions.grant).toBeUndefined()
    Stream.all[1].push()
    await settle()
    expect(actions.grant).toEqual(grant)
    const note = actions.note
    finish(Response.json(path === 'starts' ? { operation, state: 'running', batch: '1'.repeat(32) }
      : { operation: crypto.randomUUID(), state: 'applied', revision: grant.revision + 1 }))
    await writing
    await settle(15000)
    expect(actions.note).toBe(note)
    expect(actions.lastEdit).toBeUndefined()
    expect(actions.canQuery).toBe(path === 'starts')
    expect(actions.pending).toBeUndefined()
    expect(paths().slice(before.length + 2).every(route => route === 'permissions')).toBe(true)
    expect(writes()).toEqual(sent)
  })
})
