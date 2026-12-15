---
name: syscall-fsharp-dispatch
description: "How the isolated-proc SYSCALL stub calls into F# code — closure ABI, kernel stack, state save/restore, and codegen gotchas hit while building it"
metadata: 
  node_type: memory
  type: project
  originSessionId: fccd300b-b63d-4aa3-92de-e6ad6a3693bc
---

# SYSCALL stub → F# dispatcher

The SYSCALL stub in `os/usermode.fs:umBuildSyscallStub` is now a thin shim that hands off to an F# closure (`umDispatchClosure` / `umDispatch`). All new syscalls live in F#; the stub doesn't need to grow.

## Flow

On entry the CPU has RCX=user RIP, R11=user RFLAGS, RAX=syscall #, RDI=arg, RSP=user RSP, CPL=0, IF cleared by FMASK. The stub:

1. Loads R10 = `umCtrlPage` (so subsequent slot accesses are `mov [r10+disp32], reg`).
2. Saves user state to slots: SyscallSavedRsp, SavedUserRcx, R11, RSI, RDI, R8, R9, R14, R12. Stashes RAX→LastSyscall, RDI→LastArg.
3. Loads kernel R14, R12, RSP from slots.
4. Loads RDI = DispatchClosure (closure ptr), R11 = `[RDI+8]` (func ptr). Syncs alloc ptr: `mov [R14+0], R12`.
5. `call r11`. F# runs.
6. After return: reload R10 (caller-save), reload R12 from ctx (F# may have allocated), persist kernel R14/R12 back to slots, read RAX from SyscallReturn slot.
7. Restore user state from slots, SYSRETQ.

The closure body (`umDispatch`) reads its inputs from `umOff_LastSyscall` / `umOff_LastArg` and writes its return value to `umOff_SyscallReturn`.

## Slot layout (in `umCtrlPage`)

Existing: 272=SyscallSavedRsp, 280=KernelRsp, 312=LastSyscall=Arg0, 320=LastArg=Arg1, 328=KernelCr3, 336=DrainBase.
Added: 344=KernelR14, 352=KernelR12, 360=SyscallReturn, 368=DispatchClosure, 376–432=SavedUserRcx/R11/RSI/RDI/R8/R9/R14/R12.

## Gotchas hit while building this

**1. Capture kernel R12 (AllocPtr) AFTER `umInstallDispatch ()`, not before.**

`umInstallDispatch` allocates the closure object, which advances `ctx[AllocPtr]`. If you read the AllocPtr first, you store a stale value; the stub then puts R12 INTO the closure object. The next F# heap touch (inside the dispatcher) writes the new alloc back into ctx — which is fine — but the first GC scan walks objects starting at fromBase forward, and the closure overlap corrupts everything. Easy to mis-spot because the value "looks right" (it's a heap address).

**2. The SYSCALL path needs its own kernel stack.**

F# function prologues reserve >= 4096 bytes (`sub rsp, 0x1000` is the default frame). The user stack is one 4KB page, so calling F# while still on user RSP overflows the user stack page immediately → #PF (or triple-fault if #PF handler isn't fully wired). Allocate a dedicated kernel page (we reuse `umKernelStack`, already allocated for ring-3→ring-0 INT transitions) and set `umOff_KernelRsp = umKernelStack + 4096 - 16`. The stub switches to it via `mov rsp, [r10 + umOff_KernelRsp]` before the call.

**3. `while` loop inside an `if` branch hit a codegen issue.**

When `umDispatch` had:
```fsharp
if arg = 0xFF then
    let mutable p = ...
    while c <> 0 do ...
else
    portOut8 0x3F8 arg
```
…the else branch (taken for ordinary putc) silently produced no UART output. Extracting the drain loop into its own top-level function (`umDrainSharedRegion`) fixed it. Smells related to the genBranching state-reset issues we hit earlier — the in-branch `while` confuses state propagation across the join. Workaround: keep dispatcher branches small; put loop bodies in helpers.

## Constraints on the dispatcher

- **No nested allocations**: keep the dispatcher allocation-free. Heap touches force GC scanning and the call frame on the kernel stack isn't set up with proper stack maps. Use raw `ptrRead/ptrWrite`, intrinsics, and helper functions that don't alloc.
- **Args/return through slots**, not parameters. The stub passes only the closure ptr (RDI). Multiple inputs and outputs go through `umOff_LastSyscall`, `umOff_LastArg`, `umOff_SyscallReturn`.
- **Don't yield from here yet** — that needs additional plumbing (save full user state + scheduler integration); not yet built.

## Adding a new syscall

Edit `umDispatch` in `os/usermode.fs`. Read additional inputs from slots if needed. Write results to `umOff_SyscallReturn`. No assembly changes required.
