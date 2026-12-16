# Wave set Z.3/1216-055112-2410310

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 05:51:12
- base baseline: 409b335d44f37d42
- --after: RC.2 Z.2
- files: 3 changed

## Description

Z.3 (after Z.2, RC.2): int32 port of the line-atomic console (base.fs track-Z section) and os/linetest.fs to addr.fs types. Slot buffers and the per-CPU table are KPtr (putcLineBufs/putcPerCpu, kRd/kWr), slots are int indices, the console lock goes through kAdd (kptrOfObj putcLineLock) 16 + kXchg64, the LAPIC ID read uses a new lapicMmio : MmioBase (mmioOf 0xFEE00000L) in base.fs, kernel.fs passes kptrOf perCpuTable / pageAllocContiguousK. linetest TSC math is int64. Behaviour-neutral under fsc (EFI compiles; claim boots smp4). REMOVES Z: Z's own console comment lines, reworded for slot indices.

## Claims (tests)

    bash scripts/test_os_linetest.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
