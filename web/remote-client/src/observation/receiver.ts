import { localDescription, matchesPair, privateIPv4, validateDescription, type VideoDescription } from './sdp'
import { InputSession, type InputStatus } from './input'
import { maskedTransport } from './masked'

export type Phase = 'pending' | 'connecting' | 'waiting' | 'live'
export type Fallback = 'stopped' | 'hidden' | 'revoked' | 'disconnected' | 'timeout' | 'unsupported' | 'address' | 'invalid'

const MAX_MESSAGE = 64 * 1024
const size = (text: string) => new TextEncoder().encode(text).byteLength
const ended = (state: string) => ['disconnected', 'failed', 'closed'].includes(state)

// One mount, one request, one authenticated socket. No task/session API or automatic resume.
export function observe(video: HTMLVideoElement, channelId: string, revoked: AbortSignal,
  progress: (phase: Phase) => void, fallback: (reason: Fallback) => void,
  inputStatus?: (state: InputStatus) => void) {
  const life = new AbortController()
  const { signal } = life
  let socket: WebSocket | undefined
  let peer: RTCPeerConnection | undefined
  let track: MediaStreamTrack | undefined
  let ice: RTCIceTransport | undefined
  let local: VideoDescription | undefined, remote: VideoDescription | undefined
  let masked: ReturnType<typeof maskedTransport> | undefined
  let stage: 'opening' | 'pending' | 'negotiating' | 'answered' | 'masked' | 'verifying' | 'confirmed' | 'ready' = 'opening'
  let timer: number | undefined, heartbeat: number | undefined, contact: number | undefined
  let callback: number | undefined
  let presented = 0, lastReport = -Infinity, lastTimestamp: number | undefined
  let closing = false
  let width = 0, height = 0
  const input = inputStatus ? new InputSession(body => {
    if ('type' in body && body.type !== 'inputStop' && socket?.bufferedAmount !== 0) return false
    return send(body)
  }, () => !closing && !revoked.aborted && !document.hidden && document.hasFocus() && !video.hidden
    && stage === 'ready' && track?.readyState === 'live' && peer?.connectionState === 'connected'
    && socket?.readyState === WebSocket.OPEN && validPair(), inputStatus) : undefined

  function stop(reason: Fallback) {
    if (closing) return
    closing = true
    input?.disconnect()
    life.abort()
    clearTimeout(timer)
    clearTimeout(contact)
    clearInterval(heartbeat)
    video.hidden = true
    if (callback !== undefined) video.cancelVideoFrameCallback(callback)
    video.pause()
    video.srcObject = null
    video.removeAttribute('src')
    video.load()
    track?.stop()
    peer?.close()
    if (socket) {
      if (socket.readyState === WebSocket.OPEN) {
        try { socket.send('{"type":"stop"}') } catch { /* Closing the WSS also revokes. */ }
      }
      socket.close()
    }
    fallback(reason)
  }

  function deadline(ms: number) {
    clearTimeout(timer)
    timer = window.setTimeout(() => stop('timeout'), ms)
  }

  function send(message: object): boolean {
    if (signal.aborted) return false
    const text = JSON.stringify(message)
    if (socket?.readyState === WebSocket.OPEN && socket.bufferedAmount + size(text) <= MAX_MESSAGE) {
      try { socket.send(text); return true } catch { /* Transport lost. */ }
    }
    stop('disconnected')
    return false
  }

  function validPair() {
    try {
      if (masked) return masked.verified()
      return !!ice && !!local && !!remote && matchesPair(ice.getSelectedCandidatePair(), local, remote)
    } catch { return false }
  }

  function frame(now: number, meta: VideoFrameCallbackMetadata) {
    if (signal.aborted) return
    if (document.hidden || video.hidden) return stop('hidden')
    if (socket?.readyState !== WebSocket.OPEN || peer?.connectionState !== 'connected' || !validPair())
      return stop('disconnected')
    if (meta.width > 0 && meta.height > 0 && Number.isSafeInteger(meta.presentedFrames) && meta.presentedFrames > presented) {
      if (presented && (meta.width !== width || meta.height !== height)) input?.stop()
      width = meta.width
      height = meta.height
      if (!presented) progress('live')
      if (signal.aborted) return
      presented = meta.presentedFrames
      deadline(10000)
      // Do not queue feedback, infer a frame sequence, or convert the unsigned RTP clock to signed.
      const stamp = meta.rtpTimestamp
      if (stamp !== undefined && Number.isInteger(stamp) && stamp >= 0 && stamp <= 0xffffffff
        && stamp !== lastTimestamp && now - lastReport >= 50 && socket.bufferedAmount === 0) {
        if (!send({ type: 'frame', rtpTimestamp: stamp })) return
        lastReport = now
        lastTimestamp = stamp
        // A callback delayed by a busy page can refer to a pre-approval presentation.
        input?.reported(stamp, meta.presentationTime ?? now)
      }
    }
    if (!signal.aborted) callback = video.requestVideoFrameCallback(frame)
  }

  function playWhenReady() {
    if (signal.aborted || stage !== 'ready' || peer?.connectionState !== 'connected' || video.srcObject) return
    if (!track || track.readyState !== 'live' || !validPair()) return stop('address')
    video.muted = true
    video.srcObject = new MediaStream([track])
    video.hidden = false
    callback = video.requestVideoFrameCallback(frame)
    void video.play().catch(() => stop('unsupported'))
  }

  async function answer(offerSdp: string, peerAddress: string) {
    remote = validateDescription(offerSdp, location.hostname)
    const codecs = RTCRtpReceiver.getCapabilities('video')?.codecs.filter(c =>
      c.mimeType.toLowerCase() === 'video/h264' && c.clockRate === 90000)
    if (!codecs?.length) return stop('unsupported')
    const modeOne = (codec: RTCRtpCodec) => Number(/(?:^|;)\s*packetization-mode=1(?:;|$)/.test(codec.sdpFmtpLine ?? ''))
    const pc = peer = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle', rtcpMuxPolicy: 'require' })
    pc.ondatachannel = event => { event.channel.close(); stop('invalid') }
    pc.ontrack = event => {
      if (signal.aborted || track || event.track.kind !== 'video' || event.transceiver !== pc.getTransceivers()[0]) {
        event.track.stop()
        return stop('invalid')
      }
      track = event.track
      track.addEventListener('ended', () => stop('disconnected'), { signal })
    }
    pc.onconnectionstatechange = () => {
      if (ended(pc.connectionState) || (masked && (stage === 'confirmed' || stage === 'ready') && !validPair()))
        return stop('disconnected')
      playWhenReady()
    }
    pc.oniceconnectionstatechange = () => { if (ended(pc.iceConnectionState)) stop('disconnected') }
    await pc.setRemoteDescription({ type: 'offer', sdp: offerSdp })
    signal.throwIfAborted()
    // As answerer, use the transceiver created by the remote m-line. Pre-adding a second
    // transceiver can leave it unassociated and deliver the track on a different receiver.
    const [videoOnly] = pc.getTransceivers()
    if (pc.getTransceivers().length !== 1 || !track || videoOnly.sender.track || pc.sctp) return stop('invalid')
    videoOnly.direction = 'recvonly'
    videoOnly.setCodecPreferences(codecs.sort((a, b) => modeOne(b) - modeOne(a)))
    const description = await pc.createAnswer()
    signal.throwIfAborted()
    await pc.setLocalDescription(description)
    signal.throwIfAborted()
    ice = videoOnly.receiver.transport?.iceTransport
    if (!ice?.getSelectedCandidatePair || videoOnly.currentDirection !== 'recvonly') return stop('unsupported')
    ice.addEventListener('selectedcandidatepairchange', () => {
      if (local && !validPair()) stop('address')
    }, { signal })
    const complete = () => {
      if (signal.aborted || stage !== 'negotiating' || pc.iceGatheringState !== 'complete') return
      try {
        const answerSdp = localDescription(pc.localDescription!.sdp, peerAddress)
        if (!answerSdp) {
          const plain = description.sdp!
          masked = maskedTransport(pc, videoOnly, track!, plain, offerSdp, remote!, peerAddress, signal, () => stop('address'))
          if (signal.aborted) return
          stage = 'masked'
          send({ type: 'answer', answerSdp: plain })
          return
        }
        local = validateDescription(answerSdp, peerAddress, remote)
        if (ice!.getSelectedCandidatePair() && !validPair()) return stop('address')
        stage = 'answered'
        send({ type: 'answer', answerSdp })
      } catch { stop('address') }
    }
    pc.onicegatheringstatechange = complete
    complete()
  }

  function resetContact() {
    clearTimeout(contact)
    contact = window.setTimeout(() => stop('timeout'), 15000)
  }

  function receive(event: MessageEvent) {
    if (signal.aborted) return
    try {
      if (typeof event.data !== 'string' || size(event.data) > MAX_MESSAGE) return stop('invalid')
      const body = JSON.parse(event.data)
      const keys = Object.keys(body).length
      if (body.type === 'offer' && stage === 'pending' && keys === 3 && privateIPv4(body.peerAddress)
        && typeof body.offerSdp === 'string') {
        stage = 'negotiating'
        deadline(10000)
        progress('connecting')
        if (!signal.aborted) void answer(body.offerSdp, body.peerAddress).catch(() => stop('invalid'))
      } else if (body.type === 'verify' && stage === 'masked' && keys === 1 && masked) {
        stage = 'verifying'
        void masked.confirm().then(port => {
          if (signal.aborted) return
          if (!validPair()) return stop('address')
          stage = 'confirmed'
          send({ type: 'confirm', port })
        }).catch(() => stop('address'))
      } else if (body.type === 'ready' && (stage === 'answered' || stage === 'confirmed') && keys === 1) {
        if (masked && !validPair()) return stop('address')
        stage = 'ready'
        deadline(10000)
        resetContact()
        heartbeat = window.setInterval(() => send({ type: 'heartbeat' }), 5000)
        progress('waiting')
        playWhenReady()
      } else if (body.type === 'heartbeat' && stage === 'ready' && keys === 1) resetContact()
      else if (stage === 'ready' && input?.receive(body)) return
      else stop('invalid')
    } catch { stop('invalid') }
  }

  function open() {
    video.hidden = true
    if (revoked.aborted) return stop('revoked')
    if (document.visibilityState !== 'visible') return stop('hidden')
    if (location.protocol !== 'https:' || !privateIPv4(location.hostname) || !/^[a-zA-Z0-9_-]{1,64}$/.test(channelId)
      || /^local$/i.test(channelId)) return stop('invalid')
    if (!globalThis.RTCPeerConnection || !globalThis.RTCRtpReceiver || !video.requestVideoFrameCallback
      || !video.cancelVideoFrameCallback) return stop('unsupported')
    revoked.addEventListener('abort', () => stop('revoked'), { signal })
    if (input) window.addEventListener('blur', () => input.stop(), { signal })
    document.addEventListener('visibilitychange', () => { if (document.hidden) stop('hidden') }, { signal })
    window.addEventListener('pagehide', () => stop('hidden'), { signal })
    window.addEventListener('offline', () => stop('disconnected'), { signal })
    const network = (navigator as Navigator & { connection?: EventTarget }).connection
    network?.addEventListener('change', () => stop('disconnected'), { signal })
    progress('pending')
    if (signal.aborted) return
    deadline(30000)
    socket = new WebSocket('wss://' + location.host + '/api/v1/observation')
    socket.onopen = () => {
      if (signal.aborted) return
      stage = 'pending'
      send({ type: 'request', channelId })
    }
    socket.onmessage = receive
    socket.onclose = socket.onerror = () => stop('disconnected')
  }
  try { open() } catch { stop('unsupported') }
  return { stop: () => stop('stopped'), input }
}
