# Track B handoff: Intel GPU model core, DPT, Type-C, platform descriptors

## What B owns
- `fakegpu/Core/`: the i915 device model core, specifically:
  - Platform.fs (PlatformDesc: adl-s, adl-p, dg2; tgl is pending)
  - State.fs (the Gpu type, MmioHandler hook, LocalMem)
  - MemTarget.fs (Mem.resolve, Sys/Local)
  - Mmio.fs dispatch
  - Tc.fs (Type-C: FIA, DKL, TCSS, TC-cold, ownership, ctl `port=`)
  - Dpt.fs, Ggtt.fs, Ppgtt.fs (the generic walk; WalkXeHp is G6's)
  - Display.fs (handshake regs), Vbt.fs, Options.fs (platform parse)
  - the Tests.fs sections testTcHotplug, testDpt, testPlatformHooks, testTgl
- `fakegpu/harness/tc_hotplug.sh`, plus the HOTPLUG_TEST watcher in `scripts/probe_linux_gpu_vfio_user.sh`.
- `fakegpu/Native/Host.fs`. The coordinator handed it to B on 2026-12-15 because track N is finished. G6 also edits it (LmemSize).
- Shared with others, so ask the owner before editing:
  - Hpd/Control/Link/Crc/LinkTypes/Hdmi.fs are G1's (G1 OK'd B's TC hooks).
  - Engine.fs DG2 hooks are G6's (B acked them).

## Landed
- The DPT set (Dpt, Lint, Scanout, FrameDump, testDpt).
- TC hotplug set B/1214-225905 (wave 4, baseline f1eceae3).
- B2/1215-000835-181908: PlatformDesc, the dGPU MmioHandler hook, Mem.resolve in Ggtt/Dpt/Ppgtt.
- B3/1215-002554-377722: every `g.Adlp` site moved to capability fields; `g.Adlp` removed.

## Pending wave sets
- B4/1215-022908-1604448: removes the dead pcode branch (Display.pcuDispatch).
  - It has no --after.
  - Claim: core tests (`... grep -q " 0 failed"`); 733/0 locally.

## Unsubmitted work: TGL-UP3 as a third platform
Location: `handoff/B/overlay/` (repo-relative paths, `.wave/base` = bb5b678). Read `overlay/NOTES.txt` for its state.

What the overlay changes:
- **Platform.fs**
  - New descriptor fields: `PciRevision`, `TcFlavor` (TcTgl | TcAdlp), `TcVbt[]` (per-TC DVO DP/HDMI, AUX, VBT DDC), `TcPllRegs`, `VbtSignature`, `BiosName`.
  - New `tgl` descriptor:
    - 9A49, display 12, rev 0x01.
    - Ports A/B on combo PHYs and TC1..TC6 on ports D..I. There is no port C, matching i915's tgl port_mask; the coordinator said "A-C", which is a discrepancy.
    - TglWells, 2 DBUF slices, 1 FBC, laptop, LPDDR4 (pcode type 3), 4 channels.
  - New `tcCount` helper.
  - The ADL VBT DDC pin is fixed: the VBT now carries ADLP_DDC_BUS_PORT_TC1..4 = 3..6. It used to carry 9..12, which i915 ignored ("Ignoring alternate pin"), though it fell back to the same GMBUS pin.
- **Tc.fs**: generalised to N ports and N FIAs.
  - FIA3 at 0x16F000 added.
  - On TGL (tgl_tc_phy_ops):
    - PHY ownership is DFLEXDPCSSS NOT_SAFE(idx).
    - TC-cold is blocked by pcode 0x26 (TGL_PCODE_TCCOLD; data0 = 0 blocks, 1 unblocks), stored in `g.TcColdBlocked`.
    - There is no TCSS_DDI_STATUS.
  - `owns` now takes `g`.
- **Display.fs**
  - The pcu handler answers 0x26.
  - DDI_BUF H/I is accepted when the port exists.
  - TC PLLs come from `Desc.TcPllRegs` (I915_ADLP_PLL_EXTRA is removed from Regs.fs).
- **Aux.fs**: AUX H/I accepted when the port exists.
- **Link.fs**: adds the `tgl_uy_dp_hbr2` combo table. The tgl_dkl tables were already there.
- **Vbt.fs**: the signature, BIOS name and TC children come from the descriptor.
- **Options.fs**: accepts `--platform tgl` and `--ext-port tc5|tc6`, with a check against tcCount.
- **IntelModel.fs**: config revision now comes from `Desc.PciRevision`. Note that the vfio-user config revision for ADL changes from 1 to 0x0C, which is what inqemu already reports.
- **State.fs**: `TcColdBlocked`.
- **Native/Host.fs**: the `fakegpu_revision` default comes from the descriptor, and `--platform` was added to valueFlags. ADL stays at 0x0C. Q checked the ABI side and is fine with it.
- **probe script**: `--platform tgl` also forces `--stolen-mb 128`.
- **Tests.fs**: `testTgl` covers:
  - device and revision
  - the VBT
  - TC-cold through pcode
  - FIA3 on TC5
  - ownership through the FIA
  - the MG PLL
  - AUX I
  - the ctl `tc6` command

Non-data changes that were unavoidable, for the coordinator's report:
1. A second Type-C PHY flavour: ownership register and TC-cold mechanism.
2. A pcode command (0x26).
3. N FIAs.
4. AUX/DDI_BUF for ports H and I.
5. The revision moving into the descriptor (it needed Host.fs).

Everything else is descriptor data plus tables.

Part (3) of the task, moving Type-C onto the MmioHandler hook, is NOT done, and it does not fall out naturally. The hook runs before the builtin path. That means it would skip PowerMgmt.access/afterWrite, Rc6.access, the clock update and the I915AckForcewake gating, all of which Tc regs currently pass through. Doing it properly needs a second "unit" hook inside regReadBuiltin/regWriteBuiltin.

## Open bugs / notes
- **TGL stepping.** Without the Host.fs change, TGL boots as rev 0x0C, i915 logs "Unknown revision", and the display stepping shows "**". The overlay fixes this, but no Linux run has been done with the fix yet.
- **b gc and queued builds.** b gc evicts builds that are "not in last 3" while a `b slot -- dotnet <dll>` is still queued, which gives "dll does not exist". Wrap the run in `b lease <builddir> -- ...`; `handoff/B/scripts/ct.sh` does this.
- **ct.sh needs a gpu symlink.** It needs `<overlay>.tree/gpu -> ../gpu`, because the Core fsproj references gpu/src/Intel/Gpu.Intel.fsproj. The `sets/gpu` symlink only covered overlays inside `sets/`.

## Next steps, in order
1. Build and run core tests on bb5b678 + B4 + the overlay. Expect about 764 tests, all passing.
2. Run Linux strict tests with B_SO=source from a full tree (shared tree + overlay). Use `handoff/B/scripts/r.sh TREE NAME env...`:
   - `EXTRA_MODEL_ARGS="--platform tgl"`: probe. Check that the stepping is no longer "**" and that there is no "Unknown revision".
   - `EXTRA_MODEL_ARGS="--platform tgl --edid-mode 1920x1080" BACKLIGHT_TEST=1`: eDP.
   - `EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5"`: DP-alt on FIA3. Look for `tc5 phy ownership=display` and `tc-cold blocked` in backend.log.
3. Submit: `w submit B5 <overlay> --after B4`.
   - The description should say "Host.fs: B owns it now; G6 also edits it (LmemSize)".
   - Claim the core tests, plus a tgl probe accept_linux run if the wave runner supports EXTRA_MODEL_ARGS.
4. Tell J2 (af41bfe28d0b91a98) when it lands. J2 already has the field list and the TGL ownership/TC-cold/PLL facts.
5. Optional: implement the "unit hook" for Type-C (see above).

## External inputs
- i915 source used as reference: Linux v7.0 (`scratchpad/trackG6/dl/linux/drivers/gpu/drm/i915`).
  - TGL facts come from intel_tc.c, intel_display_device.c (tgl_desc, tgl_uy_steppings), intel_bios.c (port/aux/ddc maps), intel_ddi_buf_trans.c and intel_display_power_map.c.
- Firmware comes from the guest kernel's modinfo list; the probe copies it:
  - `i915/tgl_dmc_ver2_12.bin` (the probe run loaded v2.12)
  - `tgl_guc_70.bin`
  - `tgl_huc.bin`
- No mdai usage by B.
