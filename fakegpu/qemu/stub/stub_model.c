/*
 * Stub fake-GPU model implementing fakegpu_model.h, for testing the
 * fsc-intel-gpu QEMU device before the NativeAOT model exists.
 *
 *   vendor 0x8086 device 0x4680 class 0x030000
 *   BAR0 (32-bit, default 16 MiB) and BAR2 (64-bit prefetchable, default
 *   256 MiB): RAM-backed, except a control block at BAR0 0x0-0xff:
 *     0x00 u32 RO  magic 0x51435346 ("FSCQ")
 *     0x08 u64 RW  DMA address
 *     0x10 u32 RW  DMA length (<= 4096)
 *     0x14 u32 WO  DMA command: 1 = read guest RAM -> stub buffer (logged),
 *                               2 = write "FSC-STUB-DMA-WRITE" pattern to guest
 *     0x18 u32 RO  last DMA rc (0 ok)
 *     0x20 u64 RO  FNV-1a hash of the last DMA read
 *     0x30 u64 RW  timer period ns (0 = timer off; default from --period-ns)
 *     0x38 u32 RO  timer ticks
 *     0x3c u32 RO  IRQs raised
 *     0x40 u32 RW  bit0: raise IRQ vector 0 on every timer tick
 *     0x48 u64 RO  virtual clock (ns) at the last tick
 *     0x50 u64 RO  clock_now_ns() at the time of the read
 *   Config space: 0x40-0x7f claimed by the stub; 0x40 reads 0xf5c0f5c0,
 *   0x44 reads the number of config writes seen, other offsets read back
 *   the last value written there.
 *
 * Args: --bar0-size N --bar2-size N --period-ns N --verbose
 *       --stolen-mb N [--stolen-base B (0x20000000)]: fakegpu_stolen_range
 */
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <inttypes.h>
#include "fakegpu_model.h"

#define EXPORT __attribute__((visibility("default")))
#define CTRL_SIZE 0x100

typedef struct stub {
    const fakegpu_host *host;
    uint64_t bar0_size, bar2_size;
    uint8_t *bar0, *bar2;
    uint8_t cfg[256];
    uint32_t cfg_writes;
    uint64_t dma_addr;
    uint32_t dma_len, dma_rc;
    uint64_t dma_hash;
    uint64_t last_dma_read_addr;
    uint32_t dma_reads, dma_writes;
    uint64_t period_ns;
    int64_t next_due;
    uint32_t ticks, irqs, irq_enable;
    int64_t last_tick_ns, first_tick_ns;
    int started, verbose;
    uint32_t bar_reads, bar_writes;
    uint64_t stolen_base, stolen_size;
} stub;

static void logf_(const char *fmt, ...) __attribute__((format(printf, 1, 2)));
static void logf_(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    fputs("[stub-model] ", stderr);
    vfprintf(stderr, fmt, ap);
    fputc('\n', stderr);
    va_end(ap);
}

static uint64_t rd(const uint8_t *p, uint32_t len)
{
    uint64_t v = 0;
    memcpy(&v, p, len);
    return v;
}

static void arm(stub *s)
{
    if (s->started && s->period_ns) {
        int64_t now = s->host->clock_now_ns(s->host->opaque);
        if (s->next_due <= now) {
            s->next_due = now + (int64_t)s->period_ns;
        }
        s->host->timer_arm(s->host->opaque, s->next_due);
    } else {
        s->host->timer_arm(s->host->opaque, -1);
    }
}

static void atexit_probe(void)
{
    logf_("atexit handler registered by the model library at create ran");
}

EXPORT uint32_t fakegpu_abi_version(void) { return FAKEGPU_ABI_VERSION; }

