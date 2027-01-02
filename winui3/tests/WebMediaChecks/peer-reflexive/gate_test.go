package main

import (
	"net"
	"net/netip"
	"strconv"
	"strings"
	"testing"

	"github.com/pion/ice/v4"
	"github.com/pion/rtp"
	"github.com/pion/stun/v4"
	"github.com/pion/webrtc/v4"
)

// These cases use in-memory datagrams and a counting sink. No socket or peer.
type sink struct {
	net.PacketConn
	writes int
}

func (f *sink) WriteTo(b []byte, _ net.Addr) (int, error) { f.writes++; return len(b), nil }

func fixture(t *testing.T) (*gate, netip.AddrPort, *sink) {
	t.Helper()
	dst := netip.MustParseAddrPort("10.0.0.2:51000")
	out := &sink{}
	g := &gate{expected: dst.Addr(), stop: make(chan struct{}),
		local:  identity{ufrag: "testLocal", password: strings.Repeat("x", 24)},
		remote: identity{ufrag: "testRemote", password: strings.Repeat("y", 24)}, armed: true}
	s := &session{socket: &guardedSocket{PacketConn: out, local: netip.MustParseAddrPort("10.0.0.1:50000")}}
	if !g.attach(s) || g.attach(s) {
		t.Fatal("expected a single masked policy")
	}
	return g, dst, out
}

func binding(g *gate, more ...stun.Setter) []byte {
	attrs := []stun.Setter{stun.TransactionID, stun.BindingRequest, stun.NewUsername(g.local.ufrag + ":" + g.remote.ufrag),
		ice.AttrControlled(1), ice.PriorityAttr(1234)}
	attrs = append(attrs, more...)
	attrs = append(attrs, stun.NewShortTermIntegrity(g.local.password), stun.Fingerprint)
	return stun.MustBuild(attrs...).Raw
}

func TestNoResponseBeforeAuthentication(t *testing.T) {
	g, dst, out := fixture(t)
	valid := binding(g)
	g.armed = false
	if g.admit(dst, valid) {
		t.Fatal("pre-answer")
	}
	g.armed = true
	if g.admit(netip.MustParseAddrPort("10.0.0.3:51000"), valid) {
		t.Fatal("different HTTPS IP")
	}
	old, _, _ := fixture(t)
	old.local.password = strings.Repeat("z", 24)
	badKey := binding(old)
	old.local = g.local
	old.remote.ufrag = "oldPeer"
	badName := binding(old)
	wrongCRC := binding(g)
	wrongCRC[len(wrongCRC)-1] ^= 1
	for name, packet := range map[string][]byte{
		"bad-key": badKey, "old-ufrag": badName, "bad-crc": wrongCRC, "extra-bytes": append(binding(g), 0),
		"truncated": valid[:17], "duplicate": binding(g, ice.PriorityAttr(77)), "role": binding(g, ice.AttrControlling(7)),
		"dtls": {22, 0}, "rtp": {128, 96}, "success": stun.MustBuild(stun.BindingSuccess, stun.TransactionID).Raw,
	} {
		t.Run(name, func(t *testing.T) {
			if g.admit(dst, packet) || g.socket.peer.Load() != nil {
				t.Fatal("unverified pin")
			}
			if _, err := g.WriteTo(valid, net.UDPAddrFromAddrPort(dst)); err == nil || out.writes != 0 {
				t.Fatal("response before authentication")
			}
		})
	}
}

func TestUniqueEndpointAndWithdrawal(t *testing.T) {
	for _, stage := range []string{"before-confirm", "after-confirm", "wrong-confirm", "revoke"} {
		t.Run(stage, func(t *testing.T) {
			g, dst, out := fixture(t)
			alt := netip.AddrPortFrom(dst.Addr(), dst.Port()+1)
			to := net.UDPAddrFromAddrPort(dst)
			if !g.admit(dst, binding(g)) || !g.admit(dst, binding(g)) || g.checks != 2 {
				t.Fatal("same endpoint retry")
			}
			if g.admit(alt, []byte{22, 0}) || g.revoked {
				t.Fatal("unauthenticated noise")
			}
			if _, err := g.WriteTo(binding(g), net.UDPAddrFromAddrPort(alt)); err == nil {
				t.Fatal("unexpected destination")
			}
			rtp := make([]byte, 32)
			rtp[0], rtp[1] = 128, 224
			// A media timestamp may happen to equal the STUN magic cookie.
			copy(rtp[4:8], []byte{0x21, 0x12, 0xa4, 0x42})
			if _, err := g.WriteTo(rtp, to); err == nil || out.writes != 0 {
				t.Fatal("premature media")
			}
			if stage == "wrong-confirm" {
				if g.confirm(alt.Port()) {
					t.Fatal("receiver mismatch")
				}
			} else {
				if stage != "before-confirm" {
					if !g.confirm(dst.Port()) {
						t.Fatal("valid port")
					}
					if _, err := g.WriteTo(rtp, to); err != nil || out.writes != 1 {
						t.Fatal("no wire delivery")
					}
				}
				if stage == "revoke" {
					g.revoke()
				} else if g.admit(alt, binding(g)) || !g.conflict {
					t.Fatal("second authenticated endpoint")
				}
			}
			if !g.revoked || g.socket.peer.Load() != nil || g.admit(dst, binding(g)) || g.confirm(dst.Port()) {
				t.Fatal("revival")
			}
			before := out.writes
			if _, err := g.WriteTo(rtp, to); err == nil || out.writes != before {
				t.Fatal("late media")
			}
		})
	}
}

