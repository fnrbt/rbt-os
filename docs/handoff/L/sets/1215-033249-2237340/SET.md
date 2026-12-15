# Wave set L/1215-033249-2237340

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:32:49
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 12 changed

## Description

L (rebased on f1eceae, keeps M's AP yield_ fix; sync->syncBlock split kept): kernel heap freeze + scheduler/idle/ring-3 latency + ISR wake helper + KVM ring-3 #GP fix. (0) KVM/AMD #GP(0x18) at the ring-3 trampoline iretq: STAR[63:48]=0x13 (was 0x10). AMD SYSRET doesn't force SS.RPL=3, so ring 3 ran with SS=0x18; a timer preempt saved it and the next dispatch iretq faulted (diagnosed by H). GDT access bytes preset the accessed bit. (1) kernelHeapFreeze () at end of init + AP-loop entry: later PID-0/AP-idle allocation traps at once. (2) Idle HLT with LAPIC one-shot to the next deadline; wake IPI 0xF0; delayUs sleeps. (3) Ring-3 #UD at 0xE0000 fix: cli before the switch into the trampoline + RET-slot check (irqstorm repro 1/2.8k -> 0/20k). (4) Ring-3 quantum 2 ms (500 us when natives READY), capped at next deadline; wakes preempt ring 3 at once. Isolated-proc sleep SYSCALL 0x61. [LAT] boot line is report-only (PASS/WARN); bound asserted only in test_os_ring3_latency.sh (median<1ms, p90<5ms). (5) Shared ISR wake path isrWakeAddr/isrEmitWakeStub (net RX, xhci 52). (6) Console spawnWith + mprocHook + heap + brightness. run script: SMP=, QEMU_EXTRA= knobs. Wave-7 fixes: (a) Timer heap: one entry per pid. A timed sync woken early by its event left its old entry behind; enough of those filled the 64-entry heap and timerInsert silently dropped new deadlines, so a sleeper (the ring-3 host's sleep) was never woken and all CPUs idled forever (smp4 soak stall; QEMU monitor: all 4 CPUs in the idle HLT, IF=1). Now a newer deadline replaces the pid's old entry (bounded by maxProcs = 64). (b) The BSP idle path no longer runs checkTimers () after releasing schedLock (unlocked heap pop/sift racing the AP schedulers). (c) A due deadline skips the ring-3 dispatch for at most 2 turns in a row, then ring 3 runs the minimum quantum. (d) The host's [SCHED] report stays quiet while ring 3 is mid-line, so it no longer splits 'Hello from C in ring 3!' (os-kvm hello match; the STAR fix itself works under KVM, no #GP). Rebased on bb5b678.

## Claims (tests)

    bash scripts/test_os_sleep.sh
    bash scripts/test_os_ring3_latency.sh
    bash scripts/test_os_irqstorm.sh
    bash scripts/test_os_smp4_soak.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
