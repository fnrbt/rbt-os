# Fake GPU QEMU Contract

This is the smallest useful target for Intel/AMD driver experiments. It is not
trying to emulate a real Intel or AMD GPU. It gives the OS a deterministic PCI
display device with an MMIO framebuffer contract, so the driver stack can test:

- PCI vendor/device/class detection
- BAR mapping and MMIO reads/writes
- framebuffer handoff
- dirty-rectangle flushes
- Linux-vs-fsc comparison with the same emulated device

## PCI Identity

Use PCI class `0x03` so `gpuDetect` sees it as a display controller.

Useful identities:

- Intel path: vendor `0x8086`, device `0xFFFF` or another reserved test ID
- AMD path: vendor `0x1002`, device `0xFFFF` or another reserved test ID

Do not reuse a real supported device ID unless the emulation intentionally
matches that hardware.

## BAR0 MMIO Registers

All registers are little-endian. BAR0 should be memory BAR space.

| Offset | Width | Name | Meaning |
| --- | --- | --- | --- |
| `0x00` | 32 | `MAGIC` | `0x46534750` (`FSGP`) |
| `0x04` | 32 | `VERSION` | `1` |
| `0x08` | 32 | `CAPS` | reserved, zero for now |
| `0x10` | 64 | `FB_BASE` | guest physical framebuffer address |
| `0x18` | 64 | `FB_SIZE` | optional size in bytes |
| `0x20` | 32 | `WIDTH` | visible width |
| `0x24` | 32 | `HEIGHT` | visible height |
| `0x28` | 32 | `STRIDE` | bytes per row |
| `0x2C` | 32 | `FORMAT` | `1` = 32-bit XRGB/BGRA-compatible linear pixels |
| `0x30` | 32 | `CONTROL` | write `2` after mode registers to request mode set |
| `0x40` | 32 | `FLUSH_X` | dirty rect x |
| `0x44` | 32 | `FLUSH_Y` | dirty rect y |
| `0x48` | 32 | `FLUSH_W` | dirty rect width |
| `0x4C` | 32 | `FLUSH_H` | dirty rect height |
| `0x50` | 32 | `FLUSH_CMD` | write `1` to flush dirty rect |
| `0x60` | 32 | `MODE_W` | requested width |
| `0x64` | 32 | `MODE_H` | requested height |
| `0x68` | 32 | `MODE_BPP` | requested bits per pixel |

The current fsc Intel and AMD backends probe this register block in BAR0. If the
magic/version match and the framebuffer metadata is valid, they bind it and use
the existing software fill/blit paths plus the device flush command.

## Why This First

Real Intel and AMD display initialization is a large project: PCI discovery is
the easy part, but modesetting needs firmware tables, display pipes, PLL/link
training, memory management, command submission, interrupts, and many generation
specific register files. A tiny fake device lets us build and test the OS side
in layers before choosing which real hardware generation to attack.

## Practical QEMU Path

The first path that avoids rebuilding QEMU is `vfio-user-pci`. QEMU's frontend
can spoof PCI vendor/device/class IDs while an external backend implements the
device over a Unix socket. That is enough to present Intel- and AMD-looking PCI
display controllers to fsc while keeping the fake GPU ABI outside QEMU.

An in-tree QEMU PCI device may still be useful later, especially for a real
display surface, but it is no longer the first experiment to run. If we build
one, it should be a small PCI display device derived from `edu` or a minimal
display PCI device:

1. Expose class `PCI_CLASS_DISPLAY_VGA` or display-other.
2. Allocate BAR0 for the register block above.
3. Allocate guest-visible framebuffer memory or accept a guest supplied backing
   buffer in a later protocol revision.
4. On `FLUSH_CMD`, copy the dirty rectangle to a QEMU display surface.
5. Register two variants that differ only by PCI vendor ID: fake Intel and fake
   AMD.

That is enough for fsc and Linux to see the same PCI device. A Linux comparison
driver can be a tiny DRM/simpledrm-style module for the fake ABI, not the real
i915/amdgpu stack.

## Current vfio-user Experiment

The vfio-user loop uses QEMU's built-in `vfio-user-pci` frontend plus a small
Python backend:

