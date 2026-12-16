# Wave set J2/1216-104657-2559557

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:46:57
- base baseline: 7505832afda3fa82
- --after: (none)
- files: 9 changed

## Description

J2 set 2 (rebased on d4a6c70f; selftest: all 4 claims PASS): firmware-lit (GOP/seeded) adoption + hotplug run inside the GPU proc. Adoption reads back CDCLK/refclk and each lit pipe (TRANS_DDI_FUNC_CTL port/mode/lanes, DPCD rate, DPCLKA PLL or TC PLL, FIA lanes/pin without touching ownership, EDID mode or link M/N clock); dark connected sinks get lit. The separate HPD proc is gone: mdBind binds J set A hooks gpuDoOutService (HPD poll from gpuProc), gpuDoOutEnable/Disable/Retrain + gpuOutQuiesce (mdShutdown); J set B replaces these with direct calls (agreed with J). New os/gpu_out.fs (before gpu_drv.fs): per-output state, mode lists, in-proc event queue, gpuOutConsumer. Long pulse on a lit DP output with a trained link keeps it. mdWait yields every 1 ms inside a proc. accept_modeset.sh: files.txt-first, seeded mode, ctl steps never fire before their marker. Claims: unseeded ADL-S/ADL-P hotplug + seeded ADL-S eDP+DP and ADL-P laptop eDP+TC1 adoption then hotplug, Linux strict.

## Claims (tests)

    NAME=hp-s EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" CTL_SCRIPT=fakegpu/harness/reference/j2/hp2.ctl DONE_RE_CTL="plugged: pipe B lit \\(#5\\)|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=seed-s-hp SEED_STATE=fakegpu/harness/reference/seed_edp1024_dp1920x1080.json EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" CTL_SCRIPT=fakegpu/harness/reference/j2/hp2.ctl DONE_RE_CTL="plugged: pipe B lit \\(#5\\)|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-tc1-hp SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc1 --tc-mode dp-alt" CTL_SCRIPT=fakegpu/harness/reference/j2/hp-tc.ctl DONE_RE_CTL="retrained \\(#3\\)|FAILED|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh
    NAME=hp-p-tc1 EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:1920x1080 --ext-port tc1 --tc-mode dp-alt" CTL_SCRIPT=fakegpu/harness/reference/j2/hp-tc.ctl DONE_RE_CTL="retrained \(#3\)|FAILED|KERNEL PANIC" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

PASS 2026-12-16 10:45:07 in selftest-J2-1216-084615

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
