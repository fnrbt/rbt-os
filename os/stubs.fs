[<AutoOpen>]
module Stubs

open RcAttrs

// ============================================================================
// OS layer v1: the native-entry contract as an API.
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
// Class 0 is unused: its word locks the bump cursor and the 63 free lists.
[<NoPreempt>]
let stubLock () =
    spinDepthDelta 1L
    while Raw.xchg64 stubArena 1L <> 0L do Raw.pause ()
[<NoPreempt>]
let stubUnlock () =
    Raw.xchg64 stubArena 0L |> ignore
    spinDepthDelta -1L

let stubFreeHead (units: int) : int64 = stubArena + int64 units * 8L

let private stubReserve (size: int<bytes>) : CodePtr =
    if stubArena = 0L then failwith "stubInstall: stubsInit not called"
    let units = (int size + 16 + stubUnit - 1) / stubUnit
    if units > 63 then failwith "stubInstall: template over 4 KiB"
    stubLock ()
    let head = stubFreeHead units
    let f = Raw.rd64 head
    let block =
        if f <> 0L then
            Raw.wr64 head (Raw.rd64 f)
            f
        else
            let b = stubArenaNext
            if b + int64 (units * stubUnit) > stubArenaEnd then
                stubUnlock ()
                failwith "stubInstall: stub arena full"
            stubArenaNext <- b + int64 (units * stubUnit)
            b
    stubUnlock ()
    Raw.wr64 block (int64 units)
    codeOf (block + 16L)

let private stubCopy (c: CodePtr) (off: int<bytes>) (template: byte[]) =
    let dst = int64 c + int64 off
    let mutable i = 0
    while i < template.Length do
        Raw.wr8 (dst + int64 i) (int template.[i])
        i <- i + 1

/// Copy executable code and patch its absolute slots before publishing it.
let stubInstall (name: string) (template: byte[]) (patches: (int<bytes> * int64) list) : CodePtr =
    let c = stubReserve (template.Length * 1<bytes>)
    stubCopy c 0<bytes> template
    let mutable ps = patches
    while not (List.isEmpty ps) do
        let (off, v) = List.head ps
        Raw.wr64 (int64 c + int64 off) v
        ps <- List.tail ps
    c

let stubPatch64 (c: CodePtr) (off: int<bytes>) (v: int64) : unit = Raw.wr64 (int64 c + int64 off) v

let stubFree (c: CodePtr) : unit =
    let block = int64 c - 16L
    let head = stubFreeHead (int (Raw.rd64 block))
    stubLock ()
    Raw.wr64 block (Raw.rd64 head)
    Raw.wr64 head block
    stubUnlock ()


// ---- shared: setup ----
// The IDT page, the kernel CS and the LAPIC EOI register belong to proc.fs's interrupt setup;
// it hands them over once (stubsInit), with the stub arena, before any stub is installed.
let mutable stubIdt = 0L
let mutable stubCs = 0
let mutable stubEoi = 0L
let mutable private stubIrqSave = 0L
let mutable private stubSignal = 0L

// Shared by all wake interrupts, including the GT fragment. RAX = counter;
// clobbers RAX and RDX only. The second entry is also called from process
// context (SysV RDI = scheduler doorbell). No managed calls or heap access.
[<Immutable>]
let private stubSignalTemplate : byte[] =
    [| 0xF0uy; 0x48uy; 0xFFuy; 0x00uy                  // lock inc qword [rax]
       0x48uy; 0x8Buy; 0x50uy; 8uy                     // mov rdx,[rax+8]
       0x48uy; 0x85uy; 0xD2uy; 0x74uy; 30uy            // no waiter
       0x51uy
       0xB8uy; 3uy; 0uy; 0uy; 0uy                     // SLEEPING
       0xB9uy; 1uy; 0uy; 0uy; 0uy                     // READY
       0xF0uy; 0x48uy; 0x0Fuy; 0xB1uy; 0x0Auy         // lock cmpxchg [rdx],rcx
       0x75uy; 11uy                                   // someone else won
       0x57uy; 0x48uy; 0x8Buy; 0x7Auy; 24uy           // push rdi; mov rdi,[rdx+24]
       0xE8uy; 3uy; 0uy; 0uy; 0uy                     // call notify
       0x5Fuy; 0x59uy; 0xC3uy
       // +44 notify. XCHG orders publication against the scheduler's
       // final check. Only the first notifier of an armed CPU owes an IPI.
       0x48uy; 0x85uy; 0xFFuy; 0x74uy; 0xFAuy         // null (polling)
       0x9Cuy; 0xFAuy                                 // pushfq; cli
       0xB8uy; 1uy; 0uy; 0uy; 0uy
       0x48uy; 0x87uy; 7uy                            // xchg [rdi],rax
       0x83uy; 0xF8uy; 2uy; 0x75uy; 38uy              // was it armed?
       0xBAuy; 0uy; 3uy; 0xE0uy; 0xFEuy               // edx = xAPIC ICR
       0xB9uy; 0x80uy; 0xF0uy; 0xFAuy; 2uy            // same budget as TLB shootdown
       0xEBuy; 6uy
       0xF3uy; 0x90uy; 0xFFuy; 0xC9uy; 0x74uy; 22uy   // pause; dec ecx; jz stuck
       0xF7uy; 2uy; 0uy; 16uy; 0uy; 0uy               // test dword [rdx],1000h
       0x75uy; 0xF2uy
       0x8Buy; 0x47uy; 8uy; 0x89uy; 0x42uy; 16uy      // destination -> ICR high
       0xC7uy; 2uy; 0xF0uy; 0x40uy; 0uy; 0uy          // fixed vector F0, assert
       0x9Duy; 0xC3uy                                 // popfq; ret
       0x0Fuy; 0x0Buy |]                              // stuck ICR: fatal, never drop
let isrSignalEntry () = stubSignal

[<NoAlloc; NoPreempt>]
let notifyIdleCpu (doorbell: KPtr) =
    Raw.callRaw1 (stubSignal + 44L) (int64 doorbell) |> ignore

[<NoAlloc; NoPreempt>]
let wakeWaiterCpu (cell: KPtr) =
    let doorbell = kRdPtr cell 24<bytes>
    if doorbell <> kptrNull then notifyIdleCpu doorbell

let private stubIoapicLockOff = 512L
// Raw 64-entry table of post-SWAPGS IRETQ RIPs (512 bytes: +520..+1031) plus
// 8-byte count at +1032. Lives in raw stubArena memory so [<NoAlloc>] rtExcEntry
// can scan it via Raw.rd64 with zero F# array bounds-check exception paths.
let private stubIretqTableOff = 520L
let private stubIretqCountOff = 1032L
let private stubIretqMax = 64L
let private stubArenaHeaderEnd = 1088L
let ioapicLock () : SpinLock = kptrOf (stubArena + stubIoapicLockOff)

