# Track B handoff: Intel GPU model core, platform descriptors (TGL/RPL/MTL), Type-C, DPT

## What B owns
- `fakegpu/Core/` model core:
  - Platform.fs (PlatformDesc + descriptors adl-s, adl-p, tgl, rpl-s, rpl-p, mtl; dg2's descriptor data is G6's)
  - State.fs, MemTarget.fs, Mmio.fs dispatch, Ggtt.fs, Dpt.fs, Ppgtt.fs (generic walk)
  - Tc.fs (Type-C), Cx0.fs (new, MTL C10/C20 PHY skeleton), Display.fs (handshake regs, reset domains, forcewake acks, MCR semaphore)
  - Irq.fs master/tile logic, Lint.fs PTE check, Vbt.fs, Options.fs platform parse, Regs.fs entries B added
  - Tests.fs sections: testTcHotplug, testDpt, testPlatformHooks, testTgl, testRpl, testMtlDesc, testStolenSeed
- `fakegpu/Native/Host.fs` (G6 also edits it. G6 agreed to ping B before touching Host/Options/Platform/Tests.)
- Owned by other tracks, so ask before editing:
  - G1: Hpd/Control/Link/Crc/LinkTypes/Hdmi.fs and Pica.fs. B7 adds a Pica.fs stub for G1.
  - G6: Dg2.fs
  - Q: the QEMU device
  - `scripts/probe_linux_gpu_vfio_user.sh` and `run_linux_probe.sh`
- G2 has B's OK to add `WmLatencyUs` to Platform.fs.

## Landed earlier
- DPT set
- TC hotplug B/1214-225905
- B2/1215-000835-181908 (PlatformDesc, MmioHandler hook, Mem.resolve)
- B3/1215-002554-377722 (g.Adlp removed)

Nothing of B's landed today. Everything below is pending.

## Pending wave sets
Chain: B4 -> G6/1216-042620 -> B5 -> B6 -> B7 -> B7.2 -> B7.3. B4.2 hangs off B4.

