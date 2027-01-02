//go:build windows

package main

import (
	"net/netip"
	"sync"
	"syscall"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Place the linked lists and socket addresses in the actual query buffer.
// No test changes the process-wide enumeration function or uses a socket.
type ownerFixture struct {
	a, b          windows.IpAdapterAddresses
	u, v          windows.IpAdapterUnicastAddress
	anycast       windows.IpAdapterAnycastAddress
	first, second syscall.RawSockaddrAny
}

var ownerTestIP = netip.MustParseAddr("10.0.0.1")

func ownerTestQuery(t *testing.T, edit func(*ownerFixture, *uint32)) adapterQuery {
	t.Helper()
	return func(family, flags uint32, reserved uintptr, head *windows.IpAdapterAddresses, size *uint32) error {
		if family != windows.AF_UNSPEC || flags != windows.GAA_FLAG_INCLUDE_PREFIX|windows.GAA_FLAG_INCLUDE_GATEWAYS ||
			reserved != 0 || *size != ownerBufferSize {
			t.Error("unexpected adapter query")
			return windows.ERROR_INVALID_PARAMETER
		}
		f := (*ownerFixture)(unsafe.Pointer(head))
		*size = uint32(unsafe.Sizeof(*f))
		f.a = windows.IpAdapterAddresses{Length: uint32(unsafe.Sizeof(f.a)), IfIndex: 1,
			IfType: windows.IF_TYPE_ETHERNET_CSMACD, OperStatus: windows.IfOperStatusUp, FirstUnicastAddress: &f.u, Next: &f.b}
		f.b = f.a
		f.b.IfIndex, f.b.FirstUnicastAddress, f.b.Next = 2, &f.v, nil
		set := func(u *windows.IpAdapterUnicastAddress, addr *syscall.RawSockaddrAny, ip netip.Addr) {
			raw := (*syscall.RawSockaddrInet4)(unsafe.Pointer(addr))
			raw.Family, raw.Addr = windows.AF_INET, ip.As4()
			u.Length = uint32(unsafe.Sizeof(*u))
			u.Address = windows.SocketAddress{Sockaddr: addr, SockaddrLength: int32(unsafe.Sizeof(*raw))}
		}
		set(&f.u, &f.first, ownerTestIP)
		set(&f.v, &f.second, ownerTestIP.Next())
		f.anycast.Length, f.anycast.Address = uint32(unsafe.Sizeof(f.anycast)), f.u.Address
		f.b.FirstAnycastAddress = &f.anycast
		edit(f, size)
		return nil
	}
}

func TestOwnerPrivateIPv4(t *testing.T) {
	for _, ip := range []netip.Addr{{}, netip.IPv4Unspecified(), netip.MustParseAddr("127.0.0.1"), netip.MustParseAddr("192.0.2.1"), netip.MustParseAddr("fd00::1"), netip.AddrFrom16(ownerTestIP.As16())} {
		if ownerWithQuery(ip, nil) != 0 {
			t.Error("accepted invalid target")
		}
	}
}

func TestOwnerSnapshot(t *testing.T) {
	for _, tc := range []struct {
		name string
		want int
		edit func(*ownerFixture)
	}{
		{"unique plus anycast", 1, func(*ownerFixture) {}},
		{"anycast alone", 0, func(f *ownerFixture) { f.a.FirstUnicastAddress = nil }},
		{"same interface twice", 0, func(f *ownerFixture) { f.u.Next = &f.v; f.v.Address = f.u.Address; f.b.FirstUnicastAddress = nil }},
		{"two interfaces", 0, func(f *ownerFixture) { f.v.Address = f.u.Address }},
		{"down", 0, func(f *ownerFixture) { f.a.OperStatus = windows.IfOperStatusDown }},
		{"unknown", 0, func(f *ownerFixture) { f.a.OperStatus = windows.IfOperStatusUnknown }},
		{"loopback", 0, func(f *ownerFixture) { f.a.IfType = windows.IF_TYPE_SOFTWARE_LOOPBACK }},
		{"unrelated unknown", 1, func(f *ownerFixture) { f.b.OperStatus = windows.IfOperStatusUnknown; f.v.Address = f.u.Address }},
		{"unrelated down", 1, func(f *ownerFixture) { f.b.OperStatus = windows.IfOperStatusDown; f.v.Address.Sockaddr = nil }},
		{"unrelated loopback", 1, func(f *ownerFixture) { f.b.IfType = windows.IF_TYPE_SOFTWARE_LOOPBACK; f.v.Address = f.u.Address }},
		{"unknown media type", 1, func(f *ownerFixture) { f.a.IfType = 0 }},
		{"zero index", 0, func(f *ownerFixture) { f.a.IfIndex = 0 }},
		{"unrelated zero index", 1, func(f *ownerFixture) { f.b.IfIndex = 0 }},
		{"zero index duplicate", 0, func(f *ownerFixture) { f.a.IfIndex = 0; f.v.Address = f.u.Address }},
		{"fallback index", 3, func(f *ownerFixture) { f.a.IfIndex = 0; f.a.Ipv6IfIndex = 3 }},
		{"shared active index", 0, func(f *ownerFixture) { f.b.IfIndex = 1 }},
		{"shared down index", 0, func(f *ownerFixture) {
			f.b.IfIndex = 1
			f.b.OperStatus = windows.IfOperStatusDown
			f.v.Address = f.u.Address
		}},
		{"shared loopback index", 0, func(f *ownerFixture) {
			f.b.IfIndex = 1
			f.b.IfType = windows.IF_TYPE_SOFTWARE_LOOPBACK
			f.v.Address = f.u.Address
		}},
		{"shared fallback index", 0, func(f *ownerFixture) {
			f.b.IfIndex = 0
			f.b.Ipv6IfIndex = 1
			f.b.OperStatus = windows.IfOperStatusUnknown
			f.v.Address = f.u.Address
		}},
		{"inactive only with shared index", 0, func(f *ownerFixture) { f.b.IfIndex = 1; f.a.OperStatus = windows.IfOperStatusDown }},
		{"shared index late error", 0, func(f *ownerFixture) {
			f.b.IfIndex = 1
			f.b.OperStatus = windows.IfOperStatusDown
			f.v.Address.Sockaddr = nil
		}},
		{"mapped unicast", 1, func(f *ownerFixture) {
			v6 := (*syscall.RawSockaddrInet6)(unsafe.Pointer(&f.first))
			v6.Family, v6.Addr = windows.AF_INET6, ownerTestIP.As16()
			f.u.Address.SockaddrLength = int32(unsafe.Sizeof(*v6))
			f.anycast.Address = f.u.Address
		}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			query := ownerTestQuery(t, func(f *ownerFixture, _ *uint32) { tc.edit(f) })
			if got := ownerWithQuery(ownerTestIP, query); got != tc.want {
				t.Fatalf("got %d, want %d", got, tc.want)
			}
		})
	}
	for _, state := range []int32{0, 1, 2, 3, 4, 99} {
		query := ownerTestQuery(t, func(f *ownerFixture, _ *uint32) { f.u.DadState = state })
		if ownerWithQuery(ownerTestIP, query) != 1 {
			t.Errorf("unexpected DAD filter for %d", state)
		}
	}
}

