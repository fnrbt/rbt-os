# Wave set RB7.6/1216-073159-1607025

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected RB3 (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 07:31:59
- base baseline: 6eca8a714efdc535
- --after: RB7.5 RB3
- files: 2 changed

## Description

RB7.6 (os/rbt_prelude.fs, after RB7.5 and RB3): overlaySizeOf<'T> () : int, the intrinsic overlay_size_of (rbt front end: the compile-time size of a [<RawOverlay>] record under the current specialization, rbt fsc-os change ## 44 by RB7), for layer v1 mem.fs/hw.fs overlayAt and RB6's host build. Marked rbt-only until K's fsc twin lands in compiler/Main.fs userPrelude; whoever lands second drops the marker, or the parity claim fails. The fsi probe pins its type.

## Claims (tests)

    bash scripts/test_rbt_prelude.sh

## Selftest of this exact set

PASS 2026-12-16 07:31:53 in selftest-RB7.6-1216-073143

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
