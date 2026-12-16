# Wave set KD/1216-112043-3685448

- status: PENDING (queued); never gated
- submitted: 2026-12-16 11:20:43
- base baseline: 57ea37a775fdf1c4
- --after: RC.27 KB
- files: 1 changed

## Description

KD (test only, after RC.27,KB): drop the rbt-known-diff tags in compiler/tests/int32/divrem.fsx; rbt.pin 4191659f (RC.27) has RB2's F# division semantics (MIN/-1, MIN%-1 throw OverflowException), so the int32 corpus's rbt leg now checks those lines too.

## Claims (tests)

    bash harness/fsc/int32_corpus.sh

## Selftest of this exact set

PASS 2026-12-16 11:20:41 in selftest-KD-1216-112002

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
