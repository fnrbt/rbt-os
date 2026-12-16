/// rt.fs: the ONLY OS file that knows the compiler/runtime: object layout, the per-proc context, heap windows,
/// the collector, cleaners, closures and the process switch. Two implementations while both compilers exist
/// (#if RBT: rbt native-host runtime, RB3; else fsc layout, RB7). base/proc/ipc/ap and every driver call these
/// plain F# functions and never touch layout, ctx offsets or registers. Owners: RB3 + RB7.
[<AutoOpen>]
module Rt
// ---- processes and heaps ----
// Pid, BufH, MsgH, RingH: handle types from addr.fs (int<pid> etc.)
type ProcEntry = unit -> unit
/// Whole heap window: 4 KiB header + Cleaners*24 + Roots*8 + two semispaces (RB2, RB3). Default 64 / 16.
[<Struct>] type HeapSize = { WindowBytes: int64<bytes>; Cleaners: int; Roots: int }
val heapSize : int64<bytes> -> HeapSize
/// Create a native proc with its own GC heap and stack. cpu = affinity (-1 any). `entry` is [<HeapEntry>]: it
/// and everything it reaches (restricted to its module slot set, RB6 64398a91) are COPIED into the child heap;
/// returns Pid 0 when the copy does not fit. spawnWith copies the single closure `fun () -> entry root`.
/// Window and stack come from page.fs, so rt.fs compiles after page.fs.
val spawnProc : name: string -> cpu: int -> HeapSize -> stackBytes: int64<bytes> -> [<HeapEntry>] entry: ProcEntry -> Pid
val spawnWith<'R> : name: string -> cpu: int -> HeapSize -> stackBytes: int64<bytes> -> root: 'R -> [<HeapEntry>] entry: ('R -> unit) -> Pid
val selfPid : unit -> Pid
val yieldProc : unit -> unit
val exitProc : unit -> 'a
/// Scheduler switches (RB7): from a CPU's idle save area (not a proc) to a proc, and back.
/// Scheduler path is [<NoAlloc>]: under rbt a switch changes the current heap (RB3).
val switchFromIdle : cpu: int -> Pid -> unit
val switchToIdle : unit -> unit
/// Bring up an AP's own heap and run its [<HeapEntry>] entry there (ap.fs never touches heap windows) (RB3, RB7)
val startCpu : cpu: int -> HeapSize -> [<HeapEntry>] entry: ProcEntry -> unit
/// Ring-3 proc: kernel side is a proc with heap + save area; ring-3 entry stubs stay in usermode/stubs.
val spawnIsolated : name: string -> userPml4: PAddr -> entryVa: int64 -> userStackVa: int64 -> Pid
// ---- per-CPU ----
// ---- exceptions (RB2 finding 2026-12-16; owner RB3) ----
/// The proc whose heap context is `ctx` (the faulting R14 an exception stub saved); 0 when none (kernel/unknown). Only rt
/// knows the ctx layout; callers never subtract offsets themselves.
val procOfContext : ctx: int64 -> Pid
/// Exception entry: native proc -> panic naming vector, RIP and proc; isolated proc -> kill it, reschedule.
val onCpuException : vector: int -> err: int64 -> frame: KPtr -> ctx: int64 -> unit
val cpuIndex : unit -> int                               // LAPIC id mapped to 0..n-1
val cpuApicId : cpu: int -> int                          // inverse of cpuIndex; for hw.fsi msiProgram/msixProgram (RB8.vec)
val perCpuBlock : int -> KPtr                            // kStaticBlock-backed; view with a RawOverlay record
// ---- GC ----
[<Struct>] type GcStats = { Collections: int; LiveBytes: int64<bytes>; SemispaceBytes: int64<bytes>; UsedBytes: int64<bytes>; CleanersLive: int; CleanersFired: int }
val gcCollect : unit -> unit                             // includes the cleaner pass (fired cookies are drained)
val gcStats : unit -> GcStats
val gcSafePoint : unit -> unit                           // collect if the policy says so (ipc gcIdleCollect, M2)
val gcPolicy : threshold: int64<bytes> -> unit
/// Off-heap bytes a cleaner-held object pins (a buf's pages): + when taken, - by its release. Counts toward the
/// gcSafePoint threshold so a small heap holding big bufs still collects (RB3, M).
val gcPressureAdd : int64<bytes> -> unit
/// Every live cleaner in the system (all proc heaps), for leak checks and buf stats; GcStats.CleanersLive is this
/// heap's own. A statistic: no lock (RB3, M).
val gcCleanersLiveAll : unit -> int
/// Strong roots that survive collections without a reference from the stack. Typed handles, allocated so OS code
/// and fsharpEntry never collide (RB3, RB7).
[<Struct>] type RootSlot<'a> = { Index: int }
val rootAlloc<'a> : unit -> RootSlot<'a>
val rootFree : RootSlot<'a> -> unit
val rootSet : RootSlot<'a> -> 'a -> unit
val rootGet : RootSlot<'a> -> 'a
// ---- cleaners (release out-of-heap resources when a heap object dies) ----
// Cookie-based (runtime model): nothing runs inside the GC; the collector records (kind, 48-bit token) for each
// dead owner. A proc registers each release function ONCE as a kind; gcCollect / cleanersDrain then call
// kind.f token for every fired cookie. (RB2 cookies + RB3 kinds)
[<Struct>] type CleanerKind = { Kind: int }
val cleanerKind : (int64 -> unit) -> CleanerKind
/// As cleanerKind, plus adopt: when spawn's graph copy copies a cleaner-owned object into a child, adopt token childPid
/// runs in the PARENT before the child first runs; the kind table is copied to the child at the same indices (RB3, M).
val cleanerKindWithAdopt : (int64 -> unit) -> (int64 -> Pid -> unit) -> CleanerKind
val cleanerAdd : owner: 'a -> CleanerKind -> token: int64 -> bool   // false when the table is full
val cleanersDrain : unit -> int                          // run fired cookies now; returns count
// ---- per-proc OS block (scheduler state, mailbox, namespaces); layout is the OS's own RawOverlay record ----
val procBlock : unit -> KPtr
val procBlockOf : Pid -> KPtr
val procBlockBytes : int<bytes>
// ---- strings and arrays (runtime API only; no header pokes) (RB5) ----
val strByteLen : string -> int<bytes>                   // UTF-8 length
val strByteAt : string -> int -> int                    // byte i of the UTF-8 encoding (exact for ASCII fast path)
val strCopyBytes : string -> dst: KPtr -> max: int<bytes> -> int<bytes>   // UTF-8 encode; returns bytes written
val strFromBytes : KPtr -> int<bytes> -> string         // ALLOCATES: UTF-8 decode into the current heap
val bytesCopyIn : byte[] -> dst: KPtr -> unit           // managed array -> raw memory
val bytesCopyOut : KPtr -> int<bytes> -> byte[]
// ---- console (base.fs implements; listed here as the layer API) (RB2) ----
val putc : int -> unit
val putS : string -> unit
val putd : int -> unit
val putdL : int64 -> unit
val putx : int64 -> unit
val putx32 : int -> unit
val putxL : int64 -> unit
val putKPtr : KPtr -> unit   // and putPAddr, putMmio, putDma, putBytes, putUs (per unit; no overloads) (V)
val nl : unit -> unit
val putFlush : unit -> unit
// ---- IRQ waits (the flag layout is the runtime's; drivers never see it) (V) ----
[<Struct>] type IrqWait = { Vector: int<vector>; Flag: KPtr }
val irqWaitAlloc : unit -> IrqWait                       // vectorAlloc + flag + isrWakeStub in one call
val irqWaitMask : IrqWait -> reg: MmioBase -> off: int<regoff> -> value: int -> unit  // INTx mask write in the stub
val irqWaitCount : IrqWait -> int                        // lost-interrupt watchdogs
// CML: `sync : Event<'a> -> 'a` with proc-local DU wraps works under rbt. Across procs (channels) payloads are
// unmanaged only (scalars, handles, tags); ISRs tags only. syncUs/syncUntil return 'a voption (None = timeout) (RB3).
// CML (Event, WaitIrq of IrqWait, syncUs, syncUntil) stays in ipc.fs: it is OS logic, compiled for real in the
// host build. syncUs/syncUntil move from addr_k.fs to ipc.fs (after rt.fs), RB6 review.
// ---- boot ----
[<Struct>] type BootInfo = { MemMapK: KPtr; MemMapCount: int; MemDescBytes: int<bytes>; HeapWindow: PAddr; HeapWindowBytes: int64<bytes>; ImageBase: PAddr; ImageBytes: int64<bytes>; BootStackLo: PAddr; BootStackHi: PAddr; GopFb: PAddr; GopStride: int<bytes>; GopW: int<px>; GopH: int<px>; Rsdp: PAddr; CpuCount: int }
val bootInfo : unit -> BootInfo
/// UEFI memory map, one descriptor at a time (no runtime/ctx knowledge in callers) (J, page/pci/ap/gpu_main)
[<Struct>] type MemDesc = { Type: int; Phys: PAddr; Pages: int64; Attr: int64 }
val bootMemDescCount : unit -> int
val bootMemDesc : int -> MemDesc

// ---- native entries (moved from stubs.fsi, RB3.3; [<NoAllocArg>] = RB2 fsc-os bf0ec15f) ----
val fsharpEntry1 : name: string -> [<NoAllocArg>] f: (int64 -> int64) -> CodePtr
val fsharpEntry2 : name: string -> [<NoAllocArg>] f: (int64 -> int64 -> int64) -> CodePtr     // SYSCALL stub
val fsharpEntryFree : CodePtr -> unit
val isrFsharp : vector: int<vector> -> [<NoAllocArg>] handler: (unit -> unit) -> unit
