/* gemtest: static i915 GEM exercise for the fake Intel GPU (track G3).
 * Each subtest prints "GEMTEST <name> PASS|FAIL|SKIP <detail>".
 * Softpinned 48-bit PPGTT addresses; batches are non-privileged (as IGT's). */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include <drm/i915_drm.h>
#include <linux/sync_file.h>

static int fd;
static int failures;
static int hang_strict; /* "hang-strict": t_hang also checks fence error, innocent stats and context destruction */
static uint64_t obj_extra; /* extra exec_object2 flags for non-batch objects (e.g. EXEC_OBJECT_ASYNC) */

#define MI_NOOP 0u
#define MI_BBE (0x0Au << 23)
#define MI_ARB_CHECK (0x05u << 23)
#define MI_SDI (0x20u << 23)
#define MI_BB_START (0x31u << 23)
#define MI_COND_BBE (0x36u << 23)
#define MI_DO_COMPARE (1u << 21)
#define MI_MATH(n) ((0x1Au << 23) | ((n) - 1))
#define MI_LRI (0x22u << 23)
#define MI_SRM (0x24u << 23)
#define MI_FLUSH_DW (0x26u << 23)
#define MI_SEM_WAIT (0x1Cu << 23)
#define ALU(op, a, b) (((op) << 20) | ((a) << 10) | (b))

static void result(const char *name, int ok, const char *fmt, ...) __attribute__((format(printf, 3, 4)));
#include <stdarg.h>
static void result(const char *name, int ok, const char *fmt, ...) {
    char buf[512]; va_list ap; va_start(ap, fmt); vsnprintf(buf, sizeof buf, fmt, ap); va_end(ap);
    printf("GEMTEST %s %s %s\n", name, ok > 0 ? "PASS" : ok == 0 ? "FAIL" : "SKIP", buf);
    fflush(stdout);
    if (ok == 0) failures++;
}

static uint64_t now_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1000000000ull + t.tv_nsec; }

struct bo { uint32_t handle; uint64_t size, addr; uint32_t *map; };

static int bo_new(struct bo *b, uint64_t size, uint64_t addr) {
    struct drm_i915_gem_create c = { .size = size };
    if (ioctl(fd, DRM_IOCTL_I915_GEM_CREATE, &c)) return -errno;
    struct drm_i915_gem_mmap_offset m = { .handle = c.handle, .flags = I915_MMAP_OFFSET_WB };
    if (ioctl(fd, DRM_IOCTL_I915_GEM_MMAP_OFFSET, &m)) return -errno;
    void *p = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, m.offset);
    if (p == MAP_FAILED) return -errno;
    b->handle = c.handle; b->size = size; b->addr = addr; b->map = p;
    memset(p, 0, size);
    return 0;
}
static void bo_free(struct bo *b) {
    munmap(b->map, b->size);
    struct drm_gem_close c = { .handle = b->handle };
    ioctl(fd, DRM_IOCTL_GEM_CLOSE, &c);
}

/* Execute: objs[n-1] is the batch. ring = I915_EXEC_* flags. Returns 0 or -errno. */
static int exec(struct bo **objs, int n, uint64_t ring, uint32_t ctx, int *fence_out) {
    struct drm_i915_gem_exec_object2 o[16];
    memset(o, 0, sizeof o);
    for (int i = 0; i < n; i++) {
        o[i].handle = objs[i]->handle;
        o[i].offset = objs[i]->addr;
        o[i].flags = EXEC_OBJECT_PINNED | EXEC_OBJECT_SUPPORTS_48B_ADDRESS | (i < n - 1 ? EXEC_OBJECT_WRITE | obj_extra : 0);
    }
    struct drm_i915_gem_execbuffer2 e = {
        .buffers_ptr = (uintptr_t)o, .buffer_count = n,
        .flags = ring | I915_EXEC_NO_RELOC | (fence_out ? I915_EXEC_FENCE_OUT : 0),
        .rsvd1 = ctx,
    };
    int r = ioctl(fd, fence_out ? DRM_IOCTL_I915_GEM_EXECBUFFER2_WR : DRM_IOCTL_I915_GEM_EXECBUFFER2, &e);
    if (r) return -errno;
    if (fence_out) *fence_out = (int)(e.rsvd2 >> 32);
    return 0;
}
static int wait_bo(struct bo *b, int64_t timeout_ns) {
    struct drm_i915_gem_wait w = { .bo_handle = b->handle, .timeout_ns = timeout_ns };
    return ioctl(fd, DRM_IOCTL_I915_GEM_WAIT, &w) ? -errno : 0;
}

static const struct { const char *name; uint64_t flags; } rings[] = {
    { "rcs0", I915_EXEC_RENDER }, { "bcs0", I915_EXEC_BLT },
    { "vcs0", I915_EXEC_BSD | I915_EXEC_BSD_RING1 }, { "vcs1", I915_EXEC_BSD | I915_EXEC_BSD_RING2 },
    { "vecs0", I915_EXEC_VEBOX },
};
#define NRINGS (int)(sizeof rings / sizeof rings[0])