EXPORT void *fakegpu_create(const fakegpu_host *host, int argc, const char **argv)
{
    stub *s = calloc(1, sizeof(*s));
    s->host = host;
    s->bar0_size = 16u << 20;
    s->bar2_size = 256u << 20;
    s->period_ns = 10 * 1000 * 1000; /* 10 ms */
    s->stolen_base = 0x20000000;
    for (int i = 0; i < argc; i++) {
        const char *next = i + 1 < argc ? argv[i + 1] : NULL;
        if (!strcmp(argv[i], "--bar0-size") && next) {
            s->bar0_size = strtoull(next, NULL, 0); i++;
        } else if (!strcmp(argv[i], "--bar2-size") && next) {
            s->bar2_size = strtoull(next, NULL, 0); i++;
        } else if (!strcmp(argv[i], "--period-ns") && next) {
            s->period_ns = strtoull(next, NULL, 0); i++;
        } else if (!strcmp(argv[i], "--stolen-mb") && next) {
            s->stolen_size = strtoull(next, NULL, 0) << 20; i++;
        } else if (!strcmp(argv[i], "--stolen-base") && next) {
            s->stolen_base = strtoull(next, NULL, 0); i++;
        } else if (!strcmp(argv[i], "--verbose")) {
            s->verbose = 1;
        } else {
            fprintf(stderr, "[stub-model] unknown argument '%s'\n", argv[i]);
            free(s);
            return NULL;
        }
    }
    s->bar0 = calloc(1, s->bar0_size);
    s->bar2 = calloc(1, s->bar2_size); /* lazily backed by the kernel */
    if (!s->bar0 || !s->bar2) {
        fprintf(stderr, "[stub-model] out of memory\n");
        return NULL;
    }
    logf_("create argc=%d bar0=0x%" PRIx64 " bar2=0x%" PRIx64 " period=%" PRIu64 "ns",
          argc, s->bar0_size, s->bar2_size, s->period_ns);
    for (int i = 0; i < argc; i++) logf_("  argv[%d]=%s", i, argv[i]);
    for (int i = 0; i < host->ram_region_count; i++)
        logf_("  ram[%d] start=0x%" PRIx64 " size=0x%" PRIx64, i,
              host->ram_region_start[i], host->ram_region_size[i]);
    atexit(atexit_probe);
    return s;
}

EXPORT void fakegpu_destroy(void *m)
{
    stub *s = m;
    free(s->bar0); free(s->bar2); free(s);
}

EXPORT uint16_t fakegpu_vendor_id(void *m) { (void)m; return 0x8086; }
EXPORT uint16_t fakegpu_device_id(void *m) { (void)m; return 0x4680; }
EXPORT uint32_t fakegpu_class_code(void *m) { (void)m; return 0x030000; }
EXPORT int fakegpu_bar_count(void *m) { (void)m; return 2; }

EXPORT void fakegpu_bar_info(void *m, int i, fakegpu_bar *out)
{
    stub *s = m;
    memset(out, 0, sizeof(*out));
    if (i == 0) { out->index = 0; out->size = s->bar0_size; }
    else { out->index = 2; out->is64 = 1; out->prefetch = 1; out->size = s->bar2_size; }
}

EXPORT int fakegpu_config_read(void *m, uint32_t off, uint32_t len, uint32_t *val)
{
    stub *s = m;
    if (off < 0x40 || off >= 0x80) return 0;
    if (off == 0x40) { *val = 0xf5c0f5c0u; return 1; }
    if (off == 0x44) { *val = s->cfg_writes; return 1; }
    uint32_t v = 0;
    memcpy(&v, s->cfg + off, len);
    *val = v;
    return 1;
}

EXPORT void fakegpu_config_write(void *m, uint32_t off, uint32_t len, uint32_t val)
{
    stub *s = m;
    s->cfg_writes++;
    if (off + len <= sizeof(s->cfg)) memcpy(s->cfg + off, &val, len);
    if (s->verbose || (off >= 0x40 && off < 0x80) || (off >= 0x80 && off < 0x98))
        logf_("config write off=0x%x len=%u val=0x%x", off, len, val);
}

