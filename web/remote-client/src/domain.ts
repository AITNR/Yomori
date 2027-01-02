export type ConnectionState = 'connected' | 'disconnected' | 'revoked'
export type Permission = 'read' | 'control'
export type ChannelStatus = 'running' | 'done' | 'failed' | 'stopped' | 'unknown' | 'offline'
export type EventKind = 'running' | 'done' | 'failed' | 'stopped' | 'info'

export interface RemoteCapabilities {
  observation: { enabled: boolean }
  input: { enabled: boolean }
}

export const disabledCapabilities = (): RemoteCapabilities => ({
  observation: { enabled: false },
  input: { enabled: false },
})

function record(value: unknown): Record<string, unknown> | undefined {
  return value !== null && typeof value === 'object' ? value as Record<string, unknown> : undefined
}

function enabledFlag(value: unknown) {
  const object = record(value)
  return object ? object.enabled === true : value === true
}

// Capabilities are an explicit server assertion. Missing or malformed fields are off.
export function readCapabilities(value: unknown): RemoteCapabilities {
  const object = record(value)
  const observation = enabledFlag(object?.observation)
  return {
    observation: { enabled: observation },
    input: { enabled: observation && record(object?.input)?.enabled === true },
  }
}

export interface ChannelSnapshot {
  id: string
  name: string
  script: string
  icon: string
  status: ChannelStatus
  online: boolean
  completed: number
  total: number
  currentStep: string
  startedAt: string
  endedAt?: string
  observationAvailable: boolean
  inputAvailable: boolean
  steps: Array<{ label: string; state: 'done' | 'current' | 'pending' | 'failed' }>
}

export interface RunEvent {
  id: string
  at: string
  kind: EventKind
  title: string
  detail: string
  channelId?: string
}

export interface BatchSnapshot {
  id: string
  name: string
  at: string
  mode: '自动执行' | '手动执行'
  channels: ChannelSnapshot[]
  events: RunEvent[]
}

export interface RemoteSnapshot {
  hostName: string
  workspaceName: string
  serverTime: string
  syncedAt: string
  epoch: string
  sequence: number
  revision?: number
  taskNames?: Map<string, string>
  batches: BatchSnapshot[]
  todayKey?: string
  today?: ScheduleSlot[]
  run?: WebRun
  active?: boolean
  maintenance?: boolean
  capabilities: RemoteCapabilities
}

export interface DeviceInfo {
  label: string
  browser: string
  scope: string
  permission: Permission
}

export interface OperationReceipt {
  operationId: string
  action: 'start' | 'stop'
  status: 'accepted' | 'pending' | 'failed' | 'unknown'
  message: string
  at: string
}

export interface PreflightResult {
  allowed: boolean
  reason?: string
  affectedChannels: string[]
  operationId: string
}

export interface ScheduleSlot {
  id: string
  time?: string | null
  automatic: boolean
  channels: string[]
  queues: { channel: string; tasks: string[] }[]
  // Only explicit queue mappings are eligible for task actions. Labels can be ambiguous.
  queueEntries?: { channel: string; tasks: string[] }[]
  sharedTasks: string[]
}

export interface WebRun {
  batch: string
  slot: string
  state: string
  started: string
  finished?: string | null
  channels: Array<{
    channel: string
    state: string
    reason?: string | null
    finished?: string | null
  }>
}

export interface WebActivity {
  channel: string
  index: number
  name: string
  state: string
  at: string
  durationMs?: number | null
  exitCode?: number | null
}

export interface WebSnapshot {
  position: { epoch: string; sequence: number }
  revision?: number
  serverTime: string
  automatic: boolean
  maintenance: boolean
  capabilities?: unknown
  todayKey?: string | null
  channels: Array<{ id: string; name: string; enabled: boolean; online: boolean; readiness: string; capabilities?: unknown }>
  tasks: Array<{ id: string; name: string; enabled: boolean }>
  today: Array<{
    id: string
    time?: string | null
    tasks: string[]
    channels: string[]
    queues?: Array<{ channel: string; tasks: string[] }> | null
  }>
  active?: WebRun | null
  latest?: WebRun | null
}
