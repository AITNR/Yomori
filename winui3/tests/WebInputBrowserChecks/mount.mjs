import { createApp, h } from 'vue'
import ObservationVideo from '../../../web/remote-client/src/observation/ObservationVideo.vue'

// The media endpoint uses a canvas. No ICE sockets, capture devices, desktop
// streams or remote video. Chromium presents the canvas to the real <video>.
const { peer, answer, channel } = window.fixture
const canvas = document.createElement('canvas')
canvas.width = 960
canvas.height = 640
const context = canvas.getContext('2d')
const [track] = canvas.captureStream(0).getVideoTracks()
const candidate = address => ({ type: 'host', protocol: 'udp', address, port: 51000 })
const iceTransport = Object.assign(new EventTarget(), {
  getSelectedCandidatePair: () => ({ local: candidate(peer), remote: candidate(location.hostname) }),
})
window.RTCPeerConnection = class {
  iceGatheringState = 'complete'
  connectionState = 'connected'
  transceiver = {
    currentDirection: 'recvonly', sender: { track: null }, receiver: { transport: { iceTransport } },
    setCodecPreferences() {},
  }
  getTransceivers() { return [this.transceiver] }
  async setRemoteDescription() { this.ontrack({ track, transceiver: this.transceiver }) }
  async createAnswer() { return { type: 'answer', sdp: answer } }
  async setLocalDescription(description) { this.localDescription = description }
  close() { track.stop() }
}
window.RTCRtpReceiver.getCapabilities = () => ({ codecs: [{ mimeType: 'video/H264', clockRate: 90000 }] })

// A canvas stream lacks RTP metadata. Attach only the fixture sender's timestamp
// to an actual presentation. The receiver owns throttling, freshness and WSS writes.
const nativeCallback = HTMLVideoElement.prototype.requestVideoFrameCallback
let pending, last = -Infinity, color = 0
HTMLVideoElement.prototype.requestVideoFrameCallback = function (callback) {
  pending = callback
  return 1
}
HTMLVideoElement.prototype.cancelVideoFrameCallback = () => { pending = undefined }
window.present = (stamp, rapid = false) => {
  const video = document.querySelector('video')
  if (!pending || video.hidden) throw Error('receiver not ready')
  return new Promise((resolve, reject) => {
    let scheduled
    const timeout = setTimeout(() => {
      cancelAnimationFrame(scheduled)
      reject(Error('no canvas presentation'))
    }, 2000)
    function presented(now, meta) {
      clearTimeout(timeout)
      last = now
      const callback = pending
      pending = undefined
      if (stamp !== null) meta.rtpTimestamp = stamp
      callback(now, meta)
      resolve([meta.width, meta.height, meta.presentedFrames, now, meta.presentationTime])
    }
    // A wall-clock sleep can still produce two callback timestamps 49.94 ms
    // apart. Pace submission on the rendering clock, leaving both the native
    // callback timestamp and presentation time untouched.
    function draw(tick) {
      if (!rapid && tick - last < 50) {
        scheduled = requestAnimationFrame(draw)
        return
      }
      nativeCallback.call(video, presented)
      context.fillStyle = ++color % 2 ? '#226699' : '#662299'
      context.fillRect(0, 0, 960, 640)
      track.requestFrame()
    }
    if (rapid) draw()
    else scheduled = requestAnimationFrame(draw)
  })
}
window.frozen = 0
// The fixture has no live media stream. Present marked frames while a desktop
// prompt is pending so the real 350 ms freshness timer behaves like playback.
const keepBase = 0x40000000
let keepStamp = keepBase, keepTimer, keepInFlight
window.keepFresh = async on => {
  if (!on) {
    clearInterval(keepTimer)
    keepTimer = undefined
    if (keepInFlight) await keepInFlight
    return
  }
  if (keepTimer) return
  const tick = () => {
    if (keepInFlight) return
    try {
      keepInFlight = window.present(keepStamp++)
        .catch(() => {})
        .finally(() => { keepInFlight = undefined })
    } catch { /* The next tick retries until the receiver is ready. */ }
  }
  tick()
  keepTimer = setInterval(tick, 100)
}
createApp({ render: () => h(ObservationVideo, {
  channelId: channel, revoked: new AbortController().signal, inputEnabled: true,
  onFreezeInput: () => window.frozen++,
}) }).mount('#app')
