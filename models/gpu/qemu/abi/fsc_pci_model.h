/*
 * fsc_pci_model.h -- generic PCI(e) device model ABI for the QEMU
 * `fsc-pci-model` device (`fsc-intel-gpu` is the same device under its old
 * name, kept so existing command lines work unchanged).
 *
 * DRAFT v3 (2026-12-14, track Q): v1 + network + per-instance log/id
 * (v2) + auxiliary GSI interrupt line (v3).  fsc_host_ext grows only at
 * the end; a model must check ext->size before using a newer field:
 *   v1 40 bytes (irq_mode .. opaque), v2 56 (log, instance_id),
 *   v3 64 (aux_irq_set_level).
 * Draft 4 adds the optional fakegpu_aux_mmio_* exports (no struct change);
 * draft 5 adds the optional fakegpu_control export (QOM property `ctl`);
 * draft 6 adds the optional fakegpu_aux_io_* exports (fixed I/O ports),
 * fsc_host_ext v6 = 72 bytes (gpe_set_level), and the device
 * `fsc-platform-model` (same host, ISA bus, no PCI function: see the end of
 * this file); draft 7 adds the optional fakegpu_audio_pin export (display
 * audio for the hda-intel-hdmi codec, track A); draft 8 adds the optional
 * fakegpu_aperture_watch export (fakegpu_model.h: fence registers whose
 * writes invalidate the aperture fast path, track G3).  USB device models
 * have their own sibling header, fsc_usb_model.h (fsc-usb-model, track W).
 * Draft 9 adds local memory (fakegpu_lmem_*, LMEM BAR, Resizable BAR;
 * track G6) and fsc_host_ext v9 = 80 bytes (lmem_discard).
 * Draft 10 adds aux-gsi1..aux-gsi3 (aux lines 1-3), the alternate host
 * bridge identity (fsc_host_ext v10 = 88 bytes: host_bridge_switch, and
 * fakegpu_hostcfg_read/_write; track AP), guest-RAM BAR aliases
 * (fakegpu_bar_ram_alias) and fakegpu_stolen_attach (track AV).
 * Record/replay (rules below) adds no ABI.  This is a strict superset of
 * fakegpu_model.h: a model .so exports the base fakegpu_* entry points
 * from that header (create/destroy/ids/BARs/config/BAR access/reset/start/
 * stop/timer/passed), and MAY export any of the optional symbols below.
 * The host resolves optional symbols with dlsym; an absent symbol means the
 * documented default, so every existing model keeps working unchanged.
 *
 * Threading: every model entry point is called with QEMU's BQL held (MMIO
 * from vCPU threads, timer/reset from the main loop).  Host callbacks must
 * be called from those same contexts (i.e. from inside a model entry
 * point), never from a thread of the model's own.
 *
 * Record/replay (QEMU -icount rr=record|replay; FSC_RR=record in the env for
 * fsc runs, see models/gpu/qemu/README.md) replays a run bit-identically when
 * the model is a pure function of its inputs through this ABI:
 *   - no threads of its own and no host-thread callbacks into the host;
 *   - time only from fakegpu_host.clock_now_ns (guest virtual clock), never
 *     the wall clock (clock_gettime, Stopwatch, DateTime.Now ...); timers
 *     only through timer_arm;
 *   - input only through entry points: MMIO/PIO/config, net_receive,
 *     on_timer, control (ctl is delivered through a replay event), and
 *     files read at fakegpu_create (they must be unchanged for a replay);
 *   - no randomness unless seeded from args.
 * Host-side outputs (logs, frame dumps, traces) are free to do anything.
 * The host routes its own deferred work (net flush) through replay BHs.
 */
#ifndef FSC_PCI_MODEL_H
#define FSC_PCI_MODEL_H

#include <stdint.h>
#include "fakegpu_model.h"

#define FSC_PCI_MODEL_ABI_DRAFT 9

/* ======================================================= identity (opt.) */