#define A_BATCH 0x100000ull
#define A_DATA  0x400000ull
#define A_SRC   0x1000000ull
#define A_DST   0x2000000ull
#define A_TMP   0x3000000ull

/* gem_exec_basic: an empty batch on every engine */
static void t_basic(void) {
    struct bo bb; bo_new(&bb, 4096, A_BATCH);
    bb.map[0] = MI_BBE;
    int present = 0;
    for (int i = 0; i < NRINGS; i++) {
        struct bo *o[] = { &bb };
        int r = exec(o, 1, rings[i].flags, 0, NULL);
        if (r == -EINVAL) { result("exec-basic", -1, "%s: no such engine", rings[i].name); continue; }
        present++;
        int w = r ? r : wait_bo(&bb, 2000000000ll);
        char nm[64]; snprintf(nm, sizeof nm, "exec-basic@%s", rings[i].name);
        result(nm, r == 0 && w == 0, "exec=%d wait=%d", r, w);
    }
    if (!present) result("exec-basic", 0, "no engine accepts work (GT wedged?)");
    bo_free(&bb);
}

/* gem_exec_store: MI_STORE_DWORD_IMM from every engine into a target */
static void t_store(void) {
    struct bo bb, data; bo_new(&bb, 4096, A_BATCH); bo_new(&data, 4096, A_DATA);
    for (int i = 0; i < NRINGS; i++) {
        if (rings[i].flags == (I915_EXEC_BSD | I915_EXEC_BSD_RING2)) {
            int available = 0;
            struct drm_i915_getparam param = { .param = I915_PARAM_HAS_BSD2, .value = &available };
            if (!ioctl(fd, DRM_IOCTL_I915_GETPARAM, &param) && !available) {
                result("exec-store@vcs1", -1, "no second video engine");
                continue;
            }
        }
        uint32_t *b = bb.map, k = 0, v = 0xC0DE0000u | i;
        uint64_t a = A_DATA + 4 * i;
        b[k++] = MI_SDI | 2; b[k++] = (uint32_t)a; b[k++] = a >> 32; b[k++] = v;
        b[k++] = MI_BBE;
        struct bo *o[] = { &data, &bb };
        int r = exec(o, 2, rings[i].flags, 0, NULL);
        int w = r ? r : wait_bo(&bb, 2000000000ll);
        char nm[64]; snprintf(nm, sizeof nm, "exec-store@%s", rings[i].name);
        result(nm, r == 0 && w == 0 && data.map[i] == v, "exec=%d wait=%d got=0x%08x", r, w, data.map[i]);
    }
    bo_free(&bb); bo_free(&data);
}

/* gem_exec_nop: many back-to-back batches, then a store to check ordering */
static void t_nop(void) {
    struct bo bb, st, data; bo_new(&bb, 4096, A_BATCH); bo_new(&st, 4096, A_BATCH + 0x10000); bo_new(&data, 4096, A_DATA);
    bb.map[0] = MI_BBE;
    uint32_t *b = st.map; b[0] = MI_SDI | 2; b[1] = (uint32_t)A_DATA; b[2] = 0; b[3] = 0x600D; b[4] = MI_BBE;
    for (int i = 0; i < NRINGS; i++) {
        data.map[0] = 0;
        uint64_t t0 = now_ns(); int r = 0, n = 0;
        while (n < 256 && !r) { struct bo *o[] = { &bb }; r = exec(o, 1, rings[i].flags, 0, NULL); n++; }
        struct bo *o2[] = { &data, &st };
        if (!r) r = exec(o2, 2, rings[i].flags, 0, NULL);
        int w = r ? r : wait_bo(&st, 5000000000ll);
        char nm[64]; snprintf(nm, sizeof nm, "exec-nop@%s", rings[i].name);
        result(nm, r == 0 && w == 0 && data.map[0] == 0x600D, "%d nops, %.1f us/exec, exec=%d wait=%d",
               n, (now_ns() - t0) / 1000.0 / n, r, w);
    }
    bo_free(&bb); bo_free(&st); bo_free(&data);
}

