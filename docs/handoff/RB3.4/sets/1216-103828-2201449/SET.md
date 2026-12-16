# Wave set RB3.4/1216-103828-2201449

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:38:28
- base baseline: 7505832afda3fa82
- --after: RB3.3 RC.22 RB7.9
- files: 4 changed

## Description

RB3.4: rbt bodies for os/rt.fs (proc table, per-proc semispace heaps via heapWindowInit+copyGraph, spawn/switch/exit/yield with stack canary + guard page, roots, cleaners with adopt-on-copy, gc, rtEntryNew/fsharpEntry1/2/isrFsharp NoAllocArg) and os/rt_boot.fs (boot-info page v3); rc_attrs NoAllocArg; scripts/test_rt_rbt.sh. REMOVES RC.22: the RB3 failwith placeholders, replaced by the RBT bodies. REMOVES RB7.9: same placeholders.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 10:38:26 in selftest-RB3.4-1216-103748

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
