/* Exercise the native diagnostic's SDMA -> PM4 dependency through amdgpu CS. */
#include <drm/amdgpu_drm.h>
#include <errno.h>
#include <fcntl.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

enum {
    PAGE_BYTES = 4096, COPY_BYTES = 1024,
    SOURCE = 0, BRIDGE = COPY_BYTES, OUTPUT = 2 * COPY_BYTES,
    SDMA_FENCE = 3 * COPY_BYTES, GFX_FENCE = SDMA_FENCE + 4, MARKER = GFX_FENCE + 4,
    SDMA_IB = SDMA_FENCE + 128, GFX_IB = SDMA_FENCE + 256,
    SDMA_DW = 16, GFX_DW = 32,
    IMAGE_BYTES = 2 * PAGE_BYTES,
    IMAGE_SRC = PAGE_BYTES, IMAGE_DST = IMAGE_SRC + IMAGE_BYTES,
    IMAGE_OUT = IMAGE_DST + IMAGE_BYTES,
    FRAME = IMAGE_OUT + IMAGE_BYTES, WIDTH = 1024, HEIGHT = 768, PITCH = 1088,
    FRAME_BYTES = PITCH * HEIGHT * 4, BO_BYTES = FRAME + FRAME_BYTES,
};

static const uint64_t gpu_va = UINT64_C(0x100000000);

static void fail(const char *reason)
{
    fprintf(stderr, "VEGA-LINUX FAIL %s\n", reason);
    exit(EXIT_FAILURE);
}

static void ioctl_ok(int fd, unsigned long request, void *arg, const char *name)
{
    int rc;
    do {
        rc = ioctl(fd, request, arg);
    } while (rc < 0 && errno == EINTR);
    if (rc < 0) {
        perror(name);
        fail("amdgpu ioctl");
    }
}

static uint64_t monotonic_ns(void)
{
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
        fail("clock_gettime");
    return (uint64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
}

static uint32_t pattern(uint32_t offset, uint32_t mask)
{
    return 0x4ad51ce1u ^ (offset * 0x1010193u) ^ mask;
}

static void fill(volatile uint32_t *mem, uint32_t base, uint32_t mask)
{
    for (uint32_t off = 0; off < COPY_BYTES; off += 4)
        mem[(base + off) / 4] = pattern(off, mask);
}

static bool matches(const volatile uint32_t *mem, uint32_t base, uint32_t mask)
{
    for (uint32_t off = 0; off < COPY_BYTES; off += 4) {
        if (mem[(base + off) / 4] != pattern(off, mask))
            return false;
    }
    return true;
}

static uint32_t pm4(unsigned opcode, unsigned dwords)
{
    return 0xc0000000u | ((dwords - 2) << 16) | (opcode << 8);
}

static void emit_ibs(volatile uint32_t *mem, uint32_t sdma_seq, uint32_t gfx_seq)
{
    uint32_t lo = (uint32_t)gpu_va;
    uint32_t hi = gpu_va >> 32;
    const uint32_t sdma[SDMA_DW] = {
        1, COPY_BYTES - 1, 0, lo + SOURCE, hi, lo + BRIDGE, hi, // COPY_LINEAR
        5, lo + SDMA_FENCE, hi, sdma_seq,                       // FENCE, then NOPs
    };
    const uint32_t gfx[] = {
        pm4(0x37, 5), (1u << 20) | (5u << 8), lo + MARKER, hi, gfx_seq, // WRITE_DATA, confirm
        pm4(0x3c, 7), 0x13, lo + SDMA_FENCE, hi, sdma_seq, UINT32_MAX, 0x20, // WAIT_REG_MEM
        pm4(0x50, 7), 1u << 31, lo + BRIDGE, hi, lo + OUTPUT, hi, COPY_BYTES, // DMA_DATA, CP_SYNC
        pm4(0x49, 8), 0x00238514, 1u << 29, lo + GFX_FENCE, hi, gfx_seq, 0, 0, // RELEASE_MEM
    };
    size_t gfx_used = sizeof(gfx) / sizeof(gfx[0]);
    for (size_t i = 0; i < SDMA_DW; ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    for (size_t i = 0; i < GFX_DW; ++i)
        mem[GFX_IB / 4 + i] = i < gfx_used ? gfx[i] : 0xffff1000u;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
}

static uint64_t submit(int fd, uint32_t ctx, uint32_t bo, uint32_t ip,
                       uint32_t ib_offset, uint32_t ib_dwords)
{
    struct drm_amdgpu_cs_chunk_ib ib = {
        .ip_type = ip, .va_start = gpu_va + ib_offset, .ib_bytes = 4 * ib_dwords,
    };
    struct drm_amdgpu_bo_list_entry entry = { .bo_handle = bo };
    struct drm_amdgpu_bo_list_in list = {
        .bo_number = 1, .bo_info_size = sizeof(entry), .bo_info_ptr = (uintptr_t)&entry,
    };
    struct drm_amdgpu_cs_chunk chunks[] = {
        { AMDGPU_CHUNK_ID_IB, sizeof(ib) / 4, (uintptr_t)&ib },
        { AMDGPU_CHUNK_ID_BO_HANDLES, sizeof(list) / 4, (uintptr_t)&list },
    };
    uint64_t pointers[] = { (uintptr_t)&chunks[0], (uintptr_t)&chunks[1] };
    union drm_amdgpu_cs cs = {
        .in = { .ctx_id = ctx, .num_chunks = 2, .chunks = (uintptr_t)pointers },
    };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_CS, &cs, ip == AMDGPU_HW_IP_GFX ? "GFX CS" :
             ip == AMDGPU_HW_IP_COMPUTE ? "MEC CS" : "SDMA CS");
    if (!cs.out.handle)
        fail("zero command submission handle");
    return cs.out.handle;
}

static bool completed(int fd, uint32_t ctx, uint32_t ip, uint64_t submission,
                      uint64_t timeout_ns)
{
    union drm_amdgpu_wait_cs wait = {
        .in = { .ctx_id = ctx, .ip_type = ip, .handle = submission,
                .timeout = monotonic_ns() + timeout_ns },
    };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wait, "WAIT_CS");
    return wait.out.status == 0;
}