let stubsInit (idtBase: KPtr) (cs: int) (lapicEoi: MmioBase) (arena: KPtr) (arenaBytes: int<bytes>) : unit =
    stubIdt <- int64 idtBase
    stubCs <- cs
    stubEoi <- int64 lapicEoi
    let a = int64 arena
    let mutable i = 0L
    while i < stubArenaHeaderEnd do
        Raw.wr64 (a + i) 0L
        i <- i + 8L
    stubArena <- a
    stubArenaNext <- a + stubArenaHeaderEnd
    stubArenaEnd <- a + int64 arenaBytes
    // PUSHFQ; POP RAX; CLI; RET. Enter through the runtime's native call ABI.
    stubIrqSave <- int64 (stubInstall "irqSave" [| 0x9Cuy; 0x58uy; 0xFAuy; 0xC3uy |] [])
    stubSignal <- int64 (stubInstall "irqSignal" stubSignalTemplate [])
    // Lock-free atomic 64-bit AND / XADD stubs for spinDepthDelta and ActiveCpuMask.
    let andStub = stubInstall "atomicAnd64" [| 0xF0uy; 0x48uy; 0x21uy; 0x37uy; 0x31uy; 0xC0uy; 0xC3uy |] []
    let xaddStub = stubInstall "atomicXadd64" [| 0x48uy; 0x89uy; 0xF0uy; 0xF0uy; 0x48uy; 0x0Fuy; 0xC1uy; 0x07uy; 0xC3uy |] []
    atomicStubsInit (int64 andStub) (int64 xaddStub)

/// Disable local IRQs before acquiring a lock shared with an ISR. Return the
/// previous interrupt-enable state; the release restores it, including nesting.
let irqSaveDisable () : bool =
    if stubIrqSave = 0L then false
    else
        let flags = Raw.callRaw1 stubIrqSave 0L
        flags &&& 0x200L <> 0L

let irqRestore (wasEnabled: bool) =
    if wasEnabled then Raw.sti ()

let private idtWriteGate (idt: int64) (vector: int<vector>) (c: CodePtr) : unit =
    let e = idt + int64 (int vector) * 16L
    let h = int64 c
    Raw.wr16 e (int (h &&& 0xFFFFL))
    Raw.wr16 (e + 2L) stubCs
    Raw.wr8 (e + 4L) 0
    Raw.wr8 (e + 5L) 0x8E
    Raw.wr16 (e + 6L) (int ((h >>> 16) &&& 0xFFFFL))
    Raw.wr32 (e + 8L) (int ((h >>> 32) &&& 0xFFFFFFFFL))
    Raw.wr32 (e + 12L) 0

/// Interrupt gate (present, DPL 0, type 0xE) for vector -> code.
let idtSetEntry (vector: int<vector>) (c: CodePtr) : unit =
    if stubIdt = 0L then failwith "idtSetEntry: stubsInit not called"
    idtWriteGate stubIdt vector c

/// Select the interrupt stack table entry for an installed IDT gate.
let idtSetIst (vector: int<vector>) (ist: int) : unit =
    Raw.wr8 (stubIdt + int64 (int vector) * 16L + 4L) ist

/// Load a CPU-local GDT and task register.
let descriptorLoadGdt (gdtr: KPtr) = Raw.lgdt (int64 gdtr)
let descriptorLoadTask (selector: int) = Raw.ltr selector

// This early entry cannot use stubInstall: the IDT and stub arena have not
// been initialized yet. The caller supplies a private executable page.
let descriptorActivateGdt (code: KPtr) (gdtr: KPtr) : unit =
    let ins = [| 0x0Fuy; 0x01uy; 0x17uy;             // lgdt [rdi]
                 0xB8uy; 0x10uy; 0uy; 0uy; 0uy;
                 0x8Euy; 0xD8uy; 0x8Euy; 0xC0uy; 0x8Euy; 0xD0uy;
                 0x31uy; 0xC0uy; 0x8Euy; 0xE0uy; 0x8Euy; 0xE8uy;
                 0x58uy; 0x6Auy; 0x08uy; 0x50uy; 0x48uy; 0xCBuy |]
    for i in 0 .. ins.Length - 1 do
        kWr8 code (i * 1<bytes>) (int ins.[i])
    Raw.callRaw1 (int64 code) (int64 gdtr) |> ignore

/// Physical address of the current top-level page table, without CR3 flags.
let addressSpaceCurrent () : PAddr = paddrOf (Raw.readCr3 () &&& 0x000FFFFFFFFFF000L)

// IRQ cell: +0 cumulative count, +8 waiter state pointer (or null).
// Mask level interrupts before publishing work to another CPU. Only transition
// SLEEPING -> READY: a competing event may already have dispatched the waiter.
// Guards CPL3 entry/exit with conditional SWAPGS so external IRQs interrupting
// Ring-3 always run with kernel IA32_GS_BASE and restore user GS before IRETQ.
[<Immutable>]
let stubWakeTemplate : byte[] =
    [| 0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x50uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +13 optional mask register
       0x48uy; 0x85uy; 0xC0uy; 0x74uy; 6uy                       // test rax,rax; jz count
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy                        // +28 mask value
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +34 counter
       0x52uy; 0x48uy; 0xBAuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // +45 shared signal entry
       0xFFuy; 0xD2uy; 0x5Auy                                    // call rdx; pop rdx
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +58 EOI
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x58uy
       0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x48uy; 0xCFuy |]

let isrWakeMaskStub (vector: int<vector>) (counter: KPtr) (reg: MmioBase) (off: int<regoff>) (value: int) : unit =
    let c = stubInstall "isrWake" stubWakeTemplate
                [ (13<bytes>, int64 reg + int64 off); (34<bytes>, int64 counter)
                  (45<bytes>, stubSignal); (58<bytes>, stubEoi) ]
    Raw.wr32 (int64 c + 28L) value
    idtSetEntry vector c

let isrWakeStub (vector: int<vector>) (counter: KPtr) : unit =
    isrWakeMaskStub vector counter (mmioOf 0L) 0<regoff> 0

// Runs entirely in the interrupted context; no heap, stack switch or F# call.
// PCIDE must be disabled on every participating CPU. Guards CPL3 SWAPGS.
[<Immutable>]
let stubGuardTlbTemplate : byte[] =
    [| 0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x50uy; 0x51uy
       0x0Fuy; 0x20uy; 0xE0uy
       0x48uy; 0x89uy; 0xC1uy
       0x48uy; 0x0Fuy; 0xBAuy; 0xF1uy; 0x07uy
       0x0Fuy; 0x22uy; 0xE1uy
       0x0Fuy; 0x22uy; 0xE0uy
       0x0Fuy; 0x20uy; 0xD8uy
       0x0Fuy; 0x22uy; 0xD8uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +37 counter
       0xF0uy; 0x48uy; 0xFFuy; 0x00uy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +51 EOI
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x59uy; 0x58uy
       0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x48uy; 0xCFuy |]

let isrGuardTlbStub (vector: int<vector>) (counter: KPtr) : unit =
    let c = stubInstall "guardTlb" stubGuardTlbTemplate
                [ (37<bytes>, int64 counter); (51<bytes>, stubEoi) ]
    idtSetEntry vector c

// IOAPIC REDTBL is accessed through an indexed MMIO window. Mask under the
// same lock as normal register accesses, saving IOREGSEL before changing it.
[<Immutable>]
let private stubIoapicMask : byte[] =
    [| 0x50uy; 0x51uy; 0x52uy; 0x56uy                            // push rax rcx rdx rsi
       0x48uy; 0xBAuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy  // +6 lock address
       0xB8uy; 1uy; 0uy; 0uy; 0uy                                // mov eax,1
       0x48uy; 0x87uy; 0x02uy                                    // xchg [rdx],rax
       0x48uy; 0x85uy; 0xC0uy; 0x74uy; 4uy                      // test rax,rax; jz locked
       0xF3uy; 0x90uy; 0xEBuy; 0xF4uy                           // pause; jmp xchg
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy  // +33 IOAPIC base
       0x8Buy; 0x31uy                                            // mov esi,[rcx] (old IOREGSEL)
       0xC7uy; 0x01uy; 0uy; 0uy; 0uy; 0uy                       // +45 select REDTBL
       0xC7uy; 0x41uy; 0x10uy; 0uy; 0uy; 0uy; 0uy               // +52 write IOWIN
       0x89uy; 0x31uy                                            // mov [rcx],esi (restore selector)
       0x48uy; 0xC7uy; 0x02uy; 0uy; 0uy; 0uy; 0uy               // mov qword [rdx],0 (release)
       0x5Euy; 0x5Auy; 0x59uy; 0x58uy |]

