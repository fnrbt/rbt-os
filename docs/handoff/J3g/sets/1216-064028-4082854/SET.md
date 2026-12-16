# Wave set J3g/1216-064028-4082854

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:40:28
- base baseline: 2ac89072eefcc0b2
- --after: J3e RC.4
- files: 1 changed

## Description

J3g (after J3e, RC.4; requested by RB7 via main): every memory-overlay [<Struct>] record in os/gt_comp.fs (12: GT request/reply message layouts, surface view, op slots, rect) becomes [<Struct; RawOverlay>], so the rbt front end treats them as views of memory (reached only through structAt). No behaviour change under fsc. Selftest PASS selftest-J3g-1216-063405 (gt 31/31).

## Claims (tests)

    harness/multi/multi.sh --mode os gt

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-J3g-1216-060855:
    06:30:44 + 1309s  selftest: BUILD FAILED: efi (2f5d12f7f1bbad6d65c3) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-J3g-1216-060855/selftest/build.log; every claim/item that pins a failed or different build FAILS
    06:30:46 + 1312s  claim:J3g:0: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
