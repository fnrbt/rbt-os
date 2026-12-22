/*
 * fsc-pci-model: a PCI(e) device whose behaviour lives in a dlopen()ed
 * device model (e.g. the fsc fake-GPU model, built with NativeAOT).
 * fsc-intel-gpu is the same device under its original name.
 *
 * QEMU owns the standard header (0x00-0x3f), the BARs and the MSI / MSI-X
 * capabilities (placed where fakegpu_pci_caps says; default: MSI at 0x80).
 * Every other config offset -- including model-served capabilities such as
 * PCI Express, and 0x100+ on a PCIe function -- is offered to the model first
 * (fakegpu_config_read returning 1 = handled); every config write, including
 * header/BAR/MSI/MSI-X writes, is forwarded to the model after QEMU has
 * applied it.
 *
 * All model entry points are called with the BQL held: MMIO from vCPU threads
 * (the regions are not lockless), timer callbacks and reset from the main
 * loop, start from realize, stop from the exit notifier.  The ABI is in
 * fakegpu_model.h + fsc_pci_model.h (copied in by build.sh).
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#include "qemu/osdep.h"
#include "qemu/module.h"
#include "qemu/units.h"
#include "qemu/timer.h"
#include "qemu/main-loop.h"
#include "qemu/notify.h"
#include "qemu/error-report.h"
#include "qemu/bswap.h"
#include "qapi/error.h"
#include "hw/pci/pci_device.h"
#include "hw/pci/msi.h"
#include "hw/pci/msix.h"
#include "hw/pci/pci_bus.h"
#include "qapi/qapi-types-common.h"
#include "net/net.h"
#include "hw/i386/x86.h"
#include "hw/intc/ioapic.h"
#include "hw/core/irq.h"
#include "hw/isa/isa.h"
#include "system/replay.h"
#include "system/cpu-timers.h"
#include "exec/icount.h"
#include "system/tcg.h"
#include "system/reset.h"
#include "hw/core/cpu.h"
#include "system/ramblock.h"
#include "chardev/char-fe.h"
#include "hw/acpi/acpi.h"
#include "hw/acpi/piix4.h"
#include "hw/southbridge/ich9.h"
#include "qemu/memfd.h"
#include "hw/core/qdev-properties.h"
#include "hw/core/boards.h"
#include "system/address-spaces.h"
#include "system/memory.h"
#include "system/system.h"
#include "hw/i386/e820_memory_layout.h"
#include "hw/pci-host/q35.h"
#include "qom/object.h"

#include <dlfcn.h>

#include "fsc_pci_model.h"     /* includes fakegpu_model.h */
#include "hw/usb/usb.h"
#include "qemu/cutils.h"
#include "fsc_usb_model.h"     /* fsc-usb-model (track W) */
#include "hw/display/fsc_audio.h"

#define TYPE_FSC_PCI_MODEL "fsc-pci-model"
#define TYPE_FSC_INTEL_GPU "fsc-intel-gpu"   /* same device, GPU defaults */
#define TYPE_FSC_PLATFORM_MODEL "fsc-platform-model"  /* ISA, no PCI function */
#define TYPE_FSC_USB_MODEL "fsc-usb-model"   /* USB device (fsc_usb_model.h) */
OBJECT_DECLARE_SIMPLE_TYPE(FscPciModelState, FSC_PCI_MODEL)
OBJECT_DECLARE_SIMPLE_TYPE(FscPlatformModelState, FSC_PLATFORM_MODEL)

/* the model host, shared by the PCI and the platform (ISA) device */
typedef struct FscModel FscModel;

/* messages carry the instance's type name (fsc-pci-model / fsc-intel-gpu) */
#define FSC_TN(s)  ((s)->name ? (s)->name : object_get_typename(OBJECT((s)->dev)))
#define FSC_INFO(s, fmt, ...) info_report("%s: " fmt, FSC_TN(s), ##__VA_ARGS__)
#define FSC_WARN(s, fmt, ...) warn_report("%s: " fmt, FSC_TN(s), ##__VA_ARGS__)
#define FSC_ERR(errp, s, fmt, ...) \
    error_setg(errp, "%s: " fmt, FSC_TN(s), ##__VA_ARGS__)

#define FSC_MSI_CAP_OFFSET   0x80
#define FSC_MSI_CAP_LEN      0x18   /* same window the vfio-user frontend owns */
#define FSC_MAX_RAM_REGIONS  16
#define FSC_AP_MAX_ALIASES   4096   /* more runs than this: rest via slow path */
#define FSC_PAGE             4096ULL
#define FSC_AP_PROMOTE_AFTER 256    /* stable slow accesses before aliasing */

typedef struct FscModelApi {
    typeof(fakegpu_abi_version)   *abi_version;
    typeof(fakegpu_create)        *create;
    typeof(fakegpu_destroy)       *destroy;
    typeof(fakegpu_vendor_id)     *vendor_id;
    typeof(fakegpu_device_id)     *device_id;
    typeof(fakegpu_class_code)    *class_code;
    typeof(fakegpu_bar_count)     *bar_count;
    typeof(fakegpu_bar_info)      *bar_info;
    typeof(fakegpu_config_read)   *config_read;
    typeof(fakegpu_config_write)  *config_write;
    typeof(fakegpu_bar_read)      *bar_read;
    typeof(fakegpu_bar_write)     *bar_write;
    typeof(fakegpu_reset)         *reset;
    typeof(fakegpu_start)         *start;
    typeof(fakegpu_stop)          *stop;
    typeof(fakegpu_on_timer)      *on_timer;
    typeof(fakegpu_passed)        *passed;
    typeof(fakegpu_stolen_range)  *stolen_range;   /* optional */
    typeof(fakegpu_aperture_info) *aperture_info;  /* optional */
    typeof(fakegpu_aperture_runs) *aperture_runs;  /* optional */
    typeof(fakegpu_aperture_watch) *aperture_watch;  /* optional */
    typeof(fakegpu_revision)      *revision;       /* optional */
    typeof(fakegpu_subsystem)     *subsystem;      /* optional */
    typeof(fakegpu_pci_caps)      *pci_caps;       /* optional */
    typeof(fakegpu_attach_host_ext) *attach_host_ext; /* optional */
    typeof(fakegpu_net_attach)    *net_attach;     /* optional */
    typeof(fakegpu_net_can_receive) *net_can_receive; /* optional */
    typeof(fakegpu_net_receive)   *net_receive;    /* optional: NIC */
    typeof(fakegpu_net_link_changed) *net_link_changed; /* optional */
    typeof(fakegpu_control)       *control;        /* optional */
    typeof(fakegpu_audio_pin)     *audio_pin;      /* optional */
    typeof(fakegpu_aux_io_count)  *aux_io_count;   /* optional */
    typeof(fakegpu_aux_io_info)   *aux_io_info;
    typeof(fakegpu_aux_io_read)   *aux_io_read;
    typeof(fakegpu_aux_io_write)  *aux_io_write;
    typeof(fakegpu_aux_mmio_count) *aux_mmio_count;  /* optional */
    typeof(fakegpu_aux_mmio_info)  *aux_mmio_info;
    typeof(fakegpu_aux_mmio_read)  *aux_mmio_read;
    typeof(fakegpu_aux_mmio_write) *aux_mmio_write;
    typeof(fakegpu_lmem_info)     *lmem_info;      /* optional (draft 9) */
    typeof(fakegpu_lmem_attach)   *lmem_attach;
    typeof(fakegpu_lmem_bar_resized) *lmem_bar_resized;  /* optional */
    typeof(fakegpu_pkg_cstate_limit) *pkg_cstate_limit;  /* optional */
    typeof(fakegpu_hostcfg_read)  *hostcfg_read;   /* optional (draft 10) */
    typeof(fakegpu_hostcfg_write) *hostcfg_write;
    typeof(fakegpu_bar_ram_alias) *bar_ram_alias;  /* optional (draft 10) */
    typeof(fakegpu_stolen_attach) *stolen_attach;  /* optional (draft 10) */
} FscModelApi;

typedef struct FscBar {
    struct FscModel *s;
    int index;              /* PCI BAR number */
    MemoryRegion mr;        /* MMIO to the model (the aperture's slow path) */
    MemoryRegion container; /* aperture / MSI-X BARs: mr + overlays */
    bool has_container;
    MemoryRegion ram_alias; /* fakegpu_bar_ram_alias: guest RAM on the BAR */
    bool has_ram_alias;
    uint64_t ra_off, ra_gpa, ra_len;
} FscBar;

#define FSC_AUX_MMIO_MAX 16
#define FSC_AUX_IO_MAX   8

typedef struct FscAuxIo {
    struct FscModel *s;
    int index;
    uint16_t port, size;
    MemoryRegion mr;
    bool mapped;
} FscAuxIo;

typedef struct FscAuxMmio {
    struct FscModel *s;
    int index;
    uint64_t gpa, size;
    MemoryRegion mr;
    bool mapped;
} FscAuxMmio;

typedef struct FscApRun {
    uint64_t ap_off, phys, len;
} FscApRun;

struct FscModel {
    DeviceState *dev;               /* the QOM device (either type) */
    PCIDevice *pdev;                /* NULL: fsc-platform-model / usb */
    USBDevice *udev;                /* fsc-usb-model, else NULL */

    /* properties */
    char *model_path;
    char *args;
    uint64_t stolen_base;           /* 0/0 = ask the model */
    uint64_t stolen_size;
    bool stolen_e820;
    bool stolen_tolud;
    OnOffAuto express;              /* PCIe function (4 KiB config space) */

    /* capability layout (fakegpu_pci_caps or the default) */
    fsc_pci_caps caps;
    uint32_t msi_len;               /* host-owned bytes at pdev->msi_cap */
    fsc_host_ext host_ext;          /* must outlive m */
    bool intx_level;                /* level driven via irq_set_level */

    void *dl;
    FscModelApi api;
    void *m;                        /* model instance */
    fakegpu_host host;              /* must outlive m */
    uint64_t ram_start[FSC_MAX_RAM_REGIONS];
    uint64_t ram_size[FSC_MAX_RAM_REGIONS];
    MemoryRegion *ram_mr[FSC_MAX_RAM_REGIONS];  /* system-memory alias of RAM */

    /* GMADR aperture fast path (see fsc_ap_*) */
    bool aperture_fast;             /* property */
    bool ap_enabled;
    fakegpu_aperture ap;
    uint64_t ap_size, ap_pte_end;
    GArray *ap_runs;                /* FscApRun, sorted by ap_off; valid if !ap_dirty */
    bool ap_dirty;                  /* PTEs written since ap_runs was built */
    fakegpu_aperture_watch_range ap_watch;  /* fence regs: writes act like PTE writes (len 0: none) */
    MemoryRegion *ap_alias;         /* installed RAM aliases */
    int ap_nalias;
    uint64_t ap_slow_since_scan;    /* slow accesses since the last scan */
    uint64_t ap_stat_promotions;
    uint64_t ap_stat_rebuilds, ap_stat_scans, ap_stat_slow_direct, ap_stat_slow_model;
    char **argv_store;              /* g_strsplit result, owned */
    int argc;
    const char **argv;

    FscBar bars[PCI_NUM_REGIONS - 1];

    /* local memory (dGPU LMEM, draft 9; see fsc_lmem_*) */
    bool lmem_on;
    fakegpu_lmem_desc lmem;
    MemoryRegion lmem_ram;          /* the backing (RAM_NORESERVE) */
    uint8_t *lmem_ptr;
    MemoryRegion lmem_bar;          /* container registered as BAR lmem.bar */
    MemoryRegion lmem_alias;        /* LMEM[0, min(bar, lmem)) */
    MemoryRegion lmem_pad;          /* BAR past LMEM: all-ones, writes dropped */
    uint64_t lmem_bar_size;         /* current BAR size */
    bool lmem_pad_on;

    QEMUTimer *timer;
    Notifier exit_notifier;
    bool exit_notifier_added;
    bool pkg_provider;      /* in fsc_pkg.providers */
    MCHPCIState *mch_alt;   /* bound as the MCH's x-alt-model */
    bool started;

    /* identity / logging (several instances per VM) */
    char *name;                     /* "<type>" or "<type>[<id>]" for messages */
    char *instance_id;              /* -device id=, else "<type>.<n>" */
    char *log_path;                 /* property log= */
    FILE *log_file;
    OnOffAuto isolate;              /* private copy of the .so (memfd) */
    int memfd;

    /* network (model exports fakegpu_net_receive) */
    NICConf nic_conf;
    NICState *nic;
    fsc_net_host net;
    QEMUBH *net_flush_bh;
    bool net_in_send;

    /* auxiliary interrupt lines: GSIs driven directly (ACPI Interrupt()) */
#define FSC_AUX_GSI_N 4
    uint32_t aux_gsi[FSC_AUX_GSI_N]; /* aux-gsi, aux-gsi1..3; UINT32_MAX = none */
    qemu_irq aux_irq[FSC_AUX_GSI_N];
    bool aux_irq_any;
    Notifier machine_done;
    bool machine_done_added;

    /* fixed-address MMIO windows outside any BAR (fakegpu_aux_mmio_*) */
    uint64_t aux_mmio_base;         /* property; UINT64_MAX = model's addresses */
    int aux_mmio_n;
    FscAuxMmio aux_mmio[FSC_AUX_MMIO_MAX];

    char *ctl_last;                 /* "ctl" property: last command + rc */
    /* record/replay: ctl commands travel through a replay-registered null
     * chardev (logged as CHAR_READ events, re-delivered on replay) */
    Chardev *ctl_chr;
    CharFrontend ctl_be;
    GString *ctl_buf;

    /* fixed legacy I/O ports outside any BAR (fakegpu_aux_io_*) */
    int aux_io_n;
    FscAuxIo aux_io[FSC_AUX_IO_MAX];

    /* GPE input line into the chipset GPE0 block (ICH9 / PIIX4) */
    uint32_t aux_gpe;               /* property aux-gpe; UINT32_MAX = none */
    ACPIREGS *gpe_ar;
    qemu_irq *gpe_sci;              /* the chipset's SCI line (read at use) */
    const char *gpe_chip;
    bool gpe_level;
};

struct FscPciModelState {
    PCIDevice parent_obj;
    FscModel core;
};

struct FscPlatformModelState {
    ISADevice parent_obj;
    FscModel core;
};

static FscModel *fsc_usb_core(Object *obj);

static FscModel *fsc_core(Object *obj)
{
    FscPciModelState *p = (FscPciModelState *)
        object_dynamic_cast(obj, TYPE_FSC_PCI_MODEL);
    FscPlatformModelState *q;

    if (p) {
        return &p->core;
    }
    q = (FscPlatformModelState *)object_dynamic_cast(obj,
                                                    TYPE_FSC_PLATFORM_MODEL);
    if (q) {
        return &q->core;
    }
    return fsc_usb_core(obj);
}

/* ---------------------------------------------------------------- host side */

static int fsc_host_dma_read(void *opaque, uint64_t addr, void *buf,
                             uint64_t len)
{
    FscModel *s = opaque;
    if (!s->pdev) {     /* platform device: plain system memory */
        return address_space_read(&address_space_memory, addr,
                                  MEMTXATTRS_UNSPECIFIED, buf, len) == MEMTX_OK
               ? 0 : -1;
    }
    return pci_dma_read(s->pdev, addr, buf, len) == MEMTX_OK ? 0 : -1;
}

static int fsc_host_dma_write(void *opaque, uint64_t addr, const void *buf,
                              uint64_t len)
{
    FscModel *s = opaque;
    if (!s->pdev) {
        return address_space_write(&address_space_memory, addr,
                                   MEMTXATTRS_UNSPECIFIED, buf, len) == MEMTX_OK
               ? 0 : -1;
    }
    return pci_dma_write(s->pdev, addr, buf, len) == MEMTX_OK ? 0 : -1;
}

static void fsc_host_irq_raise(void *opaque, int vector)
{
    FscModel *s = opaque;
    PCIDevice *pdev = s->pdev;
    bool locked = bql_locked();

    if (!pdev) {
        return;         /* platform device: use the aux GSI / GPE lines */
    }
    if (!locked) {
        /* Off-contract (model thread); keep QEMU state consistent anyway. */
        bql_lock();
    }
    if (msix_enabled(pdev)) {
        if (vector >= 0 && (unsigned)vector < s->caps.msix_vectors) {
            msix_notify(pdev, vector);
        }
    } else if (msi_enabled(pdev)) {
        if (vector >= 0 && (unsigned)vector < msi_nr_vectors_allocated(pdev)) {
            msi_notify(pdev, vector);
        }
    } else if (s->caps.intx_pin && !s->intx_level) {
        pci_set_irq(pdev, 1);
        pci_set_irq(pdev, 0);
    }
    if (!locked) {
        bql_unlock();
    }
}

static int fsc_host_irq_mode(void *opaque)
{
    PCIDevice *pdev = ((FscModel *)opaque)->pdev;

    if (!pdev) {
        return FSC_IRQ_NONE;
    }
    return msix_enabled(pdev) ? FSC_IRQ_MSIX :
           msi_enabled(pdev) ? FSC_IRQ_MSI : FSC_IRQ_INTX;
}

/* Level-triggered INTx.  The level is remembered while MSI/MSI-X is on
 * but only drives the pin when neither is enabled. */
static void fsc_host_irq_set_level(void *opaque, int level)
{
    FscModel *s = opaque;
    PCIDevice *pdev = s->pdev;

    s->intx_level = level != 0;
    if (!pdev || !s->caps.intx_pin) {
        return;
    }
    pci_set_irq(pdev, s->intx_level && !msix_enabled(pdev) &&
                      !msi_enabled(pdev));
}

static int fsc_host_msix_vector_masked(void *opaque, int vector)
{
    FscModel *s = opaque;
    PCIDevice *pdev = s->pdev;

    if (!pdev || !msix_present(pdev) || vector < 0 ||
        (unsigned)vector >= s->caps.msix_vectors) {
        return 1;
    }
    return msix_is_masked(pdev, vector);
}

static void fsc_host_log(void *opaque, int level, const char *msg)
{
    FscModel *s = opaque;
    FILE *f = s->log_file ? s->log_file : stderr;
    static const char *const lv[] = { "", "warning: ", "error: " };
    size_t n = msg ? strlen(msg) : 0;

    fprintf(f, "[%s] %s%s%s", s->instance_id,
            lv[level >= 0 && level <= 2 ? level : 0], msg ? msg : "",
            n && msg[n - 1] == '\n' ? "" : "\n");
    fflush(f);
}

/* ---- network ---- */

static int fsc_net_send(void *opaque, const void *frame, uint32_t len)
{
    FscModel *s = opaque;
    NetClientState *nc;

    if (!s->nic) {
        return 0;
    }
    nc = qemu_get_queue(s->nic);
    if (nc->link_down || !nc->peer || !len || len > 65536) {
        return 0;
    }
    /* a backend (slirp) may answer synchronously: fsc_nc_receive queues
     * while net_in_send is set, so the model is never re-entered */
    s->net_in_send = true;
    qemu_send_packet(nc, frame, len);
    s->net_in_send = false;
    /* deliver whatever the backend answered meanwhile (queued) */
    replay_bh_schedule_event(s->net_flush_bh);
    return 1;
}

static void fsc_net_flush_bh(void *opaque)
{
    FscModel *s = opaque;

    if (s->nic) {
        qemu_flush_queued_packets(qemu_get_queue(s->nic));
    }
}

/* deferred: the flush redelivers synchronously, never inside a model call */
static void fsc_net_rx_ready(void *opaque)
{
    FscModel *s = opaque;

    if (s->net_flush_bh) {
        replay_bh_schedule_event(s->net_flush_bh);
    }
}

static int fsc_net_link_up(void *opaque)
{
    FscModel *s = opaque;

    return s->nic && !qemu_get_queue(s->nic)->link_down;
}

static bool fsc_nc_can_receive(NetClientState *nc)
{
    FscModel *s = qemu_get_nic_opaque(nc);

    if (!s->m || !s->started || s->net_in_send) {
        return false;
    }
    return !s->api.net_can_receive || s->api.net_can_receive(s->m);
}

static ssize_t fsc_nc_receive(NetClientState *nc, const uint8_t *buf,
                              size_t size)
{
    FscModel *s = qemu_get_nic_opaque(nc);
    int r;

    if (!s->m || !s->started || s->net_in_send) {
        /* queued; flushed by the BH (after send) or at start */
        if (s->net_flush_bh && s->started) {
            replay_bh_schedule_event(s->net_flush_bh);
        }
        return 0;
    }
    r = s->api.net_receive(s->m, buf, size);
    return r == 0 ? 0 : (ssize_t)size;  /* <0: error, dropped */
}

static void fsc_nc_link_status_changed(NetClientState *nc)
{
    FscModel *s = qemu_get_nic_opaque(nc);

    if (s->m && s->api.net_link_changed) {
        s->api.net_link_changed(s->m, !nc->link_down);
    }
}

static NetClientInfo fsc_net_info = {
    .type = NET_CLIENT_DRIVER_NIC,
    .size = sizeof(NICState),
    .can_receive = fsc_nc_can_receive,
    .receive = fsc_nc_receive,
    .link_status_changed = fsc_nc_link_status_changed,
};

static bool fsc_net_init(FscModel *s, Error **errp)
{
    DeviceState *dev = s->dev;

    if (!s->api.net_receive) {
        if (s->nic_conf.peers.ncs[0]) {
            FSC_ERR(errp, s, "netdev= given but model %s is not a NIC (no "
                    "fakegpu_net_receive export)", s->model_path);
            return false;
        }
        return true;
    }
    qemu_macaddr_default_if_unset(&s->nic_conf.macaddr);
    s->nic = qemu_new_nic(&fsc_net_info, &s->nic_conf, FSC_TN(s), dev->id,
                          &dev->mem_reentrancy_guard, s);
    qemu_format_nic_info_str(qemu_get_queue(s->nic), s->nic_conf.macaddr.a);
    s->net_flush_bh = qemu_bh_new_guarded(fsc_net_flush_bh, s,
                                          &dev->mem_reentrancy_guard);
    s->net.size = sizeof(s->net);
    s->net.opaque = s;
    s->net.send = fsc_net_send;
    s->net.rx_ready = fsc_net_rx_ready;
    s->net.link_up = fsc_net_link_up;
    memcpy(s->net.mac, s->nic_conf.macaddr.a, 6);
    s->net.has_backend = s->nic_conf.peers.ncs[0] != NULL;
    if (s->api.net_attach) {
        s->api.net_attach(s->m, &s->net);
    }
    FSC_INFO(s, "NIC %s, mac %02x:%02x:%02x:%02x:%02x:%02x, backend %s",
             qemu_get_queue(s->nic)->name, s->net.mac[0], s->net.mac[1],
             s->net.mac[2], s->net.mac[3], s->net.mac[4], s->net.mac[5],
             s->net.has_backend ? s->nic_conf.peers.ncs[0]->name : "none");
    return true;
}

/* ---- auxiliary GSI (e.g. an I2C-HID child's ACPI Interrupt()) ---- */

static void fsc_host_aux_irq_set_level(void *opaque, int line, int level)
{
    FscModel *s = opaque;

    if (line >= 0 && line < FSC_AUX_GSI_N && s->aux_irq[line]) {
        qemu_set_irq(s->aux_irq[line], level != 0);
    }
}

/*
 * Which GSI does PCI device d's INTx pin (1..4) reach?  Walks the bridges'
 * swizzles to the root bus like pci_change_irq_level().  Only q35 (ICH9:
 * PIRQ A-H = GSI 16-23 in APIC mode) can reach GSIs >= 16; on pc/i440fx the
 * PIIX PIRQs go to ISA IRQs < 16.  -1 = cannot reach a GSI >= 16.
 */
static int fsc_pci_intx_gsi(PCIDevice *d, int pin, bool ich9)
{
    int irq = pin - 1;

    if (!ich9) {
        return -1;
    }
    for (;;) {
        PCIBus *bus = pci_get_bus(d);

        if (!bus || !bus->map_irq) {
            return -1;
        }
        irq = bus->map_irq(d, irq);
        if (bus->set_irq) {
            return 16 + irq;            /* root bus: irq is the PIRQ */
        }
        d = bus->parent_dev;
        if (!d) {
            return -1;
        }
    }
}

typedef struct FscGsiCheck {
    FscModel *self;
    uint32_t gsi;
    bool ich9;
    GString *users;
} FscGsiCheck;

static void fsc_aux_gsi_line_name(char *buf, size_t n, int line)
{
    if (line) {
        snprintf(buf, n, "aux-gsi%d", line);
    } else {
        snprintf(buf, n, "aux-gsi");
    }
}

static int fsc_gsi_check_one(Object *obj, void *opaque)
{
    FscGsiCheck *c = opaque;
    PCIDevice *d = (PCIDevice *)object_dynamic_cast(obj, TYPE_PCI_DEVICE);
    FscModel *o = fsc_core(obj);
    int pin;

    if (o && o != c->self && o->dev && o->dev->realized) {
        for (int i = 0; i < FSC_AUX_GSI_N; i++) {
            if (o->aux_gsi[i] == c->gsi) {
                char nm[16];

                fsc_aux_gsi_line_name(nm, sizeof(nm), i);
                g_string_append_printf(c->users, " %s (%s)", FSC_TN(o), nm);
            }
        }
    }
    if (!d || !DEVICE(d)->realized) {
        return 0;
    }
    pin = pci_get_byte(d->config + PCI_INTERRUPT_PIN);
    if (pin >= 1 && pin <= 4 &&
        fsc_pci_intx_gsi(d, pin, c->ich9) == (int)c->gsi) {
        g_string_append_printf(c->users, " %02x:%02x.%x %s (INT%c#)",
                               pci_dev_bus_num(d), PCI_SLOT(d->devfn),
                               PCI_FUNC(d->devfn),
                               object_get_typename(obj), 'A' + pin - 1);
    }
    return 0;
}

/* NULL if gsi is used by nothing else (another fsc device's aux line or a
 * PCI INTx route), else a description of users */
static char *fsc_aux_gsi_users(FscModel *s, uint32_t gsi)
{
    FscGsiCheck c = {
        .self = s,
        .gsi = gsi,
        .ich9 = object_resolve_path_type("", "ICH9-LPC", NULL) != NULL,
        .users = g_string_new(NULL),
    };

    object_child_foreach_recursive(object_get_root(), fsc_gsi_check_one, &c);
    if (!c.users->len) {
        g_string_free(c.users, true);
        return NULL;
    }
    return g_string_free(c.users, false);
}

/* ---- auxiliary fixed MMIO windows (e.g. PCH GPIO communities) ---- */

static uint64_t fsc_aux_mmio_read(void *opaque, hwaddr addr, unsigned size)
{
    FscAuxMmio *w = opaque;
    uint32_t v = 0;

    if (w->s->m) {
        w->s->api.aux_mmio_read(w->s->m, w->index, addr, &v, size);
    }
    return v;
}

static void fsc_aux_mmio_write(void *opaque, hwaddr addr, uint64_t val,
                               unsigned size)
{
    FscAuxMmio *w = opaque;
    uint32_t v = val;

    if (w->s->m) {
        w->s->api.aux_mmio_write(w->s->m, w->index, addr, &v, size);
    }
}

static const MemoryRegionOps fsc_aux_mmio_ops = {
    .read = fsc_aux_mmio_read,
    .write = fsc_aux_mmio_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 4 },
    .impl = { .min_access_size = 1, .max_access_size = 4 },
};

