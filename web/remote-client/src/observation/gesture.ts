export type GestureAction = 'tap' | 'begin' | 'update' | 'end'
export type Rotation = 0 | 90 | 180 | 270

export interface GesturePoint { x: number; y: number }

export interface GestureViewport {
  elementWidth: number
  elementHeight: number
  sourceWidth: number
  sourceHeight: number
  rotation?: Rotation
  zoom?: number
}

export interface NormalizedPoint { u: number; v: number }

function finitePositive(value: number) { return Number.isFinite(value) && value > 0 }

// Maps a point in the rendered video box to source coordinates. The contain layout is
// calculated here so clicks in the letterbox are rejected before any action is prepared.
// Rotation is clockwise and zoom is centered on the source. This function has no DOM or
// input side effects and is safe to use with an independent test surface.
export function mapPointerToNormalized(point: GesturePoint, viewport: GestureViewport): NormalizedPoint | undefined {
  const { elementWidth, elementHeight, sourceWidth, sourceHeight } = viewport
  if (![point.x, point.y, elementWidth, elementHeight, sourceWidth, sourceHeight].every(Number.isFinite)
    || !finitePositive(elementWidth) || !finitePositive(elementHeight)
    || !finitePositive(sourceWidth) || !finitePositive(sourceHeight)
    || point.x < 0 || point.y < 0 || point.x > elementWidth || point.y > elementHeight) return
  const rotation = viewport.rotation ?? 0
  if (rotation !== 0 && rotation !== 90 && rotation !== 180 && rotation !== 270) return
  const requestedZoom = viewport.zoom ?? 1
  if (!Number.isFinite(requestedZoom) || requestedZoom <= 0) return
  const zoom = Math.min(8, Math.max(.25, requestedZoom))
  const displayWidth = rotation % 180 === 0 ? sourceWidth : sourceHeight
  const displayHeight = rotation % 180 === 0 ? sourceHeight : sourceWidth
  const scale = Math.min(elementWidth / displayWidth, elementHeight / displayHeight) * zoom
  const contentWidth = displayWidth * scale
  const contentHeight = displayHeight * scale
  const left = (elementWidth - contentWidth) / 2
  const top = (elementHeight - contentHeight) / 2
  const x = (point.x - left) / contentWidth
  const y = (point.y - top) / contentHeight
  if (x < 0 || x > 1 || y < 0 || y > 1) return
  switch (rotation) {
    case 90: return { u: y, v: 1 - x }
    case 180: return { u: 1 - x, v: 1 - y }
    case 270: return { u: 1 - y, v: x }
    default: return { u: x, v: y }
  }
}

export interface PresentedFrame {
  rtpTimestamp: number
  // Page monotonic time when requestVideoFrameCallback observed the frame. This is
  // freshness evidence only and is never treated as a Host capture timestamp.
  observedAt?: number
}

export interface GestureRequest {
  id: number
  target: string
  action: GestureAction
  requestedAt: number
}

export interface GestureIntent extends NormalizedPoint {
  requestId: number
  target: string
  action: GestureAction
  rtpTimestamp: number
}

export type GestureState = 'idle' | 'pending' | 'approved' | 'ready'

export interface GestureAdapterOptions {
  enabled?: boolean
  now?: () => number
  frameMaxAgeMs?: number
  pendingTimeoutMs?: number
}

let nextRequestId = 0

// Independent W5 page adapter. It models consent and frame evidence only. It never emits
// pointer, keyboard, WebSocket or host input events, and defaults to disabled.
export class GestureAdapter {
  private readonly enabled: boolean
  private readonly now: () => number
  private readonly frameMaxAgeMs: number
  private readonly pendingTimeoutMs: number
  private requestState: GestureRequest | undefined
  private frame: PresentedFrame | undefined
  private stateValue: GestureState = 'idle'
  private lastClock = -Infinity

  constructor(options: GestureAdapterOptions = {}) {
    this.enabled = options.enabled === true
    this.now = options.now ?? (() => Date.now())
    this.frameMaxAgeMs = options.frameMaxAgeMs ?? 350
    this.pendingTimeoutMs = options.pendingTimeoutMs ?? 1000
  }

  get state() { return this.stateValue }
  get pending() { return this.requestState }

  request(target: string, action: GestureAction): GestureRequest | undefined {
    if (!this.enabled || !target || this.stateValue !== 'idle') return
    const request: GestureRequest = { id: ++nextRequestId, target, action, requestedAt: this.clock() }
    this.requestState = request
    this.frame = undefined
    this.stateValue = 'pending'
    return request
  }

  approve(requestId: number) {
    if (this.stateValue !== 'pending' || this.requestState?.id !== requestId) return false
    if (this.expired()) { this.clear(); return false }
    this.stateValue = 'approved'
    return true
  }

  // Frames arriving before approval are deliberately discarded. Only the original RTP
  // timestamp from this connection's real displayed frame is retained.
  present(frame: PresentedFrame) {
    if ((this.stateValue !== 'approved' && this.stateValue !== 'ready') || !this.requestState
      || !Number.isInteger(frame.rtpTimestamp) || frame.rtpTimestamp < 0 || frame.rtpTimestamp > 0xffffffff) return false
    const now = this.clock()
    const observedAt = frame.observedAt ?? now
    if (!Number.isFinite(observedAt) || observedAt > now || now - observedAt >= this.frameMaxAgeMs
      || (this.frame && (frame.rtpTimestamp === this.frame.rtpTimestamp || observedAt <= (this.frame.observedAt ?? -Infinity)))) return false
    this.frame = { ...frame, observedAt }
    this.stateValue = 'ready'
    return true
  }

  consume(point: GesturePoint, viewport: GestureViewport): GestureIntent | undefined {
    if (this.stateValue !== 'ready' || !this.requestState || !this.frame || this.expired()) {
      this.clear()
      return
    }
    const mapped = mapPointerToNormalized(point, viewport)
    if (!mapped) return
    const result: GestureIntent = { ...mapped, requestId: this.requestState.id, target: this.requestState.target,
      action: this.requestState.action, rtpTimestamp: this.frame.rtpTimestamp }
    // Consent is single-use. A later action needs a new request and a new frame.
    this.clear()
    return result
  }

  tick(at = this.now()) {
    if (!this.requestState) return false
    const now = this.clock(at)
    if (now - this.requestState.requestedAt >= this.pendingTimeoutMs || this.frame && now - (this.frame.observedAt ?? -Infinity) >= this.frameMaxAgeMs) {
      this.clear()
      return true
    }
    return false
  }

  setTarget(target: string) {
    if (this.requestState?.target !== target) this.clear()
  }

  disconnect() { this.clear() }
  blur() { this.clear() }
  revoke() { this.clear() }

  private expired() {
    const now = this.clock()
    return !this.requestState || now - this.requestState.requestedAt >= this.pendingTimeoutMs
      || !!this.frame && now - (this.frame.observedAt ?? -Infinity) >= this.frameMaxAgeMs
  }

  private clock(value = this.now()) {
    if (Number.isFinite(value)) this.lastClock = Math.max(this.lastClock, value)
    return this.lastClock
  }

  private clear() {
    this.requestState = undefined
    this.frame = undefined
    this.stateValue = 'idle'
  }
}
