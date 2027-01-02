// Standalone test entry only. Never imported by main.ts or the production task pages.
import { createApp } from 'vue'
import ObservationVideo from './ObservationVideo.vue'
import { localDescription, matchesPair, validateDescription, type VideoDescription } from './sdp'

const violations: string[] = []
document.addEventListener('securitypolicyviolation', e => violations.push(e.violatedDirective))
const revoked = new AbortController()
const canvas = document.createElement('canvas')
canvas.width = 320
canvas.height = 180
const ctx = canvas.getContext('2d')!
let sender: RTCPeerConnection, source: MediaStreamTrack, paint: number
let offer: VideoDescription, answer: VideoDescription
let failures = 0, fallback = '', serial = 0
let receivedBy: RTCPeerConnection | undefined
const video = () => document.querySelector('video')!

function mount(inputEnabled = false) {
  // Test-only instrumentation. Observe native ICE and decoder statistics without
  // changing candidate gathering, SDP or the receiver's connection configuration.
  const original = RTCPeerConnection.prototype.setRemoteDescription
  RTCPeerConnection.prototype.setRemoteDescription = function (description) {
    receivedBy = this
    this.addEventListener('icecandidate', e => { if (e.candidate?.address?.endsWith('.local')) mdns = true })
    return Reflect.apply(original, this, [description])
  }
  createApp(ObservationVideo, { channelId: 'sample', revoked: revoked.signal, inputEnabled,
    onFallback: (reason: string) => { fallback = reason } }).mount('#app')
}

function close() {
  revoked.abort()
  clearInterval(paint)
  source?.stop()
  sender?.close()
}

async function createOffer(interfaces: string[], transportOnly = false) {
  sender = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' })
  if (!transportOnly) {
    paint = window.setInterval(() => {
      ctx.fillStyle = (++serial % 10) < 5 ? '#ef1020' : '#1020ef'
      ctx.fillRect(0, 0, 320, 180)
      ctx.fillStyle = 'white'
      ctx.fillText(String(serial), 12, 18)
    }, 40)
    source = canvas.captureStream(25).getVideoTracks()[0]
  }
  const tx = sender.addTransceiver(transportOnly ? 'video' : source, { direction: 'sendonly' })
  const codec = RTCRtpSender.getCapabilities('video')!.codecs.find(c => c.mimeType === 'video/H264'
    && c.sdpFmtpLine?.includes('packetization-mode=1') && c.sdpFmtpLine.includes('profile-level-id=42e01f'))
  if (!codec) throw Error('H.264 encoder unavailable')
  tx.setCodecPreferences([codec])
  await sender.setLocalDescription(await sender.createOffer())
  if (sender.iceGatheringState !== 'complete') await new Promise<void>((resolve, reject) => {
    const timeout = setTimeout(() => reject(Error('ICE gathering timed out')), 5000)
    sender.onicegatheringstatechange = () => {
      if (sender.iceGatheringState === 'complete') { clearTimeout(timeout); resolve() }
    }
  })
  for (const ip of interfaces) {
    const sdp = localDescription(sender.localDescription!.sdp, ip)
    if (sdp) {
      offer = validateDescription(sdp, ip)
      return { type: 'offer', offerSdp: sdp, peerAddress: ip }
    }
  }
  throw Error('No verified local candidate')
}

function pairMatches() {
  const transport = sender.getSenders()[0].transport!.iceTransport
  return matchesPair(transport.getSelectedCandidatePair(), offer, answer)
}

async function accept(sdp: string) {
  answer = validateDescription(sdp, offer.address, offer)
  const ice = sender.getSenders()[0].transport!.iceTransport
  ice.onselectedcandidatepairchange = () => {
    if (!pairMatches()) { failures++; close() }
  }
  await sender.setRemoteDescription({ type: 'answer', sdp })
}

async function sent() {
  let frames = 0, h264 = false
  const stats = await sender.getStats()
  stats.forEach(s => {
    if (s.type === 'outbound-rtp' && s.kind === 'video') {
      frames = s.framesEncoded
      h264 = stats.get(s.codecId)?.mimeType === 'video/H264'
    }
  })
  return { frames, h264, failures, connected: sender.connectionState === 'connected', pair: pairMatches(), violations }
}

function sample() {
  const v = video()
  let color = ''
  if (!v.hidden && v.readyState >= 2 && v.videoWidth === 320 && v.videoHeight === 180) {
    ctx.drawImage(v, 0, 0)
    const [r, g, b] = ctx.getImageData(160, 90, 1, 1).data
    if (r > 170 && b < 80 && g < 80) color = 'red'
    if (b > 170 && r < 80 && g < 80) color = 'blue'
  }
  return { color, fallback, mdns, cleared: v.hidden && v.srcObject === null && !v.videoWidth,
    live: document.body.textContent!.includes('正在只读查看'), violations }
}

