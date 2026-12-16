# Wave set RC.33/1216-111325-3506896

- status: PENDING (queued); never gated
- submitted: 2026-12-16 11:13:25
- base baseline: 57ea37a775fdf1c4
- --after: RC.32
- files: 1 changed

## Description

RC.33 (after RC.32): rbt.pin 53bffa94 -> 11503d06 (rbt fsc-os, linear, CHANGES #56, RB2). [<NoAlloc>] functions stay out of line, so a bare [<NoAlloc>] body is now checked: small ones were inlined into unchecked callers before, so OS code that relied on that hole now fails its NoAlloc check. Adds the str_char_unchecked intrinsic (string code unit, no bounds check, no throw path) for a NoAlloc putS. test-native ALL 23 GROUPS PASSED; rbtc --kernel nothing undefined. REMOVES RC.32: pin 53bffa94. Claim: test_rbtc_pin.sh.

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

PASS 2026-12-16 11:13:23 in selftest-RC.33-1216-111203

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
