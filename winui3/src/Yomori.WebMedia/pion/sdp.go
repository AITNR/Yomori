package main

import (
	"net/netip"
	"regexp"
	"strconv"
	"strings"
)

const maxSDP = 32768
const fmtp = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"

var (
	candidateLine = regexp.MustCompile("^a=candidate:([A-Za-z0-9+/]{1,32}) ([12]) (?i:udp) ([0-9]{1,10}) ([0-9.]+) ([1-9][0-9]{0,4}) typ host(( (generation|network-id|network-cost|ufrag) [A-Za-z0-9+/]+)*)$")
	fingerprint   = regexp.MustCompile("^sha-256 ([0-9a-fA-F]{2}:){31}[0-9a-fA-F]{2}$")
	iceValue      = regexp.MustCompile("^[a-zA-Z0-9+/]{4,256}$")
	videoLine     = regexp.MustCompile("^m=video ([1-9][0-9]{0,4}) UDP/TLS/RTP/SAVPF 96$")
	maskedOrigin  = regexp.MustCompile("^v=0\r\no=- [0-9]{1,20} [0-9]{1,20} IN IP4 127[.]0[.]0[.]1\r\ns=-\r\nt=0 0\r\n")
)

func portOf(s string) uint16 {
	p, err := strconv.ParseUint(s, 10, 16)
	if err != nil {
		return 0
	}
	return uint16(p)
}

// Pion also serializes an RTCP component for muxed candidates. Only suppress
// our own component 2, and only after checking that it uses the same socket.
// Never repair or prune remote descriptions.
func projectOffer(raw string, local netip.AddrPort) string {
	var out []string
	for _, line := range strings.Split(raw, "\r\n") {
		if m := candidateLine.FindStringSubmatch(line); m != nil && m[2] == "2" {
			if m[4] != local.Addr().String() || portOf(m[5]) != local.Port() {
				return ""
			}
			continue
		}
		out = append(out, line)
	}
	return strings.Join(out, "\r\n")
}

func constrainedBaseline(s string) bool {
	seen := map[string]bool{}
	for _, part := range strings.Split(s, ";") {
		k, v, ok := strings.Cut(strings.TrimSpace(part), "=")
		if !ok || seen[k] {
			return false
		}
		seen[k] = true
		switch k {
		case "level-asymmetry-allowed", "packetization-mode":
			if v != "1" {
				return false
			}
		case "profile-level-id":
			if !strings.EqualFold(v, "42e01f") {
				return false
			}
		default:
			return false
		}
	}
	return seen["packetization-mode"] && seen["profile-level-id"]
}

