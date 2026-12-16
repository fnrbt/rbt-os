# Track RC: replacing fsc's compiler with ../rbt-compiler (phase 1: feasibility)

Status (2026-12-16): phase 1 is done. The F# front end is merged into rbt. rbt is no longer read-only: changes go on branch
`fsc-os` in ../rbt-compiler (section 9, log in `CHANGES-fsc-os.md` on that branch).
User decisions in force:
- **32-bit heap offsets** relative to each proc's heap base (section 3).
- **No fsc dialect.** `int` is standard 32-bit F#. Addresses are int64 behind typed abstractions (`os/addr.fs`, R0).
  The OS is being ported int64→int32 per file.

Scratch (PoC code, logs): `~/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC/` (`poc/`, `fepoc/`, `repro/`, `fscout/`, `rbtwt/` = the fsc-os worktree).

Trees: fsc = /home/dave/Dev/fsc. rbt = ../rbt-compiler, master 33531810 (front end merged, then split), branch fsc-os 76478657 (2026-12-16: AOT front door + rbtc, heap-literal pool, F# runtime
+ crypto companion modules, Align, RawOverlay/Bits, --define, machine pack incl. cpu_read_flags/rbp/cpuid_regs; test-native
18/18 groups, 294 PASS). Pin for b: tools/build/rbt.pin (set RC.6, selftest PASS after b 2cd03be).

## 0. Summary

1. **Lineage.** fsc was bootstrapped from rbt on 2026-02-22. Its assembler layer was copied word for word, and its IR pipeline
   was rewritten using rbt's design vocabulary. Since then, rbt has moved far ahead on the backend (multi-arch Masm, stack-safe
   passes, LowIR optimizer, typed register kinds, GC policies, AOT objects). fsc has moved ahead on everything the OS needs (OS
   intrinsics, struct/MMIO overlays, bitfields, UEFI/PE/Win32 emission, crypto, per-proc GC, cleaners, NoAlloc).
2. **The F# front end is merged** (`compiler/FSharpFrontend`, e87c2aac) and split so it builds without js/ (33531810).
   Real F# now runs natively in-process from the front end, including unions, records, lists, closures, captured mutables, the
   fsc prelude and os/font.fs (section 6b). This works once the native function table and ABI from fsc-os 8cf59ab9 are in place.
3. **No JS needed for compiling** (section 5). Asm, Compiler, Compiler.FSharp and Compiler.FSharpFrontend.Core build from
   nuget.org with no Js project and no Rbt.Unicode. One gap remains: the F# *runtime builtins* (`fsharp_*`: arrays, strings,
   printf) are still defined in `js/FSharpRuntime`. They are QuoteLang over heap primitives in compiler/, so a freestanding
   copy is planned rbt change 5.
