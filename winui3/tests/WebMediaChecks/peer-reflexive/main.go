// Anonymous pipes only. Same-machine fixture, no command line addresses or
// arbitrary frames. The browser never supplies the HTTPS peer IP.
package main

import (
	"bufio"
	"compress/gzip"
	"encoding/json"
	"fmt"
	"io"
	"net/netip"
	"os"
	"strconv"
	"strings"
	"time"
)

func sample(name string) []byte {
	f, err := os.Open("fixtures/" + name + ".gz")
	if err != nil {
		return nil
	}
	defer f.Close()
	r, err := gzip.NewReader(f)
	if err != nil {
		return nil
	}
	defer r.Close()
	b, err := io.ReadAll(io.LimitReader(r, maxFrame+1))
	if err != nil {
		return nil
	}
	return b
}

// This fixture's text pipe carries only the unsigned RTP timestamp. The
// marker clock is local evidence and must never become browser feedback.
func markerLine(marker markerReceipt, lastWrittenAt int64) string {
	if marker.writtenAt <= lastWrittenAt {
		return ""
	}
	return strconv.FormatUint(uint64(marker.timestamp), 10)
}

func main() {
	time.AfterFunc(25*time.Second, func() { os.Exit(2) })
	lines := make(chan string)
	closed := make(chan struct{})
	go func() {
		defer close(lines)
		defer close(closed)
		scan := bufio.NewScanner(os.Stdin)
		for scan.Scan() {
			if scan.Text() == "stop" {
				return
			}
			lines <- scan.Text()
		}
	}()
	ip, err := netip.ParseAddr(<-lines)
	index := owner(ip)
	if err != nil || index == 0 {
		return
	}
	g := &gate{expected: ip, index: index, stop: make(chan struct{})}
	var s session
	offer := s.offer(ip, ip, g.revoke)
	if offer == "" {
		return
	}
	defer func() { g.revoke(); _ = s.socket.Close(); _ = s.pc.Close() }()
	if !g.attach(&s) {
		return
	}
	// EOF/stop is an independent withdrawal even during DTLS or a burst of RTP.
	go func() { <-closed; g.revoke() }()
	out := json.NewEncoder(os.Stdout)
	if out.Encode(map[string]string{"type": "offer", "peerAddress": ip.String(), "offerSdp": offer}) != nil {
		return
	}
	var answer string
	if json.Unmarshal([]byte(<-lines), &answer) != nil || !g.negotiate(&s, offer, answer) {
		g.revoke()
		dtls := s.pc.GetSenders()[0].Transport()
		cert := dtls.GetRemoteCertificate()
		fmt.Println("denied", g.checks, g.packets, g.conflict, dtls.State(), len(cert) != 0 && !g.remote.certificate(cert))
		return
	}
	// No video until the trusted receiver independently reports its actual
	// selected port over the same intercepted WSS. Never use it for discovery.
	fmt.Println("verify")
	ticker := time.NewTicker(100 * time.Millisecond)
	defer ticker.Stop()
	frames := 0
	defer func() {
		g.revoke()
		fmt.Println("stopped", g.checks, g.packets, frames)
	}()
	live := false
	var lastWrittenAt int64
	for {
		select {
		case <-g.stop:
			return
		case <-ticker.C:
			if !g.verified(&s, live) {
				return
			}
		case line, ok := <-lines:
			if !ok {
				return
			}
			if !g.verified(&s, live) {
				return
			}
			if !live {
				if !strings.HasPrefix(line, "confirm ") || !g.confirm(portOf(strings.TrimPrefix(line, "confirm "))) {
					g.revoke()
					fmt.Println("denied", g.checks, g.packets)
					return
				}
				live = true
				fmt.Println("ready")
				continue
			}
			if line != "send" || frames >= 80 {
				return
			}
			key := frames%2 == 0
			name := "bright"
			if key {
				name = "black"
			}
			marker, ok := s.send(sample(name), int64(frames)*125000, key)
			report := markerLine(marker, lastWrittenAt)
			if !ok || report == "" || !s.ready() {
				return
			}
			lastWrittenAt = marker.writtenAt
			frames++
			fmt.Println(report)
		}
	}
}
