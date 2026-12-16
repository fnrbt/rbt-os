# Wave set J2f.5/1216-075916-2269975

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 07:59:16
- base baseline: 324c42b45fea7f7e
- --after: RC J2f.4
- files: 3 changed

## Description

J2 int32 port, set 4 (after set 3; behaviour-neutral under fsc): intel_vbt.fs on os/addr.fs. vbtOpRegion/vbtAddr/vbtBdb are KPtr; vbtU8/16/32 take (KPtr, offset) over kRd*; BDB blocks are addressed by their offset inside the BDB (vbtB8/vbtB16), so no pointer arithmetic outside addr.fs; ASLS is zero-extended to int64 (an OpRegion above 2 GiB stays valid under int32); RVDA is read with kRd64; vbtPutxK prints 64-bit addresses as putx did. pageMapIdentityRange (page.fs, frozen) gets int (int64 k) at the boundary. intel_snps.fs vbtFromSpi copies into pageAllocContiguousK/kWr32. intel_pll.fs: WRPLL best-centrality sentinel 1 <<< 40 -> 0x7FFFFFFF (1 <<< 40 is 256 under int32 shift masking). vbtPutxK computes its digits (no per-call array literal: PID 0 never collects). REMOVES J2: the replaced int-address lines in intel_vbt.fs/intel_snps.fs and the sentinel line in intel_pll.fs.

## Claims (tests)

    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=tgl-tc5-dp1440 EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=dg2-g12-hdmi1080 PLATFORM=dg2 EXPECT_LIT=1 EXTRA_MODEL_ARGS="--dg2-sku g12 --ext-sink hdmi:1920x1080" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

PASS 2026-12-16 07:59:13 in selftest-J2f.5-1216-065943

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
