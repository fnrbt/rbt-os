/*
 * stub_platform_model.c -- test model for `-device fsc-platform-model`
 * (fsc_pci_model.h draft 6): no PCI function, an EC-like pair of fixed I/O
 * ports and a GPE input line.
 *
 *   port 0x62 (aux I/O window 0, data):     read = latched value
 *                                            write = stored (read back)
 *   port 0x66 (aux I/O window 1, cmd/sts):  read = status: bit0 GPE level,
 *                                            bit1 GSI level
 *     write 0x01  assert GPE line 0; deassert after 1 method run
 *     write 0x03  assert GPE line 0; deassert after 2 method runs (the first
 *                 run leaves it asserted: the guest's STS clear must
 *                 re-latch it -- level semantics)
 *     write 0x02  deassert GPE
 *     write 0x04 / 0x05  assert / deassert aux GSI line 0
 *     write 0x20  "the _Lxx method ran" (from the guest's SSDT)
 *     write 0x10+k  latch counter k into the data port: 0 magic 0xEC,
 *                 1 asserts, 2 deasserts, 3 method runs, 4 aux MMIO hits
 *   --aux-mmio: one aux MMIO window at 0xfed50000 (magic 0x45433030 at 0)
 *   fakegpu_control: "status", "gpe 0|1", "fail" (1), else -1
 * Exports only the base life-cycle entry points (no PCI identity/BARs).
 */
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "fsc_pci_model.h"

#define EXPORT __attribute__((visibility("default")))

typedef struct stub {
    const fakegpu_host *host;
    const fsc_host_ext *ext;
    int aux_mmio;
    uint8_t data;
    int gpe, gsi, hold;
    unsigned asserts, deasserts, runs, mmio_hits, bad;
} stub;

