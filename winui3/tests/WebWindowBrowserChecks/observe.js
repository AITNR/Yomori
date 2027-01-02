() => {
  // Keep the Vue receiver and its feedback callback intact. Inspect the very same video
  // with a second native frame callback, never a desktop screenshot or captureStream.
  let peer
  const remote = RTCPeerConnection.prototype.setRemoteDescription
  RTCPeerConnection.prototype.setRemoteDescription = function (description) {
    peer = this
    return Reflect.apply(remote, this, [description])
  }
  w4.mount(false)
  const video = document.querySelector('video')
  const canvas = document.createElement('canvas')
  canvas.width = canvas.height = 1
  const ctx = canvas.getContext('2d', { willReadFrequently: true })
  const rows = []
  function tile(x, y) {
    ctx.drawImage(video, x, y, 1, 1, 0, 0, 1, 1)
    const rgb = ctx.getImageData(0, 0, 1, 1).data
    // Reject midtones, wrong primaries, missing bits and wrong dimensions.
    let value = 0
    for (let i = 0; i < 3; i++) {
      if (rgb[i] > 80 && rgb[i] < 170) return -1
      if (rgb[i] >= 170) value |= 1 << i
    }
    return value
  }
  function observe(now, meta) {
    const seen = performance.now()
    const { rtpTimestamp: stamp, width, height, presentedFrames, presentationTime } = meta
    const colors = [tile(320, 180), tile(960, 180)]
    const bits = [160, 480, 800, 1120].map(x => tile(x, 540))
    const pattern = bits.every(b => b === 0 || b === 7)
      ? bits.reduce((n, b, i) => n | ((b !== 0 ? 1 : 0) << i), 0) : -1
    rows.push({ stamp, pattern, colors, width, height, presentedFrames, presentationTime, seen })
    video.requestVideoFrameCallback(observe)
  }
  video.requestVideoFrameCallback(observe)
  window.probe = {
    rows, closed: () => peer?.connectionState === 'closed',
    stats: async () => {
      const report = await peer.getStats()
      const video = [...report.values()].find(s => s.type === 'inbound-rtp' && s.kind === 'video')
      if (!video) return null
      const { framesDecoded, framesDropped, bytesReceived, headerBytesReceived, packetsReceived,
        packetsLost, totalDecodeTime, frameWidth, frameHeight, jitter } = video
      const dtls = peer.getTransceivers()[0].receiver.transport
      const pair = dtls.iceTransport.getSelectedCandidatePair()
      return { framesDecoded, framesDropped, bytesReceived, headerBytesReceived, packetsReceived,
        packetsLost, totalDecodeTime, frameWidth, frameHeight, jitter,
        localUdp: dtls.state === 'connected' && pair?.remote.address === location.hostname &&
          pair.remote.protocol === 'udp' && pair.local.protocol === 'udp' &&
          (!pair.local.address || pair.local.address === location.hostname || pair.local.address.endsWith('.local')) }
    }
  }
}
