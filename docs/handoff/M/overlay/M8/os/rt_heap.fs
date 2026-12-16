[<AutoOpen>]
module RtHeap

// Runtime-aware: per-process GC heaps (sizing, growth, pause stats, the GC
// shim) and the closure-graph copy into a child heap at spawn. Moved
// verbatim from os/ipc.fs (track M); owners RB3 + RB7 (layer v1: only
// rt*.fs know the runtime). Compiled right after ipc.fs: it uses the buf
// API (bufCleanerAdd, bufAdoptFor, bufGcNow, ...).

// ============================================================================
// Per-process GC heaps: sizing, growth, pause stats (track M)
// ============================================================================
// A spawned proc's ctx page (4 KiB) starts with the compiler's runtime
// context (its size is rt.fs's business); bytes 2048.. hold this section's
// per-process state and 3072..4095 a ring of the last 128 collections.
//
// The proc's GC trampoline (ctx+72) is gcShimCode (raw x86, no F#, no heap):
// it times the real collector with RDTSC and records each collection as one
// 64-bit sample  idle<<63 | live<<32 | ticks  in the ring. Everything else
// (stats, budgets, growth decisions, freeing retired semispaces) runs in F#
// at safe points: when the proc blocks (sync) or yields (gcSafePoint).
//
// Growth: the policy keeps live <= 1/2 of a semispace by preparing a bigger
// pair (gcGrowPrep: the next collection copies into a 2x to-space, the shim
// then swaps in a matching 2x to-space). For bursts between safe points it
// also keeps a reserve pair (2x): if an allocation still does not fit right
// after a collection (no progress), the shim switches to the reserve on its
// own and collects again. No reserve (cap reached / no memory) = trap with
// ctx GC-active set: the panic screen says "GC heap exhausted".
//
// The collector traps when *everything* in from-space survives (it cannot
// tell a full to-space from a grown one), so the shim first bumps the alloc
// pointer over a 16-byte dead gap (allocEnd is kept 16 bytes short).
//
// Rule: GC heaps hold structure (records, DUs, lists, closures, small
// strings). Bulk data lives in bufs (below). gcBigLimit flags violations:
// survivors larger than the limit are counted per proc (gstBigCount/Max).

[<Literal>]
let gstBase = 2048
[<Literal>]
let gstCount = 0
[<Literal>]
let gstTotal = 8
[<Literal>]
let gstMax = 16
[<Literal>]
let gstLastLive = 24
[<Literal>]
let gstMaxLive = 32
[<Literal>]
let gstGrows = 40
[<Literal>]
let gstSmId = 48
[<Literal>]
let gstRbp = 56
[<Literal>]
let gstPostAp = 64
[<Literal>]
let gstLastPause = 72
[<Literal>]
let gstMaxSize = 80
[<Literal>]
let gstAllocTotal = 88
[<Literal>]
let gstIdle = 96
[<Literal>]
let gstPid = 104
[<Literal>]
let gstShrinks = 112
[<Literal>]
let gstHookOn = 120
[<Literal>]
let gstPendA = 128
[<Literal>]
let gstPendB = 136
[<Literal>]
let gstOldSize = 144
[<Literal>]
let gstHotCount = 152
[<Literal>]
let gstHotMax = 160
[<Literal>]
let gstBigCount = 168
[<Literal>]
let gstBigMax = 176
[<Literal>]
let gstBigKind = 184
[<Literal>]
let gstStartSize = 192
[<Literal>]
let gstHotTotal = 200
[<Literal>]
let gstBudget = 208      // pause budget in TSC ticks (0 = none)
[<Literal>]
let gstOver = 216        // collections that exceeded the budget
[<Literal>]
let gstLiveSum = 224     // sum of live bytes over all collections
[<Literal>]
let gstLiveWarn = 232    // live set exceeded what the budget allows (count)
[<Literal>]
let gstIdleDiv = 240     // idle-collect threshold: heap occupancy in percent (name kept)
[<Literal>]
let gstStackPages = 248  // (proc.fs)
[<Literal>]
let gstAcct = 256        // samples accounted so far
[<Literal>]
let gstIdleF = 264       // shim: 1 = idle entry
[<Literal>]
let gstRaw = 272         // shim: collections recorded
[<Literal>]
let gstRet1 = 280        // shim: retired from-space (gstOldSize bytes)
[<Literal>]
let gstRet2 = 288        // shim: retired to-space (gstOldSize bytes)
[<Literal>]
let gstResA = 296        // reserve pair for no-progress growth
[<Literal>]
let gstResB = 304
[<Literal>]
let gstResSize = 312
[<Literal>]
let gstNoProg = 320      // shim: reserve used (no-progress growth)
[<Literal>]
let gstPauseTotalAll = 328
[<Literal>]
let gstRetN = 392        // shim: retired regions queued (addr, bytes) x 4 at gstRetQ
[<Literal>]
let gstRetQ = 400
[<Literal>]
let gstIdleFreed = 464   // bytes freed by idle collections (sum)
[<Literal>]
let gstIdleSkip = 472    // safe points that did not collect (below threshold)
[<Literal>]
let gstBufPress = 480    // cleaner-tracked buf bytes since the last collection
[<Literal>]
let gstGcEpoch = 488     // bufGcEpoch seen at the last collection
[<Literal>]
let gstPressGcs = 496    // collections forced by buf pressure
[<Literal>]
let gstBoundGcs = 504    // collections at gcBoundary hints
[<Literal>]
let gstBoundLive = 512   // sum of live bytes found at boundary collections
[<Literal>]
let gstBoundSkip = 520   // boundary hints that did not collect
[<Literal>]
let gstBoundPct = 528    // boundary threshold: heap occupancy in percent
[<Literal>]
let gstSerial = 544      // spawn serial of this proc (0 = kernel); ringCreate reads ctx+2592
// buf capabilities (literal offsets in the buf code, which precedes these)
[<Literal>]
let gstCapStrict = 584   // 1 = this proc follows the capability rules (bufCapStrict)
[<Literal>]
let gstCapImplicit = 592 // capability violations carried out implicitly (audit)
[<Literal>]
let gstCapDenied = 600   // capability violations denied
[<Literal>]
let gstSamples = 1024    // 128 x 8 bytes
[<Literal>]
let gcGap = 16
[<Literal>]
let gcShimEntryB = 16