static void slog(stub *s, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void slog(stub *s, const char *fmt, ...)
{
    char buf[512], line[600];
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    snprintf(line, sizeof(line), "[stub-plat] %s", buf);
    if (s && s->ext && s->ext->size >= 56 && s->ext->log) {
        s->ext->log(s->ext->opaque, 0, line);
    } else {
        fprintf(stderr, "%s\n", line);
    }
}

static void set_gpe(stub *s, int level)
{
    if (!s->ext || s->ext->size < 72) {
        s->bad++;
        return;
    }
    if (level && !s->gpe) {
        s->asserts++;
    } else if (!level && s->gpe) {
        s->deasserts++;
    }
    s->gpe = level;
    s->ext->gpe_set_level(s->ext->opaque, 0, level);
}

EXPORT uint32_t fakegpu_abi_version(void) { return FAKEGPU_ABI_VERSION; }

EXPORT void *fakegpu_create(const fakegpu_host *host, int argc, const char **argv)
{
    stub *s = calloc(1, sizeof(*s));

    if (!s) {
        return NULL;
    }
    s->host = host;
    for (int i = 0; i < argc; i++) {
        if (!strcmp(argv[i], "--aux-mmio")) {
            s->aux_mmio = 1;
        } else {
            fprintf(stderr, "[stub-plat] unknown arg %s\n", argv[i]);
            free(s);
            return NULL;
        }
    }
    return s;
}

EXPORT void fakegpu_attach_host_ext(void *m, const fsc_host_ext *ext)
{
    stub *s = m;

    s->ext = ext;
    slog(s, "host ext size %u, instance %s, irq_mode %d", ext->size,
         ext->instance_id, ext->irq_mode(ext->opaque));
    if (ext->irq_mode(ext->opaque) != FSC_IRQ_NONE) {
        s->bad++;
    }
}

EXPORT void fakegpu_destroy(void *m) { free(m); }

EXPORT int fakegpu_aux_io_count(void *m) { (void)m; return 2; }

EXPORT void fakegpu_aux_io_info(void *m, int i, uint16_t *port, uint16_t *size)
{
    (void)m;
    *port = i == 0 ? 0x62 : 0x66;
    *size = 1;
}

EXPORT void fakegpu_aux_io_read(void *m, int i, uint16_t off, void *buf, uint32_t len)
{
    stub *s = m;
    uint32_t v = i == 0 ? s->data : (uint32_t)(s->gpe | s->gsi << 1);

    (void)off;
    memcpy(buf, &v, len > 4 ? 4 : len);
}

EXPORT void fakegpu_aux_io_write(void *m, int i, uint16_t off, const void *buf, uint32_t len)
{
    stub *s = m;
    uint8_t v = *(const uint8_t *)buf;
    uint32_t ctr[] = { 0xEC, s->asserts, s->deasserts, s->runs, s->mmio_hits };

    (void)off; (void)len;
    if (i == 0) {
        s->data = v;
        return;
    }
    switch (v) {
    case 0x01: s->hold = 1; set_gpe(s, 1); break;
    case 0x03: s->hold = 2; set_gpe(s, 1); break;
    case 0x02: s->hold = 0; set_gpe(s, 0); break;
    case 0x04: case 0x05:
        s->gsi = v == 0x04;
        s->ext->aux_irq_set_level(s->ext->opaque, 0, s->gsi);
        break;
    case 0x20:
        s->runs++;
        if (s->hold > 0 && --s->hold == 0) {
            set_gpe(s, 0);
        }
        break;
    default:
        if (v >= 0x10 && v < 0x10 + sizeof(ctr) / sizeof(ctr[0])) {
            s->data = (uint8_t)ctr[v - 0x10];
        } else {
            slog(s, "unknown EC command 0x%02x", v);
        }
    }
}

EXPORT int fakegpu_aux_mmio_count(void *m) { return ((stub *)m)->aux_mmio; }

EXPORT void fakegpu_aux_mmio_info(void *m, int i, uint64_t *gpa, uint64_t *size)
{
    (void)m; (void)i;
    *gpa = 0xfed50000;
    *size = 0x1000;
}

EXPORT void fakegpu_aux_mmio_read(void *m, int i, uint64_t off, void *buf, uint32_t len)
{
    stub *s = m;
    uint32_t v = off == 0 ? 0x45433030 : 0;

    (void)i;
    s->mmio_hits++;
    memcpy(buf, &v, len > 4 ? 4 : len);
}

EXPORT void fakegpu_aux_mmio_write(void *m, int i, uint64_t off, const void *buf, uint32_t len)
{
    (void)i; (void)off; (void)buf; (void)len;
    ((stub *)m)->mmio_hits++;
}

EXPORT int fakegpu_control(void *m, const char *cmd)
{
    stub *s = m;

    if (!strcmp(cmd, "status")) {
        slog(s, "status: gpe=%d asserts=%u deasserts=%u runs=%u mmio=%u",
             s->gpe, s->asserts, s->deasserts, s->runs, s->mmio_hits);
        return 0;
    }
    if (!strcmp(cmd, "gpe 1") || !strcmp(cmd, "gpe 0")) {
        s->hold = 0;
        set_gpe(s, cmd[4] == '1');
        return 0;
    }
    if (!strcmp(cmd, "fail")) {
        return 1;
    }
    slog(s, "unknown ctl command \"%s\"", cmd);
    return -1;
}

EXPORT void fakegpu_reset(void *m)
{
    stub *s = m;

    s->gpe = s->gsi = s->hold = 0;   /* the host deasserts the lines */
}

EXPORT void fakegpu_start(void *m) { slog(m, "start"); }

EXPORT void fakegpu_stop(void *m)
{
    stub *s = m;

    slog(s, "stop: asserts=%u deasserts=%u method runs=%u mmio=%u bad=%u; %s",
         s->asserts, s->deasserts, s->runs, s->mmio_hits, s->bad,
         s->bad ? "FAIL" : "PASS");
}

EXPORT void fakegpu_on_timer(void *m) { (void)m; }
EXPORT int fakegpu_passed(void *m) { return ((stub *)m)->bad == 0; }
