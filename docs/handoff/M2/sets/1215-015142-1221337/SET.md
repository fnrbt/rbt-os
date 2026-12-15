# Wave set M2/1215-015142-1221337

- status: PENDING (queued); never gated
- submitted: 2026-12-15 01:51:42
- base baseline: c8747ce786037d98
- --after: M
- files: 8 changed

## Description

M2 (track M wave 2): process-model GC policy + SMP/runtime fixes. (1) Idle GC only when worth it: thresholds on the share of the free room allocated since the last collection (gcAllocPct; 50% at safe points, 25% with a pause budget) instead of raw occupancy (which collected at every safe point once live > threshold: budget50us went 93 GCs/297M ticks -> 16/29.6M). (2) Buf pressure -> GC: per-proc cleaner-tracked bytes (1 MiB), global low-water epoch (8 MiB free), bufAlloc failure collects+retries once. (3) gcBoundary () hint for pipeline stages (collect at >=25% / 10% budget): mbench req stage boundary live 1136 B vs 9344 mid-request, GC time 32.9M vs 64.7M ticks. (4) [HEAP] counters idlefreed/idleskip/press/bnd/bndlive/otherlive/gctime. (5) bufMetaGet/Set (2 words per buf, J3) - bufEntry 32->48. (6) ringOwnerAlive (creator ctx+serial recorded by ringCreate) for V's bdevComplete. (7) No cross-proc callbacks: xheapCheck/xheapCheckCall (proc.fs); A3-A5 hooks (panicHook, apCpuSetupHook, um dispatch/timer republish) -> raw code addresses; xhci transfer-ring GC arrays -> pageAlloc table; mprocHook removed. (8) SMP races: bufInit/bufCellInit/gcHeapInit/cpuFlagsInit under ipcInitLock with re-check, procSpawnLock/ipcInitLock/gcCopyLock in the per-CPU lock page (eager init in perCpuInit), spawn-copy scratch under gcCopyLock. (9) Spawn copy bugs: from-space range used the NEW size during a pending resize (gcFromSize), and BufRef adoption never matched because fsc gives each record construction site its own typeId (single bufRefMake site + re-learn; K4 adds typeIdOf) - churn 48/72 -> 72/72. (10) PID 0 sets ctx GcActive=1 at image start (K's torture guard). (11) default proc heap 16 KiB (grows on demand), now that K's stale-slot fix landed. Claimed tests: scripts/mbench_check.sh (phases 2/4/5/7/8/9 asserted) and scripts/smp_yield_stress.sh; w selftest PASS (selftest-M2-1215-005024).
 (Resubmitted after wave 1215-014613 rejected it on the old proc.fs conflict: ringOwnerAlive/xheap block moved above procHeapLine so it no longer collides with L's end-of-file append; base.fs 3-way merged onto d4a6c70 (T removed the pointer queue). selftest PASS selftest-M2-1215-014039.)

## Claims (tests)

    bash scripts/mbench_check.sh
    bash scripts/smp_yield_stress.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