/* Reverse the queue order. SDMA fills the padded image, signals READY,
 * waits on GFX9's release, then blits the bottom-right 13x11 tile. These
 * are the same packets and pixels the OS flips on DCN1, not a KMS test. */
static void check_frame(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem)
{
    const uint32_t lo = (uint32_t)gpu_va, hi = gpu_va >> 32;
    const uint32_t bg = 0x00334966, ready = 0x51daf00f, done = 0x51daf010, seq = 0x6f580003;
    const uint32_t sdma[] = {
        0x8000000b, lo + FRAME, hi, bg, FRAME_BYTES - 1, // CONST_FILL, dwords
        5, lo + SDMA_FENCE, hi, ready,
        0xb0000008, lo + GFX_FENCE, hi, seq, UINT32_MAX, 0x0fff0020, // POLL_REGMEM
        0x40000401, lo + OUTPUT, hi, 3 | (2 << 16), 15 << 13, 255,
        lo + FRAME, hi, (WIDTH - 13) | ((HEIGHT - 11) << 16),
        (PITCH - 1) << 13, PITCH * HEIGHT - 1, 12 | (10 << 16), 0,
        5, lo + SDMA_FENCE, hi, done,
    };
    const uint32_t gfx[] = {
        pm4(0x50, 7), 1u << 31, lo + SOURCE, hi, lo + OUTPUT, hi, COPY_BYTES,
        pm4(0x49, 8), 0x00238514, 1u << 29, lo + GFX_FENCE, hi, seq, 0, 0,
        0xffff1000,
    };
    _Static_assert(sizeof(sdma) == GFX_IB - SDMA_IB && sizeof(gfx) == 64, "frame IB layout");
    fill(mem, SOURCE, 0);
    for (size_t i = 0; i < sizeof(sdma) / sizeof(*sdma); ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    for (size_t i = 0; i < sizeof(gfx) / sizeof(*gfx); ++i)
        mem[GFX_IB / 4 + i] = gfx[i];
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    uint64_t copy = submit(fd, ctx, bo, AMDGPU_HW_IP_DMA, SDMA_IB, sizeof(sdma) / 4);
    uint64_t until = monotonic_ns() + 1000000000;
    while (mem[SDMA_FENCE / 4] == 0x51daf00e) {
        if (monotonic_ns() >= until)
            fail("SDMA frame clear did not complete");
    }
    if (completed(fd, ctx, AMDGPU_HW_IP_DMA, copy, 2000000) ||
        mem[SDMA_FENCE / 4] != ready || mem[GFX_FENCE / 4] != seq - 1 ||
        mem[FRAME / 4 + (HEIGHT - 1) * PITCH + WIDTH - 1] != bg ||
        !matches(mem, OUTPUT, 0x13579bdf))
        fail("SDMA did not block before the GFX9 release");
    uint64_t produce = submit(fd, ctx, bo, AMDGPU_HW_IP_GFX, GFX_IB, sizeof(gfx) / 4);
    if (!completed(fd, ctx, AMDGPU_HW_IP_GFX, produce, 1000000000) ||
        !completed(fd, ctx, AMDGPU_HW_IP_DMA, copy, 1000000000))
        fail("GFX9 to SDMA frame did not retire");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (mem[SDMA_FENCE / 4] != done || mem[GFX_FENCE / 4] != seq || !matches(mem, OUTPUT, 0))
        fail("GFX9 to SDMA frame dependency mismatch");
    uint32_t hash = 2166136261u;
    for (unsigned y = 0; y < HEIGHT; ++y) {
        for (unsigned x = 0; x < PITCH; ++x) {
            uint32_t expected = bg;
            if (y >= HEIGHT - 11 && x >= WIDTH - 13 && x < WIDTH)
                expected = pattern(((y - (HEIGHT - 11) + 2) * 16 + x - (WIDTH - 13) + 3) * 4, 0);
            uint32_t pixel = mem[FRAME / 4 + y * PITCH + x];
            if (pixel != expected)
                fail("frame pixel or pitch padding mismatch");
            if (x < WIDTH)
                hash = (hash ^ pixel) * 16777619u;
        }
    }
    printf("VEGA-LINUX PASS GFX9->SDMA blocked fill+blit %ux%u pitch=%u visible-fnv32=0x%08x\n",
           WIDTH, HEIGHT, PITCH * 4, hash);
}

/* SDMA4 COPY_LINEAR_SUBWIN (vega10_sdma_pkt_open.h) followed by a
 * GFX9 DMA_DATA copy via L2 (soc15d.h). Use different row and layer
 * pitches. A source row straddles a page; the whole destination image,
 * including untouched padding between rows and layers, must survive. */
static void check_subwindow(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem)
{
    enum {
        W = 17, H = 4, D = 2,
        SX = 5, SY = 3, SZ = 1, SP = 48, SS = 8 * SP,
        DX = 9, DY = 2, DZ = 1, DP = 64, DS = 9 * DP,
    };
    const uint32_t lo = (uint32_t)gpu_va, hi = gpu_va >> 32;
    const uint32_t sdma[SDMA_DW] = {
        (2u << 29) | (4u << 8) | 1u, // 4-byte elements
        lo + IMAGE_SRC, hi, SX | (SY << 16), SZ | ((SP - 1) << 13), SS - 1,
        lo + IMAGE_DST, hi, DX | (DY << 16), DZ | ((DP - 1) << 13), DS - 1,
        (W - 1) | ((H - 1) << 16), D - 1,
    };
    const uint32_t gfx[] = {
        pm4(0x50, 7), (1u << 31) | (3u << 29) | (3u << 20),
        lo + IMAGE_DST, hi, lo + IMAGE_OUT, hi, IMAGE_BYTES,
    };
    const uint32_t poison = 0x536edbad;
    for (unsigned i = 0; i < IMAGE_BYTES / 4; ++i) {
        mem[IMAGE_SRC / 4 + i] = pattern(i * 4, 0);
        mem[IMAGE_DST / 4 + i] = poison;
        mem[IMAGE_OUT / 4 + i] = ~poison;
    }
    for (unsigned i = 0; i < SDMA_DW; ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    for (unsigned i = 0; i < GFX_DW; ++i)
        mem[GFX_IB / 4 + i] = i < sizeof(gfx) / sizeof(gfx[0]) ? gfx[i] : 0xffff1000u;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    uint64_t cs = submit(fd, ctx, bo, AMDGPU_HW_IP_DMA, SDMA_IB, SDMA_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_DMA, cs, 1000000000))
        fail("SDMA subwindow did not retire");
    cs = submit(fd, ctx, bo, AMDGPU_HW_IP_GFX, GFX_IB, GFX_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_GFX, cs, 1000000000))
        fail("GFX L2 copy did not retire");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    for (unsigned i = 0; i < IMAGE_BYTES / 4; ++i) {
        unsigned x = i % DP, y = i % DS / DP, z = i / DS;
        uint32_t expected = poison;
        if (x >= DX && x < DX + W && y >= DY && y < DY + H && z >= DZ && z < DZ + D) {
            unsigned src = (z - DZ + SZ) * SS + (y - DY + SY) * SP + (x - DX + SX);
            expected = pattern(src * 4, 0);
        }
        if (mem[IMAGE_SRC / 4 + i] != pattern(i * 4, 0) || mem[IMAGE_DST / 4 + i] != expected)
            fail("SDMA subwindow data or padding mismatch");
        if (mem[IMAGE_OUT / 4 + i] != expected)
            fail("GFX L2 copy data or padding mismatch");
    }
    printf("VEGA-LINUX PASS SDMA subwindow=%ux%ux%u pitch=%u->%u GFX9 L2 copy=%u padding intact\n",
           W, H, D, SP, DP, IMAGE_BYTES);
}