// Default semispace for spawn (0 = this). 256 KiB until the compiler stops
// scanning stale caller-frame slots (K); then 16 KiB (small heaps grow on
// demand: see gcPolicy). spawnWith takes an explicit size.
let mutable gcMinHeapBytes = 16384          // default semispace for spawn (grows on demand)
let mutable gcMaxHeapBytes = 16 * 1048576   // growth cap per semispace
let mutable gcReserveMax = 1048576          // keep a reserve pair up to this semispace size
let mutable gcBigLimit = 4096               // "bulk data in a GC heap" detector (0 = off)
let mutable gcShimPage = 0
let mutable gcCheneyAddr = 0
// Track M demo/benchmark entry hook (the kernel calls it once after spawning
// the drivers; no-op unless something sets it).
let mutable mprocHook : unit -> unit = fun () -> ()
// Track M demo/benchmark entry (os/mbench.fs sets it when linked; the kernel
// calls it once after spawning the drivers).

let gcShimCode = [| 0x49; 0xC7; 0x86; 0x08; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xE9; 0x1E; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x08; 0x09; 0x00; 0x00; 0x01; 0x00; 0x00; 0x00; 0x48; 0xC7; 0xC7; 0xFF; 0xFF; 0xFF; 0xFF; 0x49; 0x8B; 0xB6; 0x38; 0x08; 0x00; 0x00; 0xE9; 0x00; 0x00; 0x00; 0x00; 0x53; 0x41; 0x55; 0x41; 0x57; 0x48; 0x89; 0xFB; 0x49; 0x89; 0xF5; 0x49; 0x83; 0xBE; 0x08; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x85; 0xD1; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x10; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x84; 0xC3; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x00; 0x00; 0x00; 0x00; 0x49; 0x3B; 0x86; 0x40; 0x08; 0x00; 0x00; 0x0F; 0x85; 0xAF; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x80; 0x08; 0x00; 0x00; 0x00; 0x0F; 0x85; 0xA1; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x28; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x84; 0x9C; 0x01; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x88; 0x09; 0x00; 0x00; 0x02; 0x0F; 0x8F; 0x8E; 0x01; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x20; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x90; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x96; 0x88; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE2; 0x04; 0x49; 0x89; 0x8C; 0x16; 0x90; 0x09; 0x00; 0x00; 0x49; 0x89; 0x84; 0x16; 0x98; 0x09; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x88; 0x09; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x28; 0x09; 0x00; 0x00; 0x49; 0x89; 0x86; 0x18; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x80; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x30; 0x09; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x88; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x38; 0x09; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x20; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x28; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x30; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x40; 0x09; 0x00; 0x00; 0x49; 0x83; 0x06; 0x10; 0x0F; 0x31; 0x48; 0xC1; 0xE2; 0x20; 0x48; 0x09; 0xD0; 0x49; 0x89; 0xC7; 0x48; 0x89; 0xDF; 0x4C; 0x89; 0xEE; 0x48; 0xB8; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xFF; 0xD0; 0x48; 0x89; 0xC3; 0x0F; 0x31; 0x48; 0xC1; 0xE2; 0x20; 0x48; 0x09; 0xD0; 0x4C; 0x29; 0xF8; 0x49; 0x89; 0xC7; 0x49; 0x8B; 0x86; 0x80; 0x08; 0x00; 0x00; 0x48; 0x85; 0xC0; 0x0F; 0x84; 0x5E; 0x00; 0x00; 0x00; 0x49; 0x3B; 0x46; 0x10; 0x0F; 0x85; 0x54; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x90; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x96; 0x88; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE2; 0x04; 0x49; 0x89; 0x8C; 0x16; 0x90; 0x09; 0x00; 0x00; 0x49; 0x89; 0x84; 0x16; 0x98; 0x09; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x88; 0x09; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x88; 0x08; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x80; 0x08; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x88; 0x08; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x10; 0x00; 0x00; 0x00; 0x49; 0x03; 0x46; 0x20; 0x48; 0x83; 0xE8; 0x10; 0x49; 0x89; 0x86; 0x08; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x00; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x40; 0x08; 0x00; 0x00; 0x44; 0x89; 0xF8; 0x48; 0x89; 0xD9; 0x48; 0xC1; 0xE1; 0x20; 0x48; 0x09; 0xC8; 0x49; 0x8B; 0x8E; 0x08; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE1; 0x3F; 0x48; 0x09; 0xC8; 0x49; 0x8B; 0x96; 0x10; 0x09; 0x00; 0x00; 0x48; 0x89; 0xD1; 0x81; 0xE1; 0x7F; 0x00; 0x00; 0x00; 0x49; 0x89; 0x84; 0xCE; 0x00; 0x0C; 0x00; 0x00; 0x48; 0xFF; 0xC2; 0x49; 0x89; 0x96; 0x10; 0x09; 0x00; 0x00; 0x41; 0x5F; 0x41; 0x5D; 0x5B; 0xC3; 0x49; 0xC7; 0x86; 0xA0; 0x00; 0x00; 0x00; 0x01; 0x00; 0x00; 0x00; 0x0F; 0x0B |]