/* PCI revision ID (config 0x08).  Absent: 1.  (Declared in fakegpu_model.h:
 *   uint8_t fakegpu_revision(void *m);) */

/* Subsystem vendor/device ID (config 0x2c/0x2e).  Absent: 0/0. */
int      fakegpu_subsystem(void *m, uint16_t *svid, uint16_t *ssid); /* 1 = set */

/* ======================================================= capabilities (opt.)
 *
 * Layout of the capability list.  The host BUILDS the MSI and MSI-X
 * capabilities itself (QEMU's msi/msix code: mask/pending bits, MSI-X table
 * and PBA, message delivery), at the offsets the model chooses.  Every other
 * capability (PCI Express, Power Management, vendor-specific, ...) is plain
 * config bytes the model serves through fakegpu_config_read/_write.
 *
 * List order: config 0x34 -> host MSI-X (if any) -> host MSI (if any) ->
 * model_cap_head -> ... (the model's own "next" bytes) -> 0.  The model must
 * not place its capabilities over the host-built ones (MSI: 0x0a..0x18 bytes
 * depending on 64-bit / per-vector mask; MSI-X: 12 bytes).
 *
 * Config ownership: the host owns the standard header (0x00-0x3f) and the
 * bytes of the MSI/MSI-X capabilities; every other offset (0x40-0xff, and
 * 0x100-0xfff when the device is PCI Express, see below) is offered to
 * fakegpu_config_read first (1 = handled; 0 = QEMU's bytes, i.e. zero).
 * Every config write -- including header and MSI/MSI-X writes -- is
 * forwarded to fakegpu_config_write after QEMU has applied it.  So a PCIe
 * capability (e.g. at 0xa0: Device/Link Control/Status, Link Capabilities)
 * and PCIe extended capabilities at 0x100+ are entirely model-provided bytes.
 *
 * PCI Express: the QEMU property `express` (auto|on|off, default auto) makes
 * the function a PCIe function (4 KiB config space).  auto = PCIe when it is
 * plugged into a PCIe bus (q35), conventional on i440fx (where 0x100+ is
 * unreachable anyway).  Linux recognises a PCIe device purely from the
 * PCI_CAP_ID_EXP (0x10) capability in the list, so the model provides that.
 *
 * Absent export: MSI at 0x80, 1 vector, 64-bit, no per-vector mask; no
 * MSI-X; INTA#; no model capabilities chained (the pre-existing GPU layout).
 */
#define FSC_CAP_MSI   0x1u   /* host builds an MSI capability at msi_off     */
#define FSC_CAP_MSIX  0x2u   /* host builds an MSI-X capability at msix_off  */

typedef struct fsc_pci_caps {
    uint32_t size;            /* in: sizeof(fsc_pci_caps) as the host knows it */
    uint32_t flags;           /* FSC_CAP_* */
    uint8_t  msi_off;         /* dword aligned, >= 0x40 */
    uint8_t  msi_vectors;     /* 1,2,4,8,16,32 (0 = 1) */
    uint8_t  msi_64bit;       /* 1 = 64-bit message address */
    uint8_t  msi_maskable;    /* 1 = per-vector mask/pending bits */
    uint8_t  msix_off;        /* dword aligned, >= 0x40 */
    uint8_t  msix_table_bar;  /* BAR index (a memory BAR of the model) */
    uint8_t  msix_pba_bar;    /* BAR index (may equal msix_table_bar) */
    uint8_t  model_cap_head;  /* first model-served capability, 0 = none */
    uint16_t msix_vectors;    /* 1..2048 */
    uint8_t  intx_pin;        /* 0 = no INTx, 1..4 = INTA#..INTD#; default 1 */
    uint8_t  reserved0;
    uint32_t msix_table_off;  /* offset in msix_table_bar, 8-byte aligned */
    uint32_t msix_pba_off;    /* offset in msix_pba_bar, 8-byte aligned */
} fsc_pci_caps;

