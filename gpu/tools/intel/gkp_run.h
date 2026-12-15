/* GKP loader + GPGPU dispatch for gemtest.c (../gpu/docs/gkp.md).
 * Include after gemtest's struct bo / bo_new / bo_free / exec / wait_bo /
 * result / A_BATCH / MI_BBE definitions. Everything the dispatch needs comes
 * from the package: SIMD, threads per group, CURBE layout, IDD template,
 * binding kinds, SLM, scratch, walker fields. */
#include "gkp_format.h"
#include "gkp_samples.h"

#define GKP_A_KERN    0x5000000ull
#define GKP_A_STATE   0x5100000ull
#define GKP_A_SCRATCH 0x5800000ull
#define GKP_A_BUF     0x5200000ull

/* Package checks a driver makes: magic, version, size, checksum, ranges. */
static const char *gkp_check(const uint32_t *p, size_t bytes) {
    if (bytes < GKP_HEADER_BYTES) return "short";
    if (p[GKP_H_MAGIC] != GKP_MAGIC) return "magic";
    if (p[GKP_H_VERSION] != GKP_VERSION) return "version";
    if (p[GKP_H_TOTAL_BYTES] != bytes) return "size";
    uint32_t h = 2166136261u;
    const uint8_t *b = (const uint8_t *)p;
    for (size_t i = 0; i < bytes; i++) {
        uint8_t v = (i / 4 == GKP_H_CHECKSUM) ? 0 : b[i];
        h = (h ^ v) * 16777619u;
    }
    if (h != p[GKP_H_CHECKSUM]) return "checksum";
    if (p[GKP_H_ISA_OFFSET] % 64 || p[GKP_H_ISA_OFFSET] + p[GKP_H_ISA_BYTES] > bytes) return "isa range";
    if (p[GKP_H_BINDING_OFFSET] + p[GKP_H_BINDING_COUNT] * GKP_BINDING_BYTES > bytes) return "binding range";
    if (p[GKP_H_CURBE_OFFSET] + p[GKP_H_CURBE_COUNT] * GKP_CURBE_ENTRY_BYTES > bytes) return "curbe range";
    if (p[GKP_H_IDD_OFFSET] + GKP_IDD_BYTES > bytes) return "idd range";
    return 0;
}

