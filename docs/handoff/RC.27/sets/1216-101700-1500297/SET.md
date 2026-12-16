# Wave set RC.27/1216-101700-1500297

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:17:00
- base baseline: 8ba7d3b308250793
- --after: RC.24
- files: 1 changed

## Description

RC.27 (after RC.24): rbt.pin 61177bf7 -> 4191659f (rbt fsc-os, linear). Adds: [<NoAllocArg>] (#52, RB3 stubs), rt_copy_graph adopts cleaner entries of copied objects (#53, RB3), F# integer division throws as .NET does (DivideByZeroException; OverflowException for MIN / -1) and an uncaught AOT throw traps with ud2 instead of returning garbage, JIT throw counters no longer emitted at a fixed address in AOT code (#54, RB2). test-native ALL 23 GROUPS PASSED. REMOVES RC.24: pin 61177bf7. Claim: test_rbtc_pin.sh.

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

PASS 2026-12-16 10:16:58 in selftest-RC.27-1216-101343

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
