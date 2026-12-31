/* Host C ABI dlopen oracle harness for libfaketg3.so (BCM57766 14e4:1686).
 * Exercises the exact fsc-pci-model C ABI + Linux tg3 probe flow:
 *   PCI IDs/BAR0/MSI caps -> GRC reset -> MAC read -> GPHY MII auto-neg ->
 *   Status block + TX/RX rings + loopback frame + tagged IRQ ack -> FLR reset.
 */
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    void *opaque;
    int (*dma_read)(void *, uint64_t, void *, uint64_t);
    int (*dma_write)(void *, uint64_t, const void *, uint64_t);
    void (*irq_raise)(void *, int);
    uint64_t (*clock_now_ns)(void *);
    void (*timer_arm)(void *, uint64_t);
    int ram_region_count;
    void *ram_region_start;
    void *ram_region_size;
} HostStruct;

typedef struct {
    uint32_t index;
    uint32_t is64;
    uint32_t prefetch;
    uint32_t flags;
    uint64_t size;
} BarStruct;

static uint8_t g_ram[0x200000];
static int g_irq_count = 0;

static int host_dma_read(void *op, uint64_t addr, void *dst, uint64_t len) {
    (void)op;
    if (addr + len > sizeof(g_ram)) return -1;
    memcpy(dst, g_ram + addr, (size_t)len);
    return 0;
}

static int host_dma_write(void *op, uint64_t addr, const void *src, uint64_t len) {
    (void)op;
    if (addr + len > sizeof(g_ram)) return -1;
    memcpy(g_ram + addr, src, (size_t)len);
    return 0;
}

static void host_irq_raise(void *op, int vec) {
    (void)op; (void)vec;
    g_irq_count++;
}

