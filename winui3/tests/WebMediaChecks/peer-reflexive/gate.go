// Test-only packet filter installed through the production guardedSocket.
package main

import (
	"crypto/sha256"
	"encoding/binary"
	"fmt"
	"net"
	"net/netip"
	"strings"
	"sync"
	"time"

	"github.com/pion/stun/v4"
	"github.com/pion/webrtc/v4"
)

type identity struct{ ufrag, password, fingerprint string }

// Only called on validated single-media descriptions with unique fields.
func credentials(sdp string) (id identity) {
	for _, line := range strings.Split(sdp, "\r\n") {
		switch {
		case strings.HasPrefix(line, "a=ice-ufrag:"):
			id.ufrag = strings.TrimPrefix(line, "a=ice-ufrag:")
		case strings.HasPrefix(line, "a=ice-pwd:"):
			id.password = strings.TrimPrefix(line, "a=ice-pwd:")
		case strings.HasPrefix(line, "a=fingerprint:sha-256 "):
			id.fingerprint = strings.ToLower(strings.TrimPrefix(line, "a=fingerprint:sha-256 "))
		}
	}
	return id
}

func (id identity) matches(p webrtc.ICEParameters) bool {
	return !p.ICELite && id.ufrag == p.UsernameFragment && id.password == p.Password
}

func (id identity) certificate(cert []byte) bool {
	return len(cert) != 0 && fmt.Sprintf("% x", sha256.Sum256(cert)) == strings.ReplaceAll(id.fingerprint, ":", " ")
}

func authenticatedCheck(raw []byte, local, remote identity) bool {
	if !stun.IsMessage(raw) || binary.BigEndian.Uint16(raw) != 1 || len(raw) > 1500 || len(raw) != 20+int(binary.BigEndian.Uint16(raw[2:])) {
		return false
	}
	var msg stun.Message
	if stun.Decode(raw, &msg) != nil || msg.Type != stun.BindingRequest {
		return false
	}
	a := msg.Attributes
	n := len(a)
	if n < 5 || a[n-2].Type != stun.AttrMessageIntegrity || a[n-2].Length != 20 ||
		a[n-1].Type != stun.AttrFingerprint || a[n-1].Length != 4 {
		return false
	}
	seen := map[stun.AttrType]bool{}
	for _, attr := range a {
		if seen[attr.Type] {
			return false
		}
		seen[attr.Type] = true
		switch attr.Type {
		case stun.AttrICEControlling, stun.AttrUseCandidate:
			return false
		case stun.AttrICEControlled:
			if attr.Length != 8 {
				return false
			}
		case stun.AttrPriority:
			if attr.Length != 4 || binary.BigEndian.Uint32(attr.Value) == 0 {
				return false
			}
		}
	}
	name, err := msg.Get(stun.AttrUsername)
	return err == nil && string(name) == local.ufrag+":"+remote.ufrag &&
		seen[stun.AttrICEControlled] && seen[stun.AttrPriority] && stun.Fingerprint.Check(&msg) == nil &&
		stun.NewShortTermIntegrity(local.password).Check(&msg) == nil
}

// Fail on an unowned address, multiple owners, or changes of interface.
func owner(ip netip.Addr) int {
	all, err := net.Interfaces()
	if err != nil || !ip.Is4() || !ip.IsPrivate() {
		return 0
	}
	index := 0
	for _, nic := range all {
		if nic.Flags&net.FlagUp == 0 || nic.Flags&net.FlagLoopback != 0 {
			continue
		}
		addrs, err := nic.Addrs()
		if err != nil {
			return 0
		}
		for _, a := range addrs {
			if p, ok := a.(*net.IPNet); ok && p.IP.Equal(ip.AsSlice()) {
				if index != 0 {
					return 0
				}
				index = nic.Index
			}
		}
	}
	return index
}

type gate struct {
	socket                    *guardedSocket
	expected                  netip.Addr
	index                     int
	mu                        sync.Mutex
	local, remote             identity
	armed, confirmed, revoked bool
	checks, packets           int
	conflict                  bool
	stop                      chan struct{}
}

// Publish the filter before disclosing the offer. The mux may already be
// reading, so leave the socket's underlying PacketConn untouched.
func (g *gate) attach(s *session) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.revoked || g.socket != nil || s.socket.peer.Load() != nil {
		return false
	}
	g.socket = s.socket
	return s.socket.masked.CompareAndSwap(nil, &maskedPolicy{
		admit: g.admit, writeTo: g.WriteTo, ready: func() bool { return g.verified(s, true) },
	})
}

func opaqueAnswer(raw string, ip netip.Addr) bool {
	return maskedAnswer(raw, ip) && !strings.Contains(strings.ToLower(raw), ".local")
}

