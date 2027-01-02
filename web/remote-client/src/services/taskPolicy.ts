import type { RemoteSnapshot, ScheduleSlot } from '../domain'

export interface QueueKey { slot: string; channel: string }
export interface EditKey extends QueueKey { scope: string }
export interface Control extends QueueKey { preflight: boolean; start: boolean; stop: boolean }
export interface Entry { index: number; taskId: string; enabled: boolean }
export interface Arrangement extends EditKey {
  taskIds: string[]; entries: Entry[]; move: boolean; toggle: boolean; undo: boolean
}
export interface Permissions {
  generation: string; epoch: string; expiresAt: string; todayKey: string; revision: number; profileVersion: string
  control: Control[]; arrangement: Arrangement[]
}
export type Target = { slot: string; channel: string | null; batch?: never } | (QueueKey & { batch: string })
export interface Ticket {
  generation: string; intent: string; confirmation: string; operation: string; expiresAt: string
  slot: string; channel: string | null; batch: string | null
  queues: { channel: string; steps: { taskId: string; waitSeconds: number; beforeConnect: boolean }[] }[]
}
export type Edit = { action: 'move'; taskId: string; index: number; destination: number }
  | { action: 'toggle'; taskId: string; index: number; enabled: boolean }
  | { action: 'undo'; original: string }
export interface Receipt { operation: string; state: string; batch: string | null }
export interface EditReceipt { operation: string; state: string; revision: number }

export const uuid = (id: unknown): id is string => typeof id === 'string'
  && /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/.test(id) && !/^[0-]+$/.test(id)
export const batchId = (id: unknown): id is string => typeof id === 'string' && /^[0-9a-f]{32}$/.test(id) && !/^0+$/.test(id)
const validId = (id: string) => typeof id === 'string' && /^[\p{L}\p{Nd}_-]{1,160}$/u.test(id)
const validChannel = (id: string) => typeof id === 'string' && /^[a-zA-Z0-9_-]{0,64}$/.test(id) && !/^local$/i.test(id)
const unique = (keys: string[]) => keys.every(key => typeof key === 'string') && new Set(keys.map(k => k.toLowerCase())).size === keys.length
export const current = (expires: string) => typeof expires === 'string' && Date.parse(expires) > Date.now()
export const sameQueue = (row: QueueKey, key: QueueKey) => row.slot === key.slot && row.channel === key.channel
export const sameEdit = (row: EditKey, key: EditKey) => sameQueue(row, key) && row.scope === key.scope
const bits = (...values: boolean[]) => values.every(value => typeof value === 'boolean')

function validEdit(row: Arrangement, snapshot: RemoteSnapshot) {
  const slot = snapshot.today?.find(item => item.id === row.slot)
  const queue = slot?.queueEntries?.find(item => item.channel === row.channel)
  return !!queue && validId(row.slot) && validChannel(row.channel)
    && (row.scope === 'daily' || /^week-[0-6]$/.test(row.scope) || row.scope === snapshot.todayKey)
    && bits(row.move, row.toggle, row.undo) && (row.move || row.toggle)
    && Array.isArray(row.taskIds) && row.taskIds.every(validId) && unique(row.taskIds)
    && Array.isArray(row.entries) && new Set(row.entries.map(item => item.index)).size === row.entries.length
    && row.entries.every(item => Number.isSafeInteger(item.index) && item.index >= 0 && bits(item.enabled)
      && row.taskIds.includes(item.taskId) && snapshot.taskNames?.has(item.taskId) && queue.tasks[item.index] === item.taskId)
}