/* Fill *out (the host zeroes it and sets out->size first); return 1 to use
 * it, 0 for the default layout. */
int      fakegpu_pci_caps(void *m, fsc_pci_caps *out);

/* MSI-X table and PBA: the host overlays them on the model's BAR (QEMU
 * serves those bytes; the model never sees accesses to them).  The rest of
 * that BAR still goes to fakegpu_bar_read/_write.  Masking, pending bits and
 * delivery on unmask are handled by the host. */

/* ======================================================= interrupts
 *
 * fakegpu_host.irq_raise(opaque, vector) -- edge/message semantics:
 *   MSI-X enabled by the guest -> MSI-X message `vector` (entry index;
 *                                 masked -> pending bit, sent on unmask);
 *   else MSI enabled           -> MSI message `vector` (< allocated count);
 *   else INTx                  -> a pulse (assert + deassert) on the pin.
 * Out-of-range vectors are dropped.
 *
 * For real level-triggered INTx (e.g. a NIC whose ICR read deasserts), use
 * the extended host callbacks below: irq_set_level drives the pin and the
 * model deasserts it when the cause is cleared.  irq_mode tells the model
 * which mechanism the guest has enabled right now.
 */
#define FSC_IRQ_INTX  0
#define FSC_IRQ_MSI   1
#define FSC_IRQ_MSIX  2
#define FSC_IRQ_NONE  3   /* fsc-platform-model: no PCI function */

typedef struct fsc_host_ext {
    uint32_t size;            /* sizeof(fsc_host_ext) as the host knows it */
    uint32_t reserved0;
    int     (*irq_mode)(void *opaque);              /* FSC_IRQ_* */
    void    (*irq_set_level)(void *opaque, int level); /* INTx pin; ignored
                                                       * while MSI/MSI-X is on */
    int     (*msix_vector_masked)(void *opaque, int vector); /* 1 = masked
                                                       * (entry or function) */
    void    *opaque;          /* pass to the callbacks above */
    /* --- size >= 56 (draft 2) --- */
    /* One log line (no trailing newline needed) in this instance's log:
     * the host prefixes "[<id>] " and writes it to the instance's log file
     * (QEMU property log=FILE) or stderr.  level: 0 info, 1 warn, 2 error. */
    void    (*log)(void *opaque, int level, const char *msg);
    const char *instance_id;  /* QEMU -device id=, or "<type>.<n>"; stable */
    /* --- size >= 64 (draft 3) --- */
    /* Auxiliary interrupt lines wired straight to the IOAPIC, independent
     * of the function's MSI/MSI-X/INTx state (e.g. an I2C-HID child whose
     * ACPI _CRS has Interrupt(){GSI}, as ADL GPIO pads routed to the
     * IOxAPIC).  Line 0 = QEMU property aux-gsi, lines 1-3 = aux-gsi1..
     * aux-gsi3 (draft 10; same rules, distinct GSIs).  Level semantics, 1 =
     * asserted (like PCI INTx; QEMU's IOAPIC ignores the polarity bit, so
     * ActiveLow or ActiveHigh in _CRS both work).  No-op when the line is
     * not configured.  The host deasserts it on device reset. */
    void    (*aux_irq_set_level)(void *opaque, int line, int level);
    /* --- size >= 72 (draft 6) --- */
    /* GPE input lines into the chipset's ACPI GPE0 block, like a PCH GPI
     * routed to GPE0 (e.g. an embedded controller's SCI).  Line 0 = QEMU
     * property aux-gpe=N, N a bit of the GPE0 block: q35/ICH9 0..63,
     * pc/PIIX4 0..15.  Level semantics: level 1 sets GPE0_STS bit N, and
     * while it stays 1 a guest write-1-to-clear re-sets the bit; level 0
     * leaves a latched STS bit alone (the guest clears it).  SCI = OR over
     * the whole block of STS & EN (QEMU's acpi_update_sci is patched; stock
     * QEMU only looks at GPE 0-7).  The ACPI side is the model's: a
     * \_GPE._Lxx (level) method in its per-run SSDT, xx = N in hex.
     * Refused at realize: N beyond the block, QEMU's own GPE bits 1-6
     * (1 PCI hotplug, 2 CPU hotplug, 3 memory hotplug, 4 NVDIMM, 5 vmgenid,
     * 6 power-down), or N used by another fsc device.  No-op when the line
     * is not configured.  The host deasserts it on device reset. */
    void    (*gpe_set_level)(void *opaque, int line, int level);
    /* v9 (80 bytes): zero LMEM [off, off+len) by dropping host pages
     * (both 64 KiB aligned); a no-op when the model has no LMEM. */
    void    (*lmem_discard)(void *opaque, uint64_t off, uint64_t len);
    /* v10 (88 bytes): switch PCI 00:00.0 between the Q35 MCH identity the
     * firmware needs and the alternate one in mch.x-alt-id (e.g. an AMD
     * root complex 1022:1630), for the instance named by mch.x-alt-model
     * (q35 only: -global mch.x-alt-id=VVVV:DDDD[:RR[:SSVV:SSID]] -global
     * mch.x-alt-model=<-device id>).  While on, VID/DID/RID (and the
     * subsystem ids if given) read as the alternate identity, and config
     * accesses to 0x60-0x6f and 0xb8-0xbf go to fakegpu_hostcfg_read/
     * _write (absent: read 0, writes dropped); everything else (PAM, SMRAM,
     * TOLUD, the PCIEXBAR as programmed, MMCONFIG mapped) stays the MCH's.
     * Switch from a model entry point before the OS enumerates PCI (e.g.
     * an aux I/O write from \_SB._INI).  Idempotent; every system reset
     * (S3 wakeup included) restores Q35, so S3 resume firmware sees the
     * MCH, but its boot script then writes PCIEXBAR at 0x60 into the
     * switched window: s2idle only in this mode.  Returns 0, or -1 if this
     * instance is not mch.x-alt-model. */
    int     (*host_bridge_switch)(void *opaque, int on);
} fsc_host_ext;

