# Wave set Z.6/1216-070311-1053054

- status: PENDING (queued); never gated
- submitted: 2026-12-16 07:03:11
- base baseline: 2e95860e5ca1060f
- --after: Z.5
- files: 2 changed

## Description

Z.7: putx/putx32/putx16/putx8 no longer build a 16-entry digit array on every call (PID 0's kernel heap never collects, so every hex print leaked; found by RB2). Digits are arithmetic (putxDigit) and the loop is a tail recursion (putxFrom), so no array literal and no boxed mutable locals. Output is byte-identical. Claim scripts/test_os_putx.sh: static check (no array literal or mutable in the putx* block) + smp1 boot, [LAPIC]/[PANIC] hex lines well formed (8/16 digits, LAPIC base 0xfee00000). Standalone (no --after).

## Claims (tests)

    bash scripts/test_os_putx.sh

## Selftest of this exact set

PASS 2026-12-16 07:01:10 in selftest-Z.6-1216-065449

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