/* GFX adds with carry, then waits for SDMA's 64-bit signal decrement.
 * SDMA must in turn yield until GFX exchanges the signal. The low word
 * alone matches the second wait too early. Both loops must resume at the
 * compare, not replay the preceding arithmetic. */
static void check_atomics(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem)
{
    enum {
        SIGNAL = SOURCE, MISS = SIGNAL + 8, SUM = MISS + 8, HIT = SUM + 8,
        COUNT = HIT + 8, READY = COUNT + 8, ATOMIC_DW = 64,
        ADD32 = 0x0f, ADD64 = 0x2f, CAS64 = 0x28,
        RETURN32 = (1u << 20) | (2u << 8) | 6u, RETURN64 = RETURN32 | (1u << 16),
    };
    const uint32_t lo = (uint32_t)gpu_va, hi = gpu_va >> 32;
    const uint32_t gfx[] = {
        // Single-pass miss: compare high word differs. COPY_DATA reads the old value.
        pm4(0x1e, 9), CAS64, lo + SIGNAL, hi, 0, 0, 0xfffffffe, 2, 0,
        pm4(0x40, 6), RETURN64, 0, 0, lo + MISS, hi,
        pm4(0x1e, 9), ADD64, lo + SIGNAL, hi, 2, 0, 0, 0, 0,
        pm4(0x40, 6), RETURN64, 0, 0, lo + SUM, hi,
        pm4(0x1e, 9), ADD32, lo + COUNT, hi, 4, 0, 0, 0, 0,
        pm4(0x40, 6), RETURN32, 0, 0, lo + READY, hi,
        pm4(0x1e, 9), CAS64 | (1u << 8), lo + SIGNAL, hi, UINT32_MAX, 3, UINT32_MAX, 1, 0x20,
        pm4(0x40, 6), RETURN64, 0, 0, lo + HIT, hi,
    };
    const uint32_t sdma[] = {
        // ROCr completion signal: ADD64(-1), followed by looping CMPSWAP.
        10u | (ADD64 << 25), lo + SIGNAL, hi, UINT32_MAX, UINT32_MAX, 0, 0, 0,
        10u | (CAS64 << 25) | (1u << 16), lo + SIGNAL, hi, 0, 4, UINT32_MAX, 3, 0x20,
    };
    _Static_assert(sizeof(gfx) <= 4 * ATOMIC_DW && sizeof(sdma) == 4 * SDMA_DW, "atomic IB size");
    const uint32_t guard = 0x51ee7abc;
    for (unsigned i = SIGNAL / 4; i <= READY / 4 + 1; ++i)
        mem[i] = guard;
    mem[SIGNAL / 4] = 0xfffffffe;
    mem[SIGNAL / 4 + 1] = 1;
    mem[COUNT / 4] = UINT32_MAX;
    for (unsigned i = 0; i < SDMA_DW; ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    for (unsigned i = 0; i < ATOMIC_DW; ++i)
        mem[GFX_IB / 4 + i] = i < sizeof(gfx) / sizeof(gfx[0]) ? gfx[i] : 0xffff1000u;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    uint64_t gfx_cs = submit(fd, ctx, bo, AMDGPU_HW_IP_GFX, GFX_IB, ATOMIC_DW);
    uint64_t until = monotonic_ns() + 1000000000;
    while (mem[READY / 4] != UINT32_MAX) {
        if (monotonic_ns() >= until)
            fail("GFX atomic return did not reach memory");
    }
    if (completed(fd, ctx, AMDGPU_HW_IP_GFX, gfx_cs, 2000000) ||
        mem[SIGNAL / 4] != 0 || mem[SIGNAL / 4 + 1] != 2 ||
        mem[HIT / 4] != guard || mem[HIT / 4 + 1] != guard)
        fail("GFX loop did not block at the 64-bit compare");
    if (mem[MISS / 4] != 0xfffffffe || mem[MISS / 4 + 1] != 1 ||
        mem[SUM / 4] != 0xfffffffe || mem[SUM / 4 + 1] != 1 ||
        mem[COUNT / 4] != 3 || mem[COUNT / 4 + 1] != guard || mem[READY / 4 + 1] != guard)
        fail("GFX atomic miss, carry, return or width mismatch");

    uint64_t sdma_cs = submit(fd, ctx, bo, AMDGPU_HW_IP_DMA, SDMA_IB, SDMA_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_GFX, gfx_cs, 1000000000) ||
        !completed(fd, ctx, AMDGPU_HW_IP_DMA, sdma_cs, 1000000000))
        fail("atomic handshake did not retire");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (mem[HIT / 4] != UINT32_MAX || mem[HIT / 4 + 1] != 1 ||
        mem[SIGNAL / 4] != 0 || mem[SIGNAL / 4 + 1] != 4 || mem[COUNT / 4] != 3)
        fail("atomic exchange, resume or return mismatch");
    puts("VEGA-LINUX PASS GFX9 atomic return32/64 CAS miss, SDMA4 ADD64, two-way CAS64 blocked and resumed");
}