async function received() {
  const pc = receivedBy!
  const stats = await pc.getStats()
  let frames = 0, h264 = false
  stats.forEach(s => {
    if (s.type === 'inbound-rtp' && s.kind === 'video') {
      frames = s.framesDecoded
      h264 = stats.get(s.codecId)?.mimeType === 'video/H264'
    }
  })
  return { frames, h264, silent: !pc.sctp && pc.getSenders().every(tx => !tx.track)
    && pc.getReceivers().length === 1 && pc.getReceivers()[0].track.kind === 'video' }
}

// Transport-only experiment. It cannot be used to answer production requests: neither
// endpoint attaches a source, and no peer-reflexive pair enters the observation service.
let probe: RTCPeerConnection | undefined
let mdns = false
let rejectedPair = ''
async function probeAnswer(sdp: string) {
  offer = validateDescription(sdp, location.hostname)
  probe = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' })
  probe.onicecandidate = e => { if (e.candidate?.address?.endsWith('.local')) mdns = true }
  await probe.setRemoteDescription({ type: 'offer', sdp })
  const [tx] = probe.getTransceivers()
  tx.direction = 'recvonly'
  tx.setCodecPreferences(RTCRtpReceiver.getCapabilities('video')!.codecs.filter(c => c.mimeType === 'video/H264'))
  const answer = await probe.createAnswer()
  // Only send the pristine pre-gathering answer. No local DNS name or fabricated address.
  if (!answer.sdp || /candidate:|\.local|a=remote-candidates/i.test(answer.sdp)
    || !answer.sdp.includes('c=IN IP4 0.0.0.0\r\n') || !answer.sdp.includes('a=recvonly\r\n')) throw Error('unexpected probe SDP')
  await probe.setLocalDescription(answer)
  return answer.sdp
}

async function probeAccept(sdp: string) {
  if (source || sender.getSenders().some(tx => tx.track) || /candidate:|\.local/i.test(sdp)) throw Error('unsafe probe')
  const ice = sender.getSenders()[0].transport!.iceTransport
  ice.onselectedcandidatepairchange = () => {
    const pair = ice.getSelectedCandidatePair()
    if (!pair || pair.local.address !== offer.address || pair.remote.address !== offer.address
      || pair.local.type !== 'host' || pair.local.port !== offer.port || pair.remote.type !== 'prflx'
      || pair.local.protocol !== 'udp' || pair.remote.protocol !== 'udp') {
      rejectedPair = pair ? [pair.local.type, pair.remote.type, pair.local.protocol, pair.remote.protocol,
        'hostBound=' + (pair.local.address === offer.address), 'portBound=' + (pair.local.port === offer.port),
        'peerBound=' + (pair.remote.address === offer.address), 'peerKind=' + (!pair.remote.address ? 'hidden'
          : pair.remote.address.endsWith('.local') ? 'mdns' : ['0.0.0.0', '::'].includes(pair.remote.address) ? 'unspecified'
          : pair.remote.address.includes(':') ? 'ipv6' : /^\d+(?:\.\d+){3}$/.test(pair.remote.address) ? 'ipv4' : 'masked')].join(' ') : 'empty'
      failures++
      sender.close()
    }
  }
  await sender.setRemoteDescription({ type: 'answer', sdp })
}

async function probeStatus() {
  const pc = probe ?? sender
  const dtls = pc.getTransceivers()[0].receiver.transport!
  const pair = dtls.iceTransport.getSelectedCandidatePair()
  const info = (c?: RTCIceCandidate) => ({ type: c?.type, udp: c?.protocol === 'udp',
    bound: c?.address === offer.address, hidden: !c?.address || c.address.endsWith('.local'), port: c?.port })
  let frames = 0
  if (pc.connectionState !== 'closed') (await pc.getStats()).forEach(s => { frames += s.framesEncoded ?? 0 })
  return { mdns, failures, frames, rejectedPair, attached: pc.getSenders().some(tx => tx.track), connected: pc.connectionState === 'connected',
    dtls: dtls.state, ice: dtls.iceTransport.state, local: info(pair?.local), remote: info(pair?.remote), violations }
}

Object.assign(window, { w4: { createOffer, accept, sent, received, mount, sample, close: () => { probe?.close(); close() },
  probeAnswer, probeAccept, probeStatus } })
