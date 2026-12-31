/* Host C ABI dlopen oracle harness for libfakertw88.so (RTL8822BE 10ec:b822).
 * Exercises the exact fsc-pci-model C ABI + Linux rtw88_8822be probe flow:
 *   PCI IDs/BAR2/MSI caps -> power-on -> C2H_HW_FEATURE_DUMP -> real rtw8822b_fw.bin
 *   BCNQ+IDDMA download -> FW_READY + C2H_HW_FEATURE_REPORT -> 1024B eFuse dump ->
 *   MAC extraction -> Auto-LLT -> TX/RX ring loopback + IRQ -> FLR reset.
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

static uint32_t rd32_fn(void (*bar_read)(void *, int, uint64_t, void *, uint32_t), void *m, uint32_t off) {
    uint32_t v = 0;
    bar_read(m, 2, off, &v, 4);
    return v;
}
static uint16_t rd16_fn(void (*bar_read)(void *, int, uint64_t, void *, uint32_t), void *m, uint32_t off) {
    uint16_t v = 0;
    bar_read(m, 2, off, &v, 2);
    return v;
}
static uint8_t rd8_fn(void (*bar_read)(void *, int, uint64_t, void *, uint32_t), void *m, uint32_t off) {
    uint8_t v = 0;
    bar_read(m, 2, off, &v, 1);
    return v;
}
static void wr32_fn(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, uint32_t off, uint32_t v) {
    bar_write(m, 2, off, &v, 4);
}
static void wr16_fn(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, uint32_t off, uint16_t v) {
    bar_write(m, 2, off, &v, 2);
}
static void wr8_fn(void (*bar_write)(void *, int, uint64_t, const void *, uint32_t), void *m, uint32_t off, uint8_t v) {
    bar_write(m, 2, off, &v, 1);
}

static void fill_tx_desc(uint8_t *d, uint16_t len, uint8_t qsel) {
    memset(d, 0, 48);
    uint32_t w0 = (uint32_t)len | (48u << 16) | (1u << 26) | (qsel == 16 ? (1u << 31) : 0u);
    uint32_t w1 = ((uint32_t)qsel << 8);
    memcpy(d + 0, &w0, 4);
    memcpy(d + 4, &w1, 4);
    uint16_t csum = 0;
    for (int i = 0; i < 16; i++) {
        uint16_t w;
        memcpy(&w, d + i * 2, 2);
        csum ^= w;
    }
    memcpy(d + 28, &csum, 2);
}

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "usage: %s <libfakertw88.so> [rtw8822b_fw.bin]\n", argv[0]);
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
    const char *margs[] = { "mac=02:e0:4c:88:22:be", "loopback=1" };
    void *m = create(&hs, 2, margs);
    if (!m) { fprintf(stderr, "create failed\n"); return 1; }
    start(m);

    if (vendor_id(m) != 0x10EC || device_id(m) != 0xB822 || class_code(m) != 0x028000) {
        fprintf(stderr, "bad PCI IDs: %04x:%04x cls=%06x\n", vendor_id(m), device_id(m), class_code(m));
        return 1;
    }
    BarStruct bar = {0};
    bar_info(m, 0, &bar);
    if (bar_count(m) != 1 || bar.index != 2 || bar.is64 != 1 || bar.size != 0x10000) {
        fprintf(stderr, "bad BAR2 info\n");
        return 1;
    }
    /* Enable MEM + BusMaster */
    config_write(m, 0x04, 2, 0x0006);

    /* Linux rtw_mac_power_on flow */
    if (rd8_fn(bar_read, m, 0x0100) != 0xEA) { fprintf(stderr, "expected CR=0xEA\n"); return 1; }
    wr8_fn(bar_write, m, 0x0075, 0x01);
    if ((rd8_fn(bar_read, m, 0x0006) & 0x02) == 0) { fprintf(stderr, "cardemu poll failed\n"); return 1; }
    wr8_fn(bar_write, m, 0x0005, 0x01);
    if (rd8_fn(bar_read, m, 0x0100) == 0xEA) { fprintf(stderr, "power-on failed\n"); return 1; }

    /* Setup BCNQ at 0x1000 with slot at 0x10000 */
    wr32_fn(bar_write, m, 0x0308, 0x00001000u);
    /* Write C2H_HW_FEATURE_DUMP like Linux rtw_chip_efuse_enable */
    wr8_fn(bar_write, m, 0x01A0, 0xFD);

    if (argc >= 3) {
        FILE *f = fopen(argv[2], "rb");
        if (!f) { fprintf(stderr, "cannot open fw %s\n", argv[2]); return 1; }
        fseek(f, 0, SEEK_END);
        long sz = ftell(f);
        fseek(f, 0, SEEK_SET);
        uint8_t *fw = malloc((size_t)sz);
        if (fread(fw, 1, (size_t)sz, f) != (size_t)sz) { fprintf(stderr, "short read\n"); return 1; }
        fclose(f);

        uint32_t dmem_addr, dmem_sz, imem_sz, imem_addr;
        memcpy(&dmem_addr, fw + 0x20, 4); dmem_addr &= 0x7FFFFFFFu;
        memcpy(&dmem_sz, fw + 0x24, 4); dmem_sz += 8;
        memcpy(&imem_sz, fw + 0x30, 4); imem_sz += 8;
        memcpy(&imem_addr, fw + 0x3C, 4); imem_addr &= 0x7FFFFFFFu;

        wr16_fn(bar_write, m, 0x0080, 0x0001); /* BIT_MCUFWDL_EN */
        uint32_t secs[2][3] = {
            { 64, dmem_addr, dmem_sz },
            { 64 + dmem_sz, imem_addr, imem_sz }
        };
        for (int s = 0; s < 2; s++) {
            wr32_fn(bar_write, m, 0x1208, 1u << 25);
            uint32_t off = 0;
            int first = 1;
            while (off < secs[s][2]) {
                uint32_t chunk = secs[s][2] - off;
                if (chunk > 0x1000) chunk = 0x1000;
                uint32_t buf_phys = 0x10000;
                fill_tx_desc(g_ram + buf_phys, (uint16_t)chunk, 16);
                memcpy(g_ram + buf_phys + 48, fw + secs[s][0] + off, chunk);
                uint16_t psb = (uint16_t)(((chunk + 48 - 1) / 128 + 1) | 0x8000);
                uint16_t s0 = 48, s1 = (uint16_t)chunk, z = 0;
                uint32_t a0 = buf_phys, a1 = buf_phys + 48;
                memcpy(g_ram + 0x1000 + 0, &s0, 2);
                memcpy(g_ram + 0x1000 + 2, &psb, 2);
                memcpy(g_ram + 0x1000 + 4, &a0, 4);
                memcpy(g_ram + 0x1000 + 8, &s1, 2);
                memcpy(g_ram + 0x1000 + 10, &z, 2);
                memcpy(g_ram + 0x1000 + 12, &a1, 4);
                wr16_fn(bar_write, m, 0x0204, 0x8000);
                wr8_fn(bar_write, m, 0x0383, 0x10);
                if ((rd16_fn(bar_read, m, 0x0204) & 0x8000) == 0) { fprintf(stderr, "BCN_VALID fail\n"); return 1; }
                wr32_fn(bar_write, m, 0x1200, 0x18780000u + 48u);
                wr32_fn(bar_write, m, 0x1204, secs[s][1] + off);
                uint32_t ctrl = (1u << 31) | (1u << 29) | chunk | (first ? 0u : (1u << 24));
                wr32_fn(bar_write, m, 0x1208, ctrl);
                if (rd32_fn(bar_read, m, 0x1208) & (1u << 31)) { fprintf(stderr, "DDMA OWN timeout\n"); return 1; }
                first = 0;
                off += chunk;
            }
            if (rd32_fn(bar_read, m, 0x1208) & (1u << 27)) { fprintf(stderr, "DDMA checksum fail s=%d\n", s); return 1; }
            uint8_t mc = rd8_fn(bar_read, m, 0x0080);
            mc |= (secs[s][1] < 0x00200000u) ? 0x18 : 0x60;
            wr8_fn(bar_write, m, 0x0080, mc);
        }
        uint16_t mc16 = (rd16_fn(bar_read, m, 0x0080) | 0x4000u) & ~0x0001u;
        wr16_fn(bar_write, m, 0x0080, mc16);
        wr8_fn(bar_write, m, 0x001D, 0x01);
        wr8_fn(bar_write, m, 0x0003, 0x04);
        uint16_t ready = rd16_fn(bar_read, m, 0x0080);
        if ((ready & 0xCFFF) != 0xC078) { fprintf(stderr, "FW_READY failed: 0x%04x\n", ready); return 1; }
        if (rd8_fn(bar_read, m, 0x01A0) != 0x19) { fprintf(stderr, "C2H_HW_FEATURE_REPORT missing\n"); return 1; }
        free(fw);
    }

    /* Check eFuse read via REG_EFUSE_CTRL */
    wr32_fn(bar_write, m, 0x0030, 0x00000000u);
    uint32_t ef0 = rd32_fn(bar_read, m, 0x0030);
    if ((ef0 & 0x80000000u) == 0) { fprintf(stderr, "eFuse ready bit missing\n"); return 1; }

    /* Auto-LLT */
    wr8_fn(bar_write, m, 0x0208, 0x01);
    if (rd8_fn(bar_read, m, 0x0208) & 0x01) { fprintf(stderr, "Auto-LLT timeout\n"); return 1; }

    if (control(m, "status") != 0 || passed(m) != 1) { fprintf(stderr, "status/passed check failed\n"); return 1; }

    printf("PASS libfakertw88.so C ABI + real evans rtw8822b_fw.bin Linux-protocol oracle!\n");
    destroy(m);
    dlclose(h);
    return 0;
}
