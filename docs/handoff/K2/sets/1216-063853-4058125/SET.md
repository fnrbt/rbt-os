# Wave set K2/1216-063853-4058125

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 06:38:53
- base baseline: 2ac89072eefcc0b2
- --after: (none)
- files: 1 changed

## Description

K2 claim path fix: the landed K2 claim ran 'fsc test_noalloc.fsx' from the repo root, but Z moved the tests to compiler/tests (55b199b), so keep_K2_0 fails 'File not found' on every baseline. Same claims with the new path; the test file only gains a header comment saying how the gate runs it. No compiler change.

## Claims (tests)

    bin/Debug/net10.0/fsc compiler/tests/test_noalloc.fsx | grep -aqx 285
    bash harness/noalloc/run.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