// The prefix captures device state or masks the source, restoring all
// registers before the common count, signal, EOI and interrupt return.
let isrWakePrefixed (code: byte[]) (counter: KPtr) =
    let prefix = code.Length * 1<bytes>
    let c = stubReserve (prefix + stubWakeTemplate.Length * 1<bytes>)
    stubCopy c 0<bytes> code
    stubCopy c prefix stubWakeTemplate
    stubPatch64 c (prefix + 34<bytes>) (int64 counter)
    stubPatch64 c (prefix + 45<bytes>) stubSignal
    stubPatch64 c (prefix + 58<bytes>) stubEoi
    c

let isrWakeIoapicStub (vector: int<vector>) (counter: KPtr) (controller: MmioBase) (lock: SpinLock) (reg: int<regoff>) (maskedValue: int) =
    let c = isrWakePrefixed stubIoapicMask counter
    stubPatch64 c 6<bytes> (int64 lock)
    stubPatch64 c 33<bytes> (int64 controller)
    Raw.wr32 (int64 c + 45L) (int reg)
    Raw.wr32 (int64 c + 52L) maskedValue
    idtSetEntry vector c

// A PCI pin can feed several independent processes. Walk the native list
// under the indexed-window lock (also serializes removal and rearm). Each
// member has its own counted wake and owes one device acknowledgement.
// Guards CPL3 entry (CS at [rsp+40] above rax,rcx,rdx,rsi) and exit (CS at [rsp+8]).
[<Immutable>]
let private stubIntxFanout : byte[] =
    [| 0xF6uy; 0x44uy; 0x24uy; 0x28uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs ([rsp+40]=CS)
       0x52uy                                                    // save lock address
       0x48uy; 0xBEuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +13 list head
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +23 signal entry
       0x48uy; 0x8Buy; 0x36uy                                    // next: mov rsi,[rsi]
       0x48uy; 0x85uy; 0xF6uy; 0x74uy; 12uy                       // test rsi,rsi; jz done
       0xC6uy; 0x46uy; 16uy; 1uy                                 // member.pending = 1
       0x48uy; 0x8Buy; 0x46uy; 8uy                               // mov rax,[rsi+8]
       0xFFuy; 0xD1uy; 0xEBuy; 0xECuy                            // call rcx; jmp next
       0x5Auy                                                    // done: pop rdx
       0x48uy; 0xC7uy; 0x02uy; 0uy; 0uy; 0uy; 0uy               // release lock
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy   // +61 EOI
       0xC7uy; 0x00uy; 0uy; 0uy; 0uy; 0uy
       0x5Euy; 0x5Auy; 0x59uy; 0x58uy
       0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs ([rsp+8]=CS)
       0x48uy; 0xCFuy |]

let isrIntxStub (vector: int<vector>) (head: KPtr) (controller: MmioBase) (reg: int) (masked: int) =
    // Replace the unlock/restore suffix of the single-source prefix.
    let off = (stubIoapicMask.Length - 11) * 1<bytes>
    let c = stubReserve (off + stubIntxFanout.Length * 1<bytes>)
    stubCopy c 0<bytes> stubIoapicMask
    stubCopy c off stubIntxFanout
    stubPatch64 c 6<bytes> (int64 (ioapicLock ()))
    stubPatch64 c 33<bytes> (int64 controller)
    Raw.wr32 (int64 c + 45L) reg
    Raw.wr32 (int64 c + 52L) masked
    stubPatch64 c (off + 13<bytes>) (int64 head)
    stubPatch64 c (off + 23<bytes>) stubSignal
    stubPatch64 c (off + 61<bytes>) stubEoi
    idtSetEntry vector c

// Preempt timer ISR prefix: looks up this CPU's curCtx at
// rtArea + 4096 + (byte [rtArea + 256 + lapicId] - 1) * 256 + 168
// and, if nonzero, sets qword [curCtx + 1568] = 1 (RuntimeContext.PreemptPending).
// Runs in interrupt context with no heap/stack switch; falls through to stubWakeTemplate.
[<Immutable>]
let private stubPreemptTimerPrefix : byte[] =
    [| 0x50uy; 0x51uy; 0x52uy; 0x48uy; 0xB8uy; 0x20uy; 0x00uy; 0xE0uy; 0xFEuy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x8Buy; 0x00uy; 0xC1uy; 0xE8uy; 0x18uy; 0x48uy; 0xB9uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0x00uy; 0x00uy; 0x0Fuy; 0xB6uy; 0x84uy; 0x01uy; 0x00uy; 0x01uy; 0x00uy; 0x00uy; 0x85uy; 0xC0uy; 0x74uy
       0x1Euy; 0xFFuy; 0xC8uy; 0x48uy; 0xC1uy; 0xE0uy; 0x08uy; 0x48uy; 0x8Buy; 0x94uy; 0x01uy; 0xA8uy; 0x10uy
       0x00uy; 0x00uy; 0x48uy; 0x85uy; 0xD2uy; 0x74uy; 0x0Buy; 0x48uy; 0xC7uy; 0x82uy; 0x20uy; 0x06uy; 0x00uy
       0x00uy; 0x01uy; 0x00uy; 0x00uy; 0x00uy; 0x5Auy; 0x59uy; 0x58uy |]

let isrPreemptTimerStub (vector: int<vector>) (counter: KPtr) (rtArea: KPtr) : unit =
    let c = isrWakePrefixed stubPreemptTimerPrefix counter
    stubPatch64 c 20<bytes> (int64 rtArea)
    idtSetEntry vector c

// ---- shared: AP entry ----
// cpuEnterCode: RDI = perCpuBlock {+0 ctx; +8 save area SP, +16 FP, +24 RBX} prepared by
// rt.startCpu. Enters that heap (R14 = heap base, R12 = its allocation pointer) and stack, and
// returns into the stack's first code.
//   mov rax, [rdi]; mov r14, CTXTOBASE; add r14, rax; mov r12, [rax];
//   mov rsp, [rdi+8]; mov rbp, [rdi+16]; mov rbx, [rdi+24]; ret
let stubCtxToHeapBase = 1584L      // rbt: R14 = ctx + RuntimeContext size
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
let callCode0 (c: CodePtr) : int64 = Raw.callRaw1 (int64 c) 0L
let callCode1 (c: CodePtr) (a: int64) : int64 = Raw.callRaw1 (int64 c) a
let callCode2 (c: CodePtr) (a: int64) (b: int64) : int64 = Raw.callRaw2 (int64 c) a b
let callCode3 (c: CodePtr) (a: int64) (b: int64) (d: int64) : int64 = Raw.callRaw3 (int64 c) a b d

