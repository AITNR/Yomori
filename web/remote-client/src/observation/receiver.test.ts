// @vitest-environment jsdom
import { createApp, nextTick, ref, h, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ObservationVideo from './ObservationVideo.vue'
import RemoteApp from '../App.vue'
import overview from '../../../../winui3/tests/fixtures/remote-web-overview.json'
import { localDescription, privateIPv4, validateDescription } from './sdp'

const host = '192.168.20.4', client = '192.168.20.8'
const candidate = (ip: string) => 'a=candidate:42 1 udp 2122260223 ' + ip + ' 45678 typ host generation 0'
const sdp = (ip: string, direction: string) => [
  'v=0', 'o=- 1 1 IN IP4 127.0.0.1', 's=-', 't=0 0', 'a=group:BUNDLE 0',
  'm=video 45678 UDP/TLS/RTP/SAVPF 96', 'c=IN IP4 ' + ip, 'a=mid:0', 'a=' + direction,
  'a=rtcp-mux', 'a=rtpmap:96 H264/90000', 'a=fmtp:96 packetization-mode=1',
  'a=ice-ufrag:mock', 'a=ice-pwd:' + 'x'.repeat(24), 'a=setup:active',
  'a=fingerprint:sha-256 ' + Array(32).fill('00').join(':'), candidate(ip), '',
].join('\r\n')
const offerSdp = sdp(host, 'sendonly'), answerSdp = sdp(client, 'recvonly')
const offer = { type: 'offer', offerSdp, peerAddress: client }
const plain = answerSdp.replace(candidate(client) + '\r\n', '').replace('video 45678', 'video 9').replace(client, '0.0.0.0')
const masked = plain + candidate('first.local') + '\r\n' + candidate('second.local').replace('45678', '45679') + '\r\n'

class Socket {
  static OPEN = 1
  readyState = 1
  bufferedAmount = 0
  sent: object[] = []
  onopen?: () => void
  onmessage?: (e: { data: unknown }) => void
  onclose?: () => void
  close = vi.fn(() => { this.readyState = 3 })
  constructor(readonly url: string, ...rest: unknown[]) {
    expect(rest).toEqual([])
    sockets.push(this)
  }
  send(text: string) { this.sent.push(JSON.parse(text)) }
  receive(value: unknown) { this.onmessage?.({ data: JSON.stringify(value) }) }
}

const route = (address: string) => ({ protocol: 'udp', type: 'host', component: 'rtp', address, port: 45678 })
class Peer {
  track = Object.assign(new EventTarget(), { kind: 'video', readyState: 'live', stop: vi.fn() })
  pair = { local: route(client), remote: route(host) }
  ice = Object.assign(new EventTarget(), { state: 'completed', getSelectedCandidatePair: (): typeof this.pair | null => this.pair })
  dtls = Object.assign(new EventTarget(), { iceTransport: this.ice, state: 'connected',
    getRemoteCertificates: vi.fn(() => [new ArrayBuffer(3)]) })
  transceiver = { direction: 'sendrecv', receiver: { transport: this.dtls, track: this.track }, sender: { track: null },
    currentDirection: 'recvonly', setCodecPreferences: vi.fn() }
  getTransceivers = () => [this.transceiver]
  iceGatheringState = 'complete'
  connectionState = 'connected'
  iceConnectionState = 'connected'
  ontrack?: (e: { track: EventTarget; transceiver: object }) => void
  ondatachannel?: (e: { channel: { close: () => void } }) => void
  onconnectionstatechange?: () => void
  oniceconnectionstatechange?: () => void
  localDescription = { sdp: generatedAnswer }
  constructor(readonly config: RTCConfiguration) { peers.push(this) }
  setRemoteDescription = vi.fn(async () => {
    this.ontrack?.({ track: this.track, transceiver: this.transceiver })
    await pending
  })
  createAnswer = vi.fn(async () => ({ sdp: originalAnswer ?? this.localDescription.sdp }))
  setLocalDescription = vi.fn(async () => {})
  close = vi.fn()
}

let sockets: Socket[], peers: Peer[], container: HTMLElement, app: App | undefined
let revoked: AbortController, callback: VideoFrameRequestCallback, generatedAnswer: string
let originalAnswer: string | undefined
let pending: Promise<void> | undefined
const channelId = ref('main')
const inputEnabled = ref(false)
const freeze = vi.fn()
const fallback = vi.fn()
const video = () => container.querySelector('video')!
const frame = (rtpTimestamp: number | undefined, presentedFrames = 1, now = presentedFrames * 20) =>
  callback(now, { rtpTimestamp, presentedFrames, width: 320, height: 180 } as VideoFrameCallbackMetadata)
const frames = () => sockets[0].sent.filter(m => 'type' in m && m.type === 'frame')
const settle = async () => { await vi.advanceTimersByTimeAsync(0); await nextTick() }
function mount() {
  app = createApp({ render: () => h(ObservationVideo, { channelId: channelId.value, revoked: revoked.signal,
    inputEnabled: inputEnabled.value, onFreezeInput: freeze, onFallback: fallback }) })
  app.mount(container)
  sockets[0]?.onopen?.()
  return sockets[0]
}
async function ready() {
  const socket = mount()
  socket.receive(offer)
  await settle()
  socket.receive({ type: 'ready' })
  await settle()
  return socket
}

beforeEach(() => {
  vi.useFakeTimers()
  sockets = []; peers = []; generatedAnswer = answerSdp; originalAnswer = undefined; pending = undefined
  channelId.value = 'main'
  inputEnabled.value = false
  freeze.mockClear()
  revoked = new AbortController()
  fallback.mockClear()
  container = document.createElement('div')
  document.body.append(container)
  vi.stubGlobal('location', new URL('https://' + host + ':14433/'))
  vi.stubGlobal('WebSocket', Socket)
  vi.stubGlobal('RTCPeerConnection', Peer)
  vi.stubGlobal('RTCRtpReceiver', { getCapabilities: () => ({ codecs: [
    { mimeType: 'video/VP8', clockRate: 90000 }, { mimeType: 'video/H264', clockRate: 90000, sdpFmtpLine: 'packetization-mode=1' },
  ] }) })
  vi.stubGlobal('MediaStream', class { constructor(readonly tracks: unknown[]) {} })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined)
  vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => {})
  vi.spyOn(HTMLMediaElement.prototype, 'load').mockImplementation(() => {})
  HTMLVideoElement.prototype.requestVideoFrameCallback = cb => { callback = cb; return 42 }
  HTMLVideoElement.prototype.cancelVideoFrameCallback = vi.fn()
})
afterEach(() => {
  app?.unmount(); app = undefined
  container.remove()
  vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals()
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'requestVideoFrameCallback')
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'cancelVideoFrameCallback')
})

