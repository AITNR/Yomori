package main

import (
	"encoding/binary"
	"io"
	"net"
	"net/netip"
	"sync/atomic"
	"time"

	"github.com/pion/ice/v4"
	"github.com/pion/interceptor"
	"github.com/pion/logging"
	"github.com/pion/webrtc/v4"
)

// The mux starts reading before the answer arrives. Publish the complete masked
// policy atomically so even a pending ReadFrom must authenticate the first check.
type maskedPolicy struct {
	admit   func(netip.AddrPort, []byte) bool
	writeTo func([]byte, net.Addr) (int, error)
	ready   func() bool
}

// The one bound socket enforces the grant during ICE and after nomination.
type guardedSocket struct {
	net.PacketConn
	local  netip.AddrPort
	peer   atomic.Pointer[netip.AddrPort]
	masked atomic.Pointer[maskedPolicy]
	// Pion has no retransmit interceptor or pacer. Only the current synchronous
	// TrackLocalStaticRTP.WriteRTP may write SRTP, and it must reach this socket.
	pending atomic.Pointer[receipt]
}

type receipt struct {
	seq       uint16
	marker    bool
	timestamp uint32
	sent      bool
}

func (s *guardedSocket) allowed(a net.Addr) bool {
	u, ok := a.(*net.UDPAddr)
	p := s.peer.Load()
	return ok && p != nil && p.Addr() == u.AddrPort().Addr().Unmap() && p.Port() == u.AddrPort().Port()
}

func (s *guardedSocket) ReadFrom(buf []byte) (int, net.Addr, error) {
	for {
		n, a, err := s.PacketConn.ReadFrom(buf)
		if err != nil {
			return n, a, err
		}
		if m := s.masked.Load(); m != nil {
			u, ok := a.(*net.UDPAddr)
			if !ok || !m.admit(netip.AddrPortFrom(u.AddrPort().Addr().Unmap(), u.AddrPort().Port()), buf[:n]) {
				continue
			}
		}
		if s.allowed(a) {
			return n, a, err
		}
	}
}

func (s *guardedSocket) WriteTo(buf []byte, a net.Addr) (int, error) {
	if !s.allowed(a) {
		return 0, net.ErrClosed
	}
	// SRTP authenticates the RTP header but leaves the timestamp visible.
	// The negotiated payload type is fixed and disjoint from STUN/DTLS/RTCP.
	var r *receipt
	if len(buf) >= 12 && buf[0]>>6 == 2 && buf[1]&127 == 96 {
		r = s.pending.Swap(nil)
		if r == nil || r.seq != binary.BigEndian.Uint16(buf[2:]) || r.marker != (buf[1]&128 != 0) {
			return 0, net.ErrClosed
		}
		r.timestamp = binary.BigEndian.Uint32(buf[4:])
	}
	write := s.PacketConn.WriteTo
	if m := s.masked.Load(); m != nil {
		write = m.writeTo
	}
	n, err := write(buf, a)
	if r != nil && err == nil && n == len(buf) {
		r.sent = true
	}
	return n, err
}

func matches(c *webrtc.ICECandidate, addr netip.AddrPort) bool {
	return matchesType(c, addr, webrtc.ICECandidateTypeHost)
}

func matchesType(c *webrtc.ICECandidate, addr netip.AddrPort, typ webrtc.ICECandidateType) bool {
	return c != nil && c.Typ == typ && c.Protocol == webrtc.ICEProtocolUDP &&
		c.Component == 1 && c.Address == addr.Addr().String() && c.Port == addr.Port() && c.RelatedAddress == "" && c.RelatedPort == 0
}

func (s *guardedSocket) selected(pair *webrtc.ICECandidatePair) bool {
	peer := s.peer.Load()
	if pair == nil || peer == nil || !matches(pair.Local, s.local) {
		return false
	}
	if s.masked.Load() != nil {
		return matchesType(pair.Remote, *peer, webrtc.ICECandidateTypePrflx)
	}
	return matches(pair.Remote, *peer)
}

type session struct {
	socket    *guardedSocket
	pc        *webrtc.PeerConnection
	ice       *webrtc.ICETransport
	track     *webrtc.TrackLocalStaticRTP
	connected chan struct{}
	video     stream
}

func (s *session) ready() bool {
	if m := s.socket.masked.Load(); m != nil {
		return m.ready()
	}
	return s.connectedPair()
}