/* Run `groups` x 1 x 1 groups of package `p`; bufs[i] is bound at BTI i. */
static int gkp_compute_run(const uint32_t *p, size_t bytes, struct bo *bufs, int nbuf, int groups) {
    const char *err = gkp_check(p, bytes);
    if (err) { printf("GEMTEST gkp: bad package: %s\n", err); return -EINVAL; }
    int nthr = (int)p[GKP_H_THREADS_PER_GROUP];
    int cross = (int)p[GKP_H_CROSS_THREAD_REGS], per = (int)p[GKP_H_PER_THREAD_REGS];
    int curbe_bytes = (cross + nthr * per) * 32;
    struct bo kb, sb, bb, scr; int have_scr = 0;
    bo_new(&kb, 65536, GKP_A_KERN); bo_new(&sb, 65536, GKP_A_STATE); bo_new(&bb, 4096, A_BATCH);
    memcpy(kb.map, (const uint8_t *)p + p[GKP_H_ISA_OFFSET], p[GKP_H_ISA_BYTES]);
    uint32_t *s = sb.map;
    /* surface states at 0x0 + 64*bti, binding table at 0x400 */
    for (uint32_t i = 0; i < p[GKP_H_BINDING_COUNT]; i++) {
        const uint32_t *e = p + (p[GKP_H_BINDING_OFFSET] + i * GKP_BINDING_BYTES) / 4;
        uint32_t bti = e[GKP_B_BTI];
        if (e[GKP_B_KIND] != GKP_KIND_BUFFER) continue;  /* images: not used by the samples */
        if ((int)bti >= nbuf) { printf("GEMTEST gkp: BTI %u not provided\n", bti); return -EINVAL; }
        uint32_t *ss = s + (bti * 64) / 4, m = (uint32_t)bufs[bti].size - 1;
        ss[0] = (4u << 29) | (e[GKP_B_FORMAT] << 18);
        ss[2] = (m & 0x7F) | (((m >> 7) & 0x3FFF) << 16);
        ss[3] = ((m >> 21) & 0x7FF) << 21;
        ss[8] = (uint32_t)bufs[bti].addr; ss[9] = (uint32_t)(bufs[bti].addr >> 32);
        s[0x400 / 4 + bti] = bti * 64;
    }
    /* IDD at 0x800: the package's template + kernel start (0) + BT pointer */
    uint32_t *idd = s + 0x800 / 4;
    memcpy(idd, p + p[GKP_H_IDD_OFFSET] / 4, GKP_IDD_BYTES);
    idd[0] |= 0;                       /* ISA at Instruction Base + 0 */
    idd[4] |= 0x400;
    /* CURBE at 0xC00: cross-thread block then per-thread blocks */
    for (uint32_t i = 0; i < p[GKP_H_CURBE_COUNT]; i++) {
        const uint32_t *e = p + (p[GKP_H_CURBE_OFFSET] + i * GKP_CURBE_ENTRY_BYTES) / 4;
        if (e[GKP_C_KIND] != GKP_CURBE_THREAD_INDEX || e[GKP_C_REGION] != GKP_REGION_PER_THREAD) {
            printf("GEMTEST gkp: unsupported CURBE entry kind %u\n", e[GKP_C_KIND]); return -EINVAL;
        }
        for (int t = 0; t < nthr; t++) s[(0xC00 + cross * 32 + t * per * 32 + e[GKP_C_OFFSET]) / 4] = t;
    }
    uint32_t vfe1 = 0;
    if (p[GKP_H_SCRATCH_BYTES]) {        /* per-thread scratch x 1024 thread slots (FFTID) */
        bo_new(&scr, (uint64_t)p[GKP_H_SCRATCH_BYTES] * 1024, GKP_A_SCRATCH); have_scr = 1;
        vfe1 = (uint32_t)GKP_A_SCRATCH | p[GKP_H_VFE_SCRATCH_ENC];
    }
    uint32_t *c = bb.map; int n = 0;
    c[n++] = 0x69040302;                              /* PIPELINE_SELECT GPGPU */
    c[n++] = 0x7A000004; c[n++] = (1u << 20) | (1u << 11) | (1u << 2); c[n++] = 0; c[n++] = 0; c[n++] = 0; c[n++] = 0; /* PIPE_CONTROL: 6 dwords on Gen12 */
    c[n++] = 0x61010014;                              /* STATE_BASE_ADDRESS */
    c[n++] = 1; c[n++] = 0; c[n++] = 0;               /* general state base 0 */
    c[n++] = (uint32_t)GKP_A_STATE | 1; c[n++] = 0;   /* surface state base */
    c[n++] = (uint32_t)GKP_A_STATE | 1; c[n++] = 0;   /* dynamic state base */
    c[n++] = 1; c[n++] = 0;                           /* indirect object base */
    c[n++] = (uint32_t)GKP_A_KERN | 1; c[n++] = 0;    /* instruction base */
    c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001; c[n++] = 0xFFFFF001;
    c[n++] = 1; c[n++] = 0; c[n++] = 0; c[n++] = 1; c[n++] = 0; c[n++] = 0;
    c[n++] = 0x70000007; c[n++] = vfe1; c[n++] = 0;   /* MEDIA_VFE_STATE (scratch) */
    c[n++] = (63u << 16) | (2u << 8); c[n++] = 0;
    c[n++] = (2u << 16) | (uint32_t)((curbe_bytes + 31) / 32); c[n++] = 0; c[n++] = 0; c[n++] = 0;
    c[n++] = 0x70010002; c[n++] = 0; c[n++] = curbe_bytes; c[n++] = 0xC00;   /* MEDIA_CURBE_LOAD */
    c[n++] = 0x70020002; c[n++] = 0; c[n++] = GKP_IDD_BYTES; c[n++] = 0x800; /* MEDIA_INTERFACE_DESCRIPTOR_LOAD */
    c[n++] = 0x7105000D; c[n++] = 0; c[n++] = 0; c[n++] = 0;               /* GPGPU_WALKER */
    c[n++] = (p[GKP_H_WALKER_SIMD] << 30) | (uint32_t)(nthr - 1); c[n++] = 0; c[n++] = 0; c[n++] = groups;
    c[n++] = 0; c[n++] = 0; c[n++] = 1; c[n++] = 0; c[n++] = 1;
    c[n++] = p[GKP_H_RIGHT_MASK]; c[n++] = 0xFFFFFFFF;
    c[n++] = 0x70040000; c[n++] = 0;                  /* MEDIA_STATE_FLUSH */
    c[n++] = 0x7A000004; c[n++] = (1u << 20) | (1u << 5); c[n++] = 0; c[n++] = 0; c[n++] = 0; c[n++] = 0; /* 6 dwords */
    c[n++] = MI_BBE;
    struct bo *o[12]; int k = 0;
    for (int b = 0; b < nbuf; b++) o[k++] = &bufs[b];
    if (have_scr) o[k++] = &scr;
    o[k++] = &kb; o[k++] = &sb; o[k++] = &bb;
    int r = exec(o, k, I915_EXEC_RENDER, 0, NULL);
    int w = r ? r : wait_bo(&bb, 5000000000ll);
    bo_free(&kb); bo_free(&sb); bo_free(&bb);
    if (have_scr) bo_free(&scr);
    return r ? r : w;
}

