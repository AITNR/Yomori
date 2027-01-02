<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { observe, type Fallback, type Phase } from './receiver'
import { initialInput, keys, type InputMode, type InputStatus } from './input'
import { mapPointerToNormalized } from './gesture'

// Only mount for a new, explicit viewing request. A prop change invalidates this attempt.
const props = defineProps<{ channelId: string; revoked: AbortSignal; inputEnabled?: boolean }>()
const emit = defineEmits<{ fallback: [reason: Fallback]; freezeInput: [] }>()
const video = ref<HTMLVideoElement>()
const phase = ref<Phase>('pending')
const reason = ref<Fallback>()
const status: Record<Phase | Fallback, string> = {
  pending: '等待主控电脑批准，只申请查看这一路画面。',
  connecting: '已批准，正在建立视频连接。',
  waiting: '正在等待首帧。',
  live: '正在只读查看',
  stopped: '已停止查看。',
  hidden: '页面已切到后台，画面已关闭。',
  revoked: '查看权限已失效。',
  disconnected: '主控未批准或连接已结束。',
  timeout: '等待超时，已关闭画面。',
  unsupported: '浏览器不支持所需的 H.264 视频接收或首帧确认。',
  address: '无法核实视频连接的地址或身份，已停止查看。',
  invalid: '无法确认视频连接，已停止查看。',
}
const input = shallowRef(initialInput())
const mode = ref<InputMode>('left')
const key = ref(32)
const shift = ref(false)
const drag = ref(false)
const pointerMode = computed(() => mode.value === 'left' || mode.value === 'right')
const armed = computed(() => input.value.phase === 'approved' && input.value.fresh)
const holding = computed(() => input.value.phase === 'holding')
const active = computed(() => props.inputEnabled && !reason.value && phase.value === 'live')
const offsets = [[-10, 0, '向左'], [0, -10, '向上'], [0, 10, '向下'], [10, 0, '向右']] as const
let connection: ReturnType<typeof observe> | undefined
// Renew only the last point actually sent while the same pointer remains pressed and captured.
// A dropped move never becomes a future action.
let pressed: { id: number; u: number; v: number; at: number } | undefined
let renewal: number | undefined
let approvedAt = Infinity

function updateInput(state: InputStatus) {
  if (state.phase === 'approved' && input.value.phase !== 'approved') approvedAt = performance.now()
  if (state.phase !== 'holding' && pressed) {
    clearInterval(renewal)
    const id = pressed.id
    pressed = undefined
    try { if (video.value?.hasPointerCapture(id)) video.value.releasePointerCapture(id) }
    catch { /* A disappearing pointer must not interrupt the stop request. */ }
  }
  input.value = state
  if (state.phase === 'frozen') emit('freezeInput')
}
function request() {
  if (!active.value) return
  connection?.input?.request({ mode: mode.value, key: mode.value === 'key' ? key.value : 0,
    shift: mode.value !== 'relative' && shift.value })
}
function position(event: PointerEvent) {
  const el = video.value!
  const bounds = el.getBoundingClientRect()
  return mapPointerToNormalized({ x: event.clientX - bounds.left, y: event.clientY - bounds.top },
    { elementWidth: bounds.width, elementHeight: bounds.height, sourceWidth: el.videoWidth, sourceHeight: el.videoHeight })
}
function start(event: PointerEvent, x = 0, y = 0) {
  if (!active.value || !armed.value || !event.isPrimary || event.button !== 0 || event.buttons !== 1 || event.timeStamp < approvedAt) return
  const session = connection?.input
  if (pointerMode.value) {
    if (event.currentTarget !== video.value) return
    const point = position(event)
    if (!point) return
    if (!drag.value) return session?.action('tap', point.u, point.v)
    const el = video.value!
    try { el.setPointerCapture(event.pointerId) } catch { return session?.stop() }
    if (!el.hasPointerCapture(event.pointerId)) return session?.stop()
    if (session?.action('begin', point.u, point.v)) {
      pressed = { id: event.pointerId, ...point, at: performance.now() }
      renewal = window.setInterval(renewHold, 100)
    } else el.releasePointerCapture(event.pointerId)
  } else if (event.currentTarget !== video.value) {
    session?.action(mode.value === 'relative' ? 'relative' : 'tap', x, y)
  }
}
function renewHold() {
  if (!pressed) return
  if (!active.value || !document.hasFocus() || document.hidden || !video.value?.hasPointerCapture(pressed.id))
    return connection?.input?.stop()
  if (performance.now() - pressed.at >= 100 && input.value.fresh
    && connection?.input?.action('update', pressed.u, pressed.v)) pressed.at = performance.now()
}
function move(event: PointerEvent, end: boolean) {
  if (!active.value || !holding.value || !pressed || event.pointerId !== pressed.id) return
  const point = position(event)
  if (!point || !event.isPrimary || !video.value?.hasPointerCapture(pressed.id) || (!end && event.buttons !== 1))
    return connection?.input?.stop()
  if (connection?.input?.action(end ? 'end' : 'update', point.u, point.v) && !end)
    pressed = { id: event.pointerId, ...point, at: performance.now() }
}
function cancel(event: PointerEvent) {
  if (event.pointerId === pressed?.id) connection?.input?.stop()
}
onMounted(() => {
  connection = observe(video.value!, props.channelId, props.revoked, value => { phase.value = value }, value => {
    reason.value = value
    emit('fallback', value)
  }, props.inputEnabled ? updateInput : undefined)
})
watch(() => [props.channelId, props.revoked, props.inputEnabled], () => connection?.stop(), { flush: 'sync' })
onBeforeUnmount(() => connection?.stop())
</script>