/* PAL-style while: COND_INDIRECT_BUFFER selects the body or exit. The
 * body chains back without a new submission or a deeper call stack.
 * Cross bit 63, then wait for SDMA to change just the high signal word. */
static void check_control_flow(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem)
{
    enum {
        COUNT = SOURCE, READY = COUNT + 8, SIGNAL = READY + 8, RESULT = SIGNAL + 8,
        VISITS = RESULT + 8, BODY = IMAGE_SRC, EXIT_IB = IMAGE_DST,
        BLOCK_DW = 16, CHAIN = 1u << 20, COPY64 = (1u << 20) | (1u << 16) | (2u << 8) | 2u,
    };
    const uint32_t lo = (uint32_t)gpu_va, hi = gpu_va >> 32;
    const uint32_t test[] = {
        pm4(0x10, 2), 0,
        pm4(0x3f, 14), (1u << 8) | 2u, lo + COUNT, hi, UINT32_MAX, UINT32_MAX,
        65, 0x80000000, lo + BODY, hi, BLOCK_DW, lo + EXIT_IB, hi, GFX_DW,
    };
    const uint32_t body[] = {
        pm4(0x1e, 9), 0x2f, lo + COUNT, hi, 1, 0, 0, 0, 0,
        pm4(0x10, 3), 0, 0,
        pm4(0x3f, 4), lo + GFX_IB, hi, CHAIN | BLOCK_DW,
    };
    const uint32_t finish[] = {
        pm4(0x1e, 9), 0x0f, lo + VISITS, hi, 1, 0, 0, 0, 0,
        pm4(0x40, 6), COPY64, lo + COUNT, hi, lo + READY, hi,
        pm4(0x93, 9), 0x13, lo + SIGNAL, hi, 0x555, 3, 0xffff, UINT32_MAX, 0x20,
        pm4(0x40, 6), COPY64, lo + SIGNAL, hi, lo + RESULT, hi,
        pm4(0x10, 2), 0,
    };
    const uint32_t sdma[SDMA_DW] = { 5, lo + SIGNAL + 4, hi, 3 };
    _Static_assert(sizeof(test) == 4 * BLOCK_DW && sizeof(body) == sizeof(test) &&
                   sizeof(finish) == 4 * GFX_DW, "conditional IB sizes");
    mem[COUNT / 4] = 0xfffffffc;
    mem[COUNT / 4 + 1] = 0x7fffffff;
    mem[SIGNAL / 4] = 0xface0555;
    mem[SIGNAL / 4 + 1] = 2;
    mem[READY / 4] = mem[READY / 4 + 1] = 0;
    mem[RESULT / 4] = mem[RESULT / 4 + 1] = 0;
    mem[VISITS / 4] = 0;
    for (unsigned i = 0; i < BLOCK_DW; ++i) {
        mem[GFX_IB / 4 + i] = test[i];
        mem[BODY / 4 + i] = body[i];
    }
    for (unsigned i = 0; i < GFX_DW; ++i)
        mem[EXIT_IB / 4 + i] = finish[i];
    for (unsigned i = 0; i < SDMA_DW; ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    uint64_t gfx_cs = submit(fd, ctx, bo, AMDGPU_HW_IP_GFX, GFX_IB, BLOCK_DW);
    uint64_t until = monotonic_ns() + 1000000000;
    while (mem[READY / 4 + 1] != 0x80000000) {
        if (monotonic_ns() >= until)
            fail("conditional IB loop did not reach exit");
    }
    if (completed(fd, ctx, AMDGPU_HW_IP_GFX, gfx_cs, 2000000) ||
        mem[READY / 4] != 65 || mem[VISITS / 4] != 1 ||
        mem[RESULT / 4] != 0 || mem[RESULT / 4 + 1] != 0)
        fail("wrong conditional IB branch or premature WAIT_REG_MEM64 completion");
    uint64_t sdma_cs = submit(fd, ctx, bo, AMDGPU_HW_IP_DMA, SDMA_IB, SDMA_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_DMA, sdma_cs, 1000000000) ||
        !completed(fd, ctx, AMDGPU_HW_IP_GFX, gfx_cs, 1000000000))
        fail("conditional IB wait did not retire");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (mem[RESULT / 4] != 0xface0555 || mem[RESULT / 4 + 1] != 3 ||
        mem[COUNT / 4] != 65 || mem[COUNT / 4 + 1] != 0x80000000 || mem[VISITS / 4] != 1)
        fail("conditional IB count, wait result or exit replay mismatch");
    puts("VEGA-LINUX PASS GFX9 conditional IB loop=69 chained, WAIT_REG_MEM64 blocked and resumed by SDMA4");
}

