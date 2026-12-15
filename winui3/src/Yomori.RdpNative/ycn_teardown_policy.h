#ifndef YCN_TEARDOWN_POLICY_H
#define YCN_TEARDOWN_POLICY_H

static inline int ycn_teardown_should_disconnect_orderly(int connected, int local_disconnect,
                                                         int graphics_failure)
{
    return connected && (local_disconnect || graphics_failure);
}

#endif
