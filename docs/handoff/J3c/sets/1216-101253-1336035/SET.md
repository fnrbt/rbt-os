# Wave set J3c/1216-101253-1336035

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:12:53
- base baseline: eb75f0f6692ab4dc
- --after: (none)
- files: 10 changed

## Description

J3c: GT compositor API (typed messages, kinds 0x0301-0x0306 + reply 0x0380, K's 8-byte header written by hand until [<Message>] lands). New os/gt_comp.fs (server) + os/gt_main.fs (request loop split out of gt_proc.fs). GT_BO_ALLOC (SCANOUT BOs get a pinned GGTT binding; SYS BOs > 2 MiB are 2 MiB-chunked, gpu_bo.fs), GT_BO_GGTT, GT_BO_FREE, GT_KERNEL_LOAD (GKP v1 from a buf), GT_BATCH (<=16 ops: XY_FAST_COLOR_BLT / XY_COLOR_BLT for X-tiled / XY_FAST_COPY_BLT on bcs, G4-ABI GPGPU_WALKER kernels on rcs, on the client's own contexts + PPGTT). Hostile input: per-cid handle ownership, surface extents vs BO size, rect clipping, whole batch rejected before the GPU sees it. Batches run as per-engine parts sequenced by the GT proc; one fence per batch on a per-client software timeline that errors if ANY part fails (later parts dropped, timeline banned). Jobs hold up to 32 BOs. Self-test 31 checks (hook GT_MIN_PASS 31) incl. fault injected in part 1 of a two-engine batch (test-only knob, fw_cfg gttest). files.txt: +2 lines only (gt_comp, gt_main), verified against baseline d4a6c70f; no kernel.fs. G4 verified all 7 compositor kernels bit-exact (84/84) through this API on ADL-S.

## Claims (tests)

    harness/multi/multi.sh --mode os gt

## Selftest of this exact set

PASS 2026-12-16 10:12:52 in selftest-J3c-1216-084547

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