/* PAL's universal queue materializes the predicate in memory with a
 * predicated PFP WRITE_DATA; the compute queue uses COND_EXEC on that
 * result. Give both widths the same bits via SDMA broadcast. Only the
 * high 32 bits are nonzero. Neither a second copy nor a CPU flag fixup
 * is submitted between the three engines. */
static void check_predication(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem)
{
    enum {
        BYTES = PAGE_BYTES + 32, A = IMAGE_DST + 128, B = IMAGE_OUT + 256,
        WIDE = SOURCE, NARROW = WIDE + 4, INVERT = NARROW + 4, ALWAYS = INVERT + 4,
        ACCEPT = ALWAYS + 4, REJECT = ACCEPT + 4, INVERSE = REJECT + 4,
        WRITE = (1u << 20) | (5u << 8), PFP = WRITE | (1u << 30),
        BOOL64 = 3u << 16, BOOL32 = 4u << 16, NONZERO = 1u << 8,
        PRED_DW = 48, MEC_IB = GFX_IB + 256,
    };
    struct drm_amdgpu_info_firmware fw = {0};
    struct drm_amdgpu_info query = {
        .return_pointer = (uintptr_t)&fw, .return_size = sizeof(fw),
        .query = AMDGPU_INFO_FW_VERSION, .query_fw.fw_type = AMDGPU_INFO_FW_GFX_ME,
    };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_INFO, &query, "GFX ME firmware");
    if (fw.feature < 52)
        fail("native Boolean32 predication requires GFX9 CP feature 52");

    const uint32_t hi = gpu_va >> 32;
    const uint32_t sdma[SDMA_DW] = {
        (1u << 27) | 1u, BYTES - 1, 0, IMAGE_SRC, hi, A, hi, B, hi,
    };
    const uint32_t gfx[] = {
        pm4(0x20, 4), BOOL64 | NONZERO, A, hi,
        pm4(0x37, 5) | 1, PFP, WIDE, hi, 1,
        pm4(0x20, 4), BOOL32 | NONZERO, B, hi,
        pm4(0x37, 5) | 1, PFP, NARROW, hi, 1,
        pm4(0x37, 5), PFP, ALWAYS, hi, 0x1a11,
        pm4(0x20, 4), BOOL32, B, hi,
        pm4(0x37, 5) | 1, PFP, INVERT, hi, 1,
        pm4(0x20, 4), BOOL64, A, hi,
        pm4(0x37, 5) | 1, PFP, ALWAYS, hi, 0xdead,
        pm4(0x20, 4), 0, 0, 0, // clear
        pm4(0x10, 3), 0, 0,
    };
    const uint32_t mec[] = {
        pm4(0x22, 5), WIDE, hi, 0, 5,
        pm4(0x37, 5), WRITE, ACCEPT, hi, 0xa11,
        pm4(0x22, 5), NARROW, hi, 0, 5,
        pm4(0x37, 5), WRITE, REJECT, hi, 0xbad,
        pm4(0x22, 5), INVERT, hi, 0, 5,
        pm4(0x37, 5), WRITE, INVERSE, hi, 0xc01,
        pm4(0x10, 2), 0,
    };
    _Static_assert(sizeof(gfx) == 4 * PRED_DW && sizeof(mec) == 4 * GFX_DW, "predicate IB sizes");
    const uint32_t guard = 0x9581fa17;
    for (unsigned i = 0; i < IMAGE_BYTES / 4; ++i) {
        mem[IMAGE_SRC / 4 + i] = i == 0 ? 0 : pattern(i, 0);
        mem[IMAGE_DST / 4 + i] = mem[IMAGE_OUT / 4 + i] = guard;
    }
    for (unsigned i = WIDE / 4; i <= INVERSE / 4; ++i)
        mem[i] = 0;
    for (unsigned i = 0; i < SDMA_DW; ++i)
        mem[SDMA_IB / 4 + i] = sdma[i];
    for (unsigned i = 0; i < PRED_DW; ++i)
        mem[GFX_IB / 4 + i] = gfx[i];
    for (unsigned i = 0; i < GFX_DW; ++i)
        mem[MEC_IB / 4 + i] = mec[i];
    __atomic_thread_fence(__ATOMIC_SEQ_CST);

    uint64_t cs = submit(fd, ctx, bo, AMDGPU_HW_IP_DMA, SDMA_IB, SDMA_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_DMA, cs, 1000000000))
        fail("SDMA broadcast did not retire");
    cs = submit(fd, ctx, bo, AMDGPU_HW_IP_GFX, GFX_IB, PRED_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_GFX, cs, 1000000000))
        fail("GFX predicate did not retire");
    cs = submit(fd, ctx, bo, AMDGPU_HW_IP_COMPUTE, MEC_IB, GFX_DW);
    if (!completed(fd, ctx, AMDGPU_HW_IP_COMPUTE, cs, 1000000000))
        fail("compute conditional execution did not retire");
    __atomic_thread_fence(__ATOMIC_SEQ_CST);

    for (unsigned i = 0; i < IMAGE_BYTES; i += 4) {
        unsigned a = IMAGE_DST + i - A, b = IMAGE_OUT + i - B;
        if (mem[(IMAGE_SRC + i) / 4] != (i ? pattern(i / 4, 0) : 0) ||
            mem[(IMAGE_DST + i) / 4] != (a < BYTES ? mem[(IMAGE_SRC + a) / 4] : guard) ||
            mem[(IMAGE_OUT + i) / 4] != (b < BYTES ? mem[(IMAGE_SRC + b) / 4] : guard))
            fail("SDMA broadcast data or guard mismatch");
    }
    if (mem[WIDE / 4] != 1 || mem[NARROW / 4] != 0 || mem[INVERT / 4] != 1 ||
        mem[ALWAYS / 4] != 0x1a11)
        fail("GFX predicate width, polarity or unpredicated write mismatch");
    if (mem[ACCEPT / 4] != 0xa11 || mem[REJECT / 4] != 0 || mem[INVERSE / 4] != 0xc01)
        fail("compute conditional execution chose wrong payload");
    printf("VEGA-LINUX PASS SDMA broadcast=%u guards intact, GFX9 Boolean64/32 polarity, MEC COND_EXEC take/skip/take\n", BYTES);
}

