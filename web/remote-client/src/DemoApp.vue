<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import type { ChannelSnapshot, DeviceInfo, OperationReceipt, Permission, RemoteSnapshot } from './domain'
import ChannelCard from './components/DemoChannelCard.vue'
import EventList from './components/EventList.vue'
import Icon from './components/Icon.vue'
import ProgressBar from './components/ProgressBar.vue'
import StatusPill from './components/StatusPill.vue'
import { MockRemoteApi } from './services/mockRemoteApi'
import './demo.css'

type View = 'overview' | 'today' | 'runs' | 'device'
type ChannelFilter = 'all' | 'running' | 'failed'
type LogFilter = 'all' | 'failed'
type ConfirmAction = { kind: 'start' } | { kind: 'stop'; channel: ChannelSnapshot }

const api = new MockRemoteApi()
const mockApi = api
const snapshot = ref<RemoteSnapshot>()
const device = ref<DeviceInfo>()
const view = ref<View>('overview')
const filter = ref<ChannelFilter>('all')
const logFilter = ref<LogFilter>('all')
const logBatchIndex = ref(0)
const logChannelId = ref('all')
const selectedChannel = ref<ChannelSnapshot>()
const connection = ref<'connected' | 'disconnected' | 'revoked'>('connected')
const permission = ref<Permission>('control')
const notice = ref('')
const error = ref('')
const confirmAction = ref<ConfirmAction>()
const receipt = ref<OperationReceipt>()
const pendingOperationId = ref('')
const loading = ref(true)
const isMutating = ref(false)
const mobileMode = ref(false)
const demoReceiptTimeout = ref(false)

const currentBatch = computed(() => snapshot.value?.batches[0])
const totalCompleted = computed(() => currentBatch.value?.channels.reduce((sum, item) => sum + item.completed, 0) ?? 0)
const totalItems = computed(() => currentBatch.value?.channels.reduce((sum, item) => sum + item.total, 0) ?? 0)
const activeCount = computed(() => currentBatch.value?.channels.filter(item => item.status === 'running').length ?? 0)
const failedCount = computed(() => currentBatch.value?.channels.filter(item => item.status === 'failed').length ?? 0)
const batchStatus = (items: ChannelSnapshot[]): ChannelSnapshot['status'] => {
  if (!items.length) return 'unknown'
  for (const status of ['running', 'failed', 'offline', 'unknown', 'stopped'] as const) {
    if (items.some(item => item.status === status)) return status
  }
  return 'done'
}
const batchLabel = computed(() => {
  if (connection.value === 'disconnected') return '离线快照'
  const status = batchStatus(currentBatch.value?.channels ?? [])
  return status === 'running' ? '执行中' : status === 'unknown' || status === 'offline' ? '待核实' : '已结束'
})
const canControl = computed(() => connection.value === 'connected' && permission.value === 'control' && !isMutating.value)
const channels = computed(() => {
  const items = currentBatch.value?.channels ?? []
  return filter.value === 'all' ? items : items.filter(item => filter.value === 'running' ? item.status === 'running' : item.status === 'failed')
})
const recentEvents = computed(() => currentBatch.value?.events.slice(0, 6) ?? [])
const selectedEvents = computed(() => selectedChannel.value ? (currentBatch.value?.events.filter(item => !item.channelId || item.channelId === selectedChannel.value?.id) ?? []) : [])
const selectedSteps = computed(() => selectedChannel.value?.steps ?? [])
const logBatch = computed(() => snapshot.value?.batches[logBatchIndex.value] ?? currentBatch.value)
const logEvents = computed(() => (logBatch.value?.events ?? []).filter(event => (logFilter.value === 'all' || event.kind === 'failed') && (logChannelId.value === 'all' || event.channelId === logChannelId.value)))

const setView = (next: View) => {
  view.value = next
  selectedChannel.value = undefined
  error.value = ''
}