func (g *gate) arm(offer, answer string) bool {
	if !opaqueAnswer(answer, g.expected) {
		return false
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.armed || g.revoked {
		return false
	}
	g.local, g.remote = credentials(offer), credentials(answer)
	if g.local.ufrag == g.remote.ufrag || g.local.password == g.remote.password || g.local.fingerprint == g.remote.fingerprint {
		return false
	}
	g.armed = true
	return true
}

func (g *gate) revokeLocked() {
	if !g.revoked {
		g.revoked = true
		if g.socket != nil { // An offer can fail before attach.
			g.socket.peer.Store(nil)
		}
		close(g.stop)
	}
}

func (g *gate) revoke() {
	g.mu.Lock()
	defer g.mu.Unlock()
	g.revokeLocked()
}

func (g *gate) admit(src netip.AddrPort, packet []byte) bool {
	if src.Addr() != g.expected || src.Port() == 0 || src == g.socket.local {
		return false
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	if !g.armed || g.revoked {
		return false
	}
	pinned := g.socket.peer.Load()
	if authenticatedCheck(packet, g.local, g.remote) {
		if pinned != nil && *pinned != src {
			// Keep looking for ambiguity even after nomination and first frame.
			g.conflict = true
			g.revokeLocked()
			return false
		}
		if pinned == nil {
			g.socket.peer.Store(&src)
		}
		g.checks++
		return true
	}
	// Pion authenticates responses and checks their pending transaction IDs.
	if pinned == nil || *pinned != src || len(packet) < 2 {
		return false
	}
	if packet[0] < 4 && stun.IsMessage(packet) {
		return binary.BigEndian.Uint16(packet) == 0x0101
	}
	return packet[0] >= 20 && packet[0] <= 63 || (g.confirmed && packet[0]>>6 == 2 && packet[1] >= 192 && packet[1] <= 223)
}

func (g *gate) WriteTo(b []byte, a net.Addr) (int, error) {
	g.mu.Lock()
	defer g.mu.Unlock()
	if !g.armed || g.revoked || !g.socket.allowed(a) || len(b) < 2 {
		return 0, net.ErrClosed
	}
	if !(b[0] < 4 && stun.IsMessage(b)) && !(b[0] >= 20 && b[0] <= 63) {
		if !g.confirmed || b[0]>>6 != 2 {
			return 0, net.ErrClosed
		}
		if b[1]&127 != 96 && (b[1] < 192 || b[1] > 223) {
			return 0, net.ErrClosed
		}
	}
	n, err := g.socket.PacketConn.WriteTo(b, a)
	if err == nil && n == len(b) && b[0]>>6 == 2 && b[1]&127 == 96 {
		g.packets++
	}
	return n, err
}

func (g *gate) verified(s *session, requireConfirmation bool) bool {
	state := s.ice.State()
	if s.ice.Role() != webrtc.ICERoleControlling || (state != webrtc.ICETransportStateConnected && state != webrtc.ICETransportStateCompleted) ||
		!s.connectedPair() || g.index == 0 || owner(g.socket.local.Addr()) != g.index {
		return false
	}
	senders := s.pc.GetSenders()
	if len(senders) != 1 || senders[0].Track() != s.track {
		return false
	}
	dtls := senders[0].Transport()
	if dtls == nil || dtls.State() != webrtc.DTLSTransportStateConnected || dtls.ICETransport() != s.ice {
		return false
	}
	local, e1 := s.ice.GetLocalParameters()
	remote, e2 := s.ice.GetRemoteParameters()
	params, e3 := dtls.GetLocalParameters()
	cert := dtls.GetRemoteCertificate()
	if e1 != nil || e2 != nil || e3 != nil || len(cert) == 0 || len(params.Fingerprints) != 1 {
		return false
	}
	fp := params.Fingerprints[0]
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.armed && !g.revoked && (!requireConfirmation || g.confirmed) && g.checks > 0 &&
		g.local.matches(local) && g.remote.matches(remote) &&
		fp.Algorithm == "sha-256" && strings.EqualFold(fp.Value, g.local.fingerprint) &&
		g.remote.certificate(cert)
}

func (g *gate) negotiate(s *session, offer, answer string) bool {
	if !g.arm(offer, answer) || s.pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: answer}) != nil {
		return false
	}
	select {
	case <-s.connected:
		return g.verified(s, false)
	case <-g.stop:
		return false
	case <-time.After(7 * time.Second):
		return false
	}
}

func (g *gate) confirm(port uint16) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	p := g.socket.peer.Load()
	if !g.armed || g.revoked || g.confirmed || p == nil || port != p.Port() || g.packets != 0 {
		g.revokeLocked()
		return false
	}
	g.confirmed = true
	return true
}
