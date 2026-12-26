#pragma once
#include <stdint.h>

/* Positive ids are issued in UI order across both rings. Untagged input keeps
 * its original scheduling. A probe may merge only consecutive mouse moves. */
static inline int ycn_probe_key_first(int64_t mouse, int64_t key)
{
	return mouse > 0 && key > 0 && key < mouse;
}

static inline int ycn_probe_mouse_candidate(int head, int tail, int capacity, int64_t id)
{
	return id ? (head + capacity - 1) % capacity : tail;
}

static inline int ycn_probe_merge(uint32_t flags, uint32_t previous_flags, int64_t id, int64_t previous)
{
	return previous_flags == flags && (flags & 0x0800u) && !(flags & 0x8000u) &&
	       (id == 0 ? previous == 0 : previous > 0 && previous == id - 1);
}

static inline int ycn_probe_mouse_cancellable(uint32_t flags)
{
	return (flags & (0x8000u | 0x0800u | 0x0200u | 0x0400u)) != 0;
}