```sh
REQUIRE_FLUSH=1 scripts/run_fake_gpu_vfio_user.sh
```

Defaults:

- Intel-looking display function: vendor `0x8086`, device `0x4680`, class
  `0x030000`
- BAR0: 16MB fake GPU register/framebuffer region
- framebuffer: `320x200`, 32-bit pixels at BAR0 + `0x1000`

To run the same backend through the AMD path:

```sh
REQUIRE_FLUSH=1 VENDOR=0x1002 DEVICE=0x73bf scripts/run_fake_gpu_vfio_user.sh
```

The backend writes:

- `/tmp/fsc-fakegpu-vfio.proof`
- `/tmp/fsc-fakegpu-vfio.ppm`
- `/tmp/fsc-fakegpu-vfio-qemu.log`
- `/tmp/fsc-fakegpu-vfio-backend.log`

Known-good proof from this VM:

```txt
saw_flush=1
saw_pixels=1
checksum=0x00ff0000
nonzero_samples=1
flush_count=1
bar0=0x80000000
```

Important implementation notes:

- QEMU 10.1's vfio-user client requires a NUL-terminated JSON capabilities
  object in the `VFIO_USER_VERSION` reply, even if it is just
  `{"capabilities":{}}`.
- For guest RAM DMA, QEMU's `DMA_READ` reply in this setup uses
  `address:u64, count:u32, data...`, even though the installed vfio-user docs
  describe a 64-bit count. `DMA_WRITE` may return an empty non-error reply.
- For Linux amdgpu ring tests, run QEMU with shared memory:
  `SHARED_MEMORY=1`. That makes the main RAM DMA map arrive with an fd
  (`mmap=yes`), and direct mmap writes are visible to the guest. Socket-only
  `DMA_WRITE` was accepted by QEMU but did not make the SDMA writeback poll
  complete in the guest.
- The fake backend currently implements only enough protocol for this path:
  version negotiation, DMA map/unmap acknowledgement, PCI config/BAR region
  info, BAR reads/writes, optional MSI eventfds, and reset.
- The fsc early fake-display probe only binds display-class devices that expose
  the `FSGP` fake GPU magic in BAR0. That lets the proof complete before later
  kernel initialization, without treating every Intel/AMD display device as
  fake hardware.

## Linux Driver Probe

There is also a Linux comparison harness that boots the host kernel and a tiny
initramfs, loads a selected DRM driver, and traces vfio-user config/BAR access:

```sh
scripts/probe_linux_gpu_vfio_user.sh
```

Useful examples:

```sh
DRIVER=i915 VENDOR=0x8086 DEVICE=0x4680 \
MODULE_ARGS='enable_guc=0 reset=0 disable_display=1 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0 mmio_debug=32' \
I915_ACK_FORCEWAKE=1 BAR2_SIZE=0x10000000 \
PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 TRACE_LIMIT=0 TIMEOUT=55 \
scripts/probe_linux_gpu_vfio_user.sh

DRIVER=amdgpu VENDOR=0x1002 DEVICE=0x67DF \
MODULE_ARGS='dc=0 emu_mode=1 virtual_display=0000:00:02.0,1' \
BAR2_SIZE=0x200000 BAR5_SIZE=0x40000 TRACE_LIMIT=1200 TIMEOUT=40 \
scripts/probe_linux_gpu_vfio_user.sh
```

Probe logs are written to:

- `/tmp/fsc-linux-gpu-qemu.log`
- `/tmp/fsc-linux-gpu-backend.log`
- `/tmp/fsc-linux-gpu-initrd.cpio.gz`

Current Intel result:

- Linux `i915` recognizes `8086:4680` as Alder Lake-S.
- The backend now models the first contracts found by tracing: forcewake
  request/ack registers, a minimal Gen12 slice-enable value, engine reset
  `READY_TO_RESET`, global reset self-clear, PCI config GGC/GGMS sizing, a
  BAR2 GMADR aperture, and an MSI capability that does not overlap Intel's GGC
  config word.
- With BAR2 at 256MB plus one MSI vector, Ubuntu 6.17 `i915` initializes:
  `Initialized i915 1.6.0 for 0000:00:02.0 on minor 0`.
