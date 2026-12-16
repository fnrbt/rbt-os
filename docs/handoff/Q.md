# Track Q handoff: QEMU (fakegpu/qemu), as of the 2026-12-16 wind-down

## What Q owns
- `fakegpu/qemu/`: the pinned QEMU build and our patch series.
  - `qemu-version.sh`: pins QEMU **11.1.4**, `qemu-11.1.4.tar.xz`,
    sha256 `2ec793f6eb71425797906837e05f7539df2ba580810d5bcfcbb06f2dc9b07458`.
    The gpg key is optional; the sha256 is enforced.
  - `build.sh`: extract, apply patches, configure x86_64-softmmu, build, check that
    the fsc devices are present, then swap the prefix atomically. Run it through
    `tools/build/b path qemu`. For a private tree you MUST export
    `B_ROOT=<tree> B_STORE=/home/dave/Dev/fsc/.cache/b`; without B_ROOT, b (and
    therefore gate_smokes.sh) silently uses the SHARED tree's QEMU. Since Q5, build.sh
    rejects a non-numeric JOBS.
  - `mkpatch.sh`: regenerates the single patch
    `patches/0001-hw-display-add-fsc-intel-gpu.patch` from `device/` plus the
    `device/tree/` full-file overrides of QEMU sources. Edit `device/`, then rerun
    mkpatch.
  - `device/fsc_intel_gpu.c`: host devices `fsc-pci-model`, `fsc-intel-gpu`,
    `fsc-platform-model` and `fsc-usb-model`. Each one dlopens a model .so. The
    ABIs are `abi/fsc_pci_model.h` (landed: draft 8; Q4 = draft 9; Q5 = draft 10),
    `abi/fakegpu_model.h` (synced from fakegpu/Native) and `abi/fsc_usb_model.h`.
  - `device/tree/`:
    - accel/tcg/icount-common.c (rr fix)
    - hw/acpi/core.c, acpi-stub.c (acpi_rtc_alarm)
    - hw/rtc/mc146818rtc.c (S0 RTC alarm)
    - hw/audio/* (A's HDA)
    - hw/i386/pc.c, pc_q35.c, include/hw/i386/pc.h (smbus-function)
    - hw/usb/hcd-xhci.c (Stop-EP rewind)
    - system/main.c (FSC_RR hook)
    - In Q5: hw/pci-host/q35.c + include/hw/pci-host/q35.h (alternate host-bridge
      identity) and target/i386/tcg/system/misc_helper.c (PKG C-state MSRs, weak hook)
  - `device/rr/fsc-rr`: the record/replay wrapper (FSC_RR=record|replay).
  - `stub/`, `test/`, `smoke.sh`: stub models, guest test modules, smoke runner.
  - `test/gate_smokes.sh` is Q's wave claim. Modes:
    - default: gpu, intx, msix-pc, msix-q35, multi-q35, plat-q35, aux-ovmf, plus
      multi-tcg from Q5
    - `rr`, `s2idle`, `hda` (Q3), `dgpu` (Q4)
- Rule: other tracks' QEMU-side changes come to Q, and Q integrates and submits them.

## Landed
- Earlier: Q/1214-223713-3151599, Q/1214-231423-3780961, Q/1215-010216-694197 (rr),
  Q2/1215-012320-983489 (S0 RTC alarm -> RTC_STS/SCI; s2idle gate).
- **Nothing landed on 12-16.**

## Q3: NOT pending (rejected collectively). Resubmit it first.
- Last id: Q3/1216-085904-4056412, `--after Q2` (Q2 has landed).
  - Claims: `bash fakegpu/qemu/test/gate_smokes.sh hda` and
    `bash fakegpu/qemu/test/gate_smokes.sh`.
  - Content: A's ALC256 codec, intel-hda cAVS wake, the hda gate mode, and the
    fsc_smoke.c INTx fix.
- In wave 1216-111229 Q3's own claims PASSED, and so did keep:Q:0. The batch was
  rejected as "unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0
  host-paths keep:R2:0 keep:RB7:0"; none of those are Q's.
- The overlay is in `handoff/Q/Q3-overlay/` (see its NOTES.txt) and also in
  `.cache/wave/subs/Q3/1216-085904-4056412`.
- Earlier rejection (wave 1216-044307): a gate_smokes default intx failure under
  KVM. The handler was IRQF_SHARED and counted every call, so "handled > raised"
  (511 vs 503). Fixed in fsc_smoke.c: the handler counts a call only when CTRL_IRQS
  has advanced, else returns IRQ_NONE. Selftest PASS: intx reported "handled 338
  (raised 462)". The same flake was the baseline's "pre-existing" keep:Q:0 failure.

## Pending sets (R exports them to docs/handoff/Q/sets/)
- **Q4/1215-210329-2494905**, `--after Q3`. Draft 9: G6's LMEM + Resizable BAR,
  plus a BAR-slot collision check.
  - Claims: `gate_smokes.sh dgpu`, `gate_smokes.sh`.
- **Q5/1216-040048-4030603**, `--after A2`. Draft 10:
  - PKG C-state MSRs under TCG:
    - 0xE2 reads 0x8008; 0x60D/0x630/0x632 count residency from the vCPUs'
      halted state and the model's `fakegpu_pkg_cstate_limit`.
    - Under icount it accrues only on the timer.
  - multi-GSI aux lines (aux-gsi1..3).
  - q35 host-bridge alternate identity (`-global mch.x-alt-id=VVVV:DDDD:RR`,
    `mch.x-alt-model=<dev id>`; config windows 0x60-0x6f and 0xb8-0xbf go to the
    model).
  - BAR RAM alias and stolen attach.
  - gate: multi-tcg mode; s2idle q35-icount forced to ACCEL=tcg.
  - Its 0001 patch also contains A2's hda-intel-hdmi hunk.
  - Claims: `gate_smokes.sh`, `gate_smokes.sh s2idle`, `gate_smokes.sh rr`.
- **Q5.2/1216-051222-983337**, `--after Q5`. smoke.sh appends "CHECK: PASS|FAIL"
  to summary.txt, so `b slim`/prune can classify the runs.
  - Claim: `gate_smokes.sh`.
- Chained behind Q3 (other owners): A, A2..A7, AP2, AP2.2, T.2.

## Unsubmitted work: `handoff/Q/overlay/` (see NOTES.txt; delta in `lps0-vs-Q5.2.diff`)
- AP asked for an opt-in FADT LOW_POWER_S0 flag. This adds a machine property:
  `-machine q35,fadt-low-power-s0=on` (pc and q35; default off) sets FADT flags
  bit 21.
- s2idle gate hardening:
  - New variant q35-lps0: checks bit 21, mem_sleep defaulting to [s2idle], and
    `suspend_stats/last_hw_sleep`.
  - Every variant must go suspend entry -> exit in under 20 s of guest time.
  - Variants without lps0 must have bit 21 clear.
  - q35-icount gets `-rtc base=utc,clock=vm`.
- State: BUILDS (b qemu eb53da31cd2fa7bd13cf). UNTESTED: the gate was still queued
  at wind-down and was killed. Base: the Q5.2 tree. Submit `--after Q5.2`.

## Open bugs / notes
1. i915_pm_rps waitboost spinner hang: G3 owns it; Q is cleared. Q's bisect
   evidence is in the earlier handoff. Next step: G3 runs FSC_RR=record on a
   hanging run.
2. Without rr, icount runs still take host-timed inputs. "Deterministic under
   icount" holds only with rr.
3. With `-icount ... sleep=off`, always use `-rtc base=utc,clock=vm`. Otherwise
   the RTC alarm fires on host time while the idle guest warps ahead. AP's "late
   AMD s2idle RTC wake" turned out to be exactly this; it was NOT a QEMU bug, and
   AP has fixed their hook.
4. The vvfat assertion `mapping->mode & MODE_DELETED` (block/vvfat.c:1901,
   fat:32:rw) is noted in upstream-drafts.txt as note 4. It hasn't been
   investigated or filed.
5. The VM queue starved non-gate work while gates ran back to back. R fixed it in
   b e6511ef (2 slots are kept for non-gate work while a gate is queuing).

## Upstream (NOT posted; needs the user's approval)
`handoff/Q/upstream-drafts.txt`:
1. rr + icount sleep=off: replay events never run.
2. xHCI Stop Endpoint skips the stopped TD.
3. An S0 RTC alarm doesn't set RTC_STS, so s2idle rtcwake never wakes.
4. The vvfat note.

Our fixes are in device/tree. The patches stay local; the text is in the handoff.

## Exact next steps, in order
1. Resubmit Q3 from `handoff/Q/Q3-overlay` (rebuild the full intel-hda.c from the
   diff, or use subs/Q3/1216-085904-4056412): run `w selftest Q3 <ov> --test
   '...hda' --test '...gate_smokes.sh' --after Q2`, then `w submit Q3 <ov>
   --replace ...`. Then tell main and R, because 12+ sets wait on it.
2. Watch Q4, Q5 and Q5.2 through the waves; fix them if they're rejected. Q5 must
   stay whole.
3. Test the LPS0 overlay: put it on a Q5.2 tree, set B_ROOT, and run
   `gate_smokes.sh s2idle` and the default mode. Check the risks listed in
   NOTES.txt, then submit `--after Q5.2` and give AP the id.
4. Run E's test_record.sh (virtio cqp, BACKEND=4) on our QEMU and on stock, once
   E's set 3 is queued.
5. Main's decisions:
   - (b) splitting the core into fsc_model_core.{c,h}: only after Q5 lands.
   - (a) G3 rr help: only on request.
   - (c) exposing PKG C-states to Linux tools: dropped (turbostat covers it).

## Rulings to keep
- Never land into the shared tree. Use `w submit` with claims, after a PASSing
  `w selftest`. Keep claims cheap and deterministic. Submit each finished, tested
  logical change as its own small set. Fixing red or rejected sets comes before
  new work.
- Wrap VMs in `b vm` (at most 3 at a time) and build through b. Never use /tmp;
  never use DISPLAY=:1. Put run files under fakegpu/runs/Q-<name>.
- Monitor socket paths must stay under 108 bytes (run from a short symlink such as
  fakegpu/runs/Q-tNN).
- No upstream posting without the user's approval.
- Fake hardware must behave like real hardware, as judged by Linux.

## External inputs
- QEMU 11.1.4 tarball and its sha256 (above). Firmware: SeaBIOS/OVMF from the
  tarball plus the host's /usr/share/ovmf/OVMF.fd. Guest kernel: the host's
  running kernel (smoke.sh builds the modules against /lib/modules/$KVER/build).
  zstd is needed for fsc-rr. mdai is not used.

## Scripts: handoff/Q/scripts
runsmokes.sh, repro.sh (waitboost), s2i-t.sh. They contain scratch paths, so
adjust them before use.
