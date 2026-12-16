[<AutoOpen>]
module Rt

open RcAttrs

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

/// The ONLY writer of the hooks: proc.fs init calls it once, on the BSP, before any
/// proc is spawned. Argument order follows the hook list above.
let rtInstallFscHooks spawn selfPid yieldF exitF fromIdle toIdle startCpuF spawnIso
                      gcCollectF gcSafePointF gcPolicyF =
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
#endif

#if RBT
// ============================================================================
// rbt only: runtime facts (rbt compiler/Runtime/NativeHostLayout.fs). The host
// block sits below the RuntimeContext; offsets are from the context.
// ============================================================================
let rtHostGcCount = -24
let rtHostLiveBytes = -32
let rtHostCleanerCount = -48
let rtHostFiredBase = -64
let rtHostFiredCount = -72
let rtHostRootCount = -88
let rtHostPermStart = -96
let rtHostPermEnd = -104
let rtHostEmbedder = -112
let rtHostBootInfo = -120
let rtCtxAllocPtr = 0
let rtCtxYoungFrom = 64
let rtCtxYoungSize = 80
let rtCtxBytes = 1568L                  // RuntimeContext size: heap base = ctx + rtCtxBytes

// Per-heap rt state, raw (module scalars are shared statics under rbt, and the kernel heap must
// not allocate for it): one page at the heap's embedder word (ctx-112), made on first use.
//   +0 root-slot bitmap (bits 0, 1 = the cleaner-kind arrays), +8 kind count, +16 gc threshold,
//   +24 off-heap pressure bytes (gcPressureAdd)
let rtHeapBlock () : int64 =
    let b = Raw.ctxRead64 rtHostEmbedder
    if b <> 0L then b
    else
        let nb = kptrOf (int64 (pageAlloc ()))
        if int64 nb = 0L then failwith "rt: no page for the heap block"
        kZero nb 4096<bytes>
        Raw.ctxWrite64 rtHostEmbedder (int64 nb)
        int64 nb

// Cleaner kinds (see "cleaners"): release functions in root slot 0, adopt functions in slot 1,
// count in the heap block.
let rtKindCount () : int = int (Raw.rd64 (rtHeapBlock () + 8L))
let rtKindRels () : (int64 -> unit)[] = if rtKindCount () = 0 then [||] else Raw.rootGet 0L
let rtKindAdps () : (int64 -> Pid -> unit)[] = if rtKindCount () = 0 then [||] else Raw.rootGet 1L
/// In a new heap, before its entry: the parent's kinds (copied with the entry) at the same indices.
let rtInstallKinds (rels: (int64 -> unit)[]) (adps: (int64 -> Pid -> unit)[]) (n: int) : unit =
    if n > 0 then
        Raw.rootSet 0L rels
        Raw.rootSet 1L adps
        Raw.wr64 (rtHeapBlock () + 8L) (int64 n)
/// In the parent, after the copy into ctx: adopt every cleaner entry the copy gave the child.
let rtAdoptAll (ctx: int64) (child: Pid) : unit =
    let n = int (Raw.rd64 (rtHeapBlock () + 8L))
    if n > 0 then
        let adps : (int64 -> Pid -> unit)[] = Raw.rootGet 1L
        let table = Raw.rd64 (ctx - 40L)
        let count = Raw.rd64 (ctx + int64 rtHostCleanerCount)
        let mutable i = 0L
        while i < count do
            let cookie = Raw.rd64 (table + i * 16L + 8L)
            let kind = int (cookie >>> 48)
            if kind < n then adps.[kind] (cookie &&& 0xFFFFFFFFFFFFL) child
            i <- i + 1L

// Proc table (raw, 2 pages, shared by every CPU): +0 lock, +64 + cpu*8 current pid per CPU,
// +256 + pid*96 records: +0 state, +8 ctx, +16 save area (SP, FP, RBX), +40 stack floor (the
// guard page is the page below it), +48 stack pages incl. the guard, +56 window base, +64 window pages, +72 cpu,
// +80 name (15 bytes + 0).
let rtProcFree = 0L
let rtProcReady = 1L
let rtProcRunning = 2L
let rtProcDead = 3L
let rtProcRecBytes = 96L
let mutable rtProcArea = 0L
let rtProcAreaGet () : int64 =
    if rtProcArea = 0L then
        let a = kptrOf (int64 (pageAllocContiguous 2))
        kZero a 8192<bytes>
        rtProcArea <- int64 a
    rtProcArea
let rtProcRec (pid: int) : int64 = rtProcAreaGet () + 256L + int64 pid * rtProcRecBytes
let rtCurPidAddr (cpu: int) : int64 = rtProcAreaGet () + 64L + int64 cpu * 8L
/// Scheduler view (proc.fs): a pid that switchFromIdle may run.
let rtProcRunnable (pid: Pid) : bool =
    let p = int pid
    p > 0 && p < rtMaxPids && Raw.rd64 (rtProcRec p) = rtProcReady
let rtProcCpu (pid: Pid) : int = int (Raw.rd64 (rtProcRec (int pid) + 72L))