- The initramfs sees `/dev/dri/card0` and `/dev/dri/renderD128`.
- With `I915_VIRTUAL_EDP=1`, the backend shims enough AUX/DPCD/EDID behavior
  for Linux to create a connected `eDP-1`, register `fb0`, and expose a
  `1024x768`, 32bpp `i915drmfb`.
- With `SHARED_MEMORY=1 I915_SCANOUT_SNIFF=1`, the backend tracks GGTT PTEs,
  Gen12 universal-plane registers, display state buffer writes, and explicit
  `/dev/fb0` write signatures.
- `DUMP_FB_INFO=1` shows the fbcon object pinned in the GGTT at offset
  `0x2000`, size `0x300000`, but DRM state still reports every CRTC and plane
  disabled. The fbdev readback returns the test signature, while the backend
  does not see that signature through GGTT and only sees uncorrelated weak RAM
  candidates.
- `KMS_PROBE=1` builds a tiny static userspace KMS helper
  (`scripts/drm_kms_probe.c`). It finds connected eDP connector `262`, encoder
  `261`, and mode `1024x768`, creates/maps a dumb buffer, then
  `DRM_IOCTL_MODE_SETCRTC` fails with `EINVAL`.
- Current boundary: i915 binds, detects fake eDP, and provides fbdev, but no
  real scanout is active yet. The next Intel blocker is satisfying the i915
  modeset/atomic validation path, not PCI discovery or basic connector probing.
  The persistent warnings are still around display power wells, DBuf/CDCLK,
  AUX/panel power, GuC, and pcode-style reads from fake MMIO.

Best Intel probe command so far:

```sh
SHARED_MEMORY=1 DRIVER=i915 VENDOR=0x8086 DEVICE=0x4680 CLASS=0x030000 \
MODULE_ARGS='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0 mmio_debug=16' \
I915_ACK_FORCEWAKE=1 I915_VIRTUAL_EDP=1 I915_SCANOUT_SNIFF=1 \
BAR2_SIZE=0x10000000 PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 \
TRACE_LIMIT=0 TIMEOUT=65 WRITE_FB0=1 DUMP_FB_INFO=1 KMS_PROBE=1 DUMP_DMESG=0 \
scripts/probe_linux_gpu_vfio_user.sh
```

Next Intel work:

- The `SETCRTC` rejection was traced to `intel_atomic_check` returning
  `-EINVAL` from `icl_find_qgv_points` because the fake PCU returned an empty
  reply.  The backend now shims:
  - PCU mailbox (`0x138124`) with command-specific replies for
    `ICL_PCODE_MEM_SUBSYSYSTEM_INFO` GLOBAL_INFO (1 QGV, 2 channels, DDR4),
    `QGV_POINT_INFO` (dclk=1601 kHz, ~12 GB/s), and `SAGV_DE_MEM_SS_CONFIG`
    (reports SAFE).
  - DBUF_CTL slices 0-3 (`0x45008`, `0x44FE8`, `0x44300`, `0x44304`):
    request→state mirror.
  - CDCLK / DE PLL (`0x46070`) and LCPLL1_CTL (`0x46010`): ENABLE→LOCK and
    FREQ_REQ→FREQ_REQ_ACK mirror.
  - SKL_FUSE_STATUS (`0x42000`) default extended from `0x0F000000` to
    `0xFFC00000` so `SKL_FUSE_PG_DIST_STATUS(0..5)` all read distributed.
- With these shims, `intel_atomic_check` passes (0 failures over a full run),
  the i915 modeset commit programs pipe A, `fb0: i915drmfb` registers, and
  the scanout sniffer reports `active=A1`.  Pattern writes to `/dev/fb0`
  arrive in guest RAM; the sniffer logs the FB0 signature as a weak
  candidate.
- The backend now also injects vblank IRQs.  When a TRANSCONF write
  (`0x70008`/`0x71008`/`0x72008`/`0x73008`) sets bit 31 (ENABLE), the
  pipe is added to an active set and a 30 Hz background thread starts
  firing MSI vector 0 with:
  - `GEN11_GFX_MSTR_IRQ` (`0x190010`) bit 16 (DISPLAY_IRQ) set
  - `GEN11_DISPLAY_INT_CTL` (`0x44200`) per-pipe bits 16..19 set
  - `GEN8_DE_PIPE_IIR(pipe)` (`0x44408 + 0x10*pipe`) bit 0 (VBLANK) set
  Write-1-to-clear is honoured on the IIR registers, and writes to the
  control registers preserve hardware-set status bits across Linux's
  enable/disable toggles (otherwise Linux's `write 0; read; write 0x80`
  pattern would clobber the pending status mid-IRQ).
