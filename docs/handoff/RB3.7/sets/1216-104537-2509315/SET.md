# Wave set RB3.7/1216-104537-2509315

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:45:37
- base baseline: 7505832afda3fa82
- --after: RB3.5
- files: 2 changed

## Description

RB3.7: rt.fs gcPressureAdd (per-heap off-heap pressure counts toward the gcSafePoint threshold) and gcCleanersLiveAll (every proc heap's cleaner count) for M.rtc ipc/mbench; fsc branch stubs that M.rtc fills.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 10:45:36 in selftest-RB3.7-1216-104458

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
