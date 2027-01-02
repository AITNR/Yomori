package main

import (
	"net"
	"net/netip"
	"strings"
	"testing"

	"github.com/pion/ice/v4"
	"github.com/pion/stun/v4"
	"github.com/pion/webrtc/v4"
)

// These cases use in-memory datagrams and a counting sink. No socket or peer.
type sink struct {
	net.PacketConn
	writes int
}

func (f *sink) WriteTo(b []byte, _ net.Addr) (int, error) { f.writes++; return len(b), nil }

func fixture() (*gate, netip.AddrPort, *sink) {
	dst := netip.MustParseAddrPort("10.0.0.2:51000")
	out := &sink{}
	g := &gate{expected: dst.Addr(), stop: make(chan struct{}),
		socket: &guardedSocket{PacketConn: out, local: netip.MustParseAddrPort("10.0.0.1:50000")},
		local:  identity{ufrag: "testLocal", password: strings.Repeat("x", 24)},
		remote: identity{ufrag: "testRemote", password: strings.Repeat("y", 24)}}
	g.socket.masked.Store(&maskedPolicy{admit: g.admit, writeTo: g.WriteTo})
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
	g, dst, out := fixture()
	valid := binding(g)
	if g.admit(g.socket.local, valid) || g.admit(netip.AddrPortFrom(dst.Addr(), 0), valid) {
		t.Fatal("own port")
	}
	if g.admit(netip.MustParseAddrPort("10.0.0.3:51000"), valid) {
		t.Fatal("different HTTPS IP")
	}
	old, _, _ := fixture()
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
			g, dst, out := fixture()
			alt := netip.AddrPortFrom(dst.Addr(), dst.Port()+1)
			to := net.UDPAddrFromAddrPort(dst)
			if !g.admit(dst, binding(g)) || !g.admit(dst, binding(g)) {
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
			for _, packet := range [][]byte{rtp, {128, 200}, {128, 201}} {
				if _, err := g.WriteTo(packet, to); err == nil || out.writes != 0 || g.admit(dst, packet) {
					t.Fatal("premature media")
				}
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
				} else if g.admit(alt, binding(g)) || !g.revoked {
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

func TestMaskedSelectedPair(t *testing.T) {
	g, dst, _ := fixture()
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

// A valid wire receipt must pass both the existing one-packet guard and
// the masked policy. A second authenticated port invalidates a pending write.
func TestMaskedReceipt(t *testing.T) {
	g, dst, out := fixture()
	if !g.admit(dst, binding(g)) {
		t.Fatal("check")
	}
	packet := []byte{128, 224, 0, 7, 0, 0, 0, 5, 0, 0, 0, 1}
	write := func() bool {
		r := &receipt{seq: 7, marker: true}
		g.socket.pending.Store(r)
		_, err := g.socket.WriteTo(packet, net.UDPAddrFromAddrPort(dst))
		return err == nil && r.sent && r.timestamp == 5
	}
	if write() || out.writes != 0 || !g.confirm(dst.Port()) || !write() || out.writes != 1 {
		t.Fatal("wire authorization")
	}
	if g.admit(netip.AddrPortFrom(dst.Addr(), dst.Port()+1), binding(g)) || write() || out.writes != 1 {
		t.Fatal("receipt after conflict")
	}
	select {
	case <-g.stop:
	default:
		t.Fatal("conflict did not stop idle worker")
	}
}

func TestMaskedAnswer(t *testing.T) {
	g, _, _ := fixture()
	raw := strings.Join([]string{"v=0", "o=- 1 2 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE 0",
		"m=video 9 UDP/TLS/RTP/SAVPF 96", "c=IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 0.0.0.0", "a=mid:0",
		"a=ice-ufrag:test", "a=ice-pwd:" + strings.Repeat("x", 24), "a=fingerprint:sha-256 " + strings.Repeat("00:", 31) + "00",
		"a=setup:active", "a=recvonly", "a=rtcp-mux", "a=rtpmap:96 H264/90000", "a=fmtp:96 " + fmtp, ""}, "\r\n")
	if !maskedAnswer(raw, g.expected) {
		t.Fatal("valid opaque answer")
	}
	if _, ok := endpoint(raw, g.expected, false); ok {
		t.Fatal("host mode must still reject empty candidates")
	}
	if maskedAnswer(strings.TrimSuffix(raw, "\r\n"), g.expected) || maskedAnswer(raw+"a=end-of-candidates\r\n", g.expected) {
		t.Fatal("incomplete or gathered answer")
	}
	if !maskedAnswer(strings.Replace(raw, "a=group", "a=extmap-allow-mixed\r\na=msid-semantic: WMS *\r\na=group", 1), g.expected) {
		t.Fatal("Chromium session attributes")
	}
	for name, mod := range map[string][2]string{
		"origin": {"127.0.0.1", "10.0.0.2"}, "missing bundle": {"a=group:BUNDLE 0\r\n", ""},
		"session id":        {"o=- 1", "o=- " + strings.Repeat("1", 21)},
		"msid":              {"a=group", "a=msid-semantic: WMS example.org\r\na=group"},
		"extmap":            {"a=group", "a=extmap-allow-mixed:1\r\na=group"},
		"ice options scope": {"a=group", "a=ice-options:trickle\r\na=group"},
		"rtcp address":      {"a=rtcp:9 IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 10.0.0.2"},
		"host":              {"a=mid:0", "a=mid:0\r\na=candidate:1 1 udp 123 10.0.0.2 51000 typ host"},
		"mdns":              {"a=mid:0", "a=mid:0\r\na=candidate:1 1 udp 123 opaque.local 51000 typ host"},
		"extra":             {"a=mid:0", "a=mid:0\r\na=remote-candidates:1 10.0.0.2 51000"},
		"duplicate":         {"a=mid:0", "a=mid:0\r\na=ice-ufrag:test"}, "weak-fp": {"sha-256", "sha-1"},
		"port": {"video 9", "video 51000"}, "routable": {"c=IN IP4 0.0.0.0", "c=IN IP4 10.0.0.2"},
		"audio": {"a=mid:0", "a=mid:0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111"}, "sender": {"recvonly", "sendrecv"},
		"data": {"a=mid:0", "a=mid:0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel"},
		"vp8":  {"H264", "VP8"}, "high-profile": {"42e01f", "64001f"}, "setup": {"setup:active", "setup:passive"},
	} {
		t.Run(name, func(t *testing.T) {
			if maskedAnswer(strings.Replace(raw, mod[0], mod[1], 1), g.expected) {
				t.Fatal("unexpected answer")
			}
		})
	}
}