// ---- shared: the F# ISR template (installed by rt.fs isrFsharp) ----
// Saves the caller-saved GPRs (the entry saves the callee-saved ones), FXSAVE into an aligned
// 512-byte area, CLD, calls the handler's entry with RDI = 0, FXRSTOR, EOI, restores, IRETQ.
// Guards CPL3 entry/exit with conditional SWAPGS.
// Patch slots: +47 entry, +63 EOI register.
let stubIsrTemplate : byte[] =
    [| 0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x50uy; 0x51uy; 0x52uy; 0x56uy; 0x57uy                     // push rax rcx rdx rsi rdi
       0x41uy; 0x50uy; 0x41uy; 0x51uy; 0x41uy; 0x52uy; 0x41uy; 0x53uy   // push r8..r11
       0x55uy; 0x48uy; 0x89uy; 0xE5uy                             // push rbp; mov rbp, rsp
       0x48uy; 0x81uy; 0xECuy; 0x00uy; 0x02uy; 0x00uy; 0x00uy     // sub rsp, 512
       0x48uy; 0x83uy; 0xE4uy; 0xF0uy                             // and rsp, -16
       0x0Fuy; 0xAEuy; 0x04uy; 0x24uy                             // fxsave [rsp]
       0xFCuy; 0x31uy; 0xFFuy                                     // cld; xor edi, edi
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy     // +47 mov rax, entry
       0xFFuy; 0xD0uy                                             // call rax
       0x0Fuy; 0xAEuy; 0x0Cuy; 0x24uy                             // fxrstor [rsp]
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy     // +63 mov rcx, eoi
       0x31uy; 0xC0uy; 0x89uy; 0x01uy                             // xor eax, eax; mov [rcx], eax
       0x48uy; 0x89uy; 0xECuy; 0x5Duy                             // mov rsp, rbp; pop rbp
       0x41uy; 0x5Buy; 0x41uy; 0x5Auy; 0x41uy; 0x59uy; 0x41uy; 0x58uy   // pop r11..r8
       0x5Fuy; 0x5Euy; 0x5Auy; 0x59uy; 0x58uy                     // pop rdi rsi rdx rcx rax
       0xF6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x74uy; 0x03uy; 0x0Fuy; 0x01uy; 0xF8uy // CPL3 swapgs
       0x48uy; 0xCFuy |]                                          // iretq

/// Install the F# ISR template for vector, calling entry (a fsharpEntry1 code pointer).
let isrEntryStub (vector: int<vector>) (entry: CodePtr) : unit =
    let c = stubInstall "isrFsharp" stubIsrTemplate [ (47<bytes>, int64 entry); (63<bytes>, stubEoi) ]
    idtSetEntry vector c

// ---- shared: CPU exception stubs (vectors 0..31) ----
/// The CPU pushes an error code for #DF(8), #TS(10), #NP(11), #SS(12), #GP(13), #PF(14),
/// #AC(17), #CP(21) and the VMM/security vectors 29, 30.
let excHasErrorCode (vector: int) : bool =
    vector = 8 || (vector >= 10 && vector <= 14) || vector = 17 || vector = 21 || vector = 29 || vector = 30
// Native exceptions save registers before touching any of them. The first CPU
// switches to the private report stack; further faults, including stop NMIs,
// park without touching the first fault's stack or report.
let mutable private excLock = kptrNull
let mutable private excStackTop = kptrNull

let excSetEmergencyStack (lock: KPtr) (stackTop: KPtr) =
    excLock <- lock
    excStackTop <- stackTop

let excClaimPanic () = kXchg64 excLock 0<bytes> 1L = 0L
let excEmergencyStackTop () = excStackTop

// Saved frame, low to high: cr3, cr2, r15..r8, rdi, rsi, rbp, rbx,
// rdx, rcx, rax, error, then the hardware RIP/CS/RFLAGS/RSP/SS frame.
let private stubExcNative : byte[] =
    [| 0x50uy; 0x51uy; 0x52uy; 0x53uy; 0x55uy; 0x56uy; 0x57uy
       0x41uy; 0x50uy; 0x41uy; 0x51uy; 0x41uy; 0x52uy; 0x41uy; 0x53uy
       0x41uy; 0x54uy; 0x41uy; 0x55uy; 0x41uy; 0x56uy; 0x41uy; 0x57uy
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // +25 lock
       0xB8uy; 1uy; 0uy; 0uy; 0uy
       0x48uy; 0x87uy; 0x01uy
       0x48uy; 0x85uy; 0xC0uy
       0x75uy; 0x2Buy
       0x0Fuy; 0x20uy; 0xD0uy; 0x50uy                         // push cr2
       0x0Fuy; 0x20uy; 0xD8uy; 0x50uy                         // push cr3
       0x48uy; 0x89uy; 0xE6uy                                  // rsi = frame
       0xBFuy; 0uy; 0uy; 0uy; 0uy                            // +58 vector
       0x48uy; 0xBCuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // +64 stack
       0x48uy; 0x83uy; 0xE4uy; 0xF0uy; 0xFCuy
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // +79 entry
       0xFFuy; 0xD0uy
       0xFAuy; 0xF4uy; 0xEBuy; 0xFDuy |]

/// Install the exception stub for vector (0..31), entering `entry` (a 2-argument F# entry:
/// vector, frame) on the creator's heap.
let excStubInstall (vector: int<vector>) (entry: CodePtr) : unit =
    let v = int vector
    let prefix = if excHasErrorCode v then [||] else [| 0x6Auy; 0uy |]
    let n = prefix.Length
    let code = Array.append prefix stubExcNative
    let c = stubInstall "exc" code
                [ ((n + 25) * 1<bytes>, int64 excLock)
                  ((n + 64) * 1<bytes>, int64 excStackTop)
                  ((n + 79) * 1<bytes>, int64 entry) ]
    Raw.wr32 (int64 c + int64 (n + 58)) v
    idtSetEntry vector c
    // Route NMI (2), #DF (8) and #MC (18) to IST1 so fatal traps never touch
    // an interrupted kernel stack or clobber [rsp-8] during exception entry.
    if v = 2 || v = 8 || v = 18 then Raw.wr8 (stubIdt + int64 v * 16L + 4L) 1


// ---- process heap #PF (ring 0) ----
// Runs on the interrupted stack. Saves the caller-saved GPRs and FXSAVE state,
// then calls table[LAPIC id] with (CR2, error code). Nonzero retries the
// faulting instruction. Zero, or a CPU without an entry, restores everything
// and enters the previous gate with the CPU's own frame.
// Patch slots: +52 table, +109 previous gate.
[<Immutable>]
let stubHeapFaultTemplate : byte[] =
    [| 0x50uy; 0x51uy; 0x52uy; 0x56uy; 0x57uy                          // push rax rcx rdx rsi rdi
       0x41uy; 0x50uy; 0x41uy; 0x51uy; 0x41uy; 0x52uy; 0x41uy; 0x53uy  // push r8..r11
       0x55uy; 0x48uy; 0x89uy; 0xE5uy                                  // push rbp; mov rbp, rsp
       0x48uy; 0x81uy; 0xECuy; 0x00uy; 0x02uy; 0x00uy; 0x00uy          // sub rsp, 512
       0x48uy; 0x83uy; 0xE4uy; 0xF0uy                                  // and rsp, -16
       0x0Fuy; 0xAEuy; 0x04uy; 0x24uy; 0xFCuy                          // fxsave [rsp]; cld
       0x0Fuy; 0x20uy; 0xD7uy                                          // mov rdi, cr2
       0x48uy; 0x8Buy; 0x75uy; 0x50uy                                  // mov rsi, [rbp+80] (error code)
       0xB8uy; 0x20uy; 0x00uy; 0xE0uy; 0xFEuy; 0x8Buy; 0x00uy          // mov eax, [0xFEE00020]
       0xC1uy; 0xE8uy; 0x18uy                                          // shr eax, 24
       0x48uy; 0xB9uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy          // +52 mov rcx, table
       0x48uy; 0x8Buy; 0x04uy; 0xC1uy                                  // mov rax, [rcx+rax*8]
       0x48uy; 0x85uy; 0xC0uy; 0x74uy; 0x02uy; 0xFFuy; 0xD0uy          // test rax, rax; jz +2; call rax
       0x0Fuy; 0xAEuy; 0x0Cuy; 0x24uy                                  // fxrstor [rsp]
       0x48uy; 0x89uy; 0xECuy; 0x48uy; 0x85uy; 0xC0uy                  // mov rsp, rbp; test rax, rax
       0x5Duy; 0x41uy; 0x5Buy; 0x41uy; 0x5Auy; 0x41uy; 0x59uy; 0x41uy; 0x58uy // pop rbp r11..r8
       0x5Fuy; 0x5Euy; 0x5Auy; 0x59uy; 0x58uy                          // pop rdi rsi rdx rcx rax
       0x74uy; 0x06uy; 0x48uy; 0x83uy; 0xC4uy; 0x08uy; 0x48uy; 0xCFuy  // jz +6; add rsp, 8; iretq
       0xFFuy; 0x25uy; 0uy; 0uy; 0uy; 0uy                              // jmp [rip+0]
       0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]                       // +109 previous gate

