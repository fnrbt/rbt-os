# Wave set LM/1215-033250-2237416

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:32:50
- base baseline: 8d3b04b309f4e77e
- --after: LX LU
- files: 6 changed

## Description

LM (after LX, LU): multiple isolated (ring-3) procs. Per-proc ICB page (ctrl-page layout) with its own syscall/timer/trampoline stubs, kernel stack, XSAVE area, user PML4; umCurTable[LAPIC id] = current ICB per CPU, shared vector-48 entry jumps to the current ICB's timer stub; LSTAR + TSS.RSP0 written per dispatch (umHostBind); per-CPU TSS table. One native host proc per isolated proc, runnable on any CPU (no BSP-only gate). fw_cfg opt/fsc/r3multi=<n>: n ring-3 counter procs + [R3] fairness monitor; opt/fsc/xmmtest=<n>: n seeded SIMD checkers (per-proc patterns, so a leak between procs is caught too), opt/fsc/xmmnosave = negative control. proc.fs: delaySleepHook closure global -> delaySleepCode raw PID-0 closure address via callClosure1 (M's per-proc-globals note). scripts/gen_r3_blobs.py generates the ring-3 test blobs (supersedes gen_xmm_test_elf.py). Resubmitted on bb5b678 with L's wave-7 usermode/proc.fs changes. REMOVES LX: test_os_xmm_preempt.sh knob lines (xmmtest=<n checkers>, XMM_NOSAVE negative control replace XMM_MODE=2; X match includes the seed digit). REMOVES L: delaySleepHook closure global in proc.fs, replaced by delaySleepCode (raw PID-0 closure address, M's per-proc-globals note).

## Claims (tests)

    bash scripts/test_os_r3_multi.sh
    SMP=4 bash scripts/test_os_r3_multi.sh
    bash scripts/test_os_xmm_preempt.sh
    SMP=4 bash scripts/test_os_xmm_preempt.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
