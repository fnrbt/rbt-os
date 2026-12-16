# Wave set RC.24/1216-085310-3948045

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:53:10
- base baseline: df0bed338facb270
- --after: RC.12
- files: 1 changed

## Description

RC.24 (after RC.12): rbt.pin 5c512101 -> 61177bf7 (rbt fsc-os, linear on 5c512101). Adds: RB6 heap-entry roots (#42), RB3 28-byte closure thunk shift (#43), RB5 QuoteLang strings below AllocEnd and native Substring/String(char[]) (#45), RB7 overlaySizeOf (#46), RB2 AOT CallIndirect without the JIT exec guard (fixes the fault at the first closure call in booted images, #47), local-closure heap-entry roots (#48), unit-of-measure RawOverlay fields (#49), rbtc --run for fsc/rbt parity claims (#50), self tail calls become jumps (#51). test-native ALL 23 GROUPS PASSED; S2 gate 17/17 booted with it (RB2). REMOVES RC.12: pin 5c512101. Claim: test_rbtc_pin.sh.

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

PASS 2026-12-16 08:53:08 in selftest-RC.24-1216-084838

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