typedef struct FscOverlap {
    uint64_t start, end;            /* [start, end) */
    GString *what;
} FscOverlap;

static bool fsc_overlap_cb(Int128 start, Int128 len, const MemoryRegion *mr,
                           hwaddr offset_in_region, void *opaque)
{
    FscOverlap *o = opaque;
    uint64_t a = int128_get64(start);
    uint64_t e = a + int128_get64(len);

    /* the I/O space root is itself an ops region (unassigned ports) */
    if (mr == get_system_io()) {
        return false;
    }
    if (a < o->end && e > o->start) {
        g_string_append_printf(o->what, " [0x%" PRIx64 "-0x%" PRIx64 "] %s",
                               MAX(a, o->start), MIN(e, o->end) - 1,
                               memory_region_name(mr));
    }
    return false;
}

typedef struct FscFixedRegion {
    uint64_t base, size;
    const char *name;
} FscFixedRegion;

static const FscFixedRegion fsc_fw_enabled_regions[] = {
    { 0xfed1c000, 0x4000, "q35 RCBA (mapped when firmware sets RCBA.EN)" },
};

/*
 * What else decodes the windows' addresses?  The windows are switched off,
 * then the system-memory flat view is searched: any leaf region there (RAM,
 * IOAPIC, HPET, LAPIC/MSI, q35 RCBA, TPM, IOMMU, a PCI BAR, another aux
 * window) is a conflict.  Returns NULL when free.
 */
static char *fsc_aux_mmio_conflicts(FscModel *s)
{
    GString *what = g_string_new(NULL);
    FlatView *fv;

    memory_region_transaction_begin();
    for (int i = 0; i < s->aux_mmio_n; i++) {
        memory_region_set_enabled(&s->aux_mmio[i].mr, false);
    }
    memory_region_transaction_commit();
    RCU_READ_LOCK_GUARD();
    fv = address_space_to_flatview(&address_space_memory);
    for (int i = 0; i < s->aux_mmio_n; i++) {
        FscOverlap o = {
            .start = s->aux_mmio[i].gpa,
            .end = s->aux_mmio[i].gpa + s->aux_mmio[i].size,
            .what = g_string_new(NULL),
        };

        flatview_for_each_range(fv, fsc_overlap_cb, &o);
        /* decoded only once firmware enables them: not in the map yet */
        for (int k = 0; k < ARRAY_SIZE(fsc_fw_enabled_regions); k++) {
            const FscFixedRegion *f = &fsc_fw_enabled_regions[k];

            if (o.start < f->base + f->size && o.end > f->base) {
                g_string_append_printf(o.what, " [0x%" PRIx64 "-0x%" PRIx64
                                       "] %s", f->base, f->base + f->size - 1,
                                       f->name);
            }
        }
        if (o.what->len) {
            g_string_append_printf(what, "\n  window %d [0x%" PRIx64 ", 0x%"
                                   PRIx64 "):%s", i, o.start, o.end,
                                   o.what->str);
        }
        g_string_free(o.what, true);
    }
    memory_region_transaction_begin();
    for (int i = 0; i < s->aux_mmio_n; i++) {
        memory_region_set_enabled(&s->aux_mmio[i].mr, true);
    }
    memory_region_transaction_commit();
    if (!what->len) {
        g_string_free(what, true);
        return NULL;
    }
    return g_string_free(what, false);
}

/* firmware (SeaBIOS: up to 0xfec00000, OVMF: 0xfc000000) assigns 32-bit
 * BARs in [end of low RAM, 0xfec00000): not visible yet at machine-done */
static uint64_t fsc_pci_hole_start(void)
{
    X86MachineState *x86ms = (X86MachineState *)
        object_dynamic_cast(qdev_get_machine(), TYPE_X86_MACHINE);

    return x86ms ? x86ms->below_4g_mem_size : 0;
}

static bool fsc_in_pci_hole(uint64_t gpa, uint64_t size)
{
    uint64_t start = fsc_pci_hole_start();

    return start && gpa < 0xfec00000ull && gpa + size > start;
}

static bool fsc_aux_mmio_init(FscModel *s, Error **errp)
{
    uint64_t first = 0;
    g_autofree char *conflicts = NULL;
    int n;

    if (!s->api.aux_mmio_count) {
        return true;
    }
    if (!s->api.aux_mmio_info || !s->api.aux_mmio_read ||
        !s->api.aux_mmio_write) {
        FSC_ERR(errp, s, "fakegpu_aux_mmio_count exported without "
                "_info/_read/_write");
        return false;
    }
    n = s->api.aux_mmio_count(s->m);
    if (n < 0 || n > FSC_AUX_MMIO_MAX) {
        FSC_ERR(errp, s, "fakegpu_aux_mmio_count = %d (max %d)", n,
                FSC_AUX_MMIO_MAX);
        return false;
    }
    for (int i = 0; i < n; i++) {
        FscAuxMmio *w = &s->aux_mmio[i];
        g_autofree char *name = g_strdup_printf("%s.aux-mmio%d",
                                                s->instance_id, i);

        s->api.aux_mmio_info(s->m, i, &w->gpa, &w->size);
        if (i == 0) {
            first = w->gpa;
        }
        if (s->aux_mmio_base != UINT64_MAX) {
            w->gpa = s->aux_mmio_base + (w->gpa - first);
        }
        if (!w->size || (w->gpa & 3) || w->gpa + w->size < w->gpa ||
            w->gpa + w->size > 4 * GiB) {
            FSC_ERR(errp, s, "aux MMIO window %d [0x%" PRIx64 " +0x%" PRIx64
                    "] invalid (must be non-empty, below 4 GiB)", i, w->gpa,
                    w->size);
            return false;
        }
        if (fsc_in_pci_hole(w->gpa, w->size)) {
            FSC_ERR(errp, s, "aux MMIO window %d [0x%" PRIx64 " +0x%" PRIx64
                    "] lies in the 32-bit PCI hole [0x%" PRIx64 ", 0xfec00000)"
                    ", where firmware places BARs; use 0xfec00000-0xffffffff "
                    "(outside the fixed devices)", i, w->gpa, w->size,
                    fsc_pci_hole_start());
            return false;
        }
        w->s = s;
        w->index = i;
        memory_region_init_io(&w->mr, OBJECT(s->dev), &fsc_aux_mmio_ops, w, name,
                              w->size);
        s->aux_mmio_n = i + 1;
    }
    if (!n) {
        return true;
    }
    /* above the PCI address space (-1) and the pci-hole alias (0) */
    memory_region_transaction_begin();
    for (int i = 0; i < n; i++) {
        memory_region_add_subregion_overlap(get_system_memory(),
                                            s->aux_mmio[i].gpa,
                                            &s->aux_mmio[i].mr, 1);
        s->aux_mmio[i].mapped = true;
    }
    memory_region_transaction_commit();
    conflicts = fsc_aux_mmio_conflicts(s);
    if (conflicts) {
        FSC_ERR(errp, s, "aux MMIO windows overlap other regions:%s",
                conflicts);
        return false;
    }
    for (int i = 0; i < n; i++) {
        FSC_INFO(s, "aux MMIO window %d: [0x%" PRIx64 ", 0x%" PRIx64 ")%s", i,
                 s->aux_mmio[i].gpa, s->aux_mmio[i].gpa + s->aux_mmio[i].size,
                 s->aux_mmio_base != UINT64_MAX ? " (aux-mmio-base)" : "");
    }
    return true;
}

static void fsc_aux_mmio_unmap(FscModel *s)
{
    for (int i = 0; i < s->aux_mmio_n; i++) {
        if (s->aux_mmio[i].mapped) {
            memory_region_del_subregion(get_system_memory(),
                                        &s->aux_mmio[i].mr);
            s->aux_mmio[i].mapped = false;
        }
    }
}

static char *fsc_aux_io_conflicts(FscModel *s);
static bool fsc_ctl_replay_init(FscModel *s, Error **errp);

/* all devices exist now: a conflict found here is fatal */
static void fsc_machine_done(Notifier *n, void *data)
{
    FscModel *s = container_of(n, FscModel, machine_done);
    g_autofree char *mmio = s->aux_mmio_n ? fsc_aux_mmio_conflicts(s) : NULL;
    g_autofree char *io = s->aux_io_n ? fsc_aux_io_conflicts(s) : NULL;

    if (io) {
        error_report("%s: aux I/O windows overlap other I/O regions:%s",
                     FSC_TN(s), io);
        exit(1);
    }
    if (mmio) {
        error_report("%s: aux MMIO windows overlap other regions:%s",
                     FSC_TN(s), mmio);
        exit(1);
    }
    for (int i = 0; i < FSC_AUX_GSI_N; i++) {
        g_autofree char *users = s->aux_irq[i] ?
            fsc_aux_gsi_users(s, s->aux_gsi[i]) : NULL;

        if (users) {
            char nm[16];

            fsc_aux_gsi_line_name(nm, sizeof(nm), i);
            error_report("%s: %s %u is also wired to:%s -- an exclusive "
                         "level interrupt needs a free GSI (pc: 16-23; q35: "
                         "see README)", FSC_TN(s), nm, s->aux_gsi[i], users);
            exit(1);
        }
    }
}