/* MI_MATH + LRI(GPR) + SRM in a user batch on rcs (CS GPRs are user-writable) */
static void t_math(void) {
    struct bo bb, data; bo_new(&bb, 4096, A_BATCH); bo_new(&data, 4096, A_DATA);
    const uint32_t base = 0x2000, gpr0 = base + 0x600;
    uint32_t *b = bb.map, k = 0;
    b[k++] = MI_LRI | 1; b[k++] = gpr0; b[k++] = 1000;    b[k++] = MI_LRI | 1; b[k++] = gpr0 + 4; b[k++] = 0;
    b[k++] = MI_LRI | 1; b[k++] = gpr0 + 8; b[k++] = 234; b[k++] = MI_LRI | 1; b[k++] = gpr0 + 12; b[k++] = 0;
    b[k++] = MI_MATH(4);
    b[k++] = ALU(0x080, 0x20, 0); b[k++] = ALU(0x080, 0x21, 1); b[k++] = ALU(0x101, 0, 0); b[k++] = ALU(0x180, 2, 0x31);
    b[k++] = MI_SRM | 2; b[k++] = gpr0 + 16; b[k++] = (uint32_t)A_DATA; b[k++] = 0;
    b[k++] = MI_BBE;
    struct bo *o[] = { &data, &bb };
    int r = exec(o, 2, I915_EXEC_RENDER, 0, NULL);
    int w = r ? r : wait_bo(&bb, 2000000000ll);
    result("mi-math@rcs0", r == 0 && w == 0 && data.map[0] == 766, "exec=%d wait=%d got=%u (want 766)", r, w, data.map[0]);
    bo_free(&bb); bo_free(&data);
}

/* gem_ctx_create: many contexts, each stores its index */
static void t_ctx(void) {
    struct bo bb, data; bo_new(&bb, 4096, A_BATCH); bo_new(&data, 4096, A_DATA);
    int ok = 1, n = 32, done = 0; char why[128] = "";
    for (int i = 0; i < n && ok; i++) {
        struct drm_i915_gem_context_create_ext c = { 0 };
        if (ioctl(fd, DRM_IOCTL_I915_GEM_CONTEXT_CREATE_EXT, &c)) { ok = 0; snprintf(why, sizeof why, "create errno %d", errno); break; }
        uint32_t *b = bb.map; b[0] = MI_SDI | 2; b[1] = (uint32_t)(A_DATA + 4 * i); b[2] = 0; b[3] = 0x1000 + i; b[4] = MI_BBE;
        struct bo *o[] = { &data, &bb };
        int r = exec(o, 2, rings[i % NRINGS].flags, c.ctx_id, NULL);
        if (!r) r = wait_bo(&bb, 2000000000ll);
        if (r) { ok = 0; snprintf(why, sizeof why, "ctx %u exec/wait %d", c.ctx_id, r); }
        struct drm_i915_gem_context_destroy d = { .ctx_id = c.ctx_id };
        ioctl(fd, DRM_IOCTL_I915_GEM_CONTEXT_DESTROY, &d);
        done++;
    }
    for (int i = 0; i < done && ok; i++) if (data.map[i] != 0x1000u + i) { ok = 0; snprintf(why, sizeof why, "slot %d = 0x%x", i, data.map[i]); }
    result("ctx-create", ok, "%d contexts %s", done, why);
    bo_free(&bb); bo_free(&data);
}

/* gem_exec_fence: out-fence signals; a semaphore-gated batch on bcs released by rcs */
static void t_fence(void) {
    struct bo bb, bb2, data; bo_new(&bb, 4096, A_BATCH); bo_new(&bb2, 4096, A_BATCH + 0x10000); bo_new(&data, 4096, A_DATA);
    uint32_t *b = bb.map; b[0] = MI_SDI | 2; b[1] = (uint32_t)A_DATA; b[2] = 0; b[3] = 0xFE; b[4] = MI_BBE;
    int f = -1; struct bo *o[] = { &data, &bb };
    int r = exec(o, 2, I915_EXEC_RENDER, 0, &f);
    struct pollfd p = { .fd = f, .events = POLLIN };
    int pr = r ? -1 : poll(&p, 1, 2000);
    result("exec-fence-out@rcs0", r == 0 && pr == 1 && data.map[0] == 0xFE, "exec=%d poll=%d got=0x%x", r, pr, data.map[0]);
    if (f >= 0) close(f);
    /* user semaphore: bcs waits (MI_SEMAPHORE_WAIT poll, ppgtt) for data[1] == 1, then writes data[2] */
    data.map[1] = 0; data.map[2] = 0;
    uint32_t k = 0; b = bb.map;
    b[k++] = MI_SEM_WAIT | (1u << 15) | (4u << 12) | 2; b[k++] = 1; b[k++] = (uint32_t)(A_DATA + 4); b[k++] = 0;
    b[k++] = MI_SDI | 2; b[k++] = (uint32_t)(A_DATA + 8); b[k++] = 0; b[k++] = 0x5E;
    b[k++] = MI_BBE;
    obj_extra = EXEC_OBJECT_ASYNC;  /* no implicit fencing: the GPU semaphore orders them */
    r = exec(o, 2, I915_EXEC_BLT, 0, NULL);
    usleep(50000);
    uint32_t before = data.map[2];
    uint32_t *c = bb2.map; c[0] = MI_SDI | 2; c[1] = (uint32_t)(A_DATA + 4); c[2] = 0; c[3] = 1; c[4] = MI_BBE;
    struct bo *o2[] = { &data, &bb2 };
    int r2 = exec(o2, 2, I915_EXEC_RENDER, 0, NULL);
    obj_extra = 0;
    int w = wait_bo(&bb, 3000000000ll);
    result("semaphore-wait@bcs0", r == 0 && r2 == 0 && w == 0 && before == 0 && data.map[2] == 0x5E,
           "exec=%d/%d wait=%d before=0x%x after=0x%x", r, r2, w, before, data.map[2]);
    bo_free(&bb); bo_free(&bb2); bo_free(&data);
}

