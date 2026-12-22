/*
 * fakertw89.h -- C ABI header for libfakertw89.so (Realtek RTL8852AE 10ec:8852
 * PCIe Wi-Fi 6 device model).
 *
 * Implements the generic fsc-pci-model ABI defined in:
 *   models/gpu/qemu/abi/fakegpu_model.h (ABI version 1)
 *   models/gpu/qemu/abi/fsc_pci_model.h (optional extensions: identity, caps,
 *                                     host_ext, net, control)
 *
 * Hardware layout exposed by libfakertw89.so:
 *   PCI Vendor/Device : 0x10EC:0x8852 (Subsystem 0x10EC:0x8852)
 *   PCI Class Code    : 0x028000 (Network controller, other), rev 0x00
 *   Primary MMIO BAR  : BAR2 (index 2), 64-bit non-prefetchable, 1 MiB
 *                       (matches Linux rtw89_8852ae pci_iomap BAR2)
 *   Capabilities      : 0x34 -> MSI-X (0xB0, 16 vecs, BAR2+0xF0000/0xF8000)
 *                            -> MSI   (0x50, 1 vec, 64-bit maskable)
 *                            -> PM v3 (0x40, model-owned)
 *                            -> PCIe v2 Endpoint (0x70, FLR+, model-owned) -> 0
 *   Extended Caps     : AER (0x100) -> LTR (0x148) -> 0
 *   Interrupts        : Level-triggered INTx (INTA#) via fsc_host_ext.irq_set_level
 *                       or message MSI/MSI-X via fakegpu_host.irq_raise.
 *
 * Control commands accepted by fakegpu_control(m, cmd):
 *   "reset", "loopback on", "loopback off", "dmafault on", "dmafault off",
 *   "ser <reason>", "status"
 *
 * Optional argv flags passed to fakegpu_create(host, argc, argv):
 *   "mac=xx:xx:xx:xx:xx:xx", "loopback", "loopback=1", "loopback=0"
 */
#ifndef FAKERTW89_H
#define FAKERTW89_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define FAKERTW89_ABI_VERSION     1u
#define FAKERTW89_VENDOR_ID       0x10ECu
#define FAKERTW89_DEVICE_ID       0x8852u
#define FAKERTW89_CLASS_CODE      0x028000u
#define FAKERTW89_BAR2_INDEX      2u
#define FAKERTW89_BAR2_SIZE       0x100000ULL /* 1 MiB */

/* Base capability flags (fsc_pci_model.h). */
#define FAKERTW89_CAP_MSI         0x1u
#define FAKERTW89_CAP_MSIX        0x2u

/* Interrupt mode values (fsc_pci_model.h). */
#define FAKERTW89_IRQ_INTX        0
#define FAKERTW89_IRQ_MSI         1
#define FAKERTW89_IRQ_MSIX        2

/* BAR flags (fakegpu_model.h). */
#define FAKERTW89_BAR_IO          1u

/* Key RTL8852AE BAR2 register offsets (matching upstream Linux rtw89). */
#define RTW89_R_AX_SYS_ISO_CTRL       0x0000u
#define RTW89_R_AX_SYS_FUNC_EN        0x0002u
#define RTW89_R_AX_SYS_PW_CTRL        0x0004u
#define RTW89_R_AX_SYS_STATUS1        0x000Cu
#define RTW89_R_AX_EFUSE_CTRL         0x0030u
#define RTW89_R_AX_AUTOLOAD_CFG       0x0038u
#define RTW89_R_AX_PLATFORM_ENABLE    0x0088u
#define RTW89_R_AX_WCPU_FW_CTRL       0x01E0u
#define RTW89_R_AX_PCIE_INIT_CFG1     0x1000u
#define RTW89_R_AX_PCIE_DMA_STOP1     0x1010u
#define RTW89_R_AX_TXBD_RWPTR_CLR1    0x1014u
#define RTW89_R_AX_RXBD_RWPTR_CLR     0x1018u
#define RTW89_R_AX_RXQ_RXBD_NUM       0x1020u
#define RTW89_R_AX_RPQ_RXBD_NUM       0x1022u
#define RTW89_R_AX_ACH0_TXBD_NUM      0x1024u
#define RTW89_R_AX_CH12_TXBD_NUM      0x1038u
#define RTW89_R_AX_RXQ_RXBD_IDX       0x1050u
#define RTW89_R_AX_RPQ_RXBD_IDX       0x1054u
#define RTW89_R_AX_ACH0_TXBD_IDX      0x1058u
#define RTW89_R_AX_CH12_TXBD_IDX      0x1080u
#define RTW89_R_AX_PCIE_HIMR00        0x10B0u
#define RTW89_R_AX_PCIE_HISR00        0x10B4u
#define RTW89_R_AX_PCIE_HIMR01        0x10B8u
#define RTW89_R_AX_PCIE_HISR01        0x10BCu
#define RTW89_R_AX_RXQ_RXBD_DESA_L    0x1100u
#define RTW89_R_AX_RXQ_RXBD_DESA_H    0x1104u
#define RTW89_R_AX_RPQ_RXBD_DESA_L    0x1108u
#define RTW89_R_AX_RPQ_RXBD_DESA_H    0x110Cu
#define RTW89_R_AX_ACH0_TXBD_DESA_L   0x1110u
#define RTW89_R_AX_ACH0_TXBD_DESA_H   0x1114u
#define RTW89_R_AX_CH12_TXBD_DESA_L   0x1160u
#define RTW89_R_AX_CH12_TXBD_DESA_H   0x1164u
#define RTW89_R_AX_H2CREG_DATA0       0x8140u
#define RTW89_R_AX_C2HREG_DATA0       0x8150u
#define RTW89_R_AX_H2CREG_CTRL        0x8160u
#define RTW89_R_AX_C2HREG_CTRL        0x8164u
#define RTW89_R_AX_DMAC_FUNC_EN       0x8400u
#define RTW89_R_AX_CMAC_FUNC_EN       0xC000u