static bool fsc_aux_init(FscModel *s, Error **errp)
{
    X86MachineState *x86ms;

    for (int i = 0; i < FSC_AUX_GSI_N; i++) {
        g_autofree char *users = NULL;
        char nm[16];

        if (s->aux_gsi[i] == UINT32_MAX) {
            continue;
        }
        fsc_aux_gsi_line_name(nm, sizeof(nm), i);
        x86ms = (X86MachineState *)object_dynamic_cast(qdev_get_machine(),
                                                       TYPE_X86_MACHINE);
        if (!x86ms || !x86ms->gsi) {
            FSC_ERR(errp, s, "%s needs an x86 machine with an IOAPIC", nm);
            return false;
        }
        if (s->aux_gsi[i] < 16 || s->aux_gsi[i] >= IOAPIC_NUM_PINS) {
            FSC_ERR(errp, s, "%s %u out of range: 16..%d (0-15 are ISA "
                    "IRQs)", nm, s->aux_gsi[i], IOAPIC_NUM_PINS - 1);
            return false;
        }
        for (int j = 0; j < i; j++) {
            if (s->aux_gsi[j] == s->aux_gsi[i]) {
                FSC_ERR(errp, s, "%s %u: same GSI as another aux line of "
                        "this device", nm, s->aux_gsi[i]);
                return false;
            }
        }
        users = fsc_aux_gsi_users(s, s->aux_gsi[i]);
        if (users) {
            FSC_ERR(errp, s, "%s %u is already wired to:%s", nm,
                    s->aux_gsi[i], users);
            return false;
        }
        s->aux_irq[i] = x86ms->gsi[s->aux_gsi[i]];
        s->aux_irq_any = true;
        FSC_INFO(s, "aux interrupt line %d -> GSI %u", i, s->aux_gsi[i]);
    }
    return true;
}

/* ---- auxiliary fixed I/O ports (e.g. an ACPI EC at 0x62/0x66) ---- */

static uint64_t fsc_aux_io_read(void *opaque, hwaddr addr, unsigned size)
{
    FscAuxIo *w = opaque;
    uint32_t v = 0;

    if (w->s->m) {
        w->s->api.aux_io_read(w->s->m, w->index, addr, &v, size);
    }
    return v;
}

static void fsc_aux_io_write(void *opaque, hwaddr addr, uint64_t val,
                             unsigned size)
{
    FscAuxIo *w = opaque;
    uint32_t v = val;

    if (w->s->m) {
        w->s->api.aux_io_write(w->s->m, w->index, addr, &v, size);
    }
}

static const MemoryRegionOps fsc_aux_io_ops = {
    .read = fsc_aux_io_read,
    .write = fsc_aux_io_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 4, .unaligned = true },
    .impl = { .min_access_size = 1, .max_access_size = 4, .unaligned = true },
};

/* What else decodes the windows' ports?  As fsc_aux_mmio_conflicts, on the
 * I/O address space.  NULL when free. */
static char *fsc_aux_io_conflicts(FscModel *s)
{
    GString *what = g_string_new(NULL);
    FlatView *fv;

    memory_region_transaction_begin();
    for (int i = 0; i < s->aux_io_n; i++) {
        memory_region_set_enabled(&s->aux_io[i].mr, false);
    }
    memory_region_transaction_commit();
    RCU_READ_LOCK_GUARD();
    fv = address_space_to_flatview(&address_space_io);
    for (int i = 0; i < s->aux_io_n; i++) {
        FscOverlap o = {
            .start = s->aux_io[i].port,
            .end = s->aux_io[i].port + s->aux_io[i].size,
            .what = g_string_new(NULL),
        };

        flatview_for_each_range(fv, fsc_overlap_cb, &o);
        if (o.what->len) {
            g_string_append_printf(what, "\n  I/O window %d [0x%" PRIx64
                                   ", 0x%" PRIx64 "):%s", i, o.start, o.end,
                                   o.what->str);
        }
        g_string_free(o.what, true);
    }
    memory_region_transaction_begin();
    for (int i = 0; i < s->aux_io_n; i++) {
        memory_region_set_enabled(&s->aux_io[i].mr, true);
    }
    memory_region_transaction_commit();
    if (!what->len) {
        g_string_free(what, true);
        return NULL;
    }
    return g_string_free(what, false);
}

static bool fsc_aux_io_init(FscModel *s, Error **errp)
{
    g_autofree char *conflicts = NULL;
    int n;

    if (!s->api.aux_io_count) {
        return true;
    }
    if (!s->api.aux_io_info || !s->api.aux_io_read || !s->api.aux_io_write) {
        FSC_ERR(errp, s, "fakegpu_aux_io_count exported without "
                "_info/_read/_write");
        return false;
    }
    n = s->api.aux_io_count(s->m);
    if (n < 0 || n > FSC_AUX_IO_MAX) {
        FSC_ERR(errp, s, "fakegpu_aux_io_count = %d (max %d)", n,
                FSC_AUX_IO_MAX);
        return false;
    }
    for (int i = 0; i < n; i++) {
        FscAuxIo *w = &s->aux_io[i];
        g_autofree char *name = g_strdup_printf("%s.aux-io%d",
                                                s->instance_id, i);

        s->api.aux_io_info(s->m, i, &w->port, &w->size);
        if (!w->size || w->size > 256 || (uint32_t)w->port + w->size > 0x10000) {
            FSC_ERR(errp, s, "aux I/O window %d [0x%x +0x%x] invalid (size "
                    "1..256, below 0x10000)", i, w->port, w->size);
            return false;
        }
        w->s = s;
        w->index = i;
        memory_region_init_io(&w->mr, OBJECT(s->dev), &fsc_aux_io_ops, w,
                              name, w->size);
        s->aux_io_n = i + 1;
    }
    if (!n) {
        return true;
    }
    memory_region_transaction_begin();
    for (int i = 0; i < n; i++) {
        memory_region_add_subregion_overlap(get_system_io(),
                                            s->aux_io[i].port,
                                            &s->aux_io[i].mr, 1);
        s->aux_io[i].mapped = true;
    }
    memory_region_transaction_commit();
    conflicts = fsc_aux_io_conflicts(s);
    if (conflicts) {
        FSC_ERR(errp, s, "aux I/O windows overlap other I/O regions:%s",
                conflicts);
        return false;
    }
    for (int i = 0; i < n; i++) {
        FSC_INFO(s, "aux I/O window %d: ports [0x%x, 0x%x)", i,
                 s->aux_io[i].port, s->aux_io[i].port + s->aux_io[i].size);
    }
    return true;
}

static void fsc_aux_io_unmap(FscModel *s)
{
    for (int i = 0; i < s->aux_io_n; i++) {
        if (s->aux_io[i].mapped) {
            memory_region_del_subregion(get_system_io(), &s->aux_io[i].mr);
            s->aux_io[i].mapped = false;
        }
    }
}

/* ---- GPE input line into the chipset GPE0 block ---- */

typedef struct FscGpeCheck {
    FscModel *self;
    GString *users;
} FscGpeCheck;

static int fsc_gpe_check_one(Object *obj, void *opaque)
{
    FscGpeCheck *c = opaque;
    FscModel *o = fsc_core(obj);

    if (o && o != c->self && o->dev && o->dev->realized && o->gpe_ar &&
        o->aux_gpe == c->self->aux_gpe) {
        g_string_append_printf(c->users, " %s", FSC_TN(o));
    }
    return 0;
}

static bool fsc_gpe_init(FscModel *s, Error **errp)
{
    Object *o;
    FscGpeCheck c = { .self = s };
    unsigned bits;

    if (s->aux_gpe == UINT32_MAX) {
        return true;
    }
    if ((o = object_resolve_path_type("", TYPE_ICH9_LPC_DEVICE, NULL))) {
        ICH9LPCState *lpc = ICH9_LPC_DEVICE(o);

        s->gpe_ar = &lpc->pm.acpi_regs;
        s->gpe_sci = &lpc->pm.irq;
        s->gpe_chip = "ich9";
    } else if ((o = object_resolve_path_type("", TYPE_PIIX4_PM, NULL))) {
        PIIX4PMState *pm = PIIX4_PM(o);

        s->gpe_ar = &pm->ar;
        s->gpe_sci = &pm->irq;
        s->gpe_chip = "piix4";
    } else {
        FSC_ERR(errp, s, "aux-gpe needs an ICH9 (q35) or PIIX4 (pc) ACPI "
                "GPE0 block (is ACPI on?)");
        return false;
    }
    bits = s->gpe_ar->gpe.len / 2 * 8;
    if (s->aux_gpe >= bits) {
        FSC_ERR(errp, s, "aux-gpe %u beyond the %s GPE0 block (0..%u)",
                s->aux_gpe, s->gpe_chip, bits - 1);
        s->gpe_ar = NULL;
        return false;
    }
    if (s->aux_gpe >= 1 && s->aux_gpe <= 6) {
        static const char *const own[] = { "", "PCI hotplug", "CPU hotplug",
            "memory hotplug", "NVDIMM", "vmgenid", "power-down" };

        FSC_ERR(errp, s, "aux-gpe %u is QEMU's own GPE (%s); QEMU uses "
                "GPE 1-6", s->aux_gpe, own[s->aux_gpe]);
        s->gpe_ar = NULL;
        return false;
    }
    c.users = g_string_new(NULL);
    object_child_foreach_recursive(object_get_root(), fsc_gpe_check_one, &c);
    if (c.users->len) {
        FSC_ERR(errp, s, "aux-gpe %u is already used by:%s", s->aux_gpe,
                c.users->str);
        g_string_free(c.users, true);
        s->gpe_ar = NULL;
        return false;
    }
    g_string_free(c.users, true);
    FSC_INFO(s, "aux gpe line 0 -> GPE0 bit %u (%s)", s->aux_gpe, s->gpe_chip);
    return true;
}

/* ------------------------------------------------- local memory (draft 9)
 *
 * The LMEM backing is one RAM region owned by the device (RAM_NORESERVE:
 * host pages are committed on first touch).  The LMEM BAR is a container:
 * an alias of LMEM[0, min(bar, lmem)) plus, when the BAR is larger than
 * LMEM, an all-ones pad.  Resizable BAR: the model's config image holds the
 * REBAR header; the host owns CAP (+4) and CTRL (+8) (fsc_qemu_owned).
 */
static void fsc_host_lmem_discard(void *opaque, uint64_t off, uint64_t len)
{
    FscModel *s = opaque;

    if (!s->lmem_on || off >= s->lmem.lmem_size || !len) {
        return;
    }
    len = MIN(len, s->lmem.lmem_size - off);
    if (ram_block_discard_range(s->lmem_ram.ram_block, off, len) < 0) {
        memset(s->lmem_ptr + off, 0, len);     /* e.g. discard disabled */
    }
}

static uint64_t fsc_lmem_pad_read(void *opaque, hwaddr addr, unsigned size)
{
    return ~0ull;
}

static void fsc_lmem_pad_write(void *opaque, hwaddr addr, uint64_t v,
                               unsigned size)
{
}

static const MemoryRegionOps fsc_lmem_pad_ops = {
    .read = fsc_lmem_pad_read,
    .write = fsc_lmem_pad_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 8, .unaligned = true },
    .impl = { .min_access_size = 1, .max_access_size = 8 },
};

/* (re)build the container contents for s->lmem_bar_size */
static void fsc_lmem_bar_layout(FscModel *s)
{
    uint64_t bar = s->lmem_bar_size;
    uint64_t win = MIN(bar, s->lmem.lmem_size);

    memory_region_transaction_begin();
    if (memory_region_is_mapped(&s->lmem_alias)) {
        memory_region_del_subregion(&s->lmem_bar, &s->lmem_alias);
        object_unparent(OBJECT(&s->lmem_alias));
    }
    if (s->lmem_pad_on) {
        memory_region_del_subregion(&s->lmem_bar, &s->lmem_pad);
        object_unparent(OBJECT(&s->lmem_pad));
        s->lmem_pad_on = false;
    }
    memory_region_set_size(&s->lmem_bar, bar);
    memory_region_init_alias(&s->lmem_alias, OBJECT(s->dev), "fsc-lmem-window",
                             &s->lmem_ram, 0, win);
    memory_region_add_subregion(&s->lmem_bar, 0, &s->lmem_alias);
    if (bar > win) {
        memory_region_init_io(&s->lmem_pad, OBJECT(s->dev), &fsc_lmem_pad_ops,
                              s, "fsc-lmem-pad", bar - win);
        memory_region_add_subregion(&s->lmem_bar, win, &s->lmem_pad);
        s->lmem_pad_on = true;
    }
    memory_region_transaction_commit();
}

static int fsc_rebar_index(uint64_t size)   /* size = 2^(n+20) -> n */
{
    return ctz64(size) - 20;
}

/* Query the model and allocate the backing (before the BAR loop). */
static bool fsc_lmem_init(FscModel *s, Error **errp)
{
    fakegpu_lmem_desc *d = &s->lmem;
    PCIDevice *pdev = s->pdev;

    memset(d, 0, sizeof *d);
    d->size = sizeof *d;
    if (!s->api.lmem_info || s->api.lmem_info(s->m, d) != 1) {
        return true;
    }
    if (!s->api.lmem_attach) {
        FSC_ERR(errp, s, "fakegpu_lmem_info without fakegpu_lmem_attach");
        return false;
    }
    if (d->bar >= PCI_ROM_SLOT - 1 || !d->lmem_size ||
        (d->lmem_size & 0xffff) || d->bar_size < (1ull << 20) ||
        (d->bar_size & (d->bar_size - 1)) || fsc_rebar_index(d->bar_size) > 43) {
        FSC_ERR(errp, s, "fakegpu_lmem_info: bad bar %u / lmem 0x%" PRIx64
                   " / bar_size 0x%" PRIx64, d->bar, d->lmem_size, d->bar_size);
        return false;
    }
    if (d->rebar_sizes) {
        if (!pci_is_express(pdev)) {
            FSC_ERR(errp, s, "Resizable BAR needs a PCIe function (express=on, "
                       "or a PCIe bus)");
            return false;
        }
        if (d->rebar_off < PCI_CONFIG_SPACE_SIZE || (d->rebar_off & 3) ||
            d->rebar_off + 12 > PCIE_CONFIG_SPACE_SIZE ||
            !(d->rebar_sizes & (1ull << fsc_rebar_index(d->bar_size))) ||
            (d->rebar_sizes >> 44)) {
            FSC_ERR(errp, s, "fakegpu_lmem_info: bad REBAR off 0x%x / sizes "
                       "0x%" PRIx64 " (reset size must be one of them)",
                       d->rebar_off, d->rebar_sizes);
            return false;
        }
    }
    memory_region_init_ram_flags_nomigrate(&s->lmem_ram, OBJECT(s->dev),
                                           "fsc-lmem", d->lmem_size,
                                           RAM_NORESERVE, errp);
    if (*errp) {
        return false;
    }
    vmstate_register_ram(&s->lmem_ram, s->dev);
    s->lmem_ptr = memory_region_get_ram_ptr(&s->lmem_ram);
    s->lmem_on = true;
    s->api.lmem_attach(s->m, s->lmem_ptr, d->lmem_size);
    FSC_INFO(s, "local memory: %" PRIu64 " MiB (sparse), BAR%u %" PRIu64
                " MiB%s", d->lmem_size >> 20, d->bar, d->bar_size >> 20,
             d->rebar_sizes ? ", resizable" : "");
    return true;
}

/* Register the LMEM BAR and the REBAR registers (after the BAR loop). */
static void fsc_lmem_register(FscModel *s)
{
    PCIDevice *pdev = s->pdev;
    fakegpu_lmem_desc *d = &s->lmem;

    s->lmem_bar_size = d->bar_size;
    memory_region_init(&s->lmem_bar, OBJECT(s->dev), "fsc-lmem-bar",
                       d->bar_size);
    fsc_lmem_bar_layout(s);
    pci_register_bar(pdev, d->bar, PCI_BASE_ADDRESS_SPACE_MEMORY |
                     PCI_BASE_ADDRESS_MEM_TYPE_64 | PCI_BASE_ADDRESS_MEM_PREFETCH,
                     &s->lmem_bar);
    if (d->rebar_sizes) {
        uint32_t off = d->rebar_off;
        uint32_t cap = (uint32_t)(d->rebar_sizes << 4);
        uint32_t ctrl = d->bar | (1 << PCI_REBAR_CTRL_NBAR_SHIFT) |
                        (fsc_rebar_index(d->bar_size) << PCI_REBAR_CTRL_BAR_SHIFT);

        pci_set_long(pdev->config + off + PCI_REBAR_CAP, cap);
        pci_set_long(pdev->config + off + PCI_REBAR_CTRL, ctrl);
        pci_set_long(pdev->wmask + off + PCI_REBAR_CAP, 0);
        pci_set_long(pdev->wmask + off + PCI_REBAR_CTRL, PCI_REBAR_CTRL_BAR_SIZE);
        if (d->rebar_sizes >> 28) {     /* sizes > 128 TiB: CTRL bits 31:16 */
            pci_set_word(pdev->config + off + PCI_REBAR_CTRL + 2,
                         (uint16_t)(d->rebar_sizes >> 28));
        }
    }
}

static bool fsc_rebar_owned(FscModel *s, uint32_t off)
{
    return s->lmem_on && s->lmem.rebar_sizes &&
           off >= s->lmem.rebar_off + PCI_REBAR_CAP &&
           off < s->lmem.rebar_off + PCI_REBAR_CTRL + 4;
}

static void fsc_lmem_set_bar_size(FscModel *s, uint64_t size)
{
    PCIDevice *pdev = s->pdev;
    uint32_t bar_off = PCI_BASE_ADDRESS_0 + 4 * s->lmem.bar;
    PCIIORegion *r = &pdev->io_regions[s->lmem.bar];

    /* clear the address: pci_default_write_config unmaps the old window */
    pci_default_write_config(pdev, bar_off, r->type, 4);
    pci_default_write_config(pdev, bar_off + 4, 0, 4);
    r->size = size;
    pci_set_quad(pdev->wmask + bar_off, ~(size - 1));
    s->lmem_bar_size = size;
    fsc_lmem_bar_layout(s);
}