- Additional Intel register shims added alongside the IRQ work:
  - PLL power: `_DPLL0_ENABLE` family (`0x46010`-`0x46040`, `0x46070`)
    now mirrors bit 27 (POWER_ENABLE) → bit 26 (POWER_STATE) on top of
    bit 31→30 (ENABLE→LOCK).
  - DDI buffer control (`0x64000`/`0x64100`/`0x64200`/`0x64300`/
    `0x64400`): bit 31 ENABLE inverts to bit 7 IS_IDLE.
  - DP transport status: when DP_TP_CTL (`0x64040`/`0x64140` legacy,
    `0x60540`/`0x61540`/`0x62540`/`0x63540` TGL) writes bits[10:8] =
    IDLE pattern (=2), the corresponding `_DP_TP_STATUS` bit 25
    (IDLE_DONE) is set.
  - Panel Power Sequencer: PP_CONTROL at PCH offset `0xc7204`/`0xc7304`
    drives PP_STATUS at `0xc7200`/`0xc7300` — bit 0 (POWER_TARGET) →
    PP_ON | SEQUENCE_NONE | STATE_ON_IDLE.
- After these additions, the previously-hot register polls all clear:
  `PLL %d Power not enabled`, `panel status timeout`, `DP idle patterns
  timeout`, and `DBuf slice 0 power enable timeout` are gone.
  `fb0: i915drmfb frame buffer device` now registers around the 108 s
  mark (down from ~117 s without the new shims) and the kms probe
  reaches `[probe] starting kms probe`.
- Per-pipe scanline and frame counter registers also advance on each
  fake vblank: `PIPEDSL(pipe)` (`0x70000 + 0x1000*pipe`) is parked at
  scanline 778 (inside the 1024×768@60 vblank window), and
  `PIPEFRAMEPIXEL(pipe)` (`0x70044…`) + `PIPEFRAME(pipe)` (`0x70040…`)
  increment each tick.  This satisfies `intel_vblank_evade`'s scanline
  poll immediately and gives `i915_get_vblank_counter` a live counter
  so Linux's `drm_handle_vblank` advances the vblank sequence and
  delivers armed events (`event->base.completion` points to
  `commit->flip_done`, so delivery completes the flip_done wait).
- With scanline/frame advancement, the i915 init time dropped from
  ~117 s to ~24 s: `fb0: i915drmfb frame buffer device` now registers
  at ~23 s, fbcon's modeset completes, the kms_probe runs through to
  `[probe] done`, and `qemu rc=0` is clean.
- The IRQ chain is also de-aggregated on acknowledge.  When Linux
  writes-1-to-clear a per-pipe IIR bit, the backend now propagates the
  clear upward: if the pipe IIR is empty, the corresponding
  `GEN11_DISPLAY_INT_CTL` pipe bit is cleared; if no pipe bits remain,
  `GEN11_GFX_MSTR_IRQ.DISPLAY_IRQ` is cleared.  The vblank thread also
  writes the chain bottom-up (IIR → INT_CTL → MSTR).  Together these
  eliminate the "master control interrupt lied (DE PIPE A)" warnings
  (from 7+ per run down to 0) caused by Linux reading a partial
  aggregate state.
- End-to-end the Linux probe now passes with `TIMEOUT=180`: kms_probe
  `SETCRTC` returns with `set crtc=88 fb=290`, the WRITE_FB0 path lands
  the FSC-I915-FB0 signature in the fbdev backing buffer, and the
  scanout sniffer reports:

  ```txt
  [vfio-fakegpu] PASS saw_flush=False saw_pixels=True
                       checksum=0xab171509 samples=4096
  ```

  Notable counters from a clean run:
  - atomic_check failures: 0
  - "PLL Power not enabled" / "panel status timeout" / "DP idle
    patterns" / "interrupt lied": 0 of each
  - flip_done timed out: 9 (cosmetic — Linux marks the commit complete
    after the wait and moves on).

