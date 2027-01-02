import { onMounted, onUnmounted, ref, shallowRef } from 'vue'
import { disabledCapabilities, type RemoteCapabilities, type RemoteSnapshot } from '../domain'
import { createRemoteApi, RemoteError, type PairingTicket } from './remoteApi'
import { projectSnapshot } from './projection'

type Phase = 'insecure' | 'checking' | 'pair' | 'exchanging' | 'pending' | 'connected' | 'offline' | 'leaving' | 'logout-failed'

function intersect(device: RemoteCapabilities, workspace: RemoteCapabilities): RemoteCapabilities {
  const observation = device.observation.enabled && workspace.observation.enabled
  return { observation: { enabled: observation },
    input: { enabled: observation && device.input.enabled && workspace.input.enabled } }
}

export function useSession() {
  const api = createRemoteApi()
  const phase = ref<Phase>(location.protocol === 'https:' ? 'checking' : 'insecure')
  const snapshot = shallowRef<RemoteSnapshot>()
  const capabilities = shallowRef<RemoteCapabilities>(disabledCapabilities())
  const live = ref(false)
  const ticket = shallowRef<PairingTicket>()
  const message = ref('')
  let controller = new AbortController()
  const signal = shallowRef(controller.signal)
  const sessionKey = ref(0)
  let socket: WebSocket | undefined
  let timer: ReturnType<typeof setTimeout> | undefined
  let delay = 1000
  let disposed = false

  // All REST reads and socket callbacks belong to exactly one validation attempt.
  function cancel() {
    live.value = false
    capabilities.value = disabledCapabilities()
    controller.abort()
    clearTimeout(timer)
    socket?.close()
    socket = undefined
  }

  function begin() {
    cancel()
    controller = new AbortController()
    signal.value = controller.signal
    return controller.signal
  }

  function clear() {
    cancel()
    snapshot.value = undefined
    ticket.value = undefined
    sessionKey.value++
  }

  function unpaired(note = '') {
    clear()
    message.value = note
    phase.value = 'pair'
    delay = 1000
  }

  function denied() { unpaired('设备授权已失效，请在主控电脑上重新配对。') }

  function disconnect(probe = false) {
    cancel()
    phase.value = ticket.value ? 'pending' : 'offline'
    message.value = '连接已断开，正在自动重试。请检查局域网和主控服务。'
    if (probe) void checkAfterClose(begin())
    else retryLater()
  }

  function retryLater() {
    timer = setTimeout(sync, delay)
    delay = Math.min(delay * 2, 15000)
  }

  // An idle Host can deliver a new desktop decision at the same cursor. Withdraw immediately,
  // and require a current device status before any newly advertised action becomes available.
  function updateSnapshot(next: RemoteSnapshot) {
    snapshot.value = next
    const granted = intersect(capabilities.value, next.capabilities)
    capabilities.value = granted
    if (next.capabilities.observation.enabled !== granted.observation.enabled ||
        next.capabilities.input.enabled !== granted.input.enabled) void confirmCapabilities(next, controller.signal)
  }

  async function confirmCapabilities(next: RemoteSnapshot, current: AbortSignal) {
    try {
      const status = await api.status(current)
      if (current.aborted || snapshot.value !== next) return
      if (!status.ready || !status.paired) { denied(); return }
      capabilities.value = intersect(status.capabilities, next.capabilities)
    } catch (error) {
      if (current.aborted || snapshot.value !== next) return
      if (error instanceof RemoteError && error.denied) denied()
      else disconnect()
    }
  }

  function subscribe(current: AbortSignal) {
    const ws = socket = api.subscribe()
    timer = setTimeout(() => disconnect(true), 10000)
    ws.onmessage = event => {
      if (current.aborted) return
      try {
        const envelope = JSON.parse(event.data)
        if (envelope?.kind !== 'snapshot') { void sync(); return }
        const next = projectSnapshot(envelope.data)
        const previous = snapshot.value!
        if (next.epoch !== previous.epoch || envelope.resync === true) {
          void sync()
          return
        }
        // Host can coalesce many changes into one authorized full snapshot.
        if (next.sequence < previous.sequence) return
        clearTimeout(timer)
        delay = 1000
        updateSnapshot(next)
        live.value = !document.hidden
      } catch { disconnect() }
    }
    ws.onclose = event => {
      if (current.aborted) return
      if (event.code === 1008 || event.code === 4401 || event.code === 4403) { denied(); return }
      // The server also uses a normal close for revoked sessions. Recheck immediately.
      disconnect(true)
    }
    ws.onerror = () => { if (!current.aborted) disconnect(true) }
  }

  // Refresh after a write without remounting the current page or replacing a newer push.
  async function refreshOverview(current: AbortSignal) {
    const previous = snapshot.value
    const next = await api.readSnapshot(current)
    if (current.aborted || !live.value || !snapshot.value) return
    if (next.epoch !== snapshot.value.epoch) { void sync(); return }
    if (next.sequence > snapshot.value.sequence || (next.sequence === snapshot.value.sequence && previous === snapshot.value))
      updateSnapshot(next)
  }

  async function checkAfterClose(current: AbortSignal) {
    try {
      const status = await api.status(current)
      if (current.aborted) return
      if (!status.ready || !status.paired) { denied(); return }
    } catch (error) {
      if (current.aborted) return
      if (error instanceof RemoteError && error.denied) { denied(); return }
    }
    retryLater()
  }

  async function sync() {
    if (disposed || ['insecure', 'exchanging', 'leaving', 'logout-failed'].includes(phase.value)) return
    const current = begin()
    const waiting = phase.value === 'pending'
    try {
      const status = await api.status(current)
      if (current.aborted) return
      message.value = ''
      if (!status.ready) { clear(); disconnect(); return }
      if (status.pending) {
        snapshot.value = undefined
        phase.value = 'pending'
        timer = setTimeout(sync, 1500)
        return
      }
      if (!status.paired) {
        if (snapshot.value) denied()
        else unpaired(waiting ? '配对已过期或未获批准，请向主控申请新配对码。' : '')
        return
      }
      ticket.value = undefined
      const next = await api.readSnapshot(current)
      if (current.aborted) return
      sessionKey.value++
      snapshot.value = next
      capabilities.value = intersect(status.capabilities, next.capabilities)
      phase.value = 'connected'
      subscribe(current)
    } catch (error) {
      if (current.aborted) return
      if (error instanceof RemoteError && error.denied) denied()
      else disconnect()
    }
  }

  async function pair(code: string, name: string) {
    if (phase.value !== 'pair') return
    const current = begin()
    phase.value = 'exchanging'
    message.value = ''
    try {
      const result = await api.exchange(code, name, current)
      if (current.aborted) return
      ticket.value = result
      phase.value = 'pending'
      timer = setTimeout(sync, 1500)
    } catch (error) {
      if (current.aborted) return
      if (error instanceof RemoteError && error.status === 400) unpaired('配对码无效或已过期，请检查设备名称和配对码。')
      else if (error instanceof RemoteError && error.status === 429) unpaired('请求过于频繁，请稍后再试。')
      else disconnect() // Only retry status. The one-time code must never be replayed.
    }
  }

  async function revoke() {
    if (phase.value === 'leaving') return
    clear()
    phase.value = 'leaving'
    message.value = ''
    const current = begin()
    try {
      await api.revoke(current)
      if (!current.aborted) unpaired('已退出此设备。')
    } catch {
      if (current.aborted) return
      phase.value = 'logout-failed'
      message.value = '本页已清空，主控尚未确认撤权。请重试退出或在主控电脑上撤销此设备。'
    }
  }

  function resume() {
    if (document.hidden) live.value = false
    else if (phase.value !== 'pair') void sync()
  }
  function restore(event: PageTransitionEvent) { if (event.persisted) resume() }
  function hide() {
    if (phase.value === 'leaving' || phase.value === 'logout-failed' || phase.value === 'insecure') return
    clear()
    phase.value = 'checking'
  }
  function offline() {
    if (phase.value === 'connected' || phase.value === 'pending') disconnect()
  }
  onMounted(() => {
    window.addEventListener('online', resume)
    window.addEventListener('offline', offline)
    window.addEventListener('pageshow', restore)
    window.addEventListener('pagehide', hide)
    document.addEventListener('visibilitychange', resume)
    void sync()
  })
  onUnmounted(() => {
    disposed = true
    clear()
    window.removeEventListener('online', resume)
    window.removeEventListener('offline', offline)
    window.removeEventListener('pageshow', restore)
    window.removeEventListener('pagehide', hide)
    document.removeEventListener('visibilitychange', resume)
  })
  return { api, phase, message, snapshot, capabilities, sessionKey, signal, ticket, pair, revoke, sync, denied, live, refreshOverview }
}
