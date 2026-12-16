[<AutoOpen>]
module Rt

// ============================================================================
// OS layer v1: the runtime layer (tracks RB7/RB8 for fsc, RB3 for rbt).
// Interface: docs/handoff/RC/layer/v1/rt.fsi. The ONLY OS file that knows the
// compiler/runtime: the per-proc context, heap windows, the collector, roots,
// cleaners and the process switch. Every other file calls these plain F#
// functions. Strings live in rt_str.fs, boot facts (memory map, boot info) in
// rt_boot.fs, the console in base.fs, IRQ waits (V) and CML in ipc.fs.
//
// Two implementations while both compilers exist: `#if RBT` (RB3; each
// section is `failwith "RB3: rt <name>"` until their bodies land) and `#else`
// (fsc). Shared parts (no #if) come first.
//
// fsc: until the bodies move here (RC/main option B), process, scheduler, GC
// and cleaner work forwards through TEMPORARY hooks: private function slots
// set in one place only (rtInstallFscHooks, called from proc.fs init). A hook
// called before installation panics with its name. Every hook carries one
// tagged line naming the set it moves in; the lint ratchet
// (scripts/check_hw_abstraction.sh, docs/handoff/RC/hook_baseline.txt) only
// lets their count go down, to 0 by S5. Hooks are absent from the rbt build.
//
// Records: rt.fsi marks the small records [<Struct>]. fsc lowers every
// struct record to a memory overlay, so under fsc they are ordinary records.
// ============================================================================

// ---- shared types ----
type ProcEntry = unit -> unit

/// Whole heap window: 4 KiB header + Cleaners*24 + Roots*8 + two semispaces (RB2, RB3).
#if RBT
[<Struct>]
#endif
type HeapSize = { WindowBytes: int64<bytes>; Cleaners: int; Roots: int }

#if RBT
[<Struct>]
#endif
type GcStats =
    { Collections: int; LiveBytes: int64<bytes>; SemispaceBytes: int64<bytes>; UsedBytes: int64<bytes>
      CleanersLive: int; CleanersFired: int }

/// A strong root of the current proc's heap. Index is the runtime's slot number.
#if RBT
[<Struct>]
#endif
type RootSlot<'a> = { Index: int }

/// A registered release function (cookie model: kind + 48-bit token).
#if RBT
[<Struct>]
#endif
type CleanerKind = { Kind: int }


// ---- shared: heap sizes ----
let heapDefaultCleaners = 64
let heapDefaultRoots = 16
let heapSize (windowBytes: int64<bytes>) : HeapSize =
    { WindowBytes = windowBytes; Cleaners = heapDefaultCleaners; Roots = heapDefaultRoots }
let heapSizeWith (windowBytes: int64<bytes>) (cleaners: int) (roots: int) : HeapSize =
    { WindowBytes = windowBytes; Cleaners = cleaners; Roots = roots }
