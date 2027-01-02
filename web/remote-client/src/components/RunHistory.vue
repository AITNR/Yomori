<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { ChannelSnapshot, RunEvent, WebRun } from '../domain'
import type { HttpRemoteApi } from '../services/remoteApi'
import { channelName, formatTime, projectEvent, stateLabel } from '../services/projection'
import { usePages } from '../services/usePages'
import EventList from './EventList.vue'
import Icon from './Icon.vue'

const props = defineProps<{
  api: HttpRemoteApi; signal: AbortSignal; channels: ChannelSnapshot[]; initialChannel?: string
  sequence: number; online: boolean
}>()
const emit = defineEmits<{ denied: [] }>()
const batch = ref<string>()
const filter = ref<string | null>(props.initialChannel ?? null)
const failures = ref(false)
const title = (id: string) => channelName(id, props.channels)
const runs = usePages<WebRun>(async offset => {
  const page = await props.api.readRuns(offset, props.signal)
  return { items: page.runs, more: page.more }
}, run => run.batch, () => emit('denied'))
const selected = computed(() => runs.items.value.find(run => run.batch === batch.value))
const events = usePages<RunEvent>(async offset => {
  const page = await props.api.readEvents(batch.value!, offset, props.signal)
  return { items: page.events.map(row => projectEvent(row, props.channels)), more: page.more }
}, event => event.id, () => emit('denied'))
const visible = computed(() => events.items.value.filter(event =>
  (filter.value === null || filter.value === event.channelId) && (!failures.value || event.kind === 'failed')))

async function refresh() {
  await runs.load(props.signal)
  if (props.signal.aborted || runs.failed.value) return
  if (!selected.value) batch.value = runs.items.value[0]?.batch
  else await events.load(props.signal)
}
watch(batch, (id, old) => {
  events.reset()
  if (old !== undefined || !selected.value?.channels.some(item => item.channel === filter.value)) filter.value = null
  if (id) void events.load(props.signal)
})
watch(runs.items, items => { if (!batch.value && items.length) batch.value = items[0].batch })
watch(() => props.sequence, () => {
  // Preserve the user's position in previously loaded pages until an explicit refresh.
  if (props.online && !runs.offset.value && !events.offset.value && !events.busy.value) void refresh()
})
if (props.online) void refresh()
</script>

<template>
  <section class="view-stack" data-testid="runs">
    <header class="page-heading"><div>
      <p class="eyebrow"><Icon name="logs" />结构化事件 · 本设备时间</p>
      <h1>运行记录</h1><p>按批次查看通道结果和任务事件。筛选仅作用于已加载的事件。</p>
    </div><button type="button" class="text-button" :disabled="!online || runs.busy.value || events.busy.value" @click="refresh">
      <Icon name="refresh" :size="16" />刷新</button></header>
    <div class="run-filters">
      <label v-if="runs.items.value.length">批次
        <select id="run-batch" v-model="batch" :disabled="!online">
          <option v-for="run in runs.items.value" :key="run.batch" :value="run.batch">
            {{ formatTime(run.started, true) }} · {{ run.batch }}
          </option>
        </select>
      </label>
      <button v-if="runs.more.value" data-testid="more-runs" type="button" class="secondary-button"
        :disabled="!online || runs.busy.value" @click="runs.load(signal, true)">加载更多批次</button>
      <label v-if="selected">通道
        <select id="run-channel" v-model="filter">
          <option :value="null">所有通道</option>
          <option v-for="item in selected.channels" :key="item.channel" :value="item.channel">{{ title(item.channel) }}</option>
        </select>
      </label>
      <div v-if="selected" class="segmented" role="group" aria-label="事件筛选">
        <button type="button" :class="{ active: !failures }" @click="failures = false">全部</button>
        <button type="button" :class="{ active: failures }" @click="failures = true">仅异常</button>
      </div>
    </div>
    <p v-if="runs.failed.value" role="alert">无法读取批次，请重试。</p>
    <p v-if="!selected" class="surface empty-state">{{ !online ? '恢复连接后可读取记录' : runs.busy.value ? '正在读取批次' : '本页没有可见批次' }}</p>
    <section v-else class="surface logs-panel">
      <header><span>批次 {{ selected.batch }}</span><strong>已加载 {{ events.items.value.length }} 条事件</strong></header>
      <div class="run-summary"><span v-for="item in selected.channels" :key="item.channel">
        {{ title(item.channel) }} · {{ stateLabel(item.state) }}</span></div>
      <p v-if="events.failed.value" role="alert">无法读取事件，请重试。</p>
      <EventList :events="visible" :empty-text="events.busy.value ? '正在读取事件' : '当前没有符合条件的事件'" />
      <button v-if="events.more.value" data-testid="more-events" type="button" class="secondary-button"
        :disabled="!online || events.busy.value" @click="events.load(signal, true)">加载更多事件</button>
    </section>
  </section>
</template>
