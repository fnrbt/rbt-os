# Wave set RB2/1216-105958-2912842

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:59:58
- base baseline: 2cf69a520737348e
- --after: RC.27 RB4.2
- files: 2 changed

## Description

RB2 (rbt bring-up, after RC.27 pin 4191659f and RB4.2 osimg): claim scripts/test_rbt_div_trap.sh. It shows that an uncaught F# exception in a native proc is a panic, never a silent value.
- TEMPORARY claim kernel scripts/rbt_div_trap.fs: when RB3's excStubsInstall/onCpuException (RB3.5) land, this claim runs the real OS path, and rbt_div_trap.fs goes.
- Build: the pinned rbtc --kernel compiles the self-contained kernel; tools/osimg links it; it boots on OVMF q35 TCG.
- Kernel: installs raw stubs for vectors 0..31. Each saves the faulting R14 and enters an F# handler on the kernel heap through closure_thunk_write/rt_closure_entry. The ctx/R14 offset lives only in heapBaseOfCtx, marked test-only.
- Procs: it spawns native procs on their own heaps (rt_heap_window_init, rt_copy_graph, process_switch). The control ctlproc divides 1000 / 1 and must return 1000 with no trap. divproc divides 1000 / 0, with both operands read from memory the kernel wrote.
- rbt #54: under the F# front end that throws DivideByZeroException; no catch frame, so the AOT throw path traps with ud2.
- COM1 must show "PANIC: #UD (vector 6) rip=... in proc divproc (pid 2) at ud2: uncaught exception" after the control's quotient.
- Fails if the division returned, if any panic precedes the control's quotient, if another vector fires, or if there is more than one panic.
- Isolated (ring-3) half: a declared SKIP naming the S4 pieces (usermode port, SYSCALL stub, TSS/IST, onCpuException kill path); RBT_S4=1 turns it on.

## Claims (tests)

    bash scripts/test_rbt_div_trap.sh

## Selftest of this exact set

PASS 2026-12-16 10:59:52 in selftest-RB2-1216-105934

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
