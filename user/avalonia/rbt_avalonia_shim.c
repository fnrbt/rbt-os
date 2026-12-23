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
#define RBT_SYS_PIPE_MAP      0x1022L
#define RBT_SYS_SURFACE_MAP   0x1023L

/* MemPipe message kinds (Guest <-> Host). */
#define RBT_MSG_PRESENT       1U
#define RBT_MSG_SET_TITLE     2U
#define RBT_MSG_INPUT         10U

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
} rbt_surface_state_t;

static rbt_surface_state_t g_state;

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

static int send_message_b_to_a(uint32_t kind, const void *payload, uint32_t len) {
    if (!g_state.initialized || !g_state.pipe_base)
        return -1;
    if (len > g_state.chunk_size)
        return -2;

    uint8_t *p = g_state.pipe_base;
    if (rd_i32(p, RMP_OFF_CLOSED) != 0)
        return -3;

    uint32_t head = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD);
    uint32_t tail = rd_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_READ_TAIL);
    if ((uint32_t)(head - tail) >= g_state.ring_cap)
        return -4;

    int32_t head_chunk = -1;
    if (len > 0) {
        uint32_t cidx = 0;
        if (pop_free_chunk_b(&cidx) != 0)
            return -5;
        uint32_t data_pos = g_state.data_off + cidx * g_state.chunk_size;
        const uint8_t *src = (const uint8_t *)payload;
        for (uint32_t i = 0; i < len; i++)
            p[data_pos + i] = src[i];

        uint32_t d_off = g_state.desc_table_off + cidx * RMP_DESC_SIZE;
        wr_i32(p, d_off + 0, -1);
        wr_i32(p, d_off + 4, 0);
        wr_i32(p, d_off + 8, (int32_t)len);
        wr_u32(p, d_off + 12, 0U);
        head_chunk = (int32_t)cidx;
    }

    rbt_mem_barrier();
    uint32_t mask = g_state.ring_cap - 1U;
    uint32_t slot = RMP_OFF_RING_B_TO_A + RMP_RING_SLOTS + (head & mask) * RMP_SLOT_SIZE;
    wr_i32(p, slot + 0, head_chunk);
    wr_i32(p, slot + 4, (int32_t)len);
    wr_u32(p, slot + 8, kind);
    wr_u32(p, slot + 12, 0U);
    rbt_mem_barrier();
    wr_u32(p, RMP_OFF_RING_B_TO_A + RMP_RING_WRITE_HEAD, head + 1U);
    return 0;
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
        rbt_mem_barrier();
        wr_u32(p, RMP_OFF_RING_A_TO_B + RMP_RING_READ_TAIL, tail + 1U);

        int got_input = 0;
        if (kind == RBT_MSG_INPUT && head_chunk >= 0 && total_len >= 8) {
            uint32_t cidx = (uint32_t)head_chunk;
            uint32_t data_pos = g_state.data_off + cidx * g_state.chunk_size;
            *out_scalar = rd_i32(p, data_pos + 0);
            *out_mods = rd_i32(p, data_pos + 4);
            got_input = 1;
        }

        /* Release entire chunk chain back to Peer A. */
        int32_t cur = head_chunk;
        while (cur >= 0 && (uint32_t)cur < g_state.chunk_count) {
            uint32_t d_off = g_state.desc_table_off + (uint32_t)cur * RMP_DESC_SIZE;
            int32_t next = rd_i32(p, d_off + 0);
            return_chunk_to_a((uint32_t)cur);
            cur = next;
        }

        if (got_input)
            return 1;
    }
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
