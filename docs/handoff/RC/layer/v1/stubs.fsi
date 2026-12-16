// 2026-12-16 (RB3.3): stubs.fs compiles right after hw.fs (before page/dev/rt). It keeps the stub TEMPLATES
// (isrEntryStub vector entry, generic wake/mask ISR stubs) and receives its arena at boot:
val stubsInit : idtBase: KPtr -> cs: int -> lapicEoi: MmioBase -> arena: KPtr -> arenaBytes: int<bytes> -> unit  // called by proc.fs idtInit
// fsharpEntry1/fsharpEntry2/fsharpEntryFree and isrFsharp MOVED to rt.fsi (they need the root table).
/// stubs.fs: the native-entry contract as an API. Machine code stays as byte templates in the files that own it
/// (vmx, usermode, crypto self-tests, ISR wake stubs), but installing and entering it goes only through here.
/// The contract (RC.md 9.2, RB3): which registers a stub may clobber, how F# is entered from a stub (entry
/// trampoline + closure handle), stack alignment, and where the runtime context lives, is known ONLY to this
/// file and rt.fs. Owner: RB3.
[<AutoOpen>]
module Stubs
[<Measure>] type code
type CodePtr = int64<code>
/// Copy a byte template into executable kernel memory; patch 64-bit slots (offset, value) before publishing.
/// Templates must not contain RIP-relative references. (RB3)
val stubInstall : name: string -> template: byte[] -> patches: (int<bytes> * int64) list -> CodePtr
val stubFree : CodePtr -> unit
val stubPatch64 : CodePtr -> int<bytes> -> int64 -> unit
/// Native entry contract (RB3): SysV; args RDI, RSI; result RAX; DF cleared; XMM clobbered; f runs on its
/// creator's heap and is pinned in a root slot; an uncaught throw returns 0. If the entry can interrupt or re-enter
/// its own heap, f must be [<NoAlloc>] and must not throw. Replaces hand-built fake closures.
// callCode*: the callee must not re-enter the calling heap (RB3)
val callCode0 : CodePtr -> int64
val callCode1 : CodePtr -> int64 -> int64
val callCode2 : CodePtr -> int64 -> int64 -> int64
val callCode3 : CodePtr -> int64 -> int64 -> int64 -> int64
/// AP entry (RB3): the trampoline jumps here with the perCpu {ctx, save}; rt.startCpu does the heap copy on the BSP
/// first, then releases the AP into its entry.
val cpuEnterCode : unit -> CodePtr
// ---- interrupts ----
/// Layer-internal (drivers use rt.fs irqWaitAlloc): ISR that sets a WaitFlag, wakes the waiter, sends EOI.
val isrWakeStub : vector: int<vector> -> flag: KPtr -> unit
/// Same, plus one 32-bit MMIO write before EOI (INTx mask, e.g. rtl8125 IMR) (N2)
val isrWakeMaskStub : vector: int<vector> -> flag: KPtr -> reg: MmioBase -> off: int<regoff> -> value: int -> unit
/// CPU exceptions 0..31 (RB2 finding 2026-12-16; owner RB3): saves the faulting R14 before anything else,
/// calls the rt exception entry with (vector, error code, frame pointer, faulting R14); never EOIs, never
/// returns to the faulting instruction. Distinct from the IRQ template (which EOIs and IRETQs).
val excStubsInstall : unit -> unit
/// ISR that runs an F# handler: stub saves GPRs, FXSAVE, CLD, aligns, calls, EOI, IRETQ. Handler must be a NAMED
/// [<NoAlloc>] function (not a lambda) so the AOT check covers it (RB3; RB2 adds the front-end check).
val idtSetEntry : vector: int<vector> -> CodePtr -> unit             // (T)
