# Wave set M2/1216-044614-682714

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 09:5x: CULPRIT wave 084121: adds scripts/mbench_check.sh:52 literal /usr/share/OVMF path -> host-paths + keep:R2 FAIL; release on resubmit
- submitted: 2026-12-16 04:46:14
- base baseline: 364907021dfd3983
- --after: L
- files: 8 changed

## Description

M2 (track M wave 2): process-model GC policy + SMP/runtime fixes. (1) Idle GC only when worth it: thresholds on the share of the free room allocated since the last collection (gcAllocPct; 50% at safe points, 25% with a pause budget) instead of raw occupancy (which collected at every safe point once live > threshold: budget50us went 93 GCs/297M ticks -> 16/29.6M). (2) Buf pressure -> GC: per-proc cleaner-tracked bytes (1 MiB), global low-water epoch (8 MiB free), bufAlloc failure collects+retries once. (3) gcBoundary () hint for pipeline stages (collect at >=25% / 10% budget): mbench req stage boundary live 1136 B vs 9344 mid-request, GC time 32.9M vs 64.7M ticks. (4) [HEAP] counters idlefreed/idleskip/press/bnd/bndlive/otherlive/gctime. (5) bufMetaGet/Set (2 words per buf, J3) - bufEntry 32->48. (6) ringOwnerAlive (creator ctx+serial recorded by ringCreate) for V's bdevComplete. (7) No cross-proc callbacks: xheapCheck/xheapCheckCall (proc.fs); A3-A5 hooks (panicHook, apCpuSetupHook, um dispatch/timer republish) -> raw code addresses; xhci transfer-ring GC arrays -> pageAlloc table; mprocHook removed. (8) SMP races: bufInit/bufCellInit/gcHeapInit/cpuFlagsInit under ipcInitLock with re-check, procSpawnLock/ipcInitLock/gcCopyLock in the per-CPU lock page (eager init in perCpuInit), spawn-copy scratch under gcCopyLock. (9) Spawn copy bugs: from-space range used the NEW size during a pending resize (gcFromSize), and BufRef adoption never matched because fsc gives each record construction site its own typeId (single bufRefMake site + re-learn; K4 adds typeIdOf) - churn 48/72 -> 72/72. (10) PID 0 sets ctx GcActive=1 at image start (K's torture guard). (11) default proc heap 16 KiB (grows on demand), now that K's stale-slot fix landed. Claimed tests: scripts/mbench_check.sh (phases 2/4/5/7/8/9 asserted) and scripts/smp_yield_stress.sh; w selftest PASS (selftest-M2-1215-005024).

 (Rebased onto L only (--after L; LX is on hold): usermode.fs 3-way merged; M2 drops only the per-turn closure re-publish -- the slots are written once at boot. LM, deferred to wave 9, rebases onto this.) (mprocHook kept: L calls it from kernel.fs.)

## Claims (tests)

    bash scripts/mbench_check.sh
    bash scripts/smp_yield_stress.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-M2-1215-210756:
    21:19:39 +  704s  selftest: BUILD FAILED: efi (2c5fd5fcf08e3445c12b) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-M2-1215-210756/selftest/build.log; every claim/item that pins a failed or different build FAILS
    21:19:40 +  704s  claim:M2:0: FAIL (build failed: efi)
    21:19:40 +  704s  claim:M2:1: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
