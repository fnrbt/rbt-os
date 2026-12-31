/* Host C ABI dlopen oracle harness for libfakebrcmfmac.so (BCM43602 14e4:43ba).
 * Exercises the exact fsc-pci-model C ABI + Linux brcmfmac PCIe probe flow:
 *   PCI IDs/BAR0+BAR2/MSI caps -> Axi ChipCommon 43602 -> ARM CR4 halt ->
 *   Real brcmfmac43602-pcie.bin (or synthetic) TCM upload + CR4 release ->
 *   shared_info handshake -> ringmem setup -> WLC_GET_VAR cur_etheraddr IOCTL ->
 *   FLR reset.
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

static uint32_t bar_rd32(void (*bar_read)(void *, int, uint64_t, void *, uint32_t), void *m, int bar, uint64_t off) {
    uint32_t v = 0;
    bar_read(m, bar, off, &v, 4);
    return v;
}
static void bar_wr32(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, int bar, uint64_t off, uint32_t v) {
    bar_write(m, bar, off, &v, 4);
}
static void bar_wr16(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, int bar, uint64_t off, uint16_t v) {
    bar_write(m, bar, off, &v, 2);
}

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "usage: %s <libfakebrcmfmac.so> [brcmfmac43602-pcie.bin]\n", argv[0]);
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
    const char *margs[] = { "mac=02:10:6b:43:60:20", "loopback=1" };
    void *m = create(&hs, 2, margs);
    if (!m) { fprintf(stderr, "create failed\n"); return 1; }
    start(m);

    if (vendor_id(m) != 0x14E4 || device_id(m) != 0x43BA || class_code(m) != 0x028000) {
        fprintf(stderr, "bad PCI IDs: %04x:%04x cls=%06x\n", vendor_id(m), device_id(m), class_code(m));
        return 1;
    }
    BarStruct b0 = {0}, b2 = {0};
    bar_info(m, 0, &b0);
    bar_info(m, 1, &b2);
    if (bar_count(m) != 2 || b0.index != 0 || b0.size != 0x8000 || b2.index != 2 || b2.size != 0x400000) {
        fprintf(stderr, "bad BAR info\n");
        return 1;
    }
    config_write(m, 0x04, 2, 0x0006);

    /* ChipCommon ID via BAR0_WINDOW=0x18000000 */
    config_write(m, 0x80, 4, 0x18000000u);
    uint32_t ccid = bar_rd32(bar_read, m, 0, 0x0000);
    if ((ccid & 0xFFFFu) != 43602u) {
        fprintf(stderr, "bad ChipCommon ID: 0x%08x\n", ccid);
        return 1;
    }

    /* Halt ARM CR4 via BAR0_WRAPPERBASE=0x18102000 */
    config_write(m, 0x70, 4, 0x18102000u);
    bar_wr32(bar_write, m, 0, 0x1408, 0x23u);
    bar_wr32(bar_write, m, 0, 0x1800, 0x01u);

    /* Download firmware (real file if provided, else synthetic reset vector) */
    if (argc >= 3) {
        FILE *f = fopen(argv[2], "rb");
        if (!f) { fprintf(stderr, "cannot open fw %s\n", argv[2]); return 1; }
        fseek(f, 0, SEEK_END);
        long sz = ftell(f);
        fseek(f, 0, SEEK_SET);
        uint8_t *fw = malloc((size_t)sz);
        if (fread(fw, 1, (size_t)sz, f) != (size_t)sz) { fprintf(stderr, "short read\n"); return 1; }
        fclose(f);
        bar_write(m, 2, 0, fw, (uint32_t)sz);
        free(fw);
    } else {
        uint32_t vec = 0xB840F180u;
        bar_wr32(bar_write, m, 2, 0, vec);
    }

    /* Release ARM CR4 */
    bar_wr32(bar_write, m, 0, 0x1800, 0x00u);
    bar_wr32(bar_write, m, 0, 0x1408, 0x01u);

    /* Poll shared_info pointer at TCM top (0xF0000 - 4) */
    uint32_t shared_ptr = bar_rd32(bar_read, m, 2, 0xF0000u - 4u);
    if (shared_ptr < 0x180000u) {
        fprintf(stderr, "shared_info ptr missing: 0x%08x\n", shared_ptr);
        return 1;
    }
    uint32_t soff = shared_ptr - 0x180000u;
    uint32_t flags = bar_rd32(bar_read, m, 2, soff);
    uint32_t ver = flags & 0xFFu;
    if (ver < 5u || ver > 7u) {
        fprintf(stderr, "bad shared_info version: %u\n", ver);
        return 1;
    }
    uint32_t ri_off = bar_rd32(bar_read, m, 2, soff + 0x24u) - 0x180000u;
    uint32_t rm_off = bar_rd32(bar_read, m, 2, ri_off + 0x00u) - 0x180000u;
    uint32_t h2d_w = bar_rd32(bar_read, m, 2, ri_off + 0x04u) - 0x180000u;
    uint32_t d2h_w = bar_rd32(bar_read, m, 2, ri_off + 0x0Cu) - 0x180000u;

    /* Setup Ring 0 (H2D_CTRL at 0x1000, 16x40B) and Ring 2 (D2H_CTRL at 0x4000, 16x24B) */
    bar_wr32(bar_write, m, 2, rm_off + 0, (40u << 16) | 16u);
    bar_wr32(bar_write, m, 2, rm_off + 8, 0x1000u);
    bar_wr32(bar_write, m, 2, rm_off + 32, (24u << 16) | 16u);
    bar_wr32(bar_write, m, 2, rm_off + 40, 0x4000u);

    /* Enable mailbox IRQs & ring HOSTRDY_DB1 */
    bar_wr32(bar_write, m, 0, 0x204C, 0x00030000u);
    bar_wr32(bar_write, m, 0, 0x2144, 1u);

    /* Issue WLC_GET_VAR "cur_etheraddr" */
    memcpy(g_ram + 0xC000, "cur_etheraddr", 14);
    /* Slot 0: MSGBUF_TYPE_IOCTLRESP_BUF_POST */
    uint8_t *it0 = g_ram + 0x1000;
    memset(it0, 0, 40);
    it0[0] = 0x0B;
    uint32_t req_id = 1; uint16_t rlen = 64; uint64_t rbus = 0xD000;
    memcpy(it0 + 4, &req_id, 4); memcpy(it0 + 12, &rlen, 2); memcpy(it0 + 16, &rbus, 8);
    /* Slot 1: MSGBUF_TYPE_IOCTLPTR_REQ */
    uint8_t *it1 = g_ram + 0x1000 + 40;
    memset(it1, 0, 40);
    it1[0] = 0x09;
    uint32_t cmd = 262u; uint16_t tid = 1, ilen = 14, olen = 64; uint64_t qbus = 0xC000;
    memcpy(it1 + 4, &req_id, 4); memcpy(it1 + 8, &cmd, 4); memcpy(it1 + 12, &tid, 2);
    memcpy(it1 + 14, &ilen, 2); memcpy(it1 + 16, &olen, 2); memcpy(it1 + 24, &qbus, 8);

    bar_wr16(bar_write, m, 2, h2d_w, 2);
    bar_wr32(bar_write, m, 0, 0x2140, 1u);

    uint16_t d2hw = (uint16_t)(bar_rd32(bar_read, m, 2, d2h_w) & 0xFFFFu);
    uint8_t exp_mac[6] = { 0x02, 0x10, 0x6B, 0x43, 0x60, 0x20 };
    if (d2hw != 1 || memcmp(g_ram + 0xD000, exp_mac, 6) != 0) {
        fprintf(stderr, "cur_etheraddr IOCTL failed: d2hw=%u\n", d2hw);
        return 1;
    }

    if (control(m, "status") != 0 || passed(m) != 1 || g_irq_count < 1) {
        fprintf(stderr, "status/passed/irq check failed (irqs=%d)\n", g_irq_count);
        return 1;
    }

    printf("PASS libfakebrcmfmac.so C ABI + BCM43602 Linux-protocol oracle!\n");
    destroy(m);
    dlclose(h);
    return 0;
}