/// Put the heap fault stub in front of the installed #PF gate. `table` holds
/// one 2-argument F# entry (or 0) per LAPIC id.
let heapFaultStubInstall (table: KPtr) : unit =
    let e = stubIdt + 14L * 16L
    let previous =
        int64 (Raw.rd16 e) ||| (int64 (Raw.rd16 (e + 6L)) <<< 16) |||
        ((int64 (Raw.rd32 (e + 8L)) &&& 0xFFFFFFFFL) <<< 32)
    idtSetEntry 14<vector>
        (stubInstall "heapFault" stubHeapFaultTemplate [ (52<bytes>, int64 table); (109<bytes>, previous) ])

// Check whether a previously installed gate still points at this stub.
let idtHasEntry (vector: int<vector>) (code: CodePtr) =
    let e = stubIdt + int64 (int vector) * 16L
    let addr = int64 (Raw.rd16 e) ||| (int64 (Raw.rd16 (e + 6L)) <<< 16) ||| (int64 (Raw.rd32 (e + 8L)) <<< 32)
    addr = int64 code

// The boot probe owns its code and result area until cpuIdClose. No shared
// last-query register state: another caller can install its own probe.
[<Measure>] type cpuidProbe
type CpuIdProbe = int64<cpuidProbe>

[<Struct>]
type CpuIdRegs = { Eax: uint32; Ebx: uint32; Ecx: uint32; Edx: uint32 }

let private cpuIdResultOff = 32<bytes>

let private cpuIdInstall (code: CodePtr) : CpuIdProbe =
    // SysV: leaf in EDI, subleaf in ESI, result pointer in RDX. Preserve RBX
    // and move the pointer out of the registers CPUID clobbers.
    let template = [|
        0x53uy; 0x49uy; 0x89uy; 0xD0uy; 0x89uy; 0xF8uy; 0x89uy; 0xF1uy; 0x0Fuy; 0xA2uy
        0x41uy; 0x89uy; 0x00uy; 0x41uy; 0x89uy; 0x58uy; 0x04uy
        0x41uy; 0x89uy; 0x48uy; 0x08uy; 0x41uy; 0x89uy; 0x50uy; 0x0Cuy; 0x5Buy; 0xC3uy |]
    stubCopy code 0<bytes> template
    int64 code * 1L<cpuidProbe>

let cpuIdOpen () : CpuIdProbe = cpuIdInstall (stubReserve (cpuIdResultOff + 16<bytes>))

let cpuIdQuery (probe: CpuIdProbe) (leaf: uint32) (subleaf: uint32) : CpuIdRegs =
    let code = codeOf (int64 probe)
    let result = kAdd (kptrOfCode code) cpuIdResultOff
    callCode3 code (int64 leaf) (int64 subleaf) (int64 result) |> ignore
    { Eax = uint32 (kRd32 result 0<bytes>); Ebx = uint32 (kRd32 result 4<bytes>)
      Ecx = uint32 (kRd32 result 8<bytes>); Edx = uint32 (kRd32 result 12<bytes>) }

let cpuIdClose (probe: CpuIdProbe) : unit = stubFree (codeOf (int64 probe))

// CPUID.1:EDX feature bit. The code preserves RBX per the native ABI.
let cpuLeaf1Edx () : int =
    let template = [|
        0x53uy; 0xB8uy; 1uy; 0uy; 0uy; 0uy; 0x0Fuy; 0xA2uy; 0x89uy; 0xD0uy; 0x5Buy; 0xC3uy |]
    let c = stubInstall "cpuidLeaf1Edx" template []
    let r = callCode0 c
    stubFree c
    int r

// Ring-3 context (one BSP-pinned dispatch at a time). The state is a page:
// GPRs RAX..R15 at 0..120, RIP/RFLAGS/CS/SS/CR3 at 128..160,
// aligned user and host FXSAVE64 images at 176 and 688, and private host
// RSP/CR3 at 1200/1208. Both page tables must map this page and this code
// supervisor-only, as well as the host and TSS interrupt stacks.
// SYSCALL clobbers RCX/R11 architecturally (RIP/RFLAGS); all other user GPRs
// are preserved. Timer preemption saves the complete hardware frame. No F#
// entry is called on the TSS stack and no compiler closure layout is assumed.
[<Struct>]
type Ring3Gate = { Ring3Entry: CodePtr; Ring3State: KPtr }

