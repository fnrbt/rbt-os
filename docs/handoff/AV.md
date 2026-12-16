# Track AV: AMD Vega APU GPU model (fakeamd), everything except display

## Owned
- `fakeamd/` (new): an emulated Raven 1002:15dd / Picasso 1002:15d8 (GC 9.1.0, gfx902). It uses the same architecture as fakegpu/: an F# Core, a NativeAOT .so (`fakeamd/Native`, libfakeamd.so) and the in-QEMU fsc-pci-model.
  - `Core/`: one file per IP block, plus a per-chip table in `Chip.fs`.
    - Nbio7, Gmc9 (GART, 4-level VM, invalidation engines, MMHUB semaphore).
    - Ih (vega10).
    - Psp10 HLE (GPCOM ring, TMR, LOAD_IP_FW, ASD/TA).
    - Smu10 HLE.
    - Gfx9: CP gfx ring, KIQ, MEC HQD banking, MAP/UNMAP_QUEUES, a PM4 subset, RLC.
    - Sdma4 (4.1).
    - Vcn1: decode/encode/JPEG rings, stubbed.
  - `Engine.fs`: a Runner on the device clock and an FwSlot per firmware. `Lint.fs` produces HWLINT.
  - `regs/gen_regs.py` generates `raven_regs.fs` and `raven_regnames.txt` from the Linux asic_reg headers (gc_9_0, mmhub_1_0, sdma0_4_1, ...).
  - `harness/`: `mkvbios.py` (56 KiB VBIOS), `vfct.py` (ACPI VFCT), `amd_verdict.py` (the strict verdict: dmesg, test_ib, fence_info, rebind, HWLINT).
  - `multi/vega/` hook: guest debugfs checks, an unbind/rebind cycle, `AMD_REBIND=0` to skip it, and `dev_fw_filter`.
  - `Tests/`: a model self-test with no VM. `DERIVED.md` records the sources and the unverified behaviour.
- `harness/multi/multi.sh`: the optional `dev_fw_filter` hook (MODULE ERE).
- `scripts/test_fakeamd_model.sh`: the claim for the self-test.

## Landed today
- Nothing yet.

## Pending
- **AV/1216-043818-585248** (no --after):
  - Contents: fakeamd as it stood at ~04:38 plus the multi.sh `dev_fw_filter` change.
  - Claim: `scripts/test_fakeamd_model.sh`.
  - Its multi.sh is from base ad9f53c5. My hunks don't overlap R's hostfiles lines, so the 3-way compose should be fine. If it is refused, resubmit with the multi.sh from `handoff/AV/overlay/`.
- **AV.2, not submitted:** in `handoff/AV/overlay/`, described in `handoff/AV/NOTES.txt`.
  - It is tested: run r5n PASSED the strict verdict with rebind skipped.
  - Submit it `--after AV` with claims `scripts/test_fakeamd_model.sh` and `AMD_REBIND=0 bash harness/multi/multi.sh --mode linux vega`.
  - Its description must say: first bind only, rebind not covered.

## State (verified by Linux 7.0.0-48 amdgpu, q35, QEMU with fsc-pci-model)
- **First bind:**
  - Init completes: VBIOS from VFCT, "No object header, skipping DM", VRAM/GART, PSP with 34 commands and 0 failures, SMU with 77 messages, KIQ, 8 KCQs plus the KFD HIQ mapped.
  - Every ring test passes: gfx, comp×8, kiq, sdma0, vcn_dec, vcn_enc0/1 and jpeg_dec.
  - debugfs amdgpu_test_ib reports "ib ring tests passed"; fence_info shows every ring signalled.
  - HWLINT 0.
- **Unbind then rebind: FAILS (open bug, below).**

## Open bug: rebind, the KIQ ring test times out (-110), so "KCQ enable failed"
- **Fixed already** (in overlay/): KCQ UNMAP_QUEUES with action RESET_QUEUES now zeroes the HQD's PQ_RPTR/WPTR.
  - amdgpu's mqd_init reads CP_HQD_PQ_RPTR for a fresh queue.
  - Before the fix, rebind restarted the compute queues at a stale rptr and executed garbage (r3).
- **Evidence from r5** (the model log in overlay has MAP/UNMAP and first-doorbell logging):
  1. The KIQ (comp_2.1.0) is deactivated by MMIO at unbind (rptr=wptr=2816).
  2. It is re-activated by MMIO at rebind, at ring 0xa00000; size is read as 262144 dw on both binds.
  3. CP_MEC_CNTL goes 0x503f0010 then 0. The first KIQ doorbell is wptr 256 with rptr 0, while the queue is "running" and not halted.
  4. The test value never lands in SCRATCH_REG0. No exception is logged and there is no lint.
  5. The gfx ring gets its doorbell (wptr 1024) just before the KIQ does.
