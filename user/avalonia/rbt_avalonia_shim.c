/* Native rbt-os Surface/1 + MemPipe (RMP1) shim for Avalonia.RbtOs.
 *
 * Zero X11, zero Wayland, zero Fontconfig, zero Linux syscalls.
 * Exposes the exact C ABI consumed by NativeRbtOsSurfaceTransport:
 *   - rbt_surface_init(surface_cap, pipe_cap, out_info)
 *   - rbt_surface_present(x, y, w, h)
 *   - rbt_surface_set_title(utf8, len)
 *   - rbt_surface_poll_input(out_scalar, out_mods)
 *   - rbt_surface_shutdown()
 *
 * Wire ABI matches os/raw_surface.fs and rbt-compiler/ipc/MemPipe.fs (RMP1).
 */
#include <stddef.h>
#include <stdint.h>

/* Ring-3 capability syscall numbers (rbt-os UserProcess ABI). */
#define RBT_SYS_FUTEX_WAIT    0x1006L
#define RBT_SYS_PIPE_MAP      0x1022L
#define RBT_SYS_SURFACE_MAP   0x1023L

/* MemPipe message kinds (Guest <-> Host). */
#define RBT_MSG_PRESENT       1U
#define RBT_MSG_SET_TITLE     2U
#define RBT_MSG_INPUT         10U
#define RBT_MSG_CAPRPC_REQ    20U
#define RBT_MSG_CAPRPC_RESP   21U

#define RBT_INPUT_QUEUE_CAP   128U
#define RBT_CAPRPC_MAX_BODY   (16U * 1024U * 1024U)
#define RBT_CAPRPC_RESP_CAP   (1024U * 1024U)
#define RMP_FLAG_MORE         1U

/* RMP1 static header offsets (little-endian, matches MemPipe.fs). */
#define RMP_MAGIC             0x31504D52U /* "RMP1" */
#define RMP_VERSION           1U
#define RMP_OFF_MAGIC         0x000
#define RMP_OFF_VERSION       0x004
#define RMP_OFF_TOTAL_BYTES   0x008
#define RMP_OFF_CHUNK_SIZE    0x00C
#define RMP_OFF_CHUNK_COUNT   0x010
#define RMP_OFF_RING_CAP      0x014
#define RMP_OFF_RET_CAP       0x018
#define RMP_OFF_RET_A_SLOTS   0x01C
#define RMP_OFF_RET_B_SLOTS   0x020
#define RMP_OFF_DESC_TABLE    0x024
#define RMP_OFF_DATA_OFFSET   0x028
#define RMP_OFF_CLOSED        0x02C

#define RMP_OFF_RING_A_TO_B   0x040
#define RMP_OFF_RING_B_TO_A   0x4C0
#define RMP_OFF_RET_A_HDR     0x940
#define RMP_OFF_RET_B_HDR     0x9C0

#define RMP_RING_WRITE_HEAD   0x00
#define RMP_RING_READ_TAIL    0x40
#define RMP_RING_SLOTS        0x80
#define RMP_SLOT_SIZE         16U
#define RMP_DESC_SIZE         16U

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
    uint8_t *pipe_base;
    uint64_t pipe_bytes;
    uint32_t chunk_size;
    uint32_t chunk_count;
    uint32_t ring_cap;
    uint32_t ret_cap;
    uint32_t ret_a_slots_off;
    uint32_t ret_b_slots_off;
    uint32_t desc_table_off;
    uint32_t data_off;
    rbt_input_evt_t input_q[RBT_INPUT_QUEUE_CAP];
    uint32_t input_head;
    uint32_t input_tail;
    int resp_ready;
    int resp_assembling;
    uint32_t resp_hdr_got;
    uint8_t resp_hdr[20];
    uint32_t resp_write_off;
    uint32_t resp_req_id;
    uint32_t resp_kind;
    int64_t resp_word;
    uint32_t resp_len;
    int resp_truncated;
} rbt_surface_state_t;

static rbt_surface_state_t g_state;
static uint8_t g_rpc_resp_buf[RBT_CAPRPC_RESP_CAP];
static volatile int g_tx_lock;
static volatile int g_rx_lock;
static volatile int g_rpc_call_lock;
static uint32_t g_rpc_next_id = 1U;
static uint32_t g_rpc_wait_word = 0U;

static inline void spin_lock(volatile int *lock) {
    while (__sync_lock_test_and_set(lock, 1)) {
        __asm__ volatile("" ::: "memory");
    }
}

