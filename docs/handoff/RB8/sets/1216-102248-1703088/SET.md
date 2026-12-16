# Wave set RB8/1216-102248-1703088

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:22:48
- base baseline: a26be21a6c7911b1
- --after: RB7.9
- files: 3 changed

## Description

RB8 (rt.fs hook install; after RB7.9): nobody called rtInstallFscHooks, so every rt.fs process/GC entry panicked "hook not installed" under fsc; M's ipc.fs port (M7a) needs rt's selfPid/procBlock live. proc.fs: procRtHooksInit (after yield_) installs adapters: spawn -> spawnWith (window bytes, stack bytes / 4096 pages; -1 -> Pid 0 as rt.fsi says), selfPid -> getMyPid, yield -> yield_, exit -> processExit, gcCollect -> gcIdleCollect (when the GC shim exists), gcSafePoint -> gcSafePoint 1. The hooks with no fsc body yet (switchFromIdle/ToIdle, gcPolicy, cleanerAdd, cleanersDrain) and the two whose bodies compile after proc.fs (startCpu in ap.fs, spawnIsolated in usermode.fs) stay "not installed" (panic with their name), as before. kernel.fs calls it on the BSP right after perCpuInit/setMyPid 0, then prints "[RT] hooks: selfPid=0 procBlock ok"; that first procBlock call also sets up rt's area on the BSP before any AP or proc can race its lazy init. rt.fs unchanged; hook count unchanged (13). Claims: test_boot_rt_hooks.sh (KVM boot: the [RT] line, no "hook not installed"), hw/hook lint.

## Claims (tests)

    bash scripts/check_hw_abstraction.sh --report
    bash scripts/test_boot_rt_hooks.sh

## Selftest of this exact set

PASS 2026-12-16 10:22:28 in selftest-RB8-1216-085430 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
