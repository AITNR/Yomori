import type { DeviceInfo, OperationReceipt, PreflightResult } from '../domain'
import { createMockSnapshot } from '../data/mockSnapshot'
import type { RemoteApi } from './remoteApi'

const now = () => new Date().toISOString()

export class MockRemoteApi implements RemoteApi {
  private snapshot = createMockSnapshot()
  private pending = new Map<string, OperationReceipt>()
  public simulateReceiptTimeout = false

  async readSnapshot() {
    return structuredClone(this.snapshot)
  }

  async readDevice(): Promise<DeviceInfo> {
    return { label: '我的浏览器', browser: '本地浏览器', scope: '通道 01 至 04', permission: 'control' }
  }

  async preflightStart(): Promise<PreflightResult> {
    const active = this.snapshot.batches[0].channels.some(channel => channel.status === 'running')
    return active
      ? { allowed: false, reason: '已有批次执行中，请等当前批次结束后再启动。', affectedChannels: [], operationId: crypto.randomUUID() }
      : { allowed: true, affectedChannels: ['channel-01'], operationId: crypto.randomUUID() }
  }

  async start(operationId: string): Promise<OperationReceipt> {
    const receipt: OperationReceipt = { operationId, action: 'start', status: this.simulateReceiptTimeout ? 'unknown' : 'accepted', message: this.simulateReceiptTimeout ? '启动回执未在期限内返回，请查询原操作。' : '手动时段已启动，仅执行通道 01。', at: now() }
    if (receipt.status === 'unknown') this.pending.set(operationId, { ...receipt, status: 'accepted' })
    else this.applyStart()
    return receipt
  }

  async stop(batchId: string, channelId: string): Promise<OperationReceipt> {
    const operationId = `${batchId}:${channelId}:${crypto.randomUUID()}`
    const receipt: OperationReceipt = { operationId, action: 'stop', status: this.simulateReceiptTimeout ? 'unknown' : 'accepted', message: this.simulateReceiptTimeout ? '停止回执未在期限内返回，请查询原操作。' : '已请求停止此通道，等待通道终态。', at: now() }
    if (receipt.status === 'unknown') this.pending.set(operationId, { ...receipt, status: 'accepted' })
    else this.applyStop(channelId)
    return receipt
  }

  async queryOperation(operationId: string): Promise<OperationReceipt> {
    const receipt = this.pending.get(operationId)
    if (!receipt) return { operationId, action: 'start', status: 'failed', message: '找不到原操作，请刷新后核对批次状态。', at: now() }
    this.pending.delete(operationId)
    if (receipt.action === 'start') this.applyStart()
    else this.applyStop('channel-01')
    return receipt
  }

  private applyStart() {
    const channel = this.snapshot.batches[0].channels[0]
    channel.status = 'running'
    channel.completed = 0
    channel.currentStep = channel.steps[0]?.label ?? '执行中'
    this.snapshot.batches[0].events.unshift({ id: crypto.randomUUID(), at: '现在', kind: 'running', title: '明日方舟 · 手动时段开始', detail: '启动回执已确认，连接已保留', channelId: channel.id })
  }

  private applyStop(channelId: string) {
    const channel = this.snapshot.batches[0].channels.find(item => item.id === channelId)
    if (!channel) return
    channel.status = 'stopped'
    channel.currentStep = '剩余任务已取消'
    channel.endedAt = '现在'
    this.snapshot.batches[0].events.unshift({ id: crypto.randomUUID(), at: '现在', kind: 'stopped', title: `${channel.name} · 通道已停止`, detail: '已完成项目保留，剩余队列已取消', channelId })
  }
}