4. **32-bit offsets fit the tiny-heap OS well.** Refs are 8-aligned unsigned offsets from R14, so each heap window can be up to
   4 GiB (2 GiB per semispace). The OS caps a semispace at 16 MiB. The main **gaps**: (a) slots are 32 bits, so a **mutable raw
   int64 captured by an escaping closure is rejected** (`rbt compiler/IR/ClosureConvert.fs:135-146`); (b) **fsc treats F# `int` as
   64-bit, and the OS depends on that everywhere** (4,153 `: int` annotations, 910 64-bit pointer ops, 142 shifts by 32 or more in
   os/*.fs; `RC/intcat_files.tsv`). The front end gives standard 32-bit `int`. The user chose a source port over a dialect.
   The order: R0 (`os/addr.fs`, typed addresses), then P1/P2 by owning tracks, then P3 core files, then P4 (fsc `--int32`).
   K's `--int32-report` is the per-file gate.
5. **The intrinsics and MMIO patterns can be expressed** at the HighLang/LowIR level: raw `Load`/`Store` at W8..W64, and CPU
   intrinsics as LanguagePack inline builtins that emit raw bytes. PoC results are in section 6.
6. **Fragility.** rbt has a documented, tested programme that removes input-depth recursion from every pass
   (`rbt docs/COMPILER-STACK-SAFETY-PLAN.md`, gates at depth 4,096-16,384). It also has a real register allocator with kind-typed
   VRegs. The PoC checks the fsc failure shapes at IR level in section 6. The fsc baseline for the same shapes is in section 7.
7. **Recommendation: hybrid, mixed-mode migration** (section 8). Adopt rbt's backend through the standard F# front end, after the
   int32 port. Run rbt-compiled procs next to fsc-compiled ones over the existing raw-int IPC, a leaf proc first. Don't switch
   everything at once. Keep fsc for `--emit-win32` (rbt has no x86-32).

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
Status as of 2026-12-16. rbt master is now 33531810: the front end is merged, then split.
- **The compiler and the front end build without JS.** The F# front end (`compiler/FSharpFrontend`, merged as e87c2aac) referenced
  `js/` in only two ways. TypedLower/LayoutIntrinsics used 12 tag constants, `Js.Value.Tagged.jsNull/jsUndefined`. And
  `SnapshotEntry.fs` uses the JS JIT and snapshot builtin registry. Commit 5b82169a (merged to rbt master as 33531810) moves
  everything except SnapshotEntry into `compiler/FSharpFrontend/Core/Compiler.FSharpFrontend.Core.fsproj` (package
  `Rbt.Compiler.FSharpFrontend.Core`). The tag constants now come from `Js.IR.Types.Tag`, which has the same values. The outer
  package keeps SnapshotEntry and references Core, so it is unchanged for the browser.
  The Core restore graph is FCS 43.12.204, FSharp.Core 10.1.403, Asm, Compiler and Compiler.FSharp, with no `Js*` project and
  no `Rbt.Unicode.Core`. It builds against nuget.org alone (417 MB peak, 57 s).
- `compiler/` keeps JS-*named* code (the `Js.*` namespace, QuoteLang `JsHeap`, `JsOp` IR nodes, `IfTaggedBool`). That code is
  harmless, and it does not pull in js/.
- **Still in js/: the F# runtime builtins.** These are `fsharp_*` (36 names: arrays, strings, tuples, lists, printf and so on),
  in `js/FSharpRuntime/FSharpRuntimeBuiltins.fs`, written in QuoteLang. Scalar code, unions, records, lists and closures need
  none of them. Arrays and strings do: `acpi_obj.fs` fails with `Invalid primop: LowBuiltin "fsharp_array_alloc_root"`. The
  bodies are QuoteLang over heap primitives that live in compiler/ (`heap_slots_alloc`, `heap_bytes_alloc`). So the planned
  fix is a freestanding copy of the ones the OS subset needs (planned rbt change 5), not a new runtime.
- **The JS JIT hooks now have a native replacement.** Lowered closure calls read `[funcTableBaseAddr + idx*8]`, a table that
  js/Compile fills. rbt fsc-os commit 8cf59ab9 adds `compiler/Runtime/NativeFuncTable.fs` and
  `SemispaceRuntime.compileAndRunNative`, which uses the direct native call ABI. The AOT module path still embeds the table
  base as a literal, so a relocatable table symbol is a separate change. String literals (`allocPermanentString`) have no
  native hook yet either.
- **Where it is tested.** Here, only the JS-free parts run: the Core restore-graph check and the new `test-native` project
  (fsc-os f5a92b15, 8cf59ab9). test-native holds 10 test-cps groups that need only Compiler plus the F# pack, and the
  front-end-to-native cases; today it reports ALL 11 GROUPS PASSED. The JS/wasm side is built and tested on another machine
  against the real private Unicode package. The local Unicode shim is deleted.

## 6. Proof of concept
Two parts. (a) is hand-written HighLang/LowIR, from before the front end was merged. (b) is real F# through the merged front
end. Sources: `trackRC/poc/` and `trackRC/fepoc/` (`src/*.fs`, logs `run*.log`).

### 6a. Hand-written IR through the full pipeline
`trackRC/poc/Program.fs` installs the F# pack plus an "fsc-os" pack of CPU intrinsics as inline builtins. It runs each snippet
through Pipeline.compile → Linearity → LowerToLowIR → LowCodeGen, then in `SemispaceRuntime` (1 MiB semispaces, Cheney, old
space poisoned).

| case | result | notes |
|---|---|---|
| mmio-ring (raw W32/W64 load/store into a ring) | PASS: 120 / 24120 / 8, 0x12340f000 | matches fsc r_os_ring (section 7) |
| intrinsics-run (inline-byte builtins) | PASS: 7 42 99 1 99 | |
| port-io-compile | PASS | `EE` and `EC 0F B6 C0` present in the code |
| deep-lets-3000 | PASS 8995 | 12,092 B code, max frame 64 B, lowering 80 ms. fsc: 507 MB / 96 s (section 7) |
| deep-lets-16384 | PASS 49147 | 65,628 B, 468 ms |
| store8-chain 1500 / 6000 | PASS 30312 / 30760 | 17 B per store, 64 B frame. fsc's ptrWrite8 chains: about 40 KB frames |
| while-in-if + elif ladder | mismatch (61032673001 vs 6339306166001) | the hand-written HL is suspect: the same shape from real F# (6b, `wif`) is correct |
| captured mutable int64 (raw slot) | rejected by ClosureConvert | expected, section 3.2. Through the front end it works (6b, `s2`): FCS boxes it in a ref cell |
| irverify ref-escape / no-alloc | OK | flags `proc_leaky` / `isr_tick` |
| native kernel call | OK | head=2, slots [77,78] |
| AotModule | OK | text 141 B, gcTable 62 B |

### 6b. Real F# through the merged front end, run natively
`trackRC/fepoc/Program.fs` does the following:
- `TypedLower.setSourcePaths`, then `buildEntryMain "main" [arg]`;
- `HighLangOptimize.optimizeModule`, then the pipeline above, lowered under a `NativeFuncTable`;
- `SemispaceRuntime.compileAndRunNative`;
- `LowCodeGen.compileProgramToAotModule` (symbolic link).

The entry is looked up by its unqualified name. Before rbt 8cf59ab9, every program with a call crashed natively (stack
overflow or SIGSEGV) or gave garbage: the functions were compiled for the JS argument area, and the table base was 0.

| program | result | expected | AOT text |
|---|---|---|---|
| t1-t5 (recursion, tail calls, closures) | 42, 42, 122, 15, 10 | same | 88-1,049 B |
| s1: unions, records, lists, `for`, captured mutable int, `0x7FFFFFFF + x` wraps | 1179 | 1179 | 2,521 B |
| s2: captured mutable int64 | 4 | 4 | 805 B |
| s3: fsc prelude + `ptrRead32` (stubbed) | 1 | 1 | 88 B |
| font: fsc prelude + os/font.fs | 2176 | (no fsc run) | 21,538 B |
| wif: r_while_in_if shape (while in if, elif ladder) | 633548222 | 633548222 | 2,032 B |
| deep: r_deep_lets (3,000 lets) | 8995 | 8995 | 9,124 B |
| acpiobj: fsc prelude + os/acpi_obj.fs | front end + lower OK; codegen fails: `fsharp_array_alloc_root` not defined (W3) | | |

Each program's front end takes about 1.7-2.9 s (FCS type checking) at 170-210 MB peak. Lowering and codegen each take under
0.6 s. deep takes 66 s in the front end at 240-272 MB, almost all of it FCS. fsc needs 96.5 s and 507 MB for the same file.
The s1 case also confirms standard `int` semantics: F# `int` lowers to `IntValue(W32, Signed)` (`TypedLower.fs:74`), and the
overflow wraps at 32 bits.

## 7. fsc baseline for the fragility shapes and the scalar tests
Reference runs of fsc (artifact `b path fsc` = 5c60d58c…) on `trackRC/repro/*.fsx` and selected `compiler/tests`. Logs are in
`trackRC/fscout/*.out`.

All 11 runs completed with rc 0 and correct output (fsc in JIT mode on the host; times and peak RSS are the whole
fsc process, compile plus run):

| Input | Output | Correct? | Time | Peak RSS |
|---|---|---|---|---|
| test_nested_if | 50103 | yes | 4.4 s | 211 MB |
| test_ifelse | Result 2253 | yes (test's own value) | 4.5 s | 211 MB |
| test_tiny_if | Result 101 | yes | 4.5 s | 210 MB |
| test_parallel_move | `T4: result=420 idx=43` | yes | 4.6 s | 206 MB |
| test_shortcircuit_loop | -3 -18 | yes | 4.4 s | 207 MB |
| test_local_shadow_loop | 3006 | yes | 4.1 s | 211 MB |
| test_join_regs | PASS join_regs | yes | 4.8 s | 207 MB |
| r_os_ring (16 descriptors, ptrWrite64/32/16/8, `0x1_2340_0000L \|> int`) | `120 24120 8` / 74560 | yes: fsc keeps the 64-bit value in an `int` | 4.6 s | 207 MB |
| r_while_in_if (40-arm elif ladder plus while-in-if/elif) | `4306` / `161 5001` | yes | 5.4 s | 210 MB |
| r_ptrwrite_chain (1,500 ptrWrite8 in one function) | 30312 | yes | **11.5 s** | **389 MB** |
| r_deep_lets (3,000 sequential lets) | 8995 | yes | **96.5 s** | **507 MB** |

So K's fixes hold for every fragility shape at these sizes: no miscompile and no crash. What remains is
**compile cost** that grows superlinearly with function size: 3,000 lets take 96 s, and 1,500 stores 11.5 s.
Section 6 gives rbt's numbers for the same shapes. Under standard F# semantics, r_os_ring's
`0x1_2340_0000L |> int` truncates to 0x2340_0000; that is exactly the dialect dependency section 2 describes.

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

## 9. rbt as the OS compiler: work plan (user direction 2026-12-16)
The user's direction is that the OS switches to rbt as a whole image. There is no mixed period. fsc gets only K's memory fix,
critical fixes, and `--int32` / `--int32-report` as a migration aid. RC leads and integrates. Each stream works on branch
`fsc-os-w<N>` and RC merges it into `fsc-os`. The plan file is `scratchpad/handoff/RBT/PLAN.txt`.

| stream | owner | where | content |
|---|---|---|---|
| W1 | RC | rbt | AOT front door: `__rbt_functable` data symbol, string-literal pool, module globals as `.data`, exported qualified names (`Kernel.main`), multi-file OS compile, `rbtc` CLI writing `.rbo` |
| W2 | RB2 | rbt | `[<CompilerIntrinsic>]` → pack builtins (general); machine-intrinsics pack (ptr/port/cpu); `[<Struct>]` overlays + `[<Bits N>]` |
| W3 | RB3 | rbt + os | freestanding `fsharp_*`; per-proc semispace heaps, `rt_gc`/`rt_oom`; cleaners; ctx/process_switch/call_closure; OS block via an untraced ctx slot; `rt_kernel_start` |
| W4 | RB4 | rbt (format) + fsc tools/osimg | RBTAOTM1 `.rbo` format; link + PE32+ + UEFI stub (from BootImage.fs); stub calls `rt_kernel_start(bootInfo)` |
| W5 | RC + tracks | os | int32 port: R0 `os/addr.fs`, P1/P2 by owners, P3 core; per-file gate = `fsc --int32-report` |
| W6 | RB2 later | rbt | crypto_* builtins (not needed for first boot) |
| W7 | RC | rbt/scratch | compile every os/*.fs through the front end; per-file unresolved externals and unsupported shapes |

Bring-up gates:
- S1: core subset boots and prints a banner.
- S2: proc/IPC with two GC heaps and cleaners.
- S3: drivers, os-q35/os-gop.
- S4: ring 3 and SMP, os-kvm-smp1/4.
- S5: the full files.txt passes the full gate, then flip.

Conventions agreed with the streams:
- R14 = heap+context base and R12 = allocation pointer (rbt `LowCodeGen.fs:466-480`, the same registers as fsc).
- rbt's 1568-byte context stays unchanged. OS fields live in a separate block.
- The image stub does not set R14/R12; `rt_kernel_start` does.

### 9.1 int32 port: core API decisions (binding for all tracks and for RB3's rbt model)
| topic | decision | where |
|---|---|---|
| addresses | KPtr / PAddr / MmioBase / DmaAddr (int64 with units); never `int` | os/addr.fs (R0) |
| stripping a KPtr for an untyped intrinsic | only `kRaw k` (flips to int64 with the int32 prelude); no `int k` outside addr.fs | RC.2 |
| objAddr | only via `kptrOfObj` | RC.2 |
| copies / zeroing / atomics | `kCopy`, `kZero` (exact byte counts), `kXchg64` | RC.2 |
| split DMA fields | `dmaLo32`, `dmaHi32` | RC.2 |
| 32-bit registers and descriptor words | `int` holding the raw bits (negative when bit 31 is set); bit tests with `&&&`/`<>`, never `<`/`>`; no full-word `=` against constants of 0x80000000 or above while fsc runs (fsc zero-extends reads but sign-extends literals); `int64 v &&& 0xFFFFFFFFL` for magnitudes | convention |
| handles | BufH / MsgH / RingH are 31-bit `int`s (gen and idx packed); ring and map slots are 32 bits | M3/M6 |
| CML results | `sync` returns `int`; Wraps return a small tag, and payloads of 24 bits or more go in a per-index slot | convention |
| timeouts | `syncUs evt us` (int µs, 0 = none), `syncUntil evt deadline` (int64 TSC, 0L = none); `sync evt 0` unchanged; a non-zero TSC argument to `sync` is deprecated | RC.3 (os/proc.fs) |
| TSC and time | int64 with `L` literals; small rates such as `tscPerUs` stay `int` but are widened before multiplying | convention |

Addendum to 9.1 (2026-12-16, from S1): `kptrOfObj` is identity only. Never use it on an array or string that is
used as raw memory (`kptrOfObj arr + 16` bakes in fsc's layout of a 16-byte header and 8-byte slots; under rbt an
`int[]` has 4-byte elements and objects move), and never as a lock cell or anything else another proc or CPU reads
by address. Raw memory and shared cells come from pageAllocK or a raw block. Device-side addresses that never
were KVAs use `dmaOfDevice` (RC.10).

### 9.2 Raw machine-code stubs in os/ (worklist for the image switch)
The OS has no assembled objects in the image. Every hand-written stub is an F# byte array that is copied into an executable
page at run time. H's `scripts/hv_stubs.S` is assembled offline by `scripts/hv_stubs.sh` into `hvStubBytes` in F# (the H
sets). So **osimg links no extra objects**. The coupling is to the *compiler ABI*, in three forms:
1. **Fake closures**: `[0][codePtr]` called through `callClosure0/1` or `callRaw0` (fsc's closure layout, with the code pointer at
   +8). Under rbt a closure holds a function-table index, not a code pointer. RB3 provides `callRaw0..3 (code: int64) args`,
   which calls a raw address (args in RDI/RSI/RDX, result in RAX, callee-saved preserved), and the OS call sites move to it.
   Sites: proc.fs (8: cpuFlags, cpuid, boot stack), ap.fs (3: panic RBP, debug stubs), ipc.fs (6: GC shim page), gpu_intel.fs
   (2: CPUID stubs), kernel.fs (1: boot stack), usermode.fs (1: reload closure), H's vmx/hv_cpu (`callClosure1 (stubs + 0x60)`).
2. **Stubs that enter compiled F# code**: ISR stubs (proc.fs isrStubPage, xhci, net, igc, bdev IRQ pages, i2c_hid, ec),
   the SYSCALL stub calling the umDispatch closure (usermode.fs, 82 byte arrays), and the process-switch / GC trampolines
   (proc.fs trampBytes, ipc.fs gcShimPage, base.fs ctxGcTrampoline). These depend on how compiled code is entered (R14,
   R12, the closure argument, the GC trampoline). RB3 provides the native entry contract and code (`rt_closure_entry` record,
   closure_thunk_write, root_set/get; scratchpad trackRB3/native-entry-contract.txt). RB2 wrote the per-site migration
   note (scratchpad trackRB2/native-entry-migration.txt). Device ISR stubs need no change (no indirect calls, no R14/R12);
   every stub doing `movabs r14, ctx; mov r12,[r14]` must go through rt_closure_entry (R14 = ctx+1568 under rbt); the
   boot-stack switch moves into rt_kernel_start. Each stub is re-checked against that contract.
3. **Context-layout pokes** (`ctxRead64`/`ctxWrite64`, `ctxGcTrampoline`, `objAddr`): base.fs (12), ap.fs (19), ipc.fs (13),
   page.fs (8), kernel.fs (7), usermode.fs (7), pci.fs (6), proc.fs (5), others ≤3. These map onto RB3's host block / OS
   block table.

gt_intel.fs's byte arrays are GPU command streams, not x86, and are unaffected. Owners port their own stubs (H, the xhci/net/
igc/bdev/i2c/ec owners). The core-file stubs (proc, ipc, ap, usermode, kernel, base) are P3.


### 9.3 Module-level state under rbt (decision 2026-12-16, revised the same day before S2)

The fsc bug (K, J3's GT hooks): module-level mutables are not GC roots of a spawned proc's heap, so a proc that stores
its own closure or heap object in a global dangles after its next collection. Main pointed out the hole in the first
version of this section: most shared kernel state lives in module-level ARRAYS (proc table, per-CPU table, vqCtx,
ring/handle tables, timer heap), and native procs and other CPUs read and write them expecting one copy.

The hard constraint: an rbt heap reference is a 32-bit offset from the *current* heap base (R14). An object in one heap
cannot be referenced from code running on another heap at all: not from a native proc, an AP (each AP has its own
heap) or an isolated proc. Under fsc it worked by accident, because refs were absolute and the kernel boot heap never
moved. So under rbt there are exactly two kinds of module-level state:

1. **Shared state = scalars or raw memory, never F# heap objects.**
   - Module-level *scalars* (`int`, `int64`, measured addresses, flags, counters, lock words) go in a static,
     non-moving `.data` area (`__rbt_statics`, absolute addresses, outside every GC). The front-end option is
     `StaticScalarGlobals`, on in AotFrontDoor and off for JS (owner RB6; RB3 makes copy and GC ignore it).
   - Shared *tables* (proc table, per-CPU table, vqCtx, rings, handle tables, timer heap) are raw memory: pages from
     the page allocator, or a static raw block, accessed through typed views (KPtr + `[<RawOverlay>]` records,
     kRd*/kWr*, RC.md 9.1). They are not module-level F# arrays or records. Porting them is part of the W5 port of
     each owning file.