describe('W5 input via the observation UI', () => {
  const operation = '18009117-a501-417e-86a2-4a60469dca7b'
  const approval = { type: 'inputApproved', operation }
  const stopped = { type: 'inputStopped', released: true }
  const result = (sequence = 1, ok = true) => ({ type: 'inputResult', operation, sequence, ok })
  const requestButton = () => container.querySelector<HTMLButtonElement>('[data-testid="input-request"]')
  const stopButton = () => container.querySelector<HTMLButtonElement>('[data-testid="input-stop"]')
  const actions = () => sockets[0].sent.filter(m => 'type' in m && m.type === 'inputAction')
  const pointer = (event = 'pointerdown', x = 210, y = 220, id = 1, target: Element = video()) =>
    target.dispatchEvent(new PointerEvent(event, { pointerId: id, isPrimary: true, button: 0, buttons: 1, clientX: x, clientY: y }))
  async function present(stamp: number, n: number, elapsed = 60) {
    await vi.advanceTimersByTimeAsync(elapsed)
    frame(stamp, n, performance.now())
    await nextTick()
  }
  async function live() {
    inputEnabled.value = true
    vi.spyOn(document, 'hasFocus').mockReturnValue(true)
    const socket = await ready()
    Object.defineProperties(video(), { videoWidth: { value: 320 }, videoHeight: { value: 180 } })
    vi.spyOn(video(), 'getBoundingClientRect').mockReturnValue(new DOMRect(10, 20, 400, 400))
    video().setPointerCapture = vi.fn()
    video().hasPointerCapture = vi.fn(() => true)
    video().releasePointerCapture = vi.fn()
    await present(0xffffffff, 1)
    return socket
  }
  async function approve(drag = false) {
    const socket = await live()
    if (drag) container.querySelector<HTMLInputElement>('input[type=checkbox]')!.click()
    requestButton()!.click()
    socket.receive(approval)
    await present(0, 2)
    return socket
  }
  it('stays read-only without explicit input and rejects unsolicited approval', async () => {
    const socket = await ready()
    await present(123, 1)
    expect(requestButton()).toBeNull()
    pointer()
    socket.receive(approval)
    expect(fallback).toHaveBeenCalledWith('invalid')
    expect(actions()).toEqual([])
  })
  it('closes a revoked observation and never opens it again on a new grant without a click', async () => {
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value() {} })
    const capabilities = { observation: { enabled: true } }
    const upgraded = { ...capabilities, input: { enabled: true } }
    const data = { ...overview, capabilities, channels: overview.channels.map(c => ({ ...c, capabilities })) }
    vi.stubGlobal('fetch', async (path: string) => {
      if (path === '/api/v1/status') return Response.json({ ready: true, paired: true, pending: false, capabilities: upgraded })
      if (path === '/api/v1/overview') return Response.json(data)
      if (path.endsWith('events?offset=0')) return Response.json({ events: [], more: false })
      throw Error('Unexpected test route')
    })
    app = createApp(RemoteApp)
    app.mount(container); await settle()
    container.querySelector<HTMLButtonElement>('.channel-card')!.click(); await settle()
    const open = () => container.querySelector<HTMLButtonElement>('[data-testid="observe-open"]')
    open()!.click(); await settle()
    expect(sockets).toHaveLength(2)
    const readOnly = sockets[1]
    readOnly.onopen?.(); readOnly.receive(offer); await settle(); readOnly.receive({ type: 'ready' }); await settle()
    await present(4, 1)
    sockets[0].receive({ kind: 'snapshot', data: { ...data, capabilities: upgraded,
      channels: data.channels.map(c => ({ ...c, capabilities: upgraded })) } }); await settle()
    expect(container.textContent).toContain('当前画面仍为只读')
    expect(requestButton()).toBeNull()
    expect(readOnly.close).not.toHaveBeenCalled()
    expect(readOnly.sent.some(value => 'type' in value && value.type === 'inputRequest')).toBe(false)
    expect(sockets).toHaveLength(2)
    sockets[0].receive({ kind: 'snapshot', data: overview }); await settle()
    expect(sockets[1].close).toHaveBeenCalledOnce()
    expect(open()).toBeNull()
    sockets[0].receive({ kind: 'snapshot', data }); await settle()
    expect(open()).toBeTruthy()
    expect(sockets).toHaveLength(2)
  })
  it('keeps a failed release frozen across drawer changes and revalidation of the same device', async () => {
    vi.spyOn(document, 'hasFocus').mockReturnValue(true)
    Object.defineProperty(HTMLDialogElement.prototype, 'showModal', { configurable: true, value() {} })
    const capabilities = { observation: { enabled: true }, input: { enabled: true } }
    const snapshot = { ...overview, capabilities, channels: overview.channels.map(c => ({ ...c, capabilities })) }
    vi.stubGlobal('fetch', async (path: string) => {
      if (path === '/api/v1/status') return Response.json({ ready: true, paired: true, pending: false, capabilities })
      if (path === '/api/v1/overview') return Response.json(snapshot)
      if (path.endsWith('events?offset=0')) return Response.json({ events: [], more: false })
      throw Error('Unexpected test route')
    })
    app = createApp(RemoteApp)
    app.mount(container); await settle()
    async function openVideo() {
      container.querySelector<HTMLButtonElement>('.channel-card')!.click(); await settle()
      container.querySelector<HTMLButtonElement>('[data-testid="observe-open"]')!.click(); await settle()
      const socket = sockets.at(-1)!
      socket.onopen?.(); socket.receive(offer); await settle(); socket.receive({ type: 'ready' }); await settle()
      await present(4, 1)
      return socket
    }
    const socket = await openVideo()
    requestButton()!.click()
    await settle()
    stopButton()!.click(); await settle()
    expect(socket.sent.at(-1)).toEqual({ type: 'inputStop' })
    sockets[0].receive({ kind: 'snapshot', data: snapshot }); await settle()
    expect(container.textContent).toContain('等待主控确认输入已停止')
    socket.receive(stopped); await present(5, 2)
    expect(socket.close).not.toHaveBeenCalled()
    expect(container.textContent).not.toContain('已冻结后续输入')
    expect(requestButton()?.disabled).toBe(false)
    requestButton()!.click()
    socket.receive({ ...stopped, released: false }); await settle()
    expect(container.textContent).toContain('已冻结后续输入')
    sockets[0].receive({ kind: 'snapshot', data: snapshot, resync: true }); await settle()
    const again = await openVideo()
    expect(again).not.toBe(socket)
    expect(container.textContent).toContain('已冻结后续输入')
    expect(requestButton()).toBeNull()
    expect(again.sent.at(-1)).toEqual({ type: 'frame', rtpTimestamp: 4 })
  })
  it('rejects a delayed pre-approval presentation, an old pointer event and a repeated operation', async () => {
    const socket = await live()
    requestButton()!.click()
    await vi.advanceTimersByTimeAsync(25)
    socket.receive(approval)
    await vi.advanceTimersByTimeAsync(50)
    callback(performance.now(), { rtpTimestamp: 25, presentedFrames: 2, presentationTime: 61,
      width: 320, height: 180 } as VideoFrameCallbackMetadata)
    pointer(); expect(actions()).toEqual([])
    await present(26, 3)
    const stale = new PointerEvent('pointerdown', { button: 0, buttons: 1, isPrimary: true, clientX: 210, clientY: 220 })
    Object.defineProperty(stale, 'timeStamp', { value: 61 })
    video().dispatchEvent(stale); expect(actions()).toEqual([])
    pointer(); socket.receive(result()); socket.receive(stopped)
    await present(27, 4); requestButton()!.click(); socket.receive(approval)
    expect(fallback).toHaveBeenCalledWith('invalid')
    expect(actions()).toHaveLength(1)
  })
  it('keeps feedback and heartbeat alive while prompting, then consumes a different post-approval frame and a new gesture', async () => {
    const socket = await live()
    requestButton()!.click(); requestButton()!.click(); pointer()
    await nextTick()
    expect(socket.sent.at(-1)).toEqual({ type: 'inputRequest', rtpTimestamp: 0xffffffff, mode: 'left', key: 0, shift: false })
    expect(container.textContent).toContain('等待主控电脑确认')
    for (let i = 2; i <= 27; i++) await present(i, i, 200)
    expect(frames()).toHaveLength(27)
    expect(socket.sent).toContainEqual({ type: 'heartbeat' })
    expect(actions()).toEqual([])
    socket.receive(approval)
    await nextTick(); pointer()
    await present(0xffffffff, 28); pointer() // already consumed
    socket.bufferedAmount = 5
    await present(42, 29); pointer()
    socket.bufferedAmount = 0
    await present(0, 30)
    pointer('pointerup'); pointer('pointerdown', 210, 30) // black bar
    expect(actions()).toEqual([])
    pointer(); pointer()
    expect(actions()).toEqual([{ type: 'inputAction', operation, sequence: 1, rtpTimestamp: 0, action: 'tap', x: .5, y: .5 }])
    socket.receive(result()); await present(21, 31)
    expect(requestButton()).toBeNull()
    socket.receive(stopped); await nextTick()
    expect(requestButton()?.disabled).toBe(true)
    await present(22, 32)
    expect(requestButton()?.disabled).toBe(false)
    expect(freeze).not.toHaveBeenCalled()
  })
  it('serializes a drag, skips extra moves and never replays an update on receipt', async () => {
    const socket = await approve(true)
    pointer(); pointer('pointermove', 111)
    await present(2, 3); pointer('pointermove', 222)
    socket.receive(result()); await nextTick()
    expect(actions()).toHaveLength(1)
    pointer('pointermove', 310, 220, 2); pointer('pointermove', 310)
    socket.receive(result(2)); pointer('pointermove', 221)
    await present(3, 4); pointer('pointerup', 110)
    expect(actions()).toEqual(['begin', 'update', 'end'].map((action, index) => ({ type: 'inputAction', operation,
      sequence: index + 1, action, rtpTimestamp: [0, 2, 3][index], x: [.5, .75, .25][index], y: .5 })))
    socket.receive(result(3)); socket.receive(stopped)
    await nextTick()
    expect(requestButton()).toBeTruthy()
  })
  it.each(['pointerup', 'pointercancel', 'lostpointercapture'])('stops a drag on %s without a new frame, never queues its end', async event => {
    const socket = await approve(true)
    pointer(); socket.receive(result()); pointer(event)
    expect(socket.sent.at(-1)).toEqual({ type: 'inputStop' })
    await present(5, 3); pointer('pointerup')
    expect(actions()).toHaveLength(1)
    socket.receive(stopped)
    expect(freeze).not.toHaveBeenCalled()
  })
  it('renews a stationary captured press beyond 400 ms only on unused frames and stops on pointerup', async () => {
    const socket = await approve(true)
    pointer(); socket.receive(result())
    await vi.advanceTimersByTimeAsync(110)
    expect(actions()).toHaveLength(1)
    for (let i = 2; i <= 6; i++) {
      await present(i + 10, i + 1, 50)
      await vi.advanceTimersByTimeAsync(50)
      expect(actions().at(-1)).toEqual({ type: 'inputAction', operation, sequence: i,
        rtpTimestamp: i + 10, action: 'update', x: .5, y: .5 })
      socket.receive(result(i))
    }
    await present(17, 8); pointer('pointerup')
    expect(actions().at(-1)).toMatchObject({ action: 'end', sequence: 7, rtpTimestamp: 17 })
    socket.receive(result(7)); socket.receive(stopped)
    await present(18, 9, 250)
    expect(actions()).toHaveLength(7)
    expect(video().releasePointerCapture).toHaveBeenCalledWith(1)
  })
  it.each(['capture', 'buttons', 'focus', 'blur', 'cancel', 'lost'])('does not renew after losing %s on the original pointer', async reason => {
    const socket = await approve(true)
    pointer(); socket.receive(result()); await present(10, 3)
    if (reason === 'capture') video().hasPointerCapture = () => false
    else if (reason === 'buttons') video().dispatchEvent(new PointerEvent('pointermove', { isPrimary: true, pointerId: 1, buttons: 0, clientX: 210, clientY: 220 }))
    else if (reason === 'focus') vi.spyOn(document, 'hasFocus').mockReturnValue(false)
    else if (reason === 'blur') window.dispatchEvent(new Event('blur'))
    else pointer(reason === 'lost' ? 'lostpointercapture' : 'pointercancel')
    await vi.advanceTimersByTimeAsync(100)
    expect(socket.sent.at(-1)).toEqual({ type: 'inputStop' })
    await present(11, 4, 250)
    expect(actions()).toHaveLength(1)
    socket.receive(stopped)
  })
  it.each(['key', 'relative'])('only sends explicit %s button gestures, never global keys', async mode => {
    const socket = await live()
    const select = container.querySelector('select')!
    select.value = mode; select.dispatchEvent(new Event('change')); await nextTick()
    requestButton()!.click()
    expect(socket.sent.at(-1)).toEqual({ type: 'inputRequest', mode, rtpTimestamp: 0xffffffff, key: mode === 'key' ? 32 : 0, shift: false })
    socket.receive(approval); await present(4, 2)
    window.dispatchEvent(new KeyboardEvent('keydown', { key: ' ' })); pointer()
    expect(actions()).toEqual([])
    pointer('pointerdown', 0, 0, 1, container.querySelector(mode === 'key' ? '.controls .primary-button' : '.directions button')!)
    expect(actions()).toEqual([{ type: 'inputAction', operation, sequence: 1, rtpTimestamp: 4,
      action: mode === 'key' ? 'tap' : 'relative', x: mode === 'key' ? 0 : -10, y: 0 }])
    socket.receive(result()); socket.receive(stopped)
  })
  it.each(['denied', 'cancel', 'blur', 'stale'])('blocks late gestures after %s until a confirmed stop', async reason => {
    const socket = await live()
    requestButton()!.click(); await nextTick()
    if (reason === 'denied') socket.receive({ type: 'inputDenied' })
    else {
      if (reason === 'blur') window.dispatchEvent(new Event('blur'))
      else if (reason === 'stale') await vi.advanceTimersByTimeAsync(350)
      else stopButton()!.click()
      expect(socket.sent.at(-1)).toEqual({ type: 'inputStop' })
      socket.receive(approval)
    }
    await present(2, 2); pointer()
    expect(actions()).toEqual([])
    expect(requestButton()).toBeNull()
    socket.receive(stopped); await present(3, 3)
    expect(requestButton()?.disabled).toBe(false)
    expect(freeze).not.toHaveBeenCalled()
  })
  it.each(['unknown', 'timeout', 'disconnect', 'revoke', 'target', 'capability', 'wrong receipt', 'lost receipt'])('freezes input on %s with no retry or replay', async reason => {
    const socket = await approve()
    pointer(); await nextTick()
    if (reason === 'unknown') socket.receive({ ...stopped, released: false })
    else if (reason === 'timeout') { socket.receive(result()); await vi.advanceTimersByTimeAsync(2000) }
    else if (reason === 'disconnect') { socket.readyState = 3; socket.onclose?.() }
    else if (reason === 'revoke') revoked.abort()
    else if (reason === 'target') channelId.value = 'other'
    else if (reason === 'capability') inputEnabled.value = false
    else if (reason === 'wrong receipt') socket.receive(result(2))
    else { window.dispatchEvent(new Event('blur')); await vi.advanceTimersByTimeAsync(2000) }
    await nextTick()
    expect(freeze).toHaveBeenCalledOnce()
    expect(requestButton()).toBeNull()
    socket.receive(stopped); socket.receive(approval); await present(5, 3); pointer()
    expect(requestButton()).toBeNull()
    expect(actions()).toHaveLength(1)
    expect(sockets).toHaveLength(1)
  })
  it.each([{ ...approval, operation: '' }, { ...approval, operation: '00000000-0000-0000-0000-000000000000' },
    { ...approval, window: 'unexpected' }, { type: 'inputResult', ok: true }, { ...stopped, released: 1 }])('fails closed on malformed reply %#', async body => {
    const socket = await live()
    requestButton()!.click(); socket.receive(body)
    await present(4, 2); pointer()
    expect(actions()).toEqual([])
    expect(fallback).toHaveBeenCalledWith('invalid')
    expect(freeze).toHaveBeenCalledOnce()
  })
})