/* Submit an IB whose wait can never be satisfied. The kernel must notice the
 * lockup and reset the queue; packets behind the wait must never execute. */
static void check_hang(int fd, uint32_t ctx, uint32_t bo, volatile uint32_t *mem, uint32_t ip)
{
    const uint32_t lo = (uint32_t)gpu_va, hi = gpu_va >> 32, seq = 0x4a6e0001;
    const uint32_t ib[] = {
        pm4(0x37, 5), (1u << 20) | (5u << 8), lo + MARKER, hi, seq, // WRITE_DATA, confirm
        pm4(0x3c, 7), 0x13, lo + SDMA_FENCE, hi, seq, UINT32_MAX, 0x20, // WAIT_REG_MEM
        pm4(0x37, 5), (1u << 20) | (5u << 8), lo + GFX_FENCE, hi, seq,
    };
    for (size_t i = 0; i < GFX_DW; ++i)
        mem[GFX_IB / 4 + i] = i < sizeof(ib) / sizeof(ib[0]) ? ib[i] : 0xffff1000u;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    uint64_t cs = submit(fd, ctx, bo, ip, GFX_IB, GFX_DW);
    uint64_t until = monotonic_ns() + 1000000000;
    while (mem[MARKER / 4] != seq) {
        if (monotonic_ns() >= until)
            fail("hang IB did not start");
    }
    union drm_amdgpu_wait_cs wait = {
        .in = { .ctx_id = ctx, .ip_type = ip, .handle = cs,
                .timeout = monotonic_ns() + UINT64_C(30000000000) },
    };
    int rc;
    do {
        rc = ioctl(fd, DRM_IOCTL_AMDGPU_WAIT_CS, &wait);
    } while (rc < 0 && errno == EINTR);
    if (rc == 0 && wait.out.status != 0)
        fail("hung job never retired");
    if (mem[GFX_FENCE / 4] == seq)
        fail("packets behind the unsatisfied wait executed");
    printf("VEGA-LINUX PASS hung %s job retired by queue reset\n",
           ip == AMDGPU_HW_IP_GFX ? "GFX" : "compute");
}

