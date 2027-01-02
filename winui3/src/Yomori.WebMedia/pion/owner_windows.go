//go:build windows

package main

import (
	"net"
	"net/netip"
	"runtime"
	"unsafe"

	"golang.org/x/sys/windows"
)

const (
	ownerBufferSize = 256 << 10
	ownerFlags      = windows.GAA_FLAG_INCLUDE_PREFIX | windows.GAA_FLAG_INCLUDE_GATEWAYS
)

type adapterQuery func(uint32, uint32, uintptr, *windows.IpAdapterAddresses, *uint32) error

// On Windows net.Interface.Addrs enumerates all adapters again for each NIC.
// Give each check, including the monitor, its own independent snapshot.
func owner(ip netip.Addr) int {
	return ownerWithQuery(ip, windows.GetAdaptersAddresses)
}

func ownerWithQuery(ip netip.Addr, query adapterQuery) int {
	if !ip.Is4() || !ip.IsPrivate() {
		return 0
	}
	buf := make([]byte, ownerBufferSize)
	size := uint32(len(buf))
	head := (*windows.IpAdapterAddresses)(unsafe.Pointer(&buf[0]))
	// A short buffer fails this check. Never retry or reuse a previous result.
	err := query(windows.AF_UNSPEC, ownerFlags, 0, head, &size)
	if err != nil || size == 0 || size > uint32(len(buf)) {
		return 0
	}
	snapshot := ownerSnapshot{buf[:size], make(map[unsafe.Pointer]bool)}
	index := snapshot.lookup(head, ip.AsSlice())
	runtime.KeepAlive(buf)
	return index
}

type ownerSnapshot struct {
	data []byte
	seen map[unsafe.Pointer]bool
}

func (s ownerSnapshot) contains(p unsafe.Pointer, size, alignment uintptr) bool {
	if p == nil || uintptr(p)%alignment != 0 || size > uintptr(len(s.data)) {
		return false
	}
	offset := uintptr(p) - uintptr(unsafe.Pointer(&s.data[0]))
	return offset <= uintptr(len(s.data))-size
}

// All three Windows lists start each node with a uint32 Length. Validate
// the fields we read, the declared extent and cycles before following Next.
func validOwnerNode[T any](s ownerSnapshot, node *T, required uintptr) bool {
	p := unsafe.Pointer(node)
	if !s.contains(p, required, unsafe.Alignof(*node)) || s.seen[p] {
		return false
	}
	length := uintptr(*(*uint32)(p))
	if length < required || !s.contains(p, length, 1) {
		return false
	}
	s.seen[p] = true
	return true
}

func (s ownerSnapshot) address(a windows.SocketAddress) net.IP {
	if a.SockaddrLength < 2 || !s.contains(unsafe.Pointer(a.Sockaddr), uintptr(a.SockaddrLength), unsafe.Alignof(windows.RawSockaddrInet6{})) {
		return nil
	}
	// IP checks the family and its minimum sockaddr length.
	return a.IP()
}

func ownerIndex(a *windows.IpAdapterAddresses) uint32 {
	if a.IfIndex == 0 {
		return a.Ipv6IfIndex
	}
	return a.IfIndex
}

func ownerEligible(a *windows.IpAdapterAddresses) bool {
	return a.OperStatus == windows.IfOperStatusUp && a.IfType != windows.IF_TYPE_SOFTWARE_LOOPBACK
}

func (s ownerSnapshot) lookup(head *windows.IpAdapterAddresses, ip net.IP) int {
	// Mirror net.Interface.Addrs: it reads every record with the requested
	// index, even if a second record is down or loopback. Only traverse the
	// validated in-memory list twice, never query Windows a second time.
	active := make(map[uint32]int)
	for a := head; a != nil; a = a.Next {
		if !validOwnerNode(s, a, unsafe.Offsetof(a.Ipv6IfIndex)+unsafe.Sizeof(a.Ipv6IfIndex)) {
			return 0
		}
		if ownerEligible(a) {
			active[ownerIndex(a)]++
		}
	}
	var match uint32
	for a := head; a != nil; a = a.Next {
		index := ownerIndex(a)
		if active[index] == 0 {
			continue
		}
		for u := a.FirstUnicastAddress; u != nil; u = u.Next {
			if !validOwnerNode(s, u, unsafe.Offsetof(u.Address)+unsafe.Sizeof(u.Address)) {
				return 0
			}
			addr := s.address(u.Address)
			if addr == nil {
				return 0
			}
			if addr.Equal(ip) {
				// Multiple active records expose the same address repeatedly.
				if match != 0 || int(index) <= 0 || active[index] != 1 || !ownerEligible(a) {
					return 0
				}
				match = index
			}
		}
		// Addrs parses anycast too, but returns *net.IPAddr, never *net.IPNet.
		for v := a.FirstAnycastAddress; v != nil; v = v.Next {
			if !validOwnerNode(s, v, unsafe.Offsetof(v.Address)+unsafe.Sizeof(v.Address)) || s.address(v.Address) == nil {
				return 0
			}
		}
	}
	return int(match)
}