// Generated from the x86-64 transition: entry +0 (SWAPGS before IRETQ),
// SYSCALL +149 (SWAPGS on entry), timer +278 (SWAPGS on CPL3 only).
// The timer checks the interrupted CS and tail-chains the original kernel gate
// without executing SWAPGS, keeping kernel IA32_GS_BASE intact on every core.
// The raw-call entry saves SysV callee-saved GPRs, RFLAGS, CR3 and FXSAVE64;
// both exits restore those and return 1 (SYSCALL) or 2 (timer).
let private ring3Template : byte[] =
    [| 0x9cuy; 0xfauy; 0x53uy; 0x55uy; 0x41uy; 0x54uy; 0x41uy; 0x55uy; 0x41uy; 0x56uy; 0x41uy; 0x57uy; 0x48uy; 0x89uy; 0xf8uy; 0x48uy
       0x89uy; 0xa0uy; 0xb0uy; 0x04uy; 0x00uy; 0x00uy; 0x0fuy; 0x20uy; 0xdauy; 0x48uy; 0x89uy; 0x90uy; 0xb8uy; 0x04uy; 0x00uy; 0x00uy
       0x48uy; 0x0fuy; 0xaeuy; 0x80uy; 0xb0uy; 0x02uy; 0x00uy; 0x00uy; 0x48uy; 0x0fuy; 0xaeuy; 0x88uy; 0xb0uy; 0x00uy; 0x00uy; 0x00uy
       0xffuy; 0xb0uy; 0x98uy; 0x00uy; 0x00uy; 0x00uy; 0xffuy; 0x70uy; 0x38uy; 0xffuy; 0xb0uy; 0x88uy; 0x00uy; 0x00uy; 0x00uy; 0xffuy
       0xb0uy; 0x90uy; 0x00uy; 0x00uy; 0x00uy; 0xffuy; 0xb0uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0x90uy; 0xa0uy; 0x00uy
       0x00uy; 0x00uy; 0x0fuy; 0x22uy; 0xdauy; 0x48uy; 0x8buy; 0x58uy; 0x08uy; 0x48uy; 0x8buy; 0x48uy; 0x10uy; 0x48uy; 0x8buy; 0x50uy
       0x18uy; 0x48uy; 0x8buy; 0x70uy; 0x20uy; 0x48uy; 0x8buy; 0x78uy; 0x28uy; 0x48uy; 0x8buy; 0x68uy; 0x30uy; 0x4cuy; 0x8buy; 0x40uy
       0x40uy; 0x4cuy; 0x8buy; 0x48uy; 0x48uy; 0x4cuy; 0x8buy; 0x50uy; 0x50uy; 0x4cuy; 0x8buy; 0x58uy; 0x58uy; 0x4cuy; 0x8buy; 0x60uy
       0x60uy; 0x4cuy; 0x8buy; 0x68uy; 0x68uy; 0x4cuy; 0x8buy; 0x70uy; 0x70uy; 0x4cuy; 0x8buy; 0x78uy; 0x78uy; 0x48uy; 0x8buy; 0x00uy
       0x0fuy; 0x01uy; 0xf8uy; 0x48uy; 0xcfuy; 0x0fuy; 0x01uy; 0xf8uy; 0x48uy; 0xa3uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy
       0x22uy; 0x11uy; 0x48uy; 0xb8uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy; 0x22uy; 0x11uy; 0x48uy; 0x89uy; 0x58uy; 0x08uy
       0x48uy; 0x89uy; 0x48uy; 0x10uy; 0x48uy; 0x89uy; 0x50uy; 0x18uy; 0x48uy; 0x89uy; 0x70uy; 0x20uy; 0x48uy; 0x89uy; 0x78uy; 0x28uy
       0x48uy; 0x89uy; 0x68uy; 0x30uy; 0x4cuy; 0x89uy; 0x40uy; 0x40uy; 0x4cuy; 0x89uy; 0x48uy; 0x48uy; 0x4cuy; 0x89uy; 0x50uy; 0x50uy
       0x4cuy; 0x89uy; 0x58uy; 0x58uy; 0x4cuy; 0x89uy; 0x60uy; 0x60uy; 0x4cuy; 0x89uy; 0x68uy; 0x68uy; 0x4cuy; 0x89uy; 0x70uy; 0x70uy
       0x4cuy; 0x89uy; 0x78uy; 0x78uy; 0x48uy; 0x89uy; 0x60uy; 0x38uy; 0x48uy; 0x89uy; 0x88uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy; 0x4cuy
       0x89uy; 0x98uy; 0x88uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0xc7uy; 0x80uy; 0x90uy; 0x00uy; 0x00uy; 0x00uy; 0x33uy; 0x00uy; 0x00uy
       0x00uy; 0x48uy; 0xc7uy; 0x80uy; 0x98uy; 0x00uy; 0x00uy; 0x00uy; 0x2buy; 0x00uy; 0x00uy; 0x00uy; 0xbauy; 0x01uy; 0x00uy; 0x00uy
       0x00uy; 0xe9uy; 0xb5uy; 0x00uy; 0x00uy; 0x00uy; 0xf6uy; 0x44uy; 0x24uy; 0x08uy; 0x03uy; 0x0fuy; 0x84uy; 0xd9uy; 0x00uy; 0x00uy
       0x00uy; 0x0fuy; 0x01uy; 0xf8uy; 0x48uy; 0xa3uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy; 0x22uy; 0x11uy; 0x48uy; 0xb8uy
       0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy; 0x22uy; 0x11uy; 0x48uy; 0x89uy; 0x58uy; 0x08uy; 0x48uy; 0x89uy; 0x48uy; 0x10uy
       0x48uy; 0x89uy; 0x50uy; 0x18uy; 0x48uy; 0x89uy; 0x70uy; 0x20uy; 0x48uy; 0x89uy; 0x78uy; 0x28uy; 0x48uy; 0x89uy; 0x68uy; 0x30uy
       0x4cuy; 0x89uy; 0x40uy; 0x40uy; 0x4cuy; 0x89uy; 0x48uy; 0x48uy; 0x4cuy; 0x89uy; 0x50uy; 0x50uy; 0x4cuy; 0x89uy; 0x58uy; 0x58uy
       0x4cuy; 0x89uy; 0x60uy; 0x60uy; 0x4cuy; 0x89uy; 0x68uy; 0x68uy; 0x4cuy; 0x89uy; 0x70uy; 0x70uy; 0x4cuy; 0x89uy; 0x78uy; 0x78uy
       0x48uy; 0x8buy; 0x14uy; 0x24uy; 0x48uy; 0x89uy; 0x90uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0x54uy; 0x24uy; 0x08uy
       0x48uy; 0x89uy; 0x90uy; 0x90uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0x54uy; 0x24uy; 0x10uy; 0x48uy; 0x89uy; 0x90uy; 0x88uy
       0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0x54uy; 0x24uy; 0x18uy; 0x48uy; 0x89uy; 0x50uy; 0x38uy; 0x48uy; 0x8buy; 0x54uy; 0x24uy
       0x20uy; 0x48uy; 0x89uy; 0x90uy; 0x98uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0xbauy; 0x99uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy
       0x33uy; 0x22uy; 0xf0uy; 0x48uy; 0xffuy; 0x02uy; 0x48uy; 0xbauy; 0xaauy; 0x99uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy
       0xc7uy; 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0xbauy; 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x0fuy; 0xaeuy; 0x80uy; 0xb0uy
       0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0x88uy; 0xb8uy; 0x04uy; 0x00uy; 0x00uy; 0x0fuy; 0x22uy; 0xd9uy; 0x48uy; 0x0fuy; 0xaeuy
       0x88uy; 0xb0uy; 0x02uy; 0x00uy; 0x00uy; 0x48uy; 0x8buy; 0xa0uy; 0xb0uy; 0x04uy; 0x00uy; 0x00uy; 0x89uy; 0xd0uy; 0x41uy; 0x5fuy
       0x41uy; 0x5euy; 0x41uy; 0x5duy; 0x41uy; 0x5cuy; 0x5duy; 0x5buy; 0x9duy; 0xc3uy; 0xffuy; 0x25uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
       0xbbuy; 0xaauy; 0x99uy; 0x88uy; 0x77uy; 0x66uy; 0x55uy; 0x44uy |]

/// Set an isolated process's physical page-table root, without integer pointers.
let ring3SetCr3 (state: KPtr) (root: PAddr) : unit =
    kWr64 state 160<bytes> (int64 root)

