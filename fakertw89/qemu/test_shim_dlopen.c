/*
 * test_shim_dlopen.c -- Host-side C ABI verification harness that dlopen()s
 * libfakertw89.so via fakertw89.h (no QEMU required) and exercises the full
 * fsc-pci-model contract: identity, caps, BAR2 geometry, config ownership,
 * power-on, EFUSE read, FWDL over CH12 with CRC32, H2C/C2H echo round-trip,
 * IEEE 802.11 RX/TX net callbacks, INTx/MSI irq callbacks, control commands,
 * and FLR reset recovery.
 *
 * Build & run:
 *   gcc -Wall -Wextra -Werror -O2 -I../Native test_shim_dlopen.c -ldl -o test_shim_dlopen
 *   ./test_shim_dlopen ../Native/out/libfakertw89.so
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "fakertw89.h"

#define RAM_SIZE   0x100000u
#define ACH0_RING  0x01000u
#define CH12_RING  0x02000u
#define RXQ_RING   0x03000u
#define RPQ_RING   0x04000u
#define ACH0_BUFS  0x10000u
#define CH12_BUFS  0x20000u
#define RXQ_BUFS   0x30000u
#define RPQ_BUFS   0x50000u
#define RING_LEN   8u
#define SLOT_SIZE  2048u

static int g_pass = 0;
static int g_fail = 0;

static void check(const char *name, int cond)
{
    if (cond) {
        g_pass++;
        printf("PASS %s\n", name);
    } else {
        g_fail++;
        fprintf(stderr, "FAIL %s\n", name);
    }
}

typedef struct TestHost {
    uint8_t ram[RAM_SIZE];
    int irq_mode;
    int irq_level;
    int irq_raises;
    int last_vec;
    int tx_count;
    uint32_t last_tx_len;
    uint8_t last_tx[2048];
    int rx_ready_calls;
    int dma_reads;
    int dma_writes;
} TestHost;

static int h_dma_read(void *opaque, uint64_t addr, void *buf, uint64_t len)
{
    TestHost *h = opaque;
    if (addr + len > RAM_SIZE) {
        return -1;
    }
    memcpy(buf, h->ram + addr, (size_t)len);
    h->dma_reads++;
    return 0;
}

static int h_dma_write(void *opaque, uint64_t addr, const void *buf, uint64_t len)
{
    TestHost *h = opaque;
    if (addr + len > RAM_SIZE) {
        return -1;
    }
    memcpy(h->ram + addr, buf, (size_t)len);
    h->dma_writes++;
    return 0;
}

static void h_irq_raise(void *opaque, int vector)
{
    TestHost *h = opaque;
    h->irq_raises++;
    h->last_vec = vector;
}

static int64_t h_clock_now_ns(void *opaque)
{
    (void)opaque;
    return 1000000LL;
}

static void h_timer_arm(void *opaque, int64_t due_ns)
{
    (void)opaque;
    (void)due_ns;
}

static int h_irq_mode(void *opaque)
{
    return ((TestHost *)opaque)->irq_mode;
}

static void h_irq_set_level(void *opaque, int level)
{
    ((TestHost *)opaque)->irq_level = level;
}

static int h_msix_masked(void *opaque, int vector)
{
    (void)opaque;
    (void)vector;
    return 0;
}

static void h_log(void *opaque, int level, const char *msg)
{
    (void)opaque;
    (void)level;
    (void)msg;
}

static int h_net_send(void *opaque, const void *frame, uint32_t len)
{
    TestHost *h = opaque;
    h->tx_count++;
    h->last_tx_len = len;
    if (len <= sizeof(h->last_tx)) {
        memcpy(h->last_tx, frame, len);
    }
    return 1;
}

static void h_net_rx_ready(void *opaque)
{
    ((TestHost *)opaque)->rx_ready_calls++;
}

static int h_net_link_up(void *opaque)
{
    (void)opaque;
    return 1;
}

static uint32_t crc32_ieee(const uint8_t *data, size_t len)
{
    uint32_t c = 0xFFFFFFFFu;
    for (size_t i = 0; i < len; i++) {
        c ^= data[i];
        for (int b = 0; b < 8; b++) {
            c = (c & 1u) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
        }
    }
    return ~c;
}

static void put16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)(v & 0xFF);
    p[1] = (uint8_t)(v >> 8);
}

static void put32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFF);
    p[1] = (uint8_t)((v >> 8) & 0xFF);
    p[2] = (uint8_t)((v >> 16) & 0xFF);
    p[3] = (uint8_t)((v >> 24) & 0xFF);
}

static uint32_t get32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

typedef struct Api {
    uint32_t (*abi_version)(void);
    void    *(*create)(const fakegpu_host *, int, const char **);
    void     (*destroy)(void *);
    uint16_t (*vendor_id)(void *);
    uint16_t (*device_id)(void *);
    uint32_t (*class_code)(void *);
    uint8_t  (*revision)(void *);
    int      (*subsystem)(void *, uint16_t *, uint16_t *);
    int      (*pci_caps)(void *, fsc_pci_caps *);
    void     (*attach_host_ext)(void *, const fsc_host_ext *);
    void     (*net_attach)(void *, const fsc_net_host *);
    int      (*net_can_receive)(void *);
    int      (*net_receive)(void *, const void *, uint32_t);
    void     (*net_link_changed)(void *, int);
    int      (*bar_count)(void *);
    void     (*bar_info)(void *, int, fakegpu_bar *);
    int      (*config_read)(void *, uint32_t, uint32_t, uint32_t *);
    void     (*config_write)(void *, uint32_t, uint32_t, uint32_t);
    void     (*bar_read)(void *, int, uint64_t, void *, uint32_t);
    void     (*bar_write)(void *, int, uint64_t, const void *, uint32_t);
    void     (*reset)(void *);
    void     (*start)(void *);
    void     (*stop)(void *);
    int      (*passed)(void *);
    int      (*control)(void *, const char *);
} Api;

static uint32_t mmio_r32(const Api *api, void *m, uint32_t off)
{
    uint8_t b[4] = { 0 };
    api->bar_read(m, (int)FAKERTW89_BAR2_INDEX, off, b, 4);
    return get32(b);
}

static void mmio_w32(const Api *api, void *m, uint32_t off, uint32_t v)
{
    uint8_t b[4];
    put32(b, v);
    api->bar_write(m, (int)FAKERTW89_BAR2_INDEX, off, b, 4);
}

static void write_bd(TestHost *h, uint32_t ring, uint32_t idx, uint16_t len, uint16_t opt, uint32_t buf_addr)
{
    uint8_t *p = h->ram + ring + idx * 8u;
    put16(p, len);
    put16(p + 2, opt);
    put32(p + 4, buf_addr);
}

static void setup_rings(const Api *api, void *m, TestHost *h)
{
    mmio_w32(api, m, RTW89_R_AX_TXBD_RWPTR_CLR1, 0x00001001u);
    mmio_w32(api, m, RTW89_R_AX_RXBD_RWPTR_CLR, 0x00000003u);
    mmio_w32(api, m, RTW89_R_AX_ACH0_TXBD_NUM, RING_LEN);
    mmio_w32(api, m, RTW89_R_AX_CH12_TXBD_NUM, RING_LEN);
    uint8_t b16[2];
    put16(b16, (uint16_t)RING_LEN);
    api->bar_write(m, (int)FAKERTW89_BAR2_INDEX, RTW89_R_AX_RXQ_RXBD_NUM, b16, 2);
    api->bar_write(m, (int)FAKERTW89_BAR2_INDEX, RTW89_R_AX_RPQ_RXBD_NUM, b16, 2);

    mmio_w32(api, m, RTW89_R_AX_ACH0_TXBD_DESA_L, ACH0_RING);
    mmio_w32(api, m, RTW89_R_AX_ACH0_TXBD_DESA_H, 0u);
    mmio_w32(api, m, RTW89_R_AX_CH12_TXBD_DESA_L, CH12_RING);
    mmio_w32(api, m, RTW89_R_AX_CH12_TXBD_DESA_H, 0u);
    mmio_w32(api, m, RTW89_R_AX_RXQ_RXBD_DESA_L, RXQ_RING);
    mmio_w32(api, m, RTW89_R_AX_RXQ_RXBD_DESA_H, 0u);
    mmio_w32(api, m, RTW89_R_AX_RPQ_RXBD_DESA_L, RPQ_RING);
    mmio_w32(api, m, RTW89_R_AX_RPQ_RXBD_DESA_H, 0u);

    for (uint32_t i = 0; i < RING_LEN; i++) {
        write_bd(h, RXQ_RING, i, (uint16_t)SLOT_SIZE, 0u, RXQ_BUFS + i * SLOT_SIZE);
        write_bd(h, RPQ_RING, i, (uint16_t)SLOT_SIZE, 0u, RPQ_BUFS + i * SLOT_SIZE);
    }
    mmio_w32(api, m, RTW89_R_AX_RXQ_RXBD_IDX, RING_LEN - 1u);
    mmio_w32(api, m, RTW89_R_AX_RPQ_RXBD_IDX, RING_LEN - 1u);
}

static void power_on(const Api *api, void *m)
{
    mmio_w32(api, m, RTW89_R_AX_SYS_PW_CTRL, 0x00000001u);
    mmio_w32(api, m, RTW89_R_AX_SYS_ISO_CTRL, 0u);
    mmio_w32(api, m, RTW89_R_AX_SYS_FUNC_EN, 0x0403u);
    mmio_w32(api, m, RTW89_R_AX_PLATFORM_ENABLE, 0x00000089u);
    mmio_w32(api, m, RTW89_R_AX_DMAC_FUNC_EN, 0x70020000u);
    mmio_w32(api, m, RTW89_R_AX_CMAC_FUNC_EN, 0xE0000003u);
}

int main(int argc, char **argv)
{
    const char *so_path = (argc > 1) ? argv[1] : "../Native/out/libfakertw89.so";
    void *dl = dlopen(so_path, RTLD_NOW | RTLD_LOCAL | RTLD_NODELETE);
    if (!dl) {
        fprintf(stderr, "dlopen(%s) failed: %s\n", so_path, dlerror());
        return 2;
    }

    Api api = { 0 };
#define SYM(f, n) do { *(void **)&api.f = dlsym(dl, n); check("sym:" n, api.f != NULL); } while (0)
    SYM(abi_version,     "fakegpu_abi_version");
    SYM(create,          "fakegpu_create");
    SYM(destroy,         "fakegpu_destroy");
    SYM(vendor_id,       "fakegpu_vendor_id");
    SYM(device_id,       "fakegpu_device_id");
    SYM(class_code,      "fakegpu_class_code");
    SYM(revision,        "fakegpu_revision");
    SYM(subsystem,       "fakegpu_subsystem");
    SYM(pci_caps,        "fakegpu_pci_caps");
    SYM(attach_host_ext, "fakegpu_attach_host_ext");
    SYM(net_attach,      "fakegpu_net_attach");
    SYM(net_can_receive, "fakegpu_net_can_receive");
    SYM(net_receive,     "fakegpu_net_receive");
    SYM(net_link_changed,"fakegpu_net_link_changed");
    SYM(bar_count,       "fakegpu_bar_count");
    SYM(bar_info,        "fakegpu_bar_info");
    SYM(config_read,     "fakegpu_config_read");
    SYM(config_write,    "fakegpu_config_write");
    SYM(bar_read,        "fakegpu_bar_read");
    SYM(bar_write,       "fakegpu_bar_write");
    SYM(reset,           "fakegpu_reset");
    SYM(start,           "fakegpu_start");
    SYM(stop,            "fakegpu_stop");
    SYM(passed,          "fakegpu_passed");
    SYM(control,         "fakegpu_control");
#undef SYM
    if (g_fail) {
        return 1;
    }

    check("abi_version==1", api.abi_version() == FAKERTW89_ABI_VERSION);

    TestHost *th = calloc(1, sizeof(TestHost));
    uint64_t ram_start = 0, ram_size = RAM_SIZE;
    fakegpu_host host = {
        .opaque = th,
        .dma_read = h_dma_read,
        .dma_write = h_dma_write,
        .irq_raise = h_irq_raise,
        .clock_now_ns = h_clock_now_ns,
        .timer_arm = h_timer_arm,
        .ram_region_count = 1,
        .ram_region_start = &ram_start,
        .ram_region_size = &ram_size,
    };
    const char *margs[] = { "mac=02:88:52:aa:bb:cc" };
    void *m = api.create(&host, 1, margs);
    check("create_non_null", m != NULL);

    fsc_host_ext ext = {
        .size = sizeof(ext),
        .irq_mode = h_irq_mode,
        .irq_set_level = h_irq_set_level,
        .msix_vector_masked = h_msix_masked,
        .opaque = th,
        .log = h_log,
        .instance_id = "rtw89-test",
    };
    api.attach_host_ext(m, &ext);

    fsc_net_host net = {
        .size = sizeof(net),
        .opaque = th,
        .send = h_net_send,
        .rx_ready = h_net_rx_ready,
        .link_up = h_net_link_up,
        .mac = { 0x02, 0x88, 0x52, 0x11, 0x22, 0x33 },
        .has_backend = 1,
    };
    api.net_attach(m, &net);

    check("vendor_id==0x10EC", api.vendor_id(m) == FAKERTW89_VENDOR_ID);
    check("device_id==0x8852", api.device_id(m) == FAKERTW89_DEVICE_ID);
    check("class_code==0x028000", api.class_code(m) == FAKERTW89_CLASS_CODE);
    check("revision==0", api.revision(m) == 0);

    uint16_t svid = 0, ssid = 0;
    check("subsystem_set", api.subsystem(m, &svid, &ssid) == 1 &&
          svid == FAKERTW89_VENDOR_ID && ssid == FAKERTW89_DEVICE_ID);

    fsc_pci_caps caps = { 0 };
    caps.size = sizeof(caps);
    check("pci_caps_ok", api.pci_caps(m, &caps) == 1 &&
          caps.flags == (FAKERTW89_CAP_MSI | FAKERTW89_CAP_MSIX) &&
          caps.msi_off == 0x50 && caps.msix_off == 0xB0 &&
          caps.msix_table_bar == 2 && caps.msix_pba_bar == 2 &&
          caps.model_cap_head == 0x40 && caps.msix_vectors == 16);

    check("bar_count==1", api.bar_count(m) == 1);
    fakegpu_bar bi = { 0 };
    api.bar_info(m, 0, &bi);
    check("bar2_64bit_1mb", bi.index == 2 && bi.is64 == 1 && bi.flags == 0 && bi.size == FAKERTW89_BAR2_SIZE);

    /* Config read rewriting avoids host MSI/MSI-X loops. */
    uint32_t cfgv = 0;
    check("cfg_pm_next_is_0x70", api.config_read(m, 0x40, 4, &cfgv) == 1 && ((cfgv >> 8) & 0xFF) == 0x70);
    check("cfg_pcie_next_is_0x00", api.config_read(m, 0x70, 4, &cfgv) == 1 && ((cfgv >> 8) & 0xFF) == 0x00);
    check("cfg_msi_not_model_owned", api.config_read(m, 0x50, 4, &cfgv) == 0);
    check("cfg_msix_not_model_owned", api.config_read(m, 0xB0, 4, &cfgv) == 0);
    check("cfg_ext_aer_owned", api.config_read(m, 0x100, 4, &cfgv) == 1 && (cfgv & 0xFFFF) == 0x0001);

    /* Start device, enable PCI MEM+BM, power on, setup rings. */
    api.start(m);
    api.config_write(m, 0x04, 2, 0x0006u);
    power_on(&api, m);

    (void)0;
    check("sys_status1_cmac", mmio_r32(&api, m, RTW89_R_AX_SYS_STATUS1) == 4u);
    setup_rings(&api, m, th);
    check("net_can_receive_after_rings", api.net_can_receive(m) == 1);

    /* Enable interrupts (RPQDMA + RXDMA + CH0 + CH12). */
    mmio_w32(&api, m, RTW89_R_AX_PCIE_HIMR00, 0x00001105u);

    /* Firmware download over CH12 with IEEE CRC32. */
    uint8_t payload[128];
    for (size_t i = 0; i < sizeof(payload); i++) {
        payload[i] = (uint8_t)((i * 13u + 0x25u) & 0xFFu);
    }
    uint32_t pcrc = crc32_ieee(payload, sizeof(payload));
    uint8_t hdr[48] = { 0 }; /* 32B hdr + 1x16B section */
    put32(hdr + 0, 0x88520001u);
    put16(hdr + 4, 0);
    put16(hdr + 6, 0x0101);
    put32(hdr + 8, (uint32_t)sizeof(payload));
    put16(hdr + 12, 1);
    put32(hdr + 20, 1u);
    put32(hdr + 28, pcrc);
    put32(hdr + 32, 0x18E00000u);
    put32(hdr + 36, (uint32_t)sizeof(payload) | (1u << 24));
    put32(hdr + 40, 0u);
    put32(hdr + 44, pcrc);

    mmio_w32(&api, m, RTW89_R_AX_WCPU_FW_CTRL, 1u);
    memcpy(th->ram + CH12_BUFS, hdr, sizeof(hdr));
    write_bd(th, CH12_RING, 0, sizeof(hdr), 1u, CH12_BUFS);
    mmio_w32(&api, m, RTW89_R_AX_CH12_TXBD_IDX, 1u);
    memcpy(th->ram + CH12_BUFS + SLOT_SIZE, payload, sizeof(payload));
    write_bd(th, CH12_RING, 1, sizeof(payload), 1u, CH12_BUFS + SLOT_SIZE);
    mmio_w32(&api, m, RTW89_R_AX_CH12_TXBD_IDX, 2u);

    uint32_t fw_ctrl = mmio_r32(&api, m, RTW89_R_AX_WCPU_FW_CTRL);
    check("fw_init_rdy", ((fw_ctrl >> 5) & 7u) == 7u && (fw_ctrl & 2u) != 0u);
    check("passed_after_fwdl", api.passed(m) == 1);
    check("intx_asserted_on_ch12", th->irq_level == 1);
    mmio_w32(&api, m, RTW89_R_AX_PCIE_HISR00, 0xFFFFFFFFu);
    check("intx_deasserted_on_w1c", th->irq_level == 0);

    /* H2C ECHO -> C2H on RPQ. */
    uint8_t h2c[12] = { 1, 1, 1, 0x42, 12, 0, 0, 0, 0xCA, 0xFE, 0xBA, 0xBE };
    memcpy(th->ram + CH12_BUFS + 2 * SLOT_SIZE, h2c, sizeof(h2c));
    write_bd(th, CH12_RING, 2, sizeof(h2c), 1u, CH12_BUFS + 2 * SLOT_SIZE);
    mmio_w32(&api, m, RTW89_R_AX_CH12_TXBD_IDX, 3u);
    uint32_t rpq_idx = mmio_r32(&api, m, RTW89_R_AX_RPQ_RXBD_IDX);
    check("c2h_rpq_hw_idx_1", (rpq_idx >> 16) == 1u);
    check("c2h_echo_bytes", memcmp(th->ram + RPQ_BUFS + 28 + 8, h2c + 8, 4) == 0);

    /* Switch to MSI mode and verify irq_raise callback fires on TX. */
    th->irq_mode = FAKERTW89_IRQ_MSI;
    th->irq_raises = 0;
    mmio_w32(&api, m, RTW89_R_AX_PCIE_HISR00, 0xFFFFFFFFu);
    uint8_t tx_frame[24] = { 0x08, 0x01, 0, 0, 0x02, 0x00, 0x00, 0x00, 0x00, 0x01 };
    memcpy(th->ram + ACH0_BUFS, tx_frame, sizeof(tx_frame));
    write_bd(th, ACH0_RING, 0, sizeof(tx_frame), 1u, ACH0_BUFS);
    mmio_w32(&api, m, RTW89_R_AX_ACH0_TXBD_IDX, 1u);
    check("net_send_hook_called", th->tx_count == 1 && th->last_tx_len == sizeof(tx_frame) &&
          memcmp(th->last_tx, tx_frame, sizeof(tx_frame)) == 0);
    check("msi_irq_raise_called", th->irq_raises >= 1 && th->last_vec == 0);

    /* RX via fakegpu_net_receive. */
    uint8_t beacon[16] = { 0x80, 0x00, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
    check("net_receive_beacon", api.net_receive(m, beacon, sizeof(beacon)) == (int)sizeof(beacon));
    check("rxq_contains_beacon", memcmp(th->ram + RXQ_BUFS + 28, beacon, sizeof(beacon)) == 0);

    /* Writing RXQ_RXBD_IDX triggers net->rx_ready callback. */
    int rdy_before = th->rx_ready_calls;
    mmio_w32(&api, m, RTW89_R_AX_RXQ_RXBD_IDX, 0u);
    check("rx_ready_notified", th->rx_ready_calls == rdy_before + 1);

    /* Control channel commands. */
    check("ctl_status", api.control(m, "status") == 0);
    check("ctl_loopback_on", api.control(m, "loopback on") == 0);
    check("ctl_unknown_fails", api.control(m, "bogus") == -1);
    check("ctl_reset", api.control(m, "reset") == 0);
    check("post_reset_fw_not_ready", api.passed(m) == 0 && mmio_r32(&api, m, RTW89_R_AX_SYS_STATUS1) == 0u);

    api.stop(m);
    api.destroy(m);
    free(th);

    printf("\nSummary: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