<template>
  <section class="observation" :aria-label="inputEnabled ? '通道画面' : '只读画面'">
    <video ref="video" muted playsinline disablepictureinpicture disableremoteplayback
      :class="{ interactive: active && pointerMode && (armed || holding) }"
      @pointerdown="start($event)" @pointermove="move($event, false)" @pointerup="move($event, true)"
      @pointercancel="cancel" @lostpointercapture="cancel"
      aria-label="已批准的通道画面" @contextmenu.prevent />
    <div class="notice">
      <span role="status">{{ active && input.phase !== 'idle' ? '正在查看' : status[reason ?? phase] }}</span>
      <button v-if="!reason" type="button" @click="connection?.stop()">{{ phase === 'pending' ? '取消申请' : '停止查看' }}</button>
    </div>
    <p v-if="input.phase === 'frozen'" role="alert">停止结果不明，已冻结输入。请在主控电脑核实按键和鼠标是否已松开。</p>
    <section v-else-if="active" class="controls" aria-label="逐次输入">
      <strong>单次输入</strong>
      <fieldset :disabled="input.phase !== 'idle'">
        <select v-model="mode" aria-label="输入类型">
          <option value="left">鼠标左键</option><option value="right">鼠标右键</option>
          <option value="key">按键</option><option value="relative">相对移动</option>
        </select>
        <select v-if="mode === 'key'" v-model="key" aria-label="选择按键">
          <option v-for="[code, name] in keys" :key="code" :value="code">{{ name }}</option>
        </select>
        <label v-if="pointerMode"><input v-model="drag" type="checkbox" /> 拖动</label>
        <label v-if="mode !== 'relative'"><input v-model="shift" type="checkbox" /> Shift</label>
      </fieldset>
      <div role="status" class="muted-note">
        <template v-if="input.phase === 'idle'">{{ input.note }}{{ input.fresh ? '每次操作都需主控电脑确认。' : '等待新的画面回执。' }}</template>
        <template v-else-if="input.phase === 'pending'">等待主控电脑确认，本次申请不会记录你的动作。</template>
        <template v-else-if="input.phase === 'approved'">已批准，{{ !armed ? '等待新画面。' : pointerMode ? drag ? '请在画面内拖动一次。' : '请在画面内点按一次。' : '请点按下方按钮。' }}</template>
        <template v-else-if="holding">正在拖动，松开即结束。</template>
        <template v-else-if="input.phase === 'finishing'">等待主控返回操作结果。</template>
        <template v-else>等待主控确认输入已停止。</template>
      </div>
      <button v-if="input.phase === 'idle'" type="button" class="primary-button" data-testid="input-request"
        :disabled="!input.fresh" @click="request">申请本次输入</button>
      <template v-else>
        <button v-if="armed && mode === 'key'" type="button" class="primary-button" @pointerdown="start($event)">按一次所选键</button>
        <div v-if="armed && mode === 'relative'" class="directions">
          <button v-for="[x, y, name] in offsets" :key="name" type="button" @pointerdown="start($event, x, y)">{{ name }} 10</button>
        </div>
        <button type="button" data-testid="input-stop" :disabled="input.phase === 'stopping'" @click="connection?.input?.stop()">
          {{ input.phase === 'pending' ? '取消输入申请' : '停止输入' }}
        </button>
      </template>
    </section>
    <slot v-if="reason" name="fallback" :reason="reason" />
  </section>
</template>

<style scoped>
.observation { min-width: 0; }
video { width: 100%; max-height: 75vh; object-fit: contain; background: #10162a; pointer-events: none; }
video.interactive { pointer-events: auto; touch-action: none; cursor: crosshair; }
.controls { display: grid; gap: 10px; border-top: 1px solid var(--line); padding-top: 12px; }
fieldset, .directions { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; border: 0; padding: 0; margin: 0; min-width: 0; }
select { padding: 0 8px; border-radius: 10px; border: 1px solid var(--line); background: white; color: inherit; }
label { display: inline-flex; gap: 4px; align-items: center; min-height: 44px; }
.notice { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding-block: 12px; }
button:not(.primary-button) { flex: none; min-height: 44px; padding: 8px 14px; color: inherit; font: inherit; background: transparent; border: 1px solid currentColor; border-radius: 10px; cursor: pointer; }
</style>
