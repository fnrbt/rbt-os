/* Native rbt-os Surface/1 + unified OsChan (CHN1) shim for Avalonia.RbtOs.
 *
 * Zero X11, zero Wayland, zero Fontconfig, zero Linux syscalls, zero MemPipe/RMP1.
 * Exposes the exact C ABI consumed by NativeRbtOsSurfaceTransport / RbtOsFontSource /
 * NativeMemPipeCapRpcClient:
 *   - rbt_surface_init(surface_cap, chan_cap, out_info)
 *   - rbt_surface_present(x, y, w, h)
 *   - rbt_surface_set_title(utf8, len)
 *   - rbt_surface_poll_input(out_scalar, out_mods)
 *   - rbt_caprpc_call(...)
 *   - rbt_caprpc_read_resp(offset, out_buf, out_cap)
 *   - rbt_surface_shutdown()
 *
 * Wire ABI matches os/raw_surface.fs and os/chan.fs (RBT_SYS_CHAN_* syscalls).
 */
#include <stddef.h>
#include <stdint.h>

/* Ring-3 capability syscall numbers (rbt-os UserProcess ABI). */
#define RBT_SYS_CHAN_SEND     0x1032L
#define RBT_SYS_CHAN_RECV     0x1033L
#define RBT_SYS_CHAN_POLL     0x1034L

/* OsChan poll readiness bits (matches os/chan.fs). */
#define RBT_CHAN_POLL_READABLE 1L
#define RBT_CHAN_POLL_WRITABLE 2L
#define RBT_CHAN_POLL_CLOSED   4L

/* Error codes matching user/libc/PalHost.fs. */
#define RBT_EPERM             (-1L)
#define RBT_EAGAIN            (-11L)
#define RBT_ENOMEM            (-12L)
#define RBT_EINVAL            (-22L)

/* Channel message tags (Guest <-> Host). */
#define RBT_MSG_PRESENT       1U
#define RBT_MSG_SET_TITLE     2U
#define RBT_MSG_INPUT         10U
#define RBT_MSG_CAPRPC_REQ    20U
#define RBT_MSG_CAPRPC_RESP   21U

#define RBT_INPUT_QUEUE_CAP   128U
#define RBT_CAPRPC_MAX_BODY   (1024U * 1024U)
#define RBT_CAPRPC_BUF_CAP    (1024U * 1024U)
#define RBT_CAPRPC_RX_CAP     (RBT_CAPRPC_BUF_CAP + 64U)
#define RBT_CAPRPC_TX_CAP     (RBT_CAPRPC_BUF_CAP + 64U)

/* Exact 32-byte little-endian rbt_pal_surface_info_t ABI structure. */
typedef struct rbt_pal_surface_info {
    uint64_t fb_va;
    uint32_t width;
    uint32_t height;
    uint32_t stride;
    uint32_t format;
    uint32_t size_bytes;
    uint32_t flags;
} rbt_pal_surface_info_t;

#if defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(rbt_pal_surface_info_t) == 32U, "rbt_pal_surface_info_t must be 32 bytes");
#endif

typedef struct rbt_input_evt {
    int32_t scalar;
    int32_t mods;
} rbt_input_evt_t;

typedef struct rbt_surface_state {
    int initialized;
    rbt_pal_surface_info_t info;
    uint64_t chan_handle;
    rbt_input_evt_t input_q[RBT_INPUT_QUEUE_CAP];
    uint32_t input_head;
    uint32_t input_tail;
    int resp_ready;
    uint32_t resp_req_id;
    uint32_t resp_kind;
    int64_t resp_word;
    uint32_t resp_len;
    uint32_t resp_avail;
} rbt_surface_state_t;

static rbt_surface_state_t g_state;
static uint8_t g_rpc_resp_buf[RBT_CAPRPC_BUF_CAP];
static uint8_t g_rpc_rx_tmp[RBT_CAPRPC_RX_CAP];
static uint8_t g_rpc_tx_buf[RBT_CAPRPC_TX_CAP];
static volatile int g_tx_lock;
static volatile int g_rx_lock;
static volatile int g_rpc_call_lock;
static uint32_t g_rpc_next_id = 1U;

