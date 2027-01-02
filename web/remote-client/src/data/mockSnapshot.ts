import { disabledCapabilities, type BatchSnapshot, type ChannelSnapshot, type RemoteSnapshot, type RunEvent } from '../domain'

const channel = (
  id: string,
  name: string,
  script: string,
  icon: string,
  status: ChannelSnapshot['status'],
  completed: number,
  steps: string[],
  currentStep: string,
): ChannelSnapshot => ({
  id,
  name,
  script,
  icon,
  status,
  online: true,
  observationAvailable: false,
  inputAvailable: false,
  completed,
  total: steps.length,
  currentStep,
  startedAt: '07:30',
  endedAt: status === 'running' ? undefined : '08:05',
  steps: steps.map((label, index) => ({
    label,
    state: index < completed ? 'done' : index === completed && status === 'failed' ? 'failed' : index === completed && status === 'running' ? 'current' : 'pending',
  })),
})

const event = (id: string, at: string, kind: RunEvent['kind'], title: string, detail: string, channelId?: string): RunEvent => ({
  id, at, kind, title, detail, channelId,
})

export const createMockSnapshot = (): RemoteSnapshot => {
  const channels: ChannelSnapshot[] = [
    channel('channel-01', '明日方舟', 'MAA · 日常任务', 'ark', 'running', 2, ['领取每日奖励', '完成日常任务', '公开招募', '收取基建'], '完成日常任务'),
    channel('channel-02', '原神', 'OneDragon · 每日委托', 'genshin', 'failed', 1, ['登录游戏', '领取委托奖励', '树脂检查'], '等待地图界面超时'),
    channel('channel-03', '崩坏：星穹铁道', 'March7th Assistant', 'hsr', 'done', 4, ['每日签到', '领取委托奖励', '派遣任务', '清理体力'], '全部任务已完成'),
    channel('channel-04', '绝区零', 'BetterGI · 每日', 'zzz', 'stopped', 1, ['登录游戏', '领取咖啡', '完成零号空洞'], '剩余任务已取消'),
  ]
  const events = [
    event('evt-04', '08:05', 'failed', '原神 · 每日委托超时', '已启动游戏，等待地图界面超过 90 秒', 'channel-02'),
    event('evt-03', '08:04', 'done', '崩坏：星穹铁道 · 批次完成', '4 项任务已完成，连接已保留', 'channel-03'),
    event('evt-02', '07:48', 'running', '明日方舟 · 进入日常任务', '代理已回执，正在处理第 2 项', 'channel-01'),
    event('evt-01', '07:30', 'info', '晨间时段开始', '3 路通道通过预检，1 路等待旧批次结束'),
  ]
  const morning: BatchSnapshot = { id: 'B-0730', name: '晨间时段', at: '07:30', mode: '自动执行', channels, events }
  const evening: BatchSnapshot = {
    id: 'B-1900',
    name: '晚间时段',
    at: '19:00',
    mode: '自动执行',
    channels: channels.map(item => ({ ...item, status: 'done', completed: item.total, currentStep: '等待执行', endedAt: undefined, steps: item.steps.map(step => ({ ...step, state: 'pending' as const })) })),
    events: [],
  }
  return {
    hostName: '家中电脑',
    workspaceName: '日常工作区',
    serverTime: '2027-01-01T08:06:00+08:00',
    syncedAt: '08:06:12',
    epoch: '00000000-0000-4000-8000-000000000012',
    sequence: 483,
    capabilities: disabledCapabilities(),
    batches: [morning, evening],
  }
}