/* Called once, right after fakegpu_create and before any other call, when
 * exported.  *ext stays valid until fakegpu_destroy.  Fields beyond the
 * model's own sizeof are absent; fields beyond ext->size must not be used. */
void     fakegpu_attach_host_ext(void *m, const fsc_host_ext *ext);

/* ======================================================= network (opt.)
 *
 * A model becomes a NIC by exporting fakegpu_net_receive (and, normally,
 * fakegpu_net_attach).  The QEMU device then is a NIC client: give it a
 * backend with  -device fsc-pci-model,model=...,netdev=n0,mac=52:54:...
 * (or -nic model=... is NOT supported; use -netdev + -device).  Without
 * netdev= the NIC exists but is unplugged (send drops, nothing received).
 *
 * Receive path (QEMU -> model), called with the BQL held:
 *   fakegpu_net_can_receive(m)          optional; 0 = no RX room (the host
 *                                       queues frames); absent = always 1
 *   fakegpu_net_receive(m, frame, len)  one Ethernet frame (no FCS, no
 *                                       padding guarantees; len <= 65536).
 *       return len (> 0): consumed (also when the model's own filters
 *                          drop it);
 *       return 0:          no room now -- the host keeps the frame queued
 *                          and delivers nothing more until the model calls
 *                          net->rx_ready() (typically when the guest gives
 *                          back RX descriptors: RDT write);
 *       return < 0:        error; the frame is dropped.
 *
 * NO RE-ENTRANCY (pinned): fakegpu_net_receive / _can_receive are never
 * called from inside another model entry point.  In particular:
 *   - net->rx_ready() only schedules a QEMU bottom half; the queued frames
 *     are delivered after the current model call (e.g. the RDT write) has
 *     returned, like real hardware, which does not DMA within the register
 *     write either;
 *   - frames a backend produces synchronously while the model is inside
 *     net->send() (slirp answers ARP/ICMP that way) are queued and
 *     delivered by the same bottom half after send() returns.
 * Frames are delivered only between fakegpu_start and fakegpu_stop; frames
 * arriving before start stay queued and are flushed right after start.
 *
 * Send path (model -> QEMU): net->send(opaque, frame, len) with a complete
 * Ethernet frame (no FCS).  Returns 1 when QEMU accepted it (sent, or queued
 * by the backend -- the model need not retry), 0 when it was dropped (no
 * backend, link down).  May be called from any model entry point
 * (typically a TX tail register write or the model's timer).
 *
 * Link: net->link_up() is the backend's link state (QEMU monitor
 * `set_link <id> on|off`); fakegpu_net_link_changed(m, up) (optional) is
 * called when it changes, so the model can update its status register and
 * raise a link-status-change interrupt.  TIMING (pinned): it can arrive at
 * ANY time after fakegpu_net_attach -- before fakegpu_start (set_link from
 * the monitor before the guest runs), between a fakegpu_reset and the
 * guest's re-init, or after stop -- but never inside another model call.
 * Models latch it (store `up`) and apply it when the device is ready: at
 * start / end of the guest's reset sequence, read the latched value (or
 * net->link_up()) instead of assuming link up; raise the LSC interrupt
 * only when the guest has enabled it.
 *
 * MAC: net->mac is the -device mac= property (QEMU default: a unique
 * 52:54:00:12:34:5x).  Real NICs load it from NVM into RAL/RAH; the model
 * decides what to do with it.
 */