// Validate every bit and bind to the same host revision. Never infer permission from a visible channel.
export function validPermissions(p: Permissions, snapshot: RemoteSnapshot) {
  return !!p && uuid(p.generation) && uuid(p.epoch) && p.epoch === snapshot.epoch && current(p.expiresAt)
    && Number.isSafeInteger(p.revision) && p.revision >= 0 && p.revision === snapshot.revision
    && validId(p.profileVersion) && /^\d{4}-\d{2}-\d{2}$/.test(p.todayKey) && p.todayKey === snapshot.todayKey
    && Array.isArray(p.control) && p.control.every(row => validId(row.slot) && validChannel(row.channel)
      && bits(row.preflight, row.start, row.stop) && (!row.start || row.preflight) && (row.preflight || row.stop))
    && unique(p.control.map(row => row.slot + '/' + row.channel))
    && Array.isArray(p.arrangement) && p.arrangement.every(row => validEdit(row, snapshot))
    && unique(p.arrangement.map(row => row.slot + '/' + row.channel))
    && (p.control.some(row => row.start || row.stop) || p.arrangement.some(row => row.entries.length > 0))
}

function startChannels(slot: ScheduleSlot, channel: string | null) {
  const mapped = slot.queueEntries?.map(queue => queue.channel) ?? []
  if (!unique(mapped) || mapped.length !== slot.channels.length || !mapped.every(id => slot.channels.includes(id))) return []
  return mapped.filter(id => channel === null || channel === id)
}

export function allowed(p: Permissions, snapshot: RemoteSnapshot, target: Target) {
  if (snapshot.maintenance !== false) return false
  if (target.batch !== undefined) {
    const run = snapshot.run
    const matches = run?.channels.filter(row => row.channel === target.channel)
    return snapshot.active === true && run?.slot === target.slot && batchId(target.batch) && run.batch === target.batch
      && matches?.length === 1 && matches[0].state === 'running' && !matches[0].finished
      && p.control.some(row => sameQueue(row, target) && row.stop)
  }
  const slot = snapshot.today?.find(item => item.id === target.slot)
  if (!slot || snapshot.active !== false) return false
  const ids = startChannels(slot, target.channel)
  return ids.length > 0 && ids.every(id => p.control.some(row => row.slot === slot.id && row.channel === id && row.preflight && row.start))
}

export function validTicket(ticket: Ticket, p: Permissions, snapshot: RemoteSnapshot, target: Target, intent: string) {
  if (!ticket || ticket.generation !== p.generation || ticket.intent !== intent || !uuid(ticket.confirmation)
    || !uuid(ticket.operation) || !current(ticket.expiresAt) || ticket.slot !== target.slot
    || ticket.channel !== target.channel || !Array.isArray(ticket.queues) || !allowed(p, snapshot, target)) return false
  if (target.batch !== undefined) return ticket.batch === target.batch && ticket.queues.length === 0
  const slot = snapshot.today!.find(item => item.id === target.slot)!
  const ids = startChannels(slot, target.channel)
  return ticket.batch === null && ticket.queues.length === ids.length && unique(ticket.queues.map(q => q.channel))
    && ticket.queues.every(q => {
      const tasks = slot.queueEntries!.find(item => item.channel === q.channel)?.tasks
      if (!tasks || !ids.includes(q.channel) || !Array.isArray(q.steps) || !q.steps.some(s => s.taskId !== '')) return false
      // Preflight omits disabled entries. Match the remaining order, including duplicate tasks and waits.
      let index = -1
      return q.steps.every((step, i) => {
        index = tasks.indexOf(step.taskId, index + 1)
        return index >= 0 && bits(step.beforeConnect) && (step.taskId === ''
          ? Number.isInteger(step.waitSeconds) && step.waitSeconds > 0 && step.waitSeconds <= 3600 && (!step.beforeConnect || i === 0)
          : validId(step.taskId) && snapshot.taskNames?.has(step.taskId) && step.waitSeconds === 0 && !step.beforeConnect)
      })
    })
}

export function canMove(row: Arrangement, entry: Entry, destination: number) {
  // The server omits waits and unauthorized rows. Never move across a gap in the original indices.
  return row.move && Math.abs(destination - entry.index) === 1 && row.entries.some(other => other.index === destination
    && (other.taskId !== entry.taskId || other.enabled !== entry.enabled))
}