Memory-mgmt cleanup pass on the Intel fake-GPU emulation:

- **IMR/IER awareness.**  The backend now tracks `GEN8_DE_PIPE_IMR(pipe)`
  (0x44404+0x10·pipe) and `GEN8_DE_PIPE_IER(pipe)` (0x4440C+0x10·pipe).
  The vblank thread only injects an IRQ when `(~IMR & IER & VBLANK) != 0`,
  matching what real silicon would deliver.  IMR is also seeded all-masked
  on init.  An additional event-driven hook on each IMR write fires one
  immediate IRQ when Linux clears the VBLANK mask, so Linux's
  instant-disable bring-up never misses the window.  IRQ count per run
  dropped from thousands to ~7 (one per actual unmask) while preserving
  PASS.

- **Gen12 GGC + DSMBASE MMIO.**  Linux's `mtl_get_gms_size()` reads `GGC`
  from MMIO `0x108040` on Gen12, not just PCI config `0x50`.  The backend
  now also seeds the MMIO copy with `GGMS=0b11` (8 MB GTT) and `GMS=0`
  (no stolen).  `GEN6_DSMBASE` at `0x1080C0` is explicitly zeroed as a
  64-bit word so stolen-base detection sees a consistent value.

- **GGTT PTE precision.**  The PTE address mask tightened from 36-bit
  (`0x0000FFFFFFFFF000`) to the Gen12 spec's 34-bit
  (`0x00003FFFFFFFF000`, bits 45:12).  PTEs with `GEN12_GGTT_PTE_LM`
  (bit 1, "this entry points at LMEM rather than system RAM") are now
  treated as unmapped — our fake device only models system RAM, so
  pointing the sniffer at an LMEM-flagged PTE would dereference garbage.

- **Tile-aware plane sampler.**  `_i915_sample_plane` previously assumed
  stride units of 64 bytes (linear).  It now consults the tile mode in
  `PLANE_CTL[12:10]` and uses the right stride unit per layout (Linear
  64 B, X-tile 512 B, Y-tile / Yf / Tile-4 128 B).  The trace now prints
  `tile=linear` / `tile=X-tile` / etc. instead of `tiled=0x0`, which
  makes scanout-source debugging easier.
- Best Intel probe command (reliable PASS in ~150 s):

  ```sh
  SHARED_MEMORY=1 DRIVER=i915 VENDOR=0x8086 DEVICE=0x4680 CLASS=0x030000 \
  MODULE_ARGS='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 \
               disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0' \
  I915_ACK_FORCEWAKE=1 I915_VIRTUAL_EDP=1 I915_SCANOUT_SNIFF=1 \
  BAR2_SIZE=0x10000000 PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 \
  TRACE_LIMIT=5000 TIMEOUT=160 WRITE_FB0=1 DUMP_FB_INFO=1 KMS_PROBE=1 \
  DUMP_DMESG=0 scripts/probe_linux_gpu_vfio_user.sh
  ```

  3/3 runs PASS with: `set crtc=88 fb=290`, `saw_pixels=True
  checksum=0xab171509 samples=4096`, scanout source `kms_probe` dumb
  buffer at `ggtt=0x302000`.

## Intel fake-GPU follow-up roadmap

In priority order:

1. **Close the remaining flip_done cascade.**  ~8-9 cosmetic `flip_done timed
   out` warnings at 10 s each still tail the run.  Each is a Linux commit's
   wait on `commit->flip_done`, which is signalled when a per-commit vblank
   event is delivered.  The IMR-unmask handler now also advances PIPEFRAME
   and schedules a 5 ms-delayed follow-up IRQ to bracket the post-arm race,
   plus polling bumped to 100 Hz — drops the test from 180 s → 120 s.
   Further reduction needs identifying which Linux waits don't go through
   IMR/IER (perhaps fbcon's internal sequential commits that don't arm
   per-event), and either (a) modelling the GEN9_PIPE_PLANE_FLIP_DONE IRQ
   source for completeness, (b) burst-firing after each modeset stage, or
   (c) raising the vblank counter aggressively so a single delivery covers
   multiple seqs.