/* device reset: REBAR CTRL and the BAR go back to the reset size */
static void fsc_lmem_reset(FscModel *s)
{
    uint32_t off = s->lmem.rebar_off + PCI_REBAR_CTRL;

    if (!s->lmem_on || !s->lmem.rebar_sizes) {
        return;
    }
    pci_set_long(s->pdev->config + off,
                 (pci_get_long(s->pdev->config + off) & ~PCI_REBAR_CTRL_BAR_SIZE) |
                 (fsc_rebar_index(s->lmem.bar_size) << PCI_REBAR_CTRL_BAR_SHIFT));
    if (s->lmem_bar_size != s->lmem.bar_size) {
        fsc_lmem_set_bar_size(s, s->lmem.bar_size);
    }
}

/*
 * CTRL written (pci_default_write_config already stored the size field):
 * resize like hardware -- the BAR loses its address (the guest reassigns
 * it, Linux's pci_resize_resource does with decode off) and its sizing mask
 * follows the new size.  Unsupported sizes are ignored.
 */
static void fsc_rebar_ctrl_written(FscModel *s, uint32_t old_ctrl)
{
    PCIDevice *pdev = s->pdev;
    uint32_t off = s->lmem.rebar_off + PCI_REBAR_CTRL;
    uint32_t ctrl = pci_get_long(pdev->config + off);
    int n = (ctrl & PCI_REBAR_CTRL_BAR_SIZE) >> PCI_REBAR_CTRL_BAR_SHIFT;
    uint64_t size = 1ull << (n + 20);

    if (!(s->lmem.rebar_sizes & (1ull << n))) {
        pci_set_long(pdev->config + off, old_ctrl);
        FSC_WARN(s, "REBAR: unsupported BAR%u size 0x%" PRIx64 " ignored",
                 s->lmem.bar, size);
        return;
    }
    if (size != s->lmem_bar_size) {
        fsc_lmem_set_bar_size(s, size);
        FSC_INFO(s, "REBAR: BAR%u resized to %" PRIu64 " MiB (address cleared)",
                 s->lmem.bar, size >> 20);
        if (s->m && s->api.lmem_bar_resized) {
            s->api.lmem_bar_resized(s->m, s->lmem.bar, size);
        }
    }
}

static void fsc_host_gpe_set_level(void *opaque, int line, int level)
{
    FscModel *s = opaque;

    if (line != 0 || !s->gpe_ar) {
        return;
    }
    s->gpe_level = level != 0;
    acpi_gpe_set_input(s->gpe_ar, *s->gpe_sci, s->aux_gpe, s->gpe_level);
}

static int64_t fsc_host_clock_now_ns(void *opaque)
{
    return qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
}

static void fsc_host_timer_arm(void *opaque, int64_t due_ns)
{
    FscModel *s = opaque;

    if (!s->timer) {
        return;
    }
    if (due_ns < 0) {
        timer_del(s->timer);
    } else {
        timer_mod(s->timer, due_ns);
    }
}

static void fsc_timer_cb(void *opaque)
{
    FscModel *s = opaque;

    if (s->m && s->started) {
        s->api.on_timer(s->m);
    }
}

/*
 * Guest RAM as seen from the system address space: every top-level alias of
 * machine->ram (on PC: "ram-below-4g" at 0 and "ram-above-4g" at 4 GiB).
 */
static int fsc_collect_ram_regions(FscModel *s)
{
    MemoryRegion *sysmem = get_system_memory();
    MemoryRegion *ram = current_machine ? current_machine->ram : NULL;
    MemoryRegion *sub;
    int n = 0;

    if (!ram) {
        return 0;
    }
    QTAILQ_FOREACH(sub, &sysmem->subregions, subregions_link) {
        MemoryRegion *target = sub;
        while (target->alias) {
            target = target->alias;
        }
        if (target != ram || !sub->enabled || n >= FSC_MAX_RAM_REGIONS) {
            continue;
        }
        s->ram_start[n] = sub->addr;
        s->ram_size[n] = int128_get64(sub->size);
        s->ram_mr[n] = sub;
        n++;
    }
    if (n == 0) {
        /* RAM mapped directly rather than through aliases */
        s->ram_start[0] = 0;
        s->ram_size[0] = int128_get64(ram->size);
        s->ram_mr[0] = ram;
        n = 1;
    }
    /* sort by start (subregion lists are priority-ordered) */
    for (int i = 1; i < n; i++) {
        for (int j = i; j > 0 && s->ram_start[j - 1] > s->ram_start[j]; j--) {
            uint64_t t = s->ram_start[j];
            s->ram_start[j] = s->ram_start[j - 1];
            s->ram_start[j - 1] = t;
            t = s->ram_size[j];
            s->ram_size[j] = s->ram_size[j - 1];
            s->ram_size[j - 1] = t;
            MemoryRegion *tm = s->ram_mr[j];
            s->ram_mr[j] = s->ram_mr[j - 1];
            s->ram_mr[j - 1] = tm;
        }
    }
    return n;
}

/* --------------------------------------------------------------- MMIO / BAR */

/*
 * GMADR aperture fast path.
 *
 * The aperture BAR is a container: at priority 0 the MMIO region that calls
 * the model, above it one RAM alias per run of aperture pages whose PTEs map
 * consecutive guest-RAM pages (fakegpu_aperture_runs).  CPU accesses through
 * an alias never leave the TCG/KVM fast path.
 *
 * Coherency (never stale): any write that touches the PTE array drops all
 * aliases at once and marks the run table dirty, so from then on every
 * aperture access takes the MMIO path and is translated exactly:
 *   - the first slow-path access after PTE writes rescans the PTEs
 *     (fakegpu_aperture_runs) into a fresh run table, without aliases;
 *   - pages in a run are read/written in guest RAM directly through
 *     address_space_memory (CPU traffic: no bus mastering involved);
 *   - other pages (invalid PTE, not RAM) go to fakegpu_bar_read/write, which
 *     keeps the model's invalid-PTE semantics and aperture_unmapped lint.
 * Aliases come back on the next GGTT flush (a write covering GFX_FLSH_CNTL),
 * on device reset, at start (seed state), and after FSC_AP_PROMOTE_AFTER
 * slow-path accesses with no PTE write in between (Linux i915 on Gen12 never
 * writes GFX_FLSH_CNTL).  Correctness never depends on the guest flushing.
 */
static bool fsc_ram_lookup(FscModel *s, uint64_t phys, uint64_t len,
                           int *idx)
{
    for (int i = 0; i < s->host.ram_region_count; i++) {
        if (phys >= s->ram_start[i] &&
            phys + len <= s->ram_start[i] + s->ram_size[i]) {
            *idx = i;
            return true;
        }
    }
    return false;
}

static void fsc_ap_run_cb(void *ctx, uint64_t ap_off, uint64_t phys,
                          uint64_t len)
{
    FscModel *s = ctx;
    FscApRun r = { ap_off, phys, len };

    if (ap_off < s->ap_size && len && !((ap_off | phys | len) % FSC_PAGE)) {
        r.len = MIN(len, s->ap_size - ap_off);
        g_array_append_val(s->ap_runs, r);
    }
}

static void fsc_ap_scan(FscModel *s)
{
    g_array_set_size(s->ap_runs, 0);
    s->api.aperture_runs(s->m, fsc_ap_run_cb, s);
    s->ap_dirty = false;
    s->ap_slow_since_scan = 0;
    s->ap_stat_scans++;
}

static void fsc_ap_drop_aliases(FscModel *s)
{
    if (!s->ap_nalias) {
        return;
    }
    memory_region_transaction_begin();
    for (int i = 0; i < s->ap_nalias; i++) {
        memory_region_del_subregion(&s->bars[s->ap.ap_bar].container,
                                    &s->ap_alias[i]);
        object_unparent(OBJECT(&s->ap_alias[i]));
    }
    memory_region_transaction_commit();
    s->ap_nalias = 0;
}

/* Install aliases for every RAM-backed run of the (clean) run table. */
static void fsc_ap_install(FscModel *s)
{
    MemoryRegion *c = &s->bars[s->ap.ap_bar].container;

    memory_region_transaction_begin();
    for (guint i = 0; i < s->ap_runs->len && s->ap_nalias < FSC_AP_MAX_ALIASES;
         i++) {
        FscApRun *r = &g_array_index(s->ap_runs, FscApRun, i);
        uint64_t done = 0;

        /* split at RAM-region boundaries; skip the legacy VGA/BIOS hole */
        while (done < r->len && s->ap_nalias < FSC_AP_MAX_ALIASES) {
            uint64_t phys = r->phys + done, n = FSC_PAGE;
            int ri;

            if (!fsc_ram_lookup(s, phys, FSC_PAGE, &ri) ||
                (phys >= 0xa0000 && phys < 0x100000)) {
                done += FSC_PAGE;
                continue;
            }
            while (done + n < r->len &&
                   phys + n < s->ram_start[ri] + s->ram_size[ri] &&
                   !(phys + n >= 0xa0000 && phys + n < 0x100000)) {
                n += FSC_PAGE;
            }
            MemoryRegion *a = &s->ap_alias[s->ap_nalias++];
            memory_region_init_alias(a, OBJECT(s->dev), "fsc-pci-model.aperture-ram",
                                     s->ram_mr[ri], phys - s->ram_start[ri], n);
            memory_region_add_subregion_overlap(c, r->ap_off + done, a, 1);
            done += n;
        }
    }
    memory_region_transaction_commit();
}

/* Rescan the PTEs and install aliases (flush, reset, start). */
static void fsc_ap_rebuild(FscModel *s)
{
    if (!s->ap_enabled) {
        return;
    }
    fsc_ap_drop_aliases(s);
    fsc_ap_scan(s);
    fsc_ap_install(s);
    s->ap_stat_rebuilds++;
}

/* A model BAR write happened: PTE change => drop aliases; flush => rebuild. */
static void fsc_ap_note_write(FscModel *s, int bar, uint64_t off,
                              unsigned len)
{
    if (!s->ap_enabled) {
        return;
    }
    if ((bar == (int)s->ap.pte_bar && off < s->ap_pte_end &&
         off + len > s->ap.pte_off) ||
        (s->ap_watch.len && bar == (int)s->ap_watch.bar &&
         off < s->ap_watch.off + s->ap_watch.len && off + len > s->ap_watch.off)) {
        fsc_ap_drop_aliases(s);
        s->ap_dirty = true;
    }
    if (bar == (int)s->ap.flush_bar && off <= s->ap.flush_off &&
        s->ap.flush_off < off + len) {
        fsc_ap_rebuild(s);
    }
}

static const FscApRun *fsc_ap_find(FscModel *s, uint64_t off)
{
    guint lo = 0, hi = s->ap_runs->len;

    while (lo < hi) {
        guint mid = (lo + hi) / 2;
        const FscApRun *r = &g_array_index(s->ap_runs, FscApRun, mid);

        if (off < r->ap_off) {
            hi = mid;
        } else if (off >= r->ap_off + r->len) {
            lo = mid + 1;
        } else {
            return r;
        }
    }
    return NULL;
}

/* Slow path for one aperture access, split at page boundaries. */
static void fsc_ap_access(FscBar *b, uint64_t addr, uint8_t *buf,
                          unsigned size, bool is_write)
{
    FscModel *s = b->s;
    unsigned pos = 0;

    if (s->ap_dirty) {
        fsc_ap_scan(s);
    } else if (!s->ap_nalias && s->ap_runs->len &&
               ++s->ap_slow_since_scan == FSC_AP_PROMOTE_AFTER) {
        /*
         * The PTEs have been stable for a while without a flush (Linux i915
         * on Gen12 does not write GFX_FLSH_CNTL): promote to the fast path.
         * Safe at any time, since any later PTE write drops the aliases.
         */
        fsc_ap_install(s);
        s->ap_stat_promotions++;
    }
    while (pos < size) {
        uint64_t a = addr + pos;
        unsigned n = MIN(size - pos, FSC_PAGE - (a & (FSC_PAGE - 1)));
        const FscApRun *r = fsc_ap_find(s, a);
        int ri;

        if (r && fsc_ram_lookup(s, r->phys + (a - r->ap_off), n, &ri)) {
            uint64_t phys = r->phys + (a - r->ap_off);
            if (is_write) {
                address_space_write(&address_space_memory, phys,
                                    MEMTXATTRS_UNSPECIFIED, buf + pos, n);
            } else {
                address_space_read(&address_space_memory, phys,
                                   MEMTXATTRS_UNSPECIFIED, buf + pos, n);
            }
            s->ap_stat_slow_direct++;
        } else {
            if (is_write) {
                s->api.bar_write(s->m, b->index, a, buf + pos, n);
            } else {
                s->api.bar_read(s->m, b->index, a, buf + pos, n);
            }
            s->ap_stat_slow_model++;
        }
        pos += n;
    }
}

static uint64_t fsc_bar_read(void *opaque, hwaddr addr, unsigned size)
{
    FscBar *b = opaque;
    uint8_t buf[8] = { 0 };

    if (b->s->ap_enabled && b->index == (int)b->s->ap.ap_bar) {
        fsc_ap_access(b, addr, buf, size, false);
    } else {
        b->s->api.bar_read(b->s->m, b->index, addr, buf, size);
    }
    return ldn_le_p(buf, size);
}

static void fsc_bar_write(void *opaque, hwaddr addr, uint64_t val,
                          unsigned size)
{
    FscBar *b = opaque;
    uint8_t buf[8];

    stn_le_p(buf, size, val);
    if (b->s->ap_enabled && b->index == (int)b->s->ap.ap_bar) {
        fsc_ap_access(b, addr, buf, size, true);
        return;
    }
    b->s->api.bar_write(b->s->m, b->index, addr, buf, size);
    fsc_ap_note_write(b->s, b->index, addr, size);
}

/* I/O BARs (fakegpu_bar.flags & FAKEGPU_BAR_IO): x86 port I/O, 1..4 bytes */
static const MemoryRegionOps fsc_io_bar_ops = {
    .read = fsc_bar_read,
    .write = fsc_bar_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 4 },
    .impl = { .min_access_size = 1, .max_access_size = 4 },
};

static const MemoryRegionOps fsc_bar_ops = {
    .read = fsc_bar_read,
    .write = fsc_bar_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 8, .unaligned = true },
    .impl = { .min_access_size = 1, .max_access_size = 8, .unaligned = true },
};

/* ------------------------------------------------------------ config space */

static bool fsc_qemu_owned(FscModel *s, uint32_t off)
{
    PCIDevice *pdev = s->pdev;

    return off < PCI_CONFIG_HEADER_SIZE || fsc_rebar_owned(s, off) ||
           (msi_present(pdev) && off >= pdev->msi_cap &&
            off < pdev->msi_cap + s->msi_len) ||
           (msix_present(pdev) && off >= pdev->msix_cap &&
            off < pdev->msix_cap + MSIX_CAP_LENGTH);
}

static uint32_t fsc_config_read(PCIDevice *pdev, uint32_t addr, int len)
{
    FscModel *s = fsc_core(OBJECT(pdev));
    uint32_t result = 0;
    int pos = 0;

    /* <=4-byte pieces that do not cross a dword boundary */
    while (pos < len) {
        uint32_t off = addr + pos;
        int n = MIN(len - pos, 4 - (int)(off & 3));
        uint32_t v;

        if (fsc_qemu_owned(s, off) || !s->m ||
            !s->api.config_read(s->m, off, n, &v)) {
            v = pci_default_read_config(pdev, off, n);
        }
        if (n < 4) {
            v &= (1u << (8 * n)) - 1;
        }
        result |= v << (8 * pos);
        pos += n;
    }
    return result;
}

static void fsc_config_write(PCIDevice *pdev, uint32_t addr, uint32_t val,
                             int len)
{
    FscModel *s = fsc_core(OBJECT(pdev));
    int pos = 0;
    bool rebar = s->lmem_on && s->lmem.rebar_sizes &&
                 ranges_overlap(addr, len, s->lmem.rebar_off + PCI_REBAR_CTRL, 4);
    uint32_t old_ctrl = rebar ? pci_get_long(pdev->config + s->lmem.rebar_off +
                                             PCI_REBAR_CTRL) : 0;

    pci_default_write_config(pdev, addr, val, len);
    if (rebar) {
        fsc_rebar_ctrl_written(s, old_ctrl);
    }
    if (!s->m) {
        return;
    }
    while (pos < len) {
        uint32_t off = addr + pos;
        int n = MIN(len - pos, 4 - (int)(off & 3));
        uint32_t v = val >> (8 * pos);

        if (n < 4) {
            v &= (1u << (8 * n)) - 1;
        }
        s->api.config_write(s->m, off, n, v);
        pos += n;
    }
}

/* ---------------------------------------------------------------- lifecycle */

static void fsc_model_stop(FscModel *s, const char *why)
{
    if (s->m && s->started) {
        s->started = false;
        if (s->timer) {
            timer_del(s->timer);
        }
        s->api.stop(s->m);
        FSC_INFO(s, "model stopped (%s), passed=%d",
                    why, s->api.passed(s->m));
        if (s->ap_enabled) {
            FSC_INFO(s, "aperture: %" PRIu64 " rebuilds, %"
                        PRIu64 " promotions, %" PRIu64 " scans, slow-path "
                        "accesses %" PRIu64 " direct / %" PRIu64 " model, "
                        "%d aliases now",
                        s->ap_stat_rebuilds, s->ap_stat_promotions,
                        s->ap_stat_scans,
                        s->ap_stat_slow_direct, s->ap_stat_slow_model,
                        s->ap_nalias);
        }
    }
}

static void fsc_exit_notify(Notifier *n, void *data)
{
    FscModel *s = container_of(n, FscModel, exit_notifier);
    fsc_model_stop(s, "qemu exit");
}

