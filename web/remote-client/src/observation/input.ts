import type { GestureAction } from './gesture'

export type InputMode = 'left' | 'right' | 'key' | 'relative'
export type InputAction = GestureAction | 'relative'
export interface InputIntent { mode: InputMode; key: number; shift: boolean }
export type InputPhase = 'idle' | 'pending' | 'approved' | 'holding' | 'finishing' | 'stopping' | 'frozen'
export interface InputStatus { phase: InputPhase; fresh: boolean; note: string }
export const initialInput = (): InputStatus => ({ phase: 'idle', fresh: false, note: '' })

export const keys = [
  [8, '退格'], [9, 'Tab'], [13, '回车'], [32, '空格'], [37, '←'], [38, '↑'], [39, '→'], [40, '↓'],
  ...Array.from('0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ', name => [name.charCodeAt(0), name]),
]
const validOperation = (id: unknown): id is string => typeof id === 'string'
  && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id)
  && id !== '00000000-0000-0000-0000-000000000000'
const normalized = (n: number) => Number.isFinite(n) && n >= 0 && n <= 1
const delta = (n: number) => Number.isInteger(n) && Math.abs(n) <= 2048
const FRAME_AGE = 350

// One instance per authenticated W4 socket. No pending pointer/keyboard events are stored.
// The Host is authoritative for approval, frame provenance, expiry and release.
export class InputSession {
  private state = initialInput()
  private latest?: { stamp: number; at: number }
  private readonly consumed = new Set<number>()
  private readonly operations = new Set<string>()
  private operation?: string
  private approvedAt = -Infinity
  private mode?: InputMode
  private sequence = 0
  private awaiting = false
  private deadline?: number
  private receipt?: number
  private expiry?: number
  private hold?: number
  private disposed = false

  constructor(private readonly send: (body: object) => boolean,
    private readonly available: () => boolean, private readonly notify: (state: InputStatus) => void) {}

  private change(phase: InputPhase, note = '') {
    this.state = { phase, note, fresh: !!this.latest }
    this.notify(this.state)
  }

  private get active() { return this.state.phase !== 'idle' && this.state.phase !== 'frozen' }

  // Called only after the frame message was successfully written on this same socket.
  reported(stamp: number, at: number) {
    if (this.disposed || this.state.phase === 'frozen' || this.state.phase === 'stopping') return
    const age = performance.now() - at
    this.latest = undefined
    if (Number.isInteger(stamp) && stamp >= 0 && stamp <= 0xffffffff && !this.consumed.has(stamp)
      && at >= this.approvedAt && age >= 0 && age < FRAME_AGE && this.available()) {
      this.latest = { stamp, at }
      clearTimeout(this.expiry)
      this.expiry = window.setTimeout(() => {
        this.latest = undefined
        if (this.active) this.stop()
        else this.change('idle', this.state.note)
      }, FRAME_AGE - age)
    }
    if (this.state.fresh !== !!this.latest) this.change(this.state.phase, this.state.note)
  }

  private take() {
    const frame = this.latest
    if (!frame || !this.available() || this.disposed) return
    this.latest = undefined
    const age = performance.now() - frame.at
    if (age < 0 || age >= FRAME_AGE) return
    this.consumed.add(frame.stamp)
    return frame.stamp
  }

  request({ mode, key, shift }: InputIntent) {
    if (this.state.phase !== 'idle' || typeof shift !== 'boolean'
      || !['left', 'right', 'key', 'relative'].includes(mode) || (mode === 'relative' && shift)
      || (mode === 'key' ? !keys.some(([code]) => code === key) : key !== 0)) return
    const rtpTimestamp = this.take()
    if (rtpTimestamp === undefined) return
    this.mode = mode
    this.sequence = 0
    this.change('pending')
    this.deadline = window.setTimeout(() => this.stop(), 60000)
    if (!this.send({ type: 'inputRequest', rtpTimestamp, mode, key, shift })) this.freeze()
  }

