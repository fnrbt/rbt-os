#include <stdint.h>
#define FAKEGPU_ABI_VERSION 1
typedef struct fakegpu_host {
    void *opaque;
    int     (*dma_read)(void *opaque, uint64_t addr, void *buf, uint64_t len);        /* 0 = ok */
    int     (*dma_write)(void *opaque, uint64_t addr, const void *buf, uint64_t len); /* 0 = ok */
    void    (*irq_raise)(void *opaque, int vector);
    int64_t (*clock_now_ns)(void *opaque);              /* guest virtual clock */
    void    (*timer_arm)(void *opaque, int64_t due_ns); /* single timer; due_ns < 0 cancels */
    int      ram_region_count;
    const uint64_t *ram_region_start;
    const uint64_t *ram_region_size;
} fakegpu_host;
typedef struct fakegpu_bar { uint32_t index; uint32_t is64; uint32_t prefetch; uint32_t flags; uint64_t size; } fakegpu_bar;
#define FAKEGPU_BAR_IO 1u   /* flags: I/O-space BAR (size 4..256; was "pad", 0 = memory BAR) */
uint32_t fakegpu_abi_version(void);
void    *fakegpu_create(const fakegpu_host *host, int argc, const char **argv); /* NULL on error (reason on stderr) */
void     fakegpu_destroy(void *m);
uint16_t fakegpu_vendor_id(void *m);
uint16_t fakegpu_device_id(void *m);
uint32_t fakegpu_class_code(void *m);            /* 24-bit */
int      fakegpu_bar_count(void *m);
void     fakegpu_bar_info(void *m, int i, fakegpu_bar *out);
int      fakegpu_config_read(void *m, uint32_t off, uint32_t len, uint32_t *val); /* 1 = handled, 0 = default */
void     fakegpu_config_write(void *m, uint32_t off, uint32_t len, uint32_t val);
void     fakegpu_bar_read(void *m, int bar, uint64_t off, void *buf, uint32_t len);
void     fakegpu_bar_write(void *m, int bar, uint64_t off, const void *buf, uint32_t len);
void     fakegpu_reset(void *m);
void     fakegpu_start(void *m);
void     fakegpu_stop(void *m);
void     fakegpu_on_timer(void *m);
int      fakegpu_passed(void *m);
/* Optional export (ABI 1 addition; a host resolves it with dlsym and must
 * cope with it being absent).  Guest-physical range the device reports as
 * graphics stolen memory (GGC.GMS / BSM / DSMBASE).  Returns 1 and fills
 * *base / *size when the model has one, 0 otherwise.  The host reserves it in
 * the firmware memory map (E820_RESERVED), as real firmware does. */
int      fakegpu_stolen_range(void *m, uint64_t *base, uint64_t *size);
/* Optional export (ABI 1 addition, resolved with dlsym; absent = 0): the
 * deepest package C-state the GPU lets the SoC enter right now: 0 = none
 * (display active), 8 = PC8 (display in DC5), 10 = PC10 (DC6, DC9 or the
 * device in D3hot).  Call under the device lock from vCPU-synchronous points. */
int      fakegpu_pkg_cstate_limit(void *m);
/* Optional exports (ABI 1 additions, resolved with dlsym; may be absent).
 * GMADR aperture: offset X of BAR ap_bar is GGTT address X, translated by the
 * 8-byte PTE at offset pte_off + (X >> 12) * 8 of BAR pte_bar; the guest
 * writes BAR flush_bar offset flush_off (GFX_FLSH_CNTL) after PTE updates.
 * fakegpu_aperture_info returns 1 and fills *out if the model has one.
 * fakegpu_aperture_runs calls cb once per maximal run of aperture pages whose
 * PTEs are valid system-memory PTEs mapping consecutive physical pages
 * (ap_off, phys, len: 4 KiB aligned) and returns the number of runs.  The
 * host may serve those pages from guest RAM directly (no model call); pages
 * outside the runs still go to fakegpu_bar_read/write. */
typedef struct fakegpu_aperture { uint32_t ap_bar, pte_bar, flush_bar, pad; uint64_t pte_off, flush_off; } fakegpu_aperture;
typedef void (*fakegpu_aperture_run_cb)(void *ctx, uint64_t ap_off, uint64_t phys, uint64_t len);
int      fakegpu_aperture_info(void *m, fakegpu_aperture *out);
int      fakegpu_aperture_runs(void *m, fakegpu_aperture_run_cb cb, void *ctx);
/* Optional export (ABI 1 addition, resolved with dlsym): fills *out with a BAR
 * range (fence registers) whose writes change the aperture layout like PTE
 * writes (pages behind a fence are detiled by the model and never in a run);
 * returns 1 if there is one. */
typedef struct fakegpu_aperture_watch_range { uint32_t bar, pad; uint64_t off, len; } fakegpu_aperture_watch_range;
int      fakegpu_aperture_watch(void *m, fakegpu_aperture_watch_range *out);
/* Optional export (ABI 1 addition, resolved with dlsym; absent = 1):
 * PCI revision ID (config 0x08).  i915 derives the stepping from it. */
uint8_t  fakegpu_revision(void *m);
/* Optional export (draft 5; resolve with dlsym): runtime control command,
 * same syntax as the --ctl-file lines (unplug, plug [KIND:MODE], replug
 * [KIND:MODE], edid PRESET, irq-hpd, link-loss, knobs k=v.., status).
 * Call under the device lock, not re-entrantly.  0 = accepted, else rejected. */
int      fakegpu_control(void *m, const char *cmd);

/* Optional export (resolve with dlsym): display audio of transcoder `trans`
 * (0..3 = A..D) as the HDA codec's pin sees it.  *flags: bit0 presence
 * detect, bit1 ELD valid, bit2 audio output enabled, 15:8 ELD length in
 * dwords, 23:16 DDI port (enum port), 0xff = none.  Copies up to eld_max ELD
 * bytes into eld; returns the ELD byte count (0 = not valid), -1 = bad trans.
 * Call under the BQL. */
int      fakegpu_audio_pin(void *m, int trans, uint32_t *flags, uint8_t *eld, int eld_max);

