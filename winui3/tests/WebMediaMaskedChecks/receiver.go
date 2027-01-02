// Synthetic same-machine receiver. Count both SRTP and SRTCP below the mux,
// independently of the sender and of successful decryption.
package main

import (
	"encoding/binary"
	"io"
	"net"
	"os"
	"strings"
	"sync/atomic"
	"time"

	"github.com/pion/ice/v4"
	"github.com/pion/interceptor"
	"github.com/pion/logging"

	"github.com/pion/webrtc/v4"
)

type counter struct {
	net.PacketConn
	packets atomic.Uint32
}

func (c *counter) ReadFrom(b []byte) (int, net.Addr, error) {
	n, addr, err := c.PacketConn.ReadFrom(b)
	if n >= 2 && b[0]>>6 == 2 {
		c.packets.Add(1)
	}
	return n, addr, err
}

func check(ok bool) {
	if !ok {
		os.Exit(1)
	}
}
func write(n uint32) { check(binary.Write(os.Stdout, binary.LittleEndian, n) == nil) }

func main() {
	time.AfterFunc(25*time.Second, func() { os.Exit(1) })
	input := make([]byte, 8)
	_, err := io.ReadFull(os.Stdin, input)
	check(err == nil)
	ip := net.IP(input[:4])
	length := binary.LittleEndian.Uint32(input[4:])
	check(ip.IsPrivate() && length > 0 && length <= 32768)
	offer := make([]byte, length)
	_, err = io.ReadFull(os.Stdin, offer)
	check(err == nil)
	count := 0
	for _, line := range strings.Split(string(offer), "\r\n") {
		if strings.HasPrefix(line, "a=candidate:") {
			fields := strings.Fields(line)
			check(len(fields) >= 8 && fields[4] == ip.String() && fields[7] == "host" && strings.EqualFold(fields[2], "udp"))
			count++
		}
	}
	check(count == 1)
	socket, err := net.ListenUDP("udp4", &net.UDPAddr{IP: ip})
	check(err == nil)
	defer socket.Close()
	check(socket.SetReadBuffer(2<<20) == nil)
	logs := &logging.DefaultLoggerFactory{Writer: io.Discard, DefaultLogLevel: logging.LogLevelDisabled}
	settings := webrtc.SettingEngine{LoggerFactory: logs}
	wire := &counter{PacketConn: socket}
	check(settings.SetAnsweringDTLSRole(webrtc.DTLSRoleClient) == nil)
	settings.SetIPFilter(func(other net.IP) bool { return ip.Equal(other) })
	settings.SetICEUDPMux(ice.NewUDPMuxDefault(ice.UDPMuxParams{UDPConn: wire, Logger: logs.NewLogger("mux")}))
	settings.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	settings.SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4})
	settings.SetRemoteIPFilter(func(other net.IP) bool { return ip.Equal(other) })
	media := &webrtc.MediaEngine{}
	check(media.RegisterCodec(webrtc.RTPCodecParameters{PayloadType: 96, RTPCodecCapability: webrtc.RTPCodecCapability{
		MimeType: webrtc.MimeTypeH264, ClockRate: 90000, SDPFmtpLine: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
	}}, webrtc.RTPCodecTypeVideo) == nil)
	pc, err := webrtc.NewAPI(webrtc.WithSettingEngine(settings), webrtc.WithMediaEngine(media), webrtc.WithInterceptorRegistry(&interceptor.Registry{})).NewPeerConnection(webrtc.Configuration{})
	check(err == nil)
	defer pc.Close()
	stamps := make(chan uint32, 2)
	pc.OnTrack(func(track *webrtc.TrackRemote, _ *webrtc.RTPReceiver) {
		for {
			packet, _, err := track.ReadRTP()
			if err != nil {
				return
			}
			check(packet.PayloadType == 96)
			if packet.Marker {
				stamps <- packet.Timestamp
			}
		}
	})
	check(pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeOffer, SDP: string(offer)}) == nil)
	answer, err := pc.CreateAnswer(nil)
	check(err == nil && pc.SetLocalDescription(answer) == nil)
	// Model Chromium's pre-gathering SDP. Keep Pion's actual credentials and
	// put the unmodified fingerprint on the sole video section.
	var lines []string
	var fingerprint string
	for _, line := range strings.Split(answer.SDP, "\r\n") {
		switch {
		case strings.HasPrefix(line, "o=- "):
			line = "o=- 1 2 IN IP4 127.0.0.1"
		case strings.HasPrefix(line, "a=msid-semantic:"):
			line = "a=msid-semantic: WMS"
		case strings.HasPrefix(line, "a=fingerprint:"):
			fingerprint = line
			continue
		case strings.HasPrefix(line, "a=setup:"):
			check(fingerprint != "")
			lines = append(lines, fingerprint)
		}
		lines = append(lines, line)
	}
	raw := strings.Join(lines, "\r\n")
	check(!strings.Contains(raw, "a=candidate:"))
	write(uint32(len(raw)))
	_, err = io.WriteString(os.Stdout, raw)
	check(err == nil)
	var command [1]byte
	for {
		if _, err = io.ReadFull(os.Stdin, command[:]); err != nil {
			return
		}
		switch command[0] {
		case 'p':
			// Report only the independently selected local host port, never
			// the pre-gathering socket or a port parsed from the sender's offer.
			transport := pc.GetReceivers()[0].Transport()
			pair, err := transport.ICETransport().GetSelectedCandidatePair()
			check(err == nil && pair != nil && transport.State() == webrtc.DTLSTransportStateConnected)
			for _, c := range []*webrtc.ICECandidate{pair.Local, pair.Remote} {
				check(c.Typ == webrtc.ICECandidateTypeHost && c.Address == ip.String() && c.Protocol == webrtc.ICEProtocolUDP && c.Component == 1)
			}
			write(uint32(pair.Local.Port))
		case 's':
			write(<-stamps)
		case 'n':
			write(wire.packets.Load())
		default:
			return
		}
	}
}
