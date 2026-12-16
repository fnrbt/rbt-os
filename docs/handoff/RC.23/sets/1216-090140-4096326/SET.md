# Wave set RC.23/1216-090140-4096326

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:01:40
- base baseline: 69121ee1db096477
- --after: RC.22 RC.17
- files: 3 changed

## Description

RC.23 (lint + docs; after RC.22, RC.17): temporary files. check_hw_abstraction.sh: rt_heap.fs (M8: runtime moved verbatim out of ipc.fs) and pci_compat.fs (RB8: MSI-X compat) join the layer allowlist, and a line ratchet in the new docs/handoff/RC/temp_baseline.txt (rt_heap.fs <= 900, pci_compat.fs <= 150 non-blank non-comment lines) is enforced even with --report; both must be gone by S5. OS_TRACKS.txt (--patch): TEMPORARY FILES section (owners, fold-in/deletion rules) and LAYER CONVENTIONS ADDED 2026-12-16 (int<bytes> offsets + retype_offsets.py, lyr* internals, #if ADDR64 only, Deadline opacity, time panic before calibration). REMOVES RC.22: the old ALLOW line (same list plus rt_heap/pci_compat).

## Claims (tests)

    bash scripts/check_hw_abstraction.sh --report
    bash scripts/test_rbt_handoff_docs.sh

## Selftest of this exact set

PASS 2026-12-16 09:01:38 in selftest-RC.23-1216-085904

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
