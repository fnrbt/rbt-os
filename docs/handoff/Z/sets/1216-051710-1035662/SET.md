# Wave set Z/1216-051710-1035662

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:17:10
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 8 changed

## Description

Z line-atomic console (standalone; no longer --after L): putc/putcSerial collect each line in an out-of-heap per-PID slot (kernel side + ring-3 side; per-CPU slot for PID 0/idle) and emit it whole under the console lock (COM1 + logRing under logRingLock + screen hook) on newline/248-byte cap/putFlush; lock held per line only. A flushed partial line that another slot interrupts gets a line break first, so fragments never glue. yield_/syncBlock flush only the ring-3 slot (dots stream per host turn); processExit and panicReport flush all; spawn resets slots. Direct output before putcLineInit, after panic, and via putcNow (ISR/exception). No heap in emit paths. Test hook os/linetest.fs (fw_cfg opt/fsc/linetest) + scripts/test_os_linetest.sh: 6 procs on smp4, busy-wait and yield_ mid-line; old code glues ([LT1] n=0[LT2]...), new code 240/240 whole lines. Carries L's two run_fake_gpu_vfio_user.sh hunks (SMP=, QEMU_EXTRA=) verbatim so the test runs without L.

## Claims (tests)

    bash scripts/test_os_linetest.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