/*
 * ABI-compatible structs (layout matches fakegpu_model.h / fsc_pci_model.h).
 * Guarded so callers that already include fsc_pci_model.h don't collide.
 */
#ifndef FSC_PCI_MODEL_H

typedef struct fakegpu_host {
    void *opaque;
    int     (*dma_read)(void *opaque, uint64_t addr, void *buf, uint64_t len);
    int     (*dma_write)(void *opaque, uint64_t addr, const void *buf, uint64_t len);
    void    (*irq_raise)(void *opaque, int vector);
    int64_t (*clock_now_ns)(void *opaque);
    void    (*timer_arm)(void *opaque, int64_t due_ns);
    int      ram_region_count;
    const uint64_t *ram_region_start;
    const uint64_t *ram_region_size;
} fakegpu_host;

typedef struct fakegpu_bar {
    uint32_t index;
    uint32_t is64;
    uint32_t prefetch;
    uint32_t flags;
    uint64_t size;
} fakegpu_bar;

typedef struct fsc_pci_caps {
    uint32_t size;
    uint32_t flags;
    uint8_t  msi_off;
    uint8_t  msi_vectors;
    uint8_t  msi_64bit;
    uint8_t  msi_maskable;
    uint8_t  msix_off;
    uint8_t  msix_table_bar;
    uint8_t  msix_pba_bar;
    uint8_t  model_cap_head;
    uint16_t msix_vectors;
    uint8_t  intx_pin;
    uint8_t  reserved0;
    uint32_t msix_table_off;
    uint32_t msix_pba_off;
} fsc_pci_caps;

typedef struct fsc_host_ext {
    uint32_t size;
    uint32_t reserved0;
    int     (*irq_mode)(void *opaque);
    void    (*irq_set_level)(void *opaque, int level);
    int     (*msix_vector_masked)(void *opaque, int vector);
    void    *opaque;
    void    (*log)(void *opaque, int level, const char *msg);
    const char *instance_id;
} fsc_host_ext;

typedef struct fsc_net_host {
    uint32_t size;
    uint32_t reserved0;
    void    *opaque;
    int     (*send)(void *opaque, const void *frame, uint32_t len);
    void    (*rx_ready)(void *opaque);
    int     (*link_up)(void *opaque);
    uint8_t  mac[6];
    uint8_t  has_backend;
    uint8_t  reserved1;
} fsc_net_host;

#endif /* FSC_PCI_MODEL_H */

/* Exported symbols from libfakertw89.so */
uint32_t fakegpu_abi_version(void);
void    *fakegpu_create(const fakegpu_host *host, int argc, const char **argv);
void     fakegpu_destroy(void *m);
uint16_t fakegpu_vendor_id(void *m);
uint16_t fakegpu_device_id(void *m);
uint32_t fakegpu_class_code(void *m);
uint8_t  fakegpu_revision(void *m);
int      fakegpu_subsystem(void *m, uint16_t *svid, uint16_t *ssid);
int      fakegpu_pci_caps(void *m, fsc_pci_caps *out);
void     fakegpu_attach_host_ext(void *m, const fsc_host_ext *ext);
void     fakegpu_net_attach(void *m, const fsc_net_host *net);
int      fakegpu_net_can_receive(void *m);
int      fakegpu_net_receive(void *m, const void *frame, uint32_t len);
void     fakegpu_net_link_changed(void *m, int up);
int      fakegpu_bar_count(void *m);
void     fakegpu_bar_info(void *m, int i, fakegpu_bar *out);
int      fakegpu_config_read(void *m, uint32_t off, uint32_t len, uint32_t *val);
void     fakegpu_config_write(void *m, uint32_t off, uint32_t len, uint32_t val);
void     fakegpu_bar_read(void *m, int bar, uint64_t off, void *buf, uint32_t len);
void     fakegpu_bar_write(void *m, int bar, uint64_t off, const void *buf, uint32_t len);
void     fakegpu_reset(void *m);
void     fakegpu_start(void *m);
void     fakegpu_stop(void *m);
void     fakegpu_on_timer(void *m);
int      fakegpu_passed(void *m);
int      fakegpu_control(void *m, const char *cmd);

#ifdef __cplusplus
}
#endif

#endif /* FAKERTW89_H */