static inline void spin_unlock(volatile int *lock) {
    __sync_lock_release(lock);
}

#if defined(__x86_64__)
static inline int64_t rbt_syscall3(int64_t nr, int64_t a0, int64_t a1, int64_t a2) {
    int64_t ret;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"(nr), "D"(a0), "S"(a1), "d"(a2)
        : "rcx", "r11", "memory");
    return ret;
}

static inline void rbt_mem_barrier(void) {
    __asm__ volatile("mfence" ::: "memory");
}
#else
static inline int64_t rbt_syscall3(int64_t nr, int64_t a0, int64_t a1, int64_t a2) {
    (void)nr; (void)a0; (void)a1; (void)a2;
    return -38; /* -ENOSYS on non-x86_64 builds */
}

static inline void rbt_mem_barrier(void) {
    __sync_synchronize();
}
#endif

static inline uint32_t rd_u32(const uint8_t *base, uint32_t off) {
    return *(const volatile uint32_t *)(base + off);
}

static inline void wr_u32(uint8_t *base, uint32_t off, uint32_t val) {
    *(volatile uint32_t *)(base + off) = val;
}

static inline int32_t rd_i32(const uint8_t *base, uint32_t off) {
    return *(const volatile int32_t *)(base + off);
}

static inline void wr_i32(uint8_t *base, uint32_t off, int32_t val) {
    *(volatile int32_t *)(base + off) = val;
}

/* Guest acts as Peer B (sends on B->A, receives on A->B). */
static int pop_free_chunk_b(uint32_t *out_chunk) {
    uint8_t *p = g_state.pipe_base;
    uint32_t head = rd_u32(p, RMP_OFF_RET_B_HDR + RMP_RING_WRITE_HEAD);
    uint32_t tail = rd_u32(p, RMP_OFF_RET_B_HDR + RMP_RING_READ_TAIL);
    if (head == tail)
        return -1;
    rbt_mem_barrier();
    uint32_t mask = g_state.ret_cap - 1U;
    int32_t idx = rd_i32(p, g_state.ret_b_slots_off + (tail & mask) * 4U);
    rbt_mem_barrier();
    wr_u32(p, RMP_OFF_RET_B_HDR + RMP_RING_READ_TAIL, tail + 1U);
    if (idx < 0 || (uint32_t)idx >= g_state.chunk_count)
        return -1;
    *out_chunk = (uint32_t)idx;
    return 0;
}