func TestOwnerRejectsInvalidSnapshot(t *testing.T) {
	var aligned [16]uint32
	buf := unsafe.Slice((*byte)(unsafe.Pointer(&aligned[0])), unsafe.Sizeof(aligned))
	s := ownerSnapshot{data: buf}
	if s.contains(unsafe.Pointer(&buf[1]), 4, 4) || s.contains(unsafe.Pointer(&buf[60]), 5, 4) ||
		!s.contains(unsafe.Pointer(&buf[60]), 4, 4) {
		t.Fatal("alignment or end-of-buffer validation failed")
	}
	for name, edit := range map[string]func(*ownerFixture, *uint32){
		"empty":                func(_ *ownerFixture, n *uint32) { *n = 0 },
		"oversize":             func(_ *ownerFixture, n *uint32) { *n = ownerBufferSize + 1 },
		"truncated adapter":    func(_ *ownerFixture, n *uint32) { *n = 8 },
		"short adapter":        func(f *ownerFixture, _ *uint32) { f.b.Length = 4 },
		"long adapter":         func(f *ownerFixture, _ *uint32) { f.b.Length = ^uint32(0) },
		"foreign adapter":      func(f *ownerFixture, _ *uint32) { f.b.Next = new(windows.IpAdapterAddresses) },
		"short unicast":        func(f *ownerFixture, _ *uint32) { f.v.Length = 4 },
		"foreign unicast":      func(f *ownerFixture, _ *uint32) { f.v.Next = new(windows.IpAdapterUnicastAddress) },
		"short anycast":        func(f *ownerFixture, _ *uint32) { f.anycast.Length = 4 },
		"adapter cycle":        func(f *ownerFixture, _ *uint32) { f.b.Next = &f.a },
		"unicast cycle":        func(f *ownerFixture, _ *uint32) { f.v.Next = &f.v },
		"anycast cycle":        func(f *ownerFixture, _ *uint32) { f.anycast.Next = &f.anycast },
		"nil socket":           func(f *ownerFixture, _ *uint32) { f.v.Address.Sockaddr = nil },
		"foreign socket":       func(f *ownerFixture, _ *uint32) { f.v.Address.Sockaddr = new(syscall.RawSockaddrAny) },
		"socket beyond result": func(f *ownerFixture, n *uint32) { *n = uint32(unsafe.Offsetof(f.second)) },
		"negative length":      func(f *ownerFixture, _ *uint32) { f.v.Address.SockaddrLength = -1 },
		"short socket":         func(f *ownerFixture, _ *uint32) { f.v.Address.SockaddrLength = 2 },
		"oversize socket":      func(f *ownerFixture, _ *uint32) { f.v.Address.SockaddrLength = 1 << 30 },
		"bad family":           func(f *ownerFixture, _ *uint32) { f.second.Addr.Family = 0 },
		"bad anycast":          func(f *ownerFixture, _ *uint32) { f.anycast.Address.Sockaddr = nil },
	} {
		t.Run(name, func(t *testing.T) {
			if ownerWithQuery(ownerTestIP, ownerTestQuery(t, edit)) != 0 {
				t.Fatal("accepted invalid snapshot after a match")
			}
		})
	}
}