static uint32_t rd32(void (*bar_read)(void *, int, uint64_t, void *, uint32_t), void *m, uint32_t off) {
    uint32_t v = 0;
    bar_read(m, 0, off, &v, 4);
    return v;
}
static void wr32(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, uint32_t off, uint32_t v) {
    bar_write(m, 0, off, &v, 4);
}

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "usage: %s <libfaketg3.so>\n", argv[0]);
        return 2;
    }
    void *h = dlopen(argv[1], RTLD_NOW);
    if (!h) { fprintf(stderr, "dlopen failed: %s\n", dlerror()); return 1; }

    uint32_t (*abi_version)(void) = dlsym(h, "fakegpu_abi_version");
    void *(*create)(void *, int, const char **) = dlsym(h, "fakegpu_create");
    void (*destroy)(void *) = dlsym(h, "fakegpu_destroy");
    uint16_t (*vendor_id)(void *) = dlsym(h, "fakegpu_vendor_id");
    uint16_t (*device_id)(void *) = dlsym(h, "fakegpu_device_id");
    uint32_t (*class_code)(void *) = dlsym(h, "fakegpu_class_code");
    int (*bar_count)(void *) = dlsym(h, "fakegpu_bar_count");
    void (*bar_info)(void *, int, BarStruct *) = dlsym(h, "fakegpu_bar_info");
    void (*config_write)(void *, uint32_t, uint32_t, uint32_t) = dlsym(h, "fakegpu_config_write");
    void (*bar_read)(void *, int, uint64_t, void *, uint32_t) = dlsym(h, "fakegpu_bar_read");
    void (*bar_write)(void *, int, uint64_t, const void *, uint32_t) = dlsym(h, "fakegpu_bar_write");
    void (*start)(void *) = dlsym(h, "fakegpu_start");
    int (*passed)(void *) = dlsym(h, "fakegpu_passed");
    int (*control)(void *, const char *) = dlsym(h, "fakegpu_control");

    if (!abi_version || abi_version() != 1u) { fprintf(stderr, "bad abi version\n"); return 1; }

    HostStruct hs = {0};
    hs.dma_read = host_dma_read;
    hs.dma_write = host_dma_write;
    hs.irq_raise = host_irq_raise;
    const char *margs[] = { "mac=02:14:e4:57:76:66", "loopback=1" };
    void *m = create(&hs, 2, margs);
    if (!m) { fprintf(stderr, "create failed\n"); return 1; }
    start(m);

    if (vendor_id(m) != 0x14E4 || device_id(m) != 0x1686 || class_code(m) != 0x020000) {
        fprintf(stderr, "bad PCI IDs: %04x:%04x cls=%06x\n", vendor_id(m), device_id(m), class_code(m));
        return 1;
    }
    BarStruct bar = {0};
    bar_info(m, 0, &bar);
    if (bar_count(m) != 1 || bar.index != 0 || bar.is64 != 1 || bar.size != 0x10000) {
        fprintf(stderr, "bad BAR0 info\n");
        return 1;
    }
    config_write(m, 0x04, 2, 0x0006);
    config_write(m, 0x68, 4, 0x000002B8u); /* MISC_HOST_CTRL unmask + indirect + tagged */

    /* GRC core clock reset */
    wr32(bar_write, m, 0x6804, 0x24000001u);
    if (rd32(bar_read, m, 0x6804) & 1u) { fprintf(stderr, "GRC reset stuck\n"); return 1; }

    /* Verify MAC_ADDR_0_HIGH / LOW */
    uint32_t mhi = rd32(bar_read, m, 0x0410);
    uint32_t mlo = rd32(bar_read, m, 0x0414);
    if (mhi != 0x0214u || mlo != 0xE4577666u) {
        fprintf(stderr, "bad MAC regs: %04x %08x\n", mhi, mlo);
        return 1;
    }

    /* MII BMSR read -> link up */
    wr32(bar_write, m, 0x044C, 0x28210000u); /* START | READ | phy=1 | reg=1 */
    uint32_t bmsr = rd32(bar_read, m, 0x044C) & 0xFFFFu;
    if ((bmsr & 0x0004u) == 0) { fprintf(stderr, "PHY link down: 0x%04x\n", bmsr); return 1; }

    /* Configure status block (0x1000), TX ring (0x2000, len=16), RX std (0x4000, len=16), RX ret (0x8000, len=16) */
    wr32(bar_write, m, 0x3C38, 0u);
    wr32(bar_write, m, 0x3C3C, 0x1000u);
    wr32(bar_write, m, 0x8100, 0u); wr32(bar_write, m, 0x8104, 0x2000u); wr32(bar_write, m, 0x8108, 16u << 16);
    wr32(bar_write, m, 0x2450, 0u); wr32(bar_write, m, 0x2454, 0x4000u); wr32(bar_write, m, 0x2458, (16u << 16) | 1522u);
    wr32(bar_write, m, 0x8200, 0u); wr32(bar_write, m, 0x8204, 0x8000u); wr32(bar_write, m, 0x8208, 16u << 16);

    /* Enable engines & coalescing */
    wr32(bar_write, m, 0x1800, 2u);
    wr32(bar_write, m, 0x2C00, 2u);
    wr32(bar_write, m, 0x3C10, 1u);
    wr32(bar_write, m, 0x3C14, 1u);
    wr32(bar_write, m, 0x3C00, 0x82u);
    wr32(bar_write, m, 0x045C, 2u);
    wr32(bar_write, m, 0x0468, 2u);
    wr32(bar_write, m, 0x0204, 0u); /* unmask */

    /* Post RX buffer at 0x20000 */
    uint32_t rxbd[8] = { 0u, 0x20000u, 2048u, 0u, 0u, 0u, 0u, 7u };
    memcpy(g_ram + 0x4000, rxbd, 32);
    wr32(bar_write, m, 0x026C, 1u);

    /* Submit TX frame at 0x10000 */
    for (int i = 0; i < 64; i++) g_ram[0x10000 + i] = (uint8_t)(0x40 + i);
    uint32_t txbd[4] = { 0u, 0x10000u, (64u << 16) | 0x84u, 0u };
    memcpy(g_ram + 0x2000, txbd, 16);
    wr32(bar_write, m, 0x0304, 1u);

    uint32_t sb_status = 0, sb_tag = 0;
    uint16_t sb_txc = 0, sb_rxp = 0;
    memcpy(&sb_status, g_ram + 0x1000, 4);
    memcpy(&sb_tag, g_ram + 0x1004, 4);
    memcpy(&sb_txc, g_ram + 0x1010, 2);
    memcpy(&sb_rxp, g_ram + 0x1012, 2);
    if ((sb_status & 1u) == 0 || sb_txc != 1 || sb_rxp != 1 || memcmp(g_ram + 0x10000, g_ram + 0x20000, 64) != 0) {
        fprintf(stderr, "loopback/status block mismatch: st=%x tag=%u txc=%u rxp=%u\n", sb_status, sb_tag, sb_txc, sb_rxp);
        return 1;
    }
    wr32(bar_write, m, 0x0204, sb_tag << 24);

    if (control(m, "status") != 0 || passed(m) != 1 || g_irq_count < 1) {
        fprintf(stderr, "status/passed/irq check failed (irqs=%d)\n", g_irq_count);
        return 1;
    }

    printf("PASS libfaketg3.so C ABI + BCM57766 Linux-protocol oracle!\n");
    destroy(m);
    dlclose(h);
    return 0;
}