typedef struct fsc_net_host {
    uint32_t size;            /* sizeof(fsc_net_host) as the host knows it */
    uint32_t reserved0;
    void    *opaque;          /* pass to the callbacks below */
    int     (*send)(void *opaque, const void *frame, uint32_t len);
    void    (*rx_ready)(void *opaque);  /* RX room again: flush the queue */
    int     (*link_up)(void *opaque);   /* 1 = backend link up */
    uint8_t  mac[6];
    uint8_t  has_backend;     /* 1 = netdev= given */
    uint8_t  reserved1;
} fsc_net_host;

/* Called once after fakegpu_attach_host_ext (before fakegpu_bar_count and
 * start); *net stays valid until fakegpu_destroy. */
void     fakegpu_net_attach(void *m, const fsc_net_host *net);
int      fakegpu_net_can_receive(void *m);
int      fakegpu_net_receive(void *m, const void *frame, uint32_t len);
void     fakegpu_net_link_changed(void *m, int up);

/* ======================================================= aux MMIO (opt.)
 *
 * Fixed-address MMIO windows outside any BAR (draft 4), e.g. the PCH GPIO
 * communities that pinctrl-alderlake ioremaps from _CRS Memory32Fixed (on
 * real hardware SBREG addresses, not BARs).  Window i is guest-physical
 * [gpa, gpa + size), below 4 GiB, mapped in system memory above the PCI
 * address space and ALWAYS decoded: not gated by the PCI COMMAND register,
 * BAR programming or the function's D-state.  Accesses are 1, 2 or 4 bytes,
 * little endian, at any offset (no splitting of 8-byte accesses: they are
 * not valid), with the BQL held like BAR accesses.
 *
 * The host refuses to start when a window overlaps RAM, a fixed device
 * region (IOAPIC 0xfec00000, HPET 0xfed00000, q35 RCBA 0xfed1c000, TPM
 * 0xfed40000-0xfed45fff, intel-iommu 0xfed90000, amd-iommu 0xfed80000,
 * LAPIC/MSI 0xfee00000), a PCI BAR, or another window -- checked against
 * QEMU's memory map at realize and again when the machine is complete --
 * or lies in the 32-bit PCI hole [end of low RAM, 0xfec00000), where the
 * firmware assigns BARs later.  Free on pc and q35 with SeaBIOS and OVMF
 * (checked: e820, UEFI map, ACPI, QEMU memory map): 0xfed50000-0xfed8ffff
 * (but amd-iommu, if added, sits at 0xfed80000).
 * QEMU property aux-mmio-base=ADDR relocates the windows as a block: window
 * i lands at ADDR + (gpa_i - gpa_0).  The model is not told; its ACPI
 * _CRS (per-run SSDT) must use the relocated addresses.
 * Count 0 or absent export: no windows.  At most 16 windows.
 */
