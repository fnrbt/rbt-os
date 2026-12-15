---
name: yield-syscall
description: "How the isolated-proc yield SYSCALL works (rax=0x60), what it currently does, and what's still missing for proper scheduler integration"
metadata: 
  node_type: memory
  type: project
  originSessionId: fccd300b-b63d-4aa3-92de-e6ad6a3693bc
---

# Yield SYSCALL (rax=0x60)

The first non-putc syscall for isolated procs. Verified end-to-end with a triple-yield test: ring 3 issues yield three times, each followed by a `syscall_putc`, and the kernel `[UM] yield` line interleaves correctly with the user-side `A`/`B`/`C` outputs.

## Flow

1. Ring 3: `syscall_yield()` → SYSCALL with RAX=0x60, RDI=0.
2. SYSCALL stub (`umBuildSyscallStub`): saves user state to ctrlPage slots, switches to kernel stack, calls dispatch closure.
3. `umDispatch` sees RAX=0x60 and dispatches to `umYield`.
4. `umYield`:
   - `cpuWriteCr3 (umOff_KernelCr3)` — switch to kernel half (lets kernel touch its data without restriction, and is the right state for real scheduler dispatch later).
   - Does kernel-side work (currently just `putS "[UM] yield\n"`; will become "processSwitch into scheduler" in the next iteration).
   - `cpuWriteCr3 umActiveUserCr3` — switch back to the isolated proc's user PML4 so SYSRETQ can resume the user code in its mapped half.
5. Stub epilogue restores user state and SYSRETQ.

## Why two F# functions

`umYieldKernelWork` does the actual work; `umYield` just calls it. Trying to inline everything into `umYield` triggered an fsc compiler stack overflow (recursion in `CpsEmit.emitExprBinding`). Multiple sequential statements with `let`/`putS`/`cpuWriteCr3`/`cpuReadCr3` exhausted the bind chain. Workaround: extract sub-helpers so each top-level F# function has fewer let-bindings in a row. Same shape as the `umDrainSharedRegion` extraction we needed earlier (extract loops out of branches).

## Slot setup at init

`usermodeJumpRing3` writes `umActiveUserCr3 <- umUserPml4` right before the IRETQ stub fires. yield reads it on return.

## Constraints on `umYield`

Same as `umDispatch`:
- **No heap allocations** in the body. The kernel stack frame isn't set up with the right stack maps for GC scanning.
- **Avoid nested branches / long bind chains**. Move complexity into helpers.

## What's still missing for full scheduler integration (task #13)

This works as a primitive but doesn't yet plug into the scheduler. Kernel-side work is a placeholder putS. To make native procs (vfsProc, echoProc, etc.) run while ring 3 is yielded, the architecture needs:

1. BSP main stops calling `usermodeJumpRing3` directly. Instead, spawn the isolated proc with a **ring-3 trampoline** (raw asm in its stack base) that does `mov cr3, <user_pml4>; iretq <user frame>`. Then BSP enters the scheduler loop normally.
2. Yield does `processSwitch (ring3_proc_save, scheduler_save, scheduler_ctx)` — saves current state on the syscall handler stack, switches to scheduler.
3. Scheduler's main loop picks ready procs as usual. When it picks the ring-3 proc, processSwitch to it; its trampoline resumes (first dispatch) or its yield return point resumes (subsequent).
4. Stub epilogue then sees yield-return state and SYSRETQs to ring 3.

The kernel SYSCALL stack (`umKernelStack`) is shared across syscalls — for SMP > 1 this needs to be per-CPU or per-proc. Defer until -smp > 1.

## What it unlocks

- Cooperative running of isolated procs alongside native procs.
- Ring-IPC roundtrips: ring 3 enqueues a request, yields; vfsProc consumes, processes, enqueues response; ring 3 wakes (via yield-until-ring-ready, future syscall arg).
- That's the gate to the FS round-trip demo (task #11) and ultimately .NET on top.
