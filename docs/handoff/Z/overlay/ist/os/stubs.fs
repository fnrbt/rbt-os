[<AutoOpen>]
module Stubs

// ============================================================================
// OS layer v1: the native-entry contract as an API (track RB3; fsc bodies RB8).
// Interface: docs/handoff/RC/layer/v1/stubs.fsi. Machine code stays as byte
// templates in the files that own it, but installing and entering it goes only
// through here. The contract (RC.md 9.2): which registers a stub may clobber,
// how F# is entered from a stub (thunk + closure root), stack alignment, and
// where the runtime context lives, is known ONLY to this file and rt.fs.
//
// Entry contract (rt.fs fsharpEntry1/2): SysV; args RDI, RSI; result RAX; DF must be
// clear; XMM clobbered; f runs on its creator's heap, pinned in a root slot; an
// uncaught throw returns 0. If the entry can interrupt or re-enter its own heap,
// f must be [<NoAlloc>] and must not throw.
// ============================================================================

[<Measure>] type code
type CodePtr = int64<code>

let codeOf (raw: int64) : CodePtr = raw * 1L<code>
let kptrOfCode (c: CodePtr) : KPtr = kptrOf (int64 c)

// ---- shared: executable stub memory ----
// stubs.fs compiles before page.fs and rt.fs (rt.fs's irqWaitAlloc installs wake stubs), so the
// stub arena is handed over by stubsInit (identity-mapped executable kernel pages). Blocks are
// 64-byte units with a 16-byte header (size); stubFree returns a block to its size class.
let stubUnit = 64
let mutable stubArena = 0L
let mutable stubArenaEnd = 0L
let mutable stubArenaNext = 0L
// free-list heads: the arena's first 512 bytes (64 classes: 64 B .. 4 KiB)

let stubFreeHead (units: int) : int64 = stubArena + int64 units * 8L

/// Copy a byte template into executable kernel memory and patch 64-bit slots (offset, value)
/// before publishing. Templates must not contain RIP-relative references.
let stubInstall (name: string) (template: byte[]) (patches: (int<bytes> * int64) list) : CodePtr =
    if stubArena = 0L then failwith "stubInstall: stubsInit not called"
    let units = (template.Length + 16 + stubUnit - 1) / stubUnit
    if units > 63 then failwith "stubInstall: template over 4 KiB"
    let head = stubFreeHead units
    let f = Raw.rd64 head
    let block =
        if f <> 0L then
            Raw.wr64 head (Raw.rd64 f)
            f
        else
            let b = stubArenaNext
            if b + int64 (units * stubUnit) > stubArenaEnd then failwith "stubInstall: stub arena full"
            stubArenaNext <- b + int64 (units * stubUnit)
            b
    Raw.wr64 block (int64 units)
    let c = block + 16L
    let n = template.Length
    let mutable i = 0
    while i < n do
        Raw.wr8 (c + int64 i) (int template.[i])
        i <- i + 1
    let mutable ps = patches
    while not (List.isEmpty ps) do
        let (off, v) = List.head ps
        Raw.wr64 (c + int64 off) v
        ps <- List.tail ps
    codeOf c

let stubPatch64 (c: CodePtr) (off: int<bytes>) (v: int64) : unit = Raw.wr64 (int64 c + int64 off) v

let stubFree (c: CodePtr) : unit =
    let block = int64 c - 16L
    let head = stubFreeHead (int (Raw.rd64 block))
    Raw.wr64 block (Raw.rd64 head)
    Raw.wr64 head block

// ---- shared: setup ----
// The IDT page, the kernel CS and the LAPIC EOI register belong to proc.fs's interrupt setup;
// it hands them over once (stubsInit), with the stub arena, before any stub is installed.
let mutable stubIdt = 0L
let mutable stubCs = 0
let mutable stubEoi = 0L

