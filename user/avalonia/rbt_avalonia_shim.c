/* Native rbt-os Surface/1 + unified OsChan (CHN1) shim for Avalonia.RbtOs.
 *
 * Zero X11, zero Wayland, zero Fontconfig, zero Linux syscalls, zero MemPipe/RMP1.
 * Exposes the exact C ABI consumed by NativeRbtOsSurfaceTransport / RbtOsFontSource /
 * NativeMemPipeCapRpcClient:
 *   - rbt_surface_init(surface_cap, chan_cap, out_info)
 *   - rbt_surface_present(x, y, w, h)
 *   - rbt_surface_set_title(utf8, len)
 *   - rbt_surface_poll_input(out_scalar, out_mods)
 *   - rbt_surface_wait(timeout_ms), rbt_surface_wake()
 *   - rbt_caprpc_call(...)
 *   - rbt_caprpc_read_resp(offset, out_buf, out_cap)
 *   - rbt_surface_shutdown()
 *
 * Wire ABI matches lib/graphics/raw_surface.fs and os/chan.fs (RBT_SYS_CHAN_* syscalls).
 */
#include "../dotnet-pal/rbt_pal.h"

/* OsChan poll readiness bits (matches os/chan.fs). */
#define RBT_CHAN_POLL_READABLE 1L
#define RBT_CHAN_POLL_CLOSED   4L
#define RBT_CHAN_POLL_FUTEX   16L
#define RBT_EINTR              4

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
static uint32_t g_tx_lock;
static uint32_t g_rx_lock;
static uint32_t g_rpc_call_lock;
static uint32_t g_rpc_next_id = 1U;
static uint32_t g_ui_wake;
static uint32_t g_rpc_wake;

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

/* Each consumer has one sticky notification. CHAN_POLL checks the word
 * before parking on its address, including when the channel is empty. */
static void notify(uint32_t *word) {
    if (!__atomic_exchange_n(word, 1U, __ATOMIC_RELEASE))
        (void)rbt_pal_futex_wake(word, 1);
}

static int64_t wait_rx(uint32_t *word, int64_t timeout_ns) {
    return rbt_syscall4(RBT_SYS_CHAN_POLL, (int64_t)g_state.chan_handle,
        RBT_CHAN_POLL_READABLE | RBT_CHAN_POLL_CLOSED | RBT_CHAN_POLL_FUTEX,
        timeout_ns, (int64_t)(uintptr_t)word);
}

void rbt_surface_wake(void) {
    notify(&g_ui_wake);
}

/* Return 1 for work/deadline, 0 for disconnect, negative for errors. */
int rbt_surface_wait(int32_t timeout_ms) {
    if (__atomic_exchange_n(&g_ui_wake, 0U, __ATOMIC_ACQUIRE))
        return 1;
    int64_t rc = wait_rx(&g_ui_wake, timeout_ms < 0 ? -1LL : (int64_t)timeout_ms * 1000000LL);
    if (rc < 0)
        return rc == -RBT_EINTR ? 1 : (int)rc;
    return rc != RBT_CHAN_POLL_CLOSED;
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
    rbt_pal_mutex_lock(&g_tx_lock);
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
    rbt_pal_mutex_unlock(&g_tx_lock);
    return (rc >= 0L) ? 0 : -1;
}

static int send_chan_msg(uint32_t tag, const void *data, uint32_t len) {
    return send_chan_msg_vec(tag, (const uint8_t *)data, len, NULL, 0U);
}

/* Caller holds g_rx_lock. Returns 0 on idle/ok, <0 on closed/error. */
static int drain_rx_locked(int for_rpc) {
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
        if (rc == -RBT_EAGAIN) {
            return 0;
        }
        if (rc < 0L) {
            if (rc == -RBT_ENOMEM) {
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
                if (for_rpc)
                    notify(&g_ui_wake);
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
            if (!for_rpc)
                notify(&g_rpc_wake);
        }
    }
    return 0;
}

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

    rbt_pal_mutex_lock(&g_rx_lock);
    int rc = g_state.input_head == g_state.input_tail ? drain_rx_locked(0) : 0;
    if (g_state.input_head != g_state.input_tail) {
        uint32_t qi = g_state.input_tail & (RBT_INPUT_QUEUE_CAP - 1U);
        *out_scalar = g_state.input_q[qi].scalar;
        *out_mods = g_state.input_q[qi].mods;
        g_state.input_tail++;
        rbt_pal_mutex_unlock(&g_rx_lock);
        return 1;
    }
    rbt_pal_mutex_unlock(&g_rx_lock);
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

    rbt_pal_mutex_lock(&g_rpc_call_lock);
    uint32_t req_id = g_rpc_next_id++;
    if (req_id == 0U)
        req_id = g_rpc_next_id++;

    rbt_pal_mutex_lock(&g_rx_lock);
    g_state.resp_ready = 0;
    g_state.resp_avail = 0U;
    rbt_pal_mutex_unlock(&g_rx_lock);

    uint8_t req_hdr[24];
    wr_u32_le(req_hdr + 0, req_id);
    wr_u32_le(req_hdr + 4, handle);
    wr_u32_le(req_hdr + 8, (uint32_t)method_id);
    wr_u32_le(req_hdr + 12, arg_kind);
    wr_i64_le(req_hdr + 16, arg_word);

    int send_rc = send_chan_msg_vec(RBT_MSG_CAPRPC_REQ, req_hdr, 24U, arg_buf, arg_len);
    if (send_rc != 0) {
        rbt_pal_mutex_unlock(&g_rpc_call_lock);
        return send_rc;
    }

    uint64_t start, now;
    if (rbt_pal_clock_now_ns(&start) != 0) {
        rbt_pal_mutex_unlock(&g_rpc_call_lock);
        return -1;
    }
    const uint64_t deadline = start + 45000000000ULL;
    for (;;) {
        rbt_pal_mutex_lock(&g_rx_lock);
        __atomic_store_n(&g_rpc_wake, 0U, __ATOMIC_RELAXED);
        int drain_rc = drain_rx_locked(1);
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
            rbt_pal_mutex_unlock(&g_rx_lock);
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return 0;
        }
        rbt_pal_mutex_unlock(&g_rx_lock);
        if (drain_rc < 0 || rbt_pal_clock_now_ns(&now) != 0) {
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return drain_rc < 0 ? drain_rc : -1;
        }
        if (now >= deadline) {
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return -110;
        }
        int64_t ready = wait_rx(&g_rpc_wake, (int64_t)(deadline - now));
        if ((ready < 0 && ready != -RBT_EINTR) || ready == RBT_CHAN_POLL_CLOSED) {
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return -1;
        }
    }
}

/* Read bytes from the last completed CapRpc response buffer starting at offset. */
int rbt_caprpc_read_resp(uint32_t offset, uint8_t *out_buf, uint32_t out_cap) {
    if (!out_buf && out_cap > 0U)
        return -22;
    rbt_pal_mutex_lock(&g_rx_lock);
    uint32_t avail = g_state.resp_avail;
    if (offset >= avail) {
        rbt_pal_mutex_unlock(&g_rx_lock);
        return 0;
    }
    uint32_t copy_n = avail - offset;
    if (copy_n > out_cap)
        copy_n = out_cap;
    for (uint32_t i = 0; i < copy_n; i++) {
        out_buf[i] = g_rpc_resp_buf[offset + i];
    }
    rbt_pal_mutex_unlock(&g_rx_lock);
    return (int)copy_n;
}

void rbt_surface_shutdown(void) {
    g_state.initialized = 0;
    g_state.chan_handle = 0ULL;
}