let gcStatAt (ctx: int) (off: int) = ptrRead64 (ctx + gstBase + off)
let gcStatSetAt (ctx: int) (off: int) (v: int) = ptrWrite64 (ctx + gstBase + off) v
let gcStatAddAt (ctx: int) (off: int) (v: int) = gcStatSetAt ctx off (gcStatAt ctx off + v)

let gcFreeRegion (addr: int) (bytes: int) =
    if addr <> 0 then
        let mutable i = 0
        while i < bytes do
            pageFree (addr + i)
            i <- i + 4096

// The real collector: gcRealCollector (base.fs; set by panicInit before the
// kernel's own ctx+72 becomes a UD2 stub: PID 0 never collects). Falls back
// to ctx+72 for images that still have the collector there.
// Shim page: +0 code (entry A = slow path, +16 entry B = idle), +1024 fake
// closure [0][entry B] for callRaw0, +1056 fake closure [0][rbp stub],
// +1088 rbp stub (mov rax, rbp; ret).
let gcHeapInit () =
    spinLock ipcInitLock
    gcCheneyAddr <- if gcRealCollector <> 0 then gcRealCollector else ctxRead64 ctxGcTrampoline
    if gcCheneyAddr <> 0 && gcShimPage = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            memzero pg 4096
            let code = gcShimCode
            let mutable i = 0
            while i < Array.length code do
                ptrWrite8 (pg + i) code.[i]
                i <- i + 1
            ptrWrite64 (pg + 304) gcCheneyAddr      // movabs rax, collector
            ptrWrite64 (pg + 1032) (pg + gcShimEntryB)
            ptrWrite64 (pg + 1064) (pg + 1088)
            ptrWrite8 (pg + 1088) 0x48
            ptrWrite8 (pg + 1089) 0x89
            ptrWrite8 (pg + 1090) 0xE8
            ptrWrite8 (pg + 1091) 0xC3
            gcShimPage <- pg
    spinUnlock ipcInitLock

// --- accounting (F#, at safe points) ----------------------------------------

// Cost model for pause budgets: collection cycles per live byte, x256,
// measured from every collection with a non-trivial live set.
let mutable gcCostTsc = 0
let mutable gcCostLive = 0
let gcCyclesPerLiveByteX256 () =
    if gcCostLive > 0 then (gcCostTsc * 256) / gcCostLive else 0
// Largest live set (bytes) whose collection fits `budget` TSC ticks.
let gcMaxLiveFor (budget: int) =
    let c = gcCyclesPerLiveByteX256 ()
    if c > 0 then (budget * 256) / c else 0

let gcAccountOne (ctx: int) (smp: int) =
    let dt = smp &&& ((1 <<< 32) - 1)
    let live = (smp >>> 32) &&& 0x7FFFFFFF
    let idle = (smp >>> 63) &&& 1
    gcStatAddAt ctx gstCount 1
    gcStatAddAt ctx gstTotal dt
    gcStatSetAt ctx gstLastPause dt
    gcStatSetAt ctx gstLastLive live
    gcStatAddAt ctx gstLiveSum live
    if dt > gcStatAt ctx gstMax then gcStatSetAt ctx gstMax dt
    if live > gcStatAt ctx gstMaxLive then gcStatSetAt ctx gstMaxLive live
    if idle = 1 then gcStatAddAt ctx gstIdle 1
    else
        gcStatAddAt ctx gstHotCount 1
        gcStatAddAt ctx gstHotTotal dt
        if dt > gcStatAt ctx gstHotMax then gcStatSetAt ctx gstHotMax dt
    if live >= 1024 then
        gcCostTsc <- gcCostTsc + dt
        gcCostLive <- gcCostLive + live
    let b = gcStatAt ctx gstBudget
    if b > 0 then
        if dt > b then gcStatAddAt ctx gstOver 1
        let m = gcMaxLiveFor b
        if m > 0 && live > m then gcStatAddAt ctx gstLiveWarn 1

