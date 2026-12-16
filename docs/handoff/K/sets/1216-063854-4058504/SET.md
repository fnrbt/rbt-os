# Wave set K/1216-063854-4058504

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 06:38:54
- base baseline: 2ac89072eefcc0b2
- --after: (none)
- files: 1 changed

## Description

K claim path fix: the landed K claim ran 'fsc test_partial_app_mutable.fsx' from the repo root, but the tests moved to compiler/tests (55b199b), so keep_K_1 fails on every baseline. Same claims with the new path; the test file only gains a header comment. No compiler change.

## Claims (tests)

    bash harness/fsc/repro.sh
    o=$(timeout 600 bin/Debug/net10.0/fsc compiler/tests/test_partial_app_mutable.fsx 2>&1) && echo "$o" | grep -aq "^Result: 0$"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
