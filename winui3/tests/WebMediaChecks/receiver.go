// Independent receive-only peer for WebMediaChecks. Uses only the same local
// interface as the sender. Reports decrypted RTP headers and reconstructed NALs.
package main

import (
	"crypto/sha256"
	"encoding/binary"
	"io"
	"net"
	"os"
	"strings"
	"time"

	"github.com/pion/ice/v4"
	"github.com/pion/interceptor"
	"github.com/pion/logging"
	"github.com/pion/rtp/codecs"
	"github.com/pion/webrtc/v4"
)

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
	settings.SetICEUDPMux(ice.NewUDPMuxDefault(ice.UDPMuxParams{UDPConn: socket, Logger: logs.NewLogger("mux")}))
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
	pc.OnTrack(func(track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver) {
		check(track.Codec().MimeType == webrtc.MimeTypeH264)
		pair, err := receiver.Transport().ICETransport().GetSelectedCandidatePair()
		check(err == nil && pair != nil)
		for _, c := range []*webrtc.ICECandidate{pair.Local, pair.Remote} {
			check(c.Typ == webrtc.ICECandidateTypeHost && c.Protocol == webrtc.ICEProtocolUDP && c.Address == ip.String() && c.Component == 1)
		}
		var ts, packets uint32
		var previous uint16
		var started bool
		var h264 codecs.H264Packet
		hash := sha256.New()
		for {
			packet, _, err := track.ReadRTP()
			if err != nil {
				return
			}
			check(packet.PayloadType == 96 && (!started || packet.SequenceNumber == previous+1))
			previous, started = packet.SequenceNumber, true
			if packets == 0 {
				ts = packet.Timestamp
			}
			check(ts == packet.Timestamp)
			nals, err := h264.Unmarshal(packet.Payload)
			check(err == nil)
			hash.Write(nals)
			packets++
			if packet.Marker {
				write(ts)
				write(packets)
				_, err = os.Stdout.Write(hash.Sum(nil))
				check(err == nil)
				packets = 0
				hash.Reset()
			}
		}
	})
	check(pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeOffer, SDP: string(offer)}) == nil)
	desc, err := pc.CreateAnswer(nil)
	check(err == nil)
	done := webrtc.GatheringCompletePromise(pc)
	check(pc.SetLocalDescription(desc) == nil)
	<-done
	var lines []string
	for _, line := range strings.Split(pc.LocalDescription().SDP, "\r\n") {
		if strings.HasPrefix(line, "a=candidate:") && strings.Fields(line)[1] == "2" {
			continue
		}
		lines = append(lines, line)
	}
	answer := strings.Join(lines, "\r\n")
	write(uint32(len(answer)))
	_, err = io.WriteString(os.Stdout, answer)
	check(err == nil)
	os.Stdin.Read(input[:1])
}