static void return_chunk_to_a(uint32_t chunk_idx) {
    uint8_t *p = g_state.pipe_base;
    uint32_t head = rd_u32(p, RMP_OFF_RET_A_HDR + RMP_RING_WRITE_HEAD);
    uint32_t tail = rd_u32(p, RMP_OFF_RET_A_HDR + RMP_RING_READ_TAIL);
    if ((uint32_t)(head - tail) >= g_state.ret_cap)
        return;
    uint32_t mask = g_state.ret_cap - 1U;
    wr_i32(p, g_state.ret_a_slots_off + (head & mask) * 4U, (int32_t)chunk_idx);
    rbt_mem_barrier();
    wr_u32(p, RMP_OFF_RET_A_HDR + RMP_RING_WRITE_HEAD, head + 1U);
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

static uint32_t copy_from_two(
    uint8_t *dst,
    uint32_t dst_cap,
    const uint8_t *hdr,
    uint32_t hdr_len,
    uint32_t *hdr_off,
    const uint8_t *body,
    uint32_t body_len,
    uint32_t *body_off)
{
    uint32_t written = 0U;
    while (written < dst_cap && *hdr_off < hdr_len) {
        uint32_t rem_h = hdr_len - *hdr_off;
        uint32_t take = rem_h < (dst_cap - written) ? rem_h : (dst_cap - written);
        for (uint32_t i = 0; i < take; i++)
            dst[written + i] = hdr[*hdr_off + i];
        *hdr_off += take;
        written += take;
    }
    while (written < dst_cap && *body_off < body_len) {
        uint32_t rem_b = body_len - *body_off;
        uint32_t take = rem_b < (dst_cap - written) ? rem_b : (dst_cap - written);
        for (uint32_t i = 0; i < take; i++)
            dst[written + i] = body[*body_off + i];
        *body_off += take;
        written += take;
    }
    return written;
}

/* Send (hdr[0..hdr_len] || body[0..body_len]) over RMP1 B->A ring using
 * multi-chunk chains and RMP_FLAG_MORE continuation segments so messages
 * of any size (far exceeding 3900 B) transfer cleanly. */
static int send_message_b_to_a_vec(
    uint32_t kind,
    const uint8_t *hdr,
    uint32_t hdr_len,
    const uint8_t *body,
    uint32_t body_len)
{
    spin_lock(&g_tx_lock);
    if (!g_state.initialized || !g_state.pipe_base) {
        spin_unlock(&g_tx_lock);
        return -1;
    }
    if (g_state.chunk_size == 0U || g_state.ring_cap == 0U) {
        spin_unlock(&g_tx_lock);
        return -2;
    }

    uint8_t *p = g_state.pipe_base;
    if (rd_i32(p, RMP_OFF_CLOSED) != 0) {
        spin_unlock(&g_tx_lock);
        return -3;
    }

    uint32_t hdr_off = 0U;
    uint32_t body_off = 0U;
    uint32_t total_len = hdr_len + body_len;

    if (total_len == 0U) {
        int waits = 0;
        while (1) {
            if (rd_i32(p, RMP_OFF_CLOSED) != 0) {
                spin_unlock(&g_tx_lock);
                return -3;
            }
            uint32_t head = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD);
            uint32_t tail = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_READ_TAIL);
            if ((uint32_t)(head - tail) < g_state.ring_cap) {
                rbt_mem_barrier();
                uint32_t mask = g_state.ring_cap - 1U;
                uint32_t slot = RMP_OFF_RING_B_TO_A + RMP_RING_SLOTS + (head & mask) * RMP_SLOT_SIZE;
                wr_i32(p, slot + 0, -1);
                wr_i32(p, slot + 4, 0);
                wr_u32(p, slot + 8, kind);
                wr_u32(p, slot + 12, 0U);
                rbt_mem_barrier();
                wr_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD, head + 1U);
                spin_unlock(&g_tx_lock);
                return 0;
            }
            if (++waits > 45000) {
                spin_unlock(&g_tx_lock);
                return -4;
            }
            rbt_syscall3(RBT_SYS_FUTEX_WAIT, (int64_t)(uintptr_t)&g_rpc_wait_word, 0, 1000000LL);
        }
    }

    int waits = 0;
    while (hdr_off < hdr_len || body_off < body_len) {
        if (rd_i32(p, RMP_OFF_CLOSED) != 0) {
            spin_unlock(&g_tx_lock);
            return -3;
        }

        uint32_t head = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD);
        uint32_t tail = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_READ_TAIL);
        if ((uint32_t)(head - tail) >= g_state.ring_cap) {
            if (++waits > 45000) {
                spin_unlock(&g_tx_lock);
                return -4;
            }
            rbt_syscall3(RBT_SYS_FUTEX_WAIT, (int64_t)(uintptr_t)&g_rpc_wait_word, 0, 1000000LL);
            continue;
        }

        int32_t seg_head = -1;
        int32_t seg_tail = -1;
        uint32_t seg_bytes = 0U;

        while (hdr_off < hdr_len || body_off < body_len) {
            uint32_t cidx = 0U;
            if (pop_free_chunk_b(&cidx) != 0) {
                break;
            }
            uint32_t data_pos = g_state.data_off + cidx * g_state.chunk_size;
            uint32_t chunk_len = copy_from_two(
                p + data_pos, g_state.chunk_size,
                hdr, hdr_len, &hdr_off,
                body, body_len, &body_off);

            uint32_t d_off = g_state.desc_table_off + cidx * RMP_DESC_SIZE;
            wr_i32(p, d_off + 0, -1);
            wr_i32(p, d_off + 4, 0);
            wr_i32(p, d_off + 8, (int32_t)chunk_len);
            wr_u32(p, d_off + 12, 0U);

            if (seg_tail >= 0) {
                uint32_t prev_off = g_state.desc_table_off + (uint32_t)seg_tail * RMP_DESC_SIZE;
                wr_i32(p, prev_off + 0, (int32_t)cidx);
            } else {
                seg_head = (int32_t)cidx;
            }
            seg_tail = (int32_t)cidx;
            seg_bytes += chunk_len;
        }

        if (seg_head < 0) {
            if (++waits > 45000) {
                spin_unlock(&g_tx_lock);
                return -5;
            }
            rbt_syscall3(RBT_SYS_FUTEX_WAIT, (int64_t)(uintptr_t)&g_rpc_wait_word, 0, 1000000LL);
            continue;
        }

        uint32_t more = (hdr_off < hdr_len || body_off < body_len) ? RMP_FLAG_MORE : 0U;
        rbt_mem_barrier();
        uint32_t mask = g_state.ring_cap - 1U;
        uint32_t slot = RMP_OFF_RING_B_TO_A + RMP_RING_SLOTS + (head & mask) * RMP_SLOT_SIZE;
        wr_i32(p, slot + 0, seg_head);
        wr_i32(p, slot + 4, (int32_t)seg_bytes);
        wr_u32(p, slot + 8, kind);
        wr_u32(p, slot + 12, more);
        rbt_mem_barrier();
        wr_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD, head + 1U);
        waits = 0;
    }

    spin_unlock(&g_tx_lock);
    return 0;
}

