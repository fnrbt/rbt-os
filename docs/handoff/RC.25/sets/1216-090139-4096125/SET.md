# Wave set RC.25/1216-090139-4096125

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:01:39
- base baseline: 69121ee1db096477
- --after: RC.22
- files: 2 changed

## Description

RC.25 (after RC.22): retype_offsets.py --lint (used by check_hw_abstraction.sh) reports only certain findings, untyped integer LITERAL offsets. An expression or variable may already be int<bytes> (the script can't see types; A hit false positives on kAdd x (i * audPeriodSize), kZero k stRingSize), so it is never a lint finding; FCS type-checks it. --check and rewrite mode still list REVIEW lines. test_retype_offsets.sh covers typed-variable arguments in lint mode. REMOVES RC.22: the lint-mode REVIEW reporting.

## Claims (tests)

    bash scripts/test_retype_offsets.sh

## Selftest of this exact set

PASS 2026-12-16 09:01:37 in selftest-RC.25-1216-085956

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
