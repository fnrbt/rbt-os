# Past Bugs and Fixes

## Overflow args silently dropped (CodeGen.fs)
- **Symptom**: Functions with 7+ params crash or produce wrong results. Mutable variables modified inside called functions appear unchanged after return.
- **Root cause**: CodeGen.fs LetCall/LetClosureCall/LetBuiltin only passed first 6 args via registers (RDI-R9), dropped the rest with `SA.Nil`.
- **Fix**: Push overflow args to stack (reverse order) before call, clean up after. Callee reads overflow from [RBP+16+8*(i-6)].
- **Affected lines**: ~783 (caller LetCall), ~828 (LetClosureCall), ~862 (LetBuiltin), ~1524 (callee paramBinds)

## Lambda lifter addExtraArgs ordering (ClosureConvert.fs)
- **Symptom**: Functions inside closures (e.g., cleaner callbacks) that call lambda-lifted functions get wrong argument values.
- **Root cause**: addExtraArgs ran AFTER convertExpr, but by then lambda bodies were lifted to state.LiftedFuncs and unreachable.
- **Fix**: Run addExtraArgs BEFORE convertExpr so extra variable references appear as free vars and get naturally captured.

## UEFI heap initialization (BootImage.fs)
- **Symptom**: Kernel crashes with #UD on first heap allocation (e.g., array for puts).
- **Root cause**: UEFI stub zeroed context, so AllocPtr=0, AllocEnd=0. Any allocation writes to address 0.
- **Fix**: Added heap setup to generateUefiStub: fixed physical addresses 2MB-10MB for young generation.

## addExtraArgs doesn't handle LetType (ClosureConvert.fs)
- **Symptom**: Adding ANY DU type to the kernel causes it to crash on bare metal. Functions like uartInit(com1, ()) lose their captured variable args, becoming uartInit(()).
- **Root cause**: `addExtraArgs` (inner function in LetRec handler, line ~457) uses catch-all `| _ -> e` that returns LetType unchanged. When Flatten.fs wraps the DU continuation in LetType, all call sites inside that body never get their extra captured variable arguments rewritten.
- **Fix**: Added `| L.LetType(name, layout, b) -> L.LetType(name, layout, addExtraArgs b)` before the catch-all.

## Free variable reconciliation at MultiLabel join points (CodeGen.fs)
- **Symptom**: `if cond then side_effect()` inside while loops causes infinite loops or wrong behavior. Ring buffer reads return 0 instead of written values. Kernel crashes after `[fsc] Booting...`.
- **Root cause**: When two branches of a Case both Goto the same MultiLabel join point, free variables (not join parameters) may be in different locations (register vs stack). The then-branch's `spillCallerSaveRegs` (before a function call) moves a free variable from register to stack, but the else-branch keeps it in the register. The Goto handler only reconciled join PARAMETERS from LabelLocs, not free variables. The join block reads from the wrong location on one path.
- **Fix**: Extended Goto handler to add ALL live VRegs (remaining uses > 0) to LabelLocs, not just join parameters. Updated MultiLabel handler to reconcile all VRegs at join block entry from full LabelLocs.
- **Affected lines**: ~1376 (Goto handler), ~1428 (MultiLabel handler)