static void do_dma(stub *s, uint32_t cmd)
{
    uint8_t buf[4096];
    uint32_t len = s->dma_len > sizeof(buf) ? sizeof(buf) : s->dma_len;
    if (cmd == 1) {
        s->dma_rc = s->host->dma_read(s->host->opaque, s->dma_addr, buf, len);
        uint64_t h = 0xcbf29ce484222325ull;
        for (uint32_t i = 0; i < len; i++) { h ^= buf[i]; h *= 0x100000001b3ull; }
        s->dma_hash = h;
        s->dma_reads++;
        s->last_dma_read_addr = s->dma_addr;
        char text[65] = { 0 };
        for (uint32_t i = 0; i < len && i < 64; i++)
            text[i] = (buf[i] >= 0x20 && buf[i] < 0x7f) ? (char)buf[i] : '.';
        logf_("dma_read addr=0x%" PRIx64 " len=%u rc=%u fnv=0x%016" PRIx64 " text=\"%s\"",
              s->dma_addr, len, s->dma_rc, h, text);
    } else if (cmd == 2) {
        static const char pat[] = "FSC-STUB-DMA-WRITE";
        memset(buf, 0, len);
        memcpy(buf, pat, len < sizeof(pat) ? len : sizeof(pat));
        s->dma_rc = s->host->dma_write(s->host->opaque, s->dma_addr, buf, len);
        s->dma_writes++;
        logf_("dma_write addr=0x%" PRIx64 " len=%u rc=%u", s->dma_addr, len, s->dma_rc);
    }
}

/* control block as little-endian qwords (0x10/0x14, 0x38/0x3c share one) */
static uint64_t ctrl_read(stub *s, uint64_t off)
{
    switch (off) {
    case 0x00: return 0x51435346u;
    case 0x08: return s->dma_addr;
    case 0x10: return s->dma_len;
    case 0x18: return s->dma_rc;
    case 0x20: return s->dma_hash;
    case 0x30: return s->period_ns;
    case 0x38: return s->ticks | ((uint64_t)s->irqs << 32);
    case 0x40: return s->irq_enable;
    case 0x48: return (uint64_t)s->last_tick_ns;
    case 0x50: return (uint64_t)s->host->clock_now_ns(s->host->opaque);
    default: return 0;
    }
}

EXPORT void fakegpu_bar_read(void *m, int bar, uint64_t off, void *buf, uint32_t len)
{
    stub *s = m;
    s->bar_reads++;
    if (bar == 0 && off < CTRL_SIZE) {
        uint64_t base = off & ~7ull;
        uint64_t v = ctrl_read(s, base);
        if ((off & 7) + len > 8) { memset(buf, 0, len); return; }
        v >>= 8 * (off & 7);
        memcpy(buf, &v, len);
        return;
    }
    uint8_t *mem = bar == 0 ? s->bar0 : s->bar2;
    uint64_t size = bar == 0 ? s->bar0_size : s->bar2_size;
    if (off + len <= size) memcpy(buf, mem + off, len);
    else memset(buf, 0xff, len);
    if (s->verbose) logf_("bar%d read off=0x%" PRIx64 " len=%u", bar, off, len);
}

EXPORT void fakegpu_bar_write(void *m, int bar, uint64_t off, const void *buf, uint32_t len)
{
    stub *s = m;
    s->bar_writes++;
    if (bar == 0 && off < CTRL_SIZE) {
        uint64_t v = rd(buf, len);
        logf_("ctrl write off=0x%" PRIx64 " len=%u val=0x%" PRIx64, off, len, v);
        switch (off) {
        case 0x08: s->dma_addr = (len == 8) ? v : ((s->dma_addr & ~0xffffffffull) | (uint32_t)v); break;
        case 0x0c: s->dma_addr = (s->dma_addr & 0xffffffffull) | (v << 32); break;
        case 0x10: s->dma_len = (uint32_t)v; break;
        case 0x14: do_dma(s, (uint32_t)v); break;
        case 0x30: s->period_ns = v; s->next_due = 0; arm(s); break;
        case 0x40: s->irq_enable = (uint32_t)v; break;
        default: break;
        }
        return;
    }
    uint8_t *mem = bar == 0 ? s->bar0 : s->bar2;
    uint64_t size = bar == 0 ? s->bar0_size : s->bar2_size;
    if (off + len <= size) memcpy(mem + off, buf, len);
    if (s->verbose) logf_("bar%d write off=0x%" PRIx64 " len=%u", bar, off, len);
}

