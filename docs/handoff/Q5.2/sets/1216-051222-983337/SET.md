# Wave set Q5.2/1216-051222-983337

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:12:22
- base baseline: af575ef42b571049
- --after: Q5
- files: 1 changed

## Description

Q follow-up (after Q5): smoke.sh appends 'CHECK: PASS|FAIL' to its summary.txt so b's run retention (b prune/b slim --auto, run_verdict) slims passing fakegpu/qemu smoke runs (~5-6 MiB each) and keeps failing ones whole; before, the summary had no verdict, so every Q-g* run was 'unknown' and never slimmed. Verified: gate default PASS; b slim --auto --dry-run on its 8 runs: PASS, would free 5-6 MiB each; a failed run (no CHECK line) stays FAIL/unknown -> kept.

## Claims (tests)

    bash fakegpu/qemu/test/gate_smokes.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