func TestGuardedMarkerReceipt(t *testing.T) {
	g, dst, out := fixture(t)
	if !g.socket.masked.Load().admit(dst, binding(g)) {
		t.Fatal("policy did not authenticate the endpoint")
	}
	packet := []byte{128, 224, 0, 7, 0xff, 0, 0, 1, 0, 0, 0, 0}
	write := func() (*receipt, error) {
		r := &receipt{seq: 7, marker: true}
		g.socket.pending.Store(r)
		_, err := g.socket.WriteTo(packet, net.UDPAddrFromAddrPort(dst))
		return r, err
	}
	if r, err := write(); err == nil || r.sent || out.writes != 0 || !g.confirm(dst.Port()) {
		t.Fatal("unconfirmed marker reached the wire or blocked confirmation")
	}
	if r, err := write(); err != nil || !r.sent || r.timestamp != 0xff000001 || out.writes != 1 || g.packets != 1 {
		t.Fatal("expected a single confirmed marker with its unsigned wire timestamp")
	}
	g.revoke()
	if r, err := write(); err == nil || r.sent || out.writes != 1 || g.packets != 1 {
		t.Fatal("revoked marker reached the wire")
	}
}

// Bind a real Pion track to a memory writer. This exercises the fixture's
// samples, production packetizer, marker clock and pipe format without ICE.
type memoryTrack struct {
	webrtc.TrackLocalContext
	codec  webrtc.RTPCodecCapability
	socket *guardedSocket
	to     net.Addr
	stamps []uint32
}

func (m *memoryTrack) CodecParameters() []webrtc.RTPCodecParameters {
	return []webrtc.RTPCodecParameters{{RTPCodecCapability: m.codec, PayloadType: 96}}
}

func (m *memoryTrack) SSRC() webrtc.SSRC                       { return 1 }
func (m *memoryTrack) SSRCRetransmission() webrtc.SSRC         { return 0 }
func (m *memoryTrack) SSRCForwardErrorCorrection() webrtc.SSRC { return 0 }
func (m *memoryTrack) ID() string                              { return "memory" }
func (m *memoryTrack) WriteStream() webrtc.TrackLocalWriter   { return m }
func (m *memoryTrack) Write(b []byte) (int, error)            { return m.socket.WriteTo(b, m.to) }

func (m *memoryTrack) WriteRTP(header *rtp.Header, payload []byte) (int, error) {
	b, err := (&rtp.Packet{Header: *header, Payload: payload}).Marshal()
	if err != nil {
		return 0, err
	}
	n, err := m.Write(b)
	if err == nil && n == len(b) && header.Marker {
		m.stamps = append(m.stamps, header.Timestamp)
	}
	return n, err
}

func TestSyntheticMarkerLines(t *testing.T) {
	g, dst, out := fixture(t)
	if !g.admit(dst, binding(g)) || !g.confirm(dst.Port()) {
		t.Fatal("memory endpoint not confirmed")
	}
	// Only the in-memory track has no ICE/DTLS state. Keep the gate's actual
	// destination, withdrawal and wire checks for every fragment.
	g.socket.masked.Load().ready = func() bool { return g.confirmed && !g.revoked }
	m := &memoryTrack{socket: g.socket, to: net.UDPAddrFromAddrPort(dst),
		codec: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeH264, ClockRate: 90000, SDPFmtpLine: fmtp}}
	track, err := webrtc.NewTrackLocalStaticRTP(m.codec, "video", "observation")
	if err != nil {
		t.Fatal("track creation")
	}
	if _, err := track.Bind(m); err != nil {
		t.Fatal("track binding")
	}
	s := session{socket: g.socket, track: track}
	var previous int64
	for i, name := range []string{"black", "bright"} {
		marker, ok := s.send(sample(name), int64(i)*125000, i == 0)
		if !ok || len(m.stamps) != i+1 || marker.timestamp != m.stamps[i] || marker.writtenAt <= previous ||
			markerLine(marker, previous) != strconv.FormatUint(uint64(m.stamps[i]), 10) || markerLine(marker, marker.writtenAt) != "" {
			t.Fatal("invalid frame marker or text receipt")
		}
		previous = marker.writtenAt
	}
	if m.stamps[1]-m.stamps[0] != 11250 || g.packets != out.writes || g.packets <= len(m.stamps) {
		t.Fatal("expected 125 ms at 90 kHz and one marker per fragmented sample")
	}
}