2. **Per-heap state = F# heap values (closures, strings, F# arrays/records/lists).** They are private to the heap that
   created them, rooted through the module record (ctx `EmbedderModuleRoot`, traced) and the closures that capture it.

Rules that enforce this:
- **(3) Compile-time error, never a silent copy.** rbtc computes, for each *heap-entry root* (a closure passed to
  spawn / spawnIsolated, an AP entry, anything given to closure_entry_addr / rt_closure_entry), the module values
  reachable from it (transitively through the functions it calls). Reaching a module-level F# heap value that is
  mutable is a compile error naming the binding and the root. Mutable means `let mutable` of a ref type, or any
  array/record with a mutable field, since arrays are always writable. Two explicit opt-outs:
  - `[<PerProc>]` on the binding: each heap gets its own private copy (e.g. a per-proc scratch buffer).
  - `[<Immutable>]` on a module-level array that is filled by its initialiser and never written afterwards: it is
    copied as a constant (fonts, lookup tables).
- **(4) Spawn never copies the module record wholesale.** For each heap-entry root the front end emits that root's
  slot set (the reachable module values). `rt_copy_graph` copies only those slots into the new heap's module record;
  every other slot is 0 there, and reading one in that heap is a bug the error in (3) prevents. Strings come from the
  literal area: every heap gets the same blob at heap+8, so they are never copied.