let stubsInit (idtBase: KPtr) (cs: int) (lapicEoi: MmioBase) (arena: KPtr) (arenaBytes: int<bytes>) : unit =
    stubIdt <- int64 idtBase
    stubCs <- cs
    stubEoi <- int64 lapicEoi
    let a = int64 arena
    let mutable i = 0L
    while i < 512L do
        Raw.wr64 (a + i) 0L
        i <- i + 8L
    stubArena <- a
    stubArenaNext <- a + 512L
    stubArenaEnd <- a + int64 arenaBytes

/// Interrupt gate (present, DPL 0, type 0xE) for vector -> code.
let idtSetEntry (vector: int<vector>) (c: CodePtr) : unit =
    if stubIdt = 0L then failwith "idtSetEntry: stubsInit not called"
    let e = stubIdt + int64 (int vector) * 16L
    let h = int64 c
    Raw.wr16 e (int (h &&& 0xFFFFL))
    Raw.wr16 (e + 2L) stubCs
    Raw.wr8 (e + 4L) 0
    Raw.wr8 (e + 5L) 0x8E
    Raw.wr16 (e + 6L) (int ((h >>> 16) &&& 0xFFFFL))
    Raw.wr32 (e + 8L) (int ((h >>> 32) &&& 0xFFFFFFFFL))
    Raw.wr32 (e + 12L) 0

// ---- shared: wake ISRs (no F#, no allocation; only RAX is used, saved) ----
// isrWakeStub:      push rax; mov rax, counter; lock inc qword [rax];
//                   mov rax, eoi; mov dword [rax], 0; pop rax; iretq
// isrWakeMaskStub:  the same with mov rax, reg+off; mov dword [rax], value before the EOI.
let stubWakeTemplate : byte[] =
    [| 0x50uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +3 counter
       0xF0uy; 0x48uy; 0xFFuy; 0x00uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +17 eoi
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x58uy; 0x48uy; 0xCFuy |]
let stubWakeMaskTemplate : byte[] =
    [| 0x50uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +3 counter
       0xF0uy; 0x48uy; 0xFFuy; 0x00uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +17 register
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy                          // +27 imm32 value
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +33 eoi
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x58uy; 0x48uy; 0xCFuy |]

/// ISR for vector: counter += 1 (64-bit, atomic), LAPIC EOI. The waiter compares counts.
let isrWakeStub (vector: int<vector>) (counter: KPtr) : unit =
    let c = stubInstall "isrWake" stubWakeTemplate [ (3<bytes>, int64 counter); (17<bytes>, stubEoi) ]
    idtSetEntry vector c

/// Same, plus one 32-bit MMIO write reg+off <- value before the EOI (INTx mask).
let isrWakeMaskStub (vector: int<vector>) (counter: KPtr) (reg: MmioBase) (off: int<regoff>) (value: int) : unit =
    let c = stubInstall "isrWakeMask" stubWakeMaskTemplate
                [ (3<bytes>, int64 counter); (17<bytes>, int64 reg + int64 off); (33<bytes>, stubEoi) ]
    Raw.wr32 (int64 c + 27L) value
    idtSetEntry vector c

// isrTlbFlushStub (track Z, the page layer's TLB shootdown): flush this CPU's whole TLB,
// global entries included, then count the ack and EOI. Branch-free: clearing CR4.PGE and
// restoring it flushes everything when PGE was set (a no-op write when it was clear), and the
// CR3 reload flushes the non-global entries in either case. Uses RAX and RCX (saved).
//   push rax; push rcx; mov rax, cr4; mov rcx, rax; btr rcx, 7; mov cr4, rcx; mov cr4, rax;
//   mov rax, cr3; mov cr3, rax; mov rax, counter; lock inc qword [rax];
//   mov rax, eoi; mov dword [rax], 0; pop rcx; pop rax; iretq
let stubTlbFlushTemplate : byte[] =
    [| 0x50uy; 0x51uy
       0x0Fuy; 0x20uy; 0xE0uy                                        // mov rax, cr4
       0x48uy; 0x89uy; 0xC1uy                                        // mov rcx, rax
       0x48uy; 0x0Fuy; 0xBAuy; 0xF1uy; 0x07uy                        // btr rcx, 7 (PGE)
       0x0Fuy; 0x22uy; 0xE1uy                                        // mov cr4, rcx
       0x0Fuy; 0x22uy; 0xE0uy                                        // mov cr4, rax
       0x0Fuy; 0x20uy; 0xD8uy                                        // mov rax, cr3
       0x0Fuy; 0x22uy; 0xD8uy                                        // mov cr3, rax
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +27 counter
       0xF0uy; 0x48uy; 0xFFuy; 0x00uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy      // +41 eoi
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x59uy; 0x58uy; 0x48uy; 0xCFuy |]