let gcAccount (ctx: int) =
    let raw = gcStatAt ctx gstRaw
    let mutable a = gcStatAt ctx gstAcct
    if raw - a > 128 then a <- raw - 128
    while a < raw do
        gcAccountOne ctx (ptrRead64 (ctx + gstBase + gstSamples + (a &&& 127) * 8))
        a <- a + 1
    gcStatSetAt ctx gstAcct raw

// --- bulk-data detector: walk survivors [from, allocPtr) ---------------------

// Same rules as the runtime's objectSizeAt (slot count 0xFFFF = big
// array/string: the real count is in slot 0).
let gcObjSize (a: int) =
    let kind = ptrRead8 a
    let slots0 = ptrRead16 (a + 2)
    let slots =
        if slots0 <> 0xFFFF then slots0
        elif kind = 3 then 1 + ptrRead64 (a + 8)
        elif kind = 4 then ptrRead64 (a + 8)
        else slots0
    if kind = 4 then 16 + ((slots + 8) &&& ~~~7)
    else
        let raw = 8 + slots * 8
        if raw < 16 then 16 else raw

let gcBigScan (ctx: int) =
    let lim = gcBigLimit
    if lim > 0 then
        let mutable p = ptrRead64 (ctx + ctxYoungFromBase)
        let e = gcStatAt ctx gstPostAp
        while p < e do
            let sz = gcObjSize p
            if sz > lim then
                gcStatAddAt ctx gstBigCount 1
                if sz > gcStatAt ctx gstBigMax then
                    gcStatSetAt ctx gstBigMax sz
                    gcStatSetAt ctx gstBigKind (ptrRead8 p)
            p <- p + sz

// --- growth policy (F#, between collections) ------------------------------------

let gcFreeRetired (ctx: int) =
    let n = gcStatAt ctx gstRetN
    let mutable i = 0
    while i < n do
        gcFreeRegion (gcStatAt ctx (gstRetQ + i * 16)) (gcStatAt ctx (gstRetQ + i * 16 + 8))
        i <- i + 1
    gcStatSetAt ctx gstRetN 0

let gcAllocPair (ctx: int) (size: int) : int =
    let a = pageAllocContiguous (size / 4096)
    if a = 0 then 0
    else
        let b = pageAllocContiguous (size / 4096)
        if b = 0 then
            gcFreeRegion a size
            0
        else
            gcStatSetAt ctx gstResA a
            gcStatSetAt ctx gstResB b
            gcStatSetAt ctx gstResSize size
            1

let gcDropReserve (ctx: int) =
    let sz = gcStatAt ctx gstResSize
    gcFreeRegion (gcStatAt ctx gstResA) sz
    gcFreeRegion (gcStatAt ctx gstResB) sz
    gcStatSetAt ctx gstResA 0
    gcStatSetAt ctx gstResB 0
    gcStatSetAt ctx gstResSize 0

