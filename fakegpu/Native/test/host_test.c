/* host_test.c -- exercise libfakegpu_model.so through its C ABI, without QEMU.
 *
 *   cc -O2 -Wall -o host_test host_test.c -ldl
 *   ./host_test path/to/libfakegpu_model.so OUTDIR
 *
 * Implements fakegpu_host with a malloc'd guest RAM, a hand-advanced clock
 * and a recorded irq list, then checks IDs/BARs/config, BAR0 access, the
 * timer/vblank path after enabling pipe A by register writes, PASS at stop,
 * and the --trace-jsonl / --dma-snapshot-dir / --proof outputs.
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/resource.h>
#include <time.h>
#include <unistd.h>
#include "../fakegpu_model.h"

/* -DTRACE_ACCESS= to run without --trace-access */
#ifndef TRACE_ACCESS
#define TRACE_ACCESS "--trace-access",
#endif

/* ---- the ABI, resolved with dlsym ---- */
#define FNS(X) \
    X(uint32_t, fakegpu_abi_version, (void)) \
    X(void *, fakegpu_create, (const fakegpu_host *, int, const char **)) \
    X(void, fakegpu_destroy, (void *)) \
    X(uint16_t, fakegpu_vendor_id, (void *)) \
    X(uint16_t, fakegpu_device_id, (void *)) \
    X(uint32_t, fakegpu_class_code, (void *)) \
    X(int, fakegpu_bar_count, (void *)) \
    X(void, fakegpu_bar_info, (void *, int, fakegpu_bar *)) \
    X(int, fakegpu_config_read, (void *, uint32_t, uint32_t, uint32_t *)) \
    X(void, fakegpu_config_write, (void *, uint32_t, uint32_t, uint32_t)) \
    X(void, fakegpu_bar_read, (void *, int, uint64_t, void *, uint32_t)) \
    X(void, fakegpu_bar_write, (void *, int, uint64_t, const void *, uint32_t)) \
    X(void, fakegpu_reset, (void *)) \
    X(void, fakegpu_start, (void *)) \
    X(void, fakegpu_stop, (void *)) \
    X(void, fakegpu_on_timer, (void *)) \
    X(int, fakegpu_passed, (void *))
#define DECL(r, n, a) static r (*p_##n) a;
FNS(DECL)

/* ---- the fake host ---- */
#define RAM_SIZE (64u << 20)
static uint8_t *ram;
static int64_t now_ns;
static int64_t armed = -1;
static int arm_calls;
static int irqs[4096];
static int nirq;
static int dma_reads, dma_writes, dma_fail;

static int h_dma_read(void *o, uint64_t a, void *b, uint64_t n) {
    (void)o;
    if (a > RAM_SIZE || n > RAM_SIZE - a) { dma_fail++; return -1; }
    memcpy(b, ram + a, n); dma_reads++; return 0;
}
static int h_dma_write(void *o, uint64_t a, const void *b, uint64_t n) {
    (void)o;
    if (a > RAM_SIZE || n > RAM_SIZE - a) { dma_fail++; return -1; }
    memcpy(ram + a, b, n); dma_writes++; return 0;
}
static void h_irq(void *o, int v) { (void)o; if (nirq < 4096) irqs[nirq] = v; nirq++; }
static int64_t h_now(void *o) { (void)o; return now_ns; }
static void h_arm(void *o, int64_t due) { (void)o; armed = due; arm_calls++; }

/* ---- checks ---- */
static int fails, passes;
#define CHECK(cond, ...) do { if (cond) passes++; else { fails++; fprintf(stdout, "FAIL %s:%d: ", __FILE__, __LINE__); fprintf(stdout, __VA_ARGS__); fputc('\n', stdout); } } while (0)

static void *m;
static uint32_t r32(uint64_t off) { uint32_t v = 0xdeadbeef; p_fakegpu_bar_read(m, 0, off, &v, 4); return v; }
static void w32(uint64_t off, uint32_t v) { p_fakegpu_bar_write(m, 0, off, &v, 4); }