- Owners: RB6 does the audit, the front-end analysis and the slot sets; RB3 does `rt_copy_graph` with a slot set and
  the module-record-per-heap init; RB7 (as RB8) and the file owners port shared tables to raw typed views.

**(1) Audit first** (RB6, with the coverage harness): for every files.txt binding, list each module-level heap value
(kind, mutable or not, where it is written) and the heap-entry roots that reach it. Each one gets classified as one of:
shared-table (→ raw view), per-proc, immutable or kernel-only. The result goes in docs/handoff/RC/globals_audit.tsv and
sets the W5 port backlog for shared tables.

**S2 gate cases:**
- (a) A proc stores its own closure in a `[<PerProc>]` global, collects, then calls it.
- (b) A proc writes a scalar global and the kernel or another proc reads the new value.
- (c) A raw-view kernel table mutated by proc A is seen by proc B.
- (d) Two procs' `[<PerProc>]` globals stay independent.
- (e) A spawn root that reaches a mutable module-level array without an attribute fails to compile (a test-native
  negative case).
- (f) A spawned proc's heap holds only its slot set: its heap usage after spawn is bounded, and checked.

## 10. Coordination notes
- Facts about fsc internals come from docs/handoff/K.md and globals-design.md. K was asked for `--int32` and `--int32-report`
  (granted as a migration aid), plus extra report columns.