/* The ../gpu GKP samples (docs/gkp.md), checked against CPU references. */
static void t_compute_gkp(void) {
    enum { G = 4, L = 64, N = G * L };
    struct { const char *name; const uint32_t *pkg; size_t bytes; int nbuf; } ks[] = {
        { "compute-gkp-fill@rcs0", gkp_fill_i32, sizeof gkp_fill_i32, 1 },
        { "compute-gkp-vadd@rcs0", gkp_vadd_i32, sizeof gkp_vadd_i32, 3 },
        { "compute-gkp-saxpy@rcs0", gkp_saxpy_i32, sizeof gkp_saxpy_i32, 2 },
    };
    for (int t = 0; t < 3; t++) {
        struct bo b[3];
        int32_t x[N], y[N];
        for (int i = 0; i < ks[t].nbuf; i++) bo_new(&b[i], 4096, GKP_A_BUF + 0x10000ull * i);
        for (int i = 0; i < N; i++) { x[i] = (i * 7919) % 601 - 300; y[i] = (i * 104729) % 1009 - 500; }
        for (int i = 0; i < ks[t].nbuf; i++)
            for (int j = 0; j < N; j++) ((int32_t *)b[i].map)[j] = i == 0 ? x[j] : i == 1 ? y[j] : 0x5A5A5A5A;
        int r = gkp_compute_run(ks[t].pkg, ks[t].bytes, b, ks[t].nbuf, G);
        int bad = 0, first = -1;
        for (int i = 0; i < N; i++) {
            int32_t want, got;
            if (t == 0) { want = 3 * i + 7; got = ((int32_t *)b[0].map)[i]; }
            else if (t == 1) { want = x[i] + y[i]; got = ((int32_t *)b[2].map)[i]; }
            else { want = 5 * x[i] + y[i]; got = ((int32_t *)b[1].map)[i]; }
            if (got != want) { if (first < 0) first = i; bad++; }
        }
        result(ks[t].name, r == 0 && bad == 0, "rc=%d mismatches=%d/%d first=%d", r, bad, N, first);
        for (int i = 0; i < ks[t].nbuf; i++) bo_free(&b[i]);
    }
}
