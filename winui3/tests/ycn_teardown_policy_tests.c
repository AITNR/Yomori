#ifdef NDEBUG
#undef NDEBUG
#endif
#include <assert.h>

#include "ycn_teardown_policy.h"

int main(void)
{
    assert(ycn_teardown_should_disconnect_orderly(1, 1, 0));
    assert(ycn_teardown_should_disconnect_orderly(1, 0, 1));
    assert(!ycn_teardown_should_disconnect_orderly(1, 0, 0));
    assert(!ycn_teardown_should_disconnect_orderly(0, 1, 1));
    return 0;
}