static double ms_since(struct timespec *t0) {
    struct timespec t1; clock_gettime(CLOCK_MONOTONIC, &t1);
    return (t1.tv_sec - t0->tv_sec) * 1e3 + (t1.tv_nsec - t0->tv_nsec) / 1e6;
}
static long rss_kb(void) {
    FILE *f = fopen("/proc/self/status", "r"); char line[256]; long v = -1;
    if (!f) return -1;
    while (fgets(line, sizeof line, f)) if (!strncmp(line, "VmRSS:", 6)) v = atol(line + 6);
    fclose(f); return v;
}
static int threads(void) {
    FILE *f = fopen("/proc/self/status", "r"); char line[256]; int v = -1;
    if (!f) return -1;
    while (fgets(line, sizeof line, f)) if (!strncmp(line, "Threads:", 8)) v = atoi(line + 8);
    fclose(f); return v;
}
static char *slurp(const char *path, long *len) {
    FILE *f = fopen(path, "rb"); if (!f) return NULL;
    fseek(f, 0, SEEK_END); long n = ftell(f); fseek(f, 0, SEEK_SET);
    char *b = malloc(n + 1); if (fread(b, 1, n, f) != (size_t)n) n = 0; b[n] = 0; fclose(f);
    if (len) *len = n;
    return b;
}

/* fire the host timer once: jump the clock to the armed due time */
static int fire(void) {
    if (armed < 0) return 0;
    if (armed > now_ns) now_ns = armed;
    p_fakegpu_on_timer(m);
    return 1;
}

