# Wave set RB3.2/1216-085645-4013542

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:56:45
- base baseline: df0bed338facb270
- --after: RC.13 RC.24 RB3
- files: 2 changed

## Description

RB3.2 (OS layer v1, os/raw.fs; after RC.13, RC.24 pin 61177bf7, RB3 prelude): Raw wrappers for the runtime. Shared: ctxBase/ctxRead64/ctxWrite64. #if RBT (rbt native-host intrinsics, used only by rt.fs/stubs.fs): procEntryAddr, closureEntryAddr, closureThunkWrite (28-byte arg-shifting thunk), callRaw1..3 (raw SysV code), rootSet/rootClear/rootGet, cleanerAdd, gcCollect, heapWindowInit, copyGraph (root dst slotSet; module record = current), heapEntrySlots ([<HeapEntry>] f: 'a -> unit, pass-through). fsc compiles none of the RBT part. Claim scripts/test_raw_rbt.sh: pinned rbtc --kernel --define RBT --define ADDR64 compiles rbt_prelude+rc_attrs+units+raw and a probe calling every wrapper (incl. HeapEntry pass-through for unit->unit and 'R->unit), nothing undefined; test_addr.sh (fsc) still passes.

## Claims (tests)

    bash scripts/test_raw_rbt.sh
    bash scripts/test_addr.sh

## Selftest of this exact set

PASS 2026-12-16 08:56:35 in selftest-RB3.2-1216-085615

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