/* GEM blits: XY_SRC_COPY, XY_FAST_COPY (linear/X/Y), XY_COLOR and XY_FAST_COLOR, checked on the CPU. */
static uint64_t tile_off(int tiling, int pitch, int xb, int y) {
    if (tiling == 1) return (uint64_t)(y / 8) * pitch * 8 + (xb / 512) * 4096 + (y % 8) * 512 + xb % 512;
    if (tiling == 2) return (uint64_t)(y / 32) * pitch * 32 + (xb / 128) * 4096 + (xb % 128 / 16) * 512 + (y % 32) * 16 + xb % 16;
    return (uint64_t)y * pitch + xb;
}
static void t_blit(void) {
    const int W = 512, H = 256, P = 2048; /* 32bpp, pitch multiple of 512 (X) and 128 (Y) */
    const uint64_t sz = (uint64_t)P * H;
    struct bo bb, src, tmp, tmp2, dst;
    bo_new(&bb, 4096, A_BATCH); bo_new(&src, sz, A_SRC); bo_new(&tmp, sz, A_TMP); bo_new(&tmp2, sz, A_TMP + 0x1000000); bo_new(&dst, sz, A_DST);
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) src.map[y * P / 4 + x] = (uint32_t)(y * 7919 + x * 31) ^ 0xA5000000u;
    uint32_t *b = bb.map, k = 0;
    /* 1. fast copy linear src -> Y tmp */
    b[k++] = (2u << 29) | (0x42u << 22) | (0u << 20) | (2u << 13) | 8;
    b[k++] = (3u << 24) | (P / 4); b[k++] = 0; b[k++] = (H << 16) | W;
    b[k++] = (uint32_t)A_TMP; b[k++] = 0; b[k++] = 0; b[k++] = P; b[k++] = (uint32_t)A_SRC; b[k++] = 0;
    /* 2. fast copy Y tmp -> X tmp2 */
    b[k++] = (2u << 29) | (0x42u << 22) | (2u << 20) | (1u << 13) | 8;
    b[k++] = (3u << 24) | (P / 4); b[k++] = 0; b[k++] = (H << 16) | W;
    b[k++] = (uint32_t)(A_TMP + 0x1000000); b[k++] = 0; b[k++] = 0; b[k++] = P / 4; b[k++] = (uint32_t)A_TMP; b[k++] = 0;
    /* 3. src copy X tmp2 -> linear dst (ROP SRCCOPY, 32bpp, RGB+A) */
    b[k++] = (2u << 29) | (0x53u << 22) | (3u << 20) | (1u << 15) | 8;
    b[k++] = (3u << 24) | (0xCCu << 16) | P; b[k++] = 0; b[k++] = (H << 16) | W;
    b[k++] = (uint32_t)A_DST; b[k++] = 0; b[k++] = 0; b[k++] = P / 4; b[k++] = (uint32_t)(A_TMP + 0x1000000); b[k++] = 0;
    /* 4. color fill a rect in dst: x 10..30, y 20..40 */
    b[k++] = (2u << 29) | (0x50u << 22) | (3u << 20) | 5;
    b[k++] = (3u << 24) | (0xF0u << 16) | P; b[k++] = (20u << 16) | 10; b[k++] = (40u << 16) | 30;
    b[k++] = (uint32_t)A_DST; b[k++] = 0; b[k++] = 0x13579BDFu;
    /* 5. Gen12 fast fill in a different, non-aligned rect (same packet as native BCS). */
    b[k++] = (2u << 29) | (0x44u << 22) | (2u << 19) | 9;
    b[k++] = (P - 1) | (4u << 21);
    b[k++] = (43u << 16) | 17; b[k++] = (62u << 16) | 48;
    b[k++] = (uint32_t)A_DST; b[k++] = 0; b[k++] = 0;
    b[k++] = 0x24468ACEu; b[k++] = 0; b[k++] = 0; b[k++] = 0;
    b[k++] = MI_FLUSH_DW | 2; b[k++] = 0; b[k++] = 0; b[k++] = 0;
    b[k++] = MI_BBE;
    struct bo *o[] = { &src, &tmp, &tmp2, &dst, &bb };
    int r = exec(o, 5, I915_EXEC_BLT, 0, NULL);
    int w = r ? r : wait_bo(&bb, 5000000000ll);
    long ybad = 0, xbad = 0, dbad = 0, cbad = 0;
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) {
        uint32_t v = src.map[y * P / 4 + x];
        int in = x >= 10 && x < 30 && y >= 20 && y < 40;
        int fast = x >= 17 && x < 48 && y >= 43 && y < 62;
        if (tmp.map[tile_off(2, P, 4 * x, y) / 4] != v) ybad++;
        if (tmp2.map[tile_off(1, P, 4 * x, y) / 4] != v) xbad++;
        if (fast) {
            if (dst.map[y * P / 4 + x] != 0x24468ACEu) cbad++;
        } else if (dst.map[y * P / 4 + x] != (in ? 0x13579BDFu : v)) dbad++;
    }
    result("blit-fast-copy-linear-to-y@bcs0", !r && !w && ybad == 0, "exec=%d wait=%d bad=%ld", r, w, ybad);
    result("blit-fast-copy-y-to-x@bcs0", !r && !w && xbad == 0, "bad=%ld", xbad);
    result("blit-src-copy-x-to-linear+color@bcs0", !r && !w && dbad == 0, "bad=%ld", dbad);
    result("blit-fast-color-linear@bcs0", !r && !w && cbad == 0, "bad=%ld", cbad);
    bo_free(&bb); bo_free(&src); bo_free(&tmp); bo_free(&tmp2); bo_free(&dst);
}

