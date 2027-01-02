//go:build !windows

package main

import (
	"net"
	"net/netip"
)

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