int      fakegpu_aux_mmio_count(void *m);
void     fakegpu_aux_mmio_info(void *m, int i, uint64_t *gpa, uint64_t *size);
void     fakegpu_aux_mmio_read(void *m, int i, uint64_t off, void *buf, uint32_t len);
void     fakegpu_aux_mmio_write(void *m, int i, uint64_t off, const void *buf, uint32_t len);

/* ======================================================= control (opt.)
 *
 * Runtime command channel (draft 5).  The QEMU device has a string QOM
 * property `ctl`, settable while the VM runs:
 *     QMP  {"execute":"qom-set","arguments":{"path":"/machine/peripheral/<id>",
 *                                            "property":"ctl","value":"<cmd>"}}
 *     HMP  qom-set /machine/peripheral/<id> ctl <cmd>   (rest of the line;
 *          one pair of surrounding double quotes is stripped, so
 *          ctl "<cmd>" works too)
 * (<id> is the -device id=).  The host calls fakegpu_control(m, cmd) with
 * the BQL held, between other model calls (never re-entrantly).  Return 0
 * on success; a nonzero return -- or a missing export, or a device that is
 * not running -- makes the qom-set fail with an error naming the command
 * and the value.  qom-get of `ctl` returns the last "<cmd> -> <rc>".
 * The command syntax is the model's (the GPU: unplug / plug / replug /
 * edid ... / irq-hpd / link-loss / knobs ... / status, as its file
 * channel); output goes to the model's log (fsc_host_ext.log).  cmd is a
 * NUL-terminated string valid only for the duration of the call.
 */
int      fakegpu_control(void *m, const char *cmd);

/* ======================================================= aux I/O (opt.)
 *
 * Fixed legacy I/O ports outside any BAR (draft 6), the port twin of the aux
 * MMIO windows, e.g. an ACPI embedded controller at 0x62 (data) / 0x66
 * (command/status).  Window i is ports [port, port + size), size 1..256,
 * mapped in the system I/O space and ALWAYS decoded (no COMMAND/BAR/D-state
 * gating).  Accesses are 1, 2 or 4 bytes with the BQL held; off is relative
 * to port.  The ports are architectural: there is no relocation property.
 * The host refuses to start when a window overlaps another I/O region
 * (i8042 0x60/0x64, PIT speaker 0x61, PIC, DMA, RTC, ACPI PM, a PCI I/O BAR,
 * another window, ...), checked at realize and when the machine is
 * complete.  0x62 and 0x66 are free on pc and q35.
 * Count 0 or absent export: no windows.  At most 8 windows.
 */
int      fakegpu_aux_io_count(void *m);
void     fakegpu_aux_io_info(void *m, int i, uint16_t *port, uint16_t *size);
void     fakegpu_aux_io_read(void *m, int i, uint16_t off, void *buf, uint32_t len);
void     fakegpu_aux_io_write(void *m, int i, uint16_t off, const void *buf, uint32_t len);