describe('W4 SDP boundary', () => {
  it.each(['127.0.0.1', '224.1.1.1', '172.32.0.1', '100.64.0.1', '192.168.00.2', '10.1.1.256', 'a.local', '::1'])('rejects %s', ip => {
    expect(privateIPv4(ip)).toBe(false)
  })
  it.each(['m=audio 1 UDP/TLS/RTP/SAVPF 0', 'm=application 9 UDP/DTLS/SCTP webrtc-datachannel',
    'a=recvonly', 'a=rtpmap:97 VP8/90000', 'a=sctp-port:5000', candidate(host), candidate(client), 'a=remote-candidates:1 10.1.1.1 9'])('rejects additional %s', line => {
    expect(() => validateDescription(offerSdp + line + '\r\n', host)).toThrow()
  })
  it.each([['sendonly', 'sendrecv'], ['H264', 'VP9'], ['typ host', 'typ relay'], ['typ host', 'typ srflx'],
    ['typ host', 'typ host raddr 10.0.0.1 rport 123'], [' udp ', ' tcp '], [host, '0.0.1.2'], ['a=ice-pwd:', 'a=unused:'],
    [candidate(host), candidate('other.local')], [candidate(host), candidate(client)], [candidate(host), '']])('rejects changed %s (%s)', (from, to) => {
    expect(() => validateDescription(offerSdp.replace(from, to), host)).toThrow()
  })
  it('projects only one local host address and refuses mismatched payload types and mid', () => {
    const extra = sdp('10.2.3.4', 'recvonly') + candidate(client) + '\r\n'
    expect(localDescription(extra, client)).toBe(answerSdp)
    const remote = validateDescription(offerSdp, host)
    expect(() => validateDescription(answerSdp.replace('mid:0', 'mid:1'), client, remote)).toThrow()
    expect(() => validateDescription(answerSdp.replaceAll('96', '98'), client, remote)).toThrow()
  })
})

