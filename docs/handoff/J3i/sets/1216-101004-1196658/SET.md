# Wave set J3i/1216-101004-1196658

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:10:04
- base baseline: b36d3179292dca37
- --after: J3h J3g RC.5
- files: 5 changed

## Description

J3 int32 port P1: gpu_bo.fs typed (BO table/fence entries KPtr via kRd/kWr; DmaAddr device addresses; LMEM offsets/sizes int64); RC.md 9.3: per-device gd* and deferred-free rp* tables moved from F# arrays to raw rows in a buf (gdX/gdSetX accessors); boundary edits in gt_comp/gt_intel/gt_main/gt_test. Interim int views (boCpuMap, boDmaAddr, gpuDmaMap...) stay until the gt files are ported. gpuDmaOfLmem local (int32-port: -> dmaOfDevice, RC.10).

## Claims (tests)

    harness/multi/multi.sh --mode os gt
    harness/multi/multi.sh --mode os gt:adlp

## Selftest of this exact set

PASS 2026-12-16 10:10:02 in selftest-J3i-1216-082925 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