func (s *session) connectedPair() bool {
	pair, err := s.ice.GetSelectedCandidatePair()
	return err == nil && s.socket.selected(pair) && s.pc.ConnectionState() == webrtc.PeerConnectionStateConnected
}

func (s *session) offer(local, peer netip.Addr, abort func()) string {
	if !local.Is4() || !peer.Is4() || !local.IsPrivate() || !peer.IsPrivate() {
		return ""
	}
	conn, err := net.ListenUDP("udp4", net.UDPAddrFromAddrPort(netip.AddrPortFrom(local, 0)))
	if err != nil {
		return ""
	}
	localPort := conn.LocalAddr().(*net.UDPAddr).AddrPort().Port()
	s.socket = &guardedSocket{PacketConn: conn, local: netip.AddrPortFrom(local, localPort)}
	logs := &logging.DefaultLoggerFactory{Writer: io.Discard, DefaultLogLevel: logging.LogLevelDisabled}
	engine := webrtc.SettingEngine{LoggerFactory: logs}
	engine.SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4})
	engine.SetIPFilter(func(ip net.IP) bool { return ip.Equal(local.AsSlice()) })
	engine.SetRemoteIPFilter(func(ip net.IP) bool { return ip.Equal(peer.AsSlice()) })
	engine.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	engine.SetICEUDPMux(ice.NewUDPMuxDefault(ice.UDPMuxParams{UDPConn: s.socket, Logger: logs.NewLogger("mux")}))
	engine.SetICETimeouts(3*time.Second, 6*time.Second, time.Second)
	media := &webrtc.MediaEngine{}
	codec := webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeH264, ClockRate: 90000, SDPFmtpLine: fmtp}
	if media.RegisterCodec(webrtc.RTPCodecParameters{RTPCodecCapability: codec, PayloadType: 96}, webrtc.RTPCodecTypeVideo) != nil {
		return ""
	}
	registry := &interceptor.Registry{}
	if webrtc.ConfigureRTCPReports(registry) != nil {
		return ""
	}
	api := webrtc.NewAPI(webrtc.WithMediaEngine(media), webrtc.WithSettingEngine(engine), webrtc.WithInterceptorRegistry(registry))
	s.pc, err = api.NewPeerConnection(webrtc.Configuration{})
	if err != nil {
		return ""
	}
	s.track, err = webrtc.NewTrackLocalStaticRTP(codec, "video", "observation")
	if err != nil {
		return ""
	}
	tx, err := s.pc.AddTransceiverFromTrack(s.track, webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendonly})
	if err != nil {
		return ""
	}
	s.ice = tx.Sender().Transport().ICETransport()
	s.connected = make(chan struct{}, 1)
	s.ice.OnSelectedCandidatePairChange(func(pair *webrtc.ICECandidatePair) {
		if !s.socket.selected(pair) {
			abort()
		}
	})
	s.pc.OnConnectionStateChange(func(state webrtc.PeerConnectionState) {
		switch state {
		case webrtc.PeerConnectionStateConnected:
			select {
			case s.connected <- struct{}{}:
			default:
			}
		case webrtc.PeerConnectionStateClosed, webrtc.PeerConnectionStateFailed, webrtc.PeerConnectionStateDisconnected:
			abort()
		}
	})
	s.pc.OnTrack(func(*webrtc.TrackRemote, *webrtc.RTPReceiver) { abort() })
	s.pc.OnDataChannel(func(*webrtc.DataChannel) { abort() })
	// Drain receiver reports. No NACK/RTX or network-controlled media queue.
	go func() {
		for {
			if _, _, err := tx.Sender().ReadRTCP(); err != nil {
				return
			}
		}
	}()
	offer, err := s.pc.CreateOffer(nil)
	if err != nil {
		return ""
	}
	gathered := webrtc.GatheringCompletePromise(s.pc)
	if s.pc.SetLocalDescription(offer) != nil {
		return ""
	}
	select {
	case <-gathered:
	case <-time.After(5 * time.Second):
		return ""
	}
	raw := projectOffer(s.pc.LocalDescription().SDP, s.socket.local)
	if addr, ok := endpoint(raw, local, true); !ok || addr != s.socket.local {
		return ""
	}
	return raw
}

func (s *session) accept(raw string, peer netip.Addr) bool {
	remote, ok := endpoint(raw, peer, false)
	if !ok || !s.socket.peer.CompareAndSwap(nil, &remote) {
		return false
	}
	if s.pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: raw}) != nil {
		return false
	}
	select {
	case <-s.connected:
		return s.ready()
	case <-time.After(7 * time.Second):
		return false
	}
}