static inline void spin_lock(volatile int *lock) {
    while (__sync_lock_test_and_set(lock, 1)) {
        __asm__ volatile("" ::: "memory");
    }
}

static inline void spin_unlock(volatile int *lock) {
    __sync_lock_release(lock);
}

static inline int64_t rbt_syscall4(int64_t num, int64_t a0, int64_t a1, int64_t a2, int64_t a3) {
    int64_t ret;
    register int64_t r10 __asm__("r10") = a3;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(num), "D"(a0), "S"(a1), "d"(a2), "r"(r10)
        : "rcx", "r11", "memory");
    return ret;
}

static inline void wr_u32_le(uint8_t *dst, uint32_t val) {
    dst[0] = (uint8_t)(val & 0xFFU);
    dst[1] = (uint8_t)((val >> 8) & 0xFFU);
    dst[2] = (uint8_t)((val >> 16) & 0xFFU);
    dst[3] = (uint8_t)((val >> 24) & 0xFFU);
}

static inline void wr_i64_le(uint8_t *dst, int64_t val) {
    uint64_t uv = (uint64_t)val;
    for (uint32_t i = 0; i < 8U; i++) {
        dst[i] = (uint8_t)((uv >> (i * 8U)) & 0xFFU);
    }
}

static inline uint32_t rd_u32_le(const uint8_t *src) {
    return (uint32_t)src[0]
        | ((uint32_t)src[1] << 8)
        | ((uint32_t)src[2] << 16)
        | ((uint32_t)src[3] << 24);
}

static inline int64_t rd_i64_le(const uint8_t *src) {
    uint64_t uv = 0ULL;
    for (uint32_t i = 0; i < 8U; i++) {
        uv |= ((uint64_t)src[i] << (i * 8U));
    }
    return (int64_t)uv;
}

static int send_chan_msg_vec(
    uint32_t tag,
    const uint8_t *hdr,
    uint32_t hdr_len,
    const uint8_t *body,
    uint32_t body_len)
{
    if (!g_state.initialized)
        return -1;
    if ((uint64_t)hdr_len + (uint64_t)body_len > RBT_CAPRPC_TX_CAP)
        return -22;

    uint32_t total = hdr_len + body_len;
    spin_lock(&g_tx_lock);
    for (uint32_t i = 0; i < hdr_len; i++)
        g_rpc_tx_buf[i] = hdr[i];
    for (uint32_t i = 0; i < body_len; i++)
        g_rpc_tx_buf[hdr_len + i] = body[i];

    int64_t rc = rbt_syscall4(
        RBT_SYS_CHAN_SEND,
        (int64_t)g_state.chan_handle,
        (int64_t)tag,
        (int64_t)(uintptr_t)g_rpc_tx_buf,
        (int64_t)total);
    spin_unlock(&g_tx_lock);
    return (rc >= 0L) ? 0 : -1;
}

static int send_chan_msg(uint32_t tag, const void *data, uint32_t len) {
    return send_chan_msg_vec(tag, (const uint8_t *)data, len, NULL, 0U);
}