static int send_message_b_to_a(uint32_t kind, const void *payload, uint32_t len) {
    return send_message_b_to_a_vec(kind, NULL, 0U, (const uint8_t *)payload, len);
}

/* Copy up to dst_cap bytes from a chunk chain starting at head_chunk. */
static uint32_t copy_chunk_chain(const uint8_t *p, int32_t head_chunk, int32_t total_len,
                                 uint8_t *dst, uint32_t dst_cap) {
    uint32_t copied = 0U;
    uint32_t remaining = (total_len > 0) ? (uint32_t)total_len : 0U;
    if (remaining > dst_cap)
        remaining = dst_cap;
    int32_t cur = head_chunk;
    while (cur >= 0 && (uint32_t)cur < g_state.chunk_count && copied < remaining) {
        uint32_t d_off = g_state.desc_table_off + (uint32_t)cur * RMP_DESC_SIZE;
        int32_t next = rd_i32(p, d_off + 0);
        int32_t off = rd_i32(p, d_off + 4);
        int32_t len = rd_i32(p, d_off + 8);
        if (off >= 0 && len > 0) {
            uint32_t take = (uint32_t)len;
            if (take > remaining - copied)
                take = remaining - copied;
            uint32_t data_pos = g_state.data_off + (uint32_t)cur * g_state.chunk_size + (uint32_t)off;
            for (uint32_t i = 0; i < take; i++) {
                dst[copied + i] = p[data_pos + i];
            }
            copied += take;
        }
        cur = next;
    }
    return copied;
}