/* ======================================================= display audio (opt.)
 *
 * For a GPU model whose display engine drives HDMI/DP audio (track A / G1).
 * The hda-intel-hdmi codec (gpu=<id>) reads the state the display side holds
 * for transcoder `trans` (0..3 = A..D):
 *   flags bit0  presence detect   (AUD_PIN_ELD_CP_VLD)
 *         bit1  ELD valid         (AUD_PIN_ELD_CP_VLD)
 *         bit2  audio output enabled (AUD_PIN_ELD_CP_VLD)
 *         15:8  ELD length in dwords as programmed
 *         23:16 DDI port (i915 enum port) the transcoder drives, 0xff = none
 *   eld   the bytes in the hardware ELD buffer (AUD_HDMIW_HDMIEDID), up to
 *         eld_max
 * Returns the ELD byte count, 0 when not valid, -1 when trans is out of
 * range.  Called with the BQL held, outside any other model call; the codec
 * polls it on a virtual-clock timer (replay-safe), there is no callback.
 */
int      fakegpu_audio_pin(void *m, int trans, uint32_t *flags,
                           uint8_t *eld, int eld_max);

/* ======================================================= local memory (opt.)
 *
 * Draft 9 (track G6, DG2): device-local memory (LMEM) of a discrete GPU.
 *
 * The HOST owns the backing: one RAM region of lmem_size bytes, allocated
 * RAM_NORESERVE (only touched pages cost host RAM) and migrated as RAM.
 * fakegpu_lmem_info is called at realize (after the BAR exports); then
 * fakegpu_lmem_attach once, before the first reset/start.  The model may
 * read/write [ptr, ptr+lmem_size) only from inside its own entry points or
 * timer/bh callbacks (BQL held, the same rule as DMA), which keeps it
 * deterministic under record/replay.  The pointer stays valid until
 * fakegpu_destroy.
 *
 * To zero LMEM (driver FLR, PCI FLR), call fakegpu_host_ext.lmem_discard
 * (fsc_host_ext v9: ext->size >= 80) instead of memset: it drops the host pages, which then
 * read 0, so a wipe does not commit the whole LMEM in host RAM.
 *
 * LMEM BAR: `bar` is a 64-bit prefetchable memory BAR owned by the host
 * (fakegpu_bar_size for it is ignored; bar_read/_write are never called
 * for it).  It maps LMEM[0, min(bar_size, lmem_size)) as plain RAM (guest
 * CPU accesses never reach the model); any part of the BAR past LMEM reads
 * all-ones and drops writes.  A 64-bit BAR takes two BAR register slots
 * (bar, bar+1): no model BAR may use either, nor be a 64-bit BAR at bar-1
 * (its upper half is slot bar); realize fails on such an overlap (as on any
 * overlap between model BARs).  DG2 puts LMEM at BAR2 (BAR0 = MMIO).
 *
 * Resizable BAR (rebar_sizes != 0, needs a PCIe function, express=on/auto):
 * the model's config image holds the REBAR extended-capability HEADER (ID
 * 0x0015, version 1, next pointer: the model's chain) at rebar_off.  The
 * host overlays the two registers after it: CAP (+4) = rebar_sizes bits
 * (bit n of rebar_sizes = 2^(n+20) bytes, i.e. CAP bits 4.. ) and CTRL (+8):
 * BAR index = bar, NBAR = 1, BAR size field (bits 13:8) = current size.
 * Writing a supported size to CTRL resizes the BAR, as on hardware: the
 * BAR's address is cleared to 0 and its sizing mask changes, so the guest
 * must reassign it (Linux pci_resize_resource does, with decode off).  An
 * unsupported size is ignored.  Afterwards fakegpu_lmem_bar_resized (if
 * exported) is called.  rebar_sizes == 0: no capability, fixed BAR.
 *
 * No fakegpu_lmem_info export (or it returns 0): nothing changes.
 */
typedef struct fakegpu_lmem_desc {
    uint32_t size;          /* in: sizeof(fakegpu_lmem_desc) as the host knows it */
    uint32_t bar;           /* LMEM BAR index (DG2: 2); 64-bit prefetchable */
    uint64_t lmem_size;     /* bytes of local memory, multiple of 64 KiB */
    uint64_t bar_size;      /* BAR size at reset: power of two >= 1 MiB */
    uint64_t rebar_sizes;   /* supported sizes, bit n = 2^(n+20) B; 0 = no REBAR */
    uint16_t rebar_off;     /* REBAR ext-cap offset (>= 0x100, dword aligned) */
    uint16_t pad[3];
} fakegpu_lmem_desc;