/*
 * Several instances may load the same model .so.  dlopen() of one path
 * returns the same handle, so the library's globals would be shared; with
 * isolate=auto (default) every further instance of an already-loaded path
 * gets a private copy instead (a memfd, loaded via /proc/self/fd/N: a
 * distinct file, hence a distinct link map with its own globals -- for a
 * NativeAOT model, its own runtime).  isolate=on always copies; off never.
 */
static GHashTable *fsc_loaded_paths;    /* realpath -> GINT_TO_POINTER(n) */

static bool fsc_dlopen(FscModel *s, Error **errp)
{
    g_autofree char *rp = realpath(s->model_path, NULL);
    const char *key = rp ? rp : s->model_path;
    const char *path = s->model_path;
    g_autofree char *fdpath = NULL;
    bool isolate;
    int n;

    if (!fsc_loaded_paths) {
        fsc_loaded_paths = g_hash_table_new_full(g_str_hash, g_str_equal,
                                                 g_free, NULL);
    }
    n = GPOINTER_TO_INT(g_hash_table_lookup(fsc_loaded_paths, key));
    isolate = s->isolate == ON_OFF_AUTO_ON ||
              (s->isolate == ON_OFF_AUTO_AUTO && n > 0);
    if (isolate) {
        g_autofree char *data = NULL;
        gsize len = 0, done = 0;
        GError *gerr = NULL;

        if (!g_file_get_contents(key, &data, &len, &gerr)) {
            FSC_ERR(errp, s, "read %s: %s", key, gerr->message);
            g_error_free(gerr);
            return false;
        }
        s->memfd = qemu_memfd_create(s->instance_id, 0, false, 0, 0, errp);
        if (s->memfd < 0) {
            return false;
        }
        while (done < len) {
            ssize_t w = write(s->memfd, data + done, len - done);
            if (w <= 0) {
                FSC_ERR(errp, s, "memfd copy of %s failed", key);
                return false;
            }
            done += w;
        }
        fdpath = g_strdup_printf("/proc/self/fd/%d", s->memfd);
        path = fdpath;
    }
    /* RTLD_NODELETE: NativeAOT libraries must never be unloaded */
    s->dl = dlopen(path, RTLD_NOW | RTLD_LOCAL | RTLD_NODELETE);
    if (!s->dl) {
        FSC_ERR(errp, s, "dlopen(%s): %s", path, dlerror());
        return false;
    }
    g_hash_table_insert(fsc_loaded_paths, g_strdup(key),
                        GINT_TO_POINTER(n + 1));
    FSC_INFO(s, "instance %s: model %s%s", s->instance_id, key,
             isolate ? " (private copy: same .so already loaded)" : "");
    return true;
}

/*
 * Package C-states (TCG only).  The package enters a PC state only while
 * every vCPU is halted; how deep is the shallowest limit over the models
 * that export fakegpu_pkg_cstate_limit (0: PC2, 8: PC8, 10: PC10), as the
 * SoC's PMC lets the package go only as deep as every IP block allows.
 * Residency counts in TSC ticks (cpus_get_elapsed_ticks, what TCG's RDTSC
 * returns), sampled every millisecond of virtual time; the counters are
 * read through the PKG_Cn_RESIDENCY MSRs (target/i386 calls
 * fsc_pkg_msr_read for MSRs it does not handle).  PKG_CST_CONFIG_CONTROL
 * reads as firmware leaves it on ADL: limit PC10 (8), locked (bit 15).
 * Without such a model the MSRs read 0, as before.
 */
#define FSC_PKG_PERIOD_NS   (1 * 1000 * 1000)
enum { FSC_PC2, FSC_PC8, FSC_PC10, FSC_PC_N };

static struct {
    GSList *providers;          /* FscModel *, started or not */
    QEMUTimer *timer;
    int64_t last_ticks;
    int state;                  /* since last_ticks: FSC_PCn, or -1 (C0) */
    uint64_t res[FSC_PC_N];
    bool reset_added;
} fsc_pkg = { .state = -1 };

bool fsc_pkg_msr_read(uint32_t msr, uint64_t *val);

static int fsc_pkg_sample_state(void)
{
    CPUState *cs;
    int lim = 10;

    CPU_FOREACH(cs) {
        if (!qatomic_read(&cs->halted)) {
            return -1;
        }
    }
    for (GSList *l = fsc_pkg.providers; l; l = l->next) {
        FscModel *p = l->data;

        if (p->m && p->started) {
            lim = MIN(lim, p->api.pkg_cstate_limit(p->m));
        }
    }
    return lim >= 10 ? FSC_PC10 : lim >= 8 ? FSC_PC8 : FSC_PC2;
}

/* bring the counters up to now; then sample the state from now on */
static void fsc_pkg_accrue(void)
{
    int64_t now = cpus_get_elapsed_ticks();

    if (fsc_pkg.state >= 0 && now > fsc_pkg.last_ticks) {
        fsc_pkg.res[fsc_pkg.state] += now - fsc_pkg.last_ticks;
    }
    fsc_pkg.last_ticks = now;
    fsc_pkg.state = fsc_pkg_sample_state();
}

static void fsc_pkg_tick(void *opaque)
{
    fsc_pkg_accrue();
    timer_mod(fsc_pkg.timer,
              qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) + FSC_PKG_PERIOD_NS);
}

static void fsc_pkg_reset(void *opaque)
{
    memset(fsc_pkg.res, 0, sizeof(fsc_pkg.res));
    fsc_pkg.state = -1;
}

bool fsc_pkg_msr_read(uint32_t msr, uint64_t *val)
{
    BQL_LOCK_GUARD();

    if (!fsc_pkg.providers) {
        return false;
    }
    /* bring the counters up to the read (the reading vCPU runs: C0 from
     * here).  Not with icount: RDMSR is no I/O point, so the icount clock
     * cannot be read mid-TB; the counters then stand as of the last tick. */
    if (!icount_enabled()) {
        fsc_pkg_accrue();
    }
    switch (msr) {
    case 0xe2:      /* MSR_PKG_CST_CONFIG_CONTROL */
        *val = 0x8008;
        return true;
    case 0x60d:     /* MSR_PKG_C2_RESIDENCY */
        *val = fsc_pkg.res[FSC_PC2];
        return true;
    case 0x630:     /* MSR_PKG_C8_RESIDENCY */
        *val = fsc_pkg.res[FSC_PC8];
        return true;
    case 0x632:     /* MSR_PKG_C10_RESIDENCY */
        *val = fsc_pkg.res[FSC_PC10];
        return true;
    case 0x3f8:     /* PC3, PC6, PC7, PC9: never entered */
    case 0x3f9:
    case 0x3fa:
    case 0x631:
        *val = 0;
        return true;
    }
    return false;
}

static void fsc_pkg_add(FscModel *s)
{
    if (!s->api.pkg_cstate_limit || !tcg_enabled() || s->pkg_provider) {
        return;
    }
    if (!fsc_pkg.reset_added) {
        qemu_register_reset(fsc_pkg_reset, NULL);
        fsc_pkg.reset_added = true;
    }
    fsc_pkg.providers = g_slist_append(fsc_pkg.providers, s);
    s->pkg_provider = true;
    if (!fsc_pkg.timer) {
        fsc_pkg.timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, fsc_pkg_tick, NULL);
        fsc_pkg.last_ticks = cpus_get_elapsed_ticks();
        fsc_pkg.state = -1;
        timer_mod(fsc_pkg.timer,
                  qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) + FSC_PKG_PERIOD_NS);
    }
}

static void fsc_pkg_remove(FscModel *s)
{
    if (!s->pkg_provider) {
        return;
    }
    fsc_pkg.providers = g_slist_remove(fsc_pkg.providers, s);
    s->pkg_provider = false;
    if (!fsc_pkg.providers && fsc_pkg.timer) {
        timer_free(fsc_pkg.timer);
        fsc_pkg.timer = NULL;
        fsc_pkg.state = -1;
    }
}

/*
 * Alternate host-bridge identity (draft 10): this instance serves 00:00.0
 * config 0x60-0x6f / 0xb8-0xbf once it switched the MCH (mch.x-alt-id,
 * mch.x-alt-model = this device's id).
 */
static uint32_t fsc_hostcfg_rd(void *opaque, uint32_t off, int len)
{
    FscModel *s = opaque;

    return s->m && s->api.hostcfg_read ? s->api.hostcfg_read(s->m, off, len)
                                       : 0;
}

static void fsc_hostcfg_wr(void *opaque, uint32_t off, int len, uint32_t val)
{
    FscModel *s = opaque;

    if (s->m && s->api.hostcfg_write) {
        s->api.hostcfg_write(s->m, off, len, val);
    }
}

static int fsc_host_bridge_switch(void *opaque, int on)
{
    FscModel *s = opaque;
    int r = s->mch_alt ? mch_alt_switch(s->mch_alt, s, on != 0) : -1;

    FSC_INFO(s, "host bridge identity -> %s%s", on ? "alternate" : "Q35",
             r ? " refused (not mch.x-alt-model)" : "");
    return r;
}

static void fsc_hostcfg_bind(FscModel *s)
{
    MCHPCIState *mch = mch_find();

    if (mch && s->dev->id &&
        mch_alt_bind(mch, s->dev->id, fsc_hostcfg_rd, fsc_hostcfg_wr, s)) {
        s->mch_alt = mch;
        FSC_INFO(s, "serves host bridge 00:00.0 as %s", mch->alt_id);
    }
}

static void fsc_hostcfg_unbind(FscModel *s)
{
    if (s->mch_alt) {
        mch_alt_switch(s->mch_alt, s, false);
        s->mch_alt->alt_read = NULL;
        s->mch_alt->alt_write = NULL;
        s->mch_alt->alt_opaque = NULL;
        s->mch_alt = NULL;
    }
}

static bool fsc_load_model(FscModel *s, Error **errp)
{
    if (!s->model_path || !*s->model_path) {
        FSC_ERR(errp, s, "property 'model' (path to the model "
                   ".so) is required");
        return false;
    }
    if (!fsc_dlopen(s, errp)) {
        return false;
    }

#define FSC_SYM(field, name)                                              \
    do {                                                                  \
        *(void **)&s->api.field = dlsym(s->dl, name);                     \
        if (!s->api.field) {                                              \
            FSC_ERR(errp, s, "%s: missing symbol %s",      \
                       s->model_path, name);                              \
            return false;                                                 \
        }                                                                 \
    } while (0)
    FSC_SYM(abi_version, "fakegpu_abi_version");
    FSC_SYM(create, "fakegpu_create");
    FSC_SYM(destroy, "fakegpu_destroy");
    if (s->pdev) {      /* the PCI function's identity, BARs, config */
        FSC_SYM(vendor_id, "fakegpu_vendor_id");
        FSC_SYM(device_id, "fakegpu_device_id");
        FSC_SYM(class_code, "fakegpu_class_code");
        FSC_SYM(bar_count, "fakegpu_bar_count");
        FSC_SYM(bar_info, "fakegpu_bar_info");
        FSC_SYM(config_read, "fakegpu_config_read");
        FSC_SYM(config_write, "fakegpu_config_write");
        FSC_SYM(bar_read, "fakegpu_bar_read");
        FSC_SYM(bar_write, "fakegpu_bar_write");
    }
    FSC_SYM(reset, "fakegpu_reset");
    FSC_SYM(start, "fakegpu_start");
    FSC_SYM(stop, "fakegpu_stop");
    FSC_SYM(on_timer, "fakegpu_on_timer");
    FSC_SYM(passed, "fakegpu_passed");
#undef FSC_SYM
    *(void **)&s->api.stolen_range = dlsym(s->dl, "fakegpu_stolen_range");
    *(void **)&s->api.aperture_info = dlsym(s->dl, "fakegpu_aperture_info");
    *(void **)&s->api.aperture_watch = dlsym(s->dl, "fakegpu_aperture_watch");
    *(void **)&s->api.aperture_runs = dlsym(s->dl, "fakegpu_aperture_runs");
    *(void **)&s->api.revision = dlsym(s->dl, "fakegpu_revision");
    *(void **)&s->api.subsystem = dlsym(s->dl, "fakegpu_subsystem");
    *(void **)&s->api.pci_caps = dlsym(s->dl, "fakegpu_pci_caps");
    *(void **)&s->api.net_attach = dlsym(s->dl, "fakegpu_net_attach");
    *(void **)&s->api.net_can_receive = dlsym(s->dl, "fakegpu_net_can_receive");
    *(void **)&s->api.net_receive = dlsym(s->dl, "fakegpu_net_receive");
    *(void **)&s->api.net_link_changed = dlsym(s->dl,
                                               "fakegpu_net_link_changed");
    *(void **)&s->api.control = dlsym(s->dl, "fakegpu_control");
    *(void **)&s->api.audio_pin = dlsym(s->dl, "fakegpu_audio_pin");
    *(void **)&s->api.aux_io_count = dlsym(s->dl, "fakegpu_aux_io_count");
    *(void **)&s->api.aux_io_info = dlsym(s->dl, "fakegpu_aux_io_info");
    *(void **)&s->api.aux_io_read = dlsym(s->dl, "fakegpu_aux_io_read");
    *(void **)&s->api.aux_io_write = dlsym(s->dl, "fakegpu_aux_io_write");
    *(void **)&s->api.aux_mmio_count = dlsym(s->dl, "fakegpu_aux_mmio_count");
    *(void **)&s->api.aux_mmio_info = dlsym(s->dl, "fakegpu_aux_mmio_info");
    *(void **)&s->api.aux_mmio_read = dlsym(s->dl, "fakegpu_aux_mmio_read");
    *(void **)&s->api.aux_mmio_write = dlsym(s->dl, "fakegpu_aux_mmio_write");
    *(void **)&s->api.attach_host_ext = dlsym(s->dl,
                                              "fakegpu_attach_host_ext");
    *(void **)&s->api.lmem_info = dlsym(s->dl, "fakegpu_lmem_info");
    *(void **)&s->api.lmem_attach = dlsym(s->dl, "fakegpu_lmem_attach");
    *(void **)&s->api.lmem_bar_resized = dlsym(s->dl, "fakegpu_lmem_bar_resized");
    *(void **)&s->api.pkg_cstate_limit = dlsym(s->dl, "fakegpu_pkg_cstate_limit");
    *(void **)&s->api.hostcfg_read = dlsym(s->dl, "fakegpu_hostcfg_read");
    *(void **)&s->api.bar_ram_alias = dlsym(s->dl, "fakegpu_bar_ram_alias");
    *(void **)&s->api.stolen_attach = dlsym(s->dl, "fakegpu_stolen_attach");
    *(void **)&s->api.hostcfg_write = dlsym(s->dl, "fakegpu_hostcfg_write");

    if (s->api.abi_version() != FAKEGPU_ABI_VERSION) {
        FSC_ERR(errp, s, "%s has ABI version %u, expected %u",
                   s->model_path, s->api.abi_version(), FAKEGPU_ABI_VERSION);
        return false;
    }
    return true;
}

static void fsc_cleanup(FscModel *s)
{
    PCIDevice *pdev = s->pdev;

    fsc_pkg_remove(s);
    fsc_hostcfg_unbind(s);
    fsc_model_stop(s, "unrealize");
    if (s->exit_notifier_added) {
        qemu_remove_exit_notifier(&s->exit_notifier);
        s->exit_notifier_added = false;
    }
    if (pdev) {
        msi_uninit(pdev);
    }
    if (pdev && msix_present(pdev)) {
        msix_uninit(pdev, &s->bars[s->caps.msix_table_bar].container,
                    &s->bars[s->caps.msix_pba_bar].container);
    }
    if (s->ap_enabled) {
        fsc_ap_drop_aliases(s);
        s->ap_enabled = false;
    }
    if (s->ap_runs) {
        g_array_free(s->ap_runs, true);
        s->ap_runs = NULL;
    }
    /* ap_alias storage is leaked on purpose: MRs may live past unrealize */
    if (s->machine_done_added) {
        qemu_remove_machine_init_done_notifier(&s->machine_done);
        s->machine_done_added = false;
    }
    for (int i = 0; i < FSC_AUX_GSI_N; i++) {
        if (s->aux_irq[i]) {
            qemu_set_irq(s->aux_irq[i], 0);
            s->aux_irq[i] = NULL;
        }
    }
    s->aux_irq_any = false;
    fsc_aux_mmio_unmap(s);
    fsc_aux_io_unmap(s);
    if (s->ctl_chr) {
        /* the chardev stays (registered with replay); detach only */
        qemu_chr_fe_deinit(&s->ctl_be, false);
        s->ctl_chr = NULL;
    }
    if (s->gpe_ar) {
        if (s->gpe_level) {
            acpi_gpe_set_input(s->gpe_ar, *s->gpe_sci, s->aux_gpe, false);
        }
        s->gpe_level = false;
        s->gpe_ar = NULL;
    }
    if (s->nic) {
        qemu_del_nic(s->nic);
        s->nic = NULL;
    }
    if (s->net_flush_bh) {
        qemu_bh_delete(s->net_flush_bh);
        s->net_flush_bh = NULL;
    }
    if (s->m) {
        s->api.destroy(s->m);
        s->m = NULL;
    }
    if (s->timer) {
        timer_free(s->timer);
        s->timer = NULL;
    }
    g_free(s->argv);
    s->argv = NULL;
    g_strfreev(s->argv_store);
    s->argv_store = NULL;
    /* the library stays loaded (RTLD_NODELETE); never dlclose NativeAOT */
}

/*
 * Graphics stolen memory: firmware reports it as reserved in E820 so the OS
 * never allocates it (Linux's early quirk alone is too late for KASLR).
 * Must run before machine-done, where pc_machine_done hands etc/e820 to
 * fw_cfg (SeaBIOS int15 and OVMF both read it from there).
 */