let rtPagesOf (bytes: int64) : int = int ((bytes + 4095L) / 4096L)
let rtFreePages (first: int64) (count: int64) =
    let mutable i = 0L
    while first <> 0L && i < count do
        pageFreeK (kptrOf (first + i * 4096L))
        i <- i + 1L

/// A new heap window, laid out by the runtime, with this heap's literal area and boot info.
/// Returns (ctx, window base); ctx 0 when no pages.
let rtHeapNew (hs: HeapSize) : struct (int64 * int64) =
    let bytes = int64 hs.WindowBytes
    let win = int64 (pageAllocContiguousK (rtPagesOf bytes))
    if win = 0L then struct (0L, 0L)
    else
        let permSrc = Raw.ctxRead64 rtHostPermStart
        let permBytes = Raw.ctxRead64 rtHostPermEnd - permSrc
        let ctx = Raw.heapWindowInit win bytes permSrc permBytes (int64 hs.Cleaners) (int64 hs.Roots)
        if ctx = 0L then
            rtFreePages win (int64 (rtPagesOf bytes))
            struct (0L, 0L)
        else
            Raw.wr64 (ctx + int64 rtHostBootInfo) (Raw.ctxRead64 rtHostBootInfo)
            struct (ctx, win)

/// A fresh stack for process_switch: [rt_proc_entry][r15 = 0] at its top, canary at its floor;
/// the save area resumes there with RBX = the closure (absolute), which rt_proc_entry calls.
let rtStackPrepare (save: int64) (floor: int64) (bytes: int64) (ctx: int64) (closureRef: int64) =
    rtStackCanarySet (kptrOf floor)
    let top = floor + bytes - 16L
    Raw.wr64 top (Raw.procEntryAddr ())
    Raw.wr64 (top + 8L) 0L
    Raw.wr64 save top
    Raw.wr64 (save + 8L) 0L
    Raw.wr64 (save + 16L) (ctx + rtCtxBytes + closureRef)

/// Reclaim a dead proc's window and stack (it no longer runs: called from another context).
let rtProcReap (pid: int) =
    let r = rtProcRec pid
    if Raw.rd64 r = rtProcDead then
        rtFreePages (Raw.rd64 (r + 40L) - 4096L) (Raw.rd64 (r + 48L))
        rtFreePages (Raw.rd64 (r + 56L)) (Raw.rd64 (r + 64L))
        kZero (kptrOf r) (int rtProcRecBytes * 1<bytes>)