/// ISR for vector: full local TLB flush (PGE toggle + CR3 reload), counter += 1 (atomic), EOI.
let isrTlbFlushStub (vector: int<vector>) (counter: KPtr) : unit =
    let c = stubInstall "isrTlbFlush" stubTlbFlushTemplate [ (27<bytes>, int64 counter); (41<bytes>, stubEoi) ]
    idtSetEntry vector c

// ---- interrupt stack table (track Z) ----
// Fatal CPU exceptions run on per-CPU IST stacks (each with an unmapped guard page below, set up by
// the TSS owner) so a blown kernel or proc stack still reaches the panic instead of #DF -> triple fault:
//   IST1: #DF (8), NMI (2), #MC (18)     IST2: #PF (14)     IST3: reserved (#SS)
// Every installer of exception gates (usermode.fs today, rt.fs excStubsInstall) calls excIstApply after.
/// Gate byte 4: run `vector` on IST stack `ist` (1..7; 0 = the interrupted stack).
let idtSetIst (vector: int<vector>) (ist: int) : unit =
    if stubIdt = 0L then failwith "idtSetIst: stubsInit not called"
    Raw.wr8 (stubIdt + int64 (int vector) * 16L + 4L) (ist &&& 7)
/// 64-bit TSS: IST n's stack top lives at +0x24 + 8*(n-1).
let tssSetIst (tss: KPtr) (ist: int) (top: KPtr) : unit =
    Raw.wr64 (int64 tss + 28L + 8L * int64 (ist &&& 7)) (int64 top)
/// The fatal-exception IST assignment above (the gates must already be installed).
let excIstApply () : unit =
    idtSetIst 8<vector> 1
    idtSetIst 2<vector> 1
    idtSetIst 18<vector> 1
    idtSetIst 14<vector> 2

// ---- shared: AP entry ----
// cpuEnterCode: RDI = perCpuBlock {+0 ctx; +8 save area SP, +16 FP, +24 RBX} prepared by
// rt.startCpu. Enters that heap (R14 = heap base, R12 = its allocation pointer) and stack, and
// returns into the stack's first code.
//   mov rax, [rdi]; mov r14, CTXTOBASE; add r14, rax; mov r12, [rax];
//   mov rsp, [rdi+8]; mov rbp, [rdi+16]; mov rbx, [rdi+24]; ret
#if RBT
let stubCtxToHeapBase = 1568L      // rbt: R14 = ctx + RuntimeContext size
#else
let stubCtxToHeapBase = 0L         // fsc: R14 = the context itself
#endif
let stubEnterTemplate : byte[] =
    [| 0x48uy; 0x8Buy; 0x07uy                                       // mov rax, [rdi]
       0x49uy; 0xBEuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy       // +5 mov r14, imm64
       0x49uy; 0x01uy; 0xC6uy                                       // add r14, rax
       0x4Cuy; 0x8Buy; 0x20uy                                       // mov r12, [rax]
       0x48uy; 0x8Buy; 0x67uy; 0x08uy                               // mov rsp, [rdi+8]
       0x48uy; 0x8Buy; 0x6Fuy; 0x10uy                               // mov rbp, [rdi+16]
       0x48uy; 0x8Buy; 0x5Fuy; 0x18uy                               // mov rbx, [rdi+24]
       0xC3uy |]                                                    // ret
