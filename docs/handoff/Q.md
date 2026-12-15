# Track Q handoff: QEMU (fakegpu/qemu)

## What Q owns
- `fakegpu/qemu/`: the pinned QEMU build and our patch series.
  - `qemu-version.sh`: pins QEMU **11.1.4**, `qemu-11.1.4.tar.xz`,
    sha256 `2ec793f6eb71425797906837e05f7539df2ba580810d5bcfcbb06f2dc9b07458`.
    The gpg key is optional; the sha256 is enforced.
  - `build.sh`: the build recipe (extract, apply patches, configure
    x86_64-softmmu, build, check that the fsc devices appear in `-device help`,
    then switch the prefix atomically). Normally run through `tools/build/b path qemu`.
  - `mkpatch.sh`: regenerates `patches/0001-hw-display-add-fsc-intel-gpu.patch`
    from `device/` (our files) plus `device/tree/` (full-file overrides of QEMU
    sources, diffed against the pristine tarball). **The whole patch series is
    that single 0001 file.** Edit `device/`, then rerun mkpatch.
  - `device/fsc_intel_gpu.c`: host devices `fsc-pci-model`, `fsc-intel-gpu`,
    `fsc-platform-model`, `fsc-usb-model`. They dlopen a model .so; the ABI is in
    `abi/fsc_pci_model.h` (draft 8 landed, draft 9 in the overlay),
    `abi/fakegpu_model.h` and `abi/fsc_usb_model.h`.
  - `device/tree/`: accel/tcg/icount-common.c (rr fix), hw/acpi/core.c and
    acpi-stub.c, hw/rtc/mc146818rtc.c (S0 RTC alarm), hw/audio/* (A's HDA:
    intel-hda-adl, hda-intel-hdmi, hda-realtek-alc after Q3), hw/i386/pc*.c
    (q35 smbus-function), hw/usb/hcd-xhci.c (Stop-EP rewind), system/main.c
    (FSC_RR hook).
  - `device/rr/fsc-rr` and `rr`: record/replay wrapper (FSC_RR=record|replay,
    retention/gc, zstd, compares on replay). `README.md` has the rr section with
    overhead numbers.
  - `stub/`, `test/`, `smoke.sh`: stub models, guest test modules, smoke runner.
  - `test/gate_smokes.sh`: Q's wave claim. Modes: default (7 device smokes), `rr`,
    `s2idle`, `hda` (in Q3), `dgpu` (in the overlay).
- Rule: other tracks' QEMU-side changes come to Q, and Q integrates and submits them.

## Landed (set ids)
- Q/1214-223713-3151599 (wave 1214-224130): A display audio (ABI draft 7),
  W fsc-usb-model + xHCI Stop-EP rewind, G3 aperture_watch (draft 8), mkpatch
  new-file fix, gate_smokes.sh.
- Q/1214-231423-3780961: fsc-usb-model SET_ADDRESS fix (W).
- Q/1215-010216-694197 (wave 1215-014613): rr set. Upstream bug fix for icount
  sleep=off replay events, fsc-rr retention/gc, separate stdout/stderr compare,
  README overhead table, `gate_smokes.sh rr`.
- Q2/1215-012320-983489 (wave 1215-014613): RTC alarm sets PM1_STS.RTC_STS + SCI
  in S0 (s2idle rtcwake works), `gate_smokes.sh s2idle`.
- Before the wave system: the rr hooks (system/main.c, fsc-rr), draft 6 and earlier.

## Pending sets
- **Q3/1215-032001-2021150**, `--after Q2` (Q2 has landed): A's ALC256 analog
  codec (new hw/audio/hda-realtek-alc.c) plus intel-hda cAVS resume-well
  WAKEEN/STATESTS and wake-in-reset to STATESTS/PME.
  Claims: `bash fakegpu/qemu/test/gate_smokes.sh hda`, `bash fakegpu/qemu/test/gate_smokes.sh`.
  Both PASSed on the private tree before submit.
- A/1215-032733-2163513 is chained `--after Q3` (A's hook side).

## Unsubmitted work
- **Draft 9 (G6: LMEM + Resizable BAR)**: `handoff/Q/overlay/` (on top of Q3),
  state in `overlay/NOTES.txt`, one diff in `handoff/Q/draft9-vs-shared.diff`.
  Builds. DGPU smokes PASS on SeaBIOS root, SeaBIOS root port 1G/8G, OVMF root
  port 1G. The final small edit (skip a model BAR at exactly the LMEM index) is
  built but not run.
- Earlier "SeaBIOS garbage BAR4" root cause, fixed in the overlay: the stub's
  MSI-X BAR3 was 64-bit and used BAR register slots 3+4, so LMEM on BAR4 aliased
  its upper half. The host now fails realize on BAR register-slot collisions. The
  stub uses LMEM on BAR2 like real DG2 (G6's CI log: 56a0, BAR0 16M MMIO, BAR2
  16G 64-bit pref, behind a 4fa0/4fa4 switch) with MSI-X on BAR4. A second stub
  bug: the BAR0 register window stopped at 0x60, so the LMEM registers were RAM.

## Open bugs
1. **i915_pm_rps waitboost spinner hang (owned by G3 now; Q is cleared).**
   Fence timeout about 41 s guest time, waitboost FAIL. It is a nondeterministic
   race whose odds depend on host timing and the QEMU binary. G2 saw hangs on both
   a78adce and f2a31dd at the same guest time. Q's split, spec
   waitboost+thresholds with model so_c5, MEMORY=2048:
   - f2a31dd: HANG 3/3.
   - f2a31dd with device/tree reverted: HANG 1/1.
   - f2a31dd with fsc_intel_gpu.c reverted: PASS 2/2.
   - aperture-fast=off: PASS 1/1.
   - a78adce: PASS 3/3.
   - waitboost alone: PASS on both.
   The aperture did nothing in the hanging runs (0 slow accesses, 0 aliases).
   Ruled out: rr (not active), isolate (in-process), MSI (synchronous), model
   wall clock/GC threads (per G2's grep).
   Next: G3 should FSC_RR=record a hanging run and replay it.
2. Without rr, icount runs still take host-timed inputs (main-loop I/O, stdio
   serial backpressure, idle warp points). So "deterministic under icount" holds
   only with rr.
3. One qtree8 default gate run printed FAIL with all 7 smokes at rc=0. The
   failing line was truncated; the rerun PASSed. Treated as transient.
4. With -icount sleep=off, use `-rtc clock=vm`. The default host-clock RTC alarm
   fires after wall time.

## Upstream (NOT posted; needs the user's approval)
`handoff/Q/upstream-drafts.txt` has three drafts: (1) rr + icount sleep=off replay
events never run; (2) xHCI Stop Endpoint skips the stopped TD; (3) the S0 RTC
alarm doesn't set RTC_STS, so s2idle rtcwake never wakes. Our fixes are all in
device/tree.

## Exact next steps, in order
1. Watch Q3 in the wave. If it's rejected, fix it and resubmit (A's set is chained).
2. Draft 9: put `handoff/Q/overlay/` on top of Q3 in a private tree, build
   (`B_ROOT=<tree> tools/build/b path qemu`), and run `gate_smokes.sh dgpu` and the
   default mode. Also run the multi harness Linux device set on that QEMU to check
   that no existing model trips the BAR-slot check. Then submit as Q4 `--after Q3`
   and send G6 the set id. Possibly add a migration post_load for the REBAR size.
3. Help G3 rr-record and replay the waitboost hang.
4. PKG C-state MSRs (low priority): G2's `fakegpu_pkg_cstate_limit(void *m)` has
   landed (returns 0, 8 or 10). Host work: MSR 0xE2 (PKG_CST_CONFIG_CONTROL)
   reading 0x8008 (limit from that export); residency MSRs 0x60D, 0x3F8-0x3FA,
   0x630-0x632; and an ADL CPU model so intel_pmc_core binds.
5. Later: a `b slim --pass` question for R (also drop rr-*/ dirs on PASS?),
   split the core into fsc_model_core.{c,h}, and delete old run dirs
   `fakegpu/runs/Q-*` and the symlinks `fakegpu/runs/Q-t*`.

## External inputs
- QEMU 11.1.4 tarball, sha256 as above (`fakegpu/qemu/dl/`, fetched by build.sh).
- Firmware: SeaBIOS and OVMF from the QEMU tarball and the host's
  /usr/share/ovmf/OVMF.fd. Guest kernel: the host's running kernel (smoke.sh builds
  test modules against /lib/modules/$KVER/build).
- zstd is used by fsc-rr for compression.
- mdai: not used by Q.

## Scripts (handoff/Q/scripts)
- runsmokes.sh: runs smoke specs (at most 3 at once).
- repro.sh: the waitboost repro with a pinned .so and QEMU.
- s2i-t.sh: s2idle timing probe.
They have this host's scratch paths baked in, so adjust them.
