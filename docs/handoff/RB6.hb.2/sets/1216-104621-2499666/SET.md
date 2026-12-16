# Wave set RB6.hb.2/1216-104621-2499666

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:46:21
- base baseline: 7505832afda3fa82
- --after: RC.30 RB6.hb
- files: 5 changed

## Description

tools/hostbuild follow-up (RB6, after RB6.hb and RC.30): stand-ins take RC.30's length rule (kCopy/kZero int<bytes> in addr, memmove-safe; new kCopyL/kZeroL int64<bytes>; kFlushRange/kSum64/kEq/crc32*/crc32c* int<bytes>); host rt gains RB3's rt.fsi additions for M's ipc.fs: cleanerKindWithAdopt (adopt never runs: one host heap), gcPressureAdd (clamped at 0, counts toward the gcSafePoint threshold), gcCleanersLiveAll. Tests for each (175 checks). REMOVES RB6.hb:standin/mem.fs kCopy/kZero bodies move to standin/addr.fs (RC.30 puts them in addr.fs).

## Claims (tests)

    tools/hostbuild/build.sh . .cache/hostbuild-claim

## Selftest of this exact set

PASS 2026-12-16 10:46:19 in selftest-RB6.hb.2-1216-104523

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
