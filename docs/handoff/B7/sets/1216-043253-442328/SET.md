# Wave set B7/1216-043253-442328

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:32:53
- base baseline: ad9f53c5ce699508
- --after: B6
- files: 7 changed

## Description

B7 (after B6; coordinator request, MTL stage 0): Meteor Lake descriptor and the shared APIs that G1/G2/G3 build MTL on. i915 does not probe MTL yet; later stages add that. Platform.fs: PortPhy cases C10 n (MTL ports A/B) and C20 n (TC1..TC4); PowerWellMap XelpdpWells; new descriptor fields MediaVer/HasMediaGt (standalone media GT, for G3), MemInfoMmio (MTL_MEM_SS_INFO over MMIO, for G2) and MaxDc (4 on display 12+, DG2 1, for G2); helpers c10Ports/c20Ports/isCx0; tcCount counts only Dekel/FIA ports. mtl descriptor: 8086:7D55 rev 0x08, graphics 1270 + media 1300, display 14, ports A/B C10 + TC1..4 C20, XelpdpWells, 4 DBUF slices, FBC x2, LPDDR5x x8 with one QGV point, MMIO 4 MiB, laptop; HasTypeC=false until the C20/PICA stage (the Dekel/FIA Tc.fs model does not apply). New Cx0.fs (agreed with G1): per-port/lane PHY register file in Gpu.Cx0, commit + onLaneCommit hooks, laneReg, pllState (C10Pll from PHY_C10_VDR_PLL 0xC00..0xC13; C20Ctx with the C20 SRAM stage). No MMIO message-bus decode yet. New Pica.fs stub (auxDone; G1 owns it). Ggtt.updateEntries g firstIdx ptes (agreed with G3, the MI_UPDATE_GTT backend): writes PTEs through the GSM path and updates the GGTT page tracking. Note for G1: the PortPhy match in Link.fs gets an incomplete-match warning for C10/C20; it only fails on MTL ports. No behaviour change on existing platforms. Composed check: wave-1216-032604 candidate + B5 + B6 + this, core 894/0 (new testMtlDesc). REMOVES B5: the tcCount doc comment line '/// Type-C ports (TC1..TCn).' is reworded (same owner). Resubmitted on B6/1216-043248 (G6/1216-042620).

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"
    WORKDIR=$PWD/fakegpu/runs/wave-B7-adlp-dpalt-$$ BACKEND_MODE=inqemu HW_LINT=1 EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc1" bash fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