const showNotice = (message: string) => {
  notice.value = message
  window.setTimeout(() => { if (notice.value === message) notice.value = '' }, 5000)
}

const loadSnapshot = async () => {
  loading.value = true
  try {
    snapshot.value = await api.readSnapshot()
    device.value = await api.readDevice()
    connection.value = 'connected'
    permission.value = device.value.permission
  } catch (reason) {
    connection.value = 'disconnected'
    error.value = reason instanceof Error ? reason.message : '无法读取远程工作区'
  } finally {
    loading.value = false
  }
}

const selectChannel = (channel: ChannelSnapshot) => {
  selectedChannel.value = channel
}

const requestStart = () => {
  if (!canControl.value) return
  confirmAction.value = { kind: 'start' }
}

const requestStop = (channel: ChannelSnapshot) => {
  if (!canControl.value || channel.status !== 'running') return
  confirmAction.value = { kind: 'stop', channel }
}

const closeConfirm = () => {
  if (!isMutating.value) confirmAction.value = undefined
}

const confirmOperation = async () => {
  const action = confirmAction.value
  if (!action || !canControl.value || !currentBatch.value) return
  isMutating.value = true
  error.value = ''
  try {
    if (action.kind === 'start') {
      const preflight = await api.preflightStart()
      if (!preflight.allowed) {
        error.value = preflight.reason ?? '预检未通过，未发送启动请求。'
        return
      }
      const nextReceipt = await api.start(preflight.operationId)
      handleReceipt(nextReceipt)
    } else {
      const nextReceipt = await api.stop(currentBatch.value.id, action.channel.id)
      handleReceipt(nextReceipt)
    }
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : '操作失败，未确认是否生效。'
  } finally {
    isMutating.value = false
    confirmAction.value = undefined
  }
}

const handleReceipt = (nextReceipt: OperationReceipt) => {
  receipt.value = nextReceipt
  if (nextReceipt.status === 'accepted') {
    showNotice(nextReceipt.message)
    void loadSnapshot()
  } else {
    pendingOperationId.value = nextReceipt.operationId
  }
}

const queryPendingOperation = async () => {
  if (!pendingOperationId.value) return
  isMutating.value = true
  try {
    const nextReceipt = await api.queryOperation(pendingOperationId.value)
    receipt.value = nextReceipt
    pendingOperationId.value = ''
    showNotice(nextReceipt.message)
    await loadSnapshot()
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : '查询操作结果失败。'
  } finally {
    isMutating.value = false
  }
}

const toggleConnectionDemo = async () => {
  if (connection.value === 'connected') {
    connection.value = 'disconnected'
    showNotice('已断开连接，页面保留最后一次同步的快照。')
  } else {
    await loadSnapshot()
    showNotice('已重新同步工作区。')
  }
}

const revokeDevice = () => {
  connection.value = 'revoked'
  snapshot.value = undefined
  device.value = undefined
  selectedChannel.value = undefined
  receipt.value = undefined
}

const toggleDemoReadOnly = () => {
  permission.value = permission.value === 'control' ? 'read' : 'control'
  showNotice(permission.value === 'read' ? '当前设备已切换为只读权限。' : '当前设备已恢复任务控制权限。')
}

const toggleDemoReceipt = () => {
  demoReceiptTimeout.value = !demoReceiptTimeout.value
  if (mockApi) mockApi.simulateReceiptTimeout = demoReceiptTimeout.value
}

const openSelectedLogs = () => {
  const channelId = selectedChannel.value?.id ?? 'all'
  selectedChannel.value = undefined
  logBatchIndex.value = 0
  logChannelId.value = channelId
  setView('runs')
}

const resetDemo = async () => {
  if (mockApi) {
    mockApi.simulateReceiptTimeout = false
    demoReceiptTimeout.value = false
  }
  connection.value = 'connected'
  permission.value = 'control'
  receipt.value = undefined
  pendingOperationId.value = ''
  await loadSnapshot()
  setView('overview')
  showNotice('演示数据已重置。')
}

