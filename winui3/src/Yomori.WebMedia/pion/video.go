package main

import (
	"crypto/rand"
	"encoding/binary"
	"math"

	"github.com/bluenviron/mediacommon/v2/pkg/codecs/h264"
	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
)

const maxFrame = 4 << 20

// Constrained Baseline, Level 3.1. Check coded macroblocks, not a cropped
// display size. 42c0 and 42e0 are compatible constrained baseline encodings.
func macroblocks(nal []byte) int64 {
	var sps h264.SPS
	if len(nal) < 5 || nal[2]&0x0f != 0 || sps.Unmarshal(nal) != nil || sps.ProfileIdc != 66 || !sps.ConstraintSet1Flag ||
		!sps.FrameMbsOnlyFlag || sps.PicWidthInMbsMinus1 >= 169 || sps.PicHeightInMapUnitsMinus1 >= 169 {
		return 0
	}
	switch sps.LevelIdc {
	case 10, 11, 12, 13, 20, 21, 22, 30, 31:
	default:
		return 0
	}
	blocks := int64((sps.PicWidthInMbsMinus1 + 1) * (sps.PicHeightInMapUnitsMinus1 + 1))
	rate := sps.FPS() * float64(blocks)
	if blocks > 3600 || rate > 108000 || math.IsNaN(rate) || sps.Width() < 1 || sps.Height() < 1 ||
		sps.Width() > int(sps.PicWidthInMbsMinus1+1)*16 || sps.Height() > int(sps.PicHeightInMapUnitsMinus1+1)*16 {
		return 0
	}
	return blocks
}

type stream struct {
	started         bool
	first, last     int64
	origin, elapsed uint32
	seq             uint16
}

func validateFrame(frame []byte, key bool) int64 {
	var units h264.AnnexB
	if len(frame) > maxFrame || units.Unmarshal(frame) != nil {
		return 0
	}
	var blocks int64
	var pps, video bool
	for _, nal := range units {
		if len(nal) < 2 || nal[0]&128 != 0 {
			return 0
		}
		switch nal[0] & 31 {
		case 7:
			if blocks != 0 {
				return 0
			}
			blocks = macroblocks(nal)
			if blocks == 0 {
				return 0
			}
		case 8:
			if blocks == 0 || pps {
				return 0
			}
			pps = true
		case 1, 5:
			if !pps || key != (nal[0]&31 == 5) {
				return 0
			}
			video = true
		case 6, 9:
		default:
			return 0
		}
	}
	if !video {
		return 0
	}
	return blocks
}

func (v *stream) timestamp(us, blocks int64, key bool) (uint32, bool) {
	if us < 0 || blocks <= 0 {
		return 0, false
	}
	if !v.started {
		if !key {
			return 0, false
		}
		var seed [6]byte
		rand.Read(seed[:])
		v.first, v.origin, v.seq, v.started = us, binary.BigEndian.Uint32(seed[:]), binary.BigEndian.Uint16(seed[4:]), true
	} else if us <= v.last || us-v.first > 300_000_000 || (us-v.last+1)*108000 < blocks*1_000_000 {
		return 0, false
	}
	elapsed := uint32((us - v.first) * 9 / 100)
	if us != v.first && elapsed <= v.elapsed {
		return 0, false
	}
	v.last, v.elapsed = us, elapsed
	return v.origin + elapsed, true
}

type markerReceipt struct {
	timestamp uint32
	writtenAt int64
}

func (s *session) send(frame []byte, us int64, key bool) (markerReceipt, bool) {
	defer clear(frame)
	timestamp, ok := s.video.timestamp(us, validateFrame(frame, key), key)
	if !ok || !s.ready() {
		return markerReceipt{}, false
	}
	// A fresh payloader per access unit and separate SPS/PPS avoid any retained
	// fragments or silently dropped oversized aggregate parameter sets.
	pay := codecs.H264Payloader{DisableStapA: true}
	fragments := pay.Payload(1150, frame)
	defer func() {
		for _, p := range fragments {
			clear(p)
		}
	}()
	for i, payload := range fragments {
		expected := &receipt{seq: s.video.seq, marker: i == len(fragments)-1}
		s.video.seq++
		s.socket.pending.Store(expected)
		err := s.track.WriteRTP(&rtp.Packet{Header: rtp.Header{Version: 2, SequenceNumber: expected.seq,
			Marker: expected.marker, Timestamp: timestamp}, Payload: payload})
		if err != nil || !expected.sent || expected.timestamp != timestamp {
			return markerReceipt{}, false
		}
		if expected.marker {
			writtenAt, clockOK := markerWrittenAt()
			if !clockOK || !s.ready() {
				return markerReceipt{}, false
			}
			return markerReceipt{timestamp: expected.timestamp, writtenAt: writtenAt}, true
		}
	}
	return markerReceipt{}, false
}
