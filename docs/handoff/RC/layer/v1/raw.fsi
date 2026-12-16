/// raw.fs: module Raw, NOT AutoOpen. Every compiler intrinsic that touches raw memory, ports, the TSC, control
/// registers, the runtime context or machine code is re-exported here and ONLY here. Only layer files (README
/// allowlist) may `open Raw`; scripts/check_hw_abstraction.sh fails any other open or qualified `Raw.` use.
/// At the flip, rbt_prelude.fs exposes these intrinsics only inside Raw, so nothing else can even name them.
module Raw
val rd8 : int64 -> int
val rd16 : int64 -> int
val rd32 : int64 -> int
val rd64 : int64 -> int64
val wr8 : int64 -> int -> unit
val wr16 : int64 -> int -> unit
val wr32 : int64 -> int -> unit
val wr64 : int64 -> int64 -> unit
// Address-space conversions: identity/offsets on target; DISTINCT bases in the host build so kva/phys/dma mix-ups
// fail tests. addr.fs converts ONLY through these (RB6).
val physToKva : int64 -> int64
val kvaToPhys : int64 -> int64
val physToDma : int64 -> int64
val mmioMap : int64 -> int64 -> int64                   // phys, size -> mapped VA
// Overlay views (RB6): mem.fs/hw.fs build overlay/overlayAt/overlayStride/mmioStruct on these two only.
val structAt<'T> : int64 -> 'T                          // rbt/fsc: struct_at intrinsic; host: generated class ctor
val overlaySizeOf<'T> : unit -> int                     // overlay_size_of: end of last field/container, NO tail padding (K + RB7)
val xchg64 : int64 -> int64 -> int64
val cmpxchg64 : int64 -> int64 -> int64 -> int64
val in8 : int -> int
val in16 : int -> int
val in32 : int -> int
val out8 : int -> int -> unit
val out16 : int -> int -> unit
val out32 : int -> int -> unit
val rdtsc : unit -> int64
val clflush : int64 -> unit
val clflushopt : int64 -> unit
val sfence : unit -> unit
val mfence : unit -> unit
val pause : unit -> unit
val hlt : unit -> unit
val cli : unit -> unit
val sti : unit -> unit
val readCr3 : unit -> int64
val writeCr3 : int64 -> unit
val invlpg : int64 -> unit
val rdmsr : int -> int64
val wrmsr : int -> int64 -> unit
[<Struct>] type CpuidRegs = { Eax: int; Ebx: int; Ecx: int; Edx: int }   // struct: no heap alloc in PID 0 (RB7)
val cpuid : int -> int -> CpuidRegs                     // drivers use hw.fs cpuFeature
val readCr0 : unit -> int64
val writeCr0 : int64 -> unit
val readCr4 : unit -> int64
val writeCr4 : int64 -> unit
val lgdt : int64 -> unit
val lidt : int64 -> unit
val ltr : int -> unit
val readFlags : unit -> int64
val readRbp : unit -> int64                             // panic backtrace (ap.fs) only
val wbinvd : unit -> unit
val copyWords : int64 -> int64 -> int -> unit           // mem.fs kCopy hot path
val objAddr : 'a -> int64                               // used only by rt.fs
val ctxBase : unit -> int64                             // used only by rt.fs
val callRaw0 : int64 -> int64
val callRaw1 : int64 -> int64 -> int64   // used only by stubs.fs
// ---- used only by rt.fs (RB2 review) ----
val processSwitch : save: int64 -> load: int64 -> ctx: int64 -> unit
val ctxRead64 : int -> int64                            // host-block fields at negative ctx offsets
val ctxWrite64 : int -> int64 -> unit
val procEntryAddr : unit -> int64
val rtHeapWindowInit : int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64
val rtCopyGraph : int64 -> int64 -> int64 -> int64 -> int64
val gcCollectRaw : unit -> unit

// Scratch memory (RC.28; rbt region from RB3.8). Raw bytes, never freed; 0 when unavailable (before
// scratchInit under rbt; a request over 256 KiB under fsc). Page-aligned for requests >= 4096, else 16.
// fsc: one fresh array per request; scratchInit is a no-op and scratchCanaryOk is always true.
// rbt: one region from rt.fs rtScratchInit (64 pages from the page allocator, right after pageInit),
// bump-allocated, top-word canary checked by rtStackCanaryCheck. Callers use addr.fs kScratch, not this.
val scratch : bytes: int -> int64
val scratchInit : regionBase: int64 -> bytes: int64 -> unit
val scratchCanaryOk : unit -> bool