// Accessors: OS code never reads rt record fields (README "OPAQUE VALUE TYPES").
let heapWindowBytes (h: HeapSize) : int64<bytes> = h.WindowBytes
let heapCleaners (h: HeapSize) : int = h.Cleaners
let heapRoots (h: HeapSize) : int = h.Roots
let rootIndex (s: RootSlot<'a>) : int = s.Index
let cleanerKindIndex (k: CleanerKind) : int = k.Kind

// ---- shared: managed byte arrays <-> raw memory (element access only, no array layout) ----
let bytesCopyIn (a: byte[]) (dst: KPtr) : unit =
    let n = a.Length
    let mutable i = 0
    while i < n do
        kWr8 dst (i * 1<bytes>) (int a.[i])
        i <- i + 1

let bytesCopyOut (src: KPtr) (n: int<bytes>) : byte[] =
    let len = int n
    let a : byte[] = Array.zeroCreate len
    let mutable i = 0
    while i < len do
        a.[i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1
    a

// ---- shared: per-CPU blocks and the CPU index ----
// rt area: 2 contiguous pages, raw memory (RC.md 9.3), allocated on first use (on
// the BSP: kernel init calls cpuIndex before any AP starts).
//   page 0: +0 lock, +8 CPUs registered, +256..+511 LAPIC id -> index + 1 (bytes),
//           +1024..+1535 proc block pointers by pid (64 x 8)
//   page 1: per-CPU blocks, rtCpuBlockBytes each. Block layout starts with what
//           cpuEnterCode reads: +0 ctx, +8 save area (SP, FP, RBX); +32 on is the OS's
//           (view it with a RawOverlay record).
let rtMaxCpus = 16
let rtCpuBlockBytes = 256
let rtMaxPids = 64
let procBlockBytes : int<bytes> = 4096<bytes>
let mutable rtArea = kptrNull

let rtAreaGet () : KPtr =
    if int64 rtArea = 0L then
        let a = kptrOf (int64 (pageAllocContiguous 2))
        kZero a 8192<bytes>
        rtArea <- a
    rtArea

let rtLock (a: KPtr) =
    while kXchg64 a 0<bytes> 1L <> 0L do Raw.pause ()
let rtUnlock (a: KPtr) = kWr64 a 0<bytes> 0L

/// LAPIC id of this CPU (xAPIC MMIO; proc.fs keeps the LAPIC in xAPIC mode).
let rtLapicId () : int = (Raw.rd32 0xFEE00020L >>> 24) &&& 0xFF

/// This CPU's index, 0..n-1 in order of first call (the BSP is 0).
let cpuIndex () : int =
    let a = rtAreaGet ()
    let id = rtLapicId ()
    let v = kRd8 a ((256 + id) * 1<bytes>)
    if v <> 0 then v - 1
    else
        rtLock a
        let v2 = kRd8 a ((256 + id) * 1<bytes>)
        let idx =
            if v2 <> 0 then v2 - 1
            else
                let n = int (kRd64 a 8<bytes>)
                kWr8 a ((256 + id) * 1<bytes>) (n + 1)
                kWr64 a 8<bytes> (int64 (n + 1))
                n
        rtUnlock a
        idx

let perCpuBlock (cpu: int) : KPtr = kAdd (rtAreaGet ()) ((4096 + cpu * rtCpuBlockBytes) * 1<bytes>)

// ---- shared: per-proc OS block (one page per pid slot, kept for the slot's next proc) ----
let procBlockOf (pid: Pid) : KPtr =
    let p = int pid
    if p < 0 || p >= rtMaxPids then kptrNull
    else
        let a = rtAreaGet ()
        let b = kRdPtr a ((1024 + p * 8) * 1<bytes>)
        if int64 b <> 0L then b
        else
            let nb = kptrOf (int64 (pageAlloc ()))
            if int64 nb <> 0L then
                kZero nb ((int procBlockBytes) * 1<bytes>)
                kWrPtr a ((1024 + p * 8) * 1<bytes>) nb
            nb

/// A new proc in slot pid starts with a zeroed block.
let rtProcBlockReset (pid: Pid) =
    let b = procBlockOf pid
    if int64 b <> 0L then kZero b ((int procBlockBytes) * 1<bytes>)

// ---- shared: proc stacks (RB2's S2 finding: an overflow silently corrupted what lay below) ----
// Default 1 MiB (spawnProc's stackBytes; 0 = this default). Until rt.fs/page.fs own the page
// tables and can leave a non-present guard page below each stack, the lowest word of the stack
// holds a canary: the switch paths (switchFromIdle/switchToIdle, yieldProc) check the proc's
// canary and panic with its pid when it is broken. Owners: fsc in the rt-proc move (the stack is
// allocated by proc.fs until then), rbt in RB3's procCreate/switch bodies.
let rtDefaultStackBytes : int64<bytes> = 1048576L<bytes>
let rtStackBytesOr (b: int64<bytes>) : int64<bytes> = if int64 b <= 0L then rtDefaultStackBytes else b
let rtStackCanary = 0x5AFEC0DE0B0075L
/// Arm the canary at the stack floor (lowest address of the stack area).
let rtStackCanarySet (floor: KPtr) = if int64 floor <> 0L then kWr64 floor 0<bytes> rtStackCanary
/// Check it; on a broken canary panic naming the pid (no return).
let rtStackCanaryCheck (floor: KPtr) (pid: Pid) =
    if int64 floor <> 0L && kRd64 floor 0<bytes> <> rtStackCanary then
        putS "[RT] stack overflow: pid="
        putd (int pid)
        putS " floor="
        putx (int (int64 floor))
        nl ()
        failwith "stack overflow"

// ============================================================================
// fsc only: the temporary hooks (see the header). One tagged line per hook.
// ============================================================================
#if RBT
#else
let rtHookMissing (name: string) =
    putS "[RT] hook not installed: "
    putS name
    nl ()
    failwith "rt hook not installed"

let mutable private rtHookSpawn : string -> int -> int64 -> int64 -> (unit -> unit) -> int64 =
    fun _ _ _ _ _ -> rtHookMissing "spawn"; 0L            // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookSelfPid : unit -> int64 =
    fun () -> rtHookMissing "selfPid"; 0L                 // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookYield : unit -> unit =
    fun () -> rtHookMissing "yield"                       // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookExit : unit -> unit =
    fun () -> rtHookMissing "exit"                        // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookSwitchFromIdle : int -> int64 -> unit =
    fun _ _ -> rtHookMissing "switchFromIdle"             // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookSwitchToIdle : unit -> unit =
    fun () -> rtHookMissing "switchToIdle"                // RC-HOOK: moves in rt-proc, after M2 L LS LY (RB8 + M)
let mutable private rtHookStartCpu : int -> int64 -> (unit -> unit) -> unit =
    fun _ _ _ -> rtHookMissing "startCpu"                 // RC-HOOK: moves in rt-ap, after J's ap.fs flip set (RB8 + J)
let mutable private rtHookSpawnIsolated : string -> int64 -> int64 -> int64 -> int64 =
    fun _ _ _ _ -> rtHookMissing "spawnIsolated"; 0L      // RC-HOOK: moves in rt-usermode, after La (RB8 + L)
let mutable private rtHookGcCollect : unit -> unit =
    fun () -> rtHookMissing "gcCollect"                   // RC-HOOK: moves in rt-gc, after M2 M3 (RB8 + M)
let mutable private rtHookGcSafePoint : unit -> unit =
    fun () -> rtHookMissing "gcSafePoint"                 // RC-HOOK: moves in rt-gc, after M2 M3 (RB8 + M)
let mutable private rtHookGcPolicy : int64 -> unit =
    fun _ -> rtHookMissing "gcPolicy"                     // RC-HOOK: moves in rt-gc, after M2 M3 (RB8 + M)
let mutable private rtHookCleanerAdd : int64 -> int64 -> (int64 -> unit) -> bool =
    fun _ _ _ -> rtHookMissing "cleanerAdd"; false        // RC-HOOK: moves in rt-cleaners, after M3 (RB8 + M)
let mutable private rtHookCleanersDrain : unit -> int =
    fun () -> rtHookMissing "cleanersDrain"; 0            // RC-HOOK: moves in rt-cleaners, after M3 (RB8 + M)

/// The ONLY writer of the hooks: proc.fs init calls it once, on the BSP, before any
/// proc is spawned. Argument order follows the hook list above.
let rtInstallFscHooks spawn selfPid yieldF exitF fromIdle toIdle startCpuF spawnIso
                      gcCollectF gcSafePointF gcPolicyF cleanerAddF cleanersDrainF =
    rtHookSpawn <- spawn
    rtHookSelfPid <- selfPid
    rtHookYield <- yieldF
    rtHookExit <- exitF
    rtHookSwitchFromIdle <- fromIdle
    rtHookSwitchToIdle <- toIdle
    rtHookStartCpu <- startCpuF
    rtHookSpawnIsolated <- spawnIso
    rtHookGcCollect <- gcCollectF
    rtHookGcSafePoint <- gcSafePointF
    rtHookGcPolicy <- gcPolicyF
    rtHookCleanerAdd <- cleanerAddF
    rtHookCleanersDrain <- cleanersDrainF
#endif

// ============================================================================
// processes
// ============================================================================
#if RBT
let spawnProc (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (entry: ProcEntry) : Pid =
    failwith "RB3: rt spawnProc"
let spawnWith (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) (entry: 'R -> unit) : Pid =
    failwith "RB3: rt spawnWith"
let selfPid () : Pid = failwith "RB3: rt selfPid"
let yieldProc () : unit = failwith "RB3: rt yieldProc"
let exitProc () : 'a = failwith "RB3: rt exitProc"
#else
/// fsc: name and cpu are advisory (the fsc scheduler has no affinity yet); the window
/// size is per-semispace room (proc.fs spawnWith), 0 = default.
let spawnProc (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (entry: ProcEntry) : Pid =
    let pid = rtHookSpawn name cpu (int64 hs.WindowBytes) (int64 (rtStackBytesOr stackBytes)) entry
    if pid > 0L then rtProcBlockReset (int pid * 1<pid>)
    int pid * 1<pid>
let spawnWith (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) (entry: 'R -> unit) : Pid =
    spawnProc name cpu hs stackBytes (fun () -> entry root)
let selfPid () : Pid = int (rtHookSelfPid ()) * 1<pid>
let yieldProc () : unit = rtHookYield ()
let exitProc () : 'a =
    rtHookExit ()
    failwith "exitProc returned"
#endif

// ---- scheduler switches ----
#if RBT
let switchFromIdle (cpu: int) (pid: Pid) : unit = failwith "RB3: rt switchFromIdle"
let switchToIdle () : unit = failwith "RB3: rt switchToIdle"
#else
let switchFromIdle (cpu: int) (pid: Pid) : unit = rtHookSwitchFromIdle cpu (int64 pid)
let switchToIdle () : unit = rtHookSwitchToIdle ()
#endif

// ---- CPUs and isolated procs ----
#if RBT
let startCpu (cpu: int) (hs: HeapSize) (entry: ProcEntry) : unit = failwith "RB3: rt startCpu"
let spawnIsolated (name: string) (userPml4: PAddr) (entryVa: int64) (userStackVa: int64) : Pid =
    failwith "RB3: rt spawnIsolated"
#else
let startCpu (cpu: int) (hs: HeapSize) (entry: ProcEntry) : unit = rtHookStartCpu cpu (int64 hs.WindowBytes) entry
let spawnIsolated (name: string) (userPml4: PAddr) (entryVa: int64) (userStackVa: int64) : Pid =
    int (rtHookSpawnIsolated name (int64 userPml4) entryVa userStackVa) * 1<pid>
#endif

// ---- per-proc OS block ----
let procBlock () : KPtr = procBlockOf (selfPid ())

// ============================================================================
// GC
// ============================================================================
#if RBT
let gcCollect () : unit = failwith "RB3: rt gcCollect"
let gcStats () : GcStats = failwith "RB3: rt gcStats"
let rtGcSafePoint () : unit = failwith "RB3: rt gcSafePoint"
let rtGcPolicy (threshold: int64<bytes>) : unit = failwith "RB3: rt gcPolicy"
let gcCollections () : int = (gcStats ()).Collections
let gcLiveBytes () : int64<bytes> = (gcStats ()).LiveBytes
let gcSemispaceBytes () : int64<bytes> = (gcStats ()).SemispaceBytes
let gcUsedBytes () : int64<bytes> = (gcStats ()).UsedBytes
let gcCleanersLive () : int = (gcStats ()).CleanersLive
let gcCleanersFired () : int = (gcStats ()).CleanersFired
#else
// fsc context (compiler/BootImage.fs, os/base.fs ctx* names): +0 alloc ptr, +16 young
// from-space base, +32 semispace size, +200/+208 cleaner table base/count; the proc GC
// statistics block at +2048 (ipc.fs gst*): +0 collections, +24 last live bytes, +352 pins.
let gcCollect () : unit = rtHookGcCollect ()
// Scalar accessors read the context directly (no record: safe in PID 0, which has no GC).
let rtCtx () : int64 = int64 (ctxSelfAddr ())
let gcCollections () : int = int (Raw.rd64 (rtCtx () + 2048L))
let gcLiveBytes () : int64<bytes> = Raw.rd64 (rtCtx () + 2048L + 24L) * 1L<bytes>
let gcSemispaceBytes () : int64<bytes> = Raw.rd64 (rtCtx () + 32L) * 1L<bytes>
let gcUsedBytes () : int64<bytes> = (Raw.rd64 (rtCtx ()) - Raw.rd64 (rtCtx () + 16L)) * 1L<bytes>
let gcCleanersLive () : int = int (Raw.rd64 (rtCtx () + 208L) - Raw.rd64 (rtCtx () + 2048L + 352L))
/// fsc runs cleaners inside the collector (buf cells), so none are ever pending: 0.
let gcCleanersFired () : int = 0
let gcStats () : GcStats =
    { Collections = gcCollections (); LiveBytes = gcLiveBytes (); SemispaceBytes = gcSemispaceBytes ()
      UsedBytes = gcUsedBytes (); CleanersLive = gcCleanersLive (); CleanersFired = gcCleanersFired () }
let rtGcSafePoint () : unit = rtHookGcSafePoint ()
let rtGcPolicy (threshold: int64<bytes>) : unit = rtHookGcPolicy (int64 threshold)
#endif

// ============================================================================
// roots
// ============================================================================
#if RBT
let rootAlloc<'a> () : RootSlot<'a> = failwith "RB3: rt rootAlloc"
let rootFree (s: RootSlot<'a>) : unit = failwith "RB3: rt rootFree"
let rootSet (s: RootSlot<'a>) (v: 'a) : unit = failwith "RB3: rt rootSet"
let rootGet (s: RootSlot<'a>) : 'a = failwith "RB3: rt rootGet"
#else
// fsc: a root is a pin in the proc's cleaner table: entries are (owner, value), 16 bytes;
// pins sit at [0, pins) with owner = 8 (out-of-heap mark, never dies), and the collector
// updates their value like any root. Same table and rules as ipc.fs gcPinRaw (which
// becomes a caller of these when ipc.fs moves onto rt).
let rtPinMark = 8L
let rtPinPlaceholder = 8L   // a held slot before rootSet: out-of-heap, never 0 (0 = free)
let rtPinAlloc (v: int64) : int =
    let ctx = int64 (ctxSelfAddr ())
    let tb = Raw.rd64 (ctx + 200L)
    let n = Raw.rd64 (ctx + 208L)
    let np = Raw.rd64 (ctx + 2048L + 352L)
    if tb = 0L then -1
    else
        let mutable idx = -1
        let mutable i = 0L
        while i < np do
            if idx < 0 && Raw.rd64 (tb + i * 16L + 8L) = 0L then idx <- int i
            i <- i + 1L
        if idx >= 0 then
            Raw.wr64 (tb + int64 idx * 16L + 8L) v
            idx
        elif n >= Raw.rd64 (ctx + 216L) then -1
        else
            let mutable j = n
            while j > np do
                Raw.wr64 (tb + j * 16L) (Raw.rd64 (tb + (j - 1L) * 16L))
                Raw.wr64 (tb + j * 16L + 8L) (Raw.rd64 (tb + (j - 1L) * 16L + 8L))
                j <- j - 1L
            Raw.wr64 (tb + np * 16L) rtPinMark
            Raw.wr64 (tb + np * 16L + 8L) v
            Raw.wr64 (ctx + 208L) (n + 1L)
            Raw.wr64 (ctx + 2048L + 352L) (np + 1L)
            int np
let rtPinSlot (i: int) : int64 = Raw.rd64 (int64 (ctxSelfAddr ()) + 200L) + int64 i * 16L + 8L

let rootAlloc<'a> () : RootSlot<'a> =
    let i = rtPinAlloc rtPinPlaceholder
    if i < 0 then failwith "rootAlloc: root table full"
    { Index = i }
let rootFree (s: RootSlot<'a>) : unit = Raw.wr64 (rtPinSlot s.Index) 0L
let rootSet (s: RootSlot<'a>) (v: 'a) : unit = Raw.wr64 (rtPinSlot s.Index) (Raw.objAddr v)
let rootGet (s: RootSlot<'a>) : 'a = Raw.structAt<'a> (Raw.rd64 (rtPinSlot s.Index))
#endif

// ============================================================================
// cleaners
// ============================================================================
#if RBT
let cleanerKind (f: int64 -> unit) : CleanerKind = failwith "RB3: rt cleanerKind"
let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool = failwith "RB3: rt cleanerAdd"
let cleanersDrain () : int = failwith "RB3: rt cleanersDrain"
#else
/// fsc: a kind is a root holding the release function, so it lives in the proc's own heap.
let cleanerKind (f: int64 -> unit) : CleanerKind =
    let s = rootAlloc<int64 -> unit> ()
    rootSet s f
    { Kind = s.Index }
let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool =
    rtHookCleanerAdd (Raw.objAddr owner) (token &&& 0xFFFFFFFFFFFFL) (rootGet<int64 -> unit> { Index = k.Kind })
let cleanersDrain () : int = rtHookCleanersDrain ()
#endif