static bool fsc_reserve_stolen(FscModel *s, Error **errp)
{
    uint64_t base = s->stolen_base, size = s->stolen_size;
    const char *src = "properties";

    if (!size) {
        src = "model";
        if (!s->api.stolen_range ||
            !s->api.stolen_range(s->m, &base, &size) || !size) {
            return true;    /* no stolen memory */
        }
    }
    if (base & (MiB - 1) || size & (MiB - 1) || base + size < base) {
        FSC_ERR(errp, s, "stolen range 0x%" PRIx64 "+0x%" PRIx64
                   " must be MiB-aligned", base, size);
        return false;
    }
    if (s->api.stolen_attach) {     /* draft 10: the model's direct pointer */
        int ri;

        if (!fsc_ram_lookup(s, base, size, &ri)) {
            FSC_ERR(errp, s, "stolen range 0x%" PRIx64 "+0x%" PRIx64
                       " is not inside one guest RAM region; cannot attach",
                       base, size);
            return false;
        }
        s->api.stolen_attach(s->m, (uint8_t *)memory_region_get_ram_ptr(
                                 s->ram_mr[ri]) + (base - s->ram_start[ri]),
                             size);
        FSC_INFO(s, "stolen [0x%" PRIx64 ", 0x%" PRIx64 ") attached",
                 base, base + size);
    }
    if (!s->stolen_e820) {
        FSC_INFO(s, "stolen [0x%" PRIx64 ", 0x%" PRIx64
                    ") from %s, not added to e820 (stolen-e820=off)",
                    base, base + size, src);
        return true;
    }
    if (!object_dynamic_cast(OBJECT(current_machine), "x86-machine")) {
        FSC_WARN(s, "not an x86 machine; stolen range not "
                    "reserved in e820");
        return true;
    }
    if (phase_check(PHASE_MACHINE_READY) || e820_is_done()) {
        FSC_WARN(s, "e820 already handed to firmware; stolen "
                    "range not reserved");
        return true;
    }
    e820_reserve_ram_range(base, size, E820_RESERVED);
    FSC_INFO(s, "stolen [0x%" PRIx64 ", 0x%" PRIx64 ") from %s:"
                " E820_RESERVED", base, base + size, src);

    /*
     * On real Intel platforms DSM sits right below TOLUD: there is no usable
     * RAM between stolen memory and the 32-bit PCI hole.  OVMF depends on
     * that: it builds one system-memory range [1 MiB, end of the highest
     * below-4G E820 RAM entry) and drops reserved entries that overlap it,
     * so a hole in the middle of low RAM would come out as conventional
     * memory in the UEFI memory map.  Hide the low RAM above the stolen
     * range as well (stolen-tolud=off keeps it, fine for SeaBIOS/Linux).
     */
    if (s->stolen_tolud) {
        for (int i = 0; i < s->host.ram_region_count; i++) {
            uint64_t rs = s->ram_start[i], re = rs + s->ram_size[i];

            if (base >= rs && base + size < re && re <= 4 * GiB) {
                e820_reserve_ram_range(base + size, re - (base + size),
                                       E820_RESERVED);
                FSC_WARN(s, "low RAM [0x%" PRIx64 ", 0x%" PRIx64
                            ") above stolen memory hidden as E820_RESERVED "
                            "(%" PRIu64 " MiB; stolen-base=0x%" PRIx64
                            " would put stolen at the top of low RAM)",
                            base + size, re, (re - base - size) / MiB,
                            re - size);
            }
        }
    }
    return true;
}

/*
 * Capability layout: fakegpu_pci_caps, or the original GPU layout (MSI at
 * 0x80, one 64-bit vector, no MSI-X, INTA#, no model capabilities).
 */
static bool fsc_get_caps(FscModel *s, Error **errp)
{
    fsc_pci_caps *c = &s->caps;

    memset(c, 0, sizeof(*c));
    c->size = sizeof(*c);
    if (!s->api.pci_caps || !s->api.pci_caps(s->m, c)) {
        memset(c, 0, sizeof(*c));
        c->size = sizeof(*c);
        c->flags = FSC_CAP_MSI;
        c->msi_off = FSC_MSI_CAP_OFFSET;
        c->msi_vectors = 1;
        c->msi_64bit = 1;
        c->intx_pin = 1;
        s->msi_len = FSC_MSI_CAP_LEN;   /* the window the frontends own */
        return true;
    }
    if (c->msi_vectors == 0) {
        c->msi_vectors = 1;
    }
    if (c->intx_pin > 4) {
        FSC_ERR(errp, s, "fakegpu_pci_caps: bad intx_pin %u", c->intx_pin);
        return false;
    }
    if ((c->flags & FSC_CAP_MSI) &&
        (c->msi_off < PCI_CONFIG_HEADER_SIZE || (c->msi_off & 3) ||
         c->msi_vectors > 32 || (c->msi_vectors & (c->msi_vectors - 1)))) {
        FSC_ERR(errp, s, "fakegpu_pci_caps: bad MSI offset 0x%x / vectors %u",
                c->msi_off, c->msi_vectors);
        return false;
    }
    if ((c->flags & FSC_CAP_MSIX) &&
        (c->msix_off < PCI_CONFIG_HEADER_SIZE || (c->msix_off & 3) ||
         c->msix_vectors == 0 || c->msix_vectors > PCI_MSIX_FLAGS_QSIZE + 1 ||
         c->msix_table_bar >= PCI_ROM_SLOT || c->msix_pba_bar >= PCI_ROM_SLOT ||
         (c->msix_table_off & 7) || (c->msix_pba_off & 7))) {
        FSC_ERR(errp, s, "fakegpu_pci_caps: bad MSI-X layout (offset 0x%x, "
                "%u vectors, table BAR%u+0x%x, PBA BAR%u+0x%x)", c->msix_off,
                c->msix_vectors, c->msix_table_bar, c->msix_table_off,
                c->msix_pba_bar, c->msix_pba_off);
        return false;
    }
    if (c->model_cap_head &&
        (c->model_cap_head < PCI_CONFIG_HEADER_SIZE || (c->model_cap_head & 3))) {
        FSC_ERR(errp, s, "fakegpu_pci_caps: bad model_cap_head 0x%x",
                c->model_cap_head);
        return false;
    }
    s->msi_len = (c->msi_64bit ? 0x0e : 0x0a) + (c->msi_maskable ? 0x0a : 0);
    return true;
}

/* Build the host capabilities; list: 0x34 -> MSI-X -> MSI -> model's. */
static bool fsc_init_caps(FscModel *s, Error **errp)
{
    PCIDevice *pdev = s->pdev;
    fsc_pci_caps *c = &s->caps;

    if (c->model_cap_head) {
        /* pci_add_capability links new capabilities in front of this */
        pdev->config[PCI_CAPABILITY_LIST] = c->model_cap_head;
        pdev->config[PCI_STATUS] |= PCI_STATUS_CAP_LIST;
    }
    if ((c->flags & FSC_CAP_MSI) &&
        msi_init(pdev, c->msi_off, c->msi_vectors, c->msi_64bit,
                 c->msi_maskable, errp)) {
        return false;
    }
    if (c->flags & FSC_CAP_MSIX) {
        FscBar *tb = &s->bars[c->msix_table_bar];
        FscBar *pb = &s->bars[c->msix_pba_bar];

        if (!tb->has_container || !pb->has_container) {
            FSC_ERR(errp, s, "MSI-X table BAR%u / PBA BAR%u is not a memory "
                    "BAR of the model", c->msix_table_bar, c->msix_pba_bar);
            return false;
        }
        if (msix_init(pdev, c->msix_vectors, &tb->container, c->msix_table_bar,
                      c->msix_table_off, &pb->container, c->msix_pba_bar,
                      c->msix_pba_off, c->msix_off, errp)) {
            return false;
        }
        /* every entry is "in use": the model raises any vector */
        for (unsigned v = 0; v < c->msix_vectors; v++) {
            msix_vector_use(pdev, v);
        }
    }
    FSC_INFO(s, "caps: MSI %s, MSI-X %s, INTx pin %u, model caps at 0x%x",
             (c->flags & FSC_CAP_MSI) ? "on" : "off",
             (c->flags & FSC_CAP_MSIX) ? "on" : "off", c->intx_pin,
             c->model_cap_head);
    return true;
}

/*
 * Common first half of realize (both device types): load and create the
 * model, host callbacks/extensions, NIC, aux GSI / GPE lines, aux MMIO and
 * I/O windows.  false = error (the caller runs fsc_cleanup).
 */
static bool fsc_core_realize_begin(FscModel *s, Error **errp)
{
    int argc = 0;

    if (!fsc_load_model(s, errp)) {
        return false;
    }

    s->host.opaque = s;
    s->host.dma_read = fsc_host_dma_read;
    s->host.dma_write = fsc_host_dma_write;
    s->host.irq_raise = fsc_host_irq_raise;
    s->host.clock_now_ns = fsc_host_clock_now_ns;
    s->host.timer_arm = fsc_host_timer_arm;
    s->host.ram_region_count = fsc_collect_ram_regions(s);
    s->host.ram_region_start = s->ram_start;
    s->host.ram_region_size = s->ram_size;

    /* argv: the flags only (no program name), NULL-terminated */
    s->argv_store = g_strsplit_set(s->args ? s->args : "", " \t\n", -1);
    s->argv = g_new0(const char *, g_strv_length(s->argv_store) + 1);
    for (char **p = s->argv_store; *p; p++) {
        if (**p) {
            s->argv[argc++] = *p;
        }
    }
    s->argv[argc] = NULL;

    /* the timer exists before create so the model may arm it right away */
    s->timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, fsc_timer_cb, s);

    s->argc = argc;
    s->m = s->api.create(&s->host, argc, s->argv);
    if (!s->m) {
        FSC_ERR(errp, s, "fakegpu_create failed (see stderr)");
        return false;
    }
    fsc_pkg_add(s);
    fsc_hostcfg_bind(s);

    if (s->api.attach_host_ext) {
        s->host_ext.size = sizeof(s->host_ext);
        s->host_ext.irq_mode = fsc_host_irq_mode;
        s->host_ext.irq_set_level = fsc_host_irq_set_level;
        s->host_ext.msix_vector_masked = fsc_host_msix_vector_masked;
        s->host_ext.opaque = s;
        s->host_ext.log = fsc_host_log;
        s->host_ext.instance_id = s->instance_id;
        s->host_ext.aux_irq_set_level = fsc_host_aux_irq_set_level;
        s->host_ext.gpe_set_level = fsc_host_gpe_set_level;
        s->host_ext.lmem_discard = fsc_host_lmem_discard;
        s->host_ext.host_bridge_switch = fsc_host_bridge_switch;
        s->api.attach_host_ext(s->m, &s->host_ext);
    }
    if (!fsc_ctl_replay_init(s, errp) ||
        !fsc_net_init(s, errp) || !fsc_aux_init(s, errp) ||
        !fsc_gpe_init(s, errp) || !fsc_aux_mmio_init(s, errp) ||
        !fsc_aux_io_init(s, errp)) {
        return false;
    }
    if (s->aux_irq_any || s->aux_mmio_n || s->aux_io_n || s->gpe_ar) {
        s->machine_done.notify = fsc_machine_done;
        qemu_add_machine_init_done_notifier(&s->machine_done);
        s->machine_done_added = true;
    }
    return true;
}

/* Common second half: exit notifier, then start the model. */
static void fsc_core_realize_end(FscModel *s)
{
    s->exit_notifier.notify = fsc_exit_notify;
    qemu_add_exit_notifier(&s->exit_notifier);
    s->exit_notifier_added = true;

    for (int i = 0; i < s->host.ram_region_count; i++) {
        FSC_INFO(s, "  ram[%d] start=0x%" PRIx64
                    " size=0x%" PRIx64, i, s->ram_start[i], s->ram_size[i]);
    }
    s->started = true;
    s->api.start(s->m);
    fsc_ap_rebuild(s);      /* seed state may already map the aperture */
    if (s->net_flush_bh) {
        replay_bh_schedule_event(s->net_flush_bh);
    }
}

static void fsc_pci_model_realize(PCIDevice *pdev, Error **errp)
{
    FscModel *s = fsc_core(OBJECT(pdev));
    uint8_t *conf = pdev->config;
    int nbars;

    if (!fsc_core_realize_begin(s, errp)) {
        goto fail;
    }
    if (!fsc_get_caps(s, errp)) {
        goto fail;
    }

    pci_config_set_vendor_id(conf, s->api.vendor_id(s->m));
    pci_config_set_device_id(conf, s->api.device_id(s->m));
    pci_set_word(conf + PCI_SUBSYSTEM_VENDOR_ID, s->api.vendor_id(s->m));
    pci_set_word(conf + PCI_SUBSYSTEM_ID, s->api.device_id(s->m));
    pci_config_set_class(conf, (s->api.class_code(s->m) >> 8) & 0xffff);
    pci_config_set_prog_interface(conf, s->api.class_code(s->m) & 0xff);
    pci_config_set_revision(conf, s->api.revision ? s->api.revision(s->m) : 1);
    if (s->api.subsystem) {
        uint16_t svid = 0, ssid = 0;

        if (s->api.subsystem(s->m, &svid, &ssid)) {
            pci_set_word(conf + PCI_SUBSYSTEM_VENDOR_ID, svid);
            pci_set_word(conf + PCI_SUBSYSTEM_ID, ssid);
        }
    }
    pci_config_set_interrupt_pin(conf, s->caps.intx_pin);

    /* vendor area behaves like RAM unless the model claims it (as before) */
    memset(pdev->wmask + PCI_CONFIG_HEADER_SIZE, 0xff,
           PCI_CONFIG_SPACE_SIZE - PCI_CONFIG_HEADER_SIZE);

    s->ap_enabled = s->aperture_fast && s->api.aperture_info &&
                    s->api.aperture_runs &&
                    s->api.aperture_info(s->m, &s->ap) == 1 &&
                    s->ap.ap_bar < PCI_ROM_SLOT && s->ap.pte_bar < PCI_ROM_SLOT &&
                    s->ap.flush_bar < PCI_ROM_SLOT;

    if (!fsc_lmem_init(s, errp)) {
        goto fail;
    }

    /*
     * BAR register slots in use (a 64-bit BAR takes its own and the next
     * one): two BARs sharing a slot would alias each other's address
     * register, so the guest could never size or place one of them.
     */
    unsigned slots = s->lmem_on ? 3u << s->lmem.bar : 0;

    nbars = s->api.bar_count(s->m);
    for (int i = 0; i < nbars; i++) {
        fakegpu_bar bi = { 0 };
        uint8_t type = PCI_BASE_ADDRESS_SPACE_MEMORY;
        FscBar *b;
        g_autofree char *name = NULL;

        s->api.bar_info(s->m, i, &bi);
        bool is_io = bi.flags & FAKEGPU_BAR_IO;

        if (bi.index >= PCI_ROM_SLOT || bi.size == 0 ||
            (bi.size & (bi.size - 1)) || (bi.is64 && bi.index >= 5) ||
            (is_io && (bi.is64 || bi.prefetch || bi.size < 4 ||
                       bi.size > 256))) {
            FSC_ERR(errp, s, "model BAR %d: bad index %u / "
                       "size 0x%" PRIx64, i, bi.index, bi.size);
            goto fail;
        }
        if (s->lmem_on && bi.index == s->lmem.bar) {
            continue;       /* the host owns the LMEM BAR (ABI: ignored) */
        }
        unsigned need = (bi.is64 ? 3u : 1u) << bi.index;
        if (slots & need) {
            FSC_ERR(errp, s, "model BAR %u%s overlaps %s (BAR register "
                       "slots %#x in use; a 64-bit BAR takes two)", bi.index,
                       bi.is64 ? " (64-bit)" : "",
                       s->lmem_on && (need & (3u << s->lmem.bar)) ?
                       "the LMEM BAR" : "another BAR", slots);
            goto fail;
        }
        slots |= need;
        b = &s->bars[bi.index];
        b->s = s;
        b->index = bi.index;
        name = g_strdup_printf("fsc-pci-model.bar%u", bi.index);
        memory_region_init_io(&b->mr, OBJECT(s->dev),
                              is_io ? &fsc_io_bar_ops : &fsc_bar_ops, b, name,
                              bi.size);
        if (is_io) {
            pci_register_bar(pdev, bi.index, PCI_BASE_ADDRESS_SPACE_IO, &b->mr);
            continue;
        }
        if (bi.is64) {
            type |= PCI_BASE_ADDRESS_MEM_TYPE_64;
        }
        if (bi.prefetch) {
            type |= PCI_BASE_ADDRESS_MEM_PREFETCH;
        }
        if (s->api.bar_ram_alias &&
            s->api.bar_ram_alias(s->m, bi.index, &b->ra_off, &b->ra_gpa,
                                 &b->ra_len) == 1) {
            int ri;

            if (b->ra_off < bi.size) {
                b->ra_len = MIN(b->ra_len, bi.size - b->ra_off);
            }
            if (b->ra_off >= bi.size || !b->ra_len ||
                ((b->ra_off | b->ra_gpa | b->ra_len) & (FSC_PAGE - 1)) ||
                !fsc_ram_lookup(s, b->ra_gpa, b->ra_len, &ri)) {
                FSC_ERR(errp, s, "BAR %u RAM alias +0x%" PRIx64 " -> 0x%"
                           PRIx64 "+0x%" PRIx64 ": must be 4 KiB aligned, "
                           "inside the BAR and inside one guest RAM region",
                           bi.index, b->ra_off, b->ra_gpa, b->ra_len);
                goto fail;
            }
            g_autofree char *aname = g_strdup_printf("fsc-pci-model.bar%u-ram",
                                                     bi.index);
            memory_region_init_alias(&b->ram_alias, OBJECT(s->dev), aname,
                                     s->ram_mr[ri],
                                     b->ra_gpa - s->ram_start[ri], b->ra_len);
            b->has_ram_alias = true;
        }
        if (b->has_ram_alias || (s->ap_enabled && bi.index == s->ap.ap_bar) ||
            ((s->caps.flags & FSC_CAP_MSIX) &&
             (bi.index == s->caps.msix_table_bar ||
              bi.index == s->caps.msix_pba_bar))) {
            /* container: model MMIO at priority 0, RAM aliases (aperture)
             * or MSI-X table/PBA (msix_init) overlaid on top */
            g_autofree char *cname = g_strdup_printf("fsc-pci-model.bar%u-container",
                                                     bi.index);
            memory_region_init(&b->container, OBJECT(s->dev), cname, bi.size);
            memory_region_add_subregion_overlap(&b->container, 0, &b->mr, 0);
            b->has_container = true;
            if (b->has_ram_alias) {
                memory_region_add_subregion_overlap(&b->container, b->ra_off,
                                                    &b->ram_alias, 1);
                FSC_INFO(s, "BAR %u [0x%" PRIx64 ", 0x%" PRIx64 ") is guest "
                         "RAM at 0x%" PRIx64, bi.index, b->ra_off,
                         b->ra_off + b->ra_len, b->ra_gpa);
            }
            if (s->ap_enabled && bi.index == s->ap.ap_bar) {
                s->ap_size = bi.size;
            }
            pci_register_bar(pdev, bi.index, type, &b->container);
        } else {
            pci_register_bar(pdev, bi.index, type, &b->mr);
        }
    }
    if (s->lmem_on) {
        if (s->ap_enabled && (s->ap.ap_bar == s->lmem.bar ||
                              s->ap.pte_bar == s->lmem.bar)) {
            FSC_WARN(s, "aperture BAR is the LMEM BAR; fast path off");
            s->ap_enabled = false;
        }
        fsc_lmem_register(s);
    }
    if (s->ap_enabled) {
        if (!s->bars[s->ap.ap_bar].s || !s->bars[s->ap.pte_bar].s) {
            FSC_WARN(s, "aperture BARs %u/%u not declared; "
                        "fast path off", s->ap.ap_bar, s->ap.pte_bar);
            s->ap_enabled = false;
        } else {
            s->ap_pte_end = s->ap.pte_off + (s->ap_size / FSC_PAGE) * 8;
            if (!s->api.aperture_watch ||
                s->api.aperture_watch(s->m, &s->ap_watch) != 1 ||
                s->ap_watch.bar >= PCI_ROM_SLOT) {
                memset(&s->ap_watch, 0, sizeof s->ap_watch);
            }
            if (s->ap_watch.len) {
                FSC_INFO(s, "aperture: writes to BAR%u+0x%" PRIx64 "..+0x%" PRIx64
                            " (fences) invalidate runs", s->ap_watch.bar,
                         s->ap_watch.off, s->ap_watch.len);
            }
            s->ap_runs = g_array_new(false, false, sizeof(FscApRun));
            s->ap_alias = g_new0(MemoryRegion, FSC_AP_MAX_ALIASES);
            s->ap_dirty = true;
            FSC_INFO(s, "aperture fast path: BAR%u (0x%" PRIx64
                        " bytes) via PTEs at BAR%u+0x%" PRIx64 ", flush at "
                        "BAR%u+0x%" PRIx64, s->ap.ap_bar, s->ap_size,
                        s->ap.pte_bar, s->ap.pte_off, s->ap.flush_bar,
                        s->ap.flush_off);
        }
    }

    if (!fsc_init_caps(s, errp)) {
        goto fail;
    }

    if (!fsc_reserve_stolen(s, errp)) {
        goto fail;
    }

    FSC_INFO(s, "model %s: %04x:%04x class %06x, %d BAR(s), "
                "%d RAM region(s), %d arg(s)", s->model_path,
                s->api.vendor_id(s->m), s->api.device_id(s->m),
                s->api.class_code(s->m), nbars, s->host.ram_region_count,
                s->argc);
    fsc_core_realize_end(s);
    return;

fail:
    fsc_cleanup(s);
}

