# Wave set RB3.8/1216-105140-2715565

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:51:40
- base baseline: 2cf69a520737348e
- --after: RC.28 RB3.9 RB6.hb
- files: 4 changed

## Description

RB3.8: Raw.scratch rbt body: one region of its own pages (rt.fs rtScratchInit, 256 KiB from the page allocator, called by kernel.fs right after pageInit) handed to Raw.scratchInit; zeroed, bump-allocated, never freed, top-word canary checked at every switch (rtStackCanaryCheck). fsc: scratchInit no-op, scratchCanaryOk true. Host layer Raw gets both names (RB6.hb gate). REMOVES RC.28: the rbt 0L placeholder.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 10:51:39 in selftest-RB3.8-1216-105103

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