/* Kernel log marker: linux_verdict.py --allow-hang FILE accepts a hang only
 * between "igt: begin E" and "igt: end E rc=N". */
static void kmsg(const char *s) {
    int k = open("/dev/kmsg", O_WRONLY | O_CLOEXEC);
    if (k < 0 || write(k, s, strlen(s)) < 0) printf("gemtest: /dev/kmsg errno %d\n", errno);
    if (k >= 0) close(k);
}

/* gem_reset_stats / hang: a non-preemptible spinner is reset by i915 (preempt timeout /
 * heartbeat), its fence errors, the innocent context's work still completes. */
static void t_hang(void) {
    struct drm_i915_gem_context_create_ext c = { 0 };
    if (ioctl(fd, DRM_IOCTL_I915_GEM_CONTEXT_CREATE_EXT, &c)) { result("hang-reset@rcs0", 0, "ctx create %d", errno); return; }
    struct bo bb, bb2, data, idata; bo_new(&bb, 4096, A_BATCH); bo_new(&bb2, 4096, A_BATCH + 0x10000); bo_new(&data, 4096, A_DATA);
    bo_new(&idata, 4096, A_DATA + 0x10000); /* innocent's own target: no implicit dependency on the guilty batch */
    uint32_t *b = bb.map, k = 0;
    b[k++] = MI_SDI | 2; b[k++] = (uint32_t)A_DATA; b[k++] = 0; b[k++] = 1;           /* "running" */
    uint32_t loop = k * 4;
    for (int i = 0; i < 64; i++) b[k++] = MI_NOOP;
    b[k++] = MI_BB_START | (1u << 8) | 1; b[k++] = (uint32_t)(A_BATCH + loop); b[k++] = 0;
    int f = -1; struct bo *o[] = { &data, &bb };
    int r = exec(o, 2, I915_EXEC_RENDER, c.ctx_id, &f);
    uint64_t t0 = now_ns();
    for (int i = 0; i < 200 && data.map[0] != 1; i++) usleep(10000);
    int started = data.map[0] == 1;
    /* innocent context on the same engine */
    uint32_t *d = bb2.map; d[0] = MI_SDI | 2; d[1] = (uint32_t)(A_DATA + 0x10000); d[2] = 0; d[3] = 0x1A; d[4] = MI_BBE;
    struct bo *o2[] = { &idata, &bb2 };
    int r2 = exec(o2, 2, I915_EXEC_RENDER, 0, NULL);
    struct pollfd p = { .fd = f, .events = POLLIN };
    int pr = f >= 0 ? poll(&p, 1, 20000) : -1;
    /* poll only says "signaled"; the sync_file status tells success (1) from error (< 0) */
    struct sync_file_info si = { .num_fences = 0 };
    int sr = f < 0 ? -EBADF : ioctl(f, SYNC_IOC_FILE_INFO, &si) ? -errno : 0;
    double secs = (now_ns() - t0) / 1e9;
    int w2 = wait_bo(&bb2, 10000000000ll);
    struct drm_i915_reset_stats rs = { .ctx_id = c.ctx_id };
    int rr = ioctl(fd, DRM_IOCTL_I915_GET_RESET_STATS, &rs);
    struct drm_i915_reset_stats rs0 = { .ctx_id = 0 };
    int rr0 = ioctl(fd, DRM_IOCTL_I915_GET_RESET_STATS, &rs0) ? -errno : 0;
    result("hang-reset@rcs0", !r && !r2 && started && pr == 1 && w2 == 0 && idata.map[0] == 0x1A && rr == 0 && rs.batch_active >= 1,
           "exec=%d started=%d fence-poll=%d after %.2fs innocent=0x%x wait=%d stats: guilty active=%u pending=%u, default ctx active=%u pending=%u",
           r, started, pr, secs, idata.map[0], w2, rs.batch_active, rs.batch_pending, rs0.batch_active, rs0.batch_pending);
    if (hang_strict) {
        result("hang-fence-error@rcs0", pr == 1 && sr == 0 && si.status < 0, "poll=%d ioctl=%d status=%d fences=%u",
               pr, sr, si.status, si.num_fences);
        result("hang-innocent-stats@rcs0", rr0 == 0 && rs0.batch_active == 0 && rs0.batch_pending == 0,
               "ioctl=%d active=%u pending=%u", rr0, rs0.batch_active, rs0.batch_pending);
    }
    if (f >= 0) close(f);
    /* engine still works after the reset */
    d[3] = 0x2B;
    r2 = exec(o2, 2, I915_EXEC_RENDER, 0, NULL);
    w2 = r2 ? r2 : wait_bo(&bb2, 3000000000ll);
    result("after-reset@rcs0", !r2 && !w2 && idata.map[0] == 0x2B, "exec=%d wait=%d got=0x%x", r2, w2, idata.map[0]);
    struct drm_i915_gem_context_destroy dd = { .ctx_id = c.ctx_id };
    int dr = ioctl(fd, DRM_IOCTL_I915_GEM_CONTEXT_DESTROY, &dd) ? -errno : 0;
    if (hang_strict) {
        /* the id must be gone, not merely the ioctl accepted */
        struct drm_i915_reset_stats gone = { .ctx_id = c.ctx_id };
        int gr = ioctl(fd, DRM_IOCTL_I915_GET_RESET_STATS, &gone) ? -errno : 0;
        result("hang-context-destroy@rcs0", dr == 0 && gr == -ENOENT, "destroy=%d lookup=%d (want %d)", dr, gr, -ENOENT);
    }
    bo_free(&bb); bo_free(&bb2); bo_free(&data); bo_free(&idata);
}