## Fixed frame size stack overflow (CodeGen.fs)
- **Symptom**: VReg values corrupted on bare metal (NOT_READY=-1 reads as 1 or other garbage). Code-layout-dependent: adding/removing code changes which values are corrupted. Works on Linux.
- **Root cause**: Frame size was hardcoded at `sub RSP, 4096`. Large functions (like the kernel's main) can allocate stack slots past -4096 via StackOffset. VRegs spilled below -4096 are below RSP, so any `push` instruction (GC slow path, builtin ptr_write, Goto reconciliation) clobbers those slots. The GC slow path specifically pushes 7 registers to [RBP-4112] through [RBP-4160], overlapping with VRegs in that zone.
- **Fix**: Made frame size dynamic — computed after body generation as `max(4096, -(StackOffset) + 256)` aligned to 16. Changed static `mainPrologue`/`internalPrologue` to `genMainPrologue frameSize`/`genInternalPrologue frameSize`. Used sentinel values for GC register push offsets during body gen, patched with actual offsets after frame size is known.
- **Affected lines**: regGcPushOffset (now takes frameSize), genBumpAlloc (sentinels for InReg), compileFunction/generateWithRuntime (post-gen frame size + stack map patching)

## GC heap / page allocator overlap (os/kernel.fsx)
- **Symptom**: Ring buffer data corrupted after DU allocations on bare metal.
- **Root cause**: GC heap uses 2MB-10MB, page allocator started at 2MB (page 512). DU heap allocations overwrote ring buffer data in overlapping address range.
- **Fix**: Changed page allocator startPage from 512 (2MB) to 2304 (10MB).

## `let rec` closures broken in spawned processes (fsc compiler bug)
- **Symptom**: `let rec loop () = ... loop ()` defined inside a spawned process never enters the loop body. Process immediately becomes PROC_DEAD after the `loop()` call. Debug prints before loop definition ('L') and before call ('E') fire, but nothing inside loop body fires.
- **Root cause**: Unknown compiler bug — likely related to closure capture or tail call in spawned process context.
- **Workaround**: Use `while` loops instead of `let rec` for spawned process main loops.

## Large function frames cause stack overflow in spawned processes
- **Symptom**: Spawned process with 50+ local variables dies silently (no output) even with 64KB stack. Adding inline code (e.g., ICMP builder) to an already-large function causes it to stop executing.
- **Root cause**: Each function frame is at least 4096 bytes. Very large functions with many locals exceed even generous stack allocations.
- **Workaround**: Extract large code blocks into separate functions to reduce per-function frame size.

## Name collision in preBoxMutables causes wrong boxing (ClosureConvert.fs)
- **Symptom**: `readClusters clus bytesLeft outOff` receives `clus=0` instead of `clus=3`. The function dereferences `clus` as a box pointer (`[3+8] = [11] = 0`).
- **Root cause**: `modifiedVars` collects ALL `L.Set(name, ...)` using plain string names with no scope tracking. When an outer function (`dirFold`) has `let mutable clus = ...` and an inner function (`readClusters`) has a parameter also named `clus`, the parameter gets incorrectly wrapped in `L.LoadBox`. `preBoxMutables` wraps every `L.Var("clus")` in `LoadBox` but never creates `AllocBox` for the parameter (since params aren't `L.Let` nodes). Result: integer 3 treated as box pointer → dereference reads garbage (0).
- **Fix**: Added name shadowing to `preBoxMutables` — exclude function params, lambda params, let bindings, catch vars, and override params from `toBox` set in their respective scopes. Five cases updated: `L.Let` (non-mutable), `L.Lambda`, `L.LetRec`, `L.Try`, `L.ObjectExpr`.
- **Affected lines**: ClosureConvert.fs `preBoxMutables` function (~line 161)

## Dispatch loop codegen requires function-call stabilizers
- **Symptom**: Large `while` loop with `if/else if` dispatch chain (reading ops from IPC messages, dispatching to handlers) silently produces wrong results when the code is too compact. Inline intrinsics like `ptrWrite32` do NOT fix it.
- **Root cause**: Unknown — suspected register allocation or jump offset bug in long if-else chains. Only actual function CALLs (not inlined intrinsics) fix the issue, because CALL forces register spill/reload via System V calling convention.
- **Workaround**: Add `putd op` (or any function call that uses the dispatch variable) before the if-else chain. Both VFS and JFS dispatch loops require this. The `msgAlloc` readback check in ipc.fs (`let verify = ptrRead32 result`) is also essential — it forces correct codegen for the refcount write.
- **Key finding**: `ptrWrite32` (inlined as single MOV instruction) does NOT work as a stabilizer. Only function calls that emit CALL instruction and trigger full register save/restore work.
- **Affected files**: os/vfs.fs (VFS dispatch), os/jfs.fs (JFS dispatch), os/ipc.fs (msgAlloc readback)

## Global mutable as direct intrinsic argument produces wrong values
- **Symptom**: `msgWriteI32 msg 0 vqLastUsedLen` stores garbage (e.g., 13017106 instead of 74). `ptrWrite32 addr vqLastUsedLen` similarly wrong.
- **Root cause**: Unknown — possibly compiler evaluates global mutable reference at wrong time or in wrong register.
- **Workaround**: Bind global mutable to intermediate `let` before passing to intrinsic: `let rxLen = vqLastUsedLen; ptrWrite32 (msg + 8) rxLen`.
