# Intel fake-GPU emulation: roadmap

Working notes for the Linux i915 / fsc-vs-Linux GPU comparison harness
in `scripts/fake_gpu_vfio_user.py`.  Status as of 2026-05-12.

## Current state

End-to-end PASS in ~150 s wall-clock with the canonical command:

```sh
SHARED_MEMORY=1 DRIVER=i915 VENDOR=0x8086 DEVICE=0x4680 CLASS=0x030000 \
MODULE_ARGS='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 \
             disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0' \
I915_ACK_FORCEWAKE=1 I915_VIRTUAL_EDP=1 I915_SCANOUT_SNIFF=1 \
BAR2_SIZE=0x10000000 PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 \
TRACE_LIMIT=5000 TIMEOUT=160 WRITE_FB0=1 DUMP_FB_INFO=1 KMS_PROBE=1 \
DUMP_DMESG=0 scripts/probe_linux_gpu_vfio_user.sh
```

Backend reports:

```text
[vfio-fakegpu] i915 scanout finish pipe=A plane=1 ggtt=0x302000
                size=1024x768 stride=4096 tile=linear fmt=0x4000000
                checksum=0xab171509 samples=4096
[vfio-fakegpu] PASS saw_flush=False saw_pixels=True
                checksum=0xab171509 samples=4096
```

3/3 reliable runs at `TIMEOUT=160` with `set crtc=88 fb=290`.

## What's modelled

### Register shims

| Register / register family | Behaviour |
|---|---|
| PCU mailbox (`0x138124` / `0x138128` / `0x13812C`) | Command-dispatched ACK.  `ICL_PCODE_MEM_SUBSYSYSTEM_INFO` returns 1 QGV / 2 channels / DDR4; `QGV_POINT_INFO` returns dclk=1601 kHz; `ICL_PCODE_SAGV_DE_MEM_SS_CONFIG` clears the reply mask. |
| DBUF_CTL slices (`0x45008`, `0x44FE8`, `0x44300`, `0x44304`) | bit 31 (REQUEST) → bit 30 (STATE) mirror. |
| CDCLK / display PLLs (`0x46010` through `0x46070`) | bit 31 (ENABLE) → bit 30 (LOCK); bit 27 (POWER_ENABLE) → bit 26 (POWER_STATE); bit 23 (FREQ_REQ) → bit 22 (FREQ_REQ_ACK). |
| SKL_FUSE_STATUS (`0x42000`) | Default broadened to `0xFFC00000`: all PG_DIST_STATUS slots reported distributed. |
| DDI_BUF_CTL (`0x64000`/`0x64100`/`0x64200`/`0x64300`/`0x64400`) | bit 31 (ENABLE) → inverted bit 7 (IS_IDLE). |
| DP_TP_STATUS (`0x64044`/`0x64144`/`0x60544`/`0x61544`/`0x62544`/`0x63544`) | Set IDLE_DONE (bit 25) when DP_TP_CTL link-train bits [10:8] = 2 (IDLE). |
| PP_STATUS / PP_CONTROL (`0xc7200`/`0xc7204`, `0xc7300`/`0xc7304`) | bit 0 (POWER_TARGET) in PP_CONTROL → PP_ON \| SEQUENCE_NONE \| STATE_ON_IDLE in PP_STATUS. |
| Gen12 GGC MMIO (`0x108040`) | Mirror of PCI cfg 0x50; GGMS=8M, GMS=0. |
| GEN6_DSMBASE MMIO (`0x1080C0`) | Explicit zero 64-bit base. |
| GGTT PTEs (`0x800000`+) | Address mask tightened to `0x00003FFFFFFFF000` (Gen12 spec, bits 45:12).  LMEM-flagged entries (bit 1) excluded from system-RAM map. |

### IRQ infrastructure