  action(action: InputAction, x: number, y: number) {
    const holding = this.state.phase === 'holding'
    if (!holding && this.state.phase !== 'approved') return false
    if (this.awaiting) {
      if (action !== 'update') this.stop()
      return false
    }
    const valid = this.mode === 'relative' ? action === 'relative' && delta(x) && delta(y) && !!(x || y)
      : (holding ? action === 'update' || action === 'end' : action === 'tap' || action === 'begin')
        && (this.mode === 'key' ? x === 0 && y === 0 : normalized(x) && normalized(y))
    const rtpTimestamp = valid ? this.take() : undefined
    if (rtpTimestamp === undefined || !this.operation) {
      if (holding && (action !== 'update' || !valid)) this.stop()
      return false
    }
    const sequence = ++this.sequence
    this.awaiting = true
    const continuing = action === 'begin' || action === 'update'
    this.change(continuing ? 'holding' : 'finishing')
    if (action === 'begin') this.hold = window.setTimeout(() => this.stop(), 6000)
    this.receipt = window.setTimeout(() => this.stop(), 1000)
    if (this.send({ type: 'inputAction', operation: this.operation, sequence, rtpTimestamp, action, x, y })) return true
    this.stop()
    return false
  }

  // Input replies are strictly ordered. A cancellation racing an approval must never re-arm input.
  receive(body: Record<string, unknown>) {
    if (this.disposed || !this.active) return false
    const count = Object.keys(body).length
    const phase = this.state.phase
    if (body.type === 'inputStopped' && count === 2 && typeof body.released === 'boolean') {
      if (!body.released) this.freeze()
      else {
        this.clear()
        this.change('idle', this.state.note || '本次输入已停止。')
      }
    } else if (body.type === 'inputApproved' && count === 2 && validOperation(body.operation)
      && !this.operations.has(body.operation.toLowerCase()) && !this.operation && (phase === 'pending' || phase === 'stopping')) {
      this.operations.add(body.operation.toLowerCase())
      if (phase === 'pending') {
        this.operation = body.operation
        this.approvedAt = performance.now()
        this.latest = undefined // Require a new presentation after approval, even if the prompt was instant.
        this.change('approved')
      }
    } else if (body.type === 'inputDenied' && count === 1 && (phase === 'pending' || phase === 'stopping')) {
      if (phase === 'pending') this.waitForStop('主控未批准本次输入。')
    } else if (body.type === 'inputResult' && count === 4 && this.awaiting && this.operation === body.operation
      && body.sequence === this.sequence && typeof body.ok === 'boolean') {
      clearTimeout(this.receipt)
      this.awaiting = false
      if (phase !== 'stopping' && (!body.ok || phase === 'finishing'))
        this.waitForStop(body.ok ? '本次操作已完成。' : '本次操作未成功。')
    } else return false
    return true
  }

  private waitForStop(note = '') {
    this.latest = undefined
    clearTimeout(this.expiry)
    clearTimeout(this.deadline)
    clearTimeout(this.hold)
    clearTimeout(this.receipt)
    this.change('stopping', note)
    this.deadline = window.setTimeout(() => this.freeze(), 2000)
  }

  stop() {
    if (!this.active || this.state.phase === 'stopping') return
    this.waitForStop()
    if (!this.send({ type: 'inputStop' })) this.freeze()
  }

  private clear() {
    clearTimeout(this.deadline)
    clearTimeout(this.receipt)
    clearTimeout(this.expiry)
    clearTimeout(this.hold)
    this.awaiting = false
    this.approvedAt = -Infinity
    this.operation = this.mode = this.latest = undefined
  }

  private freeze() {
    if (this.state.phase === 'frozen') return
    this.clear()
    this.change('frozen')
  }

  disconnect() {
    if (this.disposed) return
    this.disposed = true
    this.stop()
    if (this.active) this.freeze()
    else this.clear()
  }
}
