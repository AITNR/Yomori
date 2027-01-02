<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { ChannelSnapshot, RemoteCapabilities, RemoteSnapshot, RunEvent } from '../domain'
import type { HttpRemoteApi } from '../services/remoteApi'
import type { TaskActions } from '../services/useTaskActions'
import { channelStatus, formatTime, projectEvent } from '../services/projection'
import { usePages } from '../services/usePages'
import ChannelCard from './ChannelCard.vue'
import EventList from './EventList.vue'
import Icon from './Icon.vue'
import ObservationVideo from '../observation/ObservationVideo.vue'
import RunHistory from './RunHistory.vue'
import StatusPill from './StatusPill.vue'
import Today from './Today.vue'
import TaskConfirmation from './TaskConfirmation.vue'
import type { Fallback } from '../observation/receiver'

const props = defineProps<{ snapshot: RemoteSnapshot; api: HttpRemoteApi; signal: AbortSignal; online: boolean; capabilities: RemoteCapabilities; actions: TaskActions; inputFrozen: boolean }>()
const emit = defineEmits<{ revoke: []; retry: []; denied: []; freezeInput: [] }>()
const navigation = [
  { view: 'overview', label: '总览', icon: 'home' }, { view: 'today', label: '今日安排', icon: 'calendar' },
  { view: 'runs', label: '运行记录', icon: 'logs' }, { view: 'device', label: '设备与权限', icon: 'device' },
] as const
type View = (typeof navigation)[number]['view']
const view = ref<View>('overview')
const filters = [{ key: 'all', name: '全部' }, { key: 'running', name: '运行中' }, { key: 'failed', name: '异常' }]
const filter = ref('all')
const selectedId = ref<string>()
const selectedBatch = ref<string>()
const logChannel = ref<string>()
const observationTarget = ref<string>()
const observationOpen = ref(false)
const inputAtOpen = ref(false)
const observationKey = ref(0)
const observationMessage = ref<string>()
const details = ref<HTMLDialogElement>()
const channels = computed(() => props.snapshot.batches[0].channels)
const shown = computed(() => channels.value.filter(channel => filter.value === 'all' || channel.status === filter.value))
const selected = computed(() => channels.value.find(item => item.id === selectedId.value))
const queues = computed(() => (props.snapshot.today ?? []).flatMap(slot => slot.queues
  .filter(queue => queue.channel === selectedId.value).map(queue => ({ ...queue, time: slot.time, slot: slot.id }))))
const run = computed(() => props.snapshot.run)
const permission = computed(() => {
  const grant = props.actions.grant
  if (!grant) return '仅查看'
  return [grant.control.some(row => row.preflight && row.start) && '启动', grant.control.some(row => row.stop) && '停止',
    grant.arrangement.some(row => row.entries.length) && '编排'].filter(Boolean).join('、') || '仅查看'
})
const stop = computed(() => {
  if (!run.value || run.value.batch !== selectedBatch.value || selectedId.value === undefined) return
  const target = { slot: run.value.slot, batch: run.value.batch, channel: selectedId.value }
  return props.actions.canPrepare(target) ? target : undefined
})
function prepareStop() {
  const target = stop.value
  if (!target || props.actions.locked) return
  details.value?.close()
  void props.actions.prepare(target)
}
function canObserve(channel?: ChannelSnapshot) {
  return !!channel && props.online && props.capabilities.observation.enabled && channel.online && channel.observationAvailable
}
const inputAvailable = computed(() => !props.inputFrozen && canObserve(selected.value)
  && props.capabilities.input.enabled && selected.value?.inputAvailable === true)