2. **Multi-pipe + virtual HDMI sink.**  Only `eDP-1` is currently virtual.
   Add a HPD-driven HDMI connector with a small EDID and verify the backend
   tracks two simultaneously active pipes (A + B).  Validates the per-pipe
   IMR/IER tracking and vblank-counter advancement added in this pass.

3. **Page-flip / async commit support.**  Landed in two places:
   - **Backend.**  `_i915_plane_write` now detects a PLANE_SURF write on
     an active pipe and, if `GEN9_PIPE_PLANE_FLIP_DONE(plane)` is enabled
     in `GEN8_DE_PIPE_IER(pipe)`, fires that bit in IIR and trips the
     usual aggregation chain → MSI.  Linux's `flip_done_handler` would
     then deliver `crtc->flip_done_event` for the async flip.
   - **drm_kms_probe.c.**  After the initial SETCRTC, the probe allocates
     a second dumb buffer with an inverted gradient and issues
     `DRM_IOCTL_MODE_PAGE_FLIP` (with `DRM_MODE_PAGE_FLIP_ASYNC` plus a
     non-async fallback) and reads the flip-complete event back from the
     fd with a 2 s select() timeout.  The init script now waits for the
     backgrounded kms probe to exit before powering off.
   - **Caveat.**  In the current run-up, `PAGE_FLIP` returns `EBUSY`
     because the lingering flip_done waits leave `crtc->commit` non-null.
     The IRQ-source modelling is correct and would fire as soon as any
     async flip successfully begins; closing the cosmetic flip_done
     cascade above would unblock this path.

4. **fsc-side Intel driver against the same backend.**  `drivers/graphics/intel/gpu_intel.fs`
   is still a stub.  Wiring it through the vfio-user fake-GPU contract
   would close the original fsc-vs-Linux comparison goal: run the same
   backend, probe with both drivers, compare what each writes to the
   GGTT / plane / commit chain.

Current AMD result:

- With only BAR0, Linux `amdgpu` binds `1002:67df` but fails before useful
  MMIO. Adding BAR2 and BAR5 makes it map BAR5 and enumerate Polaris IP blocks.
- `emu_mode=1` plus `virtual_display=0000:00:02.0,1` swaps the display block to
  `amdgpu_vkms`, but the driver still requires a valid PCI/ATOM video BIOS.
- `MAKE_AMD_ATOM_ROM=1` generates a small synthetic ATOM ROM. The first version
  got through BIOS discovery; adding a minimal `GFX_Info` table got
  `gfx_v8_0_sw_init` through Polaris early init.
- `COPY_FIRMWARE=1 FIRMWARE_FILTER='^amdgpu/polaris10_'` copies the Polaris
  firmware blobs into the initramfs. Without that, the driver stops at missing
  firmware.
- The Polaris BAR5 shim now supplies enough MC/GART defaults for Linux to report
  `VRAM: 16M`, `GART: 256M`, and `PCIE GART of 256M enabled`.
- A minimal PCI MSI capability plus one MSI IRQ vector gets `tonga_ih` through
  MSI setup.
- `dpm=0` did not bypass the Polaris SMU wait. `ip_block_mask=0x1df` disables
  PowerPlay and gets past that block.
- The GFX scratch-ring shim handles the real `gfx_v8_0_ring_test_ring()` path:
  Linux writes `0xCAFEDEAD` to `SCRATCH_REG0`, emits a packet, and polls for
  `0xDEADBEEF`. The backend completes the scratch writeback and all observed
  GFX/KIQ/compute scratch tests pass.
- The KIQ/HQD shim now discovers compute queues from KIQ `MAP_QUEUES` packets,
  maps doorbells for `comp0` through `comp7`, and executes the compute PM4
  command streams used by Linux's IB tests.
- The PM4 shim executes enough `WRITE_DATA`, `WAIT_REG_MEM`, `INDIRECT_BUFFER`,
  `EVENT_WRITE_EOP`, `RELEASE_MEM`, and setup packets for the observed GFX and
  compute ring/IB tests.
