package main

import (
	"errors"
	"net"
	"net/netip"
	"strings"
	"testing"

	"github.com/pion/webrtc/v4"
)

func TestAnswerPolicy(t *testing.T) {
	ip := netip.MustParseAddr("192.168.1.4")
	candidate := "a=candidate:1 1 UDP 123 192.168.1.4 51515 typ host"
	sample := strings.Join([]string{
		"v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", "a=group:BUNDLE 0", "a=cryptex",
		"m=video 9 UDP/TLS/RTP/SAVPF 96", "c=IN IP4 0.0.0.0", "a=mid:0", "a=recvonly", "a=rtcp-mux",
		"a=ice-ufrag:test", "a=ice-pwd:" + strings.Repeat("x", 24), "a=setup:active",
		"a=fingerprint:sha-256 " + strings.Repeat("00:", 31) + "00", "a=rtpmap:96 H264/90000", "a=fmtp:96 " + fmtp,
		candidate, "a=end-of-candidates", "",
	}, "\r\n")
	if addr, ok := endpoint(sample, ip, false); !ok || addr.Port() != 51515 {
		t.Fatal("valid answer rejected")
	}
	for name, change := range map[string][2]string{
		"duplicate cryptex": {"a=cryptex", "a=cryptex\r\na=cryptex"}, "valued cryptex": {"a=cryptex", "a=cryptex:1"},
		"empty value": {"a=cryptex", "a=cryptex:"}, "duplicate candidate": {candidate, candidate + "\r\n" + candidate},
		"prflx": {"typ host", "typ prflx"}, "srflx": {"typ host", "typ srflx"}, "relay": {"typ host", "typ relay"},
		"tcp": {"1 UDP 123", "1 TCP 123"}, "wrong component": {"1 UDP 123", "2 UDP 123"}, "zero port": {"51515", "0"},
		"dns": {"192.168.1.4", "name.local"}, "other host": {"192.168.1.4", "192.168.1.5"}, "missing": {candidate + "\r\n", ""},
		"payload": {"H264/90000", "VP8/90000"}, "unsupported level": {"42e01f", "42e028"}, "mode": {"mode=1", "mode=0"},
		"remote send": {"recvonly", "sendrecv"}, "audio": {"a=end-of-candidates", "m=audio 9 UDP/TLS/RTP/SAVPF 111"},
		"data":        {"a=end-of-candidates", "m=application 9 UDP/DTLS/SCTP webrtc-datachannel"},
		"transport":   {"a=rtcp-mux", "a=rtcp-mux\r\na=remote-candidates:1 192.168.1.5 1234"},
		"fingerprint": {"sha-256", "sha-1"}, "mid": {"a=mid:0", "a=mid:1"}, "setup": {"setup:active", "setup:actpass"},
	} {
		t.Run(name, func(t *testing.T) {
			if _, ok := endpoint(strings.Replace(sample, change[0], change[1], 1), ip, false); ok {
				t.Fatal("invalid answer accepted")
			}
		})
	}
}

func TestSelectedPair(t *testing.T) {
	socket := guardedSocket{local: netip.MustParseAddrPort("10.0.0.1:5000")}
	peer := netip.MustParseAddrPort("10.0.0.2:5200")
	host := func(addr netip.AddrPort) *webrtc.ICECandidate {
		return &webrtc.ICECandidate{Typ: webrtc.ICECandidateTypeHost, Protocol: webrtc.ICEProtocolUDP, Component: 1, Address: addr.Addr().String(), Port: addr.Port()}
	}
	pair := webrtc.NewICECandidatePair(host(socket.local), host(peer))
	if socket.selected(pair) {
		t.Fatal("admission before answer")
	}
	socket.peer.Store(&peer)
	if !socket.selected(pair) || socket.selected(nil) {
		t.Fatal("pair validation")
	}
	for _, c := range []*webrtc.ICECandidate{pair.Local, pair.Remote} {
		initial := *c
		c.Port++
		if socket.selected(pair) {
			t.Fatal("port change")
		}
		*c = initial
		c.Typ = webrtc.ICECandidateTypePrflx
		if socket.selected(pair) {
			t.Fatal("peer-reflexive candidate")
		}
		*c = initial
		c.Protocol = webrtc.ICEProtocolTCP
		if socket.selected(pair) {
			t.Fatal("TCP switch")
		}
		*c = initial
		c.Address = "10.0.0.3"
		if socket.selected(pair) {
			t.Fatal("switched host")
		}
		*c = initial
	}
}

type fakeSocket struct {
	net.PacketConn
	writes int
}

func (f *fakeSocket) WriteTo([]byte, net.Addr) (int, error) {
	f.writes++
	return 0, errors.New("simulated write failure")
}

func TestWireReceipt(t *testing.T) {
	fake := &fakeSocket{}
	s := guardedSocket{PacketConn: fake}
	remote := netip.MustParseAddrPort("10.0.0.1:12345")
	addr := net.UDPAddrFromAddrPort(remote)
	packet := []byte{128, 224, 0, 9, 0, 1, 0, 2, 0, 0, 0, 7}
	pending := &receipt{seq: 9, marker: true}
	s.pending.Store(pending)
	if _, err := s.WriteTo(packet, addr); err == nil {
		t.Fatal("socket admitted before answer")
	}
	s.peer.Store(&remote)
	addr.Port++
	if _, err := s.WriteTo(packet, addr); err == nil || fake.writes != 0 {
		t.Fatal("port not pinned")
	}
	addr.Port--
	if _, err := s.WriteTo(packet, addr); err == nil || pending.sent || fake.writes != 1 {
		t.Fatal("failed send acknowledged")
	}
	if _, err := s.WriteTo(packet, addr); err == nil || fake.writes != 1 {
		t.Fatal("unsolicited packet")
	}
}

func TestClockWrap(t *testing.T) {
	v := stream{started: true, origin: ^uint32(0) - 49}
	if ts, ok := v.timestamp(100000, 3600, false); !ok || ts != 8950 {
		t.Fatal("wrap")
	}
	for _, us := range []int64{100000, 99999, 100001, 300000001} {
		if _, ok := v.timestamp(us, 3600, false); ok {
			t.Fatal("nonmonotonic, over-rate or expired timestamp")
		}
	}
}
