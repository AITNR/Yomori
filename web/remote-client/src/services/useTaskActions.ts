import { computed, reactive, ref, shallowRef, watch } from 'vue'
import { RemoteError } from './remoteApi'
import type { useSession } from './useSession'
import { allowed, batchId, canMove, current, sameEdit, sameQueue, uuid, validPermissions, validTicket,
  type Arrangement, type Edit, type EditKey, type Entry, type Permissions, type Receipt, type Target, type Ticket } from './taskPolicy'

interface Pending { target: Target; ticket: Ticket }
interface Query { operation: string; generation: string; epoch: string; target: Target }
interface Undo extends EditKey { operation: string; revision: number; generation: string; profileVersion: string; todayKey: string }
const outcomes = new Map([
  ['rejected', '主控拒绝了操作，请核对最新安排。'], ['running', '批次已启动。'],
  ['stopRequested', '已请求停止，等待该通道结束。'], ['completed', '任务已完成。'],
  ['failed', '任务执行失败。'], ['timeout', '任务执行超时。'], ['stopped', '任务已停止。'],
])
const uncertain = '结果待核实，请查询原操作。不会自动重发。'
const uncertainEdit = '编排结果待核实，请查看最新安排。不会自动重发。'
const changed = '授权或安排已变化，请核对最新状态。'

