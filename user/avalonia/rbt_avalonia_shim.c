/* Native rbt-os Surface/1 + zero-syscall rbt_ring / OsChan shim for Avalonia.RbtOs.
 *
 * Zero X11, zero Wayland, zero Fontconfig, zero Linux syscalls, zero raw `syscall`
 * instructions (all kernel transitions stay strictly in rbt_pal_*).
 *
 * When a 35-page rbt_ring SPSC shared mapping is attached (via rbt_surface_init_ring
 * or pre-attached on `chan_cap` via rbt_pal_chan_attach_ring), per-frame present,
 * input polling, title updates, and CapRpc calls execute directly in Ring-3 memory
 * with ZERO RBT_SYS_CHAN_* syscalls (0x10B0 doorbell ONLY when peer is parked).
 * Double-buffered shared surface pages allow zero-copy front/back buffer swaps.
 */
#include "../dotnet-pal/rbt_pal.h"

/* OsChan poll readiness bits (matches os/chan.fs). */
#define RBT_CHAN_POLL_READABLE 1U
#define RBT_CHAN_POLL_CLOSED   4U
#define RBT_CHAN_POLL_FUTEX    16U
#define RBT_EINTR              4
#define RBT_RING_INLINE_MAX    4080U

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
    int use_ring;
    rbt_pal_surface_info_t info;
    uint64_t chan_handle;
    /* Shared double-buffered surface pages (zero-copy front/back flip). */
    void *buffers[2];
    uint32_t front_idx;
    int double_buffered;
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

/* Each consumer has one sticky notification. In ring mode, poll checks shared
 * cursors in Ring-3 first (zero syscalls) and enters 0x10B0 WAIT only when parked. */
static void notify(uint32_t *word) {
    if (!__atomic_exchange_n(word, 1U, __ATOMIC_RELEASE))
        (void)rbt_pal_futex_wake(word, 1);
}

