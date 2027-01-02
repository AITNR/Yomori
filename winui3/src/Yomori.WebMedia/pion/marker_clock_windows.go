//go:build windows

package main

import (
	"unsafe"

	"golang.org/x/sys/windows"
)

var queryPerformanceCounter = windows.NewLazySystemDLL("kernel32.dll").NewProc("QueryPerformanceCounter")

func markerWrittenAt() (int64, bool) {
	var value int64
	result, _, _ := queryPerformanceCounter.Call(uintptr(unsafe.Pointer(&value)))
	return value, result != 0 && value > 0
}
