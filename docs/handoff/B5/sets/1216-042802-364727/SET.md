# Wave set B5/1216-042802-364727

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:28:02
- base baseline: 3e13058f4fc96a47
- --after: B4 G6
- files: 14 changed

## Description

B5 (after B4; coordinator request): Tiger Lake (TGL-UP3, 8086:9A49) as a third Intel platform, mostly as data. Platform.fs: new PlatformDesc fields PciRevision, TcFlavor (TcTgl | TcAdlp), TcVbt (per-TC VBT DVO/AUX/DDC), TcPllRegs, VbtSignature, BiosName; tgl descriptor = display 12, rev 0x01 (GT B0 / display C0), ports A/B combo + TC1..TC6 on ports D..I (no port C, as i915 tgl port_mask), TglWells, 2 DBUF slices, 1 FBC, laptop, LPDDR4 x4. Non-data changes (unavoidable): Tc.fs generalised to N TC ports / N FIAs (FIA3 0x16F000) with the TGL PHY flavour (tgl_tc_phy_ops: ownership in FIA DFLEXDPCSSS NOT_SAFE, TC-cold blocked by pcode TGL_PCODE_TCCOLD 0x26 -> Display.pcu, no TCSS_DDI_STATUS; Tc.owns takes g); AUX/DDI_BUF for ports H/I (Aux.fs, Display.fs); TC PLLs from Desc.TcPllRegs (I915_ADLP_PLL_EXTRA removed); Link.fs tgl_uy_dp_hbr2 combo table; Vbt.fs children/signature from the descriptor; Options --platform tgl, --ext-port tc5/tc6 (checked against the TC count); PCI revision from the descriptor in IntelModel and in fakegpu/Native/Host.fs (fakegpu_revision default = descriptor PciRevision, --platform added to valueFlags; ADL stays 0x0C; Host.fs is B-owned now per coordinator, G6 also edits it (LmemSize); Q checked the ABI side). Fix: ADL-P VBT DDC pins now the ADLP_DDC_BUS_PORT_TC values 3..6 (were 9..12, ignored by i915). Side effect: vfio-user config revision for ADL 1 -> 0x0C (= inqemu). Probe script: --platform tgl forces --stolen-mb 128. Type-C on the MmioHandler hook not done: the hook bypasses PowerMgmt.access/afterWrite/Rc6/I915AckForcewake, needs an in-builtin unit hook. Core 788/0 (new testTgl). Linux strict PASS, HWLINT 0, on bb5b678+B4+this: tgl probe (stepping C0, no Unknown revision), tgl eDP BACKLIGHT_TEST=1, tgl DP-alt on TC5/FIA3 (2560x1440 on DP-5, tc-cold blocked via pcode, tc5 phy ownership via FIA). Resubmitted after R's withdrawal: Tests.fs 3-way merged onto the shared tree, so the GOP seed path keeps Z's repo-relative __SOURCE_DIRECTORY__ form (the stale-base absolute path is gone); no other change. Rebased for wave 1216-032604's Host.fs conflict with G6: the revision default keeps G6's Dg2.sku stepping for discrete parts and uses the descriptor PciRevision for integrated ones. Composed check: wave candidate + B5 + B6 + B7 core 894/0. Rebased onto G6/1216-042620, which moved the dGPU stepping into the model constructor: HostOptions.Revision now defaults to the descriptor PciRevision.

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"
    WORKDIR=$PWD/fakegpu/runs/wave-B5-tgl-dpalt-$$ BACKEND_MODE=inqemu HW_LINT=1 EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5" bash fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