/* GPGPU compute on rcs0: hand-built Gen12 GPGPU batch (PIPELINE_SELECT,
 * STATE_BASE_ADDRESS, MEDIA_VFE_STATE, MEDIA_CURBE_LOAD,
 * MEDIA_INTERFACE_DESCRIPTOR_LOAD, GPGPU_WALKER) running ../gpu backend
 * kernels; results checked against a CPU reference. */
#include "gen12_kernels.h"
#define A_KERN  0x5000000ull
#define A_STATE 0x5100000ull
#define A_BUF   0x5200000ull

/* Dispatch `groups` x 1 x 1 groups of `local` invocations (SIMD16). */
static int compute_run(const uint32_t *kern, size_t kwords, struct bo *bufs, int nbuf, int groups, int local) {
    int nthr = (local + 15) / 16;
    struct bo kb, sb, bb;
    bo_new(&kb, 65536, A_KERN); bo_new(&sb, 65536, A_STATE); bo_new(&bb, 4096, A_BATCH);
    memcpy(kb.map, kern, kwords * 4);
    uint32_t *s = sb.map;
    for (int b = 0; b < nbuf; b++) {                  /* RENDER_SURFACE_STATE: SURFTYPE_BUFFER, RAW */
        uint32_t *ss = s + (b * 64) / 4, m = (uint32_t)bufs[b].size - 1;
        ss[0] = (4u << 29) | (511u << 18);
        ss[2] = (m & 0x7F) | (((m >> 7) & 0x3FFF) << 16);
        ss[3] = ((m >> 21) & 0x7FF) << 21;
        ss[8] = (uint32_t)bufs[b].addr; ss[9] = (uint32_t)(bufs[b].addr >> 32);
        s[0x400 / 4 + b] = b * 64;                    /* binding table entry b -> surface state */
    }
    uint32_t *idd = s + 0x800 / 4;                    /* INTERFACE_DESCRIPTOR_DATA */
    idd[0] = 0; idd[1] = 0; idd[2] = 0; idd[3] = 0;
    idd[4] = 0x400 | nbuf; idd[5] = 1u << 16; idd[6] = nthr; idd[7] = 0;
    for (int t = 0; t < nthr; t++) s[(0xC00 + 32 * t) / 4] = t;   /* per-thread CURBE: thread index */
    uint32_t *c = bb.map; int n = 0;
    c[n++] = 0x69040302;                              /* PIPELINE_SELECT GPGPU */
    c[n++] = 0x7A000004; c[n++] = (1u << 20) | (1u << 11) | (1u << 2); c[n++] = 0; c[n++] = 0; c[n++] = 0; c[n++] = 0; /* PIPE_CONTROL CS stall, I$/state inval */
    c[n++] = 0x61010014;                              /* STATE_BASE_ADDRESS */
    c[n++] = 1; c[n++] = 0; c[n++] = 0;
    c[n++] = (uint32_t)A_STATE | 1; c[n++] = 0;       /* surface state base */
    c[n++] = (uint32_t)A_STATE | 1; c[n++] = 0;       /* dynamic state base */
    c[n++] = 1; c[n++] = 0;                           /* indirect object base */
    c[n++] = (uint32_t)A_KERN | 1; c[n++] = 0;        /* instruction base */
    c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001;
    c[n++] = 1; c[n++] = 0; c[n++] = 0; c[n++] = 1; c[n++] = 0; c[n++] = 0;
    c[n++] = 0x70000007; c[n++] = 0; c[n++] = 0;      /* MEDIA_VFE_STATE */
    c[n++] = (63u << 16) | (2u << 8); c[n++] = 0; c[n++] = (2u << 16) | (uint32_t)nthr; c[n++] = 0; c[n++] = 0; c[n++] = 0;
    c[n++] = 0x70010002; c[n++] = 0; c[n++] = 32 * nthr; c[n++] = 0xC00;   /* MEDIA_CURBE_LOAD */
    c[n++] = 0x70020002; c[n++] = 0; c[n++] = 32; c[n++] = 0x800;          /* MEDIA_INTERFACE_DESCRIPTOR_LOAD */
    c[n++] = 0x7105000D; c[n++] = 0; c[n++] = 0; c[n++] = 0;               /* GPGPU_WALKER */
    c[n++] = (1u << 30) | (uint32_t)(nthr - 1); c[n++] = 0; c[n++] = 0; c[n++] = groups;
    c[n++] = 0; c[n++] = 0; c[n++] = 1; c[n++] = 0; c[n++] = 1;
    int rem = local - (nthr - 1) * 16;
    c[n++] = rem >= 32 ? 0xFFFFFFFFu : (1u << rem) - 1; c[n++] = 0xFFFFFFFF;
    c[n++] = 0x70040000;                              /* MEDIA_STATE_FLUSH */
    c[n++] = 0;
    c[n++] = 0x7A000004; c[n++] = (1u << 20) | (1u << 5); c[n++] = 0; c[n++] = 0; c[n++] = 0; c[n++] = 0; /* CS stall, DC flush */
    c[n++] = MI_BBE;
    struct bo *o[8]; int k = 0;
    for (int b = 0; b < nbuf; b++) o[k++] = &bufs[b];
    o[k++] = &kb; o[k++] = &sb; o[k++] = &bb;
    int r = exec(o, k, I915_EXEC_RENDER, 0, NULL);
    int w = r ? r : wait_bo(&bb, 5000000000ll);
    bo_free(&kb); bo_free(&sb); bo_free(&bb);
    return r ? r : w;
}

