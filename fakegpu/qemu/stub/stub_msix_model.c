/*
 * stub_msix_model.c -- minimal generic model for the fsc-pci-model QEMU
 * device, exercising the fsc_pci_model.h extensions: host-built MSI-X and
 * MSI capabilities, level-triggered INTx, and model-served PCI capabilities
 * (Power Management, PCI Express, and a PCIe extended capability).
 *
 * Config-space layout (I226-like):
 *   0x34 -> 0x70 MSI-X (host, 8 vectors, table BAR3+0, PBA BAR3+0x2000)
 *        -> 0x50 MSI   (host, 1 vector, 64-bit, per-vector mask)
 *        -> 0x40 PM    (model)  -> 0xa0 PCI Express v2 endpoint (model) -> 0
 *   0x100 Device Serial Number extended capability (model; reachable when
 *         the function is PCIe, i.e. on q35)
 *
 * BAR0 (64 KiB, 64-bit memory) registers:
 *   0x00 R   magic 0x5853494d ("MSIX")
 *   0x04 W   raise vector N (fakegpu_host.irq_raise); INTx: a pulse, and
 *            STATUS bit 1 is set
 *   0x08 W   INTx level (fsc_host_ext.irq_set_level); STATUS bit 0 follows
 *   0x0c R   current irq mode (FSC_IRQ_INTX/MSI/MSIX)
 *   0x10 W   select vector; 0x14 R msix_vector_masked(selected)
 *   0x18 R   number of irq_raise calls
 *   0x1c R   STATUS (bit 0 level asserted, bit 1 pulse seen: cleared on read)
 *   NIC (fakegpu_net_*; active when QEMU gives the device a netdev):
 *   0x20 W   TX: send the frame at 0x1000 with this length; 0x24 R result
 *   0x28 R   MAC bytes 0-3, 0x2c R MAC bytes 4-5
 *   0x30/0x34 RW RX slot 0/1 length (0 = free; the guest writes 0 to free it;
 *            freeing a slot while frames were refused calls net->rx_ready)
 *            frames at 0x2000 / 0x2800; each received frame raises vector 1
 *   0x38 R   latched link state (fakegpu_net_link_changed / link_up)
 *   0x3c R   re-entrancy violations (net_receive inside another model call)
 *   0x40 W   aux interrupt line level (fsc_host_ext.aux_irq_set_level):
 *            bit 0 = level, bits 9:8 = line (0..3)
 *   0x44 R   instances created in THIS copy of the library (isolation: 1)
 *   0x48 R   --aux-gsi value (0 = none) | --aux-gsi1 value << 8, for the
 *            guest test
 *   0x4c R   1 = has a netdev backend; 0x50 R link-change count;
 *   0x54 R   frames refused (returned 0)
 *   0x58 R   number of aux MMIO windows (--aux-mmio N)
 *   0x5c RW  package C-state limit returned by fakegpu_pkg_cstate_limit
 *            (0, 8 or 10; default 10)
 *   LMEM (--lmem MiB, draft 9): the host's LMEM BAR is BAR2 (64-bit, so
 *   BAR2+BAR3), as on DG2; the MSI-X BAR then moves from BAR3 to BAR4:
 *   0x60 W   select LMEM offset (low 32 bits; 0x64 high 32 bits)
 *   0x68 RW  LMEM dword at the selected offset, through the model's pointer
 *   0x6c W   discard 64 KiB at the selected offset (fsc_host_ext.lmem_discard)
 *   0x70 R   LMEM size in MiB (0 = none); 0x74 R last resized BAR size in MiB
 *            (fakegpu_lmem_bar_resized), 0x78 R resize count, 0x7c R LMEM BAR
 * Draft 10:
 *   0x58 W   fsc_host_ext.host_bridge_switch(v) (alternate 00:00.0
 *            identity; this device must be mch.x-alt-model); with
 *            --hostcfg the stub serves config 0x60-0x6f / 0xb8-0xbf as an
 *            SMN-like pair: 0x60 index (RW), 0x64 data = index ^ 0x5a5a5a5a
 *            (RO), 0xb8 RW scratch dword, rest 0
 *   --stolen-mib N: stolen range = the top N MiB of the first RAM region
 *   (fakegpu_stolen_range), attached by pointer (fakegpu_stolen_attach)
 *   and aliased as RAM at BAR0 [0x8000, 0x10000) (fakegpu_bar_ram_alias)
 *   0x80 R   stolen base (low 32), 0x84 R high 32, 0x88 R stolen MiB
 *   0x8c RW  stolen dword at the offset selected by 0x60/0x64, through the
 *            model's pointer
 * Aux MMIO windows (--aux-mmio N, N <= 4): window i at 0xfed50000 + i *
 *   0x10000, 64 KiB, plain RAM except offset 0 = magic 0x47504930 + i
 *   (read-only); counts accesses in its log line at stop.
 *   other    plain RAM
 * BAR3 (BAR4 with --lmem) (16 KiB, 64-bit memory): the MSI-X table and PBA are overlaid by the
 *   host; the rest of the BAR reads as zero.
 *
 * Args: --vid N --did N --class N --rev N --msix-vectors N --aux-gsi N
 *       --aux-gsi1 N --aux-mmio N --stolen-mib N --hostcfg
 *       --lmem MiB [--lmem-bar MiB (reset size, default 256)]
 *       [--rebar-sizes MASK (bit n = 2^(n+20) B; default: 256M..8G = 0x3f00,
 *        0 = no Resizable BAR)]  -- REBAR ext cap at 0x420 after DSN
 *       --verbose
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "fsc_pci_model.h"

#define EXPORT __attribute__((visibility("default")))
#define BAR0_SIZE 0x10000u
#define BAR3_SIZE 0x4000u
#define STUB_REGS_END 0x90u  /* BAR0 registers 0x00..0x8c; plain RAM above */
#define STUB_LMEM_BAR 2u    /* 64-bit: BAR2+BAR3, as DG2's LMEM BAR */
#define CFG_SIZE  0x1000u

