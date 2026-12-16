# Wave set RC.26/1216-090233-4131378

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:02:33
- base baseline: 69121ee1db096477
- --after: RC.25
- files: 2 changed

## Description

RC.26 (after RC.25): retype_offsets.py parenthesises negative literal offsets, (-4) or -4 becomes (-4<bytes>); before, -4<bytes> without parentheses parsed as subtraction (found by T). Usage text: kDiff returns int64<bytes>, so compare it with 0L<bytes> (FCS flags it). test_retype_offsets.sh covers both negative forms. REMOVES RC.25: nothing (the docstring line is extended).

## Claims (tests)

    bash scripts/test_retype_offsets.sh

## Selftest of this exact set

PASS 2026-12-16 09:02:31 in selftest-RC.26-1216-090225

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
