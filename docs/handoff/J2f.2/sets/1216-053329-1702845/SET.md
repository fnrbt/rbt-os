# Wave set J2f.2/1216-053329-1702845

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:33:29
- base baseline: c9d0bc29e52562bf
- --after: RC J2f
- files: 3 changed

## Description

J2 int32 port, set 1 (after J2f and RC's os/addr.fs; behaviour-neutral under fsc): the Intel BAR0 (GTTMMADR) base is typed. gpu_intel.fs: new intelMmio : MmioBase, intelSetBar0 (sets it and the raw intelBar0 int, which stays in step only for not-yet-ported readers: gt_intel/gt_proc/gt_test (J3/GT), the ISR stub emitter and pageMapIdentityRange), intelAt reg -> MmioBase. intelRd/intelWr = mmioRd32/mmioWr32 intelMmio; all 20 structAt<T> (intelBar0 + reg) overlays -> mmioStruct<T> (intelAt reg); fake-GPU magic/size reads -> mmioRd32; GGTT PTE reads/writes -> mmioRd64/mmioWr64 (PTE values stay int until the GGTT set). intel_hpd.fs mdBind and gpu_intel bind use intelSetBar0; intel_modeset.fs black-page PTE write -> mmioWr64. Every display file reaches registers through intelRd/intelWr, so register access is now typed end to end. REMOVES J2: the replaced raw intelBar0 + off accesses in gpu_intel.fs, intel_hpd.fs, intel_modeset.fs (same accesses through os/addr.fs).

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