static int64_t wait_rx(uint32_t *word, int64_t timeout_ns) {
    if (g_state.use_ring) {
        if (word != NULL && __atomic_load_n(word, __ATOMIC_ACQUIRE) != 0U)
            return 1L;
        int64_t ready = rbt_pal_ring_poll(
            g_state.chan_handle,
            RBT_CHAN_POLL_READABLE,
            timeout_ns == 0L ? 0ULL : (uint64_t)timeout_ns);
        if (ready < 0L)
            return -(*rbt_pal_errno());
        return ready;
    }
    int64_t rc = rbt_pal_chan_poll_futex(
        g_state.chan_handle,
        RBT_CHAN_POLL_READABLE | RBT_CHAN_POLL_CLOSED | RBT_CHAN_POLL_FUTEX,
        timeout_ns,
        word);
    if (rc < 0L)
        return -(*rbt_pal_errno());
    return rc;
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
    return rc != (int64_t)RBT_CHAN_POLL_CLOSED;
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

    const uint8_t *send_ptr = hdr;
    if (body_len > 0U) {
        for (uint32_t i = 0; i < hdr_len; i++)
            g_rpc_tx_buf[i] = hdr[i];
        for (uint32_t i = 0; i < body_len; i++)
            g_rpc_tx_buf[hdr_len + i] = body[i];
        send_ptr = g_rpc_tx_buf;
    }

    int64_t rc;
    if (g_state.use_ring && total <= RBT_RING_INLINE_MAX) {
        rc = rbt_pal_ring_send(g_state.chan_handle, tag, send_ptr, total);
    } else {
        rc = rbt_pal_chan_send(g_state.chan_handle, tag, send_ptr, total);
    }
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
        int64_t rc;
        if (g_state.use_ring) {
            rc = rbt_pal_ring_recv(
                g_state.chan_handle,
                &tag,
                g_rpc_rx_tmp,
                sizeof(g_rpc_rx_tmp));
        } else {
            rc = rbt_pal_chan_recv(
                g_state.chan_handle,
                &tag,
                g_rpc_rx_tmp,
                sizeof(g_rpc_rx_tmp));
        }
        if (rc < 0L) {
            int err = *rbt_pal_errno();
            if (err == RBT_EAGAIN) {
                return 0;
            }
            if (err == RBT_ENOMEM) {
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

static void surface_state_reset(uint64_t chan_cap, const rbt_pal_surface_info_t *info, int use_ring) {
    g_state.info = *info;
    g_state.chan_handle = chan_cap;
    g_state.use_ring = use_ring;
    g_state.buffers[0] = (void *)(uintptr_t)info->fb_va;
    g_state.buffers[1] = NULL;
    g_state.front_idx = 0U;
    g_state.double_buffered = 0;
    uint64_t frame_bytes = (uint64_t)info->stride * (uint64_t)info->height;
    if (info->fb_va != 0ULL && frame_bytes > 0ULL && (uint64_t)info->size_bytes >= frame_bytes * 2ULL) {
        g_state.buffers[1] = (void *)(uintptr_t)(info->fb_va + frame_bytes);
        g_state.double_buffered = 1;
    }
    g_state.input_head = 0U;
    g_state.input_tail = 0U;
    g_state.resp_ready = 0;
    g_state.resp_req_id = 0U;
    g_state.resp_kind = 0U;
    g_state.resp_word = 0L;
    g_state.resp_len = 0U;
    g_state.resp_avail = 0U;
    g_state.initialized = 1;
}

int rbt_surface_init_ring(
    uint64_t surface_cap,
    uint64_t chan_cap,
    void *ring_base,
    rbt_pal_surface_info_t *out_info)
{
    if (!out_info || !ring_base)
        return -22;

    if (surface_cap != 0ULL) {
        if (rbt_pal_surface_map(surface_cap, out_info) != 0)
            return -1;
    }

    if (rbt_pal_chan_attach_ring(chan_cap, ring_base) != 0)
        return -2;

    surface_state_reset(chan_cap, out_info, 1);
    return 0;
}

int rbt_surface_init(uint64_t surface_cap, uint64_t chan_cap, rbt_pal_surface_info_t *out_info) {
    if (!out_info)
        return -22;

    if (rbt_pal_surface_map(surface_cap, out_info) != 0)
        return -1;

    int use_ring = rbt_pal_chan_has_ring(chan_cap);
    if (!use_ring) {
        int64_t poll_rc = rbt_pal_chan_poll(chan_cap, 0U, 0ULL);
        if (poll_rc < 0L)
            return -2;
    }

    surface_state_reset(chan_cap, out_info, use_ring);
    return 0;
}

/* Attach explicit double-buffered shared surface pages for zero-copy flips. */
int rbt_surface_attach_buffers(void *front_fb, void *back_fb, uint32_t width, uint32_t height, uint32_t stride) {
    if (!front_fb || !back_fb || width == 0U || height == 0U || stride < width * 4U)
        return -22;
    g_state.buffers[0] = front_fb;
    g_state.buffers[1] = back_fb;
    g_state.front_idx = 0U;
    g_state.double_buffered = 1;
    g_state.info.fb_va = (uint64_t)(uintptr_t)front_fb;
    g_state.info.width = width;
    g_state.info.height = height;
    g_state.info.stride = stride;
    g_state.info.size_bytes = stride * height;
    return 0;
}

void *rbt_surface_back_buffer(void) {
    if (!g_state.initialized)
        return NULL;
    if (g_state.double_buffered)
        return g_state.buffers[g_state.front_idx ^ 1U];
    return g_state.buffers[0];
}

int rbt_surface_present(int32_t x, int32_t y, int32_t w, int32_t h) {
    if (g_state.double_buffered) {
        uint32_t next_front = g_state.front_idx ^ 1U;
        __atomic_thread_fence(__ATOMIC_RELEASE);
        g_state.front_idx = next_front;
        g_state.info.fb_va = (uint64_t)(uintptr_t)g_state.buffers[next_front];
        int32_t rect_buf[5] = { x, y, w, h, (int32_t)next_front };
        return send_chan_msg(RBT_MSG_PRESENT, rect_buf, sizeof(rect_buf));
    }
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

/* Synchronous ring-3 -> host CapRpc call multiplexed over rbt_ring (or OsChan).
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

    uint64_t start = 0ULL, now = 0ULL;
    if (!g_state.use_ring) {
        if (rbt_pal_clock_now_ns(&start) != 0) {
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return -1;
        }
    }
    const uint64_t deadline = start + 45000000000ULL;
    uint32_t ring_spins = 0U;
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
        if (drain_rc < 0) {
            rbt_pal_mutex_unlock(&g_rpc_call_lock);
            return drain_rc;
        }
        if (g_state.use_ring) {
            /* Adaptive Ring-3 poll (0 syscalls) for fast Ring-3<->Ring-3 replies;
             * parks via 0x10B0 WAIT only after spin budget expires. */
            int64_t ready = wait_rx(&g_rpc_wake, 0L);
            if (ready == 0L) {
                if (ring_spins < 65536U) {
                    ring_spins++;
                    __asm__ volatile("pause" ::: "memory");
                    continue;
                }
                ready = wait_rx(&g_rpc_wake, 10000000L);
                ring_spins = 0U;
            } else {
                ring_spins = 0U;
            }
            if ((ready < 0 && ready != -RBT_EINTR) || ready == (int64_t)RBT_CHAN_POLL_CLOSED) {
                rbt_pal_mutex_unlock(&g_rpc_call_lock);
                return -1;
            }
        } else {
            if (rbt_pal_clock_now_ns(&now) != 0) {
                rbt_pal_mutex_unlock(&g_rpc_call_lock);
                return -1;
            }
            if (now >= deadline) {
                rbt_pal_mutex_unlock(&g_rpc_call_lock);
                return -110;
            }
            int64_t ready = wait_rx(&g_rpc_wake, (int64_t)(deadline - now));
            if ((ready < 0 && ready != -RBT_EINTR) || ready == (int64_t)RBT_CHAN_POLL_CLOSED) {
                rbt_pal_mutex_unlock(&g_rpc_call_lock);
                return -1;
            }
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
    if (g_state.use_ring && g_state.chan_handle != 0ULL) {
        (void)rbt_pal_chan_detach_ring(g_state.chan_handle);
    }
    g_state.initialized = 0;
    g_state.use_ring = 0;
    g_state.double_buffered = 0;
    g_state.chan_handle = 0ULL;
    g_state.buffers[0] = NULL;
    g_state.buffers[1] = NULL;
}