describe('W4 masked local candidates', () => {
  const digest = vi.fn(async () => new ArrayBuffer(32))
  const answer = { type: 'answer', answerSdp: plain }
  const verify = { type: 'verify' }, confirm = { type: 'confirm', port: 45678 }
  beforeEach(() => {
    digest.mockClear()
    vi.stubGlobal('crypto', { subtle: { digest } })
    originalAnswer = plain
    generatedAnswer = masked
  })
  async function negotiate(address = client) {
    const socket = mount()
    socket.receive(offer)
    peers[0].pair.local.address = address
    await settle()
    return socket
  }
  async function confirmed() {
    const socket = await negotiate()
    expect(socket.sent.at(-1)).toEqual(answer)
    socket.receive(verify)
    await settle()
    expect(socket.sent.at(-1)).toEqual(confirm)
    return socket
  }
  function expectClosed(socket: Socket) {
    expect(socket.close).toHaveBeenCalledOnce()
    expect(peers[0].close).toHaveBeenCalledOnce()
    expect(video().hidden).toBe(true)
    expect(video().srcObject).toBeNull()
    expect(frames()).toEqual([])
  }
  it.each(['first.local', '', client])('keeps the local name private and reports only the verified port (%s)', async address => {
    const socket = await negotiate(address)
    expect(socket.sent).toEqual([{ type: 'request', channelId: 'main' }, answer])
    expect(video().srcObject).toBeFalsy()
    expect(digest).not.toHaveBeenCalled()
    socket.receive(verify)
    await settle()
    expect(digest).toHaveBeenCalledWith('SHA-256', expect.any(ArrayBuffer))
    expect(socket.sent[2]).toEqual(confirm)
    expect(video().play).not.toHaveBeenCalled()
    expect(frames()).toEqual([])
    socket.receive({ type: 'ready' })
    await settle()
    expect(video().srcObject).toBeTruthy()
    frame(10)
    expect(frames()).toEqual([{ type: 'frame', rtpTimestamp: 10 }])
  })
  it.each([
    ['no candidates', plain], ['mixed', masked + candidate('10.1.2.3') + '\r\n'],
    ['TCP', masked.replace(' udp ', ' tcp ')], ['reflexive', masked.replace('typ host', 'typ prflx')],
    ['other component', masked.replace(' 1 udp', ' 2 udp')], ['duplicate port', masked.replace('45679', '45678')],
    ['unknown local port', masked.replace('45678', '12345')], ['DNS', masked.replace('second.local', 'test.example')],
    ['zero port', masked.replace('45679', '0')], ['oversized port', masked.replace('45679', '65536')],
    ['other generation', masked.replace('ufrag:mock', 'ufrag:other')], ['different password', masked.replace('pwd:x', 'pwd:y')],
    ['candidate from another generation', masked.replace('generation 0', 'generation 0 ufrag other')],
    ['duplicate extension', masked.replace('generation 0', 'generation 0 generation 1')],
    ['different fingerprint', masked.replace('sha-256 00', 'sha-256 ff')],
  ])('sends no answer for %s', async (_, sdp) => {
    generatedAnswer = sdp
    const socket = await negotiate()
    expectClosed(socket)
    expect(socket.sent).toEqual([{ type: 'request', channelId: 'main' }, { type: 'stop' }])
  })
  it.each([masked, plain.replace('0.0.0.0', client), plain.replace('recvonly', 'sendrecv'),
    plain + 'a=remote-candidates:1 10.0.0.5 3432\r\n', plain + 'a=msid:test.local\r\n'])('rejects unsafe wire answer %#', async sdp => {
    originalAnswer = sdp
    const socket = await negotiate()
    expectClosed(socket)
    expect(socket.sent[1]).toEqual({ type: 'stop' })
  })
  it.each(['early ready', 'verify extra', 'repeat verify', 'ready while verifying', 'verify after confirm', 'timeout'])('closes on %s', async reason => {
    const socket = await negotiate()
    if (reason === 'timeout') await vi.advanceTimersByTimeAsync(10000)
    else if (reason === 'early ready') socket.receive({ type: 'ready' })
    else if (reason === 'verify extra') socket.receive({ ...verify, port: 45678 })
    else {
      socket.receive(verify)
      if (reason === 'verify after confirm') await settle()
      socket.receive(reason === 'ready while verifying' ? { type: 'ready' } : verify)
    }
    await settle()
    expectClosed(socket)
    expect(socket.sent.filter(m => 'type' in m && m.type === 'confirm')).toHaveLength(reason === 'verify after confirm' ? 1 : 0)
  })
  it('does not accept verify for an explicit IPv4 answer', async () => {
    generatedAnswer = answerSdp
    const socket = await negotiate()
    expect(socket.sent.at(-1)).toEqual({ type: 'answer', answerSdp })
    socket.receive(verify)
    expectClosed(socket)
  })
  it('waits for the selected pair to connect and confirms its unique port once', async () => {
    const socket = mount()
    socket.receive(offer)
    const pc = peers[0]
    pc.connectionState = 'connecting'
    pc.ice.getSelectedCandidatePair = () => null
    await settle()
    expect(socket.sent.at(-1)).toEqual(answer)
    socket.receive(verify)
    await vi.advanceTimersByTimeAsync(60)
    expect(socket.sent.at(-1)).toEqual(answer)
    pc.pair.local = { ...pc.pair.local, address: 'second.local', port: 45679 }
    pc.ice.getSelectedCandidatePair = () => pc.pair
    pc.ice.dispatchEvent(new Event('selectedcandidatepairchange'))
    pc.connectionState = 'connected'
    pc.onconnectionstatechange?.()
    await vi.advanceTimersByTimeAsync(30)
    expect(socket.sent.slice(2)).toEqual([{ type: 'confirm', port: 45679 }])
    expect(video().play).not.toHaveBeenCalled()
    socket.receive({ type: 'ready' })
    expect(video().play).toHaveBeenCalledOnce()
  })
  it.each(['ICE', 'DTLS', 'no certificate', 'multiple certificates', 'digest mismatch', 'revoked during digest',
    'pair changed during digest', 'extra transceiver', 'remote port', 'remote IP', 'unapproved address', 'reflexive'])('never confirms %s', async reason => {
    const socket = await negotiate(), pc = peers[0]
    switch (reason) {
      case 'ICE': pc.ice.state = 'checking'; break
      case 'DTLS': pc.dtls.state = 'connecting'; break
      case 'no certificate': pc.dtls.getRemoteCertificates.mockReturnValue([]); break
      case 'multiple certificates': pc.dtls.getRemoteCertificates.mockReturnValue([new ArrayBuffer(1), new ArrayBuffer(2)]); break
      case 'digest mismatch': digest.mockResolvedValueOnce(new ArrayBuffer(30)); break
      case 'extra transceiver': pc.getTransceivers = () => [pc.transceiver, pc.transceiver]; break
      case 'remote port': pc.pair.remote.port++; break
      case 'remote IP': pc.pair.remote.address = client; break
      case 'unapproved address': pc.pair.local.address = 'other.local'; break
      case 'reflexive': pc.pair.local.type = 'prflx'; break
    }
    socket.receive(verify)
    if (reason === 'revoked during digest') revoked.abort()
    if (reason === 'pair changed during digest') pc.pair.local.port++
    await settle()
    expectClosed(socket)
    expect(socket.sent).not.toContainEqual(confirm)
  })
  it.each(['before ready', 'idle', 'frame', 'pair event', 'DTLS event', 'SDP', 'transport', 'certificate',
    'exception', 'connection event'])('clears on loss of proof at %s', async when => {
    const socket = await confirmed(), pc = peers[0]
    if (when !== 'before ready') socket.receive({ type: 'ready' })
    if (when === 'DTLS event') { pc.dtls.state = 'failed'; pc.dtls.dispatchEvent(new Event('statechange')) }
    else if (when === 'SDP') pc.localDescription.sdp = masked.replace('second.local', 'other.local')
    else if (when === 'transport') pc.transceiver.receiver.transport = Object.assign(new EventTarget(), pc.dtls)
    else if (when === 'certificate') pc.dtls.getRemoteCertificates.mockReturnValue([new Uint8Array([1, 2, 3]).buffer])
    else if (when === 'exception') pc.ice.getSelectedCandidatePair = () => { throw Error('Lost ICE transport') }
    else if (when === 'connection event') { pc.connectionState = 'connecting'; pc.onconnectionstatechange?.() }
    else pc.pair.local.port++
    if (when === 'before ready') socket.receive({ type: 'ready' })
    if (when === 'frame') frame(12)
    if (when === 'pair event') pc.ice.dispatchEvent(new Event('selectedcandidatepairchange'))
    if (['idle', 'transport', 'SDP', 'certificate', 'exception'].includes(when)) await vi.advanceTimersByTimeAsync(100)
    expectClosed(socket)
  })
})