const progressLabel = computed(() => `${totalCompleted.value} / ${totalItems.value} 项`)
const todayLabel = '1 月 1 日 · 星期五'

onMounted(() => { void loadSnapshot() })
</script>

<template>
  <div class="app-shell" :class="'mode-' + (mobileMode ? 'mobile' : 'desktop')">
    <header class="topbar">
      <button class="brand" type="button" aria-label="返回总览" @click="setView('overview')"><span class="brand-mark">Y</span><span>Yomori</span><em>本地演示</em></button>
      <nav class="desktop-nav" aria-label="工作区导航">
        <button :class="{ active: view === 'overview' }" type="button" @click="setView('overview')"><Icon name="home" :size="17" />总览</button>
        <button :class="{ active: view === 'today' }" type="button" @click="setView('today')"><Icon name="calendar" :size="17" />今日安排</button>
        <button :class="{ active: view === 'runs' }" type="button" @click="setView('runs')"><Icon name="logs" :size="17" />运行记录</button>
        <button :class="{ active: view === 'device' }" type="button" @click="setView('device')"><Icon name="device" :size="17" />设备与权限</button>
      </nav>
      <div class="top-actions">
        <button class="connection" type="button" @click="setView('device')"><span class="status-dot" :class="'dot-' + connection"></span><span>{{ snapshot?.hostName ?? '家中电脑' }} · {{ connection === 'connected' ? '在线' : connection === 'revoked' ? '已撤权' : '离线' }}</span></button>
        <button class="layout-toggle" type="button" :aria-label="mobileMode ? '切换桌面布局' : '切换手机布局'" @click="mobileMode = !mobileMode"><Icon :name="mobileMode ? 'device' : 'home'" :size="16" />{{ mobileMode ? '自适应' : '手机布局' }}</button>
      </div>
    </header>

    <main id="main-content" class="main-content" tabindex="-1">
      <div v-if="loading && !snapshot" class="loading-state surface"><span class="spinner"></span><strong>正在读取工作区</strong><small>只读取当前设备有权查看的内容</small></div>
      <section v-else-if="connection === 'revoked'" class="result-card surface"><span class="result-icon"><Icon name="lock" :size="25" /></span><h1>已退出此设备</h1><p>此设备无法继续查看远程工作区，主控电脑上的后台任务不会受到影响。</p><button class="primary-button" type="button" @click="resetDemo"><Icon name="refresh" :size="17" />重新进入演示</button></section>
      <template v-else>
        <div v-if="connection === 'disconnected'" class="notice-banner offline-banner" role="status"><Icon name="offline" :size="19" /><span><strong>连接已断开</strong><small>保留 {{ snapshot?.syncedAt ?? '最近一次' }} 的快照，任务操作已禁用。</small></span><button type="button" @click="toggleConnectionDemo">恢复连接</button></div>
        <div v-if="permission === 'read'" class="notice-banner read-banner" role="status"><Icon name="shield" :size="19" /><span><strong>当前设备仅可查看</strong><small>启动、停止和其他写操作已隐藏。</small></span><button type="button" @click="setView('device')">查看权限</button></div>
        <div v-if="notice" class="notice-banner success-banner" role="status"><Icon name="check" :size="19" /><span>{{ notice }}</span><button type="button" aria-label="关闭提示" @click="notice = ''"><Icon name="close" :size="16" /></button></div>
        <div v-if="error" class="notice-banner error-banner" role="alert"><Icon name="alert" :size="19" /><span>{{ error }}</span><button type="button" aria-label="关闭错误" @click="error = ''"><Icon name="close" :size="16" /></button></div>

        <section v-if="receipt" class="receipt-banner surface" :class="'receipt-' + receipt.status"><span class="receipt-icon"><Icon :name="receipt.status === 'accepted' ? 'check' : 'clock'" :size="20" /></span><span><strong>{{ receipt.status === 'accepted' ? '操作已收到回执' : '结果待核实' }}</strong><small>{{ receipt.message }}</small></span><button v-if="receipt.status === 'unknown'" class="primary-button compact" type="button" :disabled="isMutating" @click="queryPendingOperation"><Icon name="refresh" :size="15" />查询结果</button><button v-else class="icon-button" type="button" aria-label="关闭回执" @click="receipt = undefined"><Icon name="close" :size="16" /></button></section>

        <section v-if="view === 'overview'" class="view-stack">
          <section class="hero-card">
            <div class="hero-art"><span class="sun"></span><span class="horizon horizon-back"></span><span class="horizon horizon-front"></span></div>
            <div class="hero-content"><p class="eyebrow"><Icon name="calendar" :size="15" />{{ todayLabel }} · 主机当地时间　{{ currentBatch?.at }} {{ currentBatch?.mode }}</p><div class="hero-title"><h1>{{ currentBatch?.name ?? '今日批次' }}</h1><span class="hero-state" :class="'hero-' + (activeCount ? 'running' : 'done')"><i></i>{{ batchLabel }}</span></div><div class="hero-progress-label"><span>本批次已完成</span><b>{{ progressLabel }}</b></div><ProgressBar :value="totalCompleted" :max="totalItems" /><div class="hero-summary"><span v-if="activeCount">{{ activeCount }} 路运行中</span><span v-if="failedCount">{{ failedCount }} 路异常</span><span>{{ currentBatch?.channels.length ?? 0 }} 路通道</span></div></div><span class="sync-stamp"><Icon :name="connection === 'connected' ? 'wifi' : 'offline'" :size="15" />{{ connection === 'connected' ? '已同步' : '最后同步' }} {{ snapshot?.syncedAt }}</span>
          </section>
          <div class="hero-meta"><span>{{ snapshot?.hostName }} · {{ snapshot?.workspaceName }}</span><span>Epoch {{ snapshot?.epoch }} · Sequence {{ snapshot?.sequence }}</span></div>

          <div class="dashboard-grid">
            <section class="panel-section"><div class="section-heading"><div><h2>通道状态 <span class="count-badge">{{ currentBatch?.channels.length ?? 0 }}</span></h2><p>点击通道查看队列、当前步骤和最近事件</p></div><div class="segmented" role="group" aria-label="通道筛选"><button v-for="option in [{ value: 'all', label: '全部' }, { value: 'running', label: '运行中' }, { value: 'failed', label: '异常' }]" :key="option.value" type="button" :class="{ active: filter === option.value }" @click="filter = option.value as ChannelFilter">{{ option.label }}</button></div></div><div class="channel-list"><ChannelCard v-for="channel in channels" :key="channel.id" :channel="channel" :offline="connection === 'disconnected'" @select="selectChannel" /><div v-if="!channels.length" class="empty-state surface"><Icon name="check" :size="24" /><span>没有符合筛选条件的通道</span><button type="button" @click="filter = 'all'">查看全部</button></div></div><button class="schedule-link surface" type="button" @click="setView('today')"><span class="schedule-icon"><Icon name="calendar" :size="21" /></span><span><strong>查看今日安排</strong><small>核对已执行的时段与任务顺序</small></span><Icon name="chevron" :size="18" /></button></section>
            <section class="panel-section activity-section"><div class="section-heading simple"><div><h2>最近动态</h2><p>当前设备有权查看的事件</p></div><button class="text-button" type="button" @click="setView('runs')">全部记录 <Icon name="arrow" :size="15" /></button></div><div class="surface event-box"><EventList :events="recentEvents" /></div></section>
          </div>
        </section>

        <section v-else-if="view === 'today'" class="view-stack"><div class="page-heading"><div><p class="eyebrow"><Icon name="calendar" :size="15" />主机当地时间</p><h1>今日安排</h1><p>按主机日期查看生效时段、通道和任务顺序</p></div><StatusPill :status="activeCount ? 'running' : 'done'" /></div><div class="schedule-grid"><div class="schedule-column"><article v-for="(batch, index) in snapshot?.batches" :key="batch.id" class="schedule-card surface"><header><div><span class="schedule-time">{{ batch.at }}</span><h2>{{ batch.name }}</h2><small>{{ batch.id }} · {{ batch.mode }}</small></div><StatusPill :status="batchStatus(batch.channels)" /></header><details v-for="channel in batch.channels" :key="`${batch.id}-${channel.id}`"><summary><span class="game-icon small" :class="'game-' + channel.icon">{{ channel.icon === 'ark' ? '明' : channel.icon === 'genshin' ? '原' : channel.icon === 'hsr' ? '星' : '绝' }}</span><span>{{ channel.id.replace('channel-', '通道 ') }} · {{ channel.name }}</span><small>{{ channel.completed }}/{{ channel.total }}</small><StatusPill :status="channel.status" /><Icon name="chevron" :size="15" /></summary><ol><li v-for="step in channel.steps" :key="step.label" :class="'step-' + step.state">{{ step.label }}<span>{{ step.state === 'done' ? '已完成' : step.state === 'failed' ? '超时' : step.state === 'current' ? '执行中' : '未执行' }}</span></li></ol></details><footer><span>{{ batch.mode }} · 运行后保留连接</span><button type="button" @click="logBatchIndex = index; setView('runs')">查看记录 <Icon name="arrow" :size="14" /></button></footer></article></div><aside class="manual-card surface"><div class="manual-title"><span class="schedule-icon"><Icon name="play" :size="20" /></span><div><h2>手动补领</h2><p>只执行一个受限的手动时段</p></div><span class="manual-badge">W2</span></div><div class="manual-target"><span class="game-icon game-ark">明</span><div><strong>明日方舟 · 领取奖励</strong><small>通道 01 · MAA · 1 项</small></div></div><div class="guard-note"><strong>运行前会重新预检</strong><span>{{ activeCount ? '已有批次执行中，请等当前批次结束。' : '只影响授权的通道，任务结束后保留连接。' }}</span></div><button v-if="permission === 'control'" class="primary-button" type="button" :disabled="!canControl || activeCount > 0" @click="requestStart"><Icon name="play" :size="17" />检查并启动</button><p v-else class="muted-note">当前为只读权限，启动入口已隐藏。</p><button class="text-button" type="button" @click="setView('overview')">查看当前批次 <Icon name="arrow" :size="15" /></button></aside></div></section>

        <section v-else-if="view === 'runs'" class="view-stack"><div class="page-heading"><div><p class="eyebrow"><Icon name="logs" :size="15" />结构化事件</p><h1>运行记录</h1><p>只显示当前设备有权查看的批次和事件</p></div></div><div class="run-filters"><label>批次<select v-model.number="logBatchIndex" @change="logChannelId = 'all'"><option v-for="(batch, index) in snapshot?.batches" :key="batch.id" :value="index">{{ batch.name }} · {{ batch.at }}</option></select></label><label>通道<select v-model="logChannelId"><option value="all">所有通道</option><option v-for="channel in logBatch?.channels" :key="channel.id" :value="channel.id">{{ channel.id.replace('channel-', '通道 ') }}</option></select></label><div class="segmented"><button type="button" :class="{ active: logFilter === 'all' }" @click="logFilter = 'all'">全部</button><button type="button" :class="{ active: logFilter === 'failed' }" @click="logFilter = 'failed'">仅异常</button></div></div><section class="surface logs-panel"><header><span>{{ logBatch?.id }} · {{ logBatch?.name }}</span><strong>{{ logEvents.length }} 条记录</strong></header><EventList :events="logEvents" /></section></section>

        <section v-else class="view-stack"><div class="page-heading"><div><p class="eyebrow"><Icon name="shield" :size="15" />连接与授权</p><h1>设备与权限</h1><p>配对、撤权和网络监听由主控电脑管理</p></div></div><div class="device-grid"><div class="device-column"><section class="surface device-card"><header><span class="device-avatar"><Icon name="device" :size="22" /></span><div><h2>{{ snapshot?.hostName ?? '家中电脑' }}</h2><small>独立工作区 · {{ snapshot?.workspaceName ?? '日常工作区' }}</small></div><StatusPill :status="connection === 'connected' ? 'online' : 'offline'" /></header><dl><div><dt>当前设备</dt><dd>{{ device?.label ?? '未知设备' }}</dd></div><div><dt>最后同步</dt><dd>{{ snapshot?.syncedAt ?? '无' }}</dd></div><div><dt>可访问范围</dt><dd>{{ device?.scope ?? '无' }}</dd></div><div><dt>任务权限</dt><dd>{{ permission === 'control' ? '查看、启动和停止' : '仅查看' }}</dd></div><div><dt>画面与键鼠</dt><dd>未授权</dd></div></dl><button class="secondary-button" type="button" @click="revokeDevice"><Icon name="lock" :size="16" />退出此设备</button></section></div><section class="surface demo-card"><div><h2>本地演示控制</h2><p>这些开关只改变当前页面的演示状态。实际授权仍由主控电脑决定。</p></div><div class="demo-switches"><button type="button" class="demo-switch" @click="toggleDemoReadOnly"><span><strong>模拟只读权限</strong><small>隐藏启动和停止操作</small></span><span class="switch" :class="{ on: permission === 'read' }"><i></i></span></button><button type="button" class="demo-switch" @click="toggleConnectionDemo"><span><strong>模拟断线</strong><small>保留最后同步内容，禁用任务操作</small></span><span class="switch" :class="{ on: connection === 'disconnected' }"><i></i></span></button><button type="button" class="demo-switch" @click="toggleDemoReceipt"><span><strong>模拟回执超时</strong><small>下次写操作先显示结果待核实</small></span><span class="switch" :class="{ on: demoReceiptTimeout }"><i></i></span></button></div><button class="primary-button" type="button" @click="resetDemo"><Icon name="refresh" :size="17" />重置演示数据</button></section></div></section>
      </template>
    </main>

    <nav class="mobile-nav" aria-label="移动端工作区导航"><button v-for="item in [{ view: 'overview' as View, label: '总览', icon: 'home' }, { view: 'today' as View, label: '今日安排', icon: 'calendar' }, { view: 'runs' as View, label: '运行记录', icon: 'logs' }, { view: 'device' as View, label: '设备', icon: 'device' }]" :key="item.view" type="button" :class="{ active: view === item.view }" @click="setView(item.view)"><Icon :name="item.icon" :size="18" /><span>{{ item.label }}</span></button></nav>

    <footer class="footer"><span>Yomori 远程工作区 · 同源只读前端</span><span v-if="snapshot">最后同步 {{ snapshot.syncedAt }}</span></footer>

    <div v-if="confirmAction" class="modal-backdrop" role="presentation" @click.self="closeConfirm"><section class="confirm-card surface" role="dialog" aria-modal="true" aria-labelledby="confirm-title"><span class="result-icon"><Icon :name="confirmAction.kind === 'start' ? 'play' : 'stop'" :size="24" /></span><h2 id="confirm-title">{{ confirmAction.kind === 'start' ? '启动手动补领？' : `停止${confirmAction.channel.name}？` }}</h2><dl><div><dt>主机</dt><dd>{{ snapshot?.hostName }} · {{ snapshot?.workspaceName }}</dd></div><div v-if="confirmAction.kind === 'stop'"><dt>当前批次</dt><dd>{{ currentBatch?.name }} · {{ currentBatch?.id }}</dd></div><div><dt>{{ confirmAction.kind === 'start' ? '预检范围' : '仅此通道' }}</dt><dd>{{ confirmAction.kind === 'start' ? '通道 01 · 领取奖励' : `${confirmAction.channel.id.replace('channel-', '通道 ')} · ${confirmAction.channel.currentStep}` }}</dd></div></dl><p class="guard-note">{{ confirmAction.kind === 'start' ? '只执行这个手动时段，不会修改现有日历或自动运行设置。提交时会再次预检。' : '本通道当前任务和后续队列将停止，已完成的项目保留。其他通道不受影响。' }}</p><div class="modal-actions"><button class="secondary-button" type="button" :disabled="isMutating" @click="closeConfirm">取消</button><button class="primary-button" :class="{ danger: confirmAction.kind === 'stop' }" type="button" :disabled="isMutating" @click="confirmOperation"><span v-if="isMutating" class="spinner small"></span><Icon v-else :name="confirmAction.kind === 'start' ? 'play' : 'stop'" :size="16" />{{ isMutating ? '正在提交' : confirmAction.kind === 'start' ? '确认启动' : '确认停止' }}</button></div></section></div>

    <div v-if="selectedChannel" class="drawer-backdrop" @click.self="selectedChannel = undefined"><aside class="channel-drawer surface" aria-label="通道详情"><button class="drawer-close icon-button" type="button" aria-label="关闭详情" @click="selectedChannel = undefined"><Icon name="close" :size="18" /></button><header class="drawer-header"><span class="game-icon large" :class="'game-' + selectedChannel.icon">{{ selectedChannel.icon === 'ark' ? '明' : selectedChannel.icon === 'genshin' ? '原' : selectedChannel.icon === 'hsr' ? '星' : '绝' }}</span><div><h2>{{ selectedChannel.name }}</h2><small>{{ selectedChannel.id.replace('channel-', '通道 ') }} · {{ selectedChannel.script }}</small></div><StatusPill :status="selectedChannel.status" /></header><section class="drawer-section"><div class="between"><h3>{{ currentBatch?.name }}</h3><small>{{ currentBatch?.id }} · {{ currentBatch?.at }}</small></div><div class="between drawer-meta"><span><i class="status-dot" :class="selectedChannel.online ? 'dot-online' : 'dot-disconnected'"></i>{{ connection === 'disconnected' ? '上次同步时' : '' }}代理{{ selectedChannel.online ? '在线' : '离线' }}</span><strong>完成 {{ selectedChannel.completed }} / {{ selectedChannel.total }} 项</strong></div><ol class="step-list"><li v-for="step in selectedSteps" :key="step.label" :class="'step-' + step.state"><Icon :name="step.state === 'done' ? 'check' : step.state === 'failed' ? 'alert' : step.state === 'current' ? 'clock' : 'clock'" :size="17" /><span>{{ step.label }}</span><small>{{ step.state === 'done' ? '已完成' : step.state === 'failed' ? '超时' : step.state === 'current' ? '执行中' : '未执行' }}</small></li></ol><div v-if="selectedChannel.status === 'failed'" class="failure-note"><strong>未能进入地图界面</strong><p>已成功启动游戏，等待地图界面超时。请在主控电脑核对有无更新弹窗，再决定是否重新安排。</p></div><div v-if="selectedChannel.status === 'running' && permission === 'control'" class="drawer-action"><button class="secondary-button danger-outline" type="button" :disabled="!canControl" @click="requestStop(selectedChannel)"><Icon name="stop" :size="16" />停止此通道</button><small>只影响 {{ currentBatch?.id }} 的{{ selectedChannel.id.replace('channel-', '通道 ') }}，其他通道保持原状。</small></div><p v-else-if="selectedChannel.status === 'running'" class="muted-note">当前仅可查看，需要任务控制权限才能停止通道。</p></section><section class="drawer-section"><h3>通道记录</h3><EventList :events="selectedEvents" /><button class="text-button" type="button" @click="openSelectedLogs">查看本批次记录 <Icon name="arrow" :size="15" /></button></section></aside></div>
  </div>
</template>