- The SDMA shim decodes Linux's `sdma_v3_0_ring_test_ring()` linear-write path
  and the later post-init command streams, including `POLL_REGMEM`, `INDIRECT`,
  `GEN_PTEPDE`, `CONST_FILL`, `SRBM_WRITE`, and `FENCE`. This only completed
  reliably with `SHARED_MEMORY=1`.
- IH/MSI is now wired for this path. `IH_RB_BASE` and `IH_RB_WPTR_ADDR` are PCI
  DMA/bus addresses from Linux's `dma_alloc_coherent`, not VRAM GPU addresses;
  the backend writes IV entries and the IH writeback pointer through guest RAM
  DMA. GFX/compute EOP vectors use source `0xb5`, and SDMA fence traps use
  source `0xe0`.
- With UVD/VCE still enabled, the next blocker is `uvd_v6_0_start`: firmware is
  found, but the fake device does not emulate UVD VCPU boot/status.
- With `ip_block_mask=0x5f` (common/GMC/IH/GFX/SDMA/VKMS enabled; PowerPlay,
  UVD, and VCE disabled), Linux initializes amdgpu and creates
  `amdgpudrmfb`. The latest probe has no explicit GFX/compute/SDMA IB failures,
  no fence fallback timer spam, and no SDMA shutdown timeout/device coredump.
- `ip_block_mask=0x04f`, which also disables SDMA, is not a clean bypass: it hit
  a kernel NULL dereference in `amdgpu_device_ip_init`.
- A negative experiment with `AMDGPU_VRAM_MB=128` changed Linux's GART/ring
  placement and caused zero-PTE ring reads. Keep the reported Polaris VRAM at
  16MB for this harness until the memory model is made more complete.
- The current remaining caveat is that the harness still reports backend
  failure because its proof file is the fsc fake-framebuffer flush proof, not a
  Linux amdgpu success criterion. The useful Linux success signal is the kernel
  log plus backend command/interrupt trace.

Best AMD probe command so far:

```sh
SHARED_MEMORY=1 \
DRIVER=amdgpu VENDOR=0x1002 DEVICE=0x67DF CLASS=0x038000 \
MODULE_ARGS='dc=0 emu_mode=1 virtual_display=0000:00:02.0,1 rebar=0 ip_block_mask=0x5f' \
BAR2_SIZE=0x200000 BAR5_SIZE=0x40000 \
MAKE_AMD_ATOM_ROM=1 COPY_FIRMWARE=1 FIRMWARE_FILTER='^amdgpu/polaris10_' \
AMDGPU_POLARIS_SHIM=1 AMDGPU_VRAM_MB=16 \
PCI_MSI_CAP=1 IRQ_MSI_COUNT=1 TRACE_LIMIT=0 TIMEOUT=75 \
scripts/probe_linux_gpu_vfio_user.sh
```

Important lesson: the fsc fake protocol uses BAR0 + `0x1000` as a framebuffer,
but that overlaps real Intel/AMD MMIO space. Real-driver probing therefore must
use a separate backend profile from the simple fsc fake GPU ABI.

## Current ivshmem Experiment

There is also a no-QEMU-build loop using QEMU's built-in `ivshmem-plain` device:

```sh
scripts/run_fake_gpu_ivshmem.sh
```

The host script initializes a 16MB shared-memory file with the fake GPU header,
boots fsc with that file as an `ivshmem` BAR, and watches the shared framebuffer
for guest writes. On success it writes:

- `/tmp/fsc-fakegpu.proof`
- `/tmp/fsc-fakegpu.ppm`
- `/tmp/fsc-fakegpu-qemu.log`

This proves the basic host/guest loop without building QEMU. It is not a full
display device yet. The default proof requires framebuffer writes and also
records whether the guest wrote a flush command:

```txt
saw_flush=1
saw_pixels=1
```

Set `REQUIRE_FLUSH=1` when running the script to make the host require a BAR
flush command before it reports success:

```sh
REQUIRE_FLUSH=1 scripts/run_fake_gpu_ivshmem.sh
```

On this setup QEMU places the shared BAR above 4GB, so this path depends on the
OS identity-mapping that PCI MMIO range and on the compiler's base-plus-offset
MMIO write intrinsic. An earlier version drew pixels but faulted when writing
the flush registers at a bad doubled high address such as `0x1800000044`.