/* Fill *out (the host zeroes it and sets out->size); return 1 if the model
 * has local memory. */
int      fakegpu_lmem_info(void *m, fakegpu_lmem_desc *out);
/* The backing; called once before the first reset/start. */
void     fakegpu_lmem_attach(void *m, void *host_ptr, uint64_t lmem_size);
/* Optional: the guest resized the LMEM BAR (informational). */
void     fakegpu_lmem_bar_resized(void *m, uint32_t bar, uint64_t new_size);

/* ======================================================= draft 10 (opt.)
 *
 * Host bridge config windows (see fsc_host_ext.host_bridge_switch): off is
 * the absolute config offset (0x60-0x6f, 0xb8-0xbf), len 1, 2 or 4 within
 * one window (accesses straddling a window edge come byte by byte).
 * Called under the BQL from vCPU context, like bar_read/_write.
 */
uint32_t fakegpu_hostcfg_read(void *m, uint32_t off, int len);
void     fakegpu_hostcfg_write(void *m, uint32_t off, int len, uint32_t val);

/*
 * Guest RAM behind a BAR: return 1 and fill *bar_off, *gpa, *len if BAR
 * `bar` [bar_off, bar_off + len) is plain guest RAM at [gpa, gpa + len),
 * e.g. an APU's VRAM carve-out (stolen memory) seen through BAR0.  Asked
 * once per memory BAR at realize, BEFORE fakegpu_stolen_range (decide the
 * stolen placement in fakegpu_create); static for the device's life.  The host
 * overlays a RAM alias on the BAR, so CPU accesses there never reach
 * fakegpu_bar_read/_write.  All 4 KiB aligned; len is clipped to the BAR;
 * the range must lie in one guest RAM region (else realize fails).
 */
int      fakegpu_bar_ram_alias(void *m, int bar, uint64_t *bar_off,
                               uint64_t *gpa, uint64_t *len);

/*
 * Direct pointer to the stolen range (fakegpu_stolen_range or the
 * stolen-base/-size properties), called once after fakegpu_create and
 * before the first reset/start; valid until fakegpu_destroy.  Access it
 * only from the model's own entry points (vCPU or main-loop context, never
 * a thread of its own), so record/replay stays deterministic.  The host
 * does not track these writes: TCG code in that range would not be
 * re-translated and dirty-page logging misses them (fine for VRAM, which
 * holds no CPU code).
 */
void     fakegpu_stolen_attach(void *m, void *host_ptr, uint64_t size);

/* ======================================================= platform device
 *
 * `-device fsc-platform-model,model=X.so[,id=..,args=..,log=..,aux-gsi=..,
 *  aux-gpe=..,aux-mmio-base=..]` (draft 6) hosts a model with no PCI
 * function, for devices that sit on LPC/eSPI on real hardware (an EC).  It
 * is an ISA device (pc and q35 both have the ISA bus); `ctl`, `isolate`,
 * NIC and stolen-memory properties work as on fsc-pci-model.
 * Required exports: fakegpu_abi_version, create, destroy, reset, start,
 * stop, on_timer, passed (fakegpu_model.h).  The PCI-identity, BAR and
 * config exports are not looked up (they may be absent).  Everything else
 * is the optional exports above: aux I/O / MMIO windows, host_ext (log,
 * aux_irq_set_level, gpe_set_level; irq_mode returns FSC_IRQ_NONE,
 * irq_set_level and msix_vector_masked are inert), timer, control.
 * fakegpu_host.irq_raise is a no-op; dma_read/dma_write access guest
 * physical memory directly (no IOMMU).
 */


#endif /* FSC_PCI_MODEL_H */