typedef struct stub {
    fakegpu_host host;
    const fsc_host_ext *ext;
    uint16_t vid, did;
    uint32_t class_code;
    uint8_t rev;
    uint16_t msix_vectors;
    int verbose;
    uint8_t bar0[BAR0_SIZE];
    uint8_t cfg[CFG_SIZE], wmask[CFG_SIZE];
    uint32_t sel, raises, status;
    int level;
    /* NIC */
    const fsc_net_host *net;
    uint32_t tx_result, rx_len[2], reentry, link, link_changes, refused;
    int want_rx_ready;
    int in_call;                /* inside a model entry point */
    uint32_t aux_gsi, aux_gsi1;
    uint32_t instance_no;
    int aux_mmio;
    uint8_t aux_ram[4][0x10000];
    uint32_t aux_accesses;
    /* LMEM */
    uint64_t lmem_mib, lmem_bar_mib, rebar_sizes, lmem_sel, lmem_size;
    uint8_t *lmem;
    uint32_t stolen_mib;    /* --stolen-mib */
    uint64_t stolen_base;
    uint8_t *stolen;        /* fakegpu_stolen_attach */
    int hostcfg;            /* --hostcfg */
    uint32_t smn_index, cfg_b8;
    uint32_t resized_mib, resizes;
    uint32_t pkg_limit;     /* fakegpu_pkg_cstate_limit; reg 0x5c */
} stub;

/* the MSI-X table/PBA BAR (64-bit): BAR3, or BAR4 when BAR2+3 hold LMEM */
static unsigned msix_bar(const struct stub *s) { return s->lmem_mib ? 4 : 3; }

static uint32_t g_instances;    /* per copy of the library */

static stub *g_log_stub;    /* for logf_ before ext is known: stderr */

