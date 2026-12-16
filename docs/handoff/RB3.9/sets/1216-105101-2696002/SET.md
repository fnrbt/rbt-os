# Wave set RB3.9/1216-105101-2696002

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:51:01
- base baseline: 2cf69a520737348e
- --after: RB3.7
- files: 2 changed

## Description

RB3.9: the console UART named once, in hw.fs: uartConsole (COM1), uartTxReady, and [<NoAlloc>] lock-free polled panicPutByte/panicPutHex; rt.fs's exception panic uses them (coordinator/RC: rt.fs must not know COM1). REMOVES RB3.5: rt.fs's own COM1 panic writer (rtPanicUart, its LSR poll and hex digits), replaced by the hw.fs primitives.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash scripts/test_stubs_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 10:50:59 in selftest-RB3.9-1216-105024

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