- M owns the ring/msg handle semantics (MsgH via `msgAt`, RingH in M6). RC does the mechanical port after M6.
- rbt master 33531810 = the front-end split merged (approved). Later fsc-os commits stay on the branch until the user approves.
- `cpuCmpxchg64` is not in fsc HEAD's prelude (`compiler/Main.fs` has no `cpu_cmpxchg64`). It is in flight; the PoC shows the rbt
  form.

## 2026-12-16 08:25 status (RC)
- Layer v1 sets queued:
  - RC.13 units/raw/addr; RC.14 hook ratchet; RC.15 time; RC.16 hw (1216-080741-2757821)
  - RC.17 OS_TRACKS (rules, layer, hook schedule; 1216-080546-2721111)
  - RC.18 allowlist rt_boot/dev (1216-080637-2737471); RC.19 dev.fs (1216-081347-2936002)
  - RC.20 hardening (1216-082137-3202517): kernel.fs TSC hand-over, time panics before calibration, lyr* internals plus lint, #if outside the layer = ADDR64 only
- rbt fsc-os = 4af7dac5 (adds RB2's d3353c86 AOT closure-call fix and local-closure heap-entry roots; CHANGES #47/#48), test-native 23/23, 336 PASS.
- Routed:
  - K KS: overlay int/int16/sbyte fields sign-extend. RB7 has the rbt RawOverlay parity test, --after KS.
  - K P2b (--int32 semantics) approved, with .NET as the reference.
  - RB3: rbt checkedDivRem must match .NET (it currently returns 0 on /0 and wraps MIN/-1).
- Main ruled option (2) for RB7.4 (boot evidence goes in the description; the smp #GP is L's baseline).
- Next:
  - bump rbt.pin to 4af7dac5 after RC.12 lands
  - remind main as hook-predecessor sets land
  - stubs.fs (RB3) and RB7.10 accessors

## 2026-12-16 09:05 status (RC)
- Queued:
  - RC.21 Deadline lint (1216-082547-3252210)
  - RC.22 int<bytes> flag day (1216-085745-4032832)
  - RC.24 rbt.pin -> 61177bf7 (1216-085310-3948045)
  - RC.23 temp-file ratchet + OS_TRACKS (in selftest)
- rbt fsc-os = 61177bf7 (adds RB7's uom overlays + rbtc --run, and RB2's self tail calls). S2 GATE PASSED (RB2, 17/17).
- Agent ids: RB8 = a2b735ca8e9e1662e (took over RB7); I = a6c0c3e5402052e6c; WF = a95c861b3c0a6677e; M = ab4c5816c59103eda; K = a15db7bd048501e49.
- Assignments:
  - RB8: pci.fs S1-S5, pci_compat.fs, irqWaitAlloc, vectorAlloc in dev.fs, hook install (selfPid first)
  - M: M8 rt_heap.fs move, then M7a/M7b ipc port
  - RB3: Raw wrappers, stack guard, RBT rt/stubs bodies, generic ISR stubs (stubs.fs before rt.fs), adopt-on-copy hook
  - RB2: .NET division semantics (fsc-os-w2d), then NoAllocArg
  - RB6: virtio-blk device model; V owns the virtio/blk ports
- Flag-day broadcast sent to A, C, J2, J, T, W, Z; main relayed it to I and WF.
- 09:05+ queued:
  - RC.23 temp-file ratchet + OS_TRACKS (1216-090140-4096326)
  - RC.25 lint literal-only (1216-090139-4096125)
  - RC.26 negative literals (1216-090233-4131378)
- Driver tracks retyping on RC.22: A, C, T and W in selftest; J is building.

## Layer length/offset rule (main, 2026-12-16 10:3x; implemented by RC.22 + RC.30)

- Offsets within an object or buffer (`off` of kRd*/kWr*/kAdd, strides): `int<bytes>`.
- Lengths of kernel bulk operations over KPtr (kCopy, kZero, kEq, kSum64, kFlushRange, crc32*, inetSum):
  `int<bytes>`. Kernel buffers larger than 2 GB use the explicit L forms, as kAddL does for offsets:
  kAddL (int64<bytes>), kCopyL / kZeroL (int64<bytes>). One name per width, never two names for one width.
- Whole-memory quantities (region sizes, BAR sizes, kDiff results) are int64<bytes>.
- Process-level API (32-bit pointer world, isolated procs): int<bytes> only.
- Units where they apply: int<pages>, int<sectors>; plain int only inside layer bodies.
- RC.30 retyped RB5's mem.fs (kCopyB/kZeroB -> kCopyL/kZeroL; other lengths int<bytes>) and made
  addr.fs kCopy overlap-safe (memmove).

## Host-Raw parity (main's ruling, 12-16, RB6.hb.3/1216-104919-2624833)
- scripts/check_hw_abstraction.sh runs tools/hostbuild/check_raw_parity.sh. It is enforced even with --report, like the RC-HOOK ratchet.
- Every public name in os/raw.fs, in any #if branch, must also be defined in tools/hostbuild/layer/Raw.fs.
- A set that adds to raw.fs adds the host version in the same set: a body over HostMem/HostIrq/VirtualClock, or `unsupported "name"`.
- When rewriting check_hw_abstraction.sh, keep that block.

## NoAlloc under rbt (12-16)
- Fixed in rbt 11503d06 (CHANGES #56, pin set RC.33). Small [<NoAlloc>] functions were inlined into unchecked callers. They now stay out of line, so every bare [<NoAlloc>] body is checked. OS code that relied on the hole fails its check once RC.33 is in.
- putS: rt_str's string index has a throw path under rbt. RB3.12 (after RC.33) reads through str_char_unchecked so putS becomes NoAlloc. Until it lands, panic paths use hw.fs panicPutByte/panicPutHex or rt.fs packed words.
- Division in NoAlloc code: since rbt #54, `a / b` and `a % b` with a non-literal divisor can throw (DivideByZeroException, or OverflowException for MIN / -1), and the throw path allocates. NoAlloc code divides only by non-zero literals. Decimal printing uses repeated division by 10, or a literal power-of-ten table.
- `str_char_unchecked s i` (rbt #56): a UTF-16 code-unit read with no bounds check and no throw path. The caller guarantees i < length. Under fsc it is an rbt_prelude stub (RB3.12).
