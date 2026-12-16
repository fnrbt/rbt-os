# Wave set WFk/1216-104625-2534438

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 10:46:25
- base baseline: 7505832afda3fa82
- --after: RC.28
- files: 2 changed

## Description

WFk (track WF, for C; int32 port): typed twins of the crypto intrinsics, per RC's rule that intrinsics see a stripped KPtr. Appends the crypto*K twins section to os/crypto.fs (owned by C from C.4 on) and adds scripts/test_crypto_k.sh, a JIT check of the twins against the raw intrinsics. Replaces WFk/1216-052640: offsets are int<bytes> after the RC.22 flag day, and the test takes its scratch from RC.28 kScratch 128<bytes> instead of a tuple's objAddr+8. After RC.28.

## Claims (tests)

    scripts/test_crypto_k.sh

## Selftest of this exact set

PASS 2026-12-16 10:46:17 in selftest-WFk-1216-104542

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