// Exception wrapper for vector v. Absolute slots: +13 gate for a CPL0
// interruption, +30 and +40 state page, last 8 bytes the exit at +459.
let private ring3ExceptionWrapper (v: int) : byte[] =
    let hasError = excHasErrorCode v
    let ripOff = if hasError then 8 else 0
    let csOff = ripOff + 8
    // Reuse the timer's CPL3 register save (before its counter and EOI).
    // Execute SWAPGS strictly on CPL3 entry so kernel GS_BASE is never touched
    // on a CPL0 exception. Always populate faultAddr (CR2 for #PF, else 0) and
    // faultError ([rsp-8] when hardware pushed an error code, else 0).
    let prefix = [|
        0xF6uy; 0x44uy; 0x24uy; byte csOff; 0x03uy
        0x75uy; 14uy
        0xFFuy; 0x25uy; 0uy; 0uy; 0uy; 0uy
        0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
        0x0Fuy; 0x01uy; 0xF8uy                              // swapgs (CPL3 only)
        0x48uy; 0x83uy; 0xC4uy; byte ripOff |]
    let suffix = [|
        0xC7uy; 0x80uy; 0xD0uy; 0x04uy; 0uy; 0uy; byte v; 0uy; 0uy; 0uy
        0xBAuy; 3uy; 0uy; 0uy; 0uy
        0xFFuy; 0x25uy; 0uy; 0uy; 0uy; 0uy
        0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    // All user registers have been saved. RAX addresses the gate state;
    // the prefix skipped any hardware error word, so it is at [rsp-8].
    let faultAddrCode =
        if v = 14 then
            [| 0x0Fuy; 0x20uy; 0xD2uy                       // mov rdx, cr2
               0x48uy; 0x89uy; 0x90uy; 0xE0uy; 0x04uy; 0uy; 0uy |]
        else
            [| 0x48uy; 0xC7uy; 0x80uy; 0xE0uy; 0x04uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let faultErrCode =
        if hasError then
            [| 0x48uy; 0x8Buy; 0x54uy; 0x24uy; 0xF8uy       // mov rdx, [rsp-8]
               0x48uy; 0x89uy; 0x90uy; 0xE8uy; 0x04uy; 0uy; 0uy |]
        else
            [| 0x48uy; 0xC7uy; 0x80uy; 0xE8uy; 0x04uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let saved = 424 - 292
    let faultLen = faultAddrCode.Length + faultErrCode.Length
    let wrapper : byte[] = Array.zeroCreate (prefix.Length + saved + faultLen + suffix.Length)
    for i = 0 to prefix.Length - 1 do wrapper.[i] <- prefix.[i]
    for i = 0 to saved - 1 do wrapper.[prefix.Length + i] <- ring3Template.[292 + i]
    for i = 0 to faultAddrCode.Length - 1 do wrapper.[prefix.Length + saved + i] <- faultAddrCode.[i]
    for i = 0 to faultErrCode.Length - 1 do wrapper.[prefix.Length + saved + faultAddrCode.Length + i] <- faultErrCode.[i]
    for i = 0 to suffix.Length - 1 do wrapper.[prefix.Length + saved + faultLen + i] <- suffix.[i]
    wrapper

// NMI, double fault and machine check keep the panic path from any CPL.
let private ring3Traps (v: int) = v < 32 && v <> 2 && v <> 8 && v <> 18

// x87 control and MXCSR architectural reset values; other bytes remain zero.
let private ring3InitFx (state: KPtr) =
    kZero (kAdd state 176<bytes>) 512<bytes>
    kWr16 state 176<bytes> 0x037F
    kWr32 state 200<bytes> 0x1F80

// Track every ring3Template's post-SWAPGS IRETQ instruction address (+147) in raw
// stubArena memory so [<NoAlloc>] CPL0 exception entry (rtExcEntry) can detect user
// GS_BASE after SWAPGS without any F# array bounds check.
let private ring3RecordIretqRip (templateBase: CodePtr) =
    if stubArena <> 0L then
        let cnt = Raw.rd64 (stubArena + stubIretqCountOff)
        if cnt >= 0L && cnt < stubIretqMax then
            Raw.wr64 (stubArena + stubIretqTableOff + cnt * 8L) (int64 templateBase + 147L)
            Raw.wr64 (stubArena + stubIretqCountOff) (cnt + 1L)

/// True if `rip` lies at the post-SWAPGS IRETQ of any installed ring-3 gate.
[<NoAlloc>]
let isRing3PostSwapgsRip (rip: int64) : bool =
    if stubArena = 0L then false
    else
        let cnt = Raw.rd64 (stubArena + stubIretqCountOff)
        let limit = if cnt > stubIretqMax then stubIretqMax else cnt
        let mutable found = false
        let mutable i = 0L
        while i < limit && not found do
            if Raw.rd64 (stubArena + stubIretqTableOff + i * 8L) = rip then found <- true
            i <- i + 1L
        found

// Program this CPU's SYSCALL MSRs for the template at c.
let private ring3SetMsrs (c: CodePtr) =
    // STAR's user base 0x23 gives CS32=0x23, SS=0x2B, CS64=0x33 on SYSRET;
    // IRETQ preserves CS=0x23 (32-bit WoW64 compat) or CS=0x33 (64-bit long mode).
    cpuWriteMsr 0xC0000081 ((0x23L <<< 48) ||| (0x08L <<< 32))
    cpuWriteMsr 0xC0000082 (int64 c + 149L)
    // Clear TF, IF, DF, NT and AC before touching kernel state on SYSCALL.
    cpuWriteMsr 0xC0000084 0x44700L
    cpuWriteMsr 0xC0000080 (cpuReadMsr 0xC0000080 ||| 1L)

/// Install once on the BSP after the normal timer gate and user GDT exist.
/// The state must be a zeroed, 16-byte aligned page, kept alive for the gate.
let ring3Install (state: KPtr) (kernelTimerCounter: KPtr) : Ring3Gate =
    let e = stubIdt + 48L * 16L
    let previous = int64 (Raw.rd16 e) ||| (int64 (Raw.rd16 (e + 6L)) <<< 16) ||| (int64 (uint32 (Raw.rd32 (e + 8L))) <<< 32)
    ring3InitFx state
    let c = stubInstall "ring3" ring3Template
                [ (154<bytes>, int64 state); (164<bytes>, int64 state)
                  (294<bytes>, int64 state); (304<bytes>, int64 state)
                  (426<bytes>, int64 kernelTimerCounter); (440<bytes>, stubEoi)
                  (512<bytes>, previous) ]
    ring3RecordIretqRip c
    idtSetEntry 48<vector> (codeOf (int64 c + 278L))
    // Exceptions from CPL3 must leave on the dispatcher's saved kernel stack,
    // before the normal exception stub takes the global panic lock. Kernel
    // exceptions, NMI, double fault and machine check retain the panic path.
    for v in 0 .. 31 do
        if ring3Traps v then
            let e = stubIdt + int64 v * 16L
            let old = int64 (Raw.rd16 e) ||| (int64 (Raw.rd16 (e + 6L)) <<< 16) ||| (int64 (uint32 (Raw.rd32 (e + 8L))) <<< 32)
            let wrapper = ring3ExceptionWrapper v
            let w = stubInstall "ring3-exception" wrapper
                        [ (13<bytes>, old); (30<bytes>, int64 state); (40<bytes>, int64 state)
                          ((wrapper.Length - 8) * 1<bytes>, int64 c + 459L) ]
            idtSetEntry (v * 1<vector>) w
    ring3SetMsrs c
    { Ring3Entry = c; Ring3State = state }

// ---- ring-3 gate private to one AP ----
// The shared IDT's ring-3 wrappers address the BSP's state page, so an AP
// needs its own IDT while user code runs. Its entry loads that IDT with
// interrupts masked and puts back the one it found before returning: all
// other kernel code on the AP runs on the shared IDT.
// Private IDT entries never copy a shared handler address. Each vector the
// ring-3 template does not take itself goes through a forwarder that reads the
// shared gate at delivery, so gates installed later are seen at once.
// State page, beyond the shared layout: +3072 private IDTR, +3088 the IDTR
// found at entry. The rest of the page from +3104 is the caller's.
let private ring3IdtrOff = 3072
let private ring3SavedIdtrOff = 3088

// Code layout: 256 16-byte forwarders, their common tail, the entry, the
// template, then one 256-byte slot per wrapped exception and the CPUID probe.
let private ring3ForwardOff = 4096
let private ring3EnterOff = 4160
let private ring3TemplateOff = 4224
let private ring3WrapperOff = 4800
let private ring3WrapperSlot = 256
let private ring3ProbeOff = ring3WrapperOff + 29 * ring3WrapperSlot
let ring3LocalCodePages = 3

// Entered with the shared IDT offset pushed above the interrupt frame.
// Replaces it with the current handler and returns into that handler with the
// frame as the CPU built it.
[<Immutable>]
let private ring3Forward : byte[] =
    [| 0x50uy; 0x52uy                                            // push rax; push rdx
       0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy    // +4 mov rax, shared IDT
       0x48uy; 0x03uy; 0x44uy; 0x24uy; 0x10uy                    // add rax, [rsp+16]
       0x0Fuy; 0xB7uy; 0x50uy; 0x06uy                            // movzx edx, word [rax+6]
       0xC1uy; 0xE2uy; 0x10uy                                    // shl edx, 16
       0x66uy; 0x8Buy; 0x10uy                                    // mov dx, [rax]
       0x8Buy; 0x40uy; 0x08uy                                    // mov eax, [rax+8]
       0x48uy; 0xC1uy; 0xE0uy; 0x20uy                            // shl rax, 32
       0x48uy; 0x09uy; 0xD0uy                                    // or rax, rdx
       0x48uy; 0x89uy; 0x44uy; 0x24uy; 0x10uy                    // mov [rsp+16], rax
       0x5Auy; 0x58uy; 0xC3uy |]                                 // pop rdx; pop rax; ret

// Same raw-call contract as the template's own entry: RDI = state, RAX = reason.
[<Immutable>]
let private ring3LocalEnter : byte[] =
    [| 0x9Cuy; 0xFAuy; 0x57uy                                    // pushfq; cli; push rdi
       0x0Fuy; 0x01uy; 0x8Fuy; 0uy; 0uy; 0uy; 0uy                // +6 sidt [rdi+saved]
       0x0Fuy; 0x01uy; 0x9Fuy; 0uy; 0uy; 0uy; 0uy                // +13 lidt [rdi+private]
       0xE8uy; 0uy; 0uy; 0uy; 0uy                                // +18 call template
       0x5Fuy                                                    // pop rdi
       0x0Fuy; 0x01uy; 0x9Fuy; 0uy; 0uy; 0uy; 0uy                // +26 lidt [rdi+saved]
       0x9Duy; 0xC3uy |]                                         // popfq; ret

/// Whether this CPU can run a private gate: FXSR, SYSCALL and NX reported, NXE
/// and OSFXSR on, x87 enabled and PCIDE off (CR3 reloads must flush).
/// Uses the probe slot of `code`, which must hold ring3LocalCodePages pages.
let ring3LocalSupported (code: KPtr) : bool =
    let probe = cpuIdInstall (codeOf (int64 code + int64 ring3ProbeOff))
    let extended =
        if (cpuIdQuery probe 0x80000000u 0u).Eax >= 0x80000001u then (cpuIdQuery probe 0x80000001u 0u).Edx
        else 0u
    (cpuIdQuery probe 1u 0u).Edx &&& 0x1000000u <> 0u &&
    extended &&& 0x100800u = 0x100800u &&
    cpuReadMsr 0xC0000080 &&& 0x800L <> 0L &&
    Raw.readCr4 () &&& ((1L <<< 17) ||| (1L <<< 9)) = (1L <<< 9) &&
    Raw.readCr0 () &&& 0xCL = 0L

/// SYSCALL target this CPU must hold for a gate made by ring3InstallLocal.
let ring3LocalSyscall (gate: Ring3Gate) : int64 =
    int64 gate.Ring3Entry - int64 ring3EnterOff + int64 ring3TemplateOff + 149L

/// Build a gate for the calling CPU only, with interrupts masked and before it
/// can run a process. `state` and `idt` are zeroed pages; `code` is
/// ring3LocalCodePages contiguous zeroed executable pages. All are supervisor-only
/// and live as long as the gate. The caller sets TSS RSP0. Writes no shared
/// memory and takes nothing from the stub arena.
let ring3InstallLocal (state: KPtr) (kernelTimerCounter: KPtr) (idt: KPtr) (code: KPtr) : Ring3Gate =
    let start = int64 code
    let at off = codeOf (start + int64 off)
    let forward v = at (v * 16)
    stubCopy (at ring3ForwardOff) 0<bytes> ring3Forward
    stubPatch64 (at ring3ForwardOff) 4<bytes> stubIdt
    for v in 0 .. 255 do
        let f = int64 (forward v)
        Raw.wr8 f 0x68                                           // push v * 16
        Raw.wr32 (f + 1L) (v * 16)
        Raw.wr8 (f + 5L) 0xE9                                    // jmp common tail
        Raw.wr32 (f + 6L) (ring3ForwardOff - (v * 16 + 10))
        idtWriteGate (int64 idt) (v * 1<vector>) (forward v)
    // NMI (2), #DF (8) and #MC (18) keep IST1 on this CPU's private IDT.
    Raw.wr8 (int64 idt + 2L * 16L + 4L) 1
    Raw.wr8 (int64 idt + 8L * 16L + 4L) 1
    Raw.wr8 (int64 idt + 18L * 16L + 4L) 1
    ring3InitFx state
    let c = at ring3TemplateOff
    stubCopy c 0<bytes> ring3Template
    ring3RecordIretqRip c
    stubPatch64 c 154<bytes> (int64 state)
    stubPatch64 c 164<bytes> (int64 state)
    stubPatch64 c 294<bytes> (int64 state)
    stubPatch64 c 304<bytes> (int64 state)
    stubPatch64 c 426<bytes> (int64 kernelTimerCounter)
    stubPatch64 c 440<bytes> stubEoi
    // CPL0 interruptions reach the shared gate, whose own CPL0 path is the
    // kernel handler.
    stubPatch64 c 512<bytes> (int64 (forward 48))
    idtWriteGate (int64 idt) 48<vector> (codeOf (int64 c + 278L))
    let mutable slot = ring3WrapperOff
    for v in 0 .. 31 do
        if ring3Traps v then
            let wrapper = ring3ExceptionWrapper v
            let w = at slot
            stubCopy w 0<bytes> wrapper
            stubPatch64 w 13<bytes> (int64 (forward v))
            stubPatch64 w 30<bytes> (int64 state)
            stubPatch64 w 40<bytes> (int64 state)
            stubPatch64 w ((wrapper.Length - 8) * 1<bytes>) (int64 c + 459L)
            idtWriteGate (int64 idt) (v * 1<vector>) w
            slot <- slot + ring3WrapperSlot
    kWr16 state (ring3IdtrOff * 1<bytes>) (256 * 16 - 1)
    kWrPtr state ((ring3IdtrOff + 2) * 1<bytes>) idt
    let enter = at ring3EnterOff
    stubCopy enter 0<bytes> ring3LocalEnter
    Raw.wr32 (int64 enter + 6L) ring3SavedIdtrOff
    Raw.wr32 (int64 enter + 13L) ring3IdtrOff
    Raw.wr32 (int64 enter + 18L) (ring3TemplateOff - (ring3EnterOff + 22))
    Raw.wr32 (int64 enter + 26L) ring3SavedIdtrOff
    ring3SetMsrs c
    { Ring3Entry = enter; Ring3State = state }

/// Returns on SYSCALL or timer; no managed code executes in the ring-0 entry.
let ring3Dispatch (gate: Ring3Gate) : int =
    int (callCode1 gate.Ring3Entry (int64 gate.Ring3State))
