# Wave set Z.7/1216-080147-2554035

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 08:01:47
- base baseline: 2dd2640d1a09c54f
- --after: JB Z.6
- files: 2 changed

## Description

Z.7 (after Z.6, JB): remove the dead putcHook* console mirror (JB's GPU proc tails logRing; nothing installs the hook); putcCpuTag reads the LAPIC ID via lapicMmio. REMOVES J: putcHook/putcHookActive/putcHookBusy/putcHookLock/putcRunHook in base.fs and panicReport's putcHookActive <- 0 in ap.fs, per J. REMOVES Z: the hook parameter/calls in Z's own emit path and its comment. REMOVES L: the raw-pointer putcCpuTag line (same function via lapicMmio).

## Claims (tests)

    bash scripts/test_os_linetest.sh

## Selftest of this exact set

PASS 2026-12-16 08:01:44 in selftest-Z.7-1216-070317

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