describe('W4 observation', () => {
  it('requests only a channel and attaches a muted, receive-only H.264 stream after ready and pair verification', async () => {
    const socket = mount()
    expect(socket.url).toBe('wss://' + host + ':14433/api/v1/observation')
    expect(socket.sent).toEqual([{ type: 'request', channelId: 'main' }])
    expect(container.textContent).toContain('等待主控电脑批准')
    expect(peers).toHaveLength(0)
    socket.receive(offer)
    await settle()
    expect(peers[0].config.iceServers).toEqual([])
    expect(peers[0].transceiver.direction).toBe('recvonly')
    expect(peers[0].transceiver.setCodecPreferences).toHaveBeenCalledWith([expect.objectContaining({ mimeType: 'video/H264' })])
    expect(socket.sent[1]).toEqual({ type: 'answer', answerSdp })
    expect(video().srcObject).toBeFalsy()
    socket.receive({ type: 'ready' })
    await settle()
    expect(video().muted).toBe(true)
    expect(video().controls).toBe(false)
    expect(video().srcObject).toBeTruthy()
    expect(container.textContent).toContain('等待首帧')
    expect(frames()).toEqual([])
    frame(undefined)
    await nextTick()
    expect(container.textContent).toContain('正在只读查看')
    expect(frames()).toEqual([])
    frame(0xffffffff, 2, 40); frame(3, 3, 89); frame(0, 4, 90); frame(1, 4, 141); frame(0x100000000, 5, 151); frame(-1, 6, 171)
    expect(frames()).toEqual([{ type: 'frame', rtpTimestamp: 0xffffffff }, { type: 'frame', rtpTimestamp: 0 }])
  })
  it('throttles high refresh feedback to 20 per second and drops backpressure without replay', async () => {
    const socket = await ready()
    for (let n = 0; n < 1000; ++n) frame(n, n + 1, n)
    expect(frames()).toEqual(Array.from({ length: 20 }, (_, i) => ({ type: 'frame', rtpTimestamp: i * 50 })))
    socket.bufferedAmount = 1
    frame(1000, 1001, 1000)
    socket.bufferedAmount = 0
    await vi.advanceTimersByTimeAsync(1000)
    expect(frames()).toHaveLength(20)
    frame(1001, 1002, 1001)
    expect(frames().at(-1)).toEqual({ type: 'frame', rtpTimestamp: 1001 })
  })
  it.each(['', 'local', 'main\n', 'a/b', 'x'.repeat(65)])('never opens for channel %j', id => {
    channelId.value = id; mount(); expect(sockets).toHaveLength(0)
  })
  it.each(['http://192.168.1.2/', 'https://example.invalid/', 'https://127.0.0.1/'])('requires a private HTTPS origin %s', url => {
    vi.stubGlobal('location', new URL(url)); mount(); expect(sockets).toHaveLength(0)
  })
  it.each([{ type: 'ready' }, { ...offer, sessionId: 'extra' }, { ...offer, offerSdp: offerSdp.replace('H264', 'VP8') },
    { ...offer, peerAddress: 'other.local' }, { ...offer, offerSdp: offerSdp + 'x'.repeat(32768) }])('closes on untrusted or out-of-order messages %#', body => {
    const socket = mount(); socket.receive(body)
    expect(peers).toHaveLength(0)
    return settle().then(() => expect(socket.close).toHaveBeenCalledTimes(1))
  })
  it('never opens an unapproved stream, including after cancellation or timeout', async () => {
    const socket = mount()
    await vi.advanceTimersByTimeAsync(30000)
    socket.receive(offer)
    expect(fallback).toHaveBeenCalledWith('timeout')
    expect(socket.close).toHaveBeenCalledOnce()
    expect(peers).toHaveLength(0)
  })
  it('discards late asynchronous negotiation after revocation', async () => {
    const gate = Promise.withResolvers<void>()
    pending = gate.promise
    const socket = mount(); socket.receive(offer); revoked.abort(); gate.resolve()
    await settle()
    expect(peers[0].createAnswer).not.toHaveBeenCalled()
    expect(socket.sent).toEqual([{ type: 'request', channelId: 'main' }, { type: 'stop' }])
    expect(peers[0].track.stop).toHaveBeenCalledOnce()
    expect(peers[0].close).toHaveBeenCalledOnce()
  })
  it('refuses a masked answer without a clean pre-gathering SDP', async () => {
    generatedAnswer = answerSdp.replace(candidate(client), candidate('test.local'))
    const socket = mount(); socket.receive(offer); await settle()
    expect(container.textContent).toContain('无法核实视频连接')
    expect(socket.sent).not.toContainEqual(expect.objectContaining({ type: 'answer' }))
  })
  it('requires a working contact and stops on a silent connection even when frames continue', async () => {
    const socket = await ready()
    for (let i = 1; i <= 3; ++i) { frame(i, i); await vi.advanceTimersByTimeAsync(5000) }
    expect(socket.sent).toContainEqual({ type: 'heartbeat' })
    expect(fallback).toHaveBeenCalledWith('timeout')
  })
  it.each(['revoked', 'closed', 'offline', 'hidden', 'pagehide', 'channel', 'ice', 'track', 'relay', 'data', 'unmount', 'stop', 'timeout'])('clears synchronously on %s and ignores stale callbacks', async reason => {
    const socket = await ready(), pc = peers[0], el = video()
    frame(11)
    const stale = callback
    switch (reason) {
      case 'revoked': revoked.abort(); break
      case 'closed': socket.onclose?.(); break
      case 'offline': window.dispatchEvent(new Event('offline')); break
      case 'hidden': vi.spyOn(document, 'hidden', 'get').mockReturnValue(true); document.dispatchEvent(new Event('visibilitychange')); break
      case 'pagehide': window.dispatchEvent(new Event('pagehide')); break
      case 'channel': channelId.value = 'other'; await nextTick(); break
      case 'ice': pc.iceConnectionState = 'disconnected'; pc.oniceconnectionstatechange?.(); break
      case 'track': pc.track.dispatchEvent(new Event('ended')); break
      case 'relay': pc.pair.remote.type = 'relay'; pc.ice.dispatchEvent(new Event('selectedcandidatepairchange')); break
      case 'data': { const close = vi.fn(); pc.ondatachannel?.({ channel: { close } }); expect(close).toHaveBeenCalled(); break }
      case 'unmount': app?.unmount(); app = undefined; break
      case 'stop': container.querySelector('button')!.click(); break
      case 'timeout': await vi.advanceTimersByTimeAsync(10000); break
    }
    expect(el.hidden).toBe(true)
    expect(el.srcObject).toBeNull()
    expect(el.cancelVideoFrameCallback).toHaveBeenCalledWith(42)
    expect(pc.close).toHaveBeenCalledOnce()
    expect(pc.track.stop).toHaveBeenCalledOnce()
    expect(socket.close).toHaveBeenCalledOnce()
    stale(100, { width: 320, height: 180, rtpTimestamp: 12, presentedFrames: 2 } as VideoFrameCallbackMetadata)
    socket.receive(offer); window.dispatchEvent(new Event('pageshow'))
    await vi.advanceTimersByTimeAsync(31000)
    expect(frames()).toHaveLength(1)
    expect(sockets).toHaveLength(1)
    expect(fallback).toHaveBeenCalledOnce()
  })
})
