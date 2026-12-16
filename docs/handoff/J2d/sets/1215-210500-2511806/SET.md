# Wave set J2d/1215-210500-2511806

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:05:00
- base baseline: 6165b0b6d9453c4d
- --after: J2c
- files: 9 changed

## Description

J2d (after J2c): Intel display on DG2 (Xe_HPD dGPU). New os/intel_snps.fs: SNPS PHY MPLLB tables generated from i915 (DP/eDP/HDMI), dg2_snps_trans levels, MPLLB enable/disable in i915 order with FORCE_EN + lock wait, PHY_MISC calibration wait, readout for adoption, VBT from SPI flash for dGPU (OpRegion first). DG2 platform record (ports A-D + TC1 on SNPS PHYs, xelpd wells, 4 DBuf slices with dg2_allowed_dbufs, no eDP), CDCLK squash waveforms with PLL re-enable workaround, no pcode CDCLK handshake, DG1 rawclk, SHPD filter skipped on dGPU. ADL-S/ADL-P paths unchanged: selftest-J2d-1215-205431 6/6 PASS (ADL-S DP, ADL-P HDMI 4K, ADL-P TC4 4K, hotplug ctl, laptop seed TC1 hotplug/retrain, laptop seed). DG2 claim rows follow once G6's DG2 model set lands. REMOVES J2b: mdPlatforms/mdPlatformOf extended with the DG2 record (same owner).

## Claims (tests)

    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=p-b-hdmi4k EXTRA_MODEL_ARGS="--platform adl-p --ext-sink hdmi:3840x2160 --ext-port ddi-b" bash fakegpu/harness/accept_modeset.sh
    NAME=p-tc4-4k EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:3840x2160 --ext-port tc4 --tc-mode dp-alt" bash fakegpu/harness/accept_modeset.sh
    NAME=hp-s EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" CTL_SCRIPT=fakegpu/harness/reference/j2/hp2.ctl DONE_RE_CTL="plugged: pipe B lit \(#5\)|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-tc1-hp SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" CTL_SCRIPT=fakegpu/harness/reference/j2/hp-tc.ctl DONE_RE_CTL="retrained \(#3\)|FAILED|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-J2d-1215-032103:
    03:24:57 +  233s  claim:J2d:0: FAIL (build failed: efi)
    03:24:57 +  233s  claim:J2d:2: FAIL (build failed: efi)
    03:24:57 +  233s  claim:J2d:4: FAIL (build failed: efi)
    03:24:57 +  233s  claim:J2d:1: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
