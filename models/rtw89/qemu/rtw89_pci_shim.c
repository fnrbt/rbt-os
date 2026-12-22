/*
 * rtw89_pci_shim.c -- Minimal QEMU PCI(e) device shim for libfakertw89.so
 * (Realtek RTL8852AE, 10ec:8852).
 *
 * NOTE: The repository's built QEMU binary (models/gpu/qemu/prefix) already
 * provides the generic `fsc-pci-model` device which dlopen()s libfakertw89.so
 * directly with zero QEMU rebuild required (see models/rtw89/run_oracle.sh).
 * This standalone shim documents and provides the minimal dedicated QEMU PCI
 * wrapper (`-device fakertw89-pci,model=.../libfakertw89.so[,mac=..][,args=..]`)
 * loading libfakertw89.so, registering its BAR2 MMIO region (or whatever BAR
 * index fakegpu_bar_info reports), wiring DMA read/write via pci_dma_*,
 * wiring MSI/MSI-X/INTx interrupts, and supporting Linux rtw89_pci probing.
 *
 * Build inside a QEMU tree:
 *   Copy to hw/net/rtw89_pci_shim.c (and fakertw89.h next to it), add
 *   `system_ss.add(when: 'CONFIG_FAKERTW89_PCI', if_true: files('rtw89_pci_shim.c'))`
 *   to hw/net/meson.build and a Kconfig entry depending on PCI && LINUX.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "hw/pci/pci_device.h"
#include "hw/pci/msi.h"
#include "hw/pci/msix.h"
#include "hw/qdev-properties.h"
#include "qapi/error.h"
#include "qemu/error-report.h"
#include "qemu/module.h"
#include "qemu/timer.h"
#include "sysemu/dma.h"

#include <dlfcn.h>
#include "fakertw89.h"

#define TYPE_FAKERTW89_PCI "fakertw89-pci"
OBJECT_DECLARE_SIMPLE_TYPE(FakeRtw89PciState, FAKERTW89_PCI)

typedef struct FakeRtw89Api {
    uint32_t (*abi_version)(void);
    void    *(*create)(const fakegpu_host *host, int argc, const char **argv);
    void     (*destroy)(void *m);
    uint16_t (*vendor_id)(void *m);
    uint16_t (*device_id)(void *m);
    uint32_t (*class_code)(void *m);
    uint8_t  (*revision)(void *m);
    int      (*subsystem)(void *m, uint16_t *svid, uint16_t *ssid);
    int      (*pci_caps)(void *m, fsc_pci_caps *out);
    void     (*attach_host_ext)(void *m, const fsc_host_ext *ext);
    int      (*bar_count)(void *m);
    void     (*bar_info)(void *m, int i, fakegpu_bar *out);
    int      (*config_read)(void *m, uint32_t off, uint32_t len, uint32_t *val);
    void     (*config_write)(void *m, uint32_t off, uint32_t len, uint32_t val);
    void     (*bar_read)(void *m, int bar, uint64_t off, void *buf, uint32_t len);
    void     (*bar_write)(void *m, int bar, uint64_t off, const void *buf, uint32_t len);
    void     (*reset)(void *m);
    void     (*start)(void *m);
    void     (*stop)(void *m);
    int      (*passed)(void *m);
    int      (*control)(void *m, const char *cmd);
} FakeRtw89Api;

typedef struct FakeRtw89Bar {
    FakeRtw89PciState *s;
    uint32_t index;
    MemoryRegion mr;
} FakeRtw89Bar;

struct FakeRtw89PciState {
    PCIDevice pdev;
    char *model_path;
    char *args;
    void *dl;
    FakeRtw89Api api;
    fakegpu_host host;
    fsc_host_ext ext;
    fsc_pci_caps caps;
    void *model;
    FakeRtw89Bar bars[PCI_NUM_REGIONS];
};

static int rtw89_dma_read(void *opaque, uint64_t addr, void *buf, uint64_t len)
{
    FakeRtw89PciState *s = opaque;
    return pci_dma_read(&s->pdev, (dma_addr_t)addr, buf, (dma_addr_t)len) == MEMTX_OK ? 0 : -1;
}

static int rtw89_dma_write(void *opaque, uint64_t addr, const void *buf, uint64_t len)
{
    FakeRtw89PciState *s = opaque;
    return pci_dma_write(&s->pdev, (dma_addr_t)addr, buf, (dma_addr_t)len) == MEMTX_OK ? 0 : -1;
}

static void rtw89_irq_raise(void *opaque, int vector)
{
    FakeRtw89PciState *s = opaque;
    PCIDevice *pdev = &s->pdev;

    if (msix_enabled(pdev)) {
        msix_notify(pdev, (unsigned)vector);
    } else if (msi_enabled(pdev)) {
        msi_notify(pdev, (unsigned)vector);
    } else {
        pci_irq_pulse(pdev);
    }
}

static int64_t rtw89_clock_now_ns(void *opaque)
{
    (void)opaque;
    return qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
}

static void rtw89_timer_arm(void *opaque, int64_t due_ns)
{
    (void)opaque;
    (void)due_ns;
}

static int rtw89_irq_mode(void *opaque)
{
    FakeRtw89PciState *s = opaque;
    PCIDevice *pdev = &s->pdev;

    if (msix_enabled(pdev)) {
        return FAKERTW89_IRQ_MSIX;
    }
    if (msi_enabled(pdev)) {
        return FAKERTW89_IRQ_MSI;
    }
    return FAKERTW89_IRQ_INTX;
}

static void rtw89_irq_set_level(void *opaque, int level)
{
    FakeRtw89PciState *s = opaque;
    PCIDevice *pdev = &s->pdev;

    if (!msi_enabled(pdev) && !msix_enabled(pdev)) {
        pci_set_irq(pdev, level ? 1 : 0);
    }
}

static int rtw89_msix_masked(void *opaque, int vector)
{
    FakeRtw89PciState *s = opaque;
    if (!msix_enabled(&s->pdev)) {
        return 1;
    }
    return msix_is_masked(&s->pdev, (unsigned)vector) ? 1 : 0;
}

static void rtw89_log(void *opaque, int level, const char *msg)
{
    (void)opaque;
    if (level >= 2) {
        error_report("[fakertw89-pci] %s", msg ? msg : "");
    } else {
        info_report("[fakertw89-pci] %s", msg ? msg : "");
    }
}

static uint64_t rtw89_mmio_read(void *opaque, hwaddr addr, unsigned size)
{
    FakeRtw89Bar *b = opaque;
    FakeRtw89PciState *s = b->s;
    uint8_t buf[8] = { 0 };
    uint64_t val = 0;

    if (size > sizeof(buf)) {
        return 0;
    }
    s->api.bar_read(s->model, (int)b->index, (uint64_t)addr, buf, size);
    for (unsigned i = 0; i < size; i++) {
        val |= ((uint64_t)buf[i]) << (8 * i);
    }
    return val;
}

static void rtw89_mmio_write(void *opaque, hwaddr addr, uint64_t val, unsigned size)
{
    FakeRtw89Bar *b = opaque;
    FakeRtw89PciState *s = b->s;
    uint8_t buf[8] = { 0 };

    if (size > sizeof(buf)) {
        return;
    }
    for (unsigned i = 0; i < size; i++) {
        buf[i] = (uint8_t)(val >> (8 * i));
    }
    s->api.bar_write(s->model, (int)b->index, (uint64_t)addr, buf, size);
}

static const MemoryRegionOps rtw89_mmio_ops = {
    .read = rtw89_mmio_read,
    .write = rtw89_mmio_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 8, .unaligned = true },
    .impl  = { .min_access_size = 1, .max_access_size = 8, .unaligned = true },
};

static uint32_t rtw89_cfg_read(PCIDevice *pdev, uint32_t addr, int len)
{
    FakeRtw89PciState *s = FAKERTW89_PCI(pdev);
    uint32_t val = 0;

    if (addr >= PCI_CONFIG_HEADER_SIZE && len <= 4 && s->model &&
        s->api.config_read(s->model, addr, (uint32_t)len, &val) == 1) {
        if (len < 4) {
            val &= (1u << (8 * len)) - 1;
        }
        return val;
    }
    return pci_default_read_config(pdev, addr, len);
}

static void rtw89_cfg_write(PCIDevice *pdev, uint32_t addr, uint32_t val, int len)
{
    FakeRtw89PciState *s = FAKERTW89_PCI(pdev);
    pci_default_write_config(pdev, addr, val, len);
    if (s->model) {
        s->api.config_write(s->model, addr, (uint32_t)len, val);
    }
}

static bool rtw89_load_api(FakeRtw89PciState *s, Error **errp)
{
    s->dl = dlopen(s->model_path, RTLD_NOW | RTLD_LOCAL | RTLD_NODELETE);
    if (!s->dl) {
        error_setg(errp, "fakertw89-pci: dlopen(%s): %s", s->model_path, dlerror());
        return false;
    }
#define LOAD_SYM(field, name)                                                \
    do {                                                                     \
        *(void **)&s->api.field = dlsym(s->dl, name);                        \
        if (!s->api.field) {                                                 \
            error_setg(errp, "fakertw89-pci: missing symbol %s", name);      \
            return false;                                                    \
        }                                                                    \
    } while (0)
    LOAD_SYM(abi_version,     "fakegpu_abi_version");
    LOAD_SYM(create,          "fakegpu_create");
    LOAD_SYM(destroy,         "fakegpu_destroy");
    LOAD_SYM(vendor_id,       "fakegpu_vendor_id");
    LOAD_SYM(device_id,       "fakegpu_device_id");
    LOAD_SYM(class_code,      "fakegpu_class_code");
    LOAD_SYM(bar_count,       "fakegpu_bar_count");
    LOAD_SYM(bar_info,        "fakegpu_bar_info");
    LOAD_SYM(config_read,     "fakegpu_config_read");
    LOAD_SYM(config_write,    "fakegpu_config_write");
    LOAD_SYM(bar_read,        "fakegpu_bar_read");
    LOAD_SYM(bar_write,       "fakegpu_bar_write");
    LOAD_SYM(reset,           "fakegpu_reset");
    LOAD_SYM(start,           "fakegpu_start");
    LOAD_SYM(stop,            "fakegpu_stop");
    LOAD_SYM(passed,          "fakegpu_passed");
#undef LOAD_SYM

    *(void **)&s->api.revision        = dlsym(s->dl, "fakegpu_revision");
    *(void **)&s->api.subsystem       = dlsym(s->dl, "fakegpu_subsystem");
    *(void **)&s->api.pci_caps        = dlsym(s->dl, "fakegpu_pci_caps");
    *(void **)&s->api.attach_host_ext = dlsym(s->dl, "fakegpu_attach_host_ext");
    *(void **)&s->api.control         = dlsym(s->dl, "fakegpu_control");

    if (s->api.abi_version() != FAKERTW89_ABI_VERSION) {
        error_setg(errp, "fakertw89-pci: ABI mismatch (%u != %u)",
                   s->api.abi_version(), FAKERTW89_ABI_VERSION);
        return false;
    }
    return true;
}

static void rtw89_realize(PCIDevice *pdev, Error **errp)
{
    FakeRtw89PciState *s = FAKERTW89_PCI(pdev);
    g_auto(GStrv) argv_store = NULL;
    int argc = 0;

    if (!s->model_path || !*s->model_path) {
        error_setg(errp, "fakertw89-pci: model=<path-to-libfakertw89.so> is required");
        return;
    }
    if (!rtw89_load_api(s, errp)) {
        return;
    }

    s->host = (fakegpu_host){
        .opaque = s,
        .dma_read = rtw89_dma_read,
        .dma_write = rtw89_dma_write,
        .irq_raise = rtw89_irq_raise,
        .clock_now_ns = rtw89_clock_now_ns,
        .timer_arm = rtw89_timer_arm,
    };

    if (s->args && *s->args) {
        argv_store = g_strsplit_set(s->args, " \t\n", -1);
        for (int i = 0; argv_store[i]; i++) {
            argc++;
        }
    }

    s->model = s->api.create(&s->host, argc, (const char **)argv_store);
    if (!s->model) {
        error_setg(errp, "fakertw89-pci: fakegpu_create failed");
        return;
    }

    if (s->api.attach_host_ext) {
        s->ext = (fsc_host_ext){
            .size = sizeof(s->ext),
            .irq_mode = rtw89_irq_mode,
            .irq_set_level = rtw89_irq_set_level,
            .msix_vector_masked = rtw89_msix_masked,
            .opaque = s,
            .log = rtw89_log,
            .instance_id = pdev->qdev.id ? pdev->qdev.id : "rtw89",
        };
        s->api.attach_host_ext(s->model, &s->ext);
    }

    uint8_t *conf = pdev->config;
    pci_config_set_vendor_id(conf, s->api.vendor_id(s->model));
    pci_config_set_device_id(conf, s->api.device_id(s->model));
    pci_config_set_class(conf, (s->api.class_code(s->model) >> 8) & 0xFFFF);
    pci_config_set_prog_interface(conf, s->api.class_code(s->model) & 0xFF);
    pci_config_set_revision(conf, s->api.revision ? s->api.revision(s->model) : 0);
    if (s->api.subsystem) {
        uint16_t svid = 0, ssid = 0;
        if (s->api.subsystem(s->model, &svid, &ssid)) {
            pci_set_word(conf + PCI_SUBSYSTEM_VENDOR_ID, svid);
            pci_set_word(conf + PCI_SUBSYSTEM_ID, ssid);
        }
    }

    memset(&s->caps, 0, sizeof(s->caps));
    s->caps.size = sizeof(s->caps);
    if (s->api.pci_caps) {
        s->api.pci_caps(s->model, &s->caps);
    }
    pci_config_set_interrupt_pin(conf, s->caps.intx_pin ? s->caps.intx_pin : 1);

    int nbars = s->api.bar_count(s->model);
    for (int i = 0; i < nbars; i++) {
        fakegpu_bar bi = { 0 };
        s->api.bar_info(s->model, i, &bi);
        if (bi.index >= PCI_ROM_SLOT || bi.size == 0) {
            continue;
        }
        FakeRtw89Bar *b = &s->bars[bi.index];
        b->s = s;
        b->index = bi.index;
        g_autofree char *name = g_strdup_printf("fakertw89.bar%u", bi.index);
        uint8_t type = PCI_BASE_ADDRESS_SPACE_MEMORY;
        if (bi.is64) {
            type |= PCI_BASE_ADDRESS_MEM_TYPE_64;
        }
        if (bi.prefetch) {
            type |= PCI_BASE_ADDRESS_MEM_PREFETCH;
        }
        memory_region_init_io(&b->mr, OBJECT(pdev), &rtw89_mmio_ops, b, name, bi.size);
        pci_register_bar(pdev, (int)bi.index, type, &b->mr);
    }

    if (s->caps.model_cap_head) {
        conf[PCI_CAPABILITY_LIST] = s->caps.model_cap_head;
        conf[PCI_STATUS] |= PCI_STATUS_CAP_LIST;
    }
    if ((s->caps.flags & FAKERTW89_CAP_MSI) &&
        msi_init(pdev, s->caps.msi_off, s->caps.msi_vectors ? s->caps.msi_vectors : 1,
                 s->caps.msi_64bit, s->caps.msi_maskable, errp)) {
        return;
    }
    if ((s->caps.flags & FAKERTW89_CAP_MSIX) &&
        msix_init(pdev, s->caps.msix_vectors,
                  &s->bars[s->caps.msix_table_bar].mr, s->caps.msix_table_bar, s->caps.msix_table_off,
                  &s->bars[s->caps.msix_pba_bar].mr, s->caps.msix_pba_bar, s->caps.msix_pba_off,
                  s->caps.msix_off, errp)) {
        return;
    }

    s->api.start(s->model);
}

static void rtw89_exit(PCIDevice *pdev)
{
    FakeRtw89PciState *s = FAKERTW89_PCI(pdev);
    if (s->model) {
        s->api.stop(s->model);
        s->api.destroy(s->model);
        s->model = NULL;
    }
}

static void rtw89_reset(DeviceState *dev)
{
    FakeRtw89PciState *s = FAKERTW89_PCI(dev);
    if (s->model) {
        s->api.reset(s->model);
    }
}

static const Property rtw89_props[] = {
    DEFINE_PROP_STRING("model", FakeRtw89PciState, model_path),
    DEFINE_PROP_STRING("args",  FakeRtw89PciState, args),
};

static void rtw89_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    PCIDeviceClass *pc = PCI_DEVICE_CLASS(klass);

    (void)data;
    pc->realize = rtw89_realize;
    pc->exit = rtw89_exit;
    pc->config_read = rtw89_cfg_read;
    pc->config_write = rtw89_cfg_write;
    pc->vendor_id = FAKERTW89_VENDOR_ID;
    pc->device_id = FAKERTW89_DEVICE_ID;
    pc->class_id = (FAKERTW89_CLASS_CODE >> 8) & 0xFFFF;
    device_class_set_legacy_reset(dc, rtw89_reset);
    device_class_set_props(dc, rtw89_props);
    set_bit(DEVICE_CATEGORY_NETWORK, dc->categories);
}

static const TypeInfo rtw89_type_info = {
    .name = TYPE_FAKERTW89_PCI,
    .parent = TYPE_PCI_DEVICE,
    .instance_size = sizeof(FakeRtw89PciState),
    .class_init = rtw89_class_init,
    .interfaces = (InterfaceInfo[]) {
        { INTERFACE_PCIE_DEVICE },
        { }
    },
};

static void rtw89_register_types(void)
{
    type_register_static(&rtw89_type_info);
}

type_init(rtw89_register_types)