static void slog(stub *s, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
static void slog(stub *s, const char *fmt, ...)
{
    char buf[512];
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (s && s->ext && s->ext->size >= 56 && s->ext->log) {
        char line[600];
        snprintf(line, sizeof(line), "[stub-msix] %s", buf);
        s->ext->log(s->ext->opaque, 0, line);
    } else {
        fprintf(stderr, "[stub-msix] %s\n", buf);
    }
}
#define logf_(...) slog(g_log_stub, __VA_ARGS__)

static void put16(stub *s, uint32_t off, uint16_t v) { memcpy(s->cfg + off, &v, 2); }
static void put32(stub *s, uint32_t off, uint32_t v) { memcpy(s->cfg + off, &v, 4); }
static void rw16(stub *s, uint32_t off, uint16_t mask) { memcpy(s->wmask + off, &mask, 2); }

static void cfg_init(stub *s)
{
    memset(s->cfg, 0, sizeof(s->cfg));
    memset(s->wmask, 0, sizeof(s->wmask));
    /* 0x40 Power Management v3 -> 0xa0 */
    s->cfg[0x40] = 0x01; s->cfg[0x41] = 0xa0;
    put16(s, 0x42, 0x0003);             /* PMC: version 3 */
    put16(s, 0x44, 0x0008);             /* PMCSR: No_Soft_Reset, D0 */
    rw16(s, 0x44, 0x0003);              /* PowerState */
    /* 0xa0 PCI Express v2, endpoint -> end of list */
    s->cfg[0xa0] = 0x10; s->cfg[0xa1] = 0x00;
    put16(s, 0xa2, 0x0002);             /* version 2, type 0 (endpoint) */
    put32(s, 0xa4, 0x00008cc2);         /* DevCap: MPS 512, L0s/L1 latencies, RBER */
    put16(s, 0xa8, 0x2810);             /* DevCtl: MRRS 512, MPS 128, RO, NS */
    rw16(s, 0xa8, 0x7cff);
    put32(s, 0xac, 0x00477c12);         /* LinkCap: 5 GT/s x1, ASPM L1, port 0 */
    put16(s, 0xb0, 0x0040);             /* LinkCtl: common clock */
    rw16(s, 0xb0, 0x0fc3);
    put16(s, 0xb2, 0x1012);             /* LinkSta: 5 GT/s x1, slot clock */
    put32(s, 0xc4, 0x00000810);         /* DevCap2: completion timeout, LTR */
    rw16(s, 0xc8, 0x043f);              /* DevCtl2 */
    put32(s, 0xcc, 0x00000006);         /* LinkCap2: 2.5 + 5 GT/s */
    put16(s, 0xd0, 0x0002);             /* LinkCtl2: target 5 GT/s */
    rw16(s, 0xd0, 0x000f);
    /* 0x100 Device Serial Number, version 1, last extended capability */
    put32(s, 0x100, 0x00010003);
    put32(s, 0x104, 0x56781234);
    put32(s, 0x108, 0xfeedc0de);
    if (s->lmem_mib && s->rebar_sizes) {
        /* DSN -> 0x420 Resizable BAR v1 (CAP/CTRL served by the host) */
        put32(s, 0x100, 0x42010003);
        put32(s, 0x420, 0x00010015);
    }
}

EXPORT uint32_t fakegpu_abi_version(void) { return FAKEGPU_ABI_VERSION; }

static unsigned long num(const char *v) { return strtoul(v, NULL, 0); }
static void stolen_place(stub *s);

EXPORT void *fakegpu_create(const fakegpu_host *host, int argc, const char **argv)
{
    stub *s = calloc(1, sizeof(*s));

    if (!s) {
        return NULL;
    }
    s->host = *host;
    s->vid = 0x1b36;
    s->did = 0x00fc;
    s->class_code = 0xff0000;
    s->rev = 2;
    s->msix_vectors = 8;
    s->lmem_bar_mib = 256;
    s->rebar_sizes = 0x3f00;
    for (int i = 0; i < argc; i++) {
        const char *a = argv[i], *v = i + 1 < argc ? argv[i + 1] : NULL;
        if (!strcmp(a, "--verbose")) { s->verbose = 1; continue; }
        if (!strcmp(a, "--hostcfg")) { s->hostcfg = 1; continue; }
        if (!v) { logf_("missing value for %s", a); free(s); return NULL; }
        if (!strcmp(a, "--vid")) s->vid = num(v);
        else if (!strcmp(a, "--did")) s->did = num(v);
        else if (!strcmp(a, "--class")) s->class_code = num(v);
        else if (!strcmp(a, "--rev")) s->rev = num(v);
        else if (!strcmp(a, "--msix-vectors")) s->msix_vectors = num(v);
        else if (!strcmp(a, "--aux-gsi")) s->aux_gsi = num(v);
        else if (!strcmp(a, "--aux-gsi1")) s->aux_gsi1 = num(v);
        else if (!strcmp(a, "--stolen-mib")) s->stolen_mib = num(v);
        else if (!strcmp(a, "--aux-mmio")) s->aux_mmio = num(v) > 4 ? 4 : (int)num(v);
        else if (!strcmp(a, "--lmem")) s->lmem_mib = strtoull(v, NULL, 0);
        else if (!strcmp(a, "--lmem-bar")) s->lmem_bar_mib = strtoull(v, NULL, 0);
        else if (!strcmp(a, "--rebar-sizes")) s->rebar_sizes = strtoull(v, NULL, 0);
        else { logf_("unknown arg %s", a); free(s); return NULL; }
        i++;
    }
    if (s->msix_vectors < 1 || s->msix_vectors > 256) {
        logf_("--msix-vectors must be 1..256");
        free(s);
        return NULL;
    }
    cfg_init(s);
    s->instance_no = ++g_instances;
    s->link = 1;
    s->pkg_limit = 10;      /* an idle device does not hold the package */
    stolen_place(s);
    logf_("created %04x:%04x class %06x rev %u, %u MSI-X vectors",
          s->vid, s->did, s->class_code, s->rev, s->msix_vectors);
    return s;
}

EXPORT void fakegpu_destroy(void *m) { free(m); }
EXPORT uint16_t fakegpu_vendor_id(void *m) { return ((stub *)m)->vid; }
EXPORT uint16_t fakegpu_device_id(void *m) { return ((stub *)m)->did; }
EXPORT uint32_t fakegpu_class_code(void *m) { return ((stub *)m)->class_code; }
EXPORT uint8_t fakegpu_revision(void *m) { return ((stub *)m)->rev; }

EXPORT int fakegpu_subsystem(void *m, uint16_t *svid, uint16_t *ssid)
{
    (void)m;
    *svid = 0x1b36;
    *ssid = 0x0001;
    return 1;
}

EXPORT void fakegpu_attach_host_ext(void *m, const fsc_host_ext *ext)
{
    stub *s = m;

    s->ext = ext;
    slog(s, "host ext attached (size %u, instance %s), library instance #%u",
         ext->size, ext->size >= 56 ? ext->instance_id : "?", s->instance_no);
}

EXPORT int fakegpu_pci_caps(void *m, fsc_pci_caps *c)
{
    stub *s = m;

    c->flags = FSC_CAP_MSI | FSC_CAP_MSIX;
    c->msi_off = 0x50;
    c->msi_vectors = 1;
    c->msi_64bit = 1;
    c->msi_maskable = 1;
    c->msix_off = 0x70;
    c->msix_vectors = s->msix_vectors;
    c->msix_table_bar = msix_bar(s);
    c->msix_table_off = 0;
    c->msix_pba_bar = msix_bar(s);
    c->msix_pba_off = 0x2000;
    c->model_cap_head = 0x40;
    c->intx_pin = 1;
    return 1;
}

/* ---- draft 10 ---- */
/* at create: fakegpu_bar_ram_alias may be asked before fakegpu_stolen_range */
static void stolen_place(stub *s)
{
    if (!s->stolen_mib || s->host.ram_region_count < 1 ||
        s->host.ram_region_size[0] < ((uint64_t)s->stolen_mib << 20) * 2) {
        return;
    }
    s->stolen_base = s->host.ram_region_start[0] + s->host.ram_region_size[0] -
                     ((uint64_t)s->stolen_mib << 20);
    s->stolen_base &= ~((1ull << 20) - 1);
}

EXPORT int fakegpu_stolen_range(void *m, uint64_t *base, uint64_t *size)
{
    stub *s = m;

    if (!s->stolen_base) {
        return 0;
    }
    *base = s->stolen_base;
    *size = (uint64_t)s->stolen_mib << 20;
    return 1;
}

EXPORT void fakegpu_stolen_attach(void *m, void *host_ptr, uint64_t size)
{
    stub *s = m;

    s->stolen = size == (uint64_t)s->stolen_mib << 20 ? host_ptr : NULL;
    slog(s, "stolen attached: %p, %llu MiB", host_ptr,
         (unsigned long long)(size >> 20));
}

EXPORT int fakegpu_bar_ram_alias(void *m, int bar, uint64_t *bar_off,
                                 uint64_t *gpa, uint64_t *len)
{
    stub *s = m;

    if (bar != 0 || !s->stolen_mib || !s->stolen_base) {
        return 0;
    }
    *bar_off = BAR0_SIZE / 2;
    *gpa = s->stolen_base;
    *len = BAR0_SIZE / 2;
    return 1;
}

EXPORT uint32_t fakegpu_hostcfg_read(void *m, uint32_t off, int len)
{
    stub *s = m;
    uint32_t dw = 0, base = off & ~3u;

    if (!s->hostcfg) {
        return 0;
    }
    if (base == 0x60) dw = s->smn_index;
    else if (base == 0x64) dw = s->smn_index ^ 0x5a5a5a5au;
    else if (base == 0xb8) dw = s->cfg_b8;
    dw >>= 8 * (off & 3);
    return len == 4 ? dw : dw & ((1u << (8 * len)) - 1);
}

EXPORT void fakegpu_hostcfg_write(void *m, uint32_t off, int len, uint32_t val)
{
    stub *s = m;
    uint32_t *r = NULL, sh = 8 * (off & 3);
    uint32_t mask = (len == 4 ? 0xffffffffu : (1u << (8 * len)) - 1) << sh;

    if (!s->hostcfg) {
        return;
    }
    if ((off & ~3u) == 0x60) r = &s->smn_index;
    else if ((off & ~3u) == 0xb8) r = &s->cfg_b8;
    if (r) {
        *r = (*r & ~mask) | ((val << sh) & mask);
    }
}

/* deepest package C-state this device allows (0, 8 or 10), set by the
 * guest test through reg 0x5c */
EXPORT int fakegpu_pkg_cstate_limit(void *m)
{
    return (int)((stub *)m)->pkg_limit;
}

EXPORT int fakegpu_lmem_info(void *m, fakegpu_lmem_desc *out)
{
    stub *s = m;

    if (!s->lmem_mib) {
        return 0;
    }
    out->bar = STUB_LMEM_BAR;
    out->lmem_size = s->lmem_mib << 20;
    out->bar_size = s->lmem_bar_mib << 20;
    out->rebar_sizes = s->rebar_sizes;
    out->rebar_off = 0x420;
    return 1;
}

EXPORT void fakegpu_lmem_attach(void *m, void *host_ptr, uint64_t size)
{
    stub *s = m;

    s->lmem = host_ptr;
    s->lmem_size = size;
    slog(s, "lmem attached: %llu MiB", (unsigned long long)(size >> 20));
}

EXPORT void fakegpu_lmem_bar_resized(void *m, uint32_t bar, uint64_t size)
{
    stub *s = m;

    s->resized_mib = (uint32_t)(size >> 20);
    s->resizes++;
    slog(s, "BAR%u resized to %llu MiB", bar, (unsigned long long)(size >> 20));
}

EXPORT int fakegpu_bar_count(void *m) { (void)m; return 2; }

EXPORT void fakegpu_bar_info(void *m, int i, fakegpu_bar *out)
{
    (void)m;
    memset(out, 0, sizeof(*out));
    out->index = i == 0 ? 0 : msix_bar((stub *)m);
    out->is64 = 1;
    out->size = i == 0 ? BAR0_SIZE : BAR3_SIZE;
}

/* every offset the host offers is answered from cfg[] (zero elsewhere) */
EXPORT int fakegpu_config_read(void *m, uint32_t off, uint32_t len, uint32_t *val)
{
    stub *s = m;
    uint32_t v = 0;

    if (off < 0x40 || off + len > CFG_SIZE) {
        return 0;
    }
    memcpy(&v, s->cfg + off, len);
    *val = v;
    return 1;
}

EXPORT void fakegpu_config_write(void *m, uint32_t off, uint32_t len, uint32_t val)
{
    stub *s = m;

    if (off < 0x40 || off + len > CFG_SIZE) {
        return;
    }
    for (uint32_t i = 0; i < len; i++) {
        uint8_t mask = s->wmask[off + i], b = val >> (8 * i);
        s->cfg[off + i] = (s->cfg[off + i] & ~mask) | (b & mask);
    }
    if (s->verbose) {
        logf_("config write 0x%03x len %u = 0x%x", off, len, val);
    }
}

static uint32_t irq_mode(stub *s)
{
    return s->ext ? (uint32_t)s->ext->irq_mode(s->ext->opaque) : FSC_IRQ_INTX;
}

static uint32_t reg_read(stub *s, uint32_t off)
{
    uint32_t v;

    switch (off) {
    case 0x00: return 0x5853494d;
    case 0x0c: return irq_mode(s);
    case 0x14:
        return s->ext ? (uint32_t)s->ext->msix_vector_masked(s->ext->opaque,
                                                              s->sel) : 1;
    case 0x18: return s->raises;
    case 0x24: return s->tx_result;
    case 0x28: return s->net ? (uint32_t)s->net->mac[0] | s->net->mac[1] << 8 |
                               s->net->mac[2] << 16 | (uint32_t)s->net->mac[3] << 24 : 0;
    case 0x2c: return s->net ? (uint32_t)s->net->mac[4] | s->net->mac[5] << 8 : 0;
    case 0x30: return s->rx_len[0];
    case 0x34: return s->rx_len[1];
    case 0x38: return s->link;
    case 0x3c: return s->reentry;
    case 0x44: return g_instances;
    case 0x48: return s->aux_gsi | s->aux_gsi1 << 8;
    case 0x4c: return s->net && s->net->has_backend;
    case 0x50: return s->link_changes;
    case 0x54: return s->refused;
    case 0x58: return (uint32_t)s->aux_mmio;
    case 0x5c: return s->pkg_limit;
    case 0x80: return (uint32_t)s->stolen_base;
    case 0x84: return (uint32_t)(s->stolen_base >> 32);
    case 0x88: return s->stolen ? s->stolen_mib : 0;
    case 0x8c:
        v = 0xffffffffu;
        if (s->stolen && s->lmem_sel + 4 <= (uint64_t)s->stolen_mib << 20) {
            memcpy(&v, s->stolen + s->lmem_sel, 4);
        }
        return v;
    case 0x68:
        v = 0xffffffffu;
        if (s->lmem && s->lmem_sel + 4 <= s->lmem_size) {
            memcpy(&v, s->lmem + s->lmem_sel, 4);
        }
        return v;
    case 0x70: return (uint32_t)(s->lmem ? s->lmem_size >> 20 : 0);
    case 0x74: return s->resized_mib;
    case 0x78: return s->resizes;
    case 0x7c: return STUB_LMEM_BAR;
    case 0x1c:
        v = s->status;
        s->status &= ~2u;
        return v;
    default:
        memcpy(&v, s->bar0 + off, 4);
        return v;
    }
}

static void reg_write(stub *s, uint32_t off, uint32_t v)
{
    switch (off) {
    case 0x5c:
        s->pkg_limit = v;
        break;
    case 0x58:
        if (s->ext && s->ext->size >= 88 && s->ext->host_bridge_switch) {
            int r = s->ext->host_bridge_switch(s->ext->opaque, (int)v);

            slog(s, "host_bridge_switch(%u) = %d", v, r);
        }
        break;
    case 0x8c:
        if (s->stolen && s->lmem_sel + 4 <= (uint64_t)s->stolen_mib << 20) {
            memcpy(s->stolen + s->lmem_sel, &v, 4);
        }
        break;
    case 0x04:
        s->raises++;
        if (irq_mode(s) == FSC_IRQ_INTX) {
            s->status |= 2;
        }
        if (s->verbose) {
            logf_("raise vector %u (mode %u)", v, irq_mode(s));
        }
        s->host.irq_raise(s->host.opaque, (int)v);
        break;
    case 0x08:
        s->level = v != 0;
        s->status = (s->status & ~1u) | (uint32_t)s->level;
        if (s->ext) {
            s->ext->irq_set_level(s->ext->opaque, s->level);
        }
        break;
    case 0x10:
        s->sel = v;
        break;
    case 0x20:
        s->tx_result = (s->net && v && v <= 0x800)
            ? (uint32_t)s->net->send(s->net->opaque, s->bar0 + 0x1000, v) : 0;
        break;
    case 0x30:
    case 0x34:
        s->rx_len[(off - 0x30) / 4] = 0;
        if (s->want_rx_ready && s->net) {
            s->want_rx_ready = 0;
            s->net->rx_ready(s->net->opaque);   /* must not re-enter */
        }
        break;
    case 0x60:
        s->lmem_sel = (s->lmem_sel & ~0xffffffffull) | v;
        break;
    case 0x64:
        s->lmem_sel = (s->lmem_sel & 0xffffffffull) | (uint64_t)v << 32;
        break;
    case 0x68:
        if (s->lmem && s->lmem_sel + 4 <= s->lmem_size) {
            memcpy(s->lmem + s->lmem_sel, &v, 4);
        }
        break;
    case 0x6c:
        if (s->ext && s->ext->size >= 80 && s->ext->lmem_discard) {
            s->ext->lmem_discard(s->ext->opaque, s->lmem_sel & ~0xffffull, 0x10000);
        }
        break;
    case 0x40:
        if (s->ext && s->ext->size >= 64 && s->ext->aux_irq_set_level) {
            s->ext->aux_irq_set_level(s->ext->opaque, (v >> 8) & 3, v & 1);
        }
        break;
    default:
        memcpy(s->bar0 + off, &v, 4);
    }
}

EXPORT void fakegpu_bar_read(void *m, int bar, uint64_t off, void *buf, uint32_t len)
{
    stub *s = m;

    memset(buf, 0, len);
    if (bar != 0 || off + len > BAR0_SIZE) {
        return;
    }
    if (off < STUB_REGS_END) {
        uint32_t v = reg_read(s, off & ~3u);
        memcpy(buf, (uint8_t *)&v + (off & 3), len > 4 - (off & 3) ? 4 - (off & 3) : len);
    } else {
        memcpy(buf, s->bar0 + off, len);
    }
}

EXPORT void fakegpu_bar_write(void *m, int bar, uint64_t off, const void *buf, uint32_t len)
{
    stub *s = m;

    if (bar != 0 || off + len > BAR0_SIZE) {
        return;
    }
    s->in_call++;
    if (off < STUB_REGS_END) {
        uint32_t v = 0;
        memcpy(&v, buf, len > 4 ? 4 : len);
        reg_write(s, off & ~3u, v);
    } else {
        memcpy(s->bar0 + off, buf, len);
    }
    s->in_call--;
}

EXPORT void fakegpu_reset(void *m)
{
    stub *s = m;

    s->status = 0;
    s->level = 0;
    s->sel = 0;
    s->rx_len[0] = s->rx_len[1] = 0;
    s->want_rx_ready = 0;
    cfg_init(s);
}

/* ---- runtime control (qom-set ... ctl "<cmd>") ---- */

/* "status" logs counters; "irq N" raises vector N; "fail" returns 1;
 * anything else returns -1 */
EXPORT int fakegpu_control(void *m, const char *cmd)
{
    stub *s = m;
    unsigned v;

    if (!strcmp(cmd, "status")) {
        slog(s, "ctl status: raises %u refused %u link %u", s->raises,
             s->refused, s->link);
        return 0;
    }
    if (sscanf(cmd, "irq %u", &v) == 1) {
        s->raises++;
        s->host.irq_raise(s->host.opaque, (int)v);
        slog(s, "ctl irq %u", v);
        return 0;
    }
    if (!strcmp(cmd, "fail")) {
        return 1;
    }
    slog(s, "ctl: unknown command \"%s\"", cmd);
    return -1;
}

/* ---- aux MMIO windows ---- */

EXPORT int fakegpu_aux_mmio_count(void *m) { return ((stub *)m)->aux_mmio; }

EXPORT void fakegpu_aux_mmio_info(void *m, int i, uint64_t *gpa, uint64_t *size)
{
    (void)m;
    *gpa = 0xfed50000ull + (uint64_t)i * 0x10000;
    *size = 0x10000;
}

EXPORT void fakegpu_aux_mmio_read(void *m, int i, uint64_t off, void *buf, uint32_t len)
{
    stub *s = m;

    s->aux_accesses++;
    if (off < 4) {
        uint32_t magic = 0x47504930u + (uint32_t)i;
        memset(buf, 0, len);
        memcpy(buf, (uint8_t *)&magic + off, len > 4 - off ? 4 - off : len);
        return;
    }
    memcpy(buf, s->aux_ram[i] + off, len);
}

EXPORT void fakegpu_aux_mmio_write(void *m, int i, uint64_t off, const void *buf, uint32_t len)
{
    stub *s = m;

    s->aux_accesses++;
    if (off >= 4) {
        memcpy(s->aux_ram[i] + off, buf, len);
    }
}

/* ---- NIC ---- */

EXPORT void fakegpu_net_attach(void *m, const fsc_net_host *net)
{
    stub *s = m;

    s->net = net;
    s->link = net->link_up(net->opaque);
    slog(s, "net attached: mac %02x:%02x:%02x:%02x:%02x:%02x backend %u link %d",
         net->mac[0], net->mac[1], net->mac[2], net->mac[3], net->mac[4],
         net->mac[5], net->has_backend, s->link);
}

EXPORT int fakegpu_net_receive(void *m, const void *frame, uint32_t len)
{
    stub *s = m;
    int slot;

    if (s->in_call) {
        s->reentry++;
        slog(s, "RE-ENTERED: net_receive inside a model call");
    }
    slot = !s->rx_len[0] ? 0 : !s->rx_len[1] ? 1 : -1;
    if (slot < 0) {
        s->refused++;
        s->want_rx_ready = 1;
        return 0;
    }
    if (len > 0x800) {
        return (int)len;                 /* oversize: dropped (consumed) */
    }
    memcpy(s->bar0 + 0x2000 + slot * 0x800, frame, len);
    s->rx_len[slot] = len;
    s->raises++;
    s->host.irq_raise(s->host.opaque, 1);
    return (int)len;
}

EXPORT void fakegpu_net_link_changed(void *m, int up)
{
    stub *s = m;

    s->link = up != 0;
    s->link_changes++;
    slog(s, "link %s (latched)", up ? "up" : "down");
}

EXPORT void fakegpu_start(void *m) { slog(m, "start"); }

EXPORT void fakegpu_stop(void *m)
{
    stub *s = m;
    slog(s, "stop: %u raises, %u refused, %u link changes, %u re-entries, "
         "%u aux MMIO accesses; %s",
         s->raises, s->refused, s->link_changes, s->reentry, s->aux_accesses,
         s->reentry ? "FAIL" : "PASS");
}

EXPORT void fakegpu_on_timer(void *m) { (void)m; }
EXPORT int fakegpu_passed(void *m) { return ((stub *)m)->reentry == 0; }
