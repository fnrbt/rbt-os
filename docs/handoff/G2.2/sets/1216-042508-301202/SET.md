# Wave set G2.2/1216-042508-301202

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:25:08
- base baseline: afd6c2c29f4474d5
- --after: G2
- files: 3 changed

## Description

G2 (follow-up to G2/1215-212636): GT frequency and RC6 regression gates. New IGT lists pm_rps_adls (ADL-S host RPS: i915_pm_rps basic-api, min-max-config-idle/loaded, fence-order and engine-order with mem=4096 since they use 512 MiB objects and OOM at 2 GiB; i915_pm_rc6_residency rc6-accuracy/rc6-fence) and pm_freq_adlp (ADL-P GuC SLPC + GUCRC: i915_pm_freq_api freq-basic-api/freq-reset/freq-reset-multiple, i915_pm_rps waitboost/reset, rc6-accuracy/rc6-fence; the *reset entries force GPU resets via igt_force_gpu_reset and are tagged allow_hang). check_all full-tier items igt-rps-adls and igt-freq-adlp. ADL-S waitboost/thresholds* stay out until G3's spinner-retire race is fixed. Selftest: 9/9 and 12/12 subtests PASS, strict verdict PASS.

## Claims (tests)

    harness/multi/multi.sh --mode linux --machine q35 "igt:pm_rps_adls,timeout=240"
    harness/multi/multi.sh --mode linux --machine q35 "igt:pm_freq_adlp,platform=adl-p,seed=laptop_edp_1920x1080,timeout=240"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