static void t_compute(void) {
    /* q_global_id: c[i] = a[i] * 3 + workgroupX, 4 groups of 64 */
    {
        int groups = 4, local = 64, N = groups * local;
        struct bo b[2]; bo_new(&b[0], 4096, A_BUF); bo_new(&b[1], 4096, A_BUF + 0x10000);
        int32_t *a = (int32_t *)b[0].map, *o = (int32_t *)b[1].map;
        for (int i = 0; i < N; i++) { a[i] = (i * 7919) % 601 - 300; o[i] = 0x5A5A5A5A; }
        int r = compute_run(k_q_global_id, sizeof k_q_global_id / 4, b, 2, groups, local);
        int bad = 0, first = -1;
        for (int i = 0; i < N; i++) if (o[i] != a[i] * 3 + i / local) { if (first < 0) first = i; bad++; }
        result("compute-global-id@rcs0", r == 0 && bad == 0, "rc=%d mismatches=%d/%d first=%d got=%d want=%d",
               r, bad, N, first, first >= 0 ? o[first] : 0, first >= 0 ? a[first] * 3 + first / local : 0);
        bo_free(&b[0]); bo_free(&b[1]);
    }
    /* select_lt: c[i] = a[i] < b[i] ? a[i] * 2 : b[i] - a[i] (divergent select), 64 invocations */
    {
        int N = 64;
        struct bo b[3]; for (int i = 0; i < 3; i++) bo_new(&b[i], 4096, A_BUF + 0x10000ull * i);
        int32_t *x = (int32_t *)b[0].map, *y = (int32_t *)b[1].map, *o = (int32_t *)b[2].map;
        for (int i = 0; i < N; i++) { x[i] = (i * 37) % 101 - 50; y[i] = (i * 53) % 97 - 48; o[i] = 0x5A5A5A5A; }
        int r = compute_run(k_select_lt, sizeof k_select_lt / 4, b, 3, 1, N);
        int bad = 0;
        for (int i = 0; i < N; i++) if (o[i] != (x[i] < y[i] ? x[i] * 2 : y[i] - x[i])) bad++;
        result("compute-select@rcs0", r == 0 && bad == 0, "rc=%d mismatches=%d/%d", r, bad, N);
        for (int i = 0; i < 3; i++) bo_free(&b[i]);
    }
}