**B4/1216-084811-3764776** (resubmitted today at R's request)
- Removes the dead Display.pcuDispatch.
- Claim: the coretests build only, because the baseline suite aborts in testStolenSeed until B4.2 lands.

**B4.2/1216-052525-1195524** (after B4)
- Fixes the seed path. Tests.fs gets a `referenceFile` helper: `$FAKEGPU_REF`, then ancestors of the cwd, then ancestors of the dll, then `__SOURCE_DIRECTORY__`.
- Options.fs: a missing `--seed-state` file is now a hard error.
- Claim: coretests.

**B5/1216-042802-364727** (after B4 and G6): TGL-UP3 platform. Claims: coretests plus the ADL-P DP-alt probe.

**B6/1216-043248-439879** (after B5)
- RPL-S (A780) and RPL-P (A7A0) descriptors. `--platform` accepts any name in `Platform.all`.
- Linux strict PASS: probe, DP and DP-alt.

**B7/1216-043253-442328** (after B6): MTL stage 0.
- Descriptor fields: C10/C20 PortPhy, XelpdpWells, MediaVer, HasMediaGt, MemInfoMmio, MaxDc.
- New Cx0.fs.
- Pica.fs stub.
- `Ggtt.updateEntries`.
- Selftest passed.

**B7.2/1216-052847-1366765**: MTL GMD_ID registers and the 12.70 forcewake tables (primary and media GT).

**B7.3/1216-080605-2727673** (after B7.2; selftest PASS, coretests 908/0)
- GuC WOPCM is pre-locked per GT (`Platform.GucWopcm`).
- MTL_STEER_SEMAPHORE 0xFD0/0x380FD0.
- The CCS0 and media-GSC RING_RESET_CTL handshakes.
- The PTE lint accepts PAT bits 53:52 on 12.70+.
- Tests.fs: the absolute trackB scratch paths are replaced by `testScratch` (`$FAKEGPU_TEST_TMP`, else test-scratch/ next to the dll). G3 reported that these paths broke offloaded test runs.

## Unsubmitted work
`handoff/B/overlay/` holds B7.4, the master-unit IRQ for graphics 12.10+ integrated parts. Read `overlay/NOTES.txt` first.
- It builds and core tests pass 911/0 on the dev tree.
- It has no selftest and no Linux run yet.
- Submit it with `w submit B7 <overlay> --next`.

## Current MTL bring-up state
Run: `--platform mtl`, `MODULE_ARGS=disable_display=1`, local VM only. Each fix moved i915 one step further:

| Run | Where i915 failed | Fixed by |
|---|---|---|
| s1a | "Missing case (media.ip.ver == 0)" | B7.2 |
| s1c | MCR semaphore timeout, ccs0/other6 reset timeouts, "Unlocked WOPCM regs with media GT" -> GuC -E2BIG, 2629 false PTE lint hits | B7.3 |
| s1d/s1e (with B7.3) | HWLINT 0. GuC loads and runs. H2G 0x4502/0x100b succeed, but the first H2G that needs a reply, 0x550a, gets "No response" -> -ETIMEDOUT -> wedged | B7.4 |

What s1d/s1e showed:
- With `FAKEGPU_GUC_TRACE=1`, the model receives 0x550a and answers it.
- The cause is that i915 uses dg1_irq_handler for GRAPHICS_VER_FULL >= 12.10, so it enables only DG1_MSTR_TILE_INTR, and the model gated that on IsDgfx. As a result no interrupt is ever delivered on MTL.
- B7.4 fixes this, but no probe has confirmed it.

## Next steps, in order
1. Selftest and submit B7.4 (see `overlay/NOTES.txt`).
2. Run the MTL probe: `scripts/r.sh TREE mtl-sNN EXTRA_MODEL_ARGS="--platform mtl" MODULE_ARGS="disable_display=1" [FAKEGPU_GUC_TRACE=1]`. Find the next failure. Candidates, from `mtl-scope.md`:
   - G3's blocks: media GuC (OTHER instance 16 IRQ, MEDIA_GUC_HOST_INTERRUPT), MI_UPDATE_GTT, and the 12.70 engine table.
   - B's block 14: the BAR2 256 MiB stolen (LMEMBAR) window. It needs:
     - a Platform field;
     - GGC 0x108040 with GGMS=3 and GMS;
     - DSM at +8M;
     - Host.LmemInfo for a non-dGPU;
     - the IntelModel aperture turned off;
     - LM PTEs in MemTarget for MTL.

     It may touch G6's Dg2.fs, so ask G6 first.
3. Build every new overlay as a 3-way merge onto the chain versions (`git merge-file mine base theirs`).
   - Take "theirs" from the newest pending overlay that has the file. For Irq.fs and the other G6 files, rebuild it from `.cache/wave/subs/G6/<id>/changes.diff`.
   - Do not copy files from the dev tree. The dev tree has G1's Mst module, which is not in the chain, and a copied file fails selftest with "Mst not defined".
4. Tell J2 (af41bfe28d0b91a98) about TGL/RPL when B5/B6 land.

## Rulings to keep
- NativeAOT: no reflection, no `%A`, no sprintf/printf/failwithf with value-type holes. Use `$"..."` or `+`.
- Harness-grepped log lines stay byte-identical. The Interfaces.fs contract does not change.
- Never use /tmp. Scratch goes in the scratchpad; QEMU WORKDIRs go under `fakegpu/runs/`.
- The model must act like real hardware as i915 judges it. Use [CI]/[DERIVED] comments for values not taken from a capture. The MTL GucWopcm split is DERIVED, so replace it with a real "GuC WOPCM is already locked" capture if one appears.
- VMs:
  - Cap 3 per track, 1 while a wave gate runs.
  - Linux probes run locally only; mdai runs were invalid.
  - Builds go through `b lease <dir> -- b slot -- dotnet <dll>`.
- Wave sets:
  - Follow-ups are `--next` on the same track.
  - If a submit refuses because lines are dropped, say `REMOVES <track>:<what>` in the desc.
  - Fixing red sets comes before new work.

## External inputs
- i915 reference source: Linux v7.0 tree at `scratchpad/trackG6/dl/linux/drivers/gpu/drm/i915`.
- Firmware comes from the guest modinfo (the probe copies it):
  - TGL: tgl_dmc_ver2_12 / tgl_guc_70 / tgl_huc
  - MTL: `i915/mtl_guc_70.bin` (70.53.0) and the MTL DMC/HuC from modinfo
- No mdai use by B.

## Files here
- `scripts/r.sh`: pinned accept_linux run from a tree.
- `scripts/ct.sh`: core tests for an overlay.
- `scripts/m.sh`, `scripts/compose.py`.
- `mtl-scope.md`: the MTL block list with proposed owners.
- `overlay/`: B7.4.