// A single, complete description is checked before Pion can resolve a name or
// start connectivity checks. No arbitrary remote attribute reaches the agent.
func parseDescription(raw string, ip netip.Addr, offer, masked bool) (uint16, uint16, map[string]bool) {
	if !ip.Is4() || !ip.IsPrivate() || len(raw) > maxSDP || !strings.HasPrefix(raw, "v=0\r\n") {
		return 0, 0, nil
	}
	var port, mediaPort uint16
	attrs := make(map[string]bool)
	media := false
	for _, line := range strings.Split(strings.TrimSuffix(raw, "\r\n"), "\r\n") {
		if len(line) < 3 || line[1] != '=' {
			return 0, 0, nil
		}
		for i := range len(line) {
			if line[i] < ' ' || line[i] > '~' {
				return 0, 0, nil
			}
		}
		k, v, _ := strings.Cut(line, ":")
		if line[0] != 'a' {
			k, v = line[:2], line[2:]
		}
		if attrs[k] && !(offer && k == "a=ssrc") {
			return 0, 0, nil
		}
		attrs[k] = true
		switch k {
		case "a=cryptex":
			if line != k {
				return 0, 0, nil
			}
		case "v=", "s=", "o=", "t=", "a=msid-semantic", "a=group", "a=extmap-allow-mixed":
			if media || (k == "a=group" && v != "BUNDLE 0") {
				return 0, 0, nil
			}
			if masked && ((k == "a=extmap-allow-mixed" && line != k) ||
				(k == "a=msid-semantic" && v != " WMS" && v != " WMS *")) {
				return 0, 0, nil
			}
		case "m=":
			m := videoLine.FindStringSubmatch(line)
			if m == nil {
				return 0, 0, nil
			}
			mediaPort, media = portOf(m[1]), true
		case "c=", "a=rtcp":
			if k == "a=rtcp" {
				if !strings.HasPrefix(v, "9 ") {
					return 0, 0, nil
				}
				v = v[2:]
			}
			if !media || (v != "IN IP4 0.0.0.0" && (masked || v != "IN IP4 "+ip.String())) {
				return 0, 0, nil
			}
		case "a=fingerprint":
			if (masked && !media) || !fingerprint.MatchString(v) {
				return 0, 0, nil
			}
		case "a=ice-options":
			if (masked && !media) || (v != "trickle" && v != "trickle renomination") {
				return 0, 0, nil
			}
		default:
			if !media {
				return 0, 0, nil
			}
			switch k {
			case "a=ice-ufrag", "a=ice-pwd":
				if !iceValue.MatchString(v) || (k == "a=ice-pwd" && len(v) < 22) {
					return 0, 0, nil
				}
			case "a=mid":
				if v != "0" {
					return 0, 0, nil
				}
			case "a=setup":
				if (offer && v != "actpass") || (!offer && v != "active" && (masked || v != "passive")) {
					return 0, 0, nil
				}
			case "a=rtpmap":
				if v != "96 H264/90000" {
					return 0, 0, nil
				}
			case "a=fmtp":
				if !strings.HasPrefix(v, "96 ") || !constrainedBaseline(v[3:]) {
					return 0, 0, nil
				}
			case "a=sendonly", "a=recvonly":
				if line != k || offer != (k == "a=sendonly") {
					return 0, 0, nil
				}
				attrs["direction"] = true
			case "a=rtcp-mux", "a=rtcp-rsize", "a=end-of-candidates":
				if line != k {
					return 0, 0, nil
				}
			case "a=ssrc", "a=msid":
				if !offer {
					return 0, 0, nil
				}
			case "a=candidate":
				m := candidateLine.FindStringSubmatch(line)
				if m == nil || m[2] != "1" || m[4] != ip.String() {
					return 0, 0, nil
				}
				if n, err := strconv.ParseUint(m[3], 10, 32); err != nil || n == 0 {
					return 0, 0, nil
				}
				port = portOf(m[5])
			default:
				return 0, 0, nil
			}
		}
	}
	for _, k := range []string{"v=", "o=", "s=", "t=", "c=", "a=mid", "a=fingerprint", "a=setup", "a=ice-ufrag", "a=ice-pwd", "a=rtcp-mux", "direction", "a=rtpmap", "a=fmtp"} {
		if !attrs[k] {
			return 0, 0, nil
		}
	}
	return port, mediaPort, attrs
}

func endpoint(raw string, ip netip.Addr, offer bool) (netip.AddrPort, bool) {
	var none netip.AddrPort
	port, mediaPort, attrs := parseDescription(raw, ip, offer, false)
	if attrs == nil {
		return none, false
	}
	if port == 0 || (mediaPort != 9 && mediaPort != port) {
		return none, false
	}
	return netip.AddrPortFrom(ip, port), true
}

// Chromium createAnswer(), before gathering. No network destination is ever
// extracted from a masked description. The only possible peer IP comes from HTTPS.
func maskedAnswer(raw string, ip netip.Addr) bool {
	if !strings.HasSuffix(raw, "\r\n") || !maskedOrigin.MatchString(raw) {
		return false
	}
	_, mediaPort, attrs := parseDescription(raw, ip, false, true)
	return mediaPort == 9 && attrs["a=group"] && !attrs["a=candidate"] && !attrs["a=end-of-candidates"]
}