int main(int argc, char **argv)
{
    bool hang_gfx = argc == 3 && !strcmp(argv[2], "hang-gfx");
    bool hang_compute = argc == 3 && !strcmp(argv[2], "hang-compute");
    if (argc != 2 && !hang_gfx && !hang_compute)
        fail("expected the amdgpu render node [hang-gfx|hang-compute]");
    int fd = open(argv[1], O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror(argv[1]);
        fail("open render node");
    }
    union drm_amdgpu_ctx ctx = { .in = { .op = AMDGPU_CTX_OP_ALLOC_CTX } };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_CTX, &ctx, "CTX");
    union drm_amdgpu_gem_create bo = {
        .in = { .bo_size = BO_BYTES, .alignment = PAGE_BYTES, .domains = AMDGPU_GEM_DOMAIN_GTT,
                /* Do not let BO reservation fences serialize the two CS jobs. */
                .domain_flags = AMDGPU_GEM_CREATE_EXPLICIT_SYNC },
    };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_GEM_CREATE, &bo, "GEM_CREATE");
    struct drm_amdgpu_gem_va va = {
        .handle = bo.out.handle, .operation = AMDGPU_VA_OP_MAP, .va_address = gpu_va,
        .map_size = BO_BYTES,
        .flags = AMDGPU_VM_PAGE_READABLE | AMDGPU_VM_PAGE_WRITEABLE |
                 AMDGPU_VM_PAGE_EXECUTABLE | AMDGPU_VM_MTYPE_UC,
    };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_GEM_VA, &va, "GEM_VA");
    union drm_amdgpu_gem_mmap map = { .in = { .handle = bo.out.handle } };
    ioctl_ok(fd, DRM_IOCTL_AMDGPU_GEM_MMAP, &map, "GEM_MMAP");
    void *mapping = mmap(NULL, BO_BYTES, PROT_READ | PROT_WRITE, MAP_SHARED, fd, map.out.addr_ptr);
    if (mapping == MAP_FAILED) {
        perror("mmap");
        fail("map command and data pages");
    }
    volatile uint32_t *mem = mapping;
    const uint32_t bridge_poison = UINT32_MAX, output_poison = 0x5a5a5a5a;
    fill(mem, BRIDGE, bridge_poison);
    fill(mem, OUTPUT, output_poison);
    mem[SDMA_FENCE / 4] = 0;
    mem[GFX_FENCE / 4] = 0;
    mem[MARKER / 4] = 0;
    if (hang_gfx || hang_compute) {
        check_hang(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem,
                   hang_gfx ? AMDGPU_HW_IP_GFX : AMDGPU_HW_IP_COMPUTE);
        return EXIT_SUCCESS;
    }

    uint32_t previous_sdma = 0, previous_gfx = 0;
    for (unsigned round = 0; round < 2; ++round) {
        uint32_t mask = round ? 0x13579bdf : 0;
        uint32_t sdma_seq = 0x51daf00d + round, gfx_seq = 0x6f580001 + round;
        fill(mem, SOURCE, mask);
        emit_ibs(mem, sdma_seq, gfx_seq);
        uint64_t gfx_cs = submit(fd, ctx.out.alloc.ctx_id, bo.out.handle, AMDGPU_HW_IP_GFX, GFX_IB, GFX_DW);
        uint64_t until = monotonic_ns() + 1000000000;
        while (mem[MARKER / 4] != gfx_seq) {
            if (monotonic_ns() >= until)
                fail("GFX did not reach its wait packet");
        }
        if (completed(fd, ctx.out.alloc.ctx_id, AMDGPU_HW_IP_GFX, gfx_cs, 2000000) ||
            mem[SDMA_FENCE / 4] != previous_sdma || mem[GFX_FENCE / 4] != previous_gfx ||
            !matches(mem, BRIDGE, round ? 0 : bridge_poison) ||
            !matches(mem, OUTPUT, round ? 0 : output_poison))
            fail("GFX advanced before SDMA submission");

        uint64_t sdma_cs = submit(fd, ctx.out.alloc.ctx_id, bo.out.handle, AMDGPU_HW_IP_DMA, SDMA_IB, SDMA_DW);
        if (!completed(fd, ctx.out.alloc.ctx_id, AMDGPU_HW_IP_GFX, gfx_cs, 1000000000))
            fail("GFX did not complete after SDMA submission");
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        if (mem[SDMA_FENCE / 4] != sdma_seq || mem[GFX_FENCE / 4] != gfx_seq ||
            !matches(mem, SOURCE, mask) || !matches(mem, BRIDGE, mask) || !matches(mem, OUTPUT, mask))
            fail("fence order or cross-engine copy data mismatch");
        if (!completed(fd, ctx.out.alloc.ctx_id, AMDGPU_HW_IP_DMA, sdma_cs, 1000000000))
            fail("SDMA did not retire");
        printf("VEGA-LINUX PASS SDMA->GFX9 round=%u blocked copy=%u sdma_fence=0x%08x gfx_fence=0x%08x\n",
               round + 1, (unsigned)COPY_BYTES, sdma_seq, gfx_seq);
        previous_sdma = sdma_seq;
        previous_gfx = gfx_seq;
    }
    check_frame(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem);
    check_subwindow(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem);
    check_atomics(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem);
    check_control_flow(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem);
    check_predication(fd, ctx.out.alloc.ctx_id, bo.out.handle, mem);
    munmap(mapping, BO_BYTES);
    close(fd);
    return EXIT_SUCCESS;
}