int main(int argc, char **argv) {
    if (argc < 3) { fprintf(stderr, "usage: %s LIB.so OUTDIR\n", argv[0]); return 2; }
    const char *lib = argv[1], *out = argv[2];
    mkdir(out, 0755);
    char jsonl[1024], snap[1024], proof[1024], errlog[1024];
    snprintf(jsonl, sizeof jsonl, "%s/trace.jsonl", out);
    snprintf(snap, sizeof snap, "%s/dma", out);
    snprintf(proof, sizeof proof, "%s/proof.txt", out);
    snprintf(errlog, sizeof errlog, "%s/stop_stderr.log", out);
    unlink(proof);

    long rss0 = rss_kb(); int thr0 = threads();
    struct timespec t0; clock_gettime(CLOCK_MONOTONIC, &t0);
    void *so = dlopen(lib, RTLD_NOW | RTLD_LOCAL);
    if (!so) { fprintf(stderr, "dlopen: %s\n", dlerror()); return 2; }
#define RESOLVE(r, n, a) p_##n = (r (*) a)dlsym(so, #n); if (!p_##n) { fprintf(stderr, "missing %s\n", #n); return 2; }
    FNS(RESOLVE)
    double t_dlopen = ms_since(&t0);

    CHECK(p_fakegpu_abi_version() == FAKEGPU_ABI_VERSION, "abi version %u", p_fakegpu_abi_version());
    double t_first = ms_since(&t0);

    ram = calloc(1, RAM_SIZE);
    uint64_t rstart[1] = { 0 }, rsize[1] = { RAM_SIZE };
    fakegpu_host host = {
        .opaque = (void *)0x1234, .dma_read = h_dma_read, .dma_write = h_dma_write,
        .irq_raise = h_irq, .clock_now_ns = h_now, .timer_arm = h_arm,
        .ram_region_count = 1, .ram_region_start = rstart, .ram_region_size = rsize };

    /* bad argv -> NULL, no crash */
    const char *bad[] = { "--width", "notanumber" };
    CHECK(p_fakegpu_create(&host, 2, bad) == NULL, "create with bad argv returns NULL");
    CHECK(p_fakegpu_create(NULL, 0, NULL) == NULL, "create with NULL host returns NULL");

    const char *args[] = {
        "--socket", "/ignored.sock", "--timeout", "40", "--exit-on-pass",
        "--width", "320", "--height", "200", "--size", "0x1000000", "--bar2-size", "0x10000000",
        "--vendor", "0x8086", "--device", "0x4680",
        "--i915-ack-forcewake", "--i915-virtual-edp", "--i915-scanout-sniff", "--pci-msi-cap",
        "--irq-msi-count", "1", TRACE_ACCESS "--trace-limit", "64",
        "--trace-jsonl", jsonl, "--dma-snapshot-dir", snap, "--proof", proof };
    int nargs = sizeof args / sizeof args[0];
    struct timespec tc; clock_gettime(CLOCK_MONOTONIC, &tc);
    m = p_fakegpu_create(&host, nargs, args);
    double t_create = ms_since(&tc);
    double t_total = ms_since(&t0);
    long rss1 = rss_kb(); int thr1 = threads();
    CHECK(m != NULL, "create");
    if (!m) return 1;

    /* ---- identity, BARs, config ---- */
    CHECK(p_fakegpu_vendor_id(m) == 0x8086, "vendor %#x", p_fakegpu_vendor_id(m));
    CHECK(p_fakegpu_device_id(m) == 0x4680, "device %#x", p_fakegpu_device_id(m));
    CHECK(p_fakegpu_class_code(m) == 0x030000, "class %#x", p_fakegpu_class_code(m));
    int nb = p_fakegpu_bar_count(m);
    CHECK(nb == 2, "bar count %d", nb);
    fakegpu_bar b0 = {0}, b1 = {0};
    p_fakegpu_bar_info(m, 0, &b0);
    p_fakegpu_bar_info(m, 1, &b1);
    /* ADL-S: BAR0 GTTMMADR 64-bit non-prefetchable, BAR2 GMADR 64-bit prefetchable */
    CHECK(b0.index == 0 && b0.size == 0x1000000 && b0.is64 && !b0.prefetch, "bar0 %u size %#lx is64 %u pf %u", b0.index, (unsigned long)b0.size, b0.is64, b0.prefetch);
    CHECK(b1.index == 2 && b1.size == 0x10000000 && b1.is64 && b1.prefetch, "bar[1] index %u size %#lx is64 %u pf %u", b1.index, (unsigned long)b1.size, b1.is64, b1.prefetch);
    uint32_t v = 0;
    CHECK(p_fakegpu_config_read(m, 0x50, 2, &v) == 1 && v == 0xc0, "cfg 0x50 = %#x", v);
    CHECK(p_fakegpu_config_read(m, 0x50, 4, &v) == 1 && v == 0xc0, "cfg 0x50/4 = %#x", v);
    CHECK(p_fakegpu_config_read(m, 0x00, 4, &v) == 0, "cfg 0x00 left to the device (header)");
    CHECK(p_fakegpu_config_read(m, 0x80, 4, &v) == 0, "cfg 0x80 left to the device (MSI cap)");
    p_fakegpu_config_write(m, 0x10, 4, 0xfe000000u);  /* BAR0 address -> REG_FB_BASE */
    p_fakegpu_config_write(m, 0x60, 4, 0x11223344u);
    CHECK(p_fakegpu_config_read(m, 0x60, 4, &v) == 1 && v == 0x11223344u, "cfg 0x60 roundtrip %#x", v);
    CHECK(p_fakegpu_config_read(m, 0x61, 1, &v) == 1 && v == 0x33u, "cfg 0x61 byte %#x", v);

    /* ---- BAR0 ---- */
    CHECK(r32(0x00) == 0x46534750u, "REG_MAGIC %#x", r32(0x00));
    uint64_t fbbase = 0; p_fakegpu_bar_read(m, 0, 0x10, &fbbase, 8);
    CHECK(fbbase == 0xfe001000ull, "REG_FB_BASE follows cfg BAR0: %#lx", (unsigned long)fbbase);
    p_fakegpu_config_write(m, 0x14, 4, 0x40u);        /* BAR1 = upper half of 64-bit BAR0 */
    p_fakegpu_bar_read(m, 0, 0x10, &fbbase, 8);
    CHECK(fbbase == 0x40fe001000ull, "REG_FB_BASE takes the BAR0 upper dword: %#lx", (unsigned long)fbbase);
    p_fakegpu_config_write(m, 0x14, 4, 0u);
    w32(0x40, 0x12345678u);
    CHECK(r32(0x40) == 0x12345678u, "REG_FLUSH_X roundtrip");
    uint8_t bb[3] = { 1, 2, 3 }, rb[3] = { 0 };
    p_fakegpu_bar_write(m, 0, 0x2000, bb, 3);
    p_fakegpu_bar_read(m, 0, 0x2000, rb, 3);
    CHECK(!memcmp(bb, rb, 3), "fb odd-length roundtrip");
    p_fakegpu_bar_read(m, 0, 0x1000000 - 2, rb, 3);  /* crosses the end: zeros, no crash */
    CHECK(rb[0] == 0 && rb[1] == 0 && rb[2] == 0, "out of range read is zero");
    p_fakegpu_bar_read(m, 5, 0, rb, 3);             /* no such BAR */
    CHECK(rb[0] == 0, "missing BAR reads zero");
    CHECK(p_fakegpu_vendor_id(NULL) == 0, "NULL handle is harmless");

    /* ---- start: DMA regions, timer ---- */
    p_fakegpu_start(m);
    CHECK(armed < 0, "no timer before a pipe is enabled (armed=%ld)", (long)armed);

    /* XGA timings on transcoder A, then TRANSCONF(A) enable (as in Core/Tests) */
    w32(0x60000, (1343u << 16) | 1023u);  /* TRANS_HTOTAL(A) */
    w32(0x6000c, (805u << 16) | 767u);    /* TRANS_VTOTAL(A) */
    w32(0x60010, (805u << 16) | 767u);    /* TRANS_VBLANK(A) */
    w32(0x70008, 1u << 31);               /* TRANSCONF(A) enable */
    CHECK(r32(0x70008) == 0xC0000000u, "transconf state %#x", r32(0x70008));
    /* the model only arms the clock for vblanks someone can observe */
    CHECK(armed < 0, "no timer while vblank is unobservable (armed=%ld)", (long)armed);
    double frame = 1e9 / 60.0, line = frame / 806.0;
    int64_t vbl = (int64_t)(line * 768.0 + 0.999999);

    /* interrupts: GFX_MSTR + DISPLAY_INT_CTL + DE_PIPE_IER/IMR(A) */
    w32(0x190010, 1u << 31);
    w32(0x44200, 1u << 31);
    w32(0x4440c, 1u);
    w32(0x44404, 0xFFFFFFFEu);
    CHECK(nirq == 0, "no irq before vblank");
    CHECK(armed >= 0, "timer armed once the vblank irq is unmasked");
    CHECK(armed > 0 && armed <= vbl + 1, "first deadline %ld <= vblank %ld", (long)armed, (long)vbl);

    /* run the timer up to the first vblank */
    int guard = 0;
    while (nirq == 0 && guard++ < 100) fire();
    CHECK(nirq == 1, "vblank irq after on_timer (irqs=%d after %d fires)", nirq, guard);
    CHECK(now_ns >= vbl - 1 && now_ns <= vbl + 1, "vblank at %ld (want %ld)", (long)now_ns, (long)vbl);
    CHECK(r32(0x44408) == 1u, "DE_PIPE_IIR(A) %#x", r32(0x44408));
    CHECK(r32(0x70040) == 1u, "PIPEFRAME(A) %u", r32(0x70040));
    CHECK(armed > now_ns, "timer re-armed for the next frame (%ld > %ld)", (long)armed, (long)now_ns);

    /* a driver acking each interrupt: one irq per frame for 10 frames */
    for (int k = 0; k < 10; k++) {
        w32(0x190010, 0); w32(0x44408, r32(0x44408)); w32(0x190010, 1u << 31);
        int before = nirq; guard = 0;
        while (nirq == before && guard++ < 100) fire();
    }
    CHECK(nirq == 11, "11 vblank irqs (%d)", nirq);
    CHECK(r32(0x70040) == 11u, "PIPEFRAME(A) 11 (%u)", r32(0x70040));
    CHECK(irqs[0] == 0, "irq vector 0");
    int64_t t11 = now_ns;
    CHECK(t11 > (int64_t)(10.5 * frame) && t11 < (int64_t)(11.5 * frame), "11 frames took %ld ns", (long)t11);
    /* spurious early timer: nothing runs, timer re-armed at the same time */
    int64_t due = armed; int ib = nirq;
    p_fakegpu_on_timer(m);
    CHECK(nirq == ib && armed == due, "early on_timer is harmless");

    /* ---- pixels + flush -> PASS ---- */
    uint32_t px[64];
    for (int k = 0; k < 64; k++) px[k] = 0x00ff8000u + k;
    p_fakegpu_bar_write(m, 0, 0x1000, px, sizeof px);
    w32(0x40, 0); w32(0x44, 0); w32(0x48, 320); w32(0x4c, 200); w32(0x50, 1);
    CHECK(p_fakegpu_passed(m) == 1, "passed after pixels");

    /* ---- reset keeps working ---- */
    /* (not called here: it would clear BAR0; covered by the replay) */

    /* ---- stop: capture stderr ---- */
    fflush(stderr);
    int saved = dup(2);
    int fd = open(errlog, O_CREAT | O_TRUNC | O_WRONLY, 0644);
    dup2(fd, 2); close(fd);
    p_fakegpu_stop(m);
    fflush(stderr); dup2(saved, 2); close(saved);
    char *log = slurp(errlog, NULL);
    CHECK(log && strstr(log, "[vfio-fakegpu] PASS saw_flush=True saw_pixels=True checksum=0x"), "PASS line at stop:\n%s", log ? log : "(none)");
    CHECK(log && strstr(log, "[vfio-fakegpu] frontend done passed=true irq raised=11"), "frontend done line");
    if (log) fputs(log, stdout);
    CHECK(armed < 0, "timer cancelled at stop (armed=%ld)", (long)armed);
    int ib2 = nirq; p_fakegpu_on_timer(m); w32(0x40, 1);
    CHECK(nirq == ib2, "nothing after stop");

    /* outputs */
    char *pr = slurp(proof, NULL);
    CHECK(pr && strstr(pr, "saw_pixels=1") && strstr(pr, "bar0=0xfe000000"), "proof file: %s", pr ? pr : "(none)");
    char sj[1100]; snprintf(sj, sizeof sj, "%s/snapshot.json", snap);
    struct stat st;
    CHECK(stat(sj, &st) == 0 && st.st_size > 10, "snapshot.json written in stop");
    long jl = 0; char *j = slurp(jsonl, &jl);
    CHECK(j != NULL, "jsonl exists");
    if (j) {
        CHECK(strstr(j, "\"ev\":\"dma_map\",\"iova\":0,\"size\":67108864") != NULL, "jsonl dma_map");
        CHECK(strstr(j, "\"ev\":\"cfg_read\",\"region\":7,\"off\":80,\"len\":2,\"val\":\"c000\"") != NULL, "jsonl cfg_read 0x50");
        CHECK(strstr(j, "\"ev\":\"write\",\"region\":0,\"off\":458760,\"len\":4,\"val\":\"00000080\"") != NULL, "jsonl transconf write");
        CHECK(strstr(j, "\"ev\":\"vblank\",\"pipe\":0") != NULL, "jsonl vblank (model event sink)");
        CHECK(strstr(j, "\"ev\":\"irq\",\"index\":1,\"vector\":0") != NULL, "jsonl irq");
        /* seq strictly increasing, finish last */
        long seq = -1, lines = 0; int ok = 1; char *p = j, *last = j;
        while (*p) {
            char *nl = strchr(p, '\n'); if (!nl) break;
            long s = atol(p + 7);  /* {"seq":N */
            if (strncmp(p, "{\"seq\":", 7) || s != seq + 1) ok = 0;
            seq = s; lines++; last = p; p = nl + 1;
        }
        CHECK(ok && lines > 50, "jsonl seq 0..%ld contiguous (%ld lines)", seq, lines);
        CHECK(strstr(last, "\"ev\":\"finish\",\"passed\":true") != NULL, "finish is the last jsonl line: %.120s", last);
    }

    p_fakegpu_destroy(m);
    p_fakegpu_destroy(NULL);

    /* --bar32: the old 32-bit, non-prefetchable BARs */
    {
        const char *a32[] = { "--size", "0x1000000", "--bar2-size", "0x10000000",
                              "--vendor", "0x8086", "--device", "0x4680", "--bar32" };
        void *m32 = p_fakegpu_create(&host, sizeof a32 / sizeof a32[0], a32);
        fakegpu_bar c0 = {0}, c1 = {0};
        if (m32) { p_fakegpu_bar_info(m32, 0, &c0); p_fakegpu_bar_info(m32, 1, &c1); }
        CHECK(m32 && !c0.is64 && !c0.prefetch && c1.index == 2 && !c1.is64 && !c1.prefetch,
              "--bar32: bar0 is64 %u, bar2 is64 %u pf %u", c0.is64, c1.is64, c1.prefetch);
        p_fakegpu_destroy(m32);
    }

    struct rusage ru; getrusage(RUSAGE_SELF, &ru);
    printf("\nstartup: dlopen %.1f ms, first call (runtime init) %.1f ms, create %.1f ms, total %.1f ms\n",
           t_dlopen, t_first - t_dlopen, t_create, t_total);
    printf("rss: before dlopen %ld KiB, after create %ld KiB (+%ld KiB; 64 MiB guest RAM is calloc'd, untouched), peak %ld KiB\n",
           rss0, rss1, rss1 - rss0, ru.ru_maxrss);
    printf("threads: before dlopen %d, after create %d\n", thr0, thr1);
    printf("host: dma reads=%d writes=%d failed=%d, timer arms=%d, irqs=%d\n", dma_reads, dma_writes, dma_fail, arm_calls, nirq);
    printf("%d checks passed, %d failed\n", passes, fails);
    return fails ? 1 : 0;
}
