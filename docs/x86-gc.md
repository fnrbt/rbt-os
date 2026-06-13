# x86 GC: DONE (commit 9f5750a)

**Status: the x86 Win32 target now garbage-collects.** What this doc scoped
as "feasible" is implemented and verified — a program that allocates 32 MB of
garbage against a 4 MB young space collects ~8 times and keeps its live roots
intact (`exp_gc.fs` prints `111 444` deterministically). The rest of this file
is the investigation that got there, kept for the record. The actual changes,
in order: 4-byte heap slots (`7db0e91`), `call_closure0` x86 (`bbd31f3`),
8-byte header writes (`57e6c25`), header-decode-by-address + `gc_slot_bytes`
(`f4942df`), and the image/trampoline wiring (`9f5750a`).

---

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

## Update: x86 heap slots are now 4 bytes (commit 7db0e91)

Heap objects no longer waste half their space on x86 — `arch.SlotBytes` is 4
on x86, 8 on x64, and record/closure/array/box layouts scale by it. The
header stays 8 bytes; strings keep their fixed layout. This is the "get rid
of 8-byte align" half, done and verified (demos pass, ~35% less heap/Node).

## The GC's real x86 blockers (deeper than first thought)

After actually trying it, the hard part is **not** the collector or root
maps — it's that x86 is a 32-bit-value machine and the header is 64-bit:

1. **`ptr_read64`/`ptr_write64` are 32-bit on x86.** `movRegMem`/`movMemReg`
   drop REX.W when `arch64=false`, so they move 4 bytes. The collector reads
   the header with `ptrRead64` and decodes `gcBits = h >>> 32` and
   `typeId = h >>> 40` — both in the **high dword**, which a 32-bit read
   never sees. Worse, an x86 F# *value* is 32 bits, so even a correct 8-byte
   read couldn't hold bit 40 in a register. The value-based header decode
   simply cannot work on x86.
   **Fix:** decode the header by **address**, not value — `hdrKind ptr =
   ptrRead8 ptr`, `hdrSlotCount ptr = ptrRead16 (ptr+2)`, `hdrGcBits ptr =
   ptrRead8 (ptr+4)`, `hdrTypeId ptr = ptrRead16 (ptr+5)`, set-forwarded =
   `ptrWrite8 (ptr+4) 1`. These use byte/word ops that work on both arches
   and sidestep 64-bit values entirely. The alloc-time header write is now
   done as two 32-bit halves on x86 (commit below) so all 8 bytes are laid
   down for these reads.

2. **Slot access must be pointer-width.** With 4-byte heap slots, the
   collector's `ptrRead64 slotAddr` / `si * 8` must become a pointer-width
   read and an `arch.SlotBytes` stride. Needs a `readSlot`/`writeSlot`
   intrinsic (4 bytes on x86, 8 on x64) and the `SLOT` constant in the
   runtime source.

3. **Stack roots.** Stack locals are still 8-byte slots, but pointers spill
   with a 32-bit `mov`, so the high dword is stack garbage. `readSlot`
   (reading the low 4 bytes) fixes this for stack roots too; alternatively
   zero the frame in the x86 prologue.

So the order is: address-based header reads → pointer-width slot access →
the table/trampoline image wiring (item 4 below) → soak test. Each is
mechanical, but it's a focused multi-hour effort with real silent-corruption
risk if an offset is wrong — properly its own task, not a tail-end add-on.
The earlier "feasible, mostly there" was right in spirit; the work is just
concentrated in the header/value-width mismatch, not where I first guessed.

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