// Keep a reserve pair of twice the current semispace (small heaps only).
let gcEnsureReserve (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let want = size * 2
    if gcStatAt ctx gstResA <> 0 && gcStatAt ctx gstResSize <> want then gcDropReserve ctx
    if gcStatAt ctx gstResA = 0 && want <= gcMaxHeapBytes && size <= gcReserveMax then
        let _ = gcAllocPair ctx want
        ()

// Make the next collection copy into a fresh semispace of newSize (grow or
// shrink): pair A/B allocated, current to-space freed (unused between
// collections), to-space := A. The shim swaps in B after that collection.
let gcResizePrep (ctx: int) (newSize: int) : int =
    if gcStatAt ctx gstPendA <> 0 then 0
    else
        let a = pageAllocContiguous (newSize / 4096)
        if a = 0 then 0
        else
            let b = pageAllocContiguous (newSize / 4096)
            if b = 0 then
                gcFreeRegion a newSize
                0
            else
                let oldSize = ptrRead64 (ctx + ctxYoungSize)
                gcFreeRegion (ptrRead64 (ctx + ctxYoungToBase)) oldSize
                gcStatSetAt ctx gstOldSize oldSize
                ptrWrite64 (ctx + ctxYoungToBase) a
                ptrWrite64 (ctx + ctxYoungSize) newSize
                gcStatSetAt ctx gstPendB b
                gcStatSetAt ctx gstPendA a
                1

// Size of the current from-space. While a resize is pending (gstPendA set)
// ctxYoungSize already holds the NEW size (to-space), but from-space is still
// the old one (gstOldSize): ranges over from-space must use this.
let gcFromSize (ctx: int) : int =
    if gcStatAt ctx gstPendA <> 0 then gcStatAt ctx gstOldSize else ptrRead64 (ctx + ctxYoungSize)

let gcPolicy (ctx: int) =
    gcAccount ctx
    gcFreeRetired ctx
    let size = ptrRead64 (ctx + ctxYoungSize)
    if size > gcStatAt ctx gstMaxSize then gcStatSetAt ctx gstMaxSize size
    if gcStatAt ctx gstPendA = 0 && gcStatAt ctx gstLastLive * 2 > size && size * 2 <= gcMaxHeapBytes then
        if gcResizePrep ctx (size * 2) = 1 then gcStatAddAt ctx gstGrows 1
    gcEnsureReserve ctx

// --- idle collection -------------------------------------------------------------
// Called by a proc about to block (sync): collects through the shim's idle
// entry. The collector scans the callers' frames (rbp of this frame, no
// stack map of its own: this frame holds no heap references). Shrinks a
// heap whose live set has fallen below 1/8 (only when what is allocated
// now surely fits the smaller to-space).

let gcIdleShrink (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let half = size / 2
    let used = ptrRead64 (ctx + ctxAllocPtr) - ptrRead64 (ctx + ctxYoungFromBase)
    if half >= gcStatAt ctx gstStartSize && gcStatAt ctx gstLastLive * 8 < size && used + 2 * gcGap < half then
        if gcResizePrep ctx half = 1 then gcStatAddAt ctx gstShrinks 1

let mutable gcDebugPid = -1
let gcDebugLine (ctx: int) (tag: int) =
    putc tag
    putS " from="
    putx (ptrRead64 (ctx + ctxYoungFromBase))
    putS " to="
    putx (ptrRead64 (ctx + ctxYoungToBase))
    putS " size="
    putd (ptrRead64 (ctx + ctxYoungSize))
    putS " ap="
    putx (ptrRead64 (ctx + ctxAllocPtr))
    putS " end="
    putx (ptrRead64 (ctx + ctxAllocEnd))
    putS " post="
    putx (gcStatAt ctx gstPostAp)
    putS " pend="
    putx (gcStatAt ctx gstPendA)
    putS " raw="
    putd (gcStatAt ctx gstRaw)
    nl ()

let gcIdleCollect () =
    let ctx = ctxSelfAddr ()
    let rbp = callRaw0 (gcShimPage + 1056)
    gcStatSetAt ctx gstRbp rbp
    gcIdleShrink ctx
    if gcStatAt ctx gstPid = gcDebugPid then gcDebugLine ctx 71
    let before = ptrRead64 (ctx + ctxAllocPtr) - ptrRead64 (ctx + ctxYoungFromBase)
    let _ = callRaw0 (gcShimPage + 1024)
    bufDrainReleases ()
    gcPolicy ctx
    let freed = before - gcStatAt ctx gstLastLive
    if freed > 0 then gcStatAddAt ctx gstIdleFreed freed
    gcStatSetAt ctx gstBufPress 0
    gcStatSetAt ctx gstGcEpoch bufGcEpoch
    gcBigScan ctx

// Percent of the free room left after the last collection (semispace minus
// survivors) that has been allocated since. Thresholds use this, not raw
// occupancy: with a live set above the threshold, raw occupancy would ask
// for a collection at every safe point and each would free almost nothing.
let gcAllocPct (ctx: int) : int =
    let size = gcFromSize ctx
    let ap = ptrRead64 (ctx + ctxAllocPtr)
    let from = ptrRead64 (ctx + ctxYoungFromBase)
    let post0 = gcStatAt ctx gstPostAp
    let post = if post0 >= from && post0 <= ap then post0 else from
    let room = size - (post - from)
    if room <= 0 then 100 else ((ap - post) * 100) / room

// Safe point (sync, yield): account, run the growth policy, and collect now
// only when it is worth it: at least gstIdleDiv percent of the room left
// after the last collection has been allocated since (gcAllocPct). Then the next
// burst of work starts with an empty nursery; below the threshold a block
// or wake costs no collection (a proc with a tiny live set and a little
// allocation per wake used to collect on almost every block).
let gcSafePoint (idleOk: int) =
    if gcShimPage <> 0 then
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn = 1 then
            bufDrainReleases ()
            gcPolicy ctx
            if idleOk = 1 then
                let press = gcStatAt ctx gstBufPress
                let bufWants = if press > 0 && (press >= bufPressBytes || gcStatAt ctx gstGcEpoch <> bufGcEpoch) then 1 else 0
                if bufWants = 1 then
                    gcStatAddAt ctx gstPressGcs 1
                    bufPressGcs <- bufPressGcs + 1
                    gcIdleCollect ()
                elif gcAllocPct ctx >= gcStatAt ctx gstIdleDiv then gcIdleCollect ()
                else gcStatAddAt ctx gstIdleSkip 1

let gcIdleMaybe () = gcSafePoint 1

// bufAlloc failed: collect now if this is a GC'd proc (its dead BufRefs
// give their pages back), so bufAlloc can retry. 1 = collected.
// Boundary hint. A pipeline stage calls gcBoundary () at its natural
// quiescent point: after finishing a request/packet, before blocking for the
// next one. Its live set is smallest there (only persistent state), so a
// copying collection is nearly free and dropped BufRefs are released
// promptly. A hint, not a forced collection: it collects when >= gstBoundPct
// percent of the free room has been allocated (default 25, vs 50 at ordinary safe
// points), or when buf pressure asks for a collection. Boundaries then absorb
// most collections; allocation-triggered ones mid-request become rare.
let gcBoundaryWants (ctx: int) : int =
    let press = gcStatAt ctx gstBufPress
    let full = if gcAllocPct ctx >= gcStatAt ctx gstBoundPct then 1 else 0
    let pr = if press > 0 && (press >= bufPressBytes || gcStatAt ctx gstGcEpoch <> bufGcEpoch) then 1 else 0
    full ||| pr

let gcBoundary () =
    if gcShimPage <> 0 then
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn = 1 then
            bufDrainReleases ()
            gcPolicy ctx
            if gcBoundaryWants ctx = 1 then
                gcIdleCollect ()
                gcStatAddAt ctx gstBoundGcs 1
                gcStatAddAt ctx gstBoundLive (gcStatAt ctx gstLastLive)
            else gcStatAddAt ctx gstBoundSkip 1

// Extra [HEAP] fields: idle-GC usefulness and boundary-vs-other live bytes.
//   idle=<n> idlefreed=<avg bytes freed per idle GC> idleskip=<safe points
//   that did not collect> press=<buf-pressure GCs> bnd=<boundary GCs>/<skips>
//   bndlive=<avg live at boundary GCs> otherlive=<avg live at other GCs>
let gcHeapLineExtra (ctx: int) =
    let idle = gcStatAt ctx gstIdle
    let bn = gcStatAt ctx gstBoundGcs
    let other = gcStatAt ctx gstCount - bn
    putS " idlefreed="
    putd (if idle > 0 then gcStatAt ctx gstIdleFreed / idle else 0)
    putS " idleskip="
    putd (gcStatAt ctx gstIdleSkip)
    putS " press="
    putd (gcStatAt ctx gstPressGcs)
    putS " bnd="
    putd bn
    putS "/"
    putd (gcStatAt ctx gstBoundSkip)
    putS " bndlive="
    putd (if bn > 0 then gcStatAt ctx gstBoundLive / bn else 0)
    putS " otherlive="
    putd (if other > 0 then (gcStatAt ctx gstLiveSum - gcStatAt ctx gstBoundLive) / other else 0)
    putS " gctime="
    putd (gcStatAt ctx gstTotal)

let bufGcNowImpl () : int =
    if gcShimPage = 0 then 0
    else
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn <> 1 then 0
        else
            gcStatAddAt ctx gstPressGcs 1
            bufPressGcs <- bufPressGcs + 1
            gcIdleCollect ()
            1

bufGcNow <- fun () -> bufGcNowImpl ()

// Called by spawn for a fresh ctx page (zeroed, heap fields set).
let gcHeapSetup (ctx: int) (pid: int) (fromBase: int) (size: int) =
    if gcRealCollector <> 0 then ptrWrite64 (ctx + ctxGcTrampoline) gcRealCollector
    ptrWrite64 (ctx + gstBase + gstIdleDiv) 50   // idle-collect at >= 50% full
    ptrWrite64 (ctx + gstBase + gstBoundPct) 25  // gcBoundary at >= 25% full
    ptrWrite64 (ctx + gstBase + gstPid) pid
    ptrWrite64 (ctx + gstBase + gstMaxSize) size
    ptrWrite64 (ctx + gstBase + gstStartSize) size
    ptrWrite64 (ctx + gstBase + gstPostAp) fromBase
    if gcShimPage <> 0 then
        ptrWrite64 (ctx + ctxGcTrampoline) gcShimPage
        ptrWrite64 (ctx + ctxAllocEnd) (fromBase + size - gcGap)
        ptrWrite64 (ctx + gstBase + gstHookOn) 1
        gcEnsureReserve ctx

// Free a dead proc's heap regions (current pair, pending, reserve, retired).
let gcHeapFree (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let pa = gcStatAt ctx gstPendA
    // a pending resize: to-space (= PendA) and PendB have the new size, the
    // current from-space still has the old one
    let fromSize = if pa <> 0 then gcStatAt ctx gstOldSize else size
    gcFreeRegion (ptrRead64 (ctx + ctxYoungFromBase)) fromSize
    gcFreeRegion (ptrRead64 (ctx + ctxYoungToBase)) size
    if pa <> 0 then gcFreeRegion (gcStatAt ctx gstPendB) size
    gcStatSetAt ctx gstPendA 0
    gcFreeRetired ctx
    gcDropReserve ctx

// Pause budget for a proc (microseconds; 0 = none). Latency-critical procs
// idle-collect earlier (>= 25% full), leaving 3/4 of the semispace for the
// work between two blocks, so collections rarely land on their hot path.
let gcSetBudgetUs (ctx: int) (us: int) (tscPerUs: int) =
    let t = if tscPerUs > 0 then tscPerUs else 1000
    ptrWrite64 (ctx + gstBase + gstBudget) (us * t)
    if us > 0 then ptrWrite64 (ctx + gstBase + gstIdleDiv) 25
    if us > 0 then ptrWrite64 (ctx + gstBase + gstBoundPct) 10

// Percentile (0..100) of a proc's recorded pauses (last <= 128), by counting.
let gcSampleDt (ctx: int) (i: int) = ptrRead64 (ctx + gstBase + gstSamples + i * 8) &&& ((1 <<< 32) - 1)
let gcPausePct (ctx: int) (pct: int) : int =
    let n0 = gcStatAt ctx gstRaw
    let n = if n0 > 128 then 128 else n0
    if n = 0 then 0
    else
        let rank = (n * pct + 99) / 100
        let want = if rank < 1 then 1 else rank
        let mutable best = 0
        let mutable i = 0
        while i < n do
            let v = gcSampleDt ctx i
            let mutable below = 0
            let mutable j = 0
            while j < n do
                if gcSampleDt ctx j <= v then below <- below + 1
                j <- j + 1
            if below >= want then
                if best = 0 || v < best then best <- v
            i <- i + 1
        best

// ============================================================================
// Closure-graph copy into a child heap (spawn from a process)
// ============================================================================
// A closure made by a *process* lives in that process's heap, which its own
// collector moves and reuses. A child must not run off it: spawn copies the
// object graph reachable from the closure (pointer slots that point into the
// parent's semispace) into the child's from-space. Objects outside the
// parent's heap (kernel heap, statics) are shared as before. Message-passing
// semantics: captured mutable boxes are copied too, so parent and child do
// not share heap state. Forwarding uses a side table (the parent's objects
// are not touched), at most gcCopyMax objects.

[<Literal>]
let gcCopyMax = 1024
let mutable gcCopyTable = 0     // 2 pages: (old, new) pairs
let mutable gcCopyCount = 0

let gcCopyLookup (old: int) : int =
    let mutable i = 0
    let mutable r = 0
    while i < gcCopyCount && r = 0 do
        if ptrRead64 (gcCopyTable + i * 16) = old then r <- ptrRead64 (gcCopyTable + i * 16 + 8)
        i <- i + 1
    r

let gcCopyBytes (dst: int) (src: int) (n: int) =
    let mutable i = 0
    while i < n do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8

// A copied BufRef owns its own reference: retain it and register a cleaner
// in the child (gcCopyChildCtx).
let mutable gcCopyChildCtx = 0
let gcCopyAdoptBuf (obj: int) =
    let h = ptrRead64 (obj + 8)
    if bufValid h = 1 then
        // the child's own reference (its identity: the serial spawn wrote)
        bufAdoptFor h (ptrRead64 (gcCopyChildCtx + 2592))
        if bufCleanerAdd gcCopyChildCtx obj h = 0 then bufHoldFails <- bufHoldFails + 1

// Returns the copy's address, or 0 when out of room / table full.
let gcCopyOne (old: int) (freeAddr: int) (limit: int) : int =
    let known = gcCopyLookup old
    if known <> 0 then known
    else
        let sz = gcObjSize old
        let fp = ptrRead64 freeAddr
        if fp + sz > limit || gcCopyCount >= gcCopyMax then 0
        else
            gcCopyBytes fp old sz
            ptrWrite8 (fp + 4) 0
            if ptrRead16 (fp + 5) = bufRefTypeId then gcCopyAdoptBuf fp
            ptrWrite64 (gcCopyTable + gcCopyCount * 16) old
            ptrWrite64 (gcCopyTable + gcCopyCount * 16 + 8) fp
            gcCopyCount <- gcCopyCount + 1
            ptrWrite64 freeAddr (fp + sz)
            fp

// Same slot rules as the collector's gcScanObject.
let gcCopyScanSlots (obj: int) (lo: int) (hi: int) (freeAddr: int) (limit: int) : int =
    let kind = ptrRead8 obj
    let slots = ptrRead16 (obj + 2)
    let tdb = ctxRead64 ctxTypeDescTable
    let bitmask = if tdb <> 0 then ptrRead64 (tdb + ptrRead16 (obj + 5) * 8) else 0
    let start = if kind = 2 || kind = 3 then 1 else 0
    let count = if kind = 4 then 0 elif start = 1 then (if slots > 1 then slots - 1 else 0) else slots
    let mutable ok = 1
    let mutable si = start
    while si < start + count do
        let scan = if bitmask = 0 then 1 else (bitmask >>> si) &&& 1
        if scan = 1 then
            let a = obj + 8 + si * 8
            let v = ptrRead64 a
            if v >= lo && v < hi then
                let nv = gcCopyOne v freeAddr limit
                if nv = 0 then ok <- 0 else ptrWrite64 a nv
        si <- si + 1
    ok

// Copy the graph rooted at `root` (inside [lo, hi)) to [dst, dstEnd).
// Returns the new root (0 = failed); *freeAddr = end of the copied data.
let gcCopyGraph (root: int) (lo: int) (hi: int) (dst: int) (dstEnd: int) (freeAddr: int) : int =
    if gcCopyTable = 0 then gcCopyTable <- pageAllocContiguous 4
    gcCopyCount <- 0
    ptrWrite64 freeAddr dst
    let r = if gcCopyTable = 0 then 0 else gcCopyOne root freeAddr dstEnd
    let mutable ok = if r = 0 then 0 else 1
    let mutable scan = dst
    while ok = 1 && scan < ptrRead64 freeAddr do
        ok <- gcCopyScanSlots scan lo hi freeAddr dstEnd
        scan <- scan + gcObjSize scan
    if ok = 1 then r else 0

// Run every cleaner of the current proc (it is exiting): releases the bufs
// it still holds, then empties the table.
// --- Pinned closures: GC-safe handler tables --------------------------------
// The collector's only roots are the stack and the cleaner table, so a
// closure stored in a module-level table (kernel boot heap, or raw memory)
// is invisible to its proc's collector and dangles after the next
// collection. gcPin registers the closure as a cleaner-table entry whose
// object is outside every heap (never dies): the collector keeps it alive
// and updates the entry when it moves it. Pins sit in a prefix of the
// table (inserted in front of buf cells): compaction is stable and pins
// never die, so a pin's index never changes. Tables store (pid, index).
// Calls must run in the pinning proc (same ctx).
[<Literal>]
let gstPins = 336 + 16   // pin count (ctx+2048+352)
let gcPinMark = 8        // out-of-heap "object" for pins (never a heap address)

let gcPinRaw (cl: int) : int =
    let ctx = ctxSelfAddr ()
    let tb = ptrRead64 (ctx + ctxCleanerTableBase)
    let n = ptrRead64 (ctx + ctxCleanerTableCount)
    let np = gcStatAt ctx gstPins
    if tb = 0 then -1
    else
        // reuse a free pin slot
        let mutable idx = -1
        let mutable i = 0
        while i < np do
            if idx < 0 && ptrRead64 (tb + i * 16 + 8) = 0 then idx <- i
            i <- i + 1
        if idx >= 0 then
            ptrWrite64 (tb + idx * 16 + 8) cl
            idx
        elif n >= ptrRead64 (ctx + ctxCleanerTableCap) then -1
        else
            // shift entries [np, n) up one slot, put the pin at np
            let mutable j = n
            while j > np do
                ptrWrite64 (tb + j * 16) (ptrRead64 (tb + (j - 1) * 16))
                ptrWrite64 (tb + j * 16 + 8) (ptrRead64 (tb + (j - 1) * 16 + 8))
                j <- j - 1
            ptrWrite64 (tb + np * 16) gcPinMark
            ptrWrite64 (tb + np * 16 + 8) cl
            ptrWrite64 (ctx + ctxCleanerTableCount) (n + 1)
            gcStatSetAt ctx gstPins (np + 1)
            np

let gcPin1 (f: int -> unit) : int = gcPinRaw (objAddr f)
let gcPin0 (f: unit -> unit) : int = gcPinRaw (objAddr f)
let gcPinned (idx: int) : int =
    if idx < 0 then 0 else ptrRead64 (ctxRead64 ctxCleanerTableBase + idx * 16 + 8)
let gcPinCall1 (idx: int) (arg: int) =
    let c = gcPinned idx
    if c <> 0 then
        let _ = callClosure1 c arg
        ()
let gcPinCall0 (idx: int) =
    let c = gcPinned idx
    if c <> 0 then
        let _ = callClosure0 c
        ()
let gcUnpin (idx: int) =
    if idx >= 0 then ptrWrite64 (ctxRead64 ctxCleanerTableBase + idx * 16 + 8) 0

let gcRunAllCleaners () =
    let tb = ctxRead64 ctxCleanerTableBase
    let n = ctxRead64 ctxCleanerTableCount
    if tb <> 0 then
        let mutable i = 0
        while i < n do
            let cb = ptrRead64 (tb + i * 16 + 8)
            if cb <> 0 && ptrRead64 (tb + i * 16) <> gcPinMark then
                let _ = callClosure0 cb
                ()
            i <- i + 1
        ctxWrite64 ctxCleanerTableCount 0
    bufDrainReleases ()
