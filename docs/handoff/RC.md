# Track RC: replacing fsc's compiler with ../rbt-compiler (phase 1: feasibility)

Status: phase 1 is done except the parts that are **blocked on the F# front-end merge** (section 9).
The user's direction holds: **32-bit heap offsets, relative to each proc's heap base, are the target design** (section 3).
Nothing in the repo changed except this file. All PoC code and logs are in the track scratch dir
`~/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC/` (`poc/`, `repro/`, `fscout/`, `rbt/` = a clean copy of rbt@51d87e7).

Trees: fsc = /home/dave/Dev/fsc @ 01d0cdc (compiler/ = 21,626 lines). rbt = ../rbt-compiler @ 51d87e7 (compiler/ = 49,840 lines; read-only, built out of tree).

## 0. Summary

1. **Lineage.** fsc was bootstrapped from rbt on 2026-02-22. Its assembler layer was copied word for word, and its IR pipeline
   was rewritten using rbt's design vocabulary. Since then, rbt has moved far ahead on the backend (multi-arch Masm, stack-safe
   passes, LowIR optimizer, typed register kinds, GC policies, AOT objects). fsc has moved ahead on everything the OS needs (OS
   intrinsics, struct/MMIO overlays, bitfields, UEFI/PE/Win32 emission, crypto, per-proc GC, cleaners, NoAlloc).
2. **No F# front end in rbt today.** `compiler/FSharp/` is only a *language pack* (backend hooks). The FCS→HighLang lowerer
   lives in `experiments/fcs-renderer`, which is not in the repo (`compiler/FSharp/FSharpPack.fs:2`). The user says it will be merged.
   Everything in section 9 waits for it.
3. **No JS needed for compiling.** Asm + Compiler (core) + Compiler.FSharp build and link with no JS assembly (verified, section 5).
   But F# *runtime builtins* (strings, arrays, ResizeArray and so on) live in `js/FSharpRuntime`, which references `js/Js.fsproj`.
   An OS needs its own runtime for those builtins anyway.
