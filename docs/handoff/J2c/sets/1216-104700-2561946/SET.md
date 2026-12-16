# Wave set J2c/1216-104700-2561946

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:47:00
- base baseline: 7505832afda3fa82
- --after: J2b
- files: 6 changed

## Description

J2c (after J2b; selftest 3/3 PASS). REMOVES J2b:renamed fields (Pin/Ver/PulseCtl/PulseShift/PipeWellBase/PipeAInPg1 -> GmbusPin/DisplayVer/HpdCtl/HpdShift/PowerWells+HasTypeC), same owner. (1) Laptop eDP 'mode not in EDID' root cause = harness: seeds record the sinks they were captured with (sinks.edid_mode/ext_sink/ext_port/tc_mode) but accept_modeset never passed them, so the model's panel had the default EDID. accept_modeset now appends a seed's sinks (explicit flags win); the laptop seed then adopts eDP 1920x1080 138500 kHz straight from the EDID. (2) accept_modeset: a CTL_SCRIPT run fails unless every step fired and the DONE_RE_CTL success marker was seen (it used to pass on a timeout). (3) OS display-info names now match fakegpu Platform.PlatformDesc (B3): DisplayVer, Ports, PowerWells (pwTgl/pwXelpd), HasTypeC, HpdCtl/HpdShift/GmbusPin; no behaviour change.

## Claims (tests)

    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=p-tc2-x2 EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc2 --tc-mode dp-alt:2" bash fakegpu/harness/accept_modeset.sh
    NAME=seed-p-lap SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440.json EXTRA_MODEL_ARGS="--platform adl-p" TIMEOUT=150 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

PASS 2026-12-16 10:45:40 in selftest-J2c-1216-084616

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