func TestSelectedPair(t *testing.T) {
	g, dst, _ := fixture(t)
	if !g.admit(dst, binding(g)) {
		t.Fatal("authentication")
	}
	candidate := func(addr netip.AddrPort, kind webrtc.ICECandidateType) *webrtc.ICECandidate {
		return &webrtc.ICECandidate{Address: addr.Addr().String(), Port: addr.Port(), Component: 1, Protocol: webrtc.ICEProtocolUDP, Typ: kind}
	}
	pair := webrtc.NewICECandidatePair(candidate(g.socket.local, webrtc.ICECandidateTypeHost), candidate(dst, webrtc.ICECandidateTypePrflx))
	if !g.socket.selected(pair) || g.socket.selected(nil) {
		t.Fatal("pair")
	}
	for _, c := range []*webrtc.ICECandidate{pair.Local, pair.Remote} {
		original := *c
		for _, change := range []func(){func() { c.Port++ }, func() { c.Address = "10.0.0.4" }, func() { c.Component = 2 },
			func() { c.Protocol = webrtc.ICEProtocolTCP }, func() { c.Typ = webrtc.ICECandidateTypeRelay }, func() { c.RelatedPort = 9 }} {
			change()
			if g.socket.selected(pair) {
				t.Fatal("pair drift")
			}
			*c = original
		}
	}
	pair.Remote.Typ = webrtc.ICECandidateTypeHost
	if g.socket.selected(pair) {
		t.Fatal("signalled host accepted")
	}
}

func TestOpaqueAnswer(t *testing.T) {
	g, _, _ := fixture(t)
	raw := strings.Join([]string{"v=0", "o=- 1 2 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE 0",
		"m=video 9 UDP/TLS/RTP/SAVPF 96", "c=IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 0.0.0.0", "a=mid:0",
		"a=ice-ufrag:test", "a=ice-pwd:" + strings.Repeat("x", 24), "a=fingerprint:sha-256 " + strings.Repeat("00:", 31) + "00",
		"a=setup:active", "a=recvonly", "a=rtcp-mux", "a=rtpmap:96 H264/90000", "a=fmtp:96 " + fmtp, ""}, "\r\n")
	if !opaqueAnswer(raw, g.expected) {
		t.Fatal("valid opaque answer")
	}
	if _, ok := endpoint(raw, g.expected, false); ok {
		t.Fatal("production validator must still reject empty candidates")
	}
	for name, mod := range map[string][2]string{
		"host":      {"a=mid:0", "a=mid:0\r\na=candidate:1 1 udp 123 10.0.0.2 51000 typ host"},
		"mdns":      {"a=mid:0", "a=mid:0\r\na=candidate:1 1 udp 123 opaque.local 51000 typ host"},
		"extra":     {"a=mid:0", "a=mid:0\r\na=remote-candidates:1 10.0.0.2 51000"},
		"duplicate": {"a=mid:0", "a=mid:0\r\na=ice-ufrag:test"}, "weak-fp": {"sha-256", "sha-1"},
		"port": {"video 9", "video 51000"}, "routable": {"c=IN IP4 0.0.0.0", "c=IN IP4 10.0.0.2"},
		"audio": {"a=mid:0", "a=mid:0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111"}, "sender": {"recvonly", "sendrecv"},
		"data": {"a=mid:0", "a=mid:0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel"},
		"vp8":  {"H264", "VP8"}, "high-profile": {"42e01f", "64001f"}, "setup": {"setup:active", "setup:passive"},
		"end-of-candidates": {"a=mid:0", "a=mid:0\r\na=end-of-candidates"},
		"rtcp-address":      {"a=rtcp:9 IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 10.0.0.2"},
		"missing-group":     {"a=group:BUNDLE 0\r\n", ""},
	} {
		t.Run(name, func(t *testing.T) {
			if opaqueAnswer(strings.Replace(raw, mod[0], mod[1], 1), g.expected) {
				t.Fatal("unexpected answer")
			}
		})
	}
}