// An existing read-only connection has no input handler. Never upgrade or restart it on a push.
const canRequestInput = computed(() => inputAvailable.value && (!observationOpen.value || inputAtOpen.value))
function closeObservation(clearMessage = true) {
  observationOpen.value = false
  observationTarget.value = undefined
  if (clearMessage) observationMessage.value = undefined
  observationKey.value++
}
function requestObservation() {
  const channel = selected.value
  if (!channel || !canObserve(channel)) return
  observationMessage.value = undefined
  observationTarget.value = channel.id
  inputAtOpen.value = inputAvailable.value
  observationOpen.value = true
  observationKey.value++
}
function observationEnded(reason: Fallback) {
  closeObservation(false)
  observationMessage.value = ({
    stopped: '已停止查看。', hidden: '页面已切到后台，画面已关闭。', revoked: '查看权限已失效。',
    disconnected: '主控连接已结束，画面已关闭。', timeout: '等待画面超时，已关闭查看。',
    unsupported: '此浏览器不支持所需的视频接收能力。', address: '无法核对局域网地址，已关闭查看。',
    invalid: '视频连接校验失败，已关闭查看。',
  } satisfies Record<Fallback, string>)[reason]
}
const results = computed(() => run.value?.channels.map(item => channelStatus(item.state)) ?? [])
const recent = usePages<RunEvent>(async offset => {
  const page = await props.api.readEvents(run.value!.batch, offset, props.signal)
  return { items: page.events.map(row => projectEvent(row, channels.value)), more: page.more }
}, event => event.id, () => emit('denied'))
const channelEvents = computed(() => recent.items.value.filter(event => event.channelId === selectedId.value))
watch(() => [run.value?.batch, props.snapshot.sequence, view.value] as const, ([batch], previous) => {
  if (batch !== previous?.[0]) recent.reset()
  if (batch && props.online && view.value === 'overview') void recent.load(props.signal)
}, { immediate: true })
watch(selected, next => {
  if (!next) {
    closeObservation()
    if (details.value?.open) details.value.close()
  }
})
watch(() => props.signal, () => closeObservation(), { flush: 'sync' })
watch(() => canObserve(selected.value), allowed => {
  if (!allowed && observationOpen.value) closeObservation()
}, { flush: 'sync' })
watch(() => props.online, online => { if (!online) closeObservation() }, { flush: 'sync' })
function openChannel(id: string) {
  closeObservation()
  selectedBatch.value = props.snapshot.active ? run.value?.batch : undefined
  selectedId.value = id
  details.value?.showModal()
}
function navigate(next: View, channel?: string) {
  closeObservation()
  if (details.value?.open) details.value.close()
  logChannel.value = channel
  selectedId.value = undefined
  view.value = next
}
</script>

