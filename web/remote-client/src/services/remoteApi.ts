import { readCapabilities, type DeviceInfo, type OperationReceipt, type PreflightResult, type RemoteCapabilities, type RemoteSnapshot, type WebActivity, type WebRun, type WebSnapshot } from '../domain'
import { projectSnapshot } from './projection'
import { batchId, uuid, type Edit, type EditKey, type EditReceipt, type Permissions, type Receipt,
  type Target, type Ticket } from './taskPolicy'

export interface RemoteApi {
  readSnapshot(): Promise<RemoteSnapshot>
  readDevice(): Promise<DeviceInfo>
  preflightStart(): Promise<PreflightResult>
  start(operationId: string): Promise<OperationReceipt>
  stop(batchId: string, channelId: string): Promise<OperationReceipt>
  queryOperation(operationId: string): Promise<OperationReceipt>
}

export interface SessionStatus { ready: boolean; paired: boolean; pending: boolean; capabilities?: unknown }
export interface PairingTicket { pending: true; confirmation: string; expiresAt: string }
export interface RunPage { runs: WebRun[]; more: boolean }
export interface EventPage { events: WebActivity[]; more: boolean }

export class RemoteError extends Error {
  constructor(readonly status: number) { super('远程请求失败（' + status + '）') }
  get denied() { return this.status === 401 || this.status === 403 }
}

export const validDevice = (name: string) => name.trim().length > 0 && name.length <= 48 && !/[\p{Cc}\p{Cf}]/u.test(name)
export const validCode = (code: string) => /^[0-9]{6}$/.test(code)

function requireHttps() {
  if (globalThis.location && location.protocol !== 'https:') throw new Error('请通过主控显示的 HTTPS 地址访问')
}

function stopPath(batch: string, channel: string) {
  if (!batchId(batch) || typeof channel !== 'string' || !/^[a-zA-Z0-9_-]{0,64}$/.test(channel)) throw new RemoteError(400)
  return 'runs/' + batch + '/channels/' + (channel === '' ? 'local' : 'id-' + encodeURIComponent(channel)) + '/stop'
}

function version({ generation, epoch, todayKey, revision, profileVersion }: Permissions, intent: string) {
  return { generation, intent, epoch, todayKey, revision, profileVersion }
}

export class HttpRemoteApi implements RemoteApi {
  constructor(baseUrl = '') {
    if (baseUrl && baseUrl !== globalThis.location?.origin) throw new Error('仅支持同源访问')
  }

  private async request<T>(path: string, signal?: AbortSignal, post?: object): Promise<T> {
    requireHttps()
    const controller = new AbortController()
    const abort = () => controller.abort()
    signal?.throwIfAborted()
    signal?.addEventListener('abort', abort, { once: true })
    const timeout = setTimeout(abort, 10000)
    try {
      const response = await fetch('/api/v1/' + path, {
        mode: 'same-origin', credentials: 'include', redirect: 'error', cache: 'no-store', signal: controller.signal,
        method: post ? 'POST' : 'GET',
        headers: { Accept: 'application/json', ...(post ? { 'Content-Type': 'application/json', 'X-Yomori-CSRF': '1' } : {}) },
        body: post ? JSON.stringify(post) : undefined,
      })
      if (!response.ok) throw new RemoteError(response.status)
      return response.status === 204 ? undefined as T : await response.json() as T
    } finally {
      clearTimeout(timeout)
      signal?.removeEventListener('abort', abort)
    }
  }

  async status(signal?: AbortSignal) {
    const status = await this.request<SessionStatus>('status', signal)
    if (typeof status.ready !== 'boolean' || typeof status.paired !== 'boolean' || typeof status.pending !== 'boolean'
      || (status.paired && status.pending)) throw new Error('主控尚未就绪')
    return { ...status, capabilities: readCapabilities(status.capabilities) } as SessionStatus & { capabilities: RemoteCapabilities }
  }

