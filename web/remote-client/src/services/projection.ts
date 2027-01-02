import { readCapabilities, type ChannelSnapshot, type ChannelStatus, type RemoteSnapshot, type RunEvent, type ScheduleSlot, type WebActivity, type WebSnapshot } from '../domain'

export function formatTime(value: string, date = false) {
  const instant = new Date(value)
  if (!Number.isFinite(instant.getTime())) return '时间未知'
  return instant.toLocaleString('zh-CN', {
    ...(date ? { year: 'numeric', month: '2-digit', day: '2-digit' } as const : {}),
    hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false,
  })
}

export function channelName(id: string, channels: ChannelSnapshot[]) {
  if (id === '') return '本机'
  return channels.find(item => item.id === id)?.name || id
}

export function channelStatus(state?: string, online = true): ChannelStatus {
  switch (state?.toLowerCase()) {
    case 'failed': case 'error': case 'timeout': return 'failed'
    case 'stopped': case 'interrupted': case 'cancelled': case 'canceled': return 'stopped'
    case 'done': case 'success': case 'succeeded': case 'complete': case 'completed': return 'done'
    case 'running': return 'running'
    default: return online ? 'unknown' : 'offline'
  }
}

export function stateLabel(state: string) {
  switch (state) {
    case 'timeout': return '超时'
    case 'interrupted': return '已中断'
    case 'launched': return '已启动，未等待退出'
    case 'acknowledged': return '中断已核实'
    case 'uncertain': return '待核实'
    case 'pending': return '等待中'
    case 'skipped': return '已跳过'
    case 'started': return '已开始'
    default: return ({ running: '运行中', failed: '异常', done: '已完成', stopped: '已停止',
      offline: '离线', unknown: '状态待核实' })[channelStatus(state)]
  }
}

export function projectEvent(row: WebActivity, channels: ChannelSnapshot[]): RunEvent {
  const status = channelStatus(row.state)
  const details = [channelName(row.channel, channels), stateLabel(row.state)]
  if (row.durationMs != null) details.push('耗时 ' + (row.durationMs / 1000).toLocaleString('zh-CN') + ' 秒')
  if (row.exitCode != null) details.push('退出码 ' + row.exitCode)
  return {
    id: JSON.stringify([row.channel, row.index, row.name, row.state, row.at]),
    channelId: row.channel, at: formatTime(row.at, true), title: row.name,
    kind: status === 'unknown' || status === 'offline' ? 'info' : status,
    detail: details.join(' · '),
  }
}

function schedule(source: WebSnapshot): ScheduleSlot[] {
  const labels = new Map(source.tasks.map(task => [task.id, task.name + (task.enabled ? '' : '（已停用）')]))
  const taskName = (id: string) => id === '' ? '等待' : labels.get(id) || id
  return source.today.map(slot => {
    // Legacy multi-channel slots only carry a union. Never zip or duplicate it across channels.
    const queues = slot.queues?.length ? slot.queues : slot.channels.length === 1
      ? [{ channel: slot.channels[0], tasks: slot.tasks }] : []
    return {
      id: slot.id, time: slot.time, automatic: source.automatic && !!slot.time,
      channels: slot.channels,
      queueEntries: slot.queues ?? [],
      queues: queues.map(queue => ({ channel: queue.channel, tasks: queue.tasks.map(taskName) })),
      sharedTasks: queues.length ? [] : slot.tasks.map(taskName),
    }
  })
}

export function projectSnapshot(source: WebSnapshot): RemoteSnapshot {
  if (!source?.position?.epoch || !Number.isSafeInteger(source.position.sequence)
    || !Number.isFinite(Date.parse(source.serverTime))) throw new Error('无效的工作区快照')
  const today = schedule(source)
  const run = source.active ?? source.latest ?? undefined
  const slot = today.find(item => item.id === run?.slot)
  const profiles = new Map(source.channels.map(item => [item.id, item]))
  // A local queue has no agent profile. An absent grant must never create a local channel.
  const ids = new Set([...profiles.keys(), ...today.flatMap(item => item.channels),
    ...(run?.channels.map(item => item.channel) ?? [])])
  const channels = Array.from(ids, (id): ChannelSnapshot => {
    const profile = profiles.get(id)
    const capabilities = readCapabilities(profile?.capabilities)
    const result = run?.channels.find(channel => channel.channel === id)
    const online = profile?.online === true
    const observable = online && profile?.enabled === true && capabilities.observation.enabled
      && /^[a-zA-Z0-9_-]{1,64}$/.test(id) && id.toLowerCase() !== 'local'
    const status = channelStatus(result?.state, online || id === '' || !profile)
    const tasks = today.flatMap(item => item.queues.filter(q => q.channel === id).flatMap(q => q.tasks))
    // A channel terminal state does not establish completion of any scheduled task.
    const currentStep = result?.reason || (result ? stateLabel(result.state) :
      status === 'offline' ? '代理离线' : '暂无运行记录')
    return {
      id, name: id === '' ? '本机' : profile?.name || id, icon: '', script: profile?.enabled === false ? '已停用' : '',
      status, online, currentStep,
      startedAt: result && run ? formatTime(run.started) : '',
      endedAt: result?.finished ? formatTime(result.finished) : undefined,
      total: tasks.length, completed: 0, observationAvailable: observable,
      inputAvailable: observable && capabilities.input.enabled,
      steps: tasks.map(label => ({ label, state: 'pending' })),
    }
  })
  return {
    hostName: globalThis.location?.host ?? '', workspaceName: '', capabilities: readCapabilities(source.capabilities),
    serverTime: source.serverTime, syncedAt: formatTime(source.serverTime, true),
    epoch: source.position.epoch, sequence: source.position.sequence, todayKey: source.todayKey ?? undefined,
    revision: source.revision, taskNames: new Map(source.tasks.map(task => [task.id, task.name])),
    today, run, active: source.active === undefined ? undefined : source.active !== null, maintenance: source.maintenance,
    batches: [{ id: run?.batch ?? '', name: run?.slot ?? '', at: slot?.time ?? '',
      mode: source.automatic ? '自动执行' : '手动执行', channels, events: [] }],
  }
}
