---
name: preemptive-scheduler
description: "Hybrid scheduler design — native procs cooperative, isolated procs preemptible via LAPIC timer ISR with a CS check. Current state and remaining work."
metadata: 
  node_type: memory
  type: project
  originSessionId: fccd300b-b63d-4aa3-92de-e6ad6a3693bc
---

# Hybrid scheduler: cooperative native procs + preemptible isolated procs

## Rationale

Native procs are fsc-compiled with no `unsafe` — they're trusted to call `yield_`/`sync` voluntarily, so cooperative scheduling is fine and cheap. Isolated procs run arbitrary C/.NET — they can't be trusted to ever yield, so they need a timer to force a switch. The split is on the trust boundary, not on what the proc does.

## Mechanism: timer ISR with CS check

The LAPIC timer ISR (vector 48) inspects the CS pushed on the interrupt frame:
- **CS == 0x23 (user CS)** → it interrupted an isolated proc → preempt.
- **CS == 0x08 (kernel CS)** → it interrupted a native proc → just EOI + iretq, leave cooperative scheduling untouched.

So only untrusted procs pay interrupt + full-register-save cost; native-proc switches stay cooperative-cheap.

`os/usermode.fs:umBuildTimerStub` builds the ring-3-aware ISR. `usermodeRegisterFaultHandlers` installs it at vector 48 (overriding the basic EOI-only ISR from `idtInit`). The ISR re-arms the LAPIC one-shot (`lapicInitCount = umTimerQuantum`) each fire, so preemption is continuous. `usermodeJumpRing3` arms the timer once via `lapicOneShot umTimerQuantum` right before IRETQ.

Interrupt-frame layout the ISR relies on: hardware pushes RIP(+0), CS(+8), RFLAGS(+16), RSP(+24), SS(+32) relative to RSP at ISR entry. After the ISR's own `push rax; push rcx`, the saved CS is at `[rsp+24]`. TSS.RSP0 (set by `umBuildTss`) supplies the kernel stack for the ring3→ring0 transition — it's `umKernelStack + 4096 - 16`, the same page the SYSCALL handler uses (safe because SYSCALL clears IF via FMASK, so no timer nesting).

## Done — the scheduler restructure

The isolated proc is now a properly schedulable entity:

- **`Ring3State`** (168-byte region in `umCtrlPage`) holds the full register set: 16 GPRs + RIP/RFLAGS/CS/SS/CR3. Field offsets are the `r3*` constants.
- **Dispatch trampoline** (`umBuildTrampStub`, raw asm): `movabs rax, Ring3State; movabs rsp, scratch; mov cr3; push iretq frame (SS/RSP/RFLAGS/CS/RIP); restore all GPRs (RAX last); iretq`. It resets RSP to a fixed scratch spot in the tramp-stack page **before** pushing — otherwise the iretq-frame pushes clobber the `[trampTop]` slot that the *next* dispatch's processSwitch RETs through.
- **Dispatch loop** (`umMiniSched` → `umDispatchIsolatedProc`): `processSwitch DispatchSave Ring3ProcSave ctx`. `Ring3ProcSave` is constant — `[trampTop, 0, 0]` — so the processSwitch RET always lands on the trampoline, which re-reads the (mutable) `Ring3State`.
- **yield SYSCALL** (`umYield`): `umSaveYieldState` copies the SYSCALL-stub-saved register slots into `Ring3State`, then `cpuWriteCr3 kernel` + `processSwitch DummySave DispatchSave ctx` — one-way switch back to the dispatcher. Re-dispatch goes through the trampoline.
- The SYSCALL stub was extended to save **all** of RBX/RBP/R13/R15 too (callee-saved set) — the yield path needs the complete register state, can't rely on F# preserving them.

Verified end-to-end: 3 yield→scheduler→re-dispatch cycles (`hello.c` prints A/B/C between `[SCHED] isolated proc yielded` lines), then continuous timer preemption with ring 3's idle `.` interleaved.

`usermodeRunIsolated` replaces `usermodeJumpRing3`: sets up the proc + tramp stack, arms the timer, enters `umMiniSched`. Kernel main calls it instead.

## Remaining

- **#14 — Timer ISR through the save path. BLOCKED on fsc codegen.** Attempted: full-register-save raw-asm ISR → call `umTimerPreempt` closure → `processSwitch`. Two fsc codegen walls hit: (1) `umBuildTimerStub`'s long `ptrWrite8 (p+N) v` chains compile to a ~40KB stack frame → garbage ISR → triple fault; (2) even reverting the ISR, just having the extra emitter helpers + closure in `usermode.fs` made the binary grow ~400KB and introduced a crash after the first yield with no logic change. Reverted to known-good. Re-approach: emit the timer ISR from a **precomputed byte-array constant** (no long ptrWrite8 chain), or fix the fsc frame-bloat, or hand-assemble the ISR as a separate blob.
- **#15 — Native-proc interleaving.** `umMiniSched` only dispatches the isolated proc. Integrate with the real `schedulerLoop` so vfsProc etc. run between isolated-proc quanta. Gate for the FS round-trip.

Open issue: `umKernelStack` (TSS.RSP0 + SYSCALL stack) is shared across all syscalls/ISRs — fine for -smp 1, needs per-CPU/per-proc for SMP.

## umCtrlPage layout (re-packed)

Slots 0–471 (data + saved-user regs). SyscallStub 512 (~290B), ReloadStub 832, IretStub 896, PfStub 960, TimerStub 1024. Ring3State 1280, Ring3ProcSave 1448, DispatchSave 1472, DummySave 1496, TrampStub 1536. ReloadCl 2048, IretCl 2080.

## Tuning note

`umTimerQuantum = 100000000` LAPIC ticks (divide-by-1) — fires very frequently relative to ring-3 work. Fine for testing; wants TSC-calibrated tuning once it's doing real switches.

## User reaffirmed (2026-12-14)
User: "i think i wanted mixed cooperative and preemptive" — the hybrid (native cooperative, isolated preempted) stays the baseline. Full native preemption (track L's step 3) is only an experiment behind opt/fsc/preempt, default off, pending the user reading L's PREEMPT.md (scratchpad/trackL/). User recalls earlier "arming alarms" discussions (LAPIC one-shot deadlines/budgets) whose details were never written down; PREEMPT.md is meant to become that written record.