- **Ruled out:**
  - The halt state: the queue is un-halted.
  - Doorbell routing: the doorbell reaches comp_2.1.0.
  - Stale rptr: it is 0.
  - A lost Runner timer: no evidence. Main ruled that the guard is NOT to be added without evidence.
- **Suspects:**
  - (a) The ring fetch through GART faults, so the CP executes zeros. Faults are latched but were not logged; overlay-diag/ adds that logging.
  - (b) DMA failures after unbind were silenced ("further failures not logged"); overlay-diag/ counts them.
  - (c) The gfx queue may block the shared runner: check whether `runQueue gfxQ` loops or Waits forever after rebind.
- **Next diagnostic:** apply overlay-diag/, then boot `vega` with rebind on and read the model log after "UNMAP comp_2.1.0".

## Next steps, in order
1. Land AV, then submit AV.2 (above).
2. Fix the rebind bug; claim the full cycle as AV.3 with `AMD_REBIND` at its default of 1.
3. More cycles: suspend/resume (amdgpu_pm_suspend or rtcwake s2idle), GPU reset (debugfs amdgpu_gpu_recover) and module reload. Then libdrm amdgpu_test and the IGT amdgpu_* tests.
4. Compute dispatch with AG:
   - AG's `gpu/src/Amd/Gpu.Amd.fsproj` (AmdEmu9) is in AG set AG/1216-044151-636904.
   - On DISPATCH_DIRECT, build the Dispatch record from COMPUTE_* registers. PgmAddr = (PGM_HI<<40)|(PGM_LO<<8); NumThread = &0x3FF; ShMemBases(vmid). Use an IGpuMem over VmView, and Step it from the Runner until it Completes; only then does RELEASE_MEM run.
   - A fault goes to LatchFault, then a VM fault IV, and the queue hangs.
   - AG's guest test is amd_gka_test (in AG's overlay ovguest/fakeamd/harness/guest/). Run it with `/gka 4` on renderD128; the verdict line is "AMD GKA RESULT PASS".
5. VBIOS display: real Raven VBIOSes carry ATOM object/connector tables, so DC loads with eDP plus DP/HDMI. Add them (from atomfirmware.h, recorded in DERIVED.md) so DM loads; the display IP belongs to track AD. Keep the VFCT under the 64 KiB acpitable cap.
6. VCN 1.0 encode HLE producing real H.264. Judge it by VA-API radeonsi (ffmpeg h264_vaapi) with a clean decode and PSNR. Renoir (VCN 2, GC 9.3.0) is the second chip.
7. Write DERIVED.md entries for every new behaviour. Retire scripts/fake_gpu_vfio_user.py once its AMD behaviour is mined.

## Rulings to keep
- Fidelity:
  - The model does what real hardware does, as judged by Linux amdgpu. Never shape it to our OS.
  - Every behaviour needs a Linux-observable test; whatever Linux cannot observe goes in DERIVED.md as unverified.
  - Unproven fixes (for example the timer guard) stay out.
- Firmware: HLE at the driver interface. Never commit blobs; use host /lib/firmware read-only. Record tags and sha256 only.
- NativeAOT: no sprintf, printf, %A, or default DU/record ToString. Use `$""` interpolation with plain values only (an interpolated DU or record goes through %A).
- Process rules:
  - Never wrap w selftest, b vm or b slot in an outer `timeout`.
  - At most 3 queued b slot commands per track. Use `b slot --remote-ok` only for pure compile/test, never for NativeAOT publish.
  - No /tmp; no DISPLAY=:1; no git; no direct edits to the shared tree, only overlays and w.
  - ../gpu is read-only.
- Display belongs to AD and the OS recorder to E; the AMD OS driver is AO.

## External inputs
- Linux: guest kernel 7.0.0-48-generic (host modules). The register headers and driver source are Linux v7.0 `drivers/gpu/drm/amd`; scratch had a subset copy at trackAV/linux/. gen_regs.py needs `.../amd/include`.
- Firmware: host linux-firmware 20260319.git217ca6e4.1ubuntu, amdgpu/raven_* and picasso_* (.bin.zst). The sha256 values are in handoff/AV/firmware-sha256.txt. The multi hook ships only `^amdgpu/<chip>_` files.
- QEMU: the repo QEMU with the fsc-pci-model ABI (pci_caps, stolen_range, subsystem, revision). Q's draft 10 (bar_ram_alias, stolen_attach; Q5 set) is not adopted yet.