static void fsc_pci_model_exit(PCIDevice *pdev)
{
    fsc_cleanup(fsc_core(OBJECT(pdev)));
}

static void fsc_pci_model_reset_hold(Object *obj, ResetType type)
{
    FscModel *s = fsc_core(obj);

    s->intx_level = false;
    for (int i = 0; i < FSC_AUX_GSI_N; i++) {
        if (s->aux_irq[i]) {
            qemu_set_irq(s->aux_irq[i], 0);    /* deassert on reset */
        }
    }
    if (s->gpe_ar && s->gpe_level) {
        s->gpe_level = false;
        acpi_gpe_set_input(s->gpe_ar, *s->gpe_sci, s->aux_gpe, false);
    }
    if (s->pdev) {
        fsc_lmem_reset(s);
    }
    if (s->m) {
        s->api.reset(s->m);
        fsc_ap_rebuild(s);
    }
}

/* properties of both device types (fields live in ->core) */
#define FSC_CORE_PROPS(T)                                                    \
    DEFINE_PROP_STRING("model", T, core.model_path),                        \
    DEFINE_PROP_STRING("args", T, core.args),                               \
    DEFINE_PROP_UINT64("stolen-base", T, core.stolen_base, 0),              \
    DEFINE_PROP_SIZE("stolen-size", T, core.stolen_size, 0),                \
    DEFINE_PROP_BOOL("stolen-e820", T, core.stolen_e820, true),             \
    DEFINE_PROP_BOOL("stolen-tolud", T, core.stolen_tolud, true),           \
    DEFINE_PROP_ON_OFF_AUTO("isolate", T, core.isolate, ON_OFF_AUTO_AUTO),  \
    DEFINE_PROP_STRING("log", T, core.log_path),                            \
    DEFINE_PROP_UINT32("aux-gsi", T, core.aux_gsi[0], UINT32_MAX),          \
    DEFINE_PROP_UINT32("aux-gsi1", T, core.aux_gsi[1], UINT32_MAX),         \
    DEFINE_PROP_UINT32("aux-gsi2", T, core.aux_gsi[2], UINT32_MAX),         \
    DEFINE_PROP_UINT32("aux-gsi3", T, core.aux_gsi[3], UINT32_MAX),         \
    DEFINE_PROP_UINT32("aux-gpe", T, core.aux_gpe, UINT32_MAX),             \
    DEFINE_PROP_UINT64("aux-mmio-base", T, core.aux_mmio_base, UINT64_MAX), \
    DEFINE_NIC_PROPERTIES(T, core.nic_conf)

static const Property fsc_pci_model_properties[] = {
    FSC_CORE_PROPS(FscPciModelState),
    DEFINE_PROP_BOOL("aperture-fast", FscPciModelState, core.aperture_fast,
                     true),
    DEFINE_PROP_ON_OFF_AUTO("express", FscPciModelState, core.express,
                            ON_OFF_AUTO_AUTO),
};

static const Property fsc_platform_model_properties[] = {
    FSC_CORE_PROPS(FscPlatformModelState),
};

/*
 * PCI Express or conventional is decided before PCI registration (it sizes
 * config space): express=auto follows the bus (q35: PCIe; i440fx:
 * conventional, the original behaviour).  The PCIe capability itself is
 * config bytes the model serves.
 */
/*
 * Runtime control channel: qom-set /machine/peripheral/<id> ctl "<cmd>"
 * hands the string to fakegpu_control (under the BQL: QMP/HMP run in the
 * main loop with it held).  A missing export or a nonzero return fails the
 * qom-set.  qom-get returns the last command and its result.
 */
static char *fsc_ctl_get(Object *obj, Error **errp)
{
    FscModel *s = fsc_core(obj);

    return g_strdup(s->ctl_last ? s->ctl_last : "");
}

/* run one command now; returns the model's rc (or -1000 if impossible) */
static int fsc_ctl_exec(FscModel *s, const char *cmd, Error **errp)
{
    int rc;

    if (!s->dev->realized || !s->m) {
        error_setg(errp, "%s: ctl: device not running", FSC_TN(s));
        return -1000;
    }
    if (!s->api.control) {
        error_setg(errp, "%s: ctl: model %s has no fakegpu_control export",
                   FSC_TN(s), s->model_path);
        return -1000;
    }
    rc = s->api.control(s->m, cmd);
    g_free(s->ctl_last);
    s->ctl_last = g_strdup_printf("%s -> %d", cmd, rc);
    FSC_INFO(s, "ctl \"%s\" -> %d", cmd, rc);
    if (rc) {
        error_setg(errp, "%s: ctl \"%s\" failed: %d", FSC_TN(s), cmd, rc);
    }
    return rc;
}

/* replay chardev front end: one command per '\n'-terminated line */
static int fsc_ctl_can_read(void *opaque)
{
    return 4096;
}

static void fsc_ctl_read(void *opaque, const uint8_t *buf, int size)
{
    FscModel *s = opaque;

    for (int i = 0; i < size; i++) {
        if (buf[i] != '\n') {
            g_string_append_c(s->ctl_buf, buf[i]);
            continue;
        }
        Error *err = NULL;
        fsc_ctl_exec(s, s->ctl_buf->str, &err);
        if (err) {
            FSC_WARN(s, "%s", error_get_pretty(err));
            error_free(err);
        }
        g_string_truncate(s->ctl_buf, 0);
    }
}

/* under -icount rr=record|replay: a replay-registered chardev per instance
 * (created in the same order on record and replay: same command line) */
static bool fsc_ctl_replay_init(FscModel *s, Error **errp)
{
    g_autofree char *label = NULL;

    if (replay_mode == REPLAY_MODE_NONE) {
        return true;
    }
    label = g_strdup_printf("fsc-ctl-%s", s->instance_id);
    s->ctl_chr = qemu_chr_new(label, "null", NULL);
    if (!s->ctl_chr || !qemu_chr_fe_init(&s->ctl_be, s->ctl_chr, errp)) {
        FSC_ERR(errp, s, "record/replay: cannot create ctl chardev %s", label);
        return false;
    }
    s->ctl_buf = g_string_new(NULL);
    qemu_chr_fe_set_handlers(&s->ctl_be, fsc_ctl_can_read, fsc_ctl_read,
                             NULL, NULL, s, NULL, true);
    FSC_INFO(s, "record/replay %s: ctl commands go through chardev %s",
             replay_mode == REPLAY_MODE_RECORD ? "record" : "replay", label);
    return true;
}

static void fsc_ctl_set(Object *obj, const char *cmd, Error **errp)
{
    FscModel *s = fsc_core(obj);
    g_autofree char *unq = NULL;
    g_autofree char *line = NULL;
    size_t n = strlen(cmd);

    /* HMP passes the rest of the line verbatim: accept ctl "<cmd>" too */
    if (n >= 2 && cmd[0] == '"' && cmd[n - 1] == '"') {
        unq = g_strndup(cmd + 1, n - 2);
        cmd = unq;
    }
    if (!s->ctl_chr) {
        fsc_ctl_exec(s, cmd, errp);     /* synchronous: rc -> qom-set */
        return;
    }
    /*
     * record/replay: deliver at a deterministic point (the next replay
     * checkpoint) via the replay chardev; the qom-set returns before the
     * command runs, its result goes to the log and qom-get.  On replay the
     * live command is ignored -- the recorded one is re-delivered.
     */
    if (strchr(cmd, '\n')) {
        error_setg(errp, "%s: ctl: newline in command", FSC_TN(s));
        return;
    }
    if (!s->dev->realized || !s->m) {
        error_setg(errp, "%s: ctl: device not running", FSC_TN(s));
        return;
    }
    if (!s->api.control) {
        error_setg(errp, "%s: ctl: model %s has no fakegpu_control export",
                   FSC_TN(s), s->model_path);
        return;
    }
    if (replay_mode == REPLAY_MODE_PLAY) {
        FSC_INFO(s, "replay: live ctl \"%s\" ignored (recorded commands are "
                 "re-delivered from the log)", cmd);
        return;
    }
    line = g_strdup_printf("%s\n", cmd);
    qemu_chr_be_write(s->ctl_chr, (const uint8_t *)line, strlen(line));
}

static DeviceRealize fsc_parent_realize;

/* identity, log file; first thing either device type does */
static bool fsc_core_preinit(FscModel *s, DeviceState *dev, PCIDevice *pdev,
                             Error **errp)
{
    static unsigned instances;
    const char *tn = object_get_typename(OBJECT(dev));

    s->dev = dev;
    s->pdev = pdev;
    instances++;
    s->memfd = -1;
    s->name = dev->id ? g_strdup_printf("%s[%s]", tn, dev->id) : g_strdup(tn);
    s->instance_id = dev->id ? g_strdup(dev->id)
                             : g_strdup_printf("%s.%u", tn, instances - 1);
    if (s->log_path) {
        s->log_file = fopen(s->log_path, "a");
        if (!s->log_file) {
            FSC_ERR(errp, s, "log=%s: %s", s->log_path, strerror(errno));
            return false;
        }
        setvbuf(s->log_file, NULL, _IOLBF, 0);
    }
    return true;
}

static void fsc_qdev_realize(DeviceState *dev, Error **errp)
{
    FscModel *s = fsc_core(OBJECT(dev));
    PCIDevice *pdev = PCI_DEVICE(dev);

    if (!fsc_core_preinit(s, dev, pdev, errp)) {
        return;
    }

    if (s->express == ON_OFF_AUTO_ON ||
        (s->express == ON_OFF_AUTO_AUTO &&
         pci_bus_is_express(pci_get_bus(pdev)))) {
        pdev->cap_present |= QEMU_PCI_CAP_EXPRESS;
    } else {
        pdev->cap_present &= ~QEMU_PCI_CAP_EXPRESS;
    }
    fsc_parent_realize(dev, errp);
}

static void fsc_pci_model_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    PCIDeviceClass *k = PCI_DEVICE_CLASS(klass);
    ResettableClass *rc = RESETTABLE_CLASS(klass);

    k->realize = fsc_pci_model_realize;
    k->exit = fsc_pci_model_exit;
    k->config_read = fsc_config_read;
    k->config_write = fsc_config_write;
    /* placeholders; realize overwrites them with the model's values */
    k->vendor_id = PCI_VENDOR_ID_INTEL;
    k->device_id = 0x4680;
    k->class_id = PCI_CLASS_OTHERS;
    rc->phases.hold = fsc_pci_model_reset_hold;
    device_class_set_parent_realize(dc, fsc_qdev_realize, &fsc_parent_realize);
    object_class_property_add_str(klass, "ctl", fsc_ctl_get, fsc_ctl_set);
    object_class_property_set_description(klass, "ctl",
        "runtime command for the model (fakegpu_control), e.g. via qom-set");
    dc->desc = "fsc PCI(e) device backed by a dlopen()ed device model";
    dc->hotpluggable = false;
    device_class_set_props(dc, fsc_pci_model_properties);
    set_bit(DEVICE_CATEGORY_MISC, dc->categories);
}

/* The original name: identical device, listed as a display device. */
static void fsc_intel_gpu_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    PCIDeviceClass *k = PCI_DEVICE_CLASS(klass);

    k->class_id = PCI_CLASS_DISPLAY_VGA;
    dc->desc = "fsc fake Intel GPU (fsc-pci-model with a GPU model)";
    clear_bit(DEVICE_CATEGORY_MISC, dc->categories);
    set_bit(DEVICE_CATEGORY_DISPLAY, dc->categories);
}

/* display-audio link for the hda-intel-hdmi codec (hw/display/fsc_audio.h) */
int fsc_model_audio_pin(Object *obj, int trans, uint32_t *flags,
                        uint8_t *eld, int eld_max)
{
    FscModel *s = obj ? fsc_core(obj) : NULL;

    if (!s || !s->m || !s->started || !s->api.audio_pin) {
        return -2;
    }
    return s->api.audio_pin(s->m, trans, flags, eld, eld_max);
}

static const TypeInfo fsc_pci_model_types[] = {
    {
        .name          = TYPE_FSC_PCI_MODEL,
        .parent        = TYPE_PCI_DEVICE,
        .instance_size = sizeof(FscPciModelState),
        .class_init    = fsc_pci_model_class_init,
        .interfaces    = (const InterfaceInfo[]) {
            /* hybrid: express or not is decided per instance (express=) */
            { INTERFACE_CONVENTIONAL_PCI_DEVICE },
            { INTERFACE_PCIE_DEVICE },
            { },
        },
    },
    {
        .name          = TYPE_FSC_INTEL_GPU,
        .parent        = TYPE_FSC_PCI_MODEL,
        .class_init    = fsc_intel_gpu_class_init,
    },
};

DEFINE_TYPES(fsc_pci_model_types)

/* ------------------------------------------- fsc-platform-model (ISA bus) */

static void fsc_platform_realize(DeviceState *dev, Error **errp)
{
    FscModel *s = fsc_core(OBJECT(dev));

    if (!fsc_core_preinit(s, dev, NULL, errp)) {
        return;
    }
    if (!fsc_core_realize_begin(s, errp)) {
        fsc_cleanup(s);
        return;
    }
    if (!fsc_reserve_stolen(s, errp)) {
        fsc_cleanup(s);
        return;
    }
    FSC_INFO(s, "platform model %s (no PCI function): %d aux I/O, %d aux "
             "MMIO window(s), %d arg(s)", s->model_path, s->aux_io_n,
             s->aux_mmio_n, s->argc);
    fsc_core_realize_end(s);
}

static void fsc_platform_unrealize(DeviceState *dev)
{
    fsc_cleanup(fsc_core(OBJECT(dev)));
}

static void fsc_platform_model_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    ResettableClass *rc = RESETTABLE_CLASS(klass);

    dc->realize = fsc_platform_realize;
    dc->unrealize = fsc_platform_unrealize;
    rc->phases.hold = fsc_pci_model_reset_hold;
    object_class_property_add_str(klass, "ctl", fsc_ctl_get, fsc_ctl_set);
    object_class_property_set_description(klass, "ctl",
        "runtime command for the model (fakegpu_control), e.g. via qom-set");
    dc->desc = "fsc platform (LPC/ISA, no PCI function) device backed by a "
               "dlopen()ed model";
    dc->hotpluggable = false;
    device_class_set_props(dc, fsc_platform_model_properties);
    set_bit(DEVICE_CATEGORY_MISC, dc->categories);
}

static const TypeInfo fsc_platform_model_info = {
    .name          = TYPE_FSC_PLATFORM_MODEL,
    .parent        = TYPE_ISA_DEVICE,
    .instance_size = sizeof(FscPlatformModelState),
    .class_init    = fsc_platform_model_class_init,
};

static void fsc_platform_register(void)
{
    type_register_static(&fsc_platform_model_info);
}
type_init(fsc_platform_register)

/* ------------------------------------------------ fsc-usb-model (USB bus)
 *
 * A USB device whose wire protocol lives in the model (fsc_usb_model.h,
 * track W).  The model answers every EP0 request; QEMU's endpoint table is
 * rebuilt from the model's configuration descriptor whenever the guest
 * selects a configuration or an alternate setting.  Host callbacks that
 * would re-enter the model (wakeup -> the HCD retries a transfer at once,
 * attach/detach -> port events) are queued and run from a replay BH.
 */

