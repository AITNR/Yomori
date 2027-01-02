// Dedicated to a single approved observation. Stdin and stdout are private
// anonymous pipes owned by WebMediaSender. EOF, transport loss, malformed data
// or a failed write ends this process and releases its only UDP socket.
package main

import (
	"encoding/binary"
	"io"
	"net/netip"
	"os"
	"time"
)

// Private WebMediaSender pipe. Neither a frame size nor a legacy answer can
// be interpreted as a port confirmation, even if the numeric port matches.
const (
	maskedFlag         uint32 = 0x80000000
	portFlag           uint32 = 0x40000000
	prepared           uint32 = 2
	ready              uint32 = 1
	markerReceiptMagic uint32 = 0x31524d59 // YMR1
)

func main() {
	var header [13]byte
	read := func(b []byte) bool { _, err := io.ReadFull(os.Stdin, b); return err == nil }
	write := func(v uint32) bool { return binary.Write(os.Stdout, binary.LittleEndian, v) == nil }
	abort := func() { os.Exit(1) }
	time.AfterFunc(6*time.Minute, abort)
	if !read(header[:8]) {
		return
	}
	local := netip.AddrFrom4([4]byte(header[:4]))
	peer := netip.AddrFrom4([4]byte(header[4:8]))
	index := owner(local)
	var sender session
	offer := sender.offer(local, peer, abort)
	if offer == "" || !write(uint32(len(offer))) {
		return
	}
	if _, err := io.WriteString(os.Stdout, offer); err != nil || !read(header[:4]) {
		return
	}
	size := binary.LittleEndian.Uint32(header[:])
	masked := size&maskedFlag != 0
	size &^= maskedFlag
	if size == 0 || size > maxSDP {
		return
	}
	answer := make([]byte, size)
	if !read(answer) {
		return
	}
	if masked {
		deadline := time.AfterFunc(10*time.Second, abort)
		g := sender.prepareMasked(offer, string(answer), peer, index)
		if g == nil {
			return
		}
		go g.monitor(&sender, abort)
		if !write(prepared) || !read(header[:4]) {
			return
		}
		confirmation := binary.LittleEndian.Uint32(header[:])
		if confirmation>>16 != portFlag>>16 || !g.verified(&sender, false) || !g.confirm(uint16(confirmation)) || !deadline.Stop() {
			return
		}
	} else if !sender.accept(string(answer), peer) {
		return
	}
	clear(answer)
	if !write(ready) {
		return
	}
	for read(header[:]) {
		size = binary.LittleEndian.Uint32(header[:])
		if size == 0 || size > maxFrame || header[12] > 1 {
			return
		}
		frame := make([]byte, size)
		if !read(frame) {
			return
		}
		receipt, ok := sender.send(frame, int64(binary.LittleEndian.Uint64(header[4:])), header[12] == 1)
		if !ok || !writeMarkerReceipt(receipt) {
			return
		}
	}
}

func writeMarkerReceipt(receipt markerReceipt) bool {
	var reply [16]byte
	binary.LittleEndian.PutUint32(reply[:4], markerReceiptMagic)
	binary.LittleEndian.PutUint32(reply[4:8], receipt.timestamp)
	binary.LittleEndian.PutUint64(reply[8:], uint64(receipt.writtenAt))
	_, err := os.Stdout.Write(reply[:])
	return err == nil
}
