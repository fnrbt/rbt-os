#ifndef VGW_AUTHORITY_H
#define VGW_AUTHORITY_H

#include <stdint.h>
#include <string.h>
#include "../dotnet-pal/rbt_pal.h"

/* Returns 1 only if this process has no route to Gpu/1, neither by fixed handle nor
 * by name. Anything else, including a failed or malformed exchange, returns 0, and
 * the caller must then exit: a session or object granted by mistake is not released.
 * Call once, single threaded, before the ring opens and with no PAL call in flight. */
static int vgw_isolated(void) {
    /* Clear errno first so that a stale EPERM cannot pass for a denial. */
    rbt_pal_gpu_caps_t caps;
    *rbt_pal_errno() = 0;
    if (rbt_pal_gpu_caps(RBT_PAL_GPU_CAP_DEFAULT, &caps) != -1 || *rbt_pal_errno() != RBT_EPERM)
        return 0;
    *rbt_pal_errno() = 0;
    if (rbt_pal_gpu_open_session(RBT_PAL_GPU_CAP_DEFAULT) != -1 || *rbt_pal_errno() != RBT_EPERM)
        return 0;

    /* PalEnv/1.open("gpu") as one CapRpc frame (os/cap_rpc.fs), all fields LE. */
    enum { msg_call = 1, msg_reply = 2 };
    static const uint8_t call[] = {
        'V', 'G', 'W', '1',     /* request ID, echoed by the reply */
        0, 0, 0, 0, 0, 0, 0, 0, /* target 0: PalEnv/1 */
        2, 0, 0, 0,             /* method 2: open */
        0, 0, 0, 0,             /* flags: no capability attached */
        'R', 'V', 'L', '1',
        2, 3, 0, 0, 0,          /* Text, 3 bytes */
        'g', 'p', 'u',
    };
    /* The only acceptable reply. A withheld name is unknown (2), not denied (5). */
    static const uint8_t unknown[] = {
        'V', 'G', 'W', '1',
        0, 0, 0, 0,             /* flags: no capability attached */
        'R', 'V', 'L', '1',
        6, 2, 0, 0, 0,          /* Error, CapRpc.unknown */
    };
    _Static_assert(sizeof call == 32 && sizeof unknown == 17, "CapRpc frame sizes");

    /* Larger than the reply, so that a longer one cannot match. */
    uint8_t reply[64];
    uint32_t tag = 0;
    if (rbt_pal_chan_send(RBT_PAL_CHAN_CAP_DEFAULT, msg_call, call, sizeof call)
        != (int64_t)sizeof call)
        return 0;
    return rbt_pal_chan_recv(RBT_PAL_CHAN_CAP_DEFAULT, &tag, reply, sizeof reply)
            == (int64_t)sizeof unknown
        && tag == msg_reply && memcmp(reply, unknown, sizeof unknown) == 0;
}

#endif