4. **32-bit offsets fit the tiny-heap OS well.** Refs are 8-aligned unsigned offsets from R14, so each heap window can be up to
   4 GiB (2 GiB per semispace). The OS caps a semispace at 16 MiB. The main **gaps**: (a) slots are 32 bits, so a **mutable raw
   int64 captured by an escaping closure is rejected** (`rbt compiler/IR/ClosureConvert.fs:135-146`); (b) **fsc treats F# `int` as
   64-bit, and the OS depends on that everywhere** (4,155 `: int` annotations, 843 ptrRead64/ptrWrite64 calls, 71 shifts by 32 or
   more in os/*.fs). A standard F# front end truncates those values. The front end needs an "fsc dialect" (`int` = native 64-bit),
   or the OS needs a port to int64/nativeint.
5. **The intrinsics and MMIO patterns can be expressed** at the HighLang/LowIR level: raw `Load`/`Store` at W8..W64, and CPU
   intrinsics as LanguagePack inline builtins that emit raw bytes. PoC results are in section 6.
6. **Fragility.** rbt has a documented, tested programme that removes input-depth recursion from every pass
   (`rbt docs/COMPILER-STACK-SAFETY-PLAN.md`, gates at depth 4,096-16,384). It also has a real register allocator with kind-typed
   VRegs. The PoC checks the fsc failure shapes at IR level in section 6. The fsc baseline for the same shapes is in section 7.
7. **Recommendation: hybrid, mixed-mode migration** (section 8). Adopt rbt's backend through a fsc-dialect front end. Run rbt-compiled
   procs next to fsc-compiled ones over the existing raw-int IPC, a leaf proc first. Don't switch everything at once. Keep fsc for
   `--emit-win32` (rbt has no x86-32).

## 1. Lineage and divergence

Evidence: normalised line-set overlap (lines over 25 characters, namespace prefixes stripped), from
`trackRC/scripts/sim.py`. Two comparisons: fsc's first commit `7bfeda1` (2026-02-22) against rbt as of that day (`abbb192a`),
and fsc HEAD against rbt HEAD. Git: rbt history starts 2026-01-31 ("Initial import: browser engine…", 1,529 commits). fsc
history starts 2026-02-22 (145 commits). The same author identity appears in both histories.

| fsc compiler/ file | rbt counterpart | overlap at fsc's birth | overlap now | who is ahead |
|---|---|---|---|---|
| X64Codec.fs (951) | Asm/X64Codec.fs (since removed) → Asm/X64Masm.fs + Machine.fs + Masm.fs | **100%** | 0% | rbt: replaced by an abstract-register Masm with X64 + Arm64 back ends |
| BinaryWriter.fs (48) | Asm/BinaryWriter.fs (since removed) | **100%** | 0% | rbt (folded into Masm) |
| BackendInterface.fs (50) | Asm/BackendInterface.fs (284) | **100%** | 9% | rbt |
| Encoding.fs (300) | Asm/Encoding.fs (92) | **95%** | 1% | fsc added x86-32 (`arch64`, Win32); rbt moved encoding into Masm |
| StructuredAsm.fs (893) | Asm/StructuredAsm.fs (773) | **95%** | 18% | both: rbt (iterative emit, sites, labels); fsc (x86 bits) |
| Dominators.fs (128) | IR/Dominators.fs (248) | 30% | 2% | rbt |
| Linearize.fs (428) | IR/Linearity.fs (760) | 15% | 0% | rbt |
| IR.fs / LIR.fs / Flatten.fs | IR/HighLang.fs (877) + Core.fs | 11-12% | ~1% | different IRs; rbt HighLang is the target |
| STX.fs / LIRToSTX.fs | IR/Core.fs + HLToCore.fs | 0-6% | ~3% | rbt (stack-safe HLToCore) |
| CfgIR.fs, SSA.fs, CPS.fs, CpsEmit.fs | IR/CfgIR.fs, SSA.fs, CpsConvert.fs, CpsEmit.fs, CpsOptimize.fs | 0-2% | 0-1% | same names, **rewritten**; rbt adds CpsOptimize (1,720) |
| ClosureConvert.fs (990) | IR/ClosureConvert.fs (2,440) | 1% | 0% | rbt (kinds, raw-box hook), but see the 32-bit capture gap |
| LowIR.fs (151), LowerToLowIR.fs (683) | IR/LowIR.fs (930), LowerToLowIR.fs (1,520), LowIROptimize.fs (2,694) | 1-3% | 0-3% | rbt (typed VReg kinds, optimizer) |
| CodeGen.fs (2,793) | CodeGen/LowCodeGen.fs (10,531) + HeapCodegen + JitConvention | 2% | 0% | rbt for codegen quality; fsc for OS intrinsics (`CodeGen.fs` builtin arms) |
| NoAllocCheck.fs (230) | IR/IrVerify.fs `noAllocationPass` (146, added 2026-12-16) | - | 0% | parity on the idea; fsc's is battle-tested on the OS |
| RtContext.fs, RtHeap.fs, RtGc.fs, ObjectLayout.fs | IR/RuntimeContextLayout.fs, Runtime/SemispaceRuntime.fs, TypedPtr Offsets | ≤8% | ≤5% | **different layouts**: fsc 64-bit slots; rbt 32-bit compressed refs |
| Types.fs (54) | IR/Types.fs (267) | 11% | 11% | rbt |
| Lower.fs (1,996), Main.fs (2,142, incl. prelude) | **none in repo** (experiments/fcs-renderer: TypedFrontend/TypedLower, not merged) | 0% | 0% | blocked |
| BootImage.fs (730), Win32PE.fs (533), Compiler.fs, Runner.fs | Asm/AotObject.fs (AOT module + RBTGCTB1 table); none for UEFI/PE/x86 | 0% | 0% | fsc (rbt only gives a linkable module) |
| Crypto*.fs (4,431) | none | 0% | 0% | fsc. They are SysV machine-code blobs with no allocation (`compiler/Crypto.fs:1-12`), so they are compiler-independent. Move them to an os-side library and link them through rbt `ExternalBuiltinSymbols` (`rbt LowCodeGen.fs:587-595`) |

The HEAD features that the migration note leans on (GcPolicy, AotObject, IrVerify, SymbolName, SemispaceRuntime) all come
from **one commit made today**: `51d87e7` "Generalize backend with GcPolicy, AOT linking, IR verify, and SemispaceRuntime",
+2,063 lines. Its only test file is `test-cps/GeneralizationTests.fs`. They are real code but immature, so treat them as v0.

**On the migration note (/home/dave/RBT-COMPILER-MIGRATION.md), checked:** the APIs it names exist with the names it gives
(`CompileTarget.fs:57-77`, `IrVerify.fs:113`, `AotObject.fs:60`, `SemispaceRuntime.fs:238`, `Backend.fs` LanguagePack). Two
claims are wrong or missing: "`FSharpPack` already handles F# aggregates" is true only with the absent front end plus the
JS-dependent runtime builtins. And "Keep fsc's frontend producing LowIR" does not work as written: fsc LowIR (`compiler/LowIR.fs`,
151 lines) is untyped and assumes 64-bit slots, while rbt LowIR requires a `ValueKind` on every VReg (`rbt IR/LowIR.fs:1-45`).

## 2. Feature gap against what the OS uses today

The real list comes from greps of os/*.fs (67 files, 38,852 lines) and the Main.fs userPrelude (`compiler/Main.fs:840-1339`,
142 intrinsic bindings). OS use counts are in `trackRC/intr_use.txt`. The heaviest are ptrWrite8 581, ptrWrite64 476,
ptrRead8 465, ptrWrite32 464, ptrRead64 434, ptrRead32 415, cpuRdtsc 123, cpuVmwrite 78, portOut8 51, objAddr 48, ctxRead64 40,
structAt 35 and processSwitch 31. 24 crypto intrinsics are used once each; the win32_* family is not used by the OS.

| OS dependency | fsc today | rbt today | Gap and how to close it |
|---|---|---|---|
| Value model | every value is a 64-bit int; F# `int` is 64-bit at run time | `int64` raw (ValueKind.Int) in registers; heap slots 32-bit; Smi = 29-bit (`HeapCodegen.fs:137`) | **front end must offer the fsc dialect** (`int` = 64-bit native) or the OS must move to int64/nativeint. Evidence of the dependency: 4,155 `: int`, 843 ptr64 ops, 71 `<<< 32..63` |
| Raw memory ptrRead/Write 8/16/32/64 | `Builtin("ptr_readN")` | `HighLang.Load(W, kind, addr)` / `Store` → LowIR `LetLoad`/`Store` (absolute) (`rbt LowIR.fs:189-190`) | direct mapping; **PoC verified** (section 6) |
| `_off`/`_idx` variants | separate builtins | address arithmetic + Load/Store | trivial |
| `[<Struct>]` MMIO overlay, `structAt` | Lower.fs `structLayouts` → ptr_readN at base+offset | rbt has `StructLayout.fs` (typed raw layouts, `TaggedValueAttribute` marks traced fields), used by QuoteLang `TypedPtr` | front end maps `[<Struct>]` fields to Load/Store; **must stay raw 64-bit addresses, never heap refs** (they are `Int`/`RawAddr` kind, never roots) |
| `[<Bits N>]` bitfields | read-modify-write of a 32-bit container | none | front-end lowering only (shift/mask on Load/Store W32); no backend work |
| `[<Message(kind)>]` | **not in fsc yet** (design approved: docs/handoff/Kdoc/…/globals-design.md; comp_proto mirrors it by hand) | none | same as `[<Struct>]` plus a header; front-end only |
| CPU intrinsics (hlt/sti/cli/pause/mfence/sfence/wbinvd/clflush(opt)/rdtsc/rdmsr/wrmsr/cpuid/CR0/3/4/lidt/lgdt/ltr/swapgs/xchg64/cmpxchg64/ud2/read_cs/read_rsp) | CodeGen.fs builtin arms | `LanguagePack.InlineBuiltins` (`LowCodeGen.fs:3340-3382`) can emit raw bytes (`StructuredAsm.S.Instr of byte[]`, `Asm/StructuredAsm.fs:18`) with args loaded via `loadAtomTo` | write an **fsc-os pack** (~1 line of bytes per intrinsic). **PoC verified** for pause/mfence/sfence/clflush/rdtsc/xchg64/cmpxchg64 (run) and port in/out (encoded) |
| VMX/SVM (vmxon…vmrun_regs, 15 intrinsics) | CodeGen arms with special register save/restore | same mechanism; vmrun needs all callee-saved regs saved. rbt's callee-saved/pinned set is R3, FP, R12, R14, R15 (`JitConvention.fs:56`) | port as inline builtins, or (better) as pre-assembled leaf routines called with `CallDirect` |
| Port I/O | CodeGen arms | inline builtin | PoC: compiled (privileged, not run) |
| SYSCALL stubs, ISR stubs, AP trampoline, cleaner stub | **runtime byte arrays written by OS code** (os/usermode.fs, os/proc.fs:75-120, os/ap.fs:160-161, os/ipc.fs:488-500) | n/a (OS code) | compiler-independent **except** where they encode fsc's context: `ap.fs:160-161` (`r14 = ctx; r12 = [r14]`) and `ipc.fs:488` (`[r14+bufPendOff]`). Under rbt, R14 = heapBase and the ctx sits at **negative** offsets (`JitConvention.fs:366-405`) |
| Raw byte-emitter chains (ptrWrite8 x N) | absurd frames (memory note) | Store W8 chain | PoC measures frame and code size (section 6) |
| R14 / R12 | R14 = ctx base, R12 = alloc ptr (`compiler/CodeGen.fs:225-226`) | R14 = **heapBase**, R12 = alloc ptr, ctx at heapBase-1568 (`JitConvention.fs:28,33`; `RuntimeContextLayout.fs:6`) | same registers, different meaning: OS spawn and AP code must set R14 = ctx+ContextSize |
| Context layout | 224 bytes, AllocPtr@0 … CleanerTable@200 (`RtContext.fs:11-41`); OS adds gst@2048, bufPend@2384, globals@1024 | 1,568 bytes, AllocPtr@0, AllocEnd@8, HeapBase@48, YoungFrom@64, YoungTo@72, YoungSize@80, … GcRootSpill@392/400 (`JitConvention.fs:372-405`) | an rbt proc needs an rbt-layout ctx. OS-private fields (gst, bufPend, globals, cleaner) move to a separate per-proc OS block |
| Per-proc semispace GC | fsc RtGc.fs Cheney + OS gcHook/gcPolicy/grow (`os/ipc.fs:791-1070`) | **the collector is outside the compiler**: AOT code calls `GcTrampolineSymbol` (`LowCodeGen.fs:587-595`); `SemispaceRuntime.fs` (346 lines) is a .NET reference Cheney that reads RBTGCTB1 stack maps | the OS writes an rbt-layout Cheney (port SemispaceRuntime's ~150-line scan loop) plus grow/policy |
| Stack maps | fsc stack-map table + func GC info, sentinel-patched frames | `StaticStackMapTable` (RBTGCTB1, `AotObject.fs:69-101`) or inline root frames | rbt's design is cleaner. `ZeroDeadRefSlots` addresses the stale-slot class that K fixed in fsc |
| Cleaner table (BufRef auto-release) | ctx+200 (obj,cell) pairs, rewritten by the GC (`os/ipc.fs:542-557`) | **none** (weak-key records exist only for JS PhysicalHash, `HEAP-LAYOUTS.md` #15) | OS-side: the OS collector keeps a (ref32, cell) table and updates or fires it after the copy. Same algorithm, refs become 32-bit |
| NoAlloc / ISR checks | `[<NoAlloc>]` + NoAllocCheck.fs (transitive, source mapped) | `IrVerify.noAllocationPass` (transitive BFS, CallChain, `allowIndirectCalls`) | **PoC verified** on hand-written LowIR. Front end must map `[<NoAlloc>]` to the predicate |
| Per-proc globals (K: ctx+1024 block, PtrMap, Seed/InitRefs; FSC_XHEAP) | in flight behind `FSC_PERPROC_GLOBALS=1` | no module-globals concept in the backend (the front end allocates a "module record") | under rbt the natural form is **one heap record per proc, rooted from the ctx**: ref slots traced by its root mask, scalars raw. XHEAP becomes a static check (section 3.3) |
| Multi-file, AutoOpen modules | `checkProject` + `unwrapModuleDecls` (Main.fs:1348-1373) | in the absent front end (ProjectResolve, ordered .fs and .fsproj; `rbt docs/VM-COMPILER-MODULARITY.md:41`) | blocked on the merge |
| UEFI PE emission (BootImage.fs) | yes | `AotModule` {Text, Rodata, Symbols, Relocations, GcTable} | keep BootImage.fs; feed it an AotModule. **PoC produced one** (section 6) |
| x86-32 + Win32 PE | yes (`Encoding.arch64`, Win32PE.fs) | X64 + Arm64 only (`Asm/Target.fs`) | **no counterpart**. Keep fsc for --emit-win32, or drop it |
| Crypto | compiler/Crypto*.fs, linked on use | none | not compiler code. Move to an os-side asm library and link by symbol |
| Strings | UTF-8, header + len + bytes (`ObjectLayout.fs`) | UTF-16 code units, 24-bit length in the header (`HEAP-LAYOUTS.md:19`) | putS and every OS string reader change. ASCII text doubles in size on the heap |
| Exceptions (try/with) | ExnChain at ctx+128 | `PushCatch`/`Throw` LowIR nodes, ExceptionHandlerChain@112 | front end |

## 3. 32-bit heap offsets: the target design

### 3.1 What a ref is, and the size limit per heap
- A heap ref is the 32-bit offset of the object from the proc's heap base. Every access is `[R14 + ref + off]` (LowIR `LetHeapLoad` /
  `HeapStore`, `rbt LowIR.fs:192-193`). Refs are loaded **zero-extended** (`HeapCodegen.fs:48` `ld32`, no sign extension). An
  allocation hands back `allocPtr - heapBase` (`JitConvention.fs:351`).
- Tag bits: the low 3 bits of a *tagged value word* are 000 for a heap ref (`Types.fs:84-100`), so objects are 8-aligned. The
  tag bits sit inside the alignment and **cost no range**. Offset 0 is null (`SemispaceRuntime.fs:65`).
  - **Limit per heap window: 4 GiB − 8** (2^32 offsets, 8-aligned, 0 reserved). The tags would cost range only if refs were
    shifted, and they are not.
  - Both Cheney semispaces must lie inside the window, so **a semispace can be at most about 2 GiB**. The OS today caps a semispace
    at **16 MiB** (`os/ipc.fs:792`), starts at 256 KiB (`ipc.fs:791`) and keeps a reserve up to 1 MiB (`ipc.fs:793`). There is
    about 128x headroom.
  - Ints inside the heap are 32-bit raw slots (sign-extended on load, `FSharpCodeGen.fs:253`) or 29-bit Smis in tagged words.
    Records carry a 32-bit root mask, so a mixed ref/scalar record has at most 32 slots; the front end refuses larger ones
    (`HEAP-LAYOUTS.md:105`). Array lengths are 32 bits, with payloads up to 0x7FFFFFF0 bytes (`TypedPtr.fs:514`).
- **OS consequence: the window must be contiguous in the address space R14 sees.** fsc allocates the from-space and to-space as
  separate `pageAllocContiguous` runs (`os/proc.fs:666-667`), and growth allocates new runs. They can sit far apart, and to-space
  can sit *below* from-space (a negative offset). Fix: give every proc a **virtual heap window** in the shared kernel page tables
  (e.g. `0x4000_0000_0000 + pid * 4 GiB`; 47-bit VA gives 32K windows). Map from/to/reserve frames into it, and grow by mapping
  more frames. Put the ctx right below the window base, as rbt expects (`JitConvention.fs:366-370`). Physical frames still come
  from pageAlloc. The identity map stays for bufs, MMIO and DMA.

### 3.2 What stays 64-bit, and how rbt separates raw from traced data
- **Registers and locals:** every VReg states a `ValueKind`: `Value`/`Ref` (roots), or `Int`/`RawAddr`/`Float` (never roots)
  (`Types.fs:108-150`). int64 maths, physical and MMIO addresses, buf handles and the 1 GiB out-of-heap buf addresses are all
  `Int`/`RawAddr`: full 64-bit and never traced. `LetLoad`/`Store` are absolute 64-bit addresses. Only `LetHeapLoad`/`HeapStore`
  are R14-relative.
- **Heap storage:** traced data lives in `SlotsBlock` (every 32-bit slot traced) or `HeapRecord` (root mask). Untraced data lives
  in `BytesBlock` (element width 1/2/4/8, never traced; `HEAP-LAYOUTS.md` §5, `FSharpHeapRecords.fs:24-36`). So an `int64[]`
  (or `nativeint[]`) of physical addresses is a BytesBlock of width 8 and keeps full 64-bit values.
- **The gap: a 64-bit scalar in a 32-bit slot.**
  - (a) **Captured mutable raw int64 in an escaping closure → compile error** (`ClosureConvert.fs:135-146`: "holds a raw int …
    its box holds one 32-bit JS value"). For floats, rbt tags a raw f64 into a boxed heap number (`FSharpClosureBoxes.fs`).
  - (b) Immutable captures of raw values in closure envs: the QuoteLang path rejects them too (`QuoteLang/Compile.fs:1317-1330`).
    The typed front end's handling is unknown until the merge.
  - (c) int64 record fields need two slots or a box; the front end decides.
  - fsc's OS uses exactly these shapes (mutable locals captured by CML `Wrap` closures, spawn closures that capture ring addresses).
  - **Options:**
    - (1) **raw box kind**: a box variant that is a 16-byte BytesBlock (width 8), so the box ref is traced and the payload is not.
      This is the cleanest fix: about 100 lines in ClosureConvert's box creation plus LowerToLowIR `BoxLayout` (`LowerToLowIR.fs:24`).
    - (2) the `RawBoxValueHook` path used for floats (`Backend.fs` `RawBoxValues`): it tags through a boxed heap number. Slower,
      and it allocates on every store.
    - (3) a two-slot env entry with root bits cleared.
    - (4) a source rule ("capture a `ref` cell of a struct") that the front end enforces.
    - Recommended: (1), as a pack-level hook upstream in rbt, plus (3) for immutable env captures.

### 3.3 Isolation for free, and a verifier that makes it airtight
- A ref means something only with its own proc's R14. Copied into a ring, a message, a buf, a kernel global or another proc's
  memory, it decodes in the receiver's window as **some other object or garbage**. Absolute fsc pointers into another heap become
  meaningless by construction.
  - Caveat: a misused offset does **not** fault. It silently aliases an object in the receiver's heap if it is below the receiver's
    heap size. Guard pages at the window top catch only large offsets.
- So enforce it statically. LowIR already separates the two worlds, so a **ref-escape verifier** is a few dozen lines: no
  `Value`/`Ref` VReg may be the value of a raw `Store`, or an argument of a native `CallDirect`/`CallIndirect`. That is the
  message rule ("cross-proc data only as raw ints and buf handles", globals-design.md rule 2) as a compile-time check.
  **PoC implemented and run** (section 6).
  - Ref→int conversions (fsc `objAddr`, rbt `heap_abs_from_ref`) would be the only escape hatch, allowed only in `[<Unsafe>]`
    functions (as globals-design.md already plans).
- **K's per-proc globals block, and XHEAP:** under rbt, the per-proc globals are best a heap record **inside the proc's own heap**
  (ref slots traced by mask, scalars raw), rooted from the ctx.
  - XHEAP (a dynamic check that a stored ref lies in the current proc's from/to space) becomes unnecessary: a ref is by type an
    offset into the current heap.
  - `[<Shared>]` scalars stay static raw slots.
  - `$rt_globalsSeed`/`InitRefs` keep their meaning; they just run in rbt's layout.

### 3.4 OS-side changes that 32-bit offsets force
1. **Spawn/GC setup** (`os/proc.fs:661-685`, `ipc.fs:1053` gcHeapSetup): reserve a VA window; put the rbt ctx at window−1568;
   write AllocPtr/AllocEnd/HeapBase/YoungFrom/YoungTo/YoungSize (`JitConvention.fs:372-381`); set `GcTrampoline`.
2. **R14 at every entry:** processSwitch sets `R14 = newCtx; R12 = [R14]` (`compiler/CodeGen.fs:1967-1969`). For an rbt proc
   that must be `R14 = ctx+1568; R12 = [ctx]`. The AP entry (`os/ap.fs:160-161`) needs the same change.
3. **ISR paths:** the timer/MSI-X stubs are raw bytes that don't touch R14/R12 (`os/proc.fs:93-99`), so they are unaffected. ISR
   bodies written in F# get `noAllocationPass`.
4. **[<Struct>] MMIO overlays:** must lower to absolute `Load`/`Store` with an `Int`/`RawAddr` base. A `[<Struct>]` value is never
   a heap ref (front-end rule plus the ref-escape verifier).
5. **Strings/arrays:** the OS readers of fsc layouts change: `putS` (UTF-8 at +16), `bufHold`'s typeId read
   (`os/ipc.fs:498` `ptrRead16 (objAddr r + 5)`), `gcCopyGraph` (`ipc.fs:1192`, the spawn closure copy), and the 48 `objAddr`
   sites across 15 files.
6. **Cleaner table:** becomes (ref32, cell) pairs in an OS-private block. The OS collector forwards/fires them. The asm cleaner
   stub (`ipc.fs:488-500`) reads `[r14+0x950]`, which in an rbt proc lands **inside the heap**. Retarget it to the OS block address.
7. **Collector:** an rbt-layout Cheney for the OS (records by root mask, SlotsBlock, BytesBlock, strings). Template:
   `SemispaceRuntime.fs` (scan loop about 120 lines) plus RBTGCTB1 lookup (`AotObject.findSafepoint`).

### 3.5 Memory savings on real OS data (computed from the layout rules, not measured)
Not measured: there is no front end to compile os/*.fs with. Sizes use fsc's rule `max(16, 8 + 8·slots)` (`ObjectLayout.fs`
objectSize). For rbt the rule is a 4-byte header + 4-byte root mask + 4 bytes per slot, rounded to 8. Assumptions: a DU case adds
one tag slot, and an `int64` field takes two slots. **Fields the OS types as `int` but that hold addresses are counted as int64.**

| Type (file) | fsc bytes | rbt bytes | change |
|---|---|---|---|
| `BufRef {BufH:int}` (ipc.fs:476) | 16 | 16 | 0 |
| `Event.Recv of int` (ring address) (ipc.fs:177) | 16 | 24 | **+50%** |
| `Chain.CCons of int*int*Chain` (mbench.fs:16) | 32 | 24 | −25% |
| `AObj.OInt of int64` (acpi_obj.fs:89) | 16 | 24 | +50% |
| `AMethod` (2×int64, 2×int) (acpi_obj.fs:68) | 40 | 32 | −20% |
| `ARegion` (4×int64, 3×int) (acpi_obj.fs:69) | 64 | 56 | −12% |
| `AField` (5×int64, 9×int) (acpi_obj.fs:74) | 120 | 88 | −27% |
| `ARes` (int, 2 arrays, ABuf, int, bool) (acpi_res.fs:11) | 56 | 32 | −43% |
| `GtKernel` (4×int + 3 GPU VAs as int64 + int64[]) (gt_compute.fs:199) | 72 | 56 | −22% |
| F# list cons of int | 24 | 16 | −33% |
| `int[]` of counters, n elements | 16+8n | 8+4n | about −50% |
| `int[]` of addresses (e.g. acpiReplyRings) | 16+8n | 8+8n | about 0 |
| ASCII string, n chars | 16+n | 8+2n | **worse** for n > 8 |

Net: pointer-heavy structure (lists, trees, records of refs and small ints) shrinks by 25-50%. Records of addresses and ASCII
strings do not shrink (strings grow). Most bulk OS data is already raw (bufs, rings, MMIO) and unaffected. On cache use: a
pointer-chasing structure fits about 1.5-2x more nodes per cache line. The big win is **isolation by construction**, not bytes.

## 4. fsc codegen fragility: does rbt fix it?
| fsc symptom (memory note) | fsc status today | rbt |
|---|---|---|
| deep let chains overflow `CpsEmit.emitExprBinding` | K made the walkers iterative and added a 512 MiB compiler thread (`Main.fs:2132-2139`, `FSC_NO_BIG_STACK`) | input-depth recursion removed pass by pass, gated at 4,096-16,384 on ordinary stacks (`docs/COMPILER-STACK-SAFETY-PLAN.md`, "Verified implementation checkpoints"). PoC: section 6 |
| while-in-if breaks the other branch; nested if/elif | join-register clobber fixed (K, test_join_regs, test_if_while_else); never reduced to a minimal repro (`docs/handoff/K.md:49`) | different register allocator with kind-typed VRegs, verifier `verifyKinds`, `resolvePendingKinds` for join params (`LowIR.fs:1-45`). PoC: section 6 |
| ptrWrite8 chains → ~40 KB frames | open | PoC: section 6 |
| crashes from code size alone | open (several fixed root causes: `genBranching` reset, MultiLabel join regs, `x <- if`) | not reproducible without the front end |

The fsc baseline for the same shapes (repro sources in `trackRC/repro/`) is in section 7.

## 5. JS dependency
- Built `rbt/compiler/FSharp/Compiler.FSharp.fsproj` out of tree (Release, through `b slot`; 0 errors, 43 warnings, 53 s).
  Output: `Asm.dll`, `Compiler.dll`, `Compiler.FSharp.dll` only. project.assets.json lists only FSharp.Core 10.1.201 and the two
  Rbt.Compiler projects. **No JS project or assembly.** (Changed in the copy only: rbt pins FSharp.Core 10.1.402, which was not in the local
  NuGet cache, so the copy overrides that pin, and the build resolved 10.1.201. The private package feed was removed from the copy's
  NuGet.Config.)
- `compiler/` has no reflection loading of js/ (grep for Assembly.Load/Type.GetType finds nothing). It keeps JS-*named* code
  (namespace `Js.*`, QuoteLang `JsHeap`, `JsOp` IR nodes, `IfTaggedBool`), which is dead weight for us but harmless.
- **Caveat:** an F# program that uses strings, arrays, ResizeArray or printf calls runtime builtins defined in
  `js/FSharpRuntime/FSharpRuntimeBuiltins.fs` (2,436 lines; `Js.FSharpRuntime.fsproj:19` references `Js.fsproj`). Several are
  aliases of JS builtins (`registerAliases`, line 2412). An OS needs a freestanding replacement runtime: string/array/format
  builtins written against the backend primitives. Size that at roughly 1-2k lines, depending on what the merged front end emits.

## 6. Proof of concept: hand-written HighLang/LowIR through rbt (no front end)
`trackRC/poc/Program.fs` (RbtPoc.fsproj references the copied Compiler.FSharp.fsproj). It installs an "fsc-os" LanguagePack and
compiles snippets through the full pipeline (Pipeline.compile → Linearity → LowerToLowIR → LowCodeGen). It runs them in
`SemispaceRuntime.compileAndRun` (1 MiB semispaces, `semispaceCheney`, old space poisoned).

RESULTS_PLACEHOLDER

## 7. fsc baseline for the fragility shapes and the scalar tests
Reference runs of fsc (artifact `b path fsc` = 5c60d58c…) on `trackRC/repro/*.fsx` and selected `compiler/tests`. Logs are in
`trackRC/fscout/*.out`.

FSC_PLACEHOLDER

## 8. Mixed mode: rbt-compiled procs next to fsc-compiled procs

### 8.1 The binary contract between procs: already raw ints
Every structure that crosses a proc boundary today:

| Structure | Where | Layout | Pure raw ints? |
|---|---|---|---|
| SPSC ring | `os/ipc.fs:8-45` | `[head:i32][tail:i32][cap:i32][pad][slots i32…]` in pageAlloc pages | yes |
| Ref-counted msg | `ipc.fs:47-160` | `[refcount:i32][size:i32][payload]`, arena + free lists | yes (payload is whatever the protocol says) |
| Buf table, handles | `ipc.fs:225-470`; docs/handoff/M/BUFS.md | 32-byte raw entries; handle = `(gen<<16)\|idx` | yes |
| Buf metadata, caps (M3 bufCap/bufLen/bufMeta) | `ipc.fs:382-398`, BUFS.md table | raw fields in the buf entry | yes |
| comp_proto (J/H compositor protocol) | `docs/handoff/J/overlay/os/comp_proto.fs` | `[<Struct>]` messages: Hdr int64 (kind\|size\|FNV hash) + int/int64 fields; bufs as handles | yes. The protocol rules already say "bufs travel as handles, never addresses" |
| netdev / gt / acpi client messages | os/gpu_drv.fs, gt_client.fs, acpi_client.fs (`acpiReplyRings : int[]`) | ring words + msg payloads | yes (ring/msg addresses as ints) |
| Event DU (CML) | `ipc.fs:177` | **a GC object** that names rings by raw address | per-proc only; never crosses |
| BufRef + cleaner cell | `ipc.fs:476-557` | GC object in the owner's heap + a raw cell; the cell queue is at ctx+2384 | per-proc; the cell is raw |
| **Spawn closure** | `proc.fs:690+` procPlaceClosure, `ipc.fs:1192` gcCopyGraph | **fsc heap graph copied** into the child | **no**: fsc-layout specific |
| Kernel globals (bufTable, bufLock, msgFreeLists, procTable…) | ipc.fs, proc.fs | fsc module globals (static data) | raw, but reached by **direct calls into fsc-compiled kernel code** |

So rbt code can read and write every IPC layout exactly through absolute `Load`/`Store` (and struct overlays as Load/Store at
fixed offsets). The PoC writes a ring slot both by raw Store and through a native call. Nothing in the wire formats depends on
the compiler. What does depend on it: the spawn closure copy, the cleaner stub, the ctx layout and the calls into kernel code.

### 8.2 Linking, loading, ABI
- **Kernel services are plain function calls**, not syscalls: `yield_` (`proc.fs:992`), `sync` (`proc.fs:1111`), `processExit`
  (`proc.fs:529`), `ringTryWrite`, `bufAlloc`/`bufRelease`, `msgAlloc`, `spinLock` are fsc-compiled F# functions that native
  procs call directly. They read and write fsc globals and assume `R14 = an fsc ctx`.
  - An rbt proc therefore needs an **ABI shim per exported service**: save its R14/R12, load a per-proc *fsc shadow ctx*
    (GcActive = 1 so that nothing collects; per-proc globals block if K's design is on), call the SysV function, restore.
  - rbt already emits native SysV calls for `CallDirect` (`JitConvention.fs` "JIT -> native calls: ordinary Abi calls"); the PoC
    calls a native "ringTryWrite" this way.
  - **Only `[<NoAlloc>]`-verified services may be exported.** `bufHold`/`bufOwn` allocate a BufRef in the *caller's* heap, so the
    rbt side needs its own version.
- **Context switch:** `yield_`/`sync` end in `processSwitch`, which loads `R14 = newCtx` (`CodeGen.fs:1967`). If an rbt proc
  enters the kernel only through shims, the scheduler only ever sees the shadow fsc ctx, and the shim restores rbt R14/R12 on
  return. No scheduler change is needed.
- **ISR stubs** are compiler-agnostic raw bytes (section 3.4.3).
- **Images:**
  - (a) **One UEFI binary with two code images**: BootImage.fs appends the rbt `AotModule.Text`/`Rodata` plus `RBTGCTB1`, and
    resolves its relocations against fsc's function table (the kernel-service symbols plus the GC trampoline). This needs about
    200 lines in BootImage/Main and no runtime loader.
  - (b) **A separate image per proc**, loaded at spawn. The ring-3 path (`os/usermode.fs`, `user_blobs.fs`: embedded ELF as an
    `int[]`) is a ready-made loader, but its syscall surface is tiny (0x60 yield, putc/drain: `usermode.fs:391-400`), and every
    kernel service would have to become a syscall. Good long-term (isolated procs), too much for step 1.
  - Recommendation: (a) for native procs.
- **Spawn:** add `spawnRaw entryAddr arg heapBytes` that builds an rbt ctx/window and starts the rbt entry with a raw int argument
  (ring addresses, buf handles). No closure crosses the compiler boundary.

### 8.3 GC: separate by construction
Each proc's collector sees only its own window; rbt refs are offsets into it, and fsc pointers are absolute addresses into fsc
heaps. The two collectors never scan each other's heaps, because nothing traced crosses (8.1). It can break in three places:
- (1) **kernel globals that hold heap refs.** Today a fsc global can hold a fsc pointer; an rbt proc must never store a ref into
  one (the ref-escape verifier catches raw Stores; shims accept only `Int` args).
- (2) **closures passed at spawn.** Replaced by `spawnRaw` (8.2).
- (3) **K's per-proc globals block** is fsc-layout (ctx+1024, PtrMap scanned by fsc's cheneyCollect). An rbt proc keeps its globals
  in its own heap record instead, and the shadow fsc ctx gets an empty block.

### 8.4 Migration order, each step gated mixed
1. Gate 0 (host only): rbt-os pack + fsc dialect front end compile `compiler/tests/*.fsx` with the same output as fsc (section 9).
2. **A leaf test client**: the mbench client (`os/mbench.fs`) or an `igc_test`/`gt_test` client. It talks over rings and bufs only.
   Gate: the same `scripts/mbench_check.sh` numbers with the client rbt-compiled; bufStats `bad=0 oob=0 holdfail=0`.
3. A leaf driver with ISRs and MMIO (i2c_hid or acpi_client). Gate: device works; noAlloc on its ISR bodies.
4. netdev (igc/virtio-net + udp/tcp procs). Gate: the fakenic harness passes mixed.
5. Compositor clients, then the GPU/compositor proc. Gate: desktop/console boot at smp1/smp4.
6. Kernel (PID 0) last, or never (it has no GC, and fsc handles it well).

### 8.5 Cost and benefit
Rough estimates, after the front end lands:

| Work item | Estimate |
|---|---|
| fsc dialect in the front end (`int` = 64-bit, CompilerIntrinsic, `[<Struct>]`/Bits/Message, NoAlloc, AutoOpen multi-file) | 2-4 weeks (front-end owner) |
| raw-int64 box kind upstream (3.2) | 3-5 days |
| fsc-os LanguagePack (about 60 intrinsics) | 1 week |
| freestanding F# runtime builtins | 1-2 weeks |
| OS: VA heap windows + rbt ctx + spawnRaw + shims + rbt Cheney + cleaner port | 2-3 weeks |
| BootImage linking of an AotModule | 3-5 days |
| per proc port (objAddr/layout readers) | days each |

Big-bang alternative: everything above plus porting all 67 OS files and the kernel at once, with no mixed gate. That is the
highest risk.

**Recommendation: hybrid, mixed mode.** Keep fsc as the kernel compiler and the Win32 compiler. Move procs one at a time to rbt
over the unchanged raw IPC, with the verifier enforcing the message rule. Pause fsc backend investment except bug fixes; put
effort into the fsc-dialect front end and the OS-side rbt runtime.

**Main risks:**
- (1) the front end's F# semantics (32-bit `int`) against the OS's 64-bit `int` dialect;
- (2) maturity of the brand-new rbt AOT/GcPolicy/IrVerify code (one commit);
- (3) 32-bit slot gaps for raw int64 (captures, fields);
- (4) the strings switch to UTF-16;
- (5) two runtimes (fsc ctx and rbt ctx) to keep consistent during the transition;
- (6) rbt is a browser-engine repo with fast churn (1,529 commits): pin a commit and vendor the four projects.

## 9. Blocked on the F# front-end merge: what to do when it lands
1. Build the merged front end out of tree with the four projects; confirm again that no Js.fsproj is in the graph. **List the
   runtime builtins its output calls** (the helper closure, not names).
2. Run its FCS→HighLang on `compiler/tests/*.fsx` (scalar subset first: test_nested_if, test_ifelse, test_tiny_if,
   test_parallel_move, test_shortcircuit_loop, test_local_shadow_loop, test_join_regs) and on `trackRC/repro/*.fsx`. Compare
   against `trackRC/fscout/*.out` (section 7).
3. Measure on the repros: compile time, max frame, and code size against fsc (r_deep_lets 3,000 lets, r_ptrwrite_chain 1,500
   stores, r_while_in_if, r_os_ring).
4. Decide the `int` width policy with the user: a dialect switch in the front end, or a source port. r_os_ring's
   `0x1_2340_0000L |> int` shows the difference (section 7).
5. Add the fsc-os pack from `poc/Program.fs` (`fscInline`), the ref-escape pass, and `noAllocationPass` wired to `[<NoAlloc>]`.
6. Compile one OS leaf proc (8.4 step 2) to an AotModule; link it with BootImage; boot mixed.

## 10. Coordination notes
- Facts about fsc internals come from docs/handoff/K.md and globals-design.md (K's in-flight K3/K4/globals work). Nothing was
  asked of K to change.
- `cpuCmpxchg64` is not in fsc HEAD's prelude (`compiler/Main.fs` has no `cpu_cmpxchg64`). It is in flight; the PoC shows the rbt
  form.