/* GTT mmap through a fence detiles (gem_blits GTT mode, gem_mmap_gtt tiled):
 * write linear (x, y) through the GTT view, find it at the X/Y tiled spot
 * through a CPU (WB) view of the same pages. */
static void t_fence_detile(void) {
    static const struct { const char *n; uint32_t tiling, stride; } m[] = {
        { "fence-detile-x", I915_TILING_X, 1024 }, { "fence-detile-y", I915_TILING_Y, 256 } };
    for (int k = 0; k < 2; k++) {
        struct bo b; bo_new(&b, 65536, A_TMP);
        struct drm_i915_gem_set_tiling st = { .handle = b.handle, .tiling_mode = m[k].tiling, .stride = m[k].stride };
        if (ioctl(fd, DRM_IOCTL_I915_GEM_SET_TILING, &st)) { result(m[k].n, -1, "set_tiling errno %d", errno); bo_free(&b); continue; }
        struct drm_i915_gem_mmap_gtt mg = { .handle = b.handle };
        if (ioctl(fd, DRM_IOCTL_I915_GEM_MMAP_GTT, &mg)) { result(m[k].n, -1, "no GTT mmap (errno %d)", errno); bo_free(&b); continue; }
        uint32_t *g = mmap(NULL, b.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, mg.offset);
        if (g == MAP_FAILED) { result(m[k].n, 0, "GTT mmap failed errno %d", errno); bo_free(&b); continue; }
        uint32_t pitch = m[k].stride, rows = (uint32_t)(b.size / pitch);
        for (uint32_t y = 0; y < rows; y++)
            for (uint32_t x = 0; x < pitch / 4; x += 7) g[(y * pitch) / 4 + x] = 0xC0000000u | (y << 12) | x;
        struct drm_i915_gem_set_domain sd = { .handle = b.handle, .read_domains = I915_GEM_DOMAIN_CPU, .write_domain = 0 };
        ioctl(fd, DRM_IOCTL_I915_GEM_SET_DOMAIN, &sd);
        int bad = 0; uint32_t fx = 0, fy = 0, got = 0;
        for (uint32_t y = 0; y < rows; y++)
            for (uint32_t x = 0; x < pitch / 4; x += 7) {
                uint32_t xb = x * 4, t;
                if (m[k].tiling == I915_TILING_X)
                    t = (y / 8) * pitch * 8 + (xb / 512) * 4096 + (y % 8) * 512 + xb % 512;
                else
                    t = (y / 32) * pitch * 32 + (xb / 128) * 4096 + ((xb % 128) / 16) * 512 + (y % 32) * 16 + xb % 16;
                uint32_t v = b.map[t / 4];
                if (v != (0xC0000000u | (y << 12) | x)) { if (!bad) { fx = x; fy = y; got = v; } bad++; }
            }
        result(m[k].n, bad == 0, "stride %u: %d mismatches, first (%u,%u) got 0x%08x", pitch, bad, fx, fy, got);
        munmap(g, b.size);
        bo_free(&b);
    }
}

/* ../gpu compiled-kernel packages (GKP v1, ../gpu/docs/gkp.md): loader +
 * GPGPU dispatch from ../gpu/tools/intel/gkp_run.h, samples vendored here. */
#include "gkp_run.h"

int main(int argc, char **argv) {
    const char *dev = argc > 1 ? argv[1] : "/dev/dri/card0";
    const char *only = argc > 2 ? argv[2] : "";
    fd = open(dev, O_RDWR);
    if (fd < 0) { printf("GEMTEST open FAIL %s errno %d\n", dev, errno); return 1; }
    struct { const char *n; void (*f)(void); } T[] = {
        { "basic", t_basic }, { "store", t_store }, { "nop", t_nop }, { "math", t_math }, { "ctx", t_ctx },
        { "fence", t_fence }, { "blit", t_blit }, { "compute", t_compute }, { "fence-detile", t_fence_detile }, { "compute-gkp", t_compute_gkp }, { "hang", t_hang },
    };
    hang_strict = strstr(only, "hang-strict") != NULL;
    for (unsigned i = 0; i < sizeof T / sizeof T[0]; i++)
        if (!*only || strstr(only, T[i].n)) {
            int window = hang_strict && T[i].f == t_hang;
            printf("GEMTEST-BEGIN %s\n", T[i].n); fflush(stdout);
            if (window) kmsg("igt: begin gemtest@hang\n");
            T[i].f();
            if (window) kmsg(failures ? "igt: end gemtest@hang rc=1\n" : "igt: end gemtest@hang rc=0\n");
        }
    printf("GEMTEST-END failures=%d\n", failures);
    return failures ? 1 : 0;
}
