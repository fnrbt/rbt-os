# Wave set J2e/1216-052325-1149782

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:23:25
- base baseline: 7cdb892b9c2fde93
- --after: JB V6 G6b
- files: 5 changed

## Description

J2e DG2 (discrete Arc) bind: dGfx detect by did 0x56xx, display ver 13, LMEM scanout via BAR2 with GGTT PTE LM bit, LMEM allocator above firmware fb, black page in LMEM, no stolen/GGC/DSM probe on dGfx; mdBind sets intelIsDgfx before mdInfoInit; launcher PLATFORM=dg2 (card behind pcie-root-port). Claims: DG2 g12+g11 HDMI 1080 rows (Linux strict), s-dp1080, seed-p-lap. Chain --after G6b (LM-bit seed restore fix). REMOVES J2: gpu_out.fs mode-list and quiesce hook declarations (gpuOutModeCountHook/AtHook, gpuOutModeCount/At wrappers, gpuOutQuiesce) and their comments; JB made the GPU proc call mdOutModeCount/mdOutModeAt/mdShutdown directly, so nothing assigns them

## Claims (tests)

    NAME=dg2-g12-hdmi1080 PLATFORM=dg2 EXPECT_LIT=1 EXTRA_MODEL_ARGS="--dg2-sku g12 --ext-sink hdmi:1920x1080" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=dg2-g11-hdmi1080 PLATFORM=dg2 EXPECT_LIT=1 EXTRA_MODEL_ARGS="--ext-sink hdmi:1920x1080" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
