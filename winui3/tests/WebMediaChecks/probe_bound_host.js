// Test page only. Do not change the browser's SDP, candidate gathering, or
// privacy settings. An opaque hostname stays in the browser, never sent to
// the test endpoint. With multiple usable host ports there is no proof.
async offer => {
  const pc = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle', rtcpMuxPolicy: 'require' })
  const video = document.createElement('video')
  video.muted = true
  document.body.append(video)
  const stamps = []
  const sample = (_, meta) => {
    if (Number.isInteger(meta.rtpTimestamp)) stamps.push(meta.rtpTimestamp)
    video.requestVideoFrameCallback(sample)
  }
  video.requestVideoFrameCallback(sample)
  const tracks = []
  pc.ontrack = e => tracks.push(e.track)
  await pc.setRemoteDescription({ type: 'offer', sdp: offer })
  const [tx] = pc.getTransceivers()
  tx.direction = 'recvonly'
  tx.setCodecPreferences(RTCRtpReceiver.getCapabilities('video').codecs.filter(c => c.mimeType === 'video/H264'))
  await pc.setLocalDescription(await pc.createAnswer())
  if (pc.iceGatheringState !== 'complete') await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(Error('gathering deadline')), 4000)
    pc.onicegatheringstatechange = () => {
      if (pc.iceGatheringState === 'complete') { clearTimeout(timer); resolve() }
    }
  })
  const lines = pc.localDescription.sdp.split('\r\n')
  const candidates = lines.filter(l => l.startsWith('a=candidate:'))
    .map(l => new RTCIceCandidate({candidate:l.slice(2), sdpMid:tx.mid}))
  const valid = c => c.component === 'rtp' && c.type === 'host' && c.protocol === 'udp'
  const hosts = candidates.filter(valid)
  if (hosts.length !== 1 || !hosts[0].address?.endsWith('.local') || !hosts[0].port ||
      candidates.some(c => c.type !== 'host') || tracks.length !== 1 || tracks[0].kind !== 'video' ||
      tx.currentDirection !== 'recvonly' || pc.sctp || pc.getTransceivers().length !== 1 || tx.sender.track) {
    pc.close()
    return { blocked: true, count: hosts.length, ports: new Set(hosts.map(c => c.port)).size,
      mdns: hosts.filter(c => c.address?.endsWith('.local')).length }
  }
  const local = hosts[0]
  const remote = new RTCIceCandidate({candidate:offer.split('\r\n').find(l => l.startsWith('a=candidate:')).slice(2), sdpMid:tx.mid})
  const dtls = tx.receiver.transport
  const ice = dtls.iceTransport
  const matches = () => {
    const pair = ice.getSelectedCandidatePair()
    return pair && valid(pair.local) && valid(pair.remote) && pair.local.port === local.port &&
      (!pair.local.address || pair.local.address === local.address) && pair.remote.port === remote.port &&
      pair.remote.address === location.hostname && pair.remote.address === remote.address
  }
  let changed = false
  ice.onselectedcandidatepairchange = () => { if (!matches()) { changed = true; pc.close() } }
  window.boundStatus = async () => {
    const verified = !changed && pc.connectionState === 'connected' && dtls.state === 'connected' &&
      ['connected', 'completed'].includes(ice.state) && !!matches()
    if (verified && !video.srcObject) {
      video.srcObject = new MediaStream(tracks)
      void video.play()
    }
    let frames = 0, h264 = false
    const stats = await pc.getStats()
    stats.forEach(s => {
      if (s.type === 'inbound-rtp' && s.kind === 'video') {
        frames = s.framesDecoded
        h264 = stats.get(s.codecId)?.mimeType === 'video/H264'
      }
    })
    return {verified, changed, stamps, frames, h264, dtls:dtls.state, ice:ice.state}
  }
  window.boundClose = () => {
    pc.close()
    tracks.forEach(t => t.stop())
    video.srcObject = null
  }
  // Forward a candidate-free description plus a single port. Neither a DNS
  // name nor a peer address is supplied by the browser to the test adapter.
  const description = lines.filter(l => !l.startsWith('a=candidate:')).map(l => {
    if (l.startsWith('m=video ')) return l.replace(/^m=video \d+ /, 'm=video 9 ')
    if (l.startsWith('c=')) return 'c=IN IP4 0.0.0.0'
    if (l.startsWith('a=rtcp:')) return 'a=rtcp:9 IN IP4 0.0.0.0'
    return l
  }).join('\r\n')
  if (description.includes('.local')) throw Error('opaque address leaked')
  return {description, port:local.port}
}
