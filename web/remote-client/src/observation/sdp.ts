// Bind remote candidates *before* handing them to WebRTC.
export interface VideoDescription {
  address: string
  port: number
  mid: string
  payloads: string[]
}

export function privateIPv4(value: unknown): value is string {
  if (typeof value !== 'string') return false
  const octets = value.split('.')
  if (octets.length !== 4 || octets.some(n => !/^(0|[1-9]\d{0,2})$/.test(n) || Number(n) > 255)) return false
  const [a, b] = octets.map(Number)
  return a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168)
}

function requireValid(ok: unknown): asserts ok {
  if (!ok) throw new Error('Invalid observation SDP')
}

function linesOf(sdp: string) {
  requireValid(typeof sdp === 'string' && sdp.length <= 32768 && sdp.startsWith('v=0\r\n'))
  const lines = sdp.replace(/\r\n$/, '').split('\r\n')
  requireValid(lines.every(line => /^[a-z]=[\x20-\x7e]+$/.test(line)))
  return lines
}

function hostPort(line: string, address: string) {
  const fields = line.split(' ')
  const [foundation, component, protocol, priority, ip, port, typ, kind] = fields
  if (!/^a=candidate:[a-z0-9+/]{1,32}$/i.test(foundation) || component !== '1' || protocol?.toLowerCase() !== 'udp'
    || !/^\d{1,10}$/.test(priority) || ip !== address || !/^[1-9]\d{0,4}$/.test(port) || Number(port) > 65535
    || typ !== 'typ' || kind !== 'host' || fields.length % 2) return null
  for (let i = 8; i < fields.length; i += 2) {
    if (!['generation', 'network-id', 'network-cost', 'ufrag'].includes(fields[i]) || !fields[i + 1]) return null
  }
  return Number(port)
}

// Local SDP may list other interfaces. Project just the approved local UDP candidate
// and its default address. Remote offers must pass validation without any repair.
export function localDescription(sdp: string, address: string) {
  const lines = linesOf(sdp)
  const allowed = lines.filter(line => hostPort(line, address) !== null)
  if (allowed.length !== 1 || !privateIPv4(address)) return null
  const port = hostPort(allowed[0], address)!
  return lines.filter(line => !line.startsWith('a=candidate:') || line === allowed[0]).map(line => {
    if (line.startsWith('c=')) return 'c=IN IP4 ' + address
    if (line.startsWith('m=video ')) return line.replace(/^m=video \d+ /, 'm=video ' + port + ' ')
    if (line.startsWith('a=rtcp:')) return 'a=rtcp:9 IN IP4 0.0.0.0'
    return line
  }).join('\r\n') + '\r\n'
}

function videoSection(lines: string[], offer?: VideoDescription) {
  function only(pattern: RegExp) {
    const matches = lines.filter(line => pattern.test(line))
    requireValid(matches.length === 1)
    return matches[0]
  }
  const media = only(/^m=/)
  const start = lines.indexOf(media)
  requireValid(/^m=video [1-9]\d{0,4} UDP\/TLS\/RTP\/SAVPF(?: \d{1,3})+$/.test(media))
  const payloads = media.split(' ').slice(3)
  const mid = only(/^a=mid:/i).slice(6)
  const direction = only(/^a=(?:sendonly|recvonly|sendrecv|inactive)/i)
  requireValid(mid && lines.indexOf(direction) > start && direction === (offer ? 'a=recvonly' : 'a=sendonly'))
  requireValid(!offer || (mid === offer.mid && payloads.every(pt => offer.payloads.includes(pt))))
  requireValid(new Set(payloads).size === payloads.length && payloads.every(pt => Number(pt) <= 127))
  requireValid(lines.filter(line => /^a=rtpmap:/i.test(line)).length === payloads.length)
  for (const pt of payloads) requireValid(lines.includes('a=rtpmap:' + pt + ' H264/90000'))
  requireValid(!lines.some(line => /^a=(?:sctp|dcmap|dcsa|remote-candidates|crypto|ice-mismatch)/i.test(line)))
  requireValid(lines.includes('a=rtcp-mux') && /^a=ice-ufrag:\S+$/.test(only(/^a=ice-ufrag:/i))
    && /^a=ice-pwd:\S+$/.test(only(/^a=ice-pwd:/i)) && /^a=fingerprint:sha-256 (?:[0-9a-f]{2}:){31}[0-9a-f]{2}$/i.test(only(/^a=fingerprint:/i))
    && /^a=setup:(?:actpass|active|passive)$/.test(only(/^a=setup:/i)))
  return { start, mid, payloads, only }
}

export function validateDescription(sdp: string, address: string, offer?: VideoDescription): VideoDescription {
  const lines = linesOf(sdp)
  const { start, mid, payloads, only } = videoSection(lines, offer)
  const candidate = only(/^a=candidate/i)
  const port = hostPort(candidate, address)
  requireValid(privateIPv4(address) && lines.indexOf(candidate) > start && port !== null)
  requireValid(lines.filter(line => /^c=|^a=rtcp:/i.test(line)).every(line =>
    /^(?:c=|a=rtcp:\d+ )IN IP4 /.test(line) && ['0.0.0.0', address].includes(line.split(' ').at(-1)!)))
  return { address, port, mid, payloads }
}

// The wire answer is exactly createAnswer()'s pre-gathering SDP. Never construct
// a candidate from the HTTPS peer address or look up a browser's local name.
export function maskedCandidates(plain: string, actual: string, offer: VideoDescription) {
  const lines = linesOf(plain)
  const { start, only } = videoSection(lines, offer)
  requireValid(!/candidate|\.local/i.test(plain) && lines[start].startsWith('m=video 9 ')
    && only(/^a=setup:/i) === 'a=setup:active'
    && only(/^c=/) === 'c=IN IP4 0.0.0.0'
    && /^o=- \d+ \d+ IN IP4 127\.0\.0\.1$/.test(only(/^o=/))
    && lines.every(l => !/^a=rtcp:/i.test(l) || l === 'a=rtcp:9 IN IP4 0.0.0.0'))
  const gathered = linesOf(actual)
  const complete = videoSection(gathered, offer)
  for (const field of [/^a=ice-ufrag:/i, /^a=ice-pwd:/i, /^a=fingerprint:/i]) {
    requireValid(only(field) === complete.only(field))
  }
  const candidates = gathered.filter(l => /^a=candidate/i.test(l))
  requireValid(candidates.length && gathered.indexOf(candidates[0]) > complete.start)
  const ufrag = only(/^a=ice-ufrag:/i).slice('a=ice-ufrag:'.length)
  return candidates.map(line => {
    const fields = line.split(' ')
    const address = fields[4]
    const port = hostPort(line, address)
    requireValid(port !== null && /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.local$/i.test(address))
    const seen = new Set<string>()
    for (let i = 8; i < fields.length; i += 2) {
      const key = fields[i], value = fields[i + 1]
      requireValid(!seen.has(key) && (key === 'ufrag' ? value === ufrag : /^\d+$/.test(value)))
      seen.add(key)
    }
    return { address, port }
  })
}

export function matchesPair(pair: RTCIceCandidatePair | null, local: VideoDescription, remote: VideoDescription) {
  const matches = (c: RTCIceCandidate, expected: VideoDescription) => c.type === 'host' && c.protocol === 'udp'
    && c.address === expected.address && c.port === expected.port
  return !!pair && matches(pair.local, local) && matches(pair.remote, remote)
}
