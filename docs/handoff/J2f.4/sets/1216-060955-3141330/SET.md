# Wave set J2f.4/1216-060955-3141330

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:09:55
- base baseline: a61e675c7f2e5a7e
- --after: RC J2f.3
- files: 1 changed

## Description

J2 int32 port, set 3 (after set 2; behaviour-neutral under fsc): TSC quantities in gpu_intel.fs are int64. intelTsc () = int64 (cpuRdtsc ()) replaces every cpuRdtsc call; intelDelay, intelPollDelay, intelFlipTimeoutCycles, intelFrameCycles, intelMsiGraceCycles, intelLastWaitCycles, the flush/tile/sync/mirror/preserve cycle counters, intelWaitFlip's t0 and intelPollCap (4e9, which overflows int32) are int64; the kcyc log lines print int (x / 1000L) (same text). REMOVES J2: the replaced int-typed cycle lines of the set-2 gpu_intel.fs.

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