/* Caller holds g_rx_lock. Returns 0 on idle/ok, <0 on closed/error. */
static int drain_rx_locked(void) {
    if (!g_state.initialized)
        return -1;

    for (int iter = 0; iter < 64; iter++) {
        uint32_t tag = 0U;
        int64_t rc = rbt_syscall4(
            RBT_SYS_CHAN_RECV,
            (int64_t)g_state.chan_handle,
            (int64_t)(uintptr_t)&tag,
            (int64_t)(uintptr_t)g_rpc_rx_tmp,
            (int64_t)sizeof(g_rpc_rx_tmp));
        if (rc == RBT_EAGAIN) {
            return 0;
        }
        if (rc < 0L) {
            if (rc == RBT_ENOMEM) {
                return -12;
            }
            return -1;
        }
        uint32_t len = (uint32_t)rc;
        if (tag == RBT_MSG_INPUT && len >= 8U) {
            uint32_t next = g_state.input_head + 1U;
            if ((uint32_t)(next - g_state.input_tail) <= RBT_INPUT_QUEUE_CAP) {
                uint32_t qi = g_state.input_head & (RBT_INPUT_QUEUE_CAP - 1U);
                g_state.input_q[qi].scalar = (int32_t)rd_u32_le(g_rpc_rx_tmp + 0);
                g_state.input_q[qi].mods = (int32_t)rd_u32_le(g_rpc_rx_tmp + 4);
                g_state.input_head = next;
            }
        } else if (tag == RBT_MSG_CAPRPC_RESP && len >= 20U) {
            uint32_t req_id = rd_u32_le(g_rpc_rx_tmp + 0);
            uint32_t res_kind = rd_u32_le(g_rpc_rx_tmp + 4);
            int64_t res_word = rd_i64_le(g_rpc_rx_tmp + 8);
            uint32_t plen = rd_u32_le(g_rpc_rx_tmp + 16);
            uint32_t avail = len - 20U;
            if (plen < avail)
                avail = plen;
            if (avail > RBT_CAPRPC_BUF_CAP)
                avail = RBT_CAPRPC_BUF_CAP;
            for (uint32_t i = 0; i < avail; i++) {
                g_rpc_resp_buf[i] = g_rpc_rx_tmp[20U + i];
            }
            g_state.resp_req_id = req_id;
            g_state.resp_kind = res_kind;
            g_state.resp_word = res_word;
            g_state.resp_len = plen;
            g_state.resp_avail = avail;
            g_state.resp_ready = 1;
        }
    }
    return 0;
}

extern int rbt_pal_surface_map(uint64_t surface_cap, rbt_pal_surface_info_t *out_info);

int rbt_surface_init(uint64_t surface_cap, uint64_t chan_cap, rbt_pal_surface_info_t *out_info) {
    if (!out_info)
        return -22;

    if (rbt_pal_surface_map(surface_cap, out_info) != 0)
        return -1;

    int64_t poll_rc = rbt_syscall4(RBT_SYS_CHAN_POLL, (int64_t)chan_cap, 0, 0, 0);
    if (poll_rc < 0L)
        return -2;

    g_state.info = *out_info;
    g_state.chan_handle = chan_cap;
    g_state.input_head = 0U;
    g_state.input_tail = 0U;
    g_state.resp_ready = 0;
    g_state.resp_req_id = 0U;
    g_state.resp_kind = 0U;
    g_state.resp_word = 0L;
    g_state.resp_len = 0U;
    g_state.resp_avail = 0U;
    g_state.initialized = 1;
    return 0;
}

int rbt_surface_present(int32_t x, int32_t y, int32_t w, int32_t h) {
    int32_t rect[4] = { x, y, w, h };
    return send_chan_msg(RBT_MSG_PRESENT, rect, sizeof(rect));
}

int rbt_surface_set_title(const uint8_t *utf8, int32_t len) {
    if (!utf8 || len < 0)
        return -22;
    return send_chan_msg(RBT_MSG_SET_TITLE, utf8, (uint32_t)len);
}

/* Returns 1 if an input event was dequeued, 0 if idle, <0 on error/close. */
int rbt_surface_poll_input(int32_t *out_scalar, int32_t *out_mods) {
    if (!out_scalar || !out_mods)
        return -22;
    *out_scalar = 0;
    *out_mods = 0;

    spin_lock(&g_rx_lock);
    int rc = drain_rx_locked();
    if (g_state.input_head != g_state.input_tail) {
        uint32_t qi = g_state.input_tail & (RBT_INPUT_QUEUE_CAP - 1U);
        *out_scalar = g_state.input_q[qi].scalar;
        *out_mods = g_state.input_q[qi].mods;
        g_state.input_tail++;
        spin_unlock(&g_rx_lock);
        return 1;
    }
    spin_unlock(&g_rx_lock);
    return rc;
}

/* Synchronous ring-3 -> ring-0 CapRpc call multiplexed over OsChan (CHN1).
 * Returns 0 on success, -1 if uninit/closed, -22 invalid arg, -110 timeout. */
