# x86 GC: feasibility (corrected after reading the actual collector)

An earlier version of this doc claimed an x86 GC port was a multi-day effort
"dominated by x86 stack-root scanning." **That was wrong** — written from
assumption, not from the code. After reading the collector, the truth is the
opposite: the GC is largely arch-neutral and already half-wired for x86. This
records what's actually there and what the (narrow) remaining work is.

## The collector is arch-neutral, and root-finding is already precise

The runtime GC (Main.fs `runtimeSource`) is a **Cheney copying collector**
written in the compiled F# subset:

- `gcCopyObject` / `gcScanObject` — copy + forward, driven by the per-type
  pointer bitmap in the type-descriptor table. Pure `ptrRead/ptrWrite` code.
- **Roots are found precisely, not conservatively.** Every function carries a
  GC stack map (`FuncGcInfo`: code offset/size + the RBP-relative offsets of
  the slots that hold pointers). The collector walks the call stack by return
  address (`gcFindFuncInfo`) and forwards exactly those slots
  (`gcForwardCallerSlots`). There is no "scan the whole stack and guess."

All of this is plain F# that compiles through the **same pipeline** for x86
as for x64. And critically: `Compiler.compileModule` already **computes the
GC tables (TypeDescs, StackMaps, FuncGcInfo) for the x86 build** — they're
arch-independent. The `--emit-win32` path simply discards them today.

## The "8-byte slot" decision removes the one real arch hazard

The collector reads 64-bit slots (`ptrRead64`, `si * 8`). The obvious worry
is that x86 pointers are 32 bits. But this codebase already keeps **8-byte
slots on x86** — both object fields *and* stack locals (`ctx.StackOffset <-
ctx.StackOffset - 8`, unconditional on arch). A 32-bit pointer lives in the
low dword with the high dword zeroed, so `ptrRead64` on a slot returns the
pointer unchanged. No slot-width rework is needed.

## What actually keeps x86 from having GC today

Four narrow, concrete things — none of them the collector or root scanning:

1. **`runtimeFuncs = []`** in `emitWin32` (Main.fs). The x64 paths pass
   `compileRuntime ...`, which compiles the collector. Flipping this compiles
   the same GC for x86.
2. **`call_closure0` hardcoded x64 registers** — it used `RDI` (which *is*
   the allocation pointer on x86) and `R11` (doesn't exist on x86), so it
   "would crash x86 codegen." `call_closure1` right beside it already had the
   `if arch.Is64 … else …` split. **Fixed in this commit** by giving
   `call_closure0` the same x86 cdecl branch. (Cleaner callbacks ride this.)
3. **The slow-path trampoline doesn't pass args on x86.** At the alloc
   safepoint the x64 path loads `RDI=safepointId, RSI=RBP` before
   `call [ctx+GcTrampoline]`; the x86 branch is `else SA.Nil` (passes
   nothing). It needs to push `safepointId` and `EBP` on the cdecl stack.
   ~3 instructions.
4. **The win32 image/context doesn't carry the GC tables.** `buildWin32PE`
   must emit the type-descriptor table, stack-map table, and func-GC-info
   array into the image and fill the context fields (`ctxTypeDescTable=80`,
   `ctxStackMapTable=96/104`, `ctxFuncGcInfoBase=176/184`,
   `ctxCodeBaseAddr=192`), and store the compiled `gc_collect` VA in the
   `GcTrampoline` slot instead of `rt_gc_abort`. This is the bulk of the work
   — the same table-emission the bare-metal path already does, mirrored into
   the single-section win32 layout.

## Honest scope

Items 1–3 are small (one is done here). Item 4 is real but bounded — emit
three tables and set five context fields, mirroring existing bare-metal code,
then debug one allocation-storm soak test that exceeds 4 MB and must collect
instead of aborting. That's on the order of a focused day, and the risky part
people usually fear (precise stack maps for a new arch) **does not exist
here** — the maps are arch-neutral and already generated. The heap watermark
(`heapUsed`/`heapPercent`) remains useful regardless, but it's a stopgap, not
a substitute, and the GC is far more portable than first claimed.
