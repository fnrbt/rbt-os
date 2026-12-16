# Wave set J2f.3/1216-055448-2487408

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:54:48
- base baseline: 634da45f9fe4444f
- --after: RC J2f.2
- files: 2 changed

## Description

J2 int32 port, set 2 (after J2f.2 and RC's os/addr.fs; behaviour-neutral under fsc): GGTT PTEs and the physical/LMEM addresses behind them are int64. gpu_intel.fs: intelPteRd/intelPteWr/intelPtePhys (64-bit PTE, mask 0x3FFFFFFFF000L); intelDsmBase (BSM lo|hi<<32 now built with int64 ops), intelStolenNext/End, intelInStolen, intelFwStolenTop, intelStolenAlloc, intelMapRange, intelLmemFwBase/FwEnd/DispBase/DispEnd, intelLmemAlloc, intelLmemBlack(Pg), intelScanoutAlloc, intelFbPhys0/1, intelBufPhys, intelSecFb, intelOldPagePhys, intelKeptFirstPhys, intelGgttMap(F) phys -> int64, with int64 align/min/max helpers and intelPutxL (same output as putx). CPU addresses stay int (explicit `int phys` at intelCpuOf/intelOldPageCpu/pageMapIdentity4k) until the framebuffer KPtr set. ISR stub: intelEN64 emits the movabs immediates (BAR0 from intelMmio, the IRQ flag page, LAPIC EOI). intel_modeset.fs: the black-plane PTE is int64 through intelPteWr. REMOVES J2: the replaced int-typed PTE/stolen/LMEM lines and intelEN ... 8 calls of J2f.2/J2e in gpu_intel.fs and intel_modeset.fs (same logic, int64-typed).

## Claims (tests)

    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=tgl-tc5-dp1440 EXTRA_MODEL_ARGS="--platform tgl --ext-sink dp:2560x1440 --ext-port tc5" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=dg2-g12-hdmi1080 PLATFORM=dg2 EXPECT_LIT=1 EXTRA_MODEL_ARGS="--dg2-sku g12 --ext-sink hdmi:1920x1080" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
