video => {
  // Only observe the production video. Never replace a WebRTC or WSS method.
  const canvas = document.createElement('canvas')
  canvas.width = canvas.height = 1
  const ctx = canvas.getContext('2d', { willReadFrequently: true })
  const frames = []
  let track
  function sample(now, meta) {
    if (!video.srcObject || video.hidden || video.readyState < 2) return
    track ??= video.srcObject.getVideoTracks()[0]
    ctx.drawImage(video, 640, 360, 1, 1, 0, 0, 1, 1)
    const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data
    frames.push({ stamp: meta.rtpTimestamp, width: meta.width, height: meta.height, r, g, b })
    video.requestVideoFrameCallback(sample)
  }
  video.requestVideoFrameCallback(sample)
  window.sampleVideo = () => ({
    frames, live: !video.hidden && !video.paused && track?.readyState === 'live',
    cleared: video.hidden && video.paused && video.srcObject === null && !video.hasAttribute('src') &&
      video.readyState === 0 && video.videoWidth === 0 && video.videoHeight === 0 && (!track || track.readyState === 'ended'),
  })
}
