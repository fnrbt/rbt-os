# Wave set RC.30/1216-104211-2398994

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:42:11
- base baseline: 7505832afda3fa82
- --after: RC.28 RB5
- files: 3 changed

## Description

RC.30 (after RC.28, RB5): layer names M's ipc port needs, and the length rule (main 2026-12-16; RC.md). addr.fs: kIsNull; type SpinLock = KPtr with spinLockK/spinUnlockK (xchg on a raw word, pause); kCopy is overlap-safe (memmove; was not). mem.fs (RB5's): kCopyB/kZeroB renamed kCopyL/kZeroL (int64<bytes>, kernel buffers over 2 GB), kFlushRange/kSum64/kEq/crc32*/crc32c* lengths int<bytes>; overlay<'T> and overlayStride (overlayAt/overlaySize wait for fsc overlaySizeOf from K). test_mem.sh: L forms renamed, P1-P5 cover kCopy overlap, kIsNull, the lock word and overlays. REMOVES RB5: kCopyB/kZeroB names and int64<bytes> lengths (renamed/retyped), and test_mem.sh calls using them. REMOVES RC: landed addr.fs kCopy body (now overlap-safe). REMOVES RC.22: addr.fs kCopy body (now overlap-safe) and test_mem kCopyB lines. REMOVES RC.28: none intended (addr.fs context).

## Claims (tests)

    bash scripts/test_mem.sh
    bash scripts/test_addr.sh
    bash scripts/test_page_int32.sh
    bash scripts/check_hw_abstraction.sh

## Selftest of this exact set

PASS 2026-12-16 10:42:09 in selftest-RC.30-1216-103921

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
