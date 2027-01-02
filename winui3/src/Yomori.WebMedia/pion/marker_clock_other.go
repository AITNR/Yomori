//go:build !windows

package main

func markerWrittenAt() (int64, bool) { return 0, false }
