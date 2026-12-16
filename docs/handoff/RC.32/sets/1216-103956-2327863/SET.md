# Wave set RC.32/1216-103956-2327863

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:39:56
- base baseline: 7505832afda3fa82
- --after: RC.27
- files: 1 changed

## Description

RC.32 (after RC.27): rbt.pin 4191659f -> 53bffa94 (rbt fsc-os, linear, CHANGES #55, RB2). cpu_cmpxchg64 / cpu_read_flags confirmed at parity with fsc KX's int64 signatures (no codegen change; both intrinsics existed); run-time check 19 adds a 1000-step CAS increment loop plus a stale-CAS miss. test-native ALL 23 GROUPS PASSED; rbtc --kernel nothing undefined. REMOVES RC.27: pin 4191659f. Claim: test_rbtc_pin.sh.

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

PASS 2026-12-16 10:39:55 in selftest-RC.32-1216-103820

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