/// Spawn: a pid slot, a heap with `run` copied in (only `slots` of the module record), a stack.
let rtSpawn (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (slots: int64) (run: unit -> unit) : Pid =
    let a = kptrOf (rtProcAreaGet ())
    rtLock a
    let mutable pid = 0
    let mutable i = 1
    while pid = 0 && i < rtMaxPids do
        rtProcReap i
        if Raw.rd64 (rtProcRec i) = rtProcFree then
            pid <- i
            Raw.wr64 (rtProcRec i) rtProcDead     // reserved; Ready once complete
        i <- i + 1
    rtUnlock a
    if pid = 0 then 0<pid>
    else
        let r = rtProcRec pid
        let struct (ctx, win) = rtHeapNew hs
        let cref = if ctx = 0L then 0L else Raw.copyGraph run ctx slots
        let sbytes = int64 (rtStackBytesOr stackBytes)
        // one extra page below the stack: the guard page (unmapped once rt owns the page
        // tables; until then the canary at the floor above it catches an overflow)
        let spages = rtPagesOf sbytes + 1
        let stack = if cref = 0L then 0L else int64 (pageAllocContiguousK spages)
        if stack = 0L then
            if win <> 0L then rtFreePages win (int64 (rtPagesOf (int64 hs.WindowBytes)))
            Raw.wr64 r rtProcFree
            0<pid>
        else
            rtProcBlockReset (pid * 1<pid>)
            Raw.wr64 (ctx + int64 rtHostEmbedder) 0L
            Raw.wr64 (r + 8L) ctx
            Raw.wr64 (r + 40L) (stack + 4096L)
            Raw.wr64 (r + 48L) (int64 spages)
            Raw.wr64 (r + 56L) win
            Raw.wr64 (r + 64L) (int64 (rtPagesOf (int64 hs.WindowBytes)))
            Raw.wr64 (r + 72L) (int64 cpu)
            let nlen = min 15 (int (strByteLen name))
            for i in 0 .. 15 do Raw.wr8 (r + 80L + int64 i) (if i < nlen then strByteAt name i else 0)
            rtStackPrepare (r + 16L) (stack + 4096L) (int64 (spages - 1) * 4096L) ctx cref
            rtAdoptAll ctx (pid * 1<pid>)
            Raw.wr64 r rtProcReady
            pid * 1<pid>
#endif

// ============================================================================
// processes
// ============================================================================
#if RBT
let selfPid () : Pid = int (Raw.rd64 (rtCurPidAddr (cpuIndex ()))) * 1<pid>
/// From a proc to its CPU's idle context (the scheduler), checking the proc's stack canary.
let switchToIdle () : unit =
    let cpu = cpuIndex ()
    let pid = int (Raw.rd64 (rtCurPidAddr cpu))
    let r = rtProcRec pid
    rtStackCanaryCheck (kptrOf (Raw.rd64 (r + 40L))) (pid * 1<pid>)
    let blk = int64 (perCpuBlock cpu)
    Raw.processSwitch (r + 16L) (blk + 8L) (Raw.rd64 blk)
let yieldProc () : unit =
    let r = rtProcRec (int (selfPid ()))
    Raw.wr64 r rtProcReady
    switchToIdle ()
let exitProc () : 'a =
    let r = rtProcRec (int (selfPid ()))
    Raw.wr64 r rtProcDead
    switchToIdle ()
    failwith "exitProc returned"
/// spawn copies `fun () -> entry (); exitProc ()` (and the entry's module slot set only) into
/// the new heap, with the parent's cleaner kinds; cleaner-owned objects in the copy are adopted
/// (rtAdoptAll) before the child first runs. name is advisory; cpu is the affinity (rtProcCpu) the scheduler honours.
/// Pid 0 when no pid slot, window, copy room or stack.
let spawnProc (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) ([<HeapEntry>] entry: ProcEntry) : Pid =
    let slots = Raw.heapEntrySlots entry
    let n = rtKindCount ()
    let rels = rtKindRels ()
    let adps = rtKindAdps ()
    rtSpawn name cpu hs stackBytes slots (fun () -> rtInstallKinds rels adps n; entry (); exitProc ())
let spawnWith (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) ([<HeapEntry>] entry: 'R -> unit) : Pid =
    let slots = Raw.heapEntrySlots entry
    let n = rtKindCount ()
    let rels = rtKindRels ()
    let adps = rtKindAdps ()
    rtSpawn name cpu hs stackBytes slots (fun () -> rtInstallKinds rels adps n; entry root; exitProc ())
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
/// From this CPU's idle context (its scheduler loop, on the CPU's own heap) into pid, until
/// it yields, blocks or exits. [<NoAlloc>] path: the switch changes the current heap.
let switchFromIdle (cpu: int) (pid: Pid) : unit =
    let p = int pid
    let r = rtProcRec p
    let blk = int64 (perCpuBlock cpu)
    Raw.wr64 blk (Raw.ctxBase ())
    Raw.wr64 (rtCurPidAddr cpu) (int64 p)
    Raw.wr64 r rtProcRunning
    Raw.processSwitch (blk + 8L) (r + 16L) (Raw.rd64 (r + 8L))
    Raw.wr64 (rtCurPidAddr cpu) 0L
    rtStackCanaryCheck (kptrOf (Raw.rd64 (r + 40L))) pid
#else
let switchFromIdle (cpu: int) (pid: Pid) : unit = rtHookSwitchFromIdle cpu (int64 pid)
let switchToIdle () : unit = rtHookSwitchToIdle ()
#endif

// ---- CPUs and isolated procs ----
#if RBT
/// On the BSP: build CPU cpu's own heap with entry copied in and a fresh stack, into its
/// per-CPU block {+0 ctx; +8 save area}; the AP trampoline then jumps to cpuEnterCode with
/// RDI = perCpuBlock cpu. The entry is that CPU's idle context (its scheduler loop).
let startCpu (cpu: int) (hs: HeapSize) ([<HeapEntry>] entry: ProcEntry) : unit =
    let slots = Raw.heapEntrySlots entry
    let struct (ctx, _) = rtHeapNew hs
    let cref = if ctx = 0L then 0L else Raw.copyGraph (fun () -> entry (); while true do Raw.hlt ()) ctx slots
    let sbytes = int64 rtDefaultStackBytes
    let stack = if cref = 0L then 0L else int64 (pageAllocContiguousK (rtPagesOf sbytes))
    if stack = 0L then failwith "startCpu: no room for the CPU's heap or stack"
    let blk = int64 (perCpuBlock cpu)
    Raw.wr64 blk ctx
    rtStackPrepare (blk + 8L) stack sbytes ctx cref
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
// Scalar accessors read the host block (no record: safe in PID 0).
let gcCollections () : int = int (Raw.ctxRead64 rtHostGcCount)
let gcLiveBytes () : int64<bytes> = Raw.ctxRead64 rtHostLiveBytes * 1L<bytes>
let gcSemispaceBytes () : int64<bytes> = Raw.ctxRead64 rtCtxYoungSize * 1L<bytes>
let gcUsedBytes () : int64<bytes> = (Raw.ctxRead64 rtCtxAllocPtr - Raw.ctxRead64 rtCtxYoungFrom) * 1L<bytes>
let gcCleanersLive () : int = int (Raw.ctxRead64 rtHostCleanerCount)
let gcCleanersFired () : int = int (Raw.ctxRead64 rtHostFiredCount)
let gcStats () : GcStats =
    { Collections = gcCollections (); LiveBytes = gcLiveBytes (); SemispaceBytes = gcSemispaceBytes ()
      UsedBytes = gcUsedBytes (); CleanersLive = gcCleanersLive (); CleanersFired = gcCleanersFired () }
let rtGcPolicy (threshold: int64<bytes>) : unit = Raw.wr64 (rtHeapBlock () + 16L) (int64 threshold)
/// Off-heap bytes this heap's cleaner-owned objects pin (a buf's pages): added when the resource is
/// taken, subtracted (negative) by its release. Counts toward the gcSafePoint threshold, so a small
/// heap holding big bufs still collects and releases them.
let gcPressureAdd (b: int64<bytes>) : unit =
    let a = rtHeapBlock () + 24L
    Raw.wr64 a (max 0L (Raw.rd64 a + int64 b))
let rtGcPressure () : int64 = Raw.rd64 (rtHeapBlock () + 24L)
/// Every live cleaner in the system: each proc heap's table count, plus this heap's when it is not a
/// proc's (PID 0). A statistic (no lock): other heaps may change meanwhile.
let gcCleanersLiveAll () : int =
    let mutable n = 0
    let mutable i = 1
    while i < rtMaxPids do
        let r = rtProcRec i
        let st = Raw.rd64 r
        let ctx = Raw.rd64 (r + 8L)
        if st <> rtProcFree && st <> rtProcDead && ctx <> 0L then n <- n + int (Raw.rd64 (ctx + int64 rtHostCleanerCount))
        i <- i + 1
    if int (selfPid ()) = 0 then n + gcCleanersLive () else n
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
// The heap's strong root table (HeapSize.Roots slots, at most 64); slot 0 holds the cleaner
// kinds' release functions, slot 1 their adopt functions. One allocator for OS roots and
// fsharpEntry.
let rtRootBitmap () : int64 = Raw.rd64 (rtHeapBlock ()) ||| 3L
let rootAlloc<'a> () : RootSlot<'a> =
    let n = min 64 (int (Raw.ctxRead64 rtHostRootCount))
    let used = rtRootBitmap ()
    let mutable i = 2
    while i < n && (used &&& (1L <<< i)) <> 0L do i <- i + 1
    if i >= n then failwith "rootAlloc: root table full"
    Raw.wr64 (rtHeapBlock ()) (used ||| (1L <<< i))
    { Index = i }
let rootFree (s: RootSlot<'a>) : unit =
    Raw.rootClear (int64 s.Index)
    Raw.wr64 (rtHeapBlock ()) (rtRootBitmap () &&& ~~~(1L <<< s.Index))
let rootSet (s: RootSlot<'a>) (v: 'a) : unit = Raw.rootSet (int64 s.Index) v
let rootGet (s: RootSlot<'a>) : 'a = Raw.rootGet<'a> (int64 s.Index)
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
// Cookie = kind <<< 48 | 48-bit token. The collector moves a dead owner's cookie to the fired
// list (nothing runs inside the GC); cleanersDrain runs kind.f token newest first, so a release
// function that allocates (and collects) only appends to what is left. The kinds are arrays
// in root slots 0 (release) and 1 (adopt), so they live in the proc's own heap; a spawn copies
// them into the child at the same indices.
let rtGrow (old: 'T[]) (n: int) (fill: 'T) : 'T[] =
    if n < old.Length then old
    else
        let bigger : 'T[] = Array.create (max 8 (2 * n)) fill
        for i in 0 .. n - 1 do bigger.[i] <- old.[i]
        bigger
let rtNoAdopt (token: int64) (child: Pid) : unit = ()
/// A kind whose resources are adopted when a spawn copies an owner: adopt token child runs in
/// the parent, before the child first runs (the child gets a cleaner for the copy, same kind).
let cleanerKindWithAdopt (release: int64 -> unit) (adopt: int64 -> Pid -> unit) : CleanerKind =
    let hb = rtHeapBlock ()
    let n = int (Raw.rd64 (hb + 8L))
    let rels : (int64 -> unit)[] = if n = 0 then [||] else Raw.rootGet 0L
    let adps : (int64 -> Pid -> unit)[] = if n = 0 then [||] else Raw.rootGet 1L
    let rels2 = rtGrow rels n release
    let adps2 = rtGrow adps n adopt
    rels2.[n] <- release
    adps2.[n] <- adopt
    Raw.rootSet 0L rels2
    Raw.rootSet 1L adps2
    Raw.wr64 (hb + 8L) (int64 (n + 1))
    { Kind = n }
let cleanerKind (f: int64 -> unit) : CleanerKind = cleanerKindWithAdopt f rtNoAdopt
let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool =
    Raw.cleanerAdd owner ((int64 k.Kind <<< 48) ||| (token &&& 0xFFFFFFFFFFFFL)) = 1L
let cleanersDrain () : int =
    let fired = Raw.ctxRead64 rtHostFiredBase
    let mutable n = 0
    while Raw.ctxRead64 rtHostFiredCount > 0L do
        let last = Raw.ctxRead64 rtHostFiredCount - 1L
        let cookie = Raw.rd64 (fired + last * 8L)
        Raw.ctxWrite64 rtHostFiredCount last
        let kind = int (cookie >>> 48)
        let count = int (Raw.rd64 (rtHeapBlock () + 8L))
        if kind < count then
            let rels : (int64 -> unit)[] = Raw.rootGet 0L
            rels.[kind] (cookie &&& 0xFFFFFFFFFFFFL)
        n <- n + 1
    n
/// Collect now, then run the fired cleaners.
let gcCollect () : unit =
    Raw.gcCollect () |> ignore
    cleanersDrain () |> ignore
/// Collect when used bytes plus off-heap pressure pass the policy threshold (rtGcPolicy; 0 = never).
let rtGcSafePoint () : unit =
    let t = Raw.rd64 (rtHeapBlock () + 16L)
    if t > 0L && int64 (gcUsedBytes ()) + rtGcPressure () > t then gcCollect ()
#else
// fsc (track M, set M.rtc; rbt bodies: RB3). A cleaner is an (owner, cell) entry in the proc's
// cleaner table (ctx+200 base / +208 count / +216 cap; pins sit at [0, ctx+2400)). The cell is a
// 32-byte block outside every heap, shaped like a closure: [0][stub][next][token | kind << 48].
// When the owner dies the collector calls the cell from inside the allocation slow path, where
// F# must not run: the stub only links the cell onto the proc's pending list (ctx+2384).
// cleanersDrain (safe points: sync, yield, exit) runs each pending cell's release.
// Kinds: fsc runs a kind's functions from any proc, so they are made at kernel init (the
// kernel heap never collects or moves) and kept in a global table; cleanerKind after boot
// (from a proc) is refused. Each function is stored wrapped as int -> unit for callClosure1.
let rtCellPendOff = 2384L         // ctx+2048+336
let rtCellTokenMask = 0xFFFFFFFFFFFFL
let rtKindMax = 256
// [release wrapper][adopt wrapper] per kind: kinds are made by module-level code, which runs
// before the page allocator exists, so the table is a boot-heap array (never moved).
let rtKindTab : int64[] = Array.zeroCreate (2 * rtKindMax)
let mutable rtKindN = 0
let mutable rtCellCode = 0L       // the stub
let mutable rtCellFree = 0L
let mutable rtCellsLive = 0
let mutable rtCellsDrained = 0
let mutable rtCellLock = 0L       // page (lock word at +0)
let mutable rtBootDone = 0        // proc.fs sets it once procs can run (kinds must exist by then)

// stub: mov rax,[r14+2384]; mov [rdi+16],rax; mov [r14+2384],rdi; xor eax,eax; ret
let rtCellStub = [| 0x49; 0x8B; 0x86; 0x50; 0x09; 0x00; 0x00;
                    0x48; 0x89; 0x47; 0x10;
                    0x49; 0x89; 0xBE; 0x50; 0x09; 0x00; 0x00;
                    0x31; 0xC0; 0xC3 |]

/// Kernel init only (single CPU): the stub page, the kind table and the cell lock.
let rtCleanersInit () =
    if rtCellCode = 0L then
        let pg = int64 (pageAlloc ())
        let lk = int64 (pageAlloc ())
        if pg <> 0L && lk <> 0L then
            let mutable i = 0
            while i < Array.length rtCellStub do
                Raw.wr8 (pg + int64 i) rtCellStub.[i]
                i <- i + 1
            let mutable j = 0L
            while j < 4096L do
                Raw.wr64 (lk + j) 0L
                j <- j + 8L
            rtCellLock <- lk
            rtCellCode <- pg

let rtCellLockK () : KPtr = kptrOf rtCellLock

let cleanerKindWithAdopt (release: int64 -> unit) (adopt: int64 -> Pid -> unit) : CleanerKind =
    if rtBootDone <> 0 || rtKindN >= rtKindMax then
        failwith "cleanerKind: fsc kinds are made at kernel init (module level), at most 256"
    let k = rtKindN
    rtKindN <- k + 1
    let rel = fun (t: int) -> release (int64 t)
    let ado = fun (x: int) -> adopt (int64 x >>> 8) ((x &&& 0xFF) * 1<pid>)
    rtKindTab.[2 * k] <- Raw.objAddr rel
    rtKindTab.[2 * k + 1] <- Raw.objAddr ado
    { Kind = k }

let cleanerKind (f: int64 -> unit) : CleanerKind = cleanerKindWithAdopt f (fun _ _ -> ())

let rtCellGet (word: int64) : int64 =
    rtLock (rtCellLockK ())
    if rtCellFree = 0L then
        let pg = int64 (pageAlloc ())
        if pg <> 0L then
            let mutable i = 0L
            while i < 4096L do
                Raw.wr64 (pg + i) rtCellFree
                rtCellFree <- pg + i
                i <- i + 32L
    let c = rtCellFree
    if c <> 0L then
        rtCellFree <- Raw.rd64 c
        Raw.wr64 c 0L
        Raw.wr64 (c + 8L) rtCellCode
        Raw.wr64 (c + 16L) 0L
        Raw.wr64 (c + 24L) word
        rtCellsLive <- rtCellsLive + 1
    rtUnlock (rtCellLockK ())
    c

let rtCellPut (c: int64) =
    rtLock (rtCellLockK ())
    Raw.wr64 c rtCellFree
    rtCellFree <- c
    rtCellsLive <- rtCellsLive - 1
    rtUnlock (rtCellLockK ())

/// Append (obj, cell for token/kind) to the cleaner table of the proc whose ctx is `ctx`
/// (the running proc, or a child being spawned). false = table full or out of cells.
let rtCleanerAddTo (ctx: int64) (obj: int64) (token: int64) (kind: int) : bool =
    let tb = Raw.rd64 (ctx + 200L)
    let n = Raw.rd64 (ctx + 208L)
    if tb = 0L || n >= Raw.rd64 (ctx + 216L) || rtCellCode = 0L || kind < 0 || kind >= rtKindN then false
    else
        let c = rtCellGet ((token &&& rtCellTokenMask) ||| (int64 kind <<< 48))
        if c = 0L then false
        else
            Raw.wr64 (tb + n * 16L) obj
            Raw.wr64 (tb + n * 16L + 8L) c
            Raw.wr64 (ctx + 208L) (n + 1L)
            true

let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool =
    rtCleanerAddTo (int64 (ctxSelfAddr ())) (Raw.objAddr owner) token k.Kind

/// Is this cleaner-table callback one of ours (an rt cell)? Then its kind and token.
let rtIsCell (cb: int64) : bool = cb <> 0L && rtCellCode <> 0L && Raw.rd64 (cb + 8L) = rtCellCode
let rtCellKind (c: int64) : int = int (Raw.rd64 (c + 24L) >>> 48)
let rtCellToken (c: int64) : int64 = Raw.rd64 (c + 24L) &&& rtCellTokenMask

/// Spawn (rt_heap.fs graph copy, parent's context): the kind's adopt for a copied owner.
let rtKindAdopt (kind: int) (token: int64) (child: Pid) =
    let a = rtKindTab.[2 * kind + 1]
    if a <> 0L then
        let _ = callClosure1 (Raw.word a) (Raw.word ((token <<< 8) ||| int64 (int child &&& 0xFF)))
        ()

/// Run the release of every cell whose owner died (or whose proc is exiting). Returns how many.
let cleanersDrain () : int =
    let ctx = int64 (ctxSelfAddr ())
    // no cleaner table, no cells (the kernel ctx: its words past 224 are not ctx memory)
    let mutable c = if Raw.rd64 (ctx + 200L) = 0L then 0L else Raw.rd64 (ctx + rtCellPendOff)
    if c <> 0L then Raw.wr64 (ctx + rtCellPendOff) 0L
    let mutable n = 0
    while c <> 0L do
        let nx = Raw.rd64 (c + 16L)
        let r = rtKindTab.[2 * rtCellKind c]
        if r <> 0L then
            let _ = callClosure1 (Raw.word r) (Raw.word (rtCellToken c))
            ()
        rtCellPut c
        n <- n + 1
        c <- nx
    rtCellsDrained <- rtCellsDrained + n
    n
/// Bytes of out-of-heap data that the running proc's heap objects keep alive (e.g. bufs under
/// cleaners): + when taken, - on release; never below 0. fsc: counted in the proc's GC stats
/// (gst+480, reset by each collection); the policy collects at the next safe point once they pass
/// its threshold. The kernel ctx (no cleaner table) is not counted.
let gcPressureAdd (bytes: int64<bytes>) =
    let ctx = int64 (ctxSelfAddr ())
    if Raw.rd64 (ctx + 200L) <> 0L then
        let v = Raw.rd64 (ctx + 2048L + 480L) + int64 bytes
        Raw.wr64 (ctx + 2048L + 480L) (if v < 0L then 0L else v)

/// Cleaners alive in every heap (fsc: live cells, one per cleaner).
let gcCleanersLiveAll () : int = rtCellsLive

/// cleanersDrain for statement positions (the safe points in rt_heap.fs).
let rtCleanersRun () =
    let _ = cleanersDrain ()
    ()

let mutable rtAdoptFails = 0

/// The copy of `old` in a spawn copy table ((old, new) pairs of 16 bytes), 0 = not copied.
let rtCopyLookup (table: int64) (count: int) (old: int64) : int64 =
    let mutable i = 0L
    let mutable r = 0L
    while r = 0L && i < int64 count do
        if Raw.rd64 (table + i * 16L) = old then r <- Raw.rd64 (table + i * 16L + 8L)
        i <- i + 1L
    r

/// Spawn adoption (rt_heap.fs graph copy, parent's context, child not running yet): every
/// cleaner of the parent whose owner was copied (copy table: (old, new) pairs) gets its kind's
/// adopt and a cleaner on the copy in the child's table (childCtx). Allocates nothing.
let rtCleanersAdopt (childCtx: int64) (table: int64) (count: int) =
    let ctx = int64 (ctxSelfAddr ())
    let tb = Raw.rd64 (ctx + 200L)
    let n = Raw.rd64 (ctx + 208L)
    let child = int (Raw.rd64 (childCtx + 2048L + 104L)) * 1<pid>   // gst pid
    let mutable i = 0L
    while tb <> 0L && i < n do
        let owner = Raw.rd64 (tb + i * 16L)
        let cb = Raw.rd64 (tb + i * 16L + 8L)
        if owner <> 8L && rtIsCell cb then             // 8 = pin mark
            let copy = rtCopyLookup table count owner
            if copy <> 0L then
                rtKindAdopt (rtCellKind cb) (rtCellToken cb) child
                if not (rtCleanerAddTo childCtx copy (rtCellToken cb) (rtCellKind cb)) then
                    rtAdoptFails <- rtAdoptFails + 1
        i <- i + 1L
#endif

// ============================================================================
// F# entries (stubs.fsi's native-entry contract; here because they need the root table)
// SysV; args RDI, RSI; result RAX; DF clear; XMM clobbered; f runs on its creator's heap,
// pinned in a root slot; an uncaught throw returns 0. If the entry can interrupt or re-enter its
// own heap, f must be [<NoAlloc>] and must not throw.
// ============================================================================
#if RBT
// A 48-byte stub block: [thunk 28][pad][record: ctx @32, root index @40]. The thunk shifts the
// caller's args (rbt closure_thunk_write), so a stub calls it like any SysV function.
let rtEntryNew (index: int) : CodePtr =
    let c = stubInstall "fsharpEntry" (Array.zeroCreate 48) []
    let k = int64 c
    Raw.wr64 (k + 32L) (Raw.ctxBase ())
    Raw.wr64 (k + 40L) (int64 index)
    Raw.closureThunkWrite k (k + 32L)
    c
let fsharpEntry1 (name: string) ([<NoAllocArg>] f: int64 -> int64) : CodePtr =
    let s = rootAlloc<int64 -> int64> ()
    rootSet s f
    rtEntryNew s.Index
let fsharpEntry2 (name: string) ([<NoAllocArg>] f: int64 -> int64 -> int64) : CodePtr =
    let s = rootAlloc<int64 -> int64 -> int64> ()
    rootSet s f
    rtEntryNew s.Index
/// A unit handler as an entry (ISRs): rt_closure_entry passes RDI as its unit argument; RAX is
/// whatever the handler leaves.
let rtFsharpEntryUnit (name: string) ([<NoAllocArg>] f: unit -> unit) : CodePtr =
    let s = rootAlloc<unit -> unit> ()
    rootSet s f
    rtEntryNew s.Index
let fsharpEntryFree (c: CodePtr) : unit =
    let index = int (Raw.rd64 (int64 c + 40L))
    rootFree ({ Index = index } : RootSlot<int64>)
    stubFree c
#else
let fsharpEntry1 (name: string) ([<NoAllocArg>] f: int64 -> int64) : CodePtr = failwith "RB8: rt fsharpEntry1 (fsc)"
let fsharpEntry2 (name: string) ([<NoAllocArg>] f: int64 -> int64 -> int64) : CodePtr = failwith "RB8: rt fsharpEntry2 (fsc)"
let rtFsharpEntryUnit (name: string) ([<NoAllocArg>] f: unit -> unit) : CodePtr = failwith "RB8: rt fsharpEntry (fsc)"
let fsharpEntryFree (c: CodePtr) : unit = failwith "RB8: rt fsharpEntryFree (fsc)"
#endif

/// ISR that runs an F# handler: a NAMED [<NoAlloc>] function (it may interrupt its own heap: no
/// allocation, no throw).
let isrFsharp (vector: int<vector>) ([<NoAllocArg>] handler: unit -> unit) : unit =
    isrEntryStub vector (rtFsharpEntryUnit "isr" handler)

// ============================================================================
// CPU exceptions (stubs.fs excStubInstall): an uncaught F# exception in a native proc ends in
// ud2 (#UD) and a CPU fault anywhere lands here; both become an OS panic naming the vector, RIP and
// the proc. Runs on the kernel heap, possibly while the faulting heap is mid-operation: no
// allocation, no throw. Isolated (ring-3) procs: kill and reschedule comes with S4; today a panic too.
// ============================================================================
#if RBT
/// The proc whose heap context is ctx (0 = the kernel or not a proc's heap).
let procOfContext (ctx: int64) : Pid =
    let mutable found = 0
    let mutable i = 1
    while found = 0 && i < rtMaxPids do
        let r = rtProcRec i
        if Raw.rd64 r <> rtProcFree && Raw.rd64 (r + 8L) = ctx then found <- i
        i <- i + 1
    found * 1<pid>
/// The heap context the faulting code ran on, from its R14 (the frame's +0).
let rtCtxOfR14 (r14: int64) : int64 = r14 - rtCtxBytes
let rtProcNameAt (pid: int) (i: int) : int = Raw.rd8 (rtProcRec pid + 80L + int64 i)
#else
let procOfContext (ctx: int64) : Pid = 0<pid>                   // fsc: RB8 (fsc procs keep R14 = ctx)
let rtCtxOfR14 (r14: int64) : int64 = r14
let rtProcNameAt (pid: int) (i: int) : int = 0
#endif

// The panic writer: raw polled COM1 (the boot console, base.fs com1), no lock, no hook, no
// allocation, so it works from a fault taken anywhere, even inside putc holding the line lock.
let rtPanicUart : IoPort = ioPortOf 0x3F8
let rtPanicPutc (c: int) : unit =
    let mutable spins = 100000
    while spins > 0 && (ioRd8 rtPanicUart 5<regoff> &&& 0x20) = 0 do spins <- spins - 1
    ioWr8 rtPanicUart 0<regoff> c
/// Up to 8 ASCII bytes packed little-endian in a word (stops at a 0 byte): panic text without
/// strings, whose reads may throw (and so allocate) under rbt.
let rtPanicPutW (w: int64) : unit =
    let mutable v = w
    let mutable k = 0
    while k < 8 && (v &&& 0xFFL) <> 0L do
        rtPanicPutc (int (v &&& 0xFFL))
        v <- v >>> 8
        k <- k + 1

let rtPanicHexDigit (d: int) : int = if d < 10 then 48 + d else 87 + d
let rtPanicPutHex (v: int64) : unit =
    rtPanicPutc 48
    rtPanicPutc 120
    let mutable sh = 60
    while sh >= 0 do
        rtPanicPutc (rtPanicHexDigit (int ((v >>> sh) &&& 0xFL)))
        sh <- sh - 4
let rtPanicPutDec (v: int) : unit =
    if v < 0 then rtPanicPutc 45
    let n = if v < 0 then -(int64 v) else int64 v
    let mutable div = 1L
    while div <= n / 10L do div <- div * 10L
    while div > 0L do
        rtPanicPutc (48 + int ((n / div) % 10L))
        div <- div / 10L

/// The exception's mnemonic, packed for rtPanicPutW.
let rtExcName (v: int) : int64 =
    if v = 0 then 0x454423L   // #DE
    elif v = 1 then 0x424423L   // #DB
    elif v = 2 then 0x494D4EL   // NMI
    elif v = 3 then 0x504223L   // #BP
    elif v = 4 then 0x464F23L   // #OF
    elif v = 5 then 0x524223L   // #BR
    elif v = 6 then 0x445523L   // #UD
    elif v = 7 then 0x4D4E23L   // #NM
    elif v = 8 then 0x464423L   // #DF
    elif v = 10 then 0x535423L   // #TS
    elif v = 11 then 0x504E23L   // #NP
    elif v = 12 then 0x535323L   // #SS
    elif v = 13 then 0x504723L   // #GP
    elif v = 14 then 0x465023L   // #PF
    elif v = 16 then 0x464D23L   // #MF
    elif v = 17 then 0x434123L   // #AC
    elif v = 18 then 0x434D23L   // #MC
    elif v = 19 then 0x4D5823L   // #XM
    elif v = 20 then 0x455623L   // #VE
    elif v = 21 then 0x504323L   // #CP
    else 0x43584523L

/// A CPU exception (ctx 0 / an unknown ctx = the kernel): "[PANIC] #UD (vector 6) err=.. rip=.. in proc NAME (pid N)", then this CPU
/// halts with interrupts off. frame = the CPU's interrupt frame (+0 RIP, +8 CS, +16 RFLAGS, +24 RSP,
/// +32 SS); ctx = the faulting code's heap context (procOfContext's argument).
[<NoAlloc>]
let onCpuException (vector: int) (err: int64) (frame: KPtr) (ctx: int64) : unit =
    let pid = int (procOfContext ctx)
    rtPanicPutW 0x43494E41505B0A0DL   // "\r\n[PANIC"
    rtPanicPutW 0x205DL   // "] "
    rtPanicPutW (rtExcName vector)
    rtPanicPutW 0x726F746365762820L   // " (vector"
    rtPanicPutW 0x20L   // " "
    rtPanicPutDec vector
    rtPanicPutW 0x3D7272652029L   // ") err="
    rtPanicPutHex err
    rtPanicPutW 0x3D70697220L   // " rip="
    rtPanicPutHex (kRd64 frame 0<bytes>)
    if pid = 0 then
        rtPanicPutW 0x20656874206E6920L   // " in the "
        rtPanicPutW 0x6C656E72656BL   // "kernel"
    else
        rtPanicPutW 0x636F7270206E6920L   // " in proc"
        rtPanicPutW 0x20L   // " "
        let mutable i = 0
        while i < 15 && rtProcNameAt pid i <> 0 do
            rtPanicPutc (rtProcNameAt pid i)
            i <- i + 1
        rtPanicPutW 0x206469702820L   // " (pid "
        rtPanicPutDec pid
        rtPanicPutW 0x29L   // ")"
    if (kRd64 frame 8<bytes> &&& 3L) = 3L then
        rtPanicPutW 0x3320676E69725B20L   // " [ring 3"
        rtPanicPutW 0x5DL   // "]"
    rtPanicPutW 0xA0DL   // "\r\n"
    Raw.cli ()
    while true do Raw.hlt ()

/// The stub's entry: (vector, stub frame: +0 faulting R14, +8 error code or 0, +16 the CPU frame).
[<NoAlloc>]
let rtExcEntry (vector: int64) (sf: int64) : int64 =
    onCpuException (int vector) (Raw.rd64 (sf + 8L)) (kptrOf (sf + 16L)) (rtCtxOfR14 (Raw.rd64 sf))
    0L

/// Install the exception stubs for vectors 0..31 (proc.fs idtInit, after stubsInit).
let excStubsInstall () : unit =
    let entry = fsharpEntry2 "cpuException" rtExcEntry
    for v in 0 .. 31 do excStubInstall (v * 1<vector>) entry