/* Caller must hold g_rx_lock. Returns 0 normally, <0 if pipe closed/uninit. */
static int drain_a_to_b_locked(void) {
    if (!g_state.initialized || !g_state.pipe_base)
        return -1;

    uint8_t *p = g_state.pipe_base;
    while (1) {
        uint32_t head = rd_u32(p, RMP_OFF_RING_A_TO_B + RMP_RING_WRITE_HEAD);
        uint32_t tail = rd_u32(p, RMP_OFF_RING_A_TO_B + RMP_RING_READ_TAIL);
        if (head == tail)
            return rd_i32(p, RMP_OFF_CLOSED) != 0 ? -2 : 0;

        rbt_mem_barrier();
        uint32_t mask = g_state.ring_cap - 1U;
        uint32_t slot = RMP_OFF_RING_A_TO_B + RMP_RING_SLOTS + (tail & mask) * RMP_SLOT_SIZE;
        int32_t head_chunk = rd_i32(p, slot + 0);
        int32_t total_len = rd_i32(p, slot + 4);
        uint32_t kind = rd_u32(p, slot + 8);
        uint32_t flags = rd_u32(p, slot + 12);
        rbt_mem_barrier();
        wr_u32(p, RMP_OFF_RING_A_TO_B + RMP_RING_READ_TAIL, tail + 1U);

        if (kind == RBT_MSG_INPUT && head_chunk >= 0 && total_len >= 8) {
            uint8_t evbuf[8];
            if (copy_chunk_chain(p, head_chunk, 8, evbuf, sizeof(evbuf)) == 8U) {
                uint32_t next_h = g_state.input_head + 1U;
                if ((uint32_t)(next_h - g_state.input_tail) <= RBT_INPUT_QUEUE_CAP) {
                    uint32_t qi = g_state.input_head & (RBT_INPUT_QUEUE_CAP - 1U);
                    g_state.input_q[qi].scalar = (int32_t)rd_u32_le(evbuf + 0);
                    g_state.input_q[qi].mods = (int32_t)rd_u32_le(evbuf + 4);
                    g_state.input_head = next_h;
                }
            }
        } else if (kind == RBT_MSG_CAPRPC_RESP) {
            if (!g_state.resp_assembling) {
                g_state.resp_assembling = 1;
                g_state.resp_hdr_got = 0U;
                g_state.resp_write_off = 0U;
                g_state.resp_truncated = 0;
            }
            int32_t cur_c = head_chunk;
            int32_t seg_rem = total_len;
            while (cur_c >= 0 && (uint32_t)cur_c < g_state.chunk_count && seg_rem > 0) {
                uint32_t d_off = g_state.desc_table_off + (uint32_t)cur_c * RMP_DESC_SIZE;
                int32_t next = rd_i32(p, d_off + 0);
                int32_t off = rd_i32(p, d_off + 4);
                int32_t len = rd_i32(p, d_off + 8);
                if (off >= 0 && len > 0) {
                    uint32_t take = (uint32_t)len;
                    if (take > (uint32_t)seg_rem)
                        take = (uint32_t)seg_rem;
                    uint32_t data_pos = g_state.data_off + (uint32_t)cur_c * g_state.chunk_size + (uint32_t)off;
                    uint32_t idx = 0U;
                    while (idx < take && g_state.resp_hdr_got < 20U) {
                        g_state.resp_hdr[g_state.resp_hdr_got++] = p[data_pos + idx];
                        idx++;
                    }
                    uint32_t body_take = take - idx;
                    if (body_take > 0U) {
                        uint32_t avail_buf = (g_state.resp_write_off < RBT_CAPRPC_RESP_CAP)
                                                 ? (RBT_CAPRPC_RESP_CAP - g_state.resp_write_off)
                                                 : 0U;
                        uint32_t copy_n = body_take < avail_buf ? body_take : avail_buf;
                        for (uint32_t i = 0; i < copy_n; i++) {
                            g_rpc_resp_buf[g_state.resp_write_off + i] = p[data_pos + idx + i];
                        }
                        if (copy_n < body_take)
                            g_state.resp_truncated = 1;
                        g_state.resp_write_off += copy_n;
                    }
                    seg_rem -= (int32_t)take;
                }
                cur_c = next;
            }
            if ((flags & RMP_FLAG_MORE) == 0U) {
                g_state.resp_assembling = 0;
                if (g_state.resp_hdr_got >= 20U) {
                    uint32_t req_id = rd_u32_le(g_state.resp_hdr + 0);
                    uint32_t rkind = rd_u32_le(g_state.resp_hdr + 4);
                    int64_t rword = rd_i64_le(g_state.resp_hdr + 8);
                    uint32_t plen = rd_u32_le(g_state.resp_hdr + 16);
                    if (plen > g_state.resp_write_off && !g_state.resp_truncated)
                        plen = g_state.resp_write_off;
                    g_state.resp_req_id = req_id;
                    g_state.resp_kind = rkind;
                    g_state.resp_word = rword;
                    g_state.resp_len = plen;
                    g_state.resp_ready = 1;
                }
            }
        }

        /* Release entire chunk chain back to Peer A. */
        int32_t cur = head_chunk;
        while (cur >= 0 && (uint32_t)cur < g_state.chunk_count) {
            uint32_t d_off = g_state.desc_table_off + (uint32_t)cur * RMP_DESC_SIZE;
            int32_t next = rd_i32(p, d_off + 0);
            return_chunk_to_a((uint32_t)cur);
            cur = next;
        }
    }
}

int rbt_surface_init(uint64_t surface_cap, uint64_t pipe_cap, rbt_pal_surface_info_t *out_info) {
    if (!out_info)
        return -22;

    if (rbt_syscall3(RBT_SYS_SURFACE_MAP, (int64_t)surface_cap, (int64_t)out_info, 0) != 0)
        return -1;

    uint64_t pipe_va = 0;
    uint64_t pipe_bytes = 0;
    if (rbt_syscall3(RBT_SYS_PIPE_MAP, (int64_t)pipe_cap, (int64_t)&pipe_va, (int64_t)&pipe_bytes) != 0)
        return -2;

    if (!pipe_va || pipe_bytes < 4096ULL)
        return -3;

    uint8_t *p = (uint8_t *)(uintptr_t)pipe_va;
    if (rd_u32(p, RMP_OFF_MAGIC) != RMP_MAGIC || rd_u32(p, RMP_OFF_VERSION) != RMP_VERSION)
        return -4;

    g_state.info = *out_info;
    g_state.pipe_base = p;
    g_state.pipe_bytes = pipe_bytes;
    g_state.chunk_size = rd_u32(p, RMP_OFF_CHUNK_SIZE);
    g_state.chunk_count = rd_u32(p, RMP_OFF_CHUNK_COUNT);
    g_state.ring_cap = rd_u32(p, RMP_OFF_RING_CAP);
    g_state.ret_cap = rd_u32(p, RMP_OFF_RET_CAP);
    g_state.ret_a_slots_off = rd_u32(p, RMP_OFF_RET_A_SLOTS);
    g_state.ret_b_slots_off = rd_u32(p, RMP_OFF_RET_B_SLOTS);
    g_state.desc_table_off = rd_u32(p, RMP_OFF_DESC_TABLE);
    g_state.data_off = rd_u32(p, RMP_OFF_DATA_OFFSET);
    g_state.input_head = 0U;
    g_state.input_tail = 0U;
    g_state.resp_ready = 0;
    g_state.resp_assembling = 0;
    g_state.resp_hdr_got = 0U;
    g_state.resp_write_off = 0U;
    g_state.resp_truncated = 0;
    g_state.initialized = 1;
    return 0;
}