<template>
  <div class="app-shell workspace">
    <header class="topbar">
      <button type="button" class="brand" aria-label="返回总览" @click="navigate('overview')">
        <span class="brand-mark">Y</span>Yomori<em>远程</em>
      </button>
      <nav class="desktop-nav" aria-label="工作区导航">
        <button v-for="item in navigation" :key="item.view" type="button" class="nav-item" :class="{ active: view === item.view }"
          :aria-current="view === item.view ? 'page' : undefined" @click="navigate(item.view)">
          <Icon :name="item.icon" :size="17" />{{ item.label }}
        </button>
      </nav>
      <div class="top-actions">
        <button type="button" class="connection" aria-label="连接状态与设备权限" @click="navigate('device')">
          <span class="status-dot" :class="online ? 'dot-online' : 'dot-disconnected'"></span>
          <span>{{ online ? actions.grant ? '已连接 · 已授权' : '已连接 · 仅查看' : '离线快照' }}</span>
        </button>
      </div>
    </header>
    <main class="main-content">
      <div v-if="!online" class="notice-banner offline-banner" role="status" data-testid="offline">
        <Icon name="offline" /><span><strong>连接已断开</strong><small>最后同步 {{ snapshot.syncedAt }}，正在自动重连。</small></span>
        <button type="button" @click="emit('retry')">重试</button>
      </div>
      <div v-if="online && (actions.busy || actions.note || actions.canQuery)" class="notice-banner task-notice" role="status">
        <Icon :name="actions.busy ? 'clock' : 'shield'" />
        <span>{{ actions.busy ? '正在向主控核实，请稍候…' : actions.note }}</span>
        <button v-if="actions.canQuery" type="button" :disabled="actions.busy" @click="actions.checkOperation">回查原操作</button>
      </div>
      <section v-if="view === 'overview'" class="view-stack" data-testid="overview">
        <section class="hero-card">
          <div class="hero-art"><span class="sun"></span><span class="horizon horizon-back"></span><span class="horizon horizon-front"></span></div>
          <div class="hero-content">
            <p class="eyebrow"><Icon name="calendar" :size="16" />主机日期 {{ snapshot.todayKey || '尚未提供' }} · {{ snapshot.hostName }}</p>
            <div class="hero-title">
              <h1>{{ run ? snapshot.active ? '当前批次' : '最近批次' : '暂无可见批次' }}</h1>
              <span class="hero-state">{{ snapshot.maintenance ? '维护中' : permission }}</span>
            </div>
            <p v-if="run" class="run-id">{{ run.batch }} · {{ formatTime(run.started, true) }} 开始（本设备时间）</p>
            <div class="hero-summary">
              <template v-if="run">
                <span>已完成 {{ results.filter(state => state === 'done').length }} / {{ results.length }} 路可见通道</span>
                <span>运行中 {{ results.filter(state => state === 'running').length }} 路</span>
                <span>异常 {{ results.filter(state => state === 'failed').length }} 路</span>
              </template>
              <span v-else>{{ channels.length }} 路可见通道 · 今日 {{ snapshot.today?.length }} 个时段</span>
            </div>
          </div>
          <span class="sync-stamp"><Icon :name="online ? 'wifi' : 'offline'" :size="15" />最后同步 {{ snapshot.syncedAt }}</span>
        </section>
        <div class="dashboard-grid">
          <section class="panel-section">
            <header class="section-heading">
              <div><h2>通道状态 <span class="count-badge">{{ channels.length }}</span></h2><p>选择通道查看今日队列和最近事件</p></div>
              <div class="segmented" role="group" aria-label="通道筛选">
                <button v-for="item in filters" :key="item.key" type="button" :class="{ active: filter === item.key }"
                  :aria-pressed="filter === item.key" @click="filter = item.key">{{ item.name }}</button>
              </div>
            </header>
            <div class="channel-list">
              <ChannelCard v-for="channel in shown" :key="channel.id" :channel="channel" :offline="!online" @select="openChannel" />
              <div v-if="!shown.length" class="empty-state surface">{{ channels.length ? '没有符合筛选条件的通道' : '当前没有可见通道' }}</div>
            </div>
            <button class="schedule-link surface" type="button" @click="navigate('today')">
              <span class="schedule-icon"><Icon name="calendar" /></span>
              <span><strong>查看今日安排</strong><small>核对主机时段和任务顺序</small></span><Icon name="chevron" />
            </button>
          </section>
          <section class="panel-section activity-section">
            <header class="section-heading simple"><div><h2>最近动态</h2><p>本批次 · 本设备时间</p></div>
              <button type="button" class="text-button" @click="navigate('runs')">全部记录<Icon name="arrow" :size="16" /></button>
            </header>
            <div class="surface event-box">
              <EventList :events="recent.items.value.slice(0, 6)" :empty-text="recent.failed.value ? '暂时无法读取事件' : '暂无可见事件'" />
            </div>
          </section>
        </div>
      </section>
      <Today v-else-if="view === 'today'" :slots="snapshot.today ?? []" :channels="channels" :today-key="snapshot.todayKey" :actions="actions" />
      <RunHistory v-else-if="view === 'runs'" :channels="channels" :api="api" :signal="signal" :online="online"
        :initial-channel="logChannel" :sequence="snapshot.sequence" @denied="emit('denied')" />
      <section v-else class="view-stack">
        <header class="page-heading"><div><h1>设备与权限</h1><p>授权范围由主控电脑管理</p></div></header>
        <article class="surface device-card">
          <header><span class="device-avatar"><Icon name="device" /></span><div><h2>{{ snapshot.hostName }}</h2>
            <small>当前浏览器 · 同源 HTTPS</small></div><StatusPill :status="online ? 'online' : 'offline'" /></header>
          <dl>
            <div><dt>最后同步</dt><dd>{{ snapshot.syncedAt }}</dd></div>
            <div><dt>可见通道</dt><dd>{{ channels.map(item => item.name).join('、') || '无' }}</dd></div>
            <div><dt>权限范围</dt><dd>{{ permission }}</dd></div>
            <div v-if="actions.grant"><dt>任务授权到期</dt><dd>{{ formatTime(actions.grant.expiresAt, true) }}（本设备时间）</dd></div>
          </dl>
          <button type="button" data-testid="revoke" class="secondary-button" @click="emit('revoke')"><Icon name="lock" />退出此设备</button>
          <p class="muted-note">退出将撤销此浏览器的访问权限，主控电脑上的任务会继续执行。</p>
        </article>
      </section>
    </main>
    <nav class="mobile-nav" aria-label="移动端工作区导航">
      <button v-for="item in navigation" :key="item.view" type="button" :class="{ active: view === item.view }"
        :aria-current="view === item.view ? 'page' : undefined" @click="navigate(item.view)">
        <Icon :name="item.icon" :size="18" /><span>{{ item.label }}</span>
      </button>
    </nav>
    <dialog ref="details" class="channel-drawer surface" aria-label="通道详情" @close="selectedId = undefined; closeObservation()">
      <template v-if="selected">
        <button type="button" class="drawer-close icon-button" aria-label="关闭详情" @click="details?.close()"><Icon name="close" /></button>
        <header class="drawer-header"><div><h2>{{ selected.name }}</h2><small>{{ selected.currentStep }}</small></div>
          <StatusPill :status="selected.status" /></header>
        <section v-if="canObserve(selected)" class="drawer-section observation-section">
          <div class="between"><h3>{{ canRequestInput ? '通道画面' : '只读画面' }}</h3><small>需主控逐次批准</small></div>
          <p v-if="inputFrozen" role="alert">输入停止结果不明，已冻结后续输入。请在主控电脑核实原窗口的按键和鼠标是否已松开。</p>
          <p v-if="observationOpen && inputAvailable && !inputAtOpen" class="muted-note" role="status">当前画面仍为只读。如需输入，请停止查看并重新打开画面，再单独申请输入。</p>
          <ObservationVideo v-if="observationOpen && observationTarget === selected.id" :key="observationKey"
            :input-enabled="canRequestInput" @freeze-input="emit('freezeInput')"
            :channel-id="selected.id" :revoked="signal" @fallback="observationEnded" />
          <template v-else>
            <p v-if="observationMessage" data-testid="observation-fallback" class="muted-note" role="status">{{ observationMessage }}</p>
            <p class="muted-note">只显示这一路已授权画面，页面切到后台会立即关闭。{{ canRequestInput ? '每次输入都需另行申请。' : '键鼠输入未启用。' }}</p>
            <button data-testid="observe-open" type="button" class="secondary-button" @click="requestObservation">
              <Icon name="device" />打开只读画面
            </button>
          </template>
        </section>
        <button v-if="stop" type="button" class="secondary-button danger-outline" :disabled="actions.locked" @click="prepareStop">
          <Icon name="stop" />预检停止本通道
        </button>
        <section class="drawer-section"><h3>今日队列</h3>
          <p v-if="!queues.length" class="muted-note">暂无可确认归属的队列</p>
          <div v-for="(queue, index) in queues" :key="index">
            <strong>{{ queue.time || '手动' }} · {{ queue.slot }}</strong>
            <ol><li v-for="(task, step) in queue.tasks" :key="step">{{ task }}</li></ol>
          </div>
        </section>
        <section class="drawer-section"><h3>最近事件</h3><EventList :events="channelEvents.slice(0, 6)" empty-text="暂无可见事件" />
          <button v-if="run?.channels.some(item => item.channel === selectedId)" class="text-button" type="button"
            @click="navigate('runs', selectedId)">查看通道记录<Icon name="arrow" /></button>
        </section>
      </template>
    </dialog>
    <TaskConfirmation v-if="actions.pending" :ticket="actions.pending.ticket" :snapshot="snapshot" :busy="actions.busy"
      @cancel="actions.cancel" @confirm="actions.confirm" />
  </div>
</template>