- `GEN11_GFX_MSTR_IRQ` (`0x190010`) → `GEN11_DISPLAY_INT_CTL` (`0x44200`) → `GEN8_DE_PIPE_IIR(pipe)` (`0x44408 + 0x10·pipe`) aggregation chain.
- Status bits (`MSTR.DISPLAY_IRQ`, `INT_CTL.DE_PIPE_*`) preserved across Linux's enable/disable writes via a pre-write hook that captures + restores them.
- W1C clears propagate up: clearing a per-pipe IIR also clears the matching INT_CTL pipe bit, and if no pipe bits remain, the MSTR.DISPLAY_IRQ bit.
- IMR/IER gating: per-pipe IMR/IER tracked at `0x44404` / `0x4440C`; IRQ injection only when `(~IMR & IER & VBLANK) != 0`.  IMR default seeded all-masked.
- Vblank thread runs at 100 Hz; advances `PIPEDSL(pipe)`, `PIPEFRAME(pipe)`, `PIPEFRAMEPIXEL(pipe)` each tick so Linux's `intel_vblank_evade` / `drm_handle_vblank` see live counters.
- Event-driven IRQ on each IMR-unmask write (plus a 5 ms `threading.Timer` follow-up to bracket the post-arm race window).
- GEN9 plane-flip-done IRQ source: PLANE_SURF write to an active pipe with FLIP_DONE unmasked in IER fires bit 3+plane in IIR.

### Scanout / pixel detection

- Per-plane sampler reads `PLANE_SURF` → GGTT page → DMA-mapped host RAM, decoded with the right stride unit for the tile mode (Linear 64 B, X-tile 512 B, Y-tile / Yf / Tile-4 128 B).  Trace prints `tile=linear` etc. instead of raw bit values.
- Whole-DMA-RAM signature scan as a fallback, with two signature families: `FSC-I915-FB0-…` (init script `/dev/fb0` writes) and `FSC-I915-KMS-…` (drm_kms_probe.c gradient).

### Connector / EDID

- Virtual eDP-1 with hard-coded EDID returned through DP AUX (`0x64010`/`0x64110`/...).
- DPCD reads return a minimal eDP 1.4 profile (rev 0x12, lane count 4, source rates 162–810).

## Open items (priority order)

### 1. Close the residual `flip_done timed out` cascade

Each run still logs ~9 `flip_done timed out` warnings at 10 s each, contributing ~90 s of waiting to total runtime.  They're cosmetic — Linux marks the commit complete after the wait and proceeds, the test passes — but they're the biggest remaining quality-of-life issue.

What's happening: `intel_atomic_commit_tail` calls `drm_atomic_helper_wait_for_flip_done(state)` at line 7442 of drivers/gpu/drm/i915/display/intel_display.c.  For each new CRTC state with an event-driven commit, the wait spins on `commit->flip_done` (10 s timeout).  `flip_done` is signalled when the per-commit vblank event is delivered via `drm_handle_vblank_events`.

The IRQ injection is correct (IRQ count = number of IMR unmask windows = ~9 per run).  PIPEFRAME advances on every fired IRQ so `drm_update_vblank_count` sees motion.  Yet the waits time out.

Theories:
- Linux's `vblank->enabled` flips false between arming and IRQ delivery, so `drm_handle_vblank` returns early.  Could be tested by reading the `vblank->enabled` state through debugfs after each modeset.
- Multiple commits run sequentially without re-arming; the soft vblank counter advances by exactly 1 per IRQ (the in-modeset clamp at drm_vblank.c:349), so only one event per IRQ.  Already tested bumping the increment — no effect because of the clamp.
- Linux's `intel_pipe_update_end` path for disabled-pipe commits doesn't arm an event at all but still has a `commit->flip_done` waiting.  These would never complete via vblank delivery.

Next steps:
- Add a debug print in the IIR W1C handler when bit 0 (VBLANK) was cleared; that tells us whether `drm_handle_vblank_events` ran for the event.
- Trace `vblank->enabled` via `cat /sys/kernel/debug/dri/0/...` from the init script.
- Consider a "fake commit completion" trick: when we detect a SETCRTC sequence about to enter a wait, force-signal flip_done via some side channel.

