import { onUnmounted, ref, shallowRef } from 'vue'
import { RemoteError } from './remoteApi'

// Host paginates before Bridge applies the grant. Even zero visible rows may advance a full page.
const pageSize = 50
const maxOffset = 100000
export function usePages<T>(read: (offset: number) => Promise<{ items: T[]; more: boolean }>,
  key: (item: T) => string, denied: () => void) {
  const items = shallowRef<T[]>([])
  const more = ref(false)
  const busy = ref(false)
  const failed = ref(false)
  const offset = ref(0)
  let version = 0

  function reset() {
    version++
    items.value = []
    more.value = busy.value = failed.value = false
    offset.value = 0
  }
  onUnmounted(reset)

  async function load(signal: AbortSignal, next = false) {
    if (signal.aborted || busy.value || next && !more.value) return
    const attempt = ++version
    const start = next ? offset.value + pageSize : 0
    busy.value = true
    failed.value = false
    try {
      const page = await read(start)
      if (version !== attempt || signal.aborted) return
      const all = new Map((next ? items.value : []).map(item => [key(item), item]))
      for (const item of page.items) all.set(key(item), item)
      items.value = Array.from(all.values())
      offset.value = start
      more.value = page.more && start < maxOffset
    } catch (error) {
      if (signal.aborted) return
      if (error instanceof RemoteError && error.denied) denied()
      else if (version === attempt) failed.value = true
    } finally {
      if (version === attempt) busy.value = false
    }
  }
  return { items, busy, failed, more, offset, reset, load }
}
