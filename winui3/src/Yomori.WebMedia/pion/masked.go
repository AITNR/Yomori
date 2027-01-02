package main

import (
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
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
	sum := sha256.Sum256(cert)
	return len(cert) != 0 && hex.EncodeToString(sum[:]) == strings.ReplaceAll(id.fingerprint, ":", "")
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

// Created once per valid masked answer, before Pion sees that answer. The
// first authenticated request pins the peer for handshake traffic only.
type gate struct {
	socket             *guardedSocket
	expected           netip.Addr
	index              int
	local, remote      identity
	mu                 sync.Mutex
	confirmed, revoked bool
	stop               chan struct{}
}

func (g *gate) revokeLocked() {
	if !g.revoked {
		g.revoked = true
		g.socket.peer.Store(nil)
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
	if g.revoked {
		return false
	}
	pinned := g.socket.peer.Load()
	if authenticatedCheck(packet, g.local, g.remote) {
		if pinned != nil && *pinned != src {
			// Keep looking for ambiguity even after nomination and first frame.
			g.revokeLocked()
			return false
		}
		if pinned == nil {
			g.socket.peer.Store(&src)
		}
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
	if g.revoked || !g.socket.allowed(a) || len(b) < 2 {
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
	return g.socket.PacketConn.WriteTo(b, a)
}

// GetSelectedCandidatePair requires a nominated pair. The controlling Pion
// agent verifies the remote password and pending transaction on the reverse
// check. Re-read both ICE identities and both DTLS fingerprints as well.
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
	return !g.revoked && (!requireConfirmation || g.confirmed) && g.local.matches(local) && g.remote.matches(remote) &&
		fp.Algorithm == "sha-256" && strings.EqualFold(fp.Value, g.local.fingerprint) &&
		g.remote.certificate(cert)
}

func (s *session) prepareMasked(offer, answer string, peer netip.Addr, index int) *gate {
	if index == 0 || owner(s.socket.local.Addr()) != index || !maskedAnswer(answer, peer) || s.socket.peer.Load() != nil {
		return nil
	}
	g := &gate{socket: s.socket, expected: peer, index: index, local: credentials(offer), remote: credentials(answer), stop: make(chan struct{})}
	policy := &maskedPolicy{admit: g.admit, writeTo: g.WriteTo, ready: func() bool { return g.verified(s, true) }}
	if g.local.ufrag == g.remote.ufrag || g.local.password == g.remote.password || g.local.fingerprint == g.remote.fingerprint ||
		!s.socket.masked.CompareAndSwap(nil, policy) {
		return nil
	}
	if s.pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: answer}) == nil {
		select {
		case <-s.connected:
			if g.verified(s, false) {
				return g
			}
		case <-g.stop:
		case <-time.After(7 * time.Second):
		}
	}
	g.revoke()
	return nil
}

// Keep checking the transport even when the owner is waiting for confirmation
// or between frames. A second authenticated port wakes this loop immediately.
func (g *gate) monitor(s *session, abort func()) {
	ticker := time.NewTicker(100 * time.Millisecond)
	defer ticker.Stop()
	for {
		select {
		case <-g.stop:
		case <-ticker.C:
			if g.verified(s, false) {
				continue
			}
			g.revoke()
		}
		abort()
		return
	}
}

func (g *gate) confirm(port uint16) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	p := g.socket.peer.Load()
	if g.revoked || g.confirmed || p == nil || port != p.Port() {
		g.revokeLocked()
		return false
	}
	g.confirmed = true
	return true
}
