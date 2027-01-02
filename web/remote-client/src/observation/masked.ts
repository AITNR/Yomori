import { maskedCandidates, type VideoDescription } from './sdp'

const udpHost = (c: RTCIceCandidate) => c.type === 'host' && c.protocol === 'udp' && c.component === 'rtp'

// Only the browser sees its masked host names. The server independently authenticates
// the source endpoint and compares the confirmed port before allowing any media.
export function maskedTransport(pc: RTCPeerConnection, tx: RTCRtpTransceiver, track: MediaStreamTrack,
  plain: string, offer: string, remote: VideoDescription, peerAddress: string, signal: AbortSignal, stop: () => void) {
  const actual = pc.localDescription!.sdp
  const candidates = maskedCandidates(plain, actual, remote)
  const dtls = tx.receiver.transport!
  const ice = dtls.iceTransport
  let selected: { port: number; address: string | null } | undefined
  let certificate: Uint8Array | undefined

  function validPair() {
    const pair = ice.getSelectedCandidatePair()
    if (!pair || !udpHost(pair.local) || !udpHost(pair.remote) || pair.remote.address !== remote.address
      || remote.address !== location.hostname || pair.remote.port !== remote.port) return false
    const { port, address } = pair.local
    if (selected) return port === selected.port && address === selected.address
    const matched = candidates.filter(c => c.port === port)
    if (matched.length !== 1 || (address && address !== matched[0].address && address !== peerAddress)) return false
    selected = { port: matched[0].port, address }
    return true
  }

  function connected() {
    const transceivers = pc.getTransceivers()
    return !signal.aborted && pc.connectionState === 'connected' && pc.iceGatheringState === 'complete'
      && dtls.state === 'connected' && (ice.state === 'connected' || ice.state === 'completed')
      && !pc.sctp && transceivers.length === 1 && transceivers[0] === tx && tx.currentDirection === 'recvonly'
      && !tx.sender.track && tx.receiver.track === track && track.kind === 'video' && track.readyState === 'live'
      && tx.receiver.transport === dtls && dtls.iceTransport === ice && validPair()
  }

  // A browser can invalidate the transport between events, even while idle.
  function check() {
    try {
      if (!certificate) {
        if (!validPair()) stop()
        return
      }
      if (!connected() || pc.localDescription?.sdp !== actual) return stop()
      const certs = dtls.getRemoteCertificates()
      if (certs.length !== 1 || certs[0].byteLength !== certificate.byteLength) return stop()
      const current = new Uint8Array(certs[0])
      if (!certificate.every((value, i) => value === current[i])) stop()
    } catch { stop() }
  }
  ice.addEventListener('selectedcandidatepairchange', check, { signal })
  if (ice.getSelectedCandidatePair() && !validPair()) stop()

  async function confirm() {
    // The server can finish its DTLS handshake slightly before the browser.
    for (let n = 0; n < 80 && pc.connectionState !== 'connected' && !signal.aborted; n++)
      await new Promise(resolve => window.setTimeout(resolve, 20))
    if (!connected()) throw Error('Invalid observation transport')
    const certs = dtls.getRemoteCertificates()
    if (certs.length !== 1 || !certs[0].byteLength) throw Error('Missing peer certificate')
    const der = certs[0].slice(0)
    const bytes = new Uint8Array(await crypto.subtle.digest('SHA-256', der))
    const fingerprint = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join(':')
    const expected = offer.match(/^a=fingerprint:sha-256 ([0-9a-f:]+)\r?$/im)?.[1]
    if (fingerprint !== expected?.toLowerCase() || !connected())
      throw Error('Invalid observation proof')
    certificate = new Uint8Array(der)
    check()
    signal.throwIfAborted()
    const timer = window.setInterval(check, 100)
    signal.addEventListener('abort', () => clearInterval(timer), { once: true })
    ice.addEventListener('statechange', check, { signal })
    dtls.addEventListener('statechange', check, { signal })
    return selected!.port
  }
  return { confirm, verified: () => !!certificate && connected() }
}