int rbt_caprpc_call(
    uint32_t handle,
    int32_t method_id,
    uint32_t arg_kind,
    int64_t arg_word,
    const uint8_t *arg_buf,
    uint32_t arg_len,
    uint32_t *out_res_kind,
    int64_t *out_res_word,
    uint8_t *out_buf,
    uint32_t out_cap,
    uint32_t *out_len)
{
    if (!out_res_kind || !out_res_word || !out_len)
        return -22;
    if (arg_len > RBT_CAPRPC_MAX_BODY)
        return -22;
    if (arg_len > 0U && !arg_buf)
        return -22;
    if (!g_state.initialized)
        return -1;

    spin_lock(&g_rpc_call_lock);
    uint32_t req_id = g_rpc_next_id++;
    if (req_id == 0U)
        req_id = g_rpc_next_id++;

    spin_lock(&g_rx_lock);
    g_state.resp_ready = 0;
    g_state.resp_avail = 0U;
    spin_unlock(&g_rx_lock);

    uint8_t req_hdr[24];
    wr_u32_le(req_hdr + 0, req_id);
    wr_u32_le(req_hdr + 4, handle);
    wr_u32_le(req_hdr + 8, (uint32_t)method_id);
    wr_u32_le(req_hdr + 12, arg_kind);
    wr_i64_le(req_hdr + 16, arg_word);

    int send_rc = send_chan_msg_vec(RBT_MSG_CAPRPC_REQ, req_hdr, 24U, arg_buf, arg_len);
    if (send_rc != 0) {
        spin_unlock(&g_rpc_call_lock);
        return send_rc;
    }

    for (int attempt = 0; attempt < 9000; attempt++) {
        spin_lock(&g_rx_lock);
        int drain_rc = drain_rx_locked();
        if (g_state.resp_ready && g_state.resp_req_id == req_id) {
            uint32_t plen = g_state.resp_len;
            uint32_t avail = g_state.resp_avail;
            uint32_t copy_n = (out_buf && out_cap > 0U) ? (avail < out_cap ? avail : out_cap) : 0U;
            *out_res_kind = g_state.resp_kind;
            *out_res_word = g_state.resp_word;
            *out_len = plen;
            for (uint32_t i = 0; i < copy_n; i++) {
                out_buf[i] = g_rpc_resp_buf[i];
            }
            g_state.resp_ready = 0;
            spin_unlock(&g_rx_lock);
            spin_unlock(&g_rpc_call_lock);
            return 0;
        }
        spin_unlock(&g_rx_lock);
        if (drain_rc < 0) {
            spin_unlock(&g_rpc_call_lock);
            return drain_rc;
        }
        int64_t ready = rbt_syscall4(
            RBT_SYS_CHAN_POLL,
            (int64_t)g_state.chan_handle,
            RBT_CHAN_POLL_READABLE | RBT_CHAN_POLL_CLOSED,
            5000000LL, /* 5 ms blocking wait in kernel scheduler */
            0);
        if (ready < 0L) {
            spin_unlock(&g_rpc_call_lock);
            return -1;
        }
    }

    spin_unlock(&g_rpc_call_lock);
    return -110;
}

/* Read bytes from the last completed CapRpc response buffer starting at offset. */
int rbt_caprpc_read_resp(uint32_t offset, uint8_t *out_buf, uint32_t out_cap) {
    if (!out_buf && out_cap > 0U)
        return -22;
    spin_lock(&g_rx_lock);
    uint32_t avail = g_state.resp_avail;
    if (offset >= avail) {
        spin_unlock(&g_rx_lock);
        return 0;
    }
    uint32_t copy_n = avail - offset;
    if (copy_n > out_cap)
        copy_n = out_cap;
    for (uint32_t i = 0; i < copy_n; i++) {
        out_buf[i] = g_rpc_resp_buf[offset + i];
    }
    spin_unlock(&g_rx_lock);
    return (int)copy_n;
}

void rbt_surface_shutdown(void) {
    g_state.initialized = 0;
    g_state.chan_handle = 0ULL;
}