  async exchange(code: string, name: string, signal?: AbortSignal) {
    if (!validDevice(name) || !validCode(code)) throw new RemoteError(400)
    const ticket = await this.request<PairingTicket>('pairing/exchange', signal, { code, deviceName: name.trim() })
    if (ticket?.pending !== true || !/^[0-9]{4}$/.test(ticket.confirmation)
      || !Number.isFinite(Date.parse(ticket.expiresAt))) throw new Error('无法确认配对请求')
    return ticket
  }

  async revoke(signal?: AbortSignal) {
    try { await this.request<void>('session/revoke', signal, {}) }
    catch (error) { if (!(error instanceof RemoteError && error.status === 401)) throw error }
  }

  async readSnapshot(signal?: AbortSignal): Promise<RemoteSnapshot> {
    return projectSnapshot(await this.request<WebSnapshot>('overview', signal))
  }

  readRuns(offset: number, signal?: AbortSignal) {
    return this.request<RunPage>('runs?offset=' + offset, signal)
  }

  readEvents(batch: string, offset: number, signal?: AbortSignal) {
    if (!batch || batch === '.' || batch === '..') throw new Error('无效批次')
    return this.request<EventPage>('runs/' + encodeURIComponent(batch) + '/events?offset=' + offset, signal)
  }

  subscribe() {
    requireHttps()
    return new WebSocket('wss://' + location.host + '/api/v1/events')
  }

  permissions(signal: AbortSignal) { return this.request<Permissions>('permissions', signal) }

  prepareRun(p: Permissions, intent: string, target: Target, signal: AbortSignal) {
    const { slot, channel, batch } = target
    return batch === undefined
      ? this.request<Ticket>('preflight', signal, { ...version(p, intent), slot, channel })
      : this.request<Ticket>(stopPath(batch, channel) + '/preflight', signal, { generation: p.generation, intent, epoch: p.epoch })
  }

  confirmRun(epoch: string, target: Target, { generation, intent, confirmation }: Ticket, signal: AbortSignal) {
    const path = target.batch === undefined ? 'starts' : stopPath(target.batch, target.channel)
    return this.request<Receipt>(path, signal, { generation, intent, epoch, confirmation })
  }

  operation(operation: string, signal: AbortSignal) {
    if (!uuid(operation)) throw new RemoteError(400)
    return this.request<Receipt>('operations/' + operation, signal)
  }

  changeArrangement(p: Permissions, intent: string, { scope, slot, channel }: EditKey, edit: Edit, signal: AbortSignal) {
    const base = { ...version(p, intent), scope, slot, channel, action: edit.action }
    const body = edit.action === 'undo' ? { ...base, original: edit.original }
      : edit.action === 'move' ? { ...base, taskId: edit.taskId, index: edit.index, destination: edit.destination }
        : { ...base, taskId: edit.taskId, index: edit.index, enabled: edit.enabled }
    return this.request<EditReceipt>('arrangement', signal, body)
  }

  async readDevice(): Promise<DeviceInfo> {
    const status = await this.status()
    return { label: '当前浏览器', browser: '同源浏览器', scope: status.paired ? '由主控批准的通道' : '等待主控批准', permission: 'read' }
  }

  // The legacy demo interface has no grant, revision or confirmation. It never dispatches a write.
  async preflightStart(): Promise<PreflightResult> {
    return { allowed: false, reason: '当前设备仅可查看。', affectedChannels: [], operationId: '' }
  }

  async start(operationId: string) { return this.readOnlyReceipt(operationId, 'start') }
  async stop(batchId: string, channelId: string) { return this.readOnlyReceipt(batchId + ':' + channelId, 'stop') }
  async queryOperation(operationId: string) { return this.readOnlyReceipt(operationId, 'start') }

  private readOnlyReceipt(operationId: string, action: OperationReceipt['action']): OperationReceipt {
    return { operationId, action, status: 'failed', message: '当前设备仅可查看。', at: new Date().toISOString() }
  }
}

export const createRemoteApi = () => new HttpRemoteApi()
