# Wave set RC.28/1216-103851-2216723

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:38:51
- base baseline: 7505832afda3fa82
- --after: RC.22 RB3.2
- files: 6 changed

## Description

RC.28 (after RC.22, RB3.2): layer scratch memory. raw.fs Raw.scratch (the only code that knows an array's data offset; fsc: one fresh array per request, no module-level state (fsc JIT mode segfaults on any value of a nested module, which is how the layer tests embed raw.fs), page-aligned for >=4096-byte requests, at most 256 KiB, else 0; rbt: 0 until RB3 supplies a native block) and addr.fs kScratch n<bytes> : KPtr. test_addr/test_hw/test_mem/test_dev take scratch from kScratch instead of a tuple's or array's slots (objAddr + 8/16 is object-layout knowledge and breaks under rbt). Touches RB5's test_mem.sh (buffer only). REMOVES RC: landed test_addr objAddr buffer lines (k0 now kScratch). REMOVES RC.13: test_addr tuple buffer. REMOVES RC.16: test_hw tuple buffer. REMOVES RC.19: test_dev heap arena. REMOVES RC.20: test_hw/test_dev buffer lines. REMOVES RC.22: retyped buffer lines (all now kScratch). REMOVES RB5: test_mem.sh memTestBuf/objAddr buffer (now kScratch).

## Claims (tests)

    bash scripts/test_addr.sh
    bash scripts/test_hw.sh
    bash scripts/test_mem.sh
    bash scripts/test_dev.sh
    bash scripts/check_hw_abstraction.sh

## Selftest of this exact set

PASS 2026-12-16 10:38:49 in selftest-RC.28-1216-103803

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
