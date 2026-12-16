# Wave set J3e/1216-024405-3218716

- status: PENDING (queued); never gated
- submitted: 2026-12-16 02:44:05
- base baseline: 0cefc3c3edd8b752
- --after: J3c
- files: 1 changed

## Description

J3e (after J3c, requested by G4): GT_BATCH kernel ops accept any surface format (ABI v0.2: fmt 1-4 on any surface, e.g. R8 destinations of kernels 8-12); fill/copy blits still require 32 bpp. One line in os/gt_comp.fs. Selftest: gt PASS.

## Claims (tests)

    harness/multi/multi.sh --mode os gt

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
