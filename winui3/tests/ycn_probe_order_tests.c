#include "ycn_probe_order.h"

/* Use explicit return codes: the CI build defines NDEBUG. */
int main(void)
{
	const uint32_t move = 0x0800, down = 0x9000, up = 0x1000;
	if (!ycn_probe_key_first(2, 1) || ycn_probe_key_first(1, 2)) return 1;
	if (ycn_probe_key_first(0, 1) || ycn_probe_key_first(1, 0)) return 2;
	/* move A, down A, move B: only the last enqueued event is a candidate */
	if (ycn_probe_mouse_candidate(2, 0, 64, 3) != 1 || ycn_probe_merge(move, down, 3, 2)) return 3;
	if (ycn_probe_mouse_candidate(0, 60, 64, 3) != 63) return 4;
	if (!ycn_probe_merge(move, move, 4, 3) || ycn_probe_merge(move, move, 5, 3)) return 5;
	if (ycn_probe_merge(move, move, 1, 0) || ycn_probe_merge(move, move, 0, 1)) return 6;
	if (!ycn_probe_mouse_cancellable(down) || ycn_probe_mouse_cancellable(up)) return 7;
	if (!ycn_probe_mouse_cancellable(move) || !ycn_probe_mouse_cancellable(0x278)) return 8;
	return 0;
}