let mutable stubEnterCode = 0L
let cpuEnterCode () : CodePtr =
    if stubEnterCode = 0L then
        stubEnterCode <- int64 (stubInstall "cpuEnter" stubEnterTemplate [ (5<bytes>, stubCtxToHeapBase) ])
    codeOf stubEnterCode

// ============================================================================
// raw calls (the callee must not re-enter the calling heap). fsharpEntry1/2/Free and isrFsharp
// need the root table, so they live in rt.fs (stubs.fs compiles before it).
// ============================================================================
#if RBT
let callCode0 (c: CodePtr) : int64 = Raw.callRaw1 (int64 c) 0L
let callCode1 (c: CodePtr) (a: int64) : int64 = Raw.callRaw1 (int64 c) a
let callCode2 (c: CodePtr) (a: int64) (b: int64) : int64 = Raw.callRaw2 (int64 c) a b
let callCode3 (c: CodePtr) (a: int64) (b: int64) (d: int64) : int64 = Raw.callRaw3 (int64 c) a b d
#else
let callCode0 (c: CodePtr) : int64 = failwith "RB8: stubs callCode0 (fsc)"
let callCode1 (c: CodePtr) (a: int64) : int64 = failwith "RB8: stubs callCode1 (fsc)"
let callCode2 (c: CodePtr) (a: int64) (b: int64) : int64 = failwith "RB8: stubs callCode2 (fsc)"
let callCode3 (c: CodePtr) (a: int64) (b: int64) (d: int64) : int64 = failwith "RB8: stubs callCode3 (fsc)"
#endif

// ---- shared: the F# ISR template (installed by rt.fs isrFsharp) ----
// Saves the caller-saved GPRs (the entry saves the callee-saved ones), FXSAVE into an aligned
// 512-byte area, CLD, calls the handler's entry with RDI = 0, FXRSTOR, EOI, restores, IRETQ.
// Patch slots: +37 entry, +53 EOI register.
let stubIsrTemplate : byte[] =
    [| 0x50uy; 0x51uy; 0x52uy; 0x56uy; 0x57uy                     // push rax rcx rdx rsi rdi
       0x41uy; 0x50uy; 0x41uy; 0x51uy; 0x41uy; 0x52uy; 0x41uy; 0x53uy   // push r8..r11
       0x55uy; 0x48uy; 0x89uy; 0xE5uy                             // push rbp; mov rbp, rsp
       0x48uy; 0x81uy; 0xECuy; 0x00uy; 0x02uy; 0x00uy; 0x00uy     // sub rsp, 512
       0x48uy; 0x83uy; 0xE4uy; 0xF0uy                             // and rsp, -16
       0x0Fuy; 0xAEuy; 0x04uy; 0x24uy                             // fxsave [rsp]
       0xFCuy; 0x31uy; 0xFFuy                                     // cld; xor edi, edi
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy     // +37 mov rax, entry
       0xFFuy; 0xD0uy                                             // call rax
       0x0Fuy; 0xAEuy; 0x0Cuy; 0x24uy                             // fxrstor [rsp]
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy     // +53 mov rcx, eoi
       0x31uy; 0xC0uy; 0x89uy; 0x01uy                             // xor eax, eax; mov [rcx], eax
       0x48uy; 0x89uy; 0xECuy; 0x5Duy                             // mov rsp, rbp; pop rbp
       0x41uy; 0x5Buy; 0x41uy; 0x5Auy; 0x41uy; 0x59uy; 0x41uy; 0x58uy   // pop r11..r8
       0x5Fuy; 0x5Euy; 0x5Auy; 0x59uy; 0x58uy                     // pop rdi rsi rdx rcx rax
       0x48uy; 0xCFuy |]                                          // iretq

/// Install the F# ISR template for vector, calling entry (a fsharpEntry1 code pointer).
let isrEntryStub (vector: int<vector>) (entry: CodePtr) : unit =
    let c = stubInstall "isrFsharp" stubIsrTemplate [ (37<bytes>, int64 entry); (53<bytes>, stubEoi) ]
    idtSetEntry vector c
