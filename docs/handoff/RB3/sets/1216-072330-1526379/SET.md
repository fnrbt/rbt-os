# Wave set RB3/1216-072330-1526379

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 07:23:30
- base baseline: 982c26b771ce816b
- --after: RB7.5
- files: 2 changed

## Description

RB3 (os/rbt_prelude.fs rbt-only section, after RB7.5): native-host runtime intrinsics for the #if RBT bodies of os/rt.fs and os/stubs.fs (layer v1), nothing else may name them: procEntryAddr (proc_entry_addr), closureEntryAddr (closure_entry_addr), closureThunkWrite (closure_thunk_write: 28-byte arg-shifting thunk, rbt fsc-os-w3 323502bb), rtCallRaw1..3 (call_raw1..3: raw code, SysV), rtRootSet/rtRootGet (root_set/root_get), rtCleanerAdd (cleaner_add), rtGcCollect (gc_collect), rtHeapWindowInit (rt_heap_window_init), rtCopyGraph (rt_copy_graph root dstCtx moduleRec slotSet), heapEntrySlots (heap_entry_slots, RB6). Each attribute line carries // rbt-only; the claim's fsi probe pins every signature. fsc never compiles this file.

## Claims (tests)

    bash scripts/test_rbt_prelude.sh

## Selftest of this exact set

PASS 2026-12-16 07:23:24 in selftest-RB3-1216-072317

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