export function useTaskActions({ api, snapshot, live, denied, refreshOverview }: ReturnType<typeof useSession>) {
  const grant = shallowRef<Permissions>()
  const pending = shallowRef<Pending>()
  const query = shallowRef<Query>()
  const history = shallowRef<Undo[]>([])
  const note = ref('')
  const busy = ref(false)
  const locked = computed(() => busy.value || !!pending.value || !!query.value)
  let controller: AbortController | undefined
  let readId = 0
  let reloading = false
  let editing = false
  let expiry: ReturnType<typeof setTimeout> | undefined
  let refresh: ReturnType<typeof setTimeout> | undefined
  let confirmationExpiry: ReturnType<typeof setTimeout> | undefined

  function cancel() {
    clearTimeout(confirmationExpiry)
    pending.value = undefined
  }
  function withdraw() {
    if (pending.value) note.value = changed
    cancel()
    clearTimeout(expiry)
    grant.value = undefined
  }
  function connected(signal: AbortSignal) {
    return !signal.aborted && live.value && !document.hidden && navigator.onLine !== false && !!snapshot.value
  }
  function available() {
    const p = grant.value
    // Incoming permission documents and each new snapshot are validated once, not once per task row.
    if (!p || !controller || !connected(controller.signal) || !current(p.expiresAt)) return
    return p
  }
  function dropPrivateState() {
    if (query.value) note.value = '无法继续核对原操作，请在主控查看结果。'
    query.value = undefined
    history.value = []
  }
  function apply(p: Permissions) {
    const previous = grant.value
    if (!validPermissions(p, snapshot.value!)) {
      withdraw()
      dropPrivateState()
      return
    }
    if (previous && JSON.stringify(previous) !== JSON.stringify(p)) withdraw()
    const op = query.value
    if (op && (op.generation !== p.generation || op.epoch !== p.epoch)) dropPrivateState()
    const last = history.value.at(-1)
    if (last && (last.revision !== p.revision || last.generation !== p.generation || last.todayKey !== p.todayKey
      || last.profileVersion !== p.profileVersion || !p.arrangement.some(row => sameEdit(row, last) && row.undo))) history.value = []
    if (!grant.value) {
      grant.value = p
      const expire = () => {
        if (grant.value !== p) return
        if (current(p.expiresAt)) expiry = setTimeout(expire, Math.min(2147483647, Date.parse(p.expiresAt) - Date.now()))
        else { withdraw(); dropPrivateState() }
      }
      expire()
    }
  }
  async function readGrant(signal: AbortSignal, refreshSnapshot = false) {
    const attempt = ++readId
    clearTimeout(refresh)
    try {
      if (refreshSnapshot) await refreshOverview(signal)
      if (!connected(signal) || attempt !== readId) return
      const requestedDay = snapshot.value!.todayKey
      const next = await api.permissions(signal)
      if (attempt !== readId || !connected(signal)) return
      // A push can overtake a busy action's permission read. The old reply cannot revoke a pending receipt query.
      if (requestedDay && requestedDay !== snapshot.value!.todayKey && next?.todayKey === requestedDay) return
      // A permission poll can also see the new host date before the stream, at the same calendar revision.
      if (next?.generation && next.epoch === snapshot.value!.epoch && Number.isSafeInteger(next.revision)
        && (next.revision !== snapshot.value!.revision || next.todayKey !== snapshot.value!.todayKey)) {
        withdraw()
        reloading = true
        try { await refreshOverview(signal) }
        finally { reloading = false }
        if (!connected(signal) || attempt !== readId) return
      }
      apply(next)
    } catch (error) {
      if (attempt !== readId || !connected(signal)) return
      withdraw()
      if (error instanceof RemoteError && error.status === 401) denied()
    } finally {
      if (attempt === readId && connected(signal)) {
        // Task grants can change without a workspace frame. The server also rechecks every write.
        const poll = () => {
          if (!connected(signal)) return
          if (busy.value) refresh = setTimeout(poll, 1000)
          else void readGrant(signal)
        }
        refresh = setTimeout(poll, grant.value ? 2000 : 5000)
      }
    }
  }

  // Keep only an already-dispatched operation reference across a transient disconnect.
  // A confirmation is never reusable after a background transition or authorization change.
  watch(live, (online, _, cleanup) => {
    if (!online) return
    controller = new AbortController()
    const signal = controller.signal
    void readGrant(signal)
    cleanup(() => {
      controller?.abort()
      clearTimeout(refresh)
      readId++
      withdraw()
      history.value = []
      busy.value = false
      if (query.value) note.value = uncertain
      if (editing) { editing = false; note.value = uncertainEdit }
    })
  }, { flush: 'sync' })
  watch(snapshot, next => {
    if (!next) { dropPrivateState(); note.value = ''; return }
    if (!live.value || !controller) return
    if (grant.value && !validPermissions(grant.value, next)) withdraw()
    if (pending.value && (!grant.value || !allowed(grant.value, next, pending.value.target))) {
      cancel()
      note.value = changed
    }
    if (!busy.value && !reloading) void readGrant(controller.signal)
  }, { flush: 'sync' })

  function canPrepare(target: Target) {
    const p = available()
    return !!p && allowed(p, snapshot.value!, target)
  }
  function arrangement(slot: string, channel: string) {
    const p = available()
    if (!p || snapshot.value?.active !== false || snapshot.value.maintenance !== false) return
    return p.arrangement.find(row => sameQueue(row, { slot, channel }) && row.entries.length)
  }
  const lastEdit = computed(() => {
    const last = history.value.at(-1)
    return last && arrangement(last.slot, last.channel)?.undo ? last : undefined
  })

  // Acquire the lock synchronously, then verify the exact grant again before each user action.
  async function perform(kind: 'prepare' | 'confirm' | 'query' | 'edit',
    action: (p: Permissions, signal: AbortSignal) => Promise<void>) {
    const original = available()
    if (!original || busy.value || !controller) return
    const signal = controller.signal
    busy.value = true
    note.value = ''
    try {
      await readGrant(signal)
      if (!connected(signal)) return
      if (original !== available()) { note.value = changed; return }
      await action(original, signal)
    } catch (error) {
      if (!connected(signal)) return
      const code = error instanceof RemoteError ? error.status : 0
      if (code === 401) { denied(); return }
      if (code === 403 || code === 409 || code === 400) {
        if (kind === 'confirm' || kind === 'query') query.value = undefined
        history.value = []
        withdraw()
        note.value = code === 403 ? '主控未授权这项操作，已重新核对权限。'
          : code === 409 ? '安排或批次已变更，请重新核对。' : '主控未接受这项操作。'
      } else {
        note.value = kind === 'prepare' ? '预检未通过，请核对主控和队列状态。'
          : kind === 'edit' ? uncertainEdit : uncertain
        if (kind === 'edit') history.value = []
      }
    } finally {
      if (connected(signal)) {
        editing = false
        if (kind !== 'prepare' || !pending.value) await readGrant(signal, true)
        if (!signal.aborted) busy.value = false
      }
    }
  }

  function prepare(target: Target) {
    if (locked.value || !canPrepare(target)) return
    return perform('prepare', async (p, signal) => {
      if (!canPrepare(target)) { note.value = changed; return }
      const intent = crypto.randomUUID()
      const ticket = await api.prepareRun(p, intent, target, signal)
      if (!connected(signal)) return
      if (p !== available() || !validTicket(ticket, p, snapshot.value!, target, intent)) { note.value = changed; return }
      pending.value = { ticket, target }
      confirmationExpiry = setTimeout(() => {
        cancel()
        note.value = '确认已过期，请重新预检。'
      }, Date.parse(ticket.expiresAt) - Date.now())
    })
  }

  function accept(op: Query, result: Receipt) {
    if (query.value !== op) return
    const stop = op.target.batch !== undefined
    const label = outcomes.get(result?.state)
    if (!label || result.operation !== op.operation || (result.state !== 'rejected' &&
      (stop ? result.batch !== op.target.batch || result.state === 'running'
        : !batchId(result.batch) || result.state === 'stopRequested'))) {
      note.value = uncertain
      return
    }
    note.value = label
    if (result.state !== 'stopRequested') query.value = undefined
  }

  function confirm() {
    const request = pending.value
    if (!request || busy.value || query.value) return
    return perform('confirm', async (p, signal) => {
      const { ticket, target } = request
      if (pending.value !== request || !current(ticket.expiresAt) || !canPrepare(target)) {
        cancel(); note.value = changed; return
      }
      cancel()
      const op = { target, operation: ticket.operation, generation: p.generation, epoch: p.epoch }
      query.value = op
      const result = await api.confirmRun(p.epoch, target, ticket, signal)
      if (connected(signal)) accept(op, result)
    })
  }

  function checkOperation() {
    const op = query.value
    if (!op) return
    return perform('query', async (_, signal) => {
      if (op !== query.value) return
      const result = await api.operation(op.operation, signal)
      if (connected(signal)) accept(op, result)
    })
  }

  function edit(key: EditKey, change: Edit) {
    if (locked.value) return
    return perform('edit', async (p, signal) => {
      const row = arrangement(key.slot, key.channel)
      if (!row || !sameEdit(row, key)) return
      if (change.action === 'undo') {
        if (lastEdit.value?.operation !== change.original || !sameEdit(row, lastEdit.value)) return
      } else {
        const entry = row.entries.find(item => item.index === change.index && item.taskId === change.taskId)
        if (!entry || (change.action === 'move' ? !canMove(row, entry, change.destination)
          : !row.toggle || entry.enabled === change.enabled)) return
      }
      editing = true
      const result = await api.changeArrangement(p, crypto.randomUUID(), row, change, signal)
      if (!connected(signal)) return
      if (result?.state !== 'applied' || !uuid(result.operation) || !Number.isSafeInteger(result.revision)
        || result.revision <= p.revision) throw new Error('编排结果待核实')
      const { generation, profileVersion, todayKey } = p
      const { slot, channel, scope } = row
      const { revision, operation } = result
      if (change.action === 'undo') {
        const rest = history.value.slice(0, -1)
        if (rest.length) rest[rest.length - 1] = { ...rest.at(-1)!, revision }
        history.value = rest
      } else {
        history.value = row.undo ? [...history.value.slice(-19),
          { slot, channel, scope, generation, profileVersion, todayKey, operation, revision }] : []
      }
      note.value = change.action === 'undo' ? '已撤销上一步编排。' : '已更新今日安排。'
    })
  }
  function move(row: Arrangement, entry: Entry, destination: number) {
    return edit(row, { action: 'move', taskId: entry.taskId, index: entry.index, destination })
  }
  function toggle(row: Arrangement, entry: Entry) {
    return edit(row, { action: 'toggle', taskId: entry.taskId, index: entry.index, enabled: !entry.enabled })
  }
  function undo() {
    const last = lastEdit.value
    if (last) return edit(last, { action: 'undo', original: last.operation })
  }
  return reactive({ grant, note, pending, busy, locked, lastEdit, canPrepare, prepare, confirm, cancel,
    canQuery: computed(() => !!grant.value && !!query.value), checkOperation, arrangement, move, toggle, undo })
}

export type TaskActions = ReturnType<typeof useTaskActions>