EXPORT void fakegpu_reset(void *m)
{
    stub *s = m;
    logf_("reset (ticks so far %u, clock %" PRId64 " ns)", s->ticks,
          s->host->clock_now_ns(s->host->opaque));
    s->irq_enable = 0;
    memset(s->cfg + 0x40, 0, 0x40);
}

EXPORT void fakegpu_start(void *m)
{
    stub *s = m;
    s->started = 1;
    logf_("start clock=%" PRId64 " ns", s->host->clock_now_ns(s->host->opaque));
    arm(s);
}

EXPORT void fakegpu_on_timer(void *m)
{
    stub *s = m;
    int64_t now = s->host->clock_now_ns(s->host->opaque);
    s->ticks++;
    if (!s->first_tick_ns) s->first_tick_ns = now;
    s->last_tick_ns = now;
    if (s->irq_enable & 1) {
        s->irqs++;
        s->host->irq_raise(s->host->opaque, 0);
    }
    if (s->ticks <= 3 || s->ticks % 100 == 0)
        logf_("tick %u now=%" PRId64 " ns due=%" PRId64 " late=%" PRId64 " ns irqs=%u",
              s->ticks, now, s->next_due, now - s->next_due, s->irqs);
    s->next_due += (int64_t)s->period_ns;
    arm(s);
}

EXPORT void fakegpu_stop(void *m)
{
    stub *s = m;
    s->started = 0;
    int64_t now = s->host->clock_now_ns(s->host->opaque);
    logf_("stop: clock=%" PRId64 " ns ticks=%u irqs=%u dma_reads=%u dma_writes=%u "
          "bar_reads=%u bar_writes=%u cfg_writes=%u",
          now, s->ticks, s->irqs, s->dma_reads, s->dma_writes, s->bar_reads,
          s->bar_writes, s->cfg_writes);
    if (s->ticks > 1)
        logf_("stop: tick span %.3f s virtual for %u ticks (period %" PRIu64 " ns)",
              (s->last_tick_ns - s->first_tick_ns) / 1e9, s->ticks, s->period_ns);
    /* final sample: guest RAM must still be readable here */
    if (s->dma_reads) {
        uint8_t buf[32];
        int rc = s->host->dma_read(s->host->opaque, s->last_dma_read_addr, buf, sizeof(buf));
        char text[33] = { 0 };
        for (int i = 0; i < 32; i++)
            text[i] = (buf[i] >= 0x20 && buf[i] < 0x7f) ? (char)buf[i] : '.';
        logf_("stop: final dma_read addr=0x%" PRIx64 " rc=%d text=\"%s\"",
              s->last_dma_read_addr, rc, text);
    }
    /* final sample over every RAM region (first 4 KiB of each) */
    for (int i = 0; i < s->host->ram_region_count; i++) {
        uint8_t buf[4096];
        int rc = s->host->dma_read(s->host->opaque, s->host->ram_region_start[i], buf, sizeof(buf));
        logf_("stop: ram[%d] 0x%" PRIx64 " readable rc=%d", i, s->host->ram_region_start[i], rc);
    }
    logf_("%s stub ticks=%u irqs=%u dma_reads=%u", fakegpu_passed(m) ? "PASS" : "FAIL",
          s->ticks, s->irqs, s->dma_reads);
}

EXPORT int fakegpu_stolen_range(void *m, uint64_t *base, uint64_t *size)
{
    stub *s = m;
    if (!s->stolen_size) return 0;
    *base = s->stolen_base;
    *size = s->stolen_size;
    return 1;
}

EXPORT int fakegpu_passed(void *m)
{
    stub *s = m;
    return s->ticks > 0 && s->dma_reads > 0;
}