func TestOwnerFreshQuery(t *testing.T) {
	calls := 0
	query := func(family, flags uint32, reserved uintptr, head *windows.IpAdapterAddresses, size *uint32) error {
		calls++
		if calls == 2 {
			*size = ownerBufferSize + 1
			return windows.ERROR_BUFFER_OVERFLOW
		}
		if calls == 4 {
			return windows.ERROR_NO_DATA
		}
		return ownerTestQuery(t, func(f *ownerFixture, _ *uint32) { f.a.IfIndex = uint32(calls) })(family, flags, reserved, head, size)
	}
	for i, want := range []int{1, 0, 3, 0, 5} {
		if got := ownerWithQuery(ownerTestIP, query); got != want || calls != i+1 {
			t.Fatalf("check %d: got %d after %d queries", i+1, got, calls)
		}
	}
}

func TestOwnerConcurrentQueries(t *testing.T) {
	const count = 8
	buffers := make(chan *ownerFixture, count)
	release := make(chan struct{})
	var group sync.WaitGroup
	for i := range count {
		group.Go(func() {
			want := i + 3
			query := ownerTestQuery(t, func(f *ownerFixture, _ *uint32) {
				f.a.IfIndex = uint32(want)
				buffers <- f
				<-release
			})
			if got := ownerWithQuery(ownerTestIP, query); got != want {
				t.Errorf("got %d, want %d", got, want)
			}
		})
	}
	seen := map[*ownerFixture]bool{}
	timeout := time.NewTimer(5 * time.Second)
	defer timeout.Stop()
	for range count {
		select {
		case buf := <-buffers:
			seen[buf] = true
		case <-timeout.C:
			close(release)
			group.Wait()
			t.Fatal("queries did not reach the barrier concurrently")
		}
	}
	close(release)
	group.Wait()
	if len(seen) != count {
		t.Fatal("concurrent queries shared a buffer")
	}
}
