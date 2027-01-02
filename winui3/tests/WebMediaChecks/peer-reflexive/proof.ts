// Loaded only in the isolated fixture. The existing Vue component and receiver
// still own playback, revocation, CSP, the single track and RTP feedback.
import { maskedTransport as productionTransport } from './masked'
import type { VideoDescription } from './sdp'

// Keep the real receiver's negotiation and confirmation state machine. Both
// proofs must independently agree on the selected port before it can be sent.
export function maskedTransport(...args: Parameters<typeof productionTransport>): ReturnType<typeof productionTransport> {
  const [pc, , , plain, offer, remote, peerAddress, signal, stop] = args
  const production = productionTransport(...args)
  signal.throwIfAborted()
  const proof = proofFor(pc, plain, offer, remote, peerAddress, stop, signal)
  return {
    async confirm() {
      const [port, observed] = await Promise.all([production.confirm(), proof.confirm()])
      if (port !== observed || !production.verified() || !proof.verified()) throw Error('invalid proof')
      return port
    },
    verified: () => production.verified() && proof.verified()
  }
}

function proofFor(pc: RTCPeerConnection, plain: string, offer: string, remote: VideoDescription,
  peerAddress: string, stop: () => void, signal: AbortSignal) {
  const fail = () => { throw new Error('invalid proof') }
  const field = (sdp: string, name: string) => {
    const lines = sdp.split('\r\n').filter(l => l.startsWith(name))
    if (lines.length !== 1) fail()
    return lines[0].slice(name.length)
  }
  const tx = pc.getTransceivers()[0]
  const dtls = tx.receiver.transport!
  const ice = dtls.iceTransport
  const actual = pc.localDescription!.sdp
  if (!plain || /candidate:|\.local|a=remote-candidates/i.test(plain) || !plain.includes('c=IN IP4 0.0.0.0\r\n')
    || !plain.includes('a=recvonly\r\n') || pc.iceGatheringState !== 'complete') fail()
  for (const name of ['a=ice-ufrag:', 'a=ice-pwd:', 'a=fingerprint:sha-256 ']) {
    if (field(plain, name) !== field(actual, name)) fail()
  }
  const candidates = actual.split('\r\n').filter(l => l.startsWith('a=candidate:'))
    .map(l => new RTCIceCandidate({candidate: l.slice(2), sdpMid: tx.mid}))
  const udp = (c: RTCIceCandidate) => c.component === 'rtp' && c.type === 'host' && c.protocol === 'udp' && !!c.port
  if (!candidates.length || candidates.some(c => !udp(c) || !c.address?.endsWith('.local'))) fail()
  const evidence = { masked: candidates.length, ports: new Set(candidates.map(c => c.port)).size,
    paired: false, cert: false, checks: 0, changed: false, localReflexive: false }
  Object.assign(window, { evidence })
  let port: number | undefined
  let started = false
  const valid = () => {
    const pair = ice.getSelectedCandidatePair()
    evidence.localReflexive = pair?.local.type === 'prflx'
    if (signal.aborted || !pair || !udp(pair.local) || !udp(pair.remote)
      || pair.remote.address !== remote.address || remote.address !== location.hostname || pair.remote.port !== remote.port
      || pc.sctp || pc.getTransceivers().length !== 1 || tx.currentDirection !== 'recvonly' || tx.sender.track
      || tx.receiver.track.kind !== 'video' || tx.receiver.transport !== dtls || dtls.iceTransport !== ice) return false
    const list = candidates.filter(c => c.port === pair.local.port)
    if (list.length !== 1 || (pair.local.address && pair.local.address !== list[0].address && pair.local.address !== peerAddress)
      || (port !== undefined && port !== pair.local.port)) return false
    port = pair.local.port!
    evidence.checks++
    return true
  }
  const connected = () => valid() && pc.connectionState === 'connected' && dtls.state === 'connected'
    && ['connected', 'completed'].includes(ice.state)
  const changed = () => {
    if (!valid()) { evidence.changed = true; stop() }
  }
  ice.addEventListener('selectedcandidatepairchange', changed, {signal})
  if (ice.getSelectedCandidatePair()) changed()
  async function confirm() {
    if (started) fail()
    started = true
    for (let n = 0; n < 80 && pc.connectionState !== 'connected' && !signal.aborted; n++)
      await new Promise(resolve => setTimeout(resolve, 20))
    if (!connected()) fail()
    const certs = dtls.getRemoteCertificates()
    if (certs.length !== 1) fail()
    const bytes = new Uint8Array(await crypto.subtle.digest('SHA-256', certs[0]))
    const digest = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join(':')
    if (digest !== field(offer, 'a=fingerprint:sha-256 ').toLowerCase() || !connected()) fail()
    evidence.cert = evidence.paired = true
    const timer = window.setInterval(() => { if (!connected()) stop() }, 100)
    signal.addEventListener('abort', () => clearInterval(timer), {once: true})
    return port!
  }
  return {confirm, verified: () => evidence.paired && evidence.cert && connected()}
}