#define FSC_USB_CFG_MAX   65536
#define FSC_USB_SCRATCH   (64 * 1024)

typedef struct FscUsbApi {
    typeof(fsc_usb_get_info)    *get_info;
    typeof(fsc_usb_attach_host) *attach_host;
    typeof(fsc_usb_control)     *control;
    typeof(fsc_usb_data)        *data;
    typeof(fsc_usb_config_desc) *config_desc;
    typeof(fsc_usb_port_reset)  *port_reset;    /* optional */
    typeof(fsc_usb_attached)    *attached;      /* optional */
    typeof(fsc_usb_cancel)      *cancel;        /* optional */
} FscUsbApi;

OBJECT_DECLARE_SIMPLE_TYPE(FscUsbModelState, FSC_USB_MODEL)

struct FscUsbModelState {
    USBDevice parent_obj;
    FscModel core;
    FscUsbApi uapi;
    fsc_usb_info info;
    fsc_usb_host uhost;
    QEMUBH *bh;
    uint32_t wake_in, wake_out;     /* bit n: EP n wakeup pending */
    int want_attach;                /* -1 none, 0 unplug, 1 plug */
    bool want_rwakeup;
    int config;                     /* bConfigurationValue, 0 = none */
    uint8_t alt[USB_MAX_INTERFACES];
    uint8_t *scratch;
    uint64_t st_ctrl, st_data, st_nak, st_stall;
};

static FscModel *fsc_usb_core(Object *obj)
{
    FscUsbModelState *u = (FscUsbModelState *)
        object_dynamic_cast(obj, TYPE_FSC_USB_MODEL);
    return u ? &u->core : NULL;
}

static FscUsbModelState *fsc_usb_of(void *opaque)
{
    FscModel *s = opaque;
    return container_of(s, FscUsbModelState, core);
}

static void fsc_usb_kick(FscUsbModelState *u)
{
    if (u->bh) {
        replay_bh_schedule_event(u->bh);
    }
}

static void fsc_usb_host_wakeup(void *opaque, int ep)
{
    FscUsbModelState *u = fsc_usb_of(opaque);
    int n = ep & 0x0f;

    if (ep & USB_DIR_IN) {
        u->wake_in |= 1u << n;
    } else {
        u->wake_out |= 1u << n;
    }
    fsc_usb_kick(u);
}

static void fsc_usb_host_set_attached(void *opaque, int attached)
{
    FscUsbModelState *u = fsc_usb_of(opaque);

    u->want_attach = attached ? 1 : 0;
    fsc_usb_kick(u);
}

static int fsc_usb_host_attached(void *opaque)
{
    return fsc_usb_of(opaque)->parent_obj.attached ? 1 : 0;
}

static int fsc_usb_host_speed(void *opaque)
{
    USBDevice *dev = &fsc_usb_of(opaque)->parent_obj;
    return dev->attached ? dev->speed : -1;
}

static void fsc_usb_host_remote_wakeup(void *opaque)
{
    FscUsbModelState *u = fsc_usb_of(opaque);

    u->want_rwakeup = true;
    fsc_usb_kick(u);
}

static int64_t fsc_usb_host_uframe(void *opaque)
{
    return qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) / 125000;
}

static void fsc_usb_notify_attached(FscUsbModelState *u)
{
    USBDevice *dev = &u->parent_obj;

    if (u->core.m && u->uapi.attached) {
        u->uapi.attached(u->core.m, dev->attached ? dev->speed : -1);
    }
}

static void fsc_usb_bh(void *opaque)
{
    FscUsbModelState *u = opaque;
    USBDevice *dev = &u->parent_obj;
    int want = u->want_attach;

    u->want_attach = -1;
    if (want == 0 && dev->attached) {
        usb_device_detach(dev);
        u->config = 0;
        memset(u->alt, 0, sizeof(u->alt));
        FSC_INFO(&u->core, "cable unplugged (model)");
        fsc_usb_notify_attached(u);
    } else if (want == 1 && !dev->attached && dev->port) {
        Error *err = NULL;
        usb_device_attach(dev, &err);       /* -> handle_attach -> model */
        if (err) {
            FSC_WARN(&u->core, "re-attach failed: %s",
                     error_get_pretty(err));
            error_free(err);
        } else {
            FSC_INFO(&u->core, "cable plugged (model), speed %d",
                     dev->speed);
        }
    }
    if (!dev->attached) {
        u->wake_in = u->wake_out = 0;
        u->want_rwakeup = false;
        return;
    }
    if (u->want_rwakeup) {
        u->want_rwakeup = false;
        if (dev->remote_wakeup && dev->port && dev->port->ops->wakeup) {
            dev->port->ops->wakeup(dev->port);
        }
    }
    for (int n = 1; n < USB_MAX_ENDPOINTS; n++) {
        if (u->wake_in & (1u << n)) {
            u->wake_in &= ~(1u << n);
            usb_wakeup(usb_ep_get(dev, USB_TOKEN_IN, n), 0);
        }
        if (u->wake_out & (1u << n)) {
            u->wake_out &= ~(1u << n);
            usb_wakeup(usb_ep_get(dev, USB_TOKEN_OUT, n), 0);
        }
    }
}

/* QEMU's endpoint table from the model's configuration descriptor and the
 * current alternate setting of every interface. */
static void fsc_usb_rebuild_eps(FscUsbModelState *u)
{
    USBDevice *dev = &u->parent_obj;
    g_autofree uint8_t *buf = NULL;
    int n, cur_if = -1, nif = 0;
    bool active = false;

    usb_ep_reset(dev);
    dev->ninterfaces = 0;
    if (!u->config || !u->core.m) {
        return;
    }
    buf = g_malloc(FSC_USB_CFG_MAX);
    n = u->uapi.config_desc(u->core.m, u->config, buf, FSC_USB_CFG_MAX);
    if (n <= 0 || n > FSC_USB_CFG_MAX) {
        FSC_WARN(&u->core, "config %d: model returned %d bytes", u->config, n);
        return;
    }
    for (int off = 0; off + 2 <= n;) {
        uint8_t len = buf[off], type = buf[off + 1];
        if (len < 2 || off + len > n) {
            FSC_WARN(&u->core, "config %d: bad descriptor at %d", u->config,
                     off);
            break;
        }
        if (type == USB_DT_INTERFACE && len >= 9) {
            cur_if = buf[off + 2];
            active = cur_if < USB_MAX_INTERFACES &&
                     u->alt[cur_if] == buf[off + 3];
            if (cur_if + 1 > nif) {
                nif = cur_if + 1;
            }
        } else if (type == USB_DT_ENDPOINT && len >= 7 && active) {
            uint8_t addr = buf[off + 2], attr = buf[off + 3];
            uint16_t mps = buf[off + 4] | (buf[off + 5] << 8);
            int pid = (addr & USB_DIR_IN) ? USB_TOKEN_IN : USB_TOKEN_OUT;
            int ep = addr & 0x0f;
            if (ep) {
                usb_ep_set_type(dev, pid, ep, attr & 0x03);
                usb_ep_set_ifnum(dev, pid, ep, cur_if);
                usb_ep_set_max_packet_size(dev, pid, ep, mps);
            }
        }
        off += len;
    }
    dev->ninterfaces = MIN(nif, USB_MAX_INTERFACES);
}

static int fsc_usb_status(int rc)
{
    switch (rc) {
    case FSC_USB_NAK:    return USB_RET_NAK;
    case FSC_USB_BABBLE: return USB_RET_BABBLE;
    case FSC_USB_IOERR:  return USB_RET_IOERROR;
    default:             return USB_RET_STALL;
    }
}

static void fsc_usb_handle_control(USBDevice *dev, USBPacket *p, int request,
                                   int value, int index, int length,
                                   uint8_t *data)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);
    bool in = request & (USB_DIR_IN << 8);
    uint8_t setup[8];
    int rc;

    if (!u->core.m || !u->core.started) {
        p->status = USB_RET_STALL;
        return;
    }
    /*
     * Rebuild the SETUP packet from the arguments, not dev->setup_buf: HCDs
     * also call handle_control directly (xHCI's Address Device sends
     * SET_ADDRESS that way), and then setup_buf holds the previous request.
     */
    setup[0] = request >> 8;
    setup[1] = request & 0xff;
    stw_le_p(&setup[2], value);
    stw_le_p(&setup[4], index);
    stw_le_p(&setup[6], length);
    u->st_ctrl++;
    rc = u->uapi.control(u->core.m, setup, data, length);
    if (rc < 0) {
        u->st_stall++;
        p->status = fsc_usb_status(rc == FSC_USB_NAK ? FSC_USB_STALL : rc);
        return;
    }
    if (in) {
        p->actual_length = MIN(rc, length);
        return;
    }
    /* host-to-device requests the model accepted: QEMU bookkeeping */
    switch (request) {
    case DeviceOutRequest | USB_REQ_SET_ADDRESS:
        dev->addr = value;
        break;
    case DeviceOutRequest | USB_REQ_SET_CONFIGURATION:
        u->config = value & 0xff;
        dev->configuration = u->config;
        memset(u->alt, 0, sizeof(u->alt));
        memset(dev->altsetting, 0, sizeof(dev->altsetting));
        fsc_usb_rebuild_eps(u);
        break;
    case InterfaceOutRequest | USB_REQ_SET_INTERFACE:
        if (index >= 0 && index < USB_MAX_INTERFACES) {
            int old = u->alt[index];
            u->alt[index] = value;
            dev->altsetting[index] = value;
            fsc_usb_rebuild_eps(u);
            usb_device_set_interface(dev, index, old, value);
        }
        break;
    case DeviceOutRequest | USB_REQ_SET_FEATURE:
        if (value == USB_DEVICE_REMOTE_WAKEUP) {
            dev->remote_wakeup = 1;
        }
        break;
    case DeviceOutRequest | USB_REQ_CLEAR_FEATURE:
        if (value == USB_DEVICE_REMOTE_WAKEUP) {
            dev->remote_wakeup = 0;
        }
        break;
    case EndpointOutRequest | USB_REQ_CLEAR_FEATURE:
        if (value == 0 /* ENDPOINT_HALT */ && (index & 0x0f)) {
            usb_ep_set_halted(dev, (index & USB_DIR_IN) ? USB_TOKEN_IN
                                                        : USB_TOKEN_OUT,
                              index & 0x0f, false);
        }
        break;
    }
    p->actual_length = 0;
}

static void fsc_usb_handle_data(USBDevice *dev, USBPacket *p)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);
    bool in = p->pid == USB_TOKEN_IN;
    int ep = p->ep->nr | (in ? USB_DIR_IN : 0);
    bool iso = p->ep->type == USB_ENDPOINT_XFER_ISOC;
    size_t len = p->iov.size;
    g_autofree uint8_t *big = NULL;
    uint8_t *buf = u->scratch;
    int rc;

    if (!u->core.m || !u->core.started) {
        p->status = USB_RET_STALL;
        return;
    }
    if (len > FSC_USB_SCRATCH) {
        buf = big = g_malloc(len);
    }
    if (!in) {
        usb_packet_copy(p, buf, len);
    }
    u->st_data++;
    rc = u->uapi.data(u->core.m, ep, buf, len, iso ? FSC_USB_XF_ISO : 0);
    if (rc == FSC_USB_NAK && iso) {
        rc = 0;                 /* iso never NAKs: an empty (micro)frame */
    }
    if (rc < 0) {
        if (rc == FSC_USB_NAK) {
            u->st_nak++;
        } else {
            u->st_stall++;
        }
        p->status = fsc_usb_status(rc);
        if (!in) {
            p->actual_length = 0;
        }
        return;
    }
    if (in) {
        if ((size_t)rc > len) {
            usb_packet_copy(p, buf, len);
            p->status = USB_RET_BABBLE;
            return;
        }
        usb_packet_copy(p, buf, rc);
    }
}

static void fsc_usb_handle_reset(USBDevice *dev)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);

    u->config = 0;
    dev->configuration = 0;
    memset(u->alt, 0, sizeof(u->alt));
    memset(dev->altsetting, 0, sizeof(dev->altsetting));
    usb_ep_reset(dev);
    if (!u->core.m) {
        return;
    }
    if (u->uapi.port_reset) {
        u->uapi.port_reset(u->core.m);
    } else {
        u->core.api.reset(u->core.m);
    }
}

static void fsc_usb_handle_attach(USBDevice *dev)
{
    fsc_usb_notify_attached(FSC_USB_MODEL(dev));
}

static void fsc_usb_cancel_packet(USBDevice *dev, USBPacket *p)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);

    if (u->core.m && u->uapi.cancel) {
        u->uapi.cancel(u->core.m, p->ep->nr |
                       (p->pid == USB_TOKEN_IN ? USB_DIR_IN : 0));
    }
}

static void fsc_usb_realize(USBDevice *dev, Error **errp)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);
    FscModel *s = &u->core;

    if (!fsc_core_preinit(s, DEVICE(dev), NULL, errp)) {
        return;
    }
    s->udev = dev;
    u->want_attach = -1;
    if (!fsc_core_realize_begin(s, errp)) {
        fsc_cleanup(s);
        return;
    }
#define FSC_USYM(field, name, req)                                          \
    do {                                                                    \
        *(void **)&u->uapi.field = dlsym(s->dl, name);                      \
        if ((req) && !u->uapi.field) {                                      \
            FSC_ERR(errp, s, "%s: missing symbol %s", s->model_path, name); \
            fsc_cleanup(s);                                                 \
            return;                                                         \
        }                                                                   \
    } while (0)
    FSC_USYM(get_info, "fsc_usb_get_info", true);
    FSC_USYM(attach_host, "fsc_usb_attach_host", true);
    FSC_USYM(control, "fsc_usb_control", true);
    FSC_USYM(data, "fsc_usb_data", true);
    FSC_USYM(config_desc, "fsc_usb_config_desc", true);
    FSC_USYM(port_reset, "fsc_usb_port_reset", false);
    FSC_USYM(attached, "fsc_usb_attached", false);
    FSC_USYM(cancel, "fsc_usb_cancel", false);
#undef FSC_USYM
    u->info.size = sizeof(u->info);
    if (u->uapi.get_info(s->m, &u->info) != 1 ||
        u->info.abi != FSC_USB_MODEL_ABI ||
        !(u->info.speedmask & 0xf)) {
        FSC_ERR(errp, s, "%s: fsc_usb_get_info failed (abi %u, expected "
                "%u; speedmask 0x%x)", s->model_path, u->info.abi,
                FSC_USB_MODEL_ABI, u->info.speedmask);
        fsc_cleanup(s);
        return;
    }
    u->info.product[sizeof(u->info.product) - 1] = 0;
    dev->speedmask = u->info.speedmask & 0xf;
    if (u->info.product[0]) {
        pstrcpy(dev->product_desc, sizeof(dev->product_desc),
                u->info.product);
    }
    u->scratch = g_malloc(FSC_USB_SCRATCH);
    u->bh = qemu_bh_new_guarded(fsc_usb_bh, u, &DEVICE(dev)->mem_reentrancy_guard);
    u->uhost.size = sizeof(u->uhost);
    u->uhost.opaque = s;
    u->uhost.wakeup = fsc_usb_host_wakeup;
    u->uhost.set_attached = fsc_usb_host_set_attached;
    u->uhost.attached = fsc_usb_host_attached;
    u->uhost.speed = fsc_usb_host_speed;
    u->uhost.remote_wakeup = fsc_usb_host_remote_wakeup;
    u->uhost.uframe = fsc_usb_host_uframe;
    u->uapi.attach_host(s->m, &u->uhost);
    FSC_INFO(s, "usb model %s \"%s\": speedmask 0x%x, %d arg(s)",
             s->model_path, u->info.product, dev->speedmask, s->argc);
    fsc_core_realize_end(s);
}

static void fsc_usb_unrealize(USBDevice *dev)
{
    FscUsbModelState *u = FSC_USB_MODEL(dev);

    FSC_INFO(&u->core, "usb stats: %" PRIu64 " control, %" PRIu64 " data, %"
             PRIu64 " nak, %" PRIu64 " stall", u->st_ctrl, u->st_data,
             u->st_nak, u->st_stall);
    fsc_cleanup(&u->core);
    if (u->bh) {
        qemu_bh_delete(u->bh);
        u->bh = NULL;
    }
    g_free(u->scratch);
    u->scratch = NULL;
}

static const Property fsc_usb_model_properties[] = {
    FSC_CORE_PROPS(FscUsbModelState),
};

static void fsc_usb_model_class_init(ObjectClass *klass, const void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);
    USBDeviceClass *uc = USB_DEVICE_CLASS(klass);
    ResettableClass *rc = RESETTABLE_CLASS(klass);

    uc->realize = fsc_usb_realize;
    uc->unrealize = fsc_usb_unrealize;
    uc->product_desc = "fsc USB model";
    uc->handle_attach = fsc_usb_handle_attach;
    uc->handle_reset = fsc_usb_handle_reset;
    uc->handle_control = fsc_usb_handle_control;
    uc->handle_data = fsc_usb_handle_data;
    uc->cancel_packet = fsc_usb_cancel_packet;
    rc->phases.hold = fsc_pci_model_reset_hold;
    object_class_property_add_str(klass, "ctl", fsc_ctl_get, fsc_ctl_set);
    object_class_property_set_description(klass, "ctl",
        "runtime command for the model (fakegpu_control), e.g. via qom-set");
    dc->desc = "fsc USB device backed by a dlopen()ed model";
    device_class_set_props(dc, fsc_usb_model_properties);
    set_bit(DEVICE_CATEGORY_USB, dc->categories);
}

static const TypeInfo fsc_usb_model_info = {
    .name          = TYPE_FSC_USB_MODEL,
    .parent        = TYPE_USB_DEVICE,
    .instance_size = sizeof(FscUsbModelState),
    .class_init    = fsc_usb_model_class_init,
};

static void fsc_usb_register(void)
{
    type_register_static(&fsc_usb_model_info);
}
type_init(fsc_usb_register)