### 2. Page-flip path: clear the EBUSY barrier

The page-flip code in `drm_kms_probe.c` runs but Linux returns `EBUSY` because the lingering flip_done waits leave `crtc->commit` non-null.  The backend FLIP_DONE IRQ infrastructure is wired up and would fire as soon as a flip succeeds.

Unblocked by (1) above.  Alternative: wait longer (~30 s) before the page flip to let cleanup_work clear `crtc->commit`, or convert to the atomic ioctl with `DRM_MODE_ATOMIC_NONBLOCK` which might handle the dependency differently.

### 3. Multi-pipe + virtual HDMI sink

Only `eDP-1` is virtual; `DP-1` and `HDMI-A-1` enumerate but return disconnected.  To exercise multi-pipe state separation (the IMR/IER per pipe, INT_CTL pipe bits, IIR aggregation) more thoroughly, add a virtual HDMI sink:

- HPD: emulate `SHOTPLUG_CTL_DDI` / `SDEISR` bits for the HDMI port so `intel_digital_port_connected()` returns true.
- EDID via GMBUS: i915 uses the GMBUS i2c controller for HDMI EDID.  Need to shim `GMBUS0/1/2/3/4/5` registers (status, command/data, ready, transfer) plus return the EDID bytes when Linux drives an i2c read of slave 0x50.

Once Linux thinks HDMI-A-1 is connected, kms_probe could be extended to set up CRTCs on two pipes simultaneously.

### 4. fsc-side Intel driver against the same backend

`drivers/graphics/intel/gpu_intel.fs` currently calls `fakeGpuTryBind` against the simple FSGP-magic protocol used by the early ivshmem path.  Closing the original fsc-vs-Linux comparison goal means making fsc's Intel binding do i915-style discovery against the same vfio-user backend:

- Read GGC / DSMBASE MMIO and decode GTT size.
- Map the GGTT BAR and program a small set of PTEs pointing at a fsc-managed framebuffer.
- Write PLANE_CTL / PLANE_SURF / PLANE_SIZE / PLANE_STRIDE to enable the primary plane on pipe A.
- Write TRANSCONF.ENABLE and let the backend's IRQ chain fire vblanks.
- Compare what fsc writes to the same registers vs what Linux writes — that's the original comparison-harness intent.

Significant scope: needs a fsc-side DP/eDP driver to bring up the encoder, or at least enough register programming for the backend's connector path to be happy.  Could be staged behind a `--fsc-minimal` backend mode that accepts a simplified register sequence.

## Lower-priority follow-ups

- **GEN9 watermark / wm0 programming** — Linux's `skl_print_wm_changes` debug shows wm0 transitions during modeset.  Not actually validated; the backend doesn't enforce wm correctness.
- **DSB (Display State Buffer) command tracing** — backend has `_i915_parse_dsb` for NOOP / MMIO_WRITE / INDEXED_WRITE / GOSUB.  Coverage isn't complete (e.g., POLL opcode skipped).
- **PCH (south display) signals** — `SDEISR` / `SDEIMR` / `SDEIER` for hotplug aren't modelled.  Some real-hardware HPD paths route through PCH.
- **Power-domain reference counting** — `0x45404`, `0x45504` (HSW_PWR_WELL_CTL2 / CTL5) are mirrored bit-by-bit, but the real domain has more state (DC5, DC9, DG2 pcode coordination).
- **DMC firmware** — driver runs with `dmc_firmware_path=/dev/null` to skip the firmware load.  Modelling DMC wakelocks would let `enable_dc=1` work.
- **Multi-monitor SAGV / pmdemand** — `intel_pmdemand_pre_plane_update` runs unconditionally on Gen12+ and writes a complicated set of registers we don't track.