int rbt_surface_present(int32_t x, int32_t y, int32_t w, int32_t h) {
    int32_t rect[4] = { x, y, w, h };
    return send_message_b_to_a(RBT_MSG_PRESENT, rect, sizeof(rect));
}

int rbt_surface_set_title(const uint8_t *utf8, int32_t len) {
    if (!utf8 || len < 0)
        return -22;
    return send_message_b_to_a(RBT_MSG_SET_TITLE, utf8, (uint32_t)len);
}

/* Returns 1 if an input event was dequeued, 0 if idle, <0 on error/close. */
int rbt_surface_poll_input(int32_t *out_scalar, int32_t *out_mods) {
    if (!out_scalar || !out_mods)
        return -22;
    *out_scalar = 0;
    *out_mods = 0;

    spin_lock(&g_rx_lock);
    int rc = drain_a_to_b_locked();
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

/* Synchronous ring-3 -> ring-0 CapRpc call multiplexed over the MemPipe.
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
    if (!g_state.initialized || !g_state.pipe_base)
        return -1;

    spin_lock(&g_rpc_call_lock);
    uint32_t req_id = g_rpc_next_id++;
    if (req_id == 0U)
        req_id = g_rpc_next_id++;

    spin_lock(&g_rx_lock);
    g_state.resp_ready = 0;
    g_state.resp_assembling = 0;
    g_state.resp_hdr_got = 0U;
    g_state.resp_write_off = 0U;
    g_state.resp_truncated = 0;
    spin_unlock(&g_rx_lock);

    uint8_t req_hdr[24];
    wr_u32_le(req_hdr + 0, req_id);
    wr_u32_le(req_hdr + 4, handle);
    wr_u32_le(req_hdr + 8, (uint32_t)method_id);
    wr_u32_le(req_hdr + 12, arg_kind);
    wr_i64_le(req_hdr + 16, arg_word);

    int send_rc = send_message_b_to_a_vec(RBT_MSG_CAPRPC_REQ, req_hdr, 24U, arg_buf, arg_len);
    if (send_rc != 0) {
        spin_unlock(&g_rpc_call_lock);
        return send_rc;
    }

    for (int attempt = 0; attempt < 45000; attempt++) {
        spin_lock(&g_rx_lock);
        int drain_rc = drain_a_to_b_locked();
        if (g_state.resp_ready && g_state.resp_req_id == req_id) {
            uint32_t plen = g_state.resp_len;
            uint32_t avail = plen < g_state.resp_write_off ? plen : g_state.resp_write_off;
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
        rbt_syscall3(RBT_SYS_FUTEX_WAIT, (int64_t)(uintptr_t)&g_rpc_wait_word, 0, 1000000LL);
    }

    spin_unlock(&g_rpc_call_lock);
    return -110;
}

/* Read bytes from the last completed CapRpc response buffer starting at offset.
 * Allows callers with smaller initial buffers to fetch full multi-segment payloads. */
int rbt_caprpc_read_resp(uint32_t offset, uint8_t *out_buf, uint32_t out_cap) {
    if (!out_buf && out_cap > 0U)
        return -22;
    spin_lock(&g_rx_lock);
    uint32_t avail = g_state.resp_write_off;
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
    if (g_state.initialized && g_state.pipe_base) {
        wr_i32(g_state.pipe_base, RMP_OFF_CLOSED, 1);
        rbt_mem_barrier();
    }
    g_state.initialized = 0;
    g_state.pipe_base = NULL;
    g_state.pipe_bytes = 0;
}
