[<AutoOpen>]
module Arm64X64Dbt

// ============================================================================
// Pure-F# ARM64 x86_64 Ring-3 Guest Dynamic Binary Translator Runtime
//
// Wires `Rbt.X64ToArm64` directly into the unified ARM64 RBT-OS kernel's
// `ring3Dispatch` contract (`os/usermode.fs`, `os/user_process.fs`, `os/user_gate.fs`).
//
// All durable translation tables (16 MiB executable ARM64 JIT code cache,
// 512-entry Software TLB, 16-slot CR3 hash-table pool, open-addressed BlockMap,
// direct-branch Patch table, sorted FaultSites table, and CpuState page) live
// in raw physical pages outside every RBT-OS process's moving GC heap, so any
// BSP-pinned host process (`ring3-host`, `engine`, `pager`, `nt`, `win`) shares
// one coherent, zero-GC-pressure DBT engine.
// ============================================================================

open Units
open Raw
open Addr
open Base
open Page
open Hw
open Rt
open UmSection
open Js.Asm.Arm64Asm
open Rbt.X64ToArm64.X64Decode
open Rbt.X64ToArm64.Translator

// ---- Physical Slab Capacities ----
[<Literal>]
let private CodeCachePages = 8192          // 32 MiB executable ARM64 JIT code cache
[<Literal>]
let private CodeCacheBytes = 33554432
[<Literal>]
let private CodeCacheResetThresh = 32000000
[<Literal>]
let private SingleStepReserve = 4096       // Top 4 KiB of CodeCache reserved for cross-page mini-block
[<Literal>]
let private MaxCr3Slots = 16
[<Literal>]
let private HtabSlotBytes = 262144         // 16384 * 16 bytes
[<Literal>]
let private BlockMapCap = 131072           // power of 2, 16 bytes/entry = 2 MiB
[<Literal>]
let private BlockMapMask = 131071
[<Literal>]
let private BlockMapResetThresh = 98000
[<Literal>]
let private MaxPatches = 131072            // 16 bytes/entry = 2 MiB
[<Literal>]
let private MaxFaultSites = 524288         // 16 bytes/entry = 8 MiB
[<Literal>]
let private FaultSitesResetThresh = 480000
[<Literal>]
let private BounceBufOff = 608L            // 16-byte bounce buffer inside CpuState page
[<Literal>]
let private DefaultSliceBudget = 4096L

// ---- Raw Physical Slab Pointers (kernel .bss scalars — safe across all procs) ----
let mutable private dbtReady = false
let mutable private codeCacheBase = 0L
let mutable private codeCachePos = 0
let mutable private trampEndPos = 0
let mutable private entryTrampOff = 0
let mutable private exitTrampOff = 0
let mutable private haltStubOff = 0
let mutable private slowReadOff = 0
let mutable private slowWriteOff = 0
let mutable private singleStepBase = 0L

let mutable private cpuStateBase = 0L
let mutable private softTlbBase = 0L
let mutable private htabPoolBase = 0L
let mutable private blockMapBase = 0L
let mutable private blockCount = 0
let mutable private patchesBase = 0L
let mutable private patchCount = 0
let mutable private faultSitesBase = 0L
let mutable private faultSiteCount = 0
let mutable private cr3TableBase = 0L

// ---- Honest Live DBT Telemetry ----
let mutable dbtTotalBlocks = 0L
let mutable dbtTotalX64Insns = 0L
let mutable dbtTotalArm64Insns = 0L
let mutable dbtTotalDeadFlagsElided = 0L
let mutable dbtTotalDirectPatches = 0L
let mutable dbtTotalDispatches = 0L
let mutable dbtTotalMisses = 0L
let mutable dbtTotalSyscalls = 0L
let mutable dbtTotalPageFaults = 0L
let mutable dbtTotalCrossPage = 0L
let mutable dbtTotalTimerPreempts = 0L
let mutable dbtTotalCacheResets = 0L
let mutable private dbtLastTelemetrySyscalls = 0L

// ---- Raw Memory Helpers ----
let private zeroRawRange (addr: int64) (bytes: int64) =
    let mutable p = addr
    let stop = addr + bytes
    while p < stop do
        wr64 p 0L
        p <- p + 8L

let private flushSoftTlb () =
    let mutable p = softTlbBase
    let stop = softTlbBase + int64 SOFT_TLB_BYTES
    while p < stop do
        wr64 p 1L           // ReadTag = 1 (never matches page-aligned VA)
        wr64 (p + 16L) 1L   // WriteTag = 1
        p <- p + 32L

let private htabAddrForSlot (slot: int) : int64 =
    htabPoolBase + int64 slot * int64 HtabSlotBytes

let private writeHtabEntry (slot: int) (guestPc: uint64) (arm64Off: int) =
    let idx = int ((guestPc >>> 1) &&& HTAB_MASK)
    let p = htabAddrForSlot slot + int64 idx * 16L
    wr64 p (int64 guestPc)
    wr64 (p + 8L) (codeCacheBase + int64 arm64Off)

let private makeBlockKey (slot: int) (guestPc: uint64) : uint64 =
    ((uint64 (slot &&& 0xFF)) <<< 56) ||| (guestPc &&& 0x00FFFFFFFFFFFFFFUL)

let private lookupBlockRaw (slot: int) (guestPc: uint64) : int =
    let key = makeBlockKey slot guestPc
    let mutable idx = int ((guestPc >>> 1) ^^^ (guestPc >>> 15) ^^^ uint64 (slot * 131)) &&& BlockMapMask
    let mutable found = -1
    let mutable scanning = true
    while scanning do
        let p = blockMapBase + int64 idx * 16L
        let v = rd64 (p + 8L)
        if v = 0L then scanning <- false
        elif uint64 (rd64 p) = key then
            found <- int (v - 1L)
            scanning <- false
        else
            idx <- (idx + 1) &&& BlockMapMask
    found

let private registerBlockRaw (slot: int) (guestPc: uint64) (arm64Off: int) =
    let key = makeBlockKey slot guestPc
    let mutable idx = int ((guestPc >>> 1) ^^^ (guestPc >>> 15) ^^^ uint64 (slot * 131)) &&& BlockMapMask
    let mutable placed = false
    while not placed do
        let p = blockMapBase + int64 idx * 16L
        let v = rd64 (p + 8L)
        if v = 0L || uint64 (rd64 p) = key then
            wr64 p (int64 key)
            wr64 (p + 8L) (int64 arm64Off + 1L)
            if v = 0L then blockCount <- blockCount + 1
            placed <- true
        else
            idx <- (idx + 1) &&& BlockMapMask

let private addPatchRaw (slot: int) (codeOff: int) (targetPc: uint64) =
    if patchCount < MaxPatches then
        let p = patchesBase + int64 patchCount * 16L
        wr64 p (int64 (makeBlockKey slot targetPc))
        wr64 (p + 8L) (int64 codeOff)
        patchCount <- patchCount + 1

let private patchBranchesForRaw (slot: int) (guestPc: uint64) (targetOff: int) : int =
    let key = int64 (makeBlockKey slot guestPc)
    let mutable patched = 0
    let mutable writeIdx = 0
    let mutable i = 0
    while i < patchCount do
        let p = patchesBase + int64 i * 16L
        let k = rd64 p
        let codeOff = int (rd64 (p + 8L))
        if k = key then
            let rel = targetOff - codeOff
            let w = b rel
            let dst = codeCacheBase + int64 codeOff
            wr32 dst (int w)
            ArchHw.icacheSyncRange dst 4L
            patched <- patched + 1
            dbtTotalDirectPatches <- dbtTotalDirectPatches + 1L
        else
            if writeIdx <> i then
                let dstP = patchesBase + int64 writeIdx * 16L
                wr64 dstP k
                wr64 (dstP + 8L) (int64 codeOff)
            writeIdx <- writeIdx + 1
        i <- i + 1
    patchCount <- writeIdx
    patched

let private appendFaultSiteRaw (arm64LrOffset: int) (guestRip: uint64) =
    if faultSiteCount < MaxFaultSites then
        let p = faultSitesBase + int64 faultSiteCount * 16L
        wr64 p (int64 arm64LrOffset)
        wr64 (p + 8L) (int64 guestRip)
        faultSiteCount <- faultSiteCount + 1

let private lookupFaultRipRaw (faultLrAddr: int64) : uint64 =
    let targetOff = faultLrAddr - codeCacheBase
    let mutable lo = 0
    let mutable hi = faultSiteCount - 1
    let mutable found = 0UL
    while lo <= hi do
        let mid = (lo + hi) >>> 1
        let p = faultSitesBase + int64 mid * 16L
        let v = rd64 p
        if v = targetOff then
            found <- uint64 (rd64 (p + 8L))
            lo <- hi + 1
        elif v < targetOff then lo <- mid + 1
        else hi <- mid - 1
    found

let private resetCodeCache () =
    zeroRawRange blockMapBase (int64 BlockMapCap * 16L)
    zeroRawRange htabPoolBase (int64 MaxCr3Slots * int64 HtabSlotBytes)
    blockCount <- 0
    patchCount <- 0
    faultSiteCount <- 0
    codeCachePos <- trampEndPos
    dbtTotalCacheResets <- dbtTotalCacheResets + 1L

let private getOrAllocCr3Slot (cr3Phys: int64) : int =
    let mutable found = -1
    let mutable freeSlot = -1
    let mutable i = 0
    while i < MaxCr3Slots && found < 0 do
        let p = cr3TableBase + int64 i * 16L
        let c = rd64 p
        let used = rd64 (p + 8L)
        if used <> 0L && c = cr3Phys then found <- i
        elif used = 0L && freeSlot < 0 then freeSlot <- i
        i <- i + 1
    if found >= 0 then found
    elif freeSlot >= 0 then
        let p = cr3TableBase + int64 freeSlot * 16L
        wr64 p cr3Phys
        wr64 (p + 8L) 1L
        zeroRawRange (htabAddrForSlot freeSlot) (int64 HtabSlotBytes)
        freeSlot
    else
        // All 16 CR3 slots occupied: reset cache cleanly and reuse slot 0
        resetCodeCache ()
        zeroRawRange cr3TableBase (int64 MaxCr3Slots * 16L)
        wr64 cr3TableBase cr3Phys
        wr64 (cr3TableBase + 8L) 1L
        0

let mutable private dbtLockAddr = 0L

let private acquireDbtLock () =
    if dbtLockAddr <> 0L then
        while xchg64 dbtLockAddr 1L <> 0L do yield_ ()

let private releaseDbtLock () =
    if dbtLockAddr <> 0L then
        wr64 dbtLockAddr 0L

let ring3NotifyFreeSpace (root: PAddr) : unit =
    if dbtReady then
        acquireDbtLock ()
        try
            let cr3Phys = int64 root &&& umPageAddressMask
            let mutable i = 0
            while i < MaxCr3Slots do
                let p = cr3TableBase + int64 i * 16L
                if rd64 (p + 8L) <> 0L && rd64 p = cr3Phys then
                    wr64 p 0L
                    wr64 (p + 8L) 0L
                    resetCodeCache ()
                    zeroRawRange cr3TableBase (int64 MaxCr3Slots * 16L)
                    i <- MaxCr3Slots
                i <- i + 1
        finally
            releaseDbtLock ()

// ---- Initialization (once on first Ring-3 guest dispatch) ----
let private ensureDbtInit () =
    if not dbtReady then
        let cc = pageAllocContiguousK CodeCachePages
        let cs = pageAllocK ()
        let tlb = pageAllocContiguousK 4
        let htp = pageAllocContiguousK (MaxCr3Slots * (HtabSlotBytes / 4096))
        let bmap = pageAllocContiguousK ((BlockMapCap * 16) / 4096)
        let pats = pageAllocContiguousK ((MaxPatches * 16) / 4096)
        let fs = pageAllocContiguousK ((MaxFaultSites * 16) / 4096)
        let cr3t = pageAllocK ()
        if cc = kptrNull || cs = kptrNull || tlb = kptrNull || htp = kptrNull ||
           bmap = kptrNull || pats = kptrNull || fs = kptrNull || cr3t = kptrNull then
            kernelPanic "[ARM64-DBT] failed to allocate JIT code cache / metadata slabs"
        ArchHw.makeRangeExecArch cc CodeCacheBytes
        codeCacheBase <- int64 cc
        singleStepBase <- codeCacheBase + int64 (CodeCacheBytes - SingleStepReserve)
        cpuStateBase <- int64 cs
        softTlbBase <- int64 tlb
        htabPoolBase <- int64 htp
        blockMapBase <- int64 bmap
        patchesBase <- int64 pats
        faultSitesBase <- int64 fs
        cr3TableBase <- int64 cr3t
        dbtLockAddr <- int64 cr3t + 1024L

        zeroRawRange cpuStateBase 4096L
        zeroRawRange htabPoolBase (int64 MaxCr3Slots * int64 HtabSlotBytes)
        zeroRawRange blockMapBase (int64 BlockMapCap * 16L)
        zeroRawRange cr3TableBase 4096L
        flushSoftTlb ()

        // Emit trampolines + pure-ARM64 4-level x86_64 PML4 walker into CodeCache[0..]
        let trampBuf = Array.zeroCreate<byte> 4096
        let ctx = createStagedPagedContext trampBuf 0 0 0 0 0 0 (fun _ -> -1)
        emitTrampolines ctx
        entryTrampOff <- ctx.EntryTrampOffset
        exitTrampOff <- ctx.ExitTrampOffset
        haltStubOff <- ctx.HaltStubOffset
        slowReadOff <- ctx.SlowReadOffset
        slowWriteOff <- ctx.SlowWriteOffset
        let trampBytes = ctx.Pos
        let mutable off = 0
        while off < trampBytes do
            wr32 (codeCacheBase + int64 off) (int (readWord trampBuf off))
            off <- off + 4
        ArchHw.icacheSyncRange codeCacheBase (int64 trampBytes)
        trampEndPos <- (trampBytes + 15) &&& ~~~15
        codeCachePos <- trampEndPos

        // Populate static CpuState pointers
        wr64 (cpuStateBase + int64 OFF_HTAB_MASK) (int64 HTAB_MASK)
        wr64 (cpuStateBase + int64 OFF_EXIT_TRAMP) (codeCacheBase + int64 exitTrampOff)
        wr64 (cpuStateBase + int64 OFF_TLB_PTR) softTlbBase
        wr64 (cpuStateBase + int64 OFF_SLOW_READ) (codeCacheBase + int64 slowReadOff)
        wr64 (cpuStateBase + int64 OFF_SLOW_WRITE) (codeCacheBase + int64 slowWriteOff)
        wr64 (cpuStateBase + int64 OFF_MXCSR) 0x1F80L
        wr64 (cpuStateBase + int64 OFF_FCW) 0x027FL

        dbtReady <- true
        putS "[ARM64-DBT] Rbt.X64ToArm64 wired into Ring-3 gate: 32MiB JIT cache @"
        putxL codeCacheBase
        putS " SoftTlb=512x32B supported_ops="
        putd SupportedInstructionCount
        nl ()

// ---- Software 4-Level x86_64 Page-Table Walk (for code fetch & cross-page) ----
// accessKind: 0 = read, 1 = write, 2 = exec (instruction fetch)
// Returns (physAddr, faultErr). faultErr = 0 on success!
let private guestWalk (cr3Phys: int64) (va: int64) (accessKind: int) : struct (int64 * int64) =
    if cr3Phys = 0L || va < 0L || va >= 0x800000000000L then
        let err = if accessKind = 2 then 20L elif accessKind = 1 then 6L else 4L
        struct (0L, err)
    else
        let mutable tbl = cr3Phys
        let mutable writable = true
        let mutable shift = 39
        let mutable ok = true
        while shift > 12 && ok do
            let idx = int ((va >>> shift) &&& 0x1FFL)
            let entry = rd64 (tbl + int64 (idx * 8))
            if (entry &&& 0x85L) <> 5L then ok <- false
            else
                if (entry &&& 2L) = 0L then writable <- false
                tbl <- entry &&& umPageAddressMask
                shift <- shift - 9
        if not ok then
            let err = if accessKind = 2 then 20L elif accessKind = 1 then 6L else 4L
            struct (0L, err)
        else
            let leafIdx = int ((va >>> 12) &&& 0x1FFL)
            let leaf = rd64 (tbl + int64 (leafIdx * 8))
            if (leaf &&& 5L) <> 5L then
                let err = if accessKind = 2 then 20L elif accessKind = 1 then 6L else 4L
                struct (0L, err)
            elif accessKind = 1 && (not writable || (leaf &&& 2L) = 0L) then
                struct (0L, 7L) // Present + Write + User
            elif accessKind = 2 && (leaf &&& umNx) <> 0L then
                struct (0L, 21L) // Present + User + InsFetch (NX violation)
            else
                let pa = (leaf &&& umPageAddressMask) ||| (va &&& 4095L)
                struct (pa, 0L)

// Read `len` bytes from guest VA into `dst.[0..len-1]`. Returns `(0L, 0L)` on success, or `(faultVa, faultErr)`.
let private guestReadBytes (cr3Phys: int64) (va: int64) (dst: byte[]) (len: int) : struct (int64 * int64) =
    let mutable i = 0
    let mutable faultVa = 0L
    let mutable faultErr = 0L
    while i < len && faultErr = 0L do
        let curVa = va + int64 i
        let struct (pa, err) = guestWalk cr3Phys curVa 0
        if err <> 0L then
            faultVa <- curVa
            faultErr <- err
        else
            let pageRem = 4096 - int (curVa &&& 4095L)
            let chunk = min (len - i) pageRem
            let mutable j = 0
            while j < chunk do
                dst.[i + j] <- byte (rd8 (pa + int64 j))
                j <- j + 1
            i <- i + chunk
    struct (faultVa, faultErr)

// Validate write permissions for `[va .. va + len - 1]` BEFORE mutating any guest state!
let private guestCheckWrite (cr3Phys: int64) (va: int64) (len: int) : struct (int64 * int64) =
    let mutable i = 0
    let mutable faultVa = 0L
    let mutable faultErr = 0L
    while i < len && faultErr = 0L do
        let curVa = va + int64 i
        let struct (_, err) = guestWalk cr3Phys curVa 1
        if err <> 0L then
            faultVa <- curVa
            faultErr <- err
        else
            let pageRem = 4096 - int (curVa &&& 4095L)
            i <- i + min (len - i) pageRem
    struct (faultVa, faultErr)

let private guestWriteBytes (cr3Phys: int64) (va: int64) (src: byte[]) (len: int) : struct (int64 * int64) =
    let struct (fva, ferr) = guestCheckWrite cr3Phys va len
    if ferr <> 0L then struct (fva, ferr)
    else
        let mutable i = 0
        while i < len do
            let curVa = va + int64 i
            let struct (pa, _) = guestWalk cr3Phys curVa 1
            let pageRem = 4096 - int (curVa &&& 4095L)
            let chunk = min (len - i) pageRem
            let mutable j = 0
            while j < chunk do
                wr8 (pa + int64 j) (int src.[i + j])
                j <- j + 1
            i <- i + chunk
        struct (0L, 0L)

// ---- RFLAGS <-> (ARM64 NZCV, DF) Conversion ----
let private rflagsToNzcv (rflags: int64) : int64 =
    let cf = rflags &&& 1L
    let zf = (rflags >>> 6) &&& 1L
    let sf = (rflags >>> 7) &&& 1L
    let of_ = (rflags >>> 11) &&& 1L
    (sf <<< 31) ||| (zf <<< 30) ||| ((cf ^^^ 1L) <<< 29) ||| (of_ <<< 28)

let private nzcvDfToRflags (nzcv: int64) (df: int64) : int64 =
    let c = (nzcv >>> 29) &&& 1L
    let z = (nzcv >>> 30) &&& 1L
    let n = (nzcv >>> 31) &&& 1L
    let v = (nzcv >>> 28) &&& 1L
    0x202L ||| (c ^^^ 1L) ||| (z <<< 6) ||| (n <<< 7) ||| ((df &&& 1L) <<< 10) ||| (v <<< 11)

// ---- Marshal Ring3State <-> CpuState ----
// Ring3State GPR order: +0=RAX, +8=RBX, +16=RCX, +24=RDX, +32=RSI, +40=RDI, +48=RBP, +56=RSP, +64..+120=R8..R15
// CpuState GPR order:    0=RAX,  1=RCX,   2=RDX,   3=RBX,   4=RSP,   5=RBP,   6=RSI,   7=RDI,   8..15=R8..R15
let private loadFromRing3State (st: KPtr) (targetState: KPtr) (cr3Phys: int64) (slot: int) (guestTeb: int64) (guestFs: int64) =
    let s = int64 st
    let c = cpuStateBase
    wr64 (c + int64 (OFF_GPR + REG_RAX * 8)) (rd64 (s + 0L))
    wr64 (c + int64 (OFF_GPR + REG_RBX * 8)) (rd64 (s + 8L))
    wr64 (c + int64 (OFF_GPR + REG_RCX * 8)) (rd64 (s + 16L))
    wr64 (c + int64 (OFF_GPR + REG_RDX * 8)) (rd64 (s + 24L))
    wr64 (c + int64 (OFF_GPR + REG_RSI * 8)) (rd64 (s + 32L))
    wr64 (c + int64 (OFF_GPR + REG_RDI * 8)) (rd64 (s + 40L))
    wr64 (c + int64 (OFF_GPR + REG_RBP * 8)) (rd64 (s + 48L))
    wr64 (c + int64 (OFF_GPR + REG_RSP * 8)) (rd64 (s + 56L))
    for r = 8 to 15 do
        wr64 (c + int64 (OFF_GPR + r * 8)) (rd64 (s + int64 (r * 8)))

    let rip = rd64 (s + 128L)
    let rflags = rd64 (s + 136L)
    wr64 (c + int64 OFF_RIP) rip
    wr64 (c + int64 OFF_NZCV) (rflagsToNzcv rflags)
    wr64 (c + int64 OFF_DF) ((rflags >>> 10) &&& 1L)
    wr64 (c + int64 OFF_CR3) cr3Phys
    wr64 (c + int64 OFF_HTAB_PTR) (htabAddrForSlot slot)
    wr64 (c + int64 OFF_TEB_PTR) guestTeb              // Guest GS_BASE (Win64 TEB, captured pre-lock!)
    wr64 (c + int64 OFF_FS_PTR) guestFs                // Guest FS_BASE (captured pre-lock!)
    wr64 (c + int64 OFF_BUDGET) DefaultSliceBudget
    wr64 (c + int64 OFF_EXIT_REASON) 0L

    // Load live XMM0..15 & MXCSR from targetState FXSAVE64 image (+176 + 160 = +336..+591, MXCSR at +200)
    let fxOwner = if targetState <> kptrNull then int64 targetState else s
    let mxcsr = int64 (uint32 (rd32 (fxOwner + 200L)))
    wr64 (c + int64 OFF_MXCSR) (if mxcsr = 0L then 0x1F80L else mxcsr)
    for i = 0 to 31 do
        wr64 (c + int64 OFF_XMM + int64 (i * 8)) (rd64 (fxOwner + 336L + int64 (i * 8)))

let private saveToRing3State (st: KPtr) (targetState: KPtr) =
    let s = int64 st
    let c = cpuStateBase
    wr64 (s + 0L)   (rd64 (c + int64 (OFF_GPR + REG_RAX * 8)))
    wr64 (s + 8L)   (rd64 (c + int64 (OFF_GPR + REG_RBX * 8)))
    wr64 (s + 16L)  (rd64 (c + int64 (OFF_GPR + REG_RCX * 8)))
    wr64 (s + 24L)  (rd64 (c + int64 (OFF_GPR + REG_RDX * 8)))
    wr64 (s + 32L)  (rd64 (c + int64 (OFF_GPR + REG_RSI * 8)))
    wr64 (s + 40L)  (rd64 (c + int64 (OFF_GPR + REG_RDI * 8)))
    wr64 (s + 48L)  (rd64 (c + int64 (OFF_GPR + REG_RBP * 8)))
    wr64 (s + 56L)  (rd64 (c + int64 (OFF_GPR + REG_RSP * 8)))
    for r = 8 to 15 do
        wr64 (s + int64 (r * 8)) (rd64 (c + int64 (OFF_GPR + r * 8)))

    let rip = rd64 (c + int64 OFF_RIP)
    let rflags = nzcvDfToRflags (rd64 (c + int64 OFF_NZCV)) (rd64 (c + int64 OFF_DF))
    wr64 (s + 128L) rip
    wr64 (s + 136L) rflags
    wr64 (s + 144L) 0x33L
    wr64 (s + 152L) 0x2BL

    let fxOwner = if targetState <> kptrNull then int64 targetState else s
    wr32 (fxOwner + 200L) (int (rd64 (c + int64 OFF_MXCSR)))
    for i = 0 to 31 do
        wr64 (fxOwner + 336L + int64 (i * 8)) (rd64 (c + int64 OFF_XMM + int64 (i * 8)))

// ---- On-Demand Paged Basic-Block Fetch & Translation ----
// Returns `(arm64Offset, faultVa, faultErr)`: if `faultErr <> 0`, caller raises `#PF`!
let private ensureBlockTranslated (cr3Phys: int64) (slot: int) (guestPc: uint64) : struct (int * int64 * int64) =
    let existing = lookupBlockRaw slot guestPc
    if existing >= 0 then
        writeHtabEntry slot guestPc existing
        struct (existing, 0L, 0L)
    else
        // Check cache headroom before emitting a new block
        if codeCachePos >= CodeCacheResetThresh || blockCount >= BlockMapResetThresh || faultSiteCount >= FaultSitesResetThresh then
            resetCodeCache ()
            // Re-record active CR3 in slot
            let p = cr3TableBase + int64 slot * 16L
            wr64 p cr3Phys
            wr64 (p + 8L) 1L

        // Fetch executable guest bytes starting at `guestPc` (up to 512 bytes + 16-byte decode guard,
        // stopping cleanly before any unmapped/NX page!)
        let codeBuf = Array.zeroCreate<byte> 528
        let mutable fetched = 0
        let mutable fetchErr = 0L
        let mutable fetchFaultVa = 0L
        while fetched < 512 && fetchErr = 0L do
            let va = int64 guestPc + int64 fetched
            let struct (pa, err) = guestWalk cr3Phys va 2
            if err <> 0L then
                fetchFaultVa <- va
                fetchErr <- err
            else
                let pageRem = 4096 - int (va &&& 4095L)
                let chunk = min (512 - fetched) pageRem
                let mutable j = 0
                while j < chunk do
                    codeBuf.[fetched + j] <- byte (rd8 (pa + int64 j))
                    j <- j + 1
                fetched <- fetched + chunk

        if fetched = 0 then
            // First byte at guestPc is unmapped or NX -> immediate #PF (triggers demand paging!)
            struct (-1, fetchFaultVa, fetchErr)
        else
            // Decode up to 32 instructions that fit completely within `codeBuf.[0..fetched-1]`
            let insns = Array.zeroCreate<X64Insn> 32
            let mutable count = 0
            let mutable off = 0
            let mutable decRunning = true
            let mutable firstInsnFault = false
            while decRunning && count < 32 do
                // Need at least 15 bytes available unless we hit an unmapped page boundary or a shorter valid insn
                let curPc = guestPc + uint64 off
                let insn = decodeOne codeBuf off curPc
                let endOff = off + insn.Length
                if insn.Length <= 0 || endOff > fetched then
                    if count = 0 && fetchErr <> 0L then
                        // Even the very first instruction straddled into an unmapped/NX page -> fault on that page!
                        firstInsnFault <- true
                    decRunning <- false
                elif fetchErr <> 0L && endOff = fetched && insn.Kind = IK_INVALID then
                    if count = 0 then firstInsnFault <- true
                    decRunning <- false
                else
                    insns.[count] <- insn
                    count <- count + 1
                    off <- endOff
                    if isBlockTerminator insn.Kind || off >= fetched then
                        decRunning <- false

            if firstInsnFault then
                struct (-1, fetchFaultVa, fetchErr)
            else
                let scratch = Array.zeroCreate<byte> 32768
                let baseOff = codeCachePos
                let ctx =
                    createStagedPagedContext scratch baseOff
                        entryTrampOff exitTrampOff haltStubOff slowReadOff slowWriteOff
                        (fun pc -> lookupBlockRaw slot pc)
                let struct (startOff, bytesEmitted, x64Cnt, elidedCnt) = translateDecodedBlock ctx insns count guestPc
                // Copy emitted ARM64 instructions into executable CodeCache
                let mutable wOff = 0
                while wOff < bytesEmitted do
                    wr32 (codeCacheBase + int64 (baseOff + wOff)) (int (readWord scratch wOff))
                    wOff <- wOff + 4
                codeCachePos <- (baseOff + bytesEmitted + 15) &&& ~~~15
                ArchHw.icacheSyncRange (codeCacheBase + int64 baseOff) (int64 bytesEmitted)

                // Record metadata into global raw slabs
                registerBlockRaw slot guestPc startOff
                for pi = 0 to ctx.PatchCount - 1 do
                    let ps = ctx.Patches.[pi]
                    addPatchRaw slot ps.CodeOffset ps.TargetGuestPc
                for fi = 0 to ctx.FaultSiteCount - 1 do
                    let fs = ctx.FaultSites.[fi]
                    appendFaultSiteRaw fs.Arm64LrOffset fs.GuestRip
                patchBranchesForRaw slot guestPc startOff |> ignore
                writeHtabEntry slot guestPc startOff

                dbtTotalBlocks <- dbtTotalBlocks + 1L
                dbtTotalX64Insns <- dbtTotalX64Insns + int64 x64Cnt
                dbtTotalArm64Insns <- dbtTotalArm64Insns + int64 (bytesEmitted / 4)
                dbtTotalDeadFlagsElided <- dbtTotalDeadFlagsElided + int64 elidedCnt
                struct (startOff, 0L, 0L)

// ---- Cross-Page Single-Instruction Bounce-Buffer Handler ----
// Handles ANY of all 253 x86_64/SSE2/SSE4.1 instructions crossing a 4 KiB page boundary!
let private computeGuestEa (op: Operand) (nextRip: uint64) : int64 =
    let c = cpuStateBase
    let rdGpr r = rd64 (c + int64 (OFF_GPR + r * 8))
    if op.RipRel = ADDR_RIPREL then int64 nextRip + op.Disp
    else
        let mutable ea = op.Disp
        if op.Reg <> REG_NONE then ea <- ea + rdGpr op.Reg
        if op.Index <> REG_NONE then ea <- ea + (rdGpr op.Index) * int64 op.Scale
        if op.RipRel = ADDR_GS then ea <- ea + rd64 (c + int64 OFF_TEB_PTR)
        elif op.RipRel = ADDR_FS then ea <- ea + rd64 (c + int64 OFF_FS_PTR)
        ea

let private runSingleStepInsn (insn: X64Insn) (nextRip: uint64) =
    let scratch = Array.zeroCreate<byte> 4096
    let singleStepOff = CodeCacheBytes - SingleStepReserve
    let ctx =
        createStagedPagedContext scratch singleStepOff
            entryTrampOff exitTrampOff haltStubOff slowReadOff slowWriteOff
            (fun _ -> -1)
    ctx.UseSoftTlb <- false
    // Emit the single instruction (with flat bounce-buffer operand), then exit via ExitTramp with nextRip in OFF_RIP!
    let insns = [| insn |]
    let struct (_, bytes, _, _) = translateDecodedBlock ctx insns 1 insn.Addr
    let mutable i = 0
    while i < bytes do
        wr32 (singleStepBase + int64 i) (int (readWord scratch i))
        i <- i + 4
    ArchHw.icacheSyncRange singleStepBase (int64 bytes)
    wr64 (cpuStateBase + int64 OFF_EXIT_REASON) 0L
    callRaw2 (codeCacheBase + int64 entryTrampOff) cpuStateBase singleStepBase |> ignore

let private handleCrossPage (cr3Phys: int64) (guestRip: uint64) : struct (bool * int64 * int64) =
    dbtTotalCrossPage <- dbtTotalCrossPage + 1L
    // Fetch up to 15 bytes of the faulting instruction
    let insnBytes = Array.zeroCreate<byte> 16
    let mutable flen = 0
    let mutable ferr = 0L
    let mutable fva = 0L
    while flen < 15 && ferr = 0L do
        let va = int64 guestRip + int64 flen
        let struct (pa, err) = guestWalk cr3Phys va 2
        if err <> 0L then fva <- va; ferr <- err
        else insnBytes.[flen] <- byte (rd8 pa); flen <- flen + 1
    if flen = 0 then struct (false, fva, ferr)
    else
        let insn = decodeOne insnBytes 0 guestRip
        let nextRip = guestRip + uint64 insn.Length
        let c = cpuStateBase
        let bounceAddr = c + BounceBufOff
        let rdGpr r = rd64 (c + int64 (OFF_GPR + r * 8))
        let wrGpr r v = wr64 (c + int64 (OFF_GPR + r * 8)) v
        let tmp = Array.zeroCreate<byte> 16

        // Handle stack / string / control-flow cross-page instructions directly (fault-atomic!)
        match insn.Kind with
        | IK_PUSH ->
            let rsp = rdGpr REG_RSP
            let dstVa = rsp - 8L
            let struct (e1, v1) =
                if insn.Dst.Kind = OP_MEM then
                    let ea = computeGuestEa insn.Dst nextRip
                    let struct (fa, fe) = guestReadBytes cr3Phys ea tmp 8
                    if fe <> 0L then struct (fe, fa)
                    else
                        let mutable v = 0L
                        for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                        struct (0L, v)
                elif insn.Dst.Kind = OP_IMM then struct (0L, insn.Dst.Disp)
                else struct (0L, rdGpr insn.Dst.Reg)
            if e1 <> 0L then struct (false, v1, e1)
            else
                for k = 0 to 7 do tmp.[k] <- byte ((v1 >>> (k * 8)) &&& 0xFFL)
                let struct (fa, fe) = guestWriteBytes cr3Phys dstVa tmp 8
                if fe <> 0L then struct (false, fa, fe)
                else wrGpr REG_RSP dstVa; wr64 (c + int64 OFF_RIP) (int64 nextRip); struct (true, 0L, 0L)

        | IK_POP ->
            let rsp = rdGpr REG_RSP
            let struct (fa, fe) = guestReadBytes cr3Phys rsp tmp 8
            if fe <> 0L then struct (false, fa, fe)
            else
                let mutable v = 0L
                for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                if insn.Dst.Kind = OP_REG then
                    wrGpr REG_RSP (rsp + 8L)
                    wrGpr insn.Dst.Reg v
                    wr64 (c + int64 OFF_RIP) (int64 nextRip)
                    struct (true, 0L, 0L)
                else
                    wrGpr REG_RSP (rsp + 8L)
                    let ea = computeGuestEa insn.Dst nextRip
                    let struct (fa2, fe2) = guestWriteBytes cr3Phys ea tmp 8
                    if fe2 <> 0L then wrGpr REG_RSP rsp; struct (false, fa2, fe2)
                    else wr64 (c + int64 OFF_RIP) (int64 nextRip); struct (true, 0L, 0L)

        | IK_CALL_REL ->
            let rsp = rdGpr REG_RSP
            let dstVa = rsp - 8L
            for k = 0 to 7 do tmp.[k] <- byte ((int64 nextRip >>> (k * 8)) &&& 0xFFL)
            let struct (fa, fe) = guestWriteBytes cr3Phys dstVa tmp 8
            if fe <> 0L then struct (false, fa, fe)
            else
                wrGpr REG_RSP dstVa
                wr64 (c + int64 OFF_RIP) (int64 nextRip + insn.Dst.Disp)
                struct (true, 0L, 0L)

        | IK_CALL_RM ->
            let struct (fa, fe, target) =
                if insn.Dst.Kind = OP_MEM then
                    let ea = computeGuestEa insn.Dst nextRip
                    let struct (fa1, fe1) = guestReadBytes cr3Phys ea tmp 8
                    if fe1 <> 0L then struct (fa1, fe1, 0L)
                    else
                        let mutable v = 0L
                        for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                        struct (0L, 0L, v)
                else struct (0L, 0L, rdGpr insn.Dst.Reg)
            if fe <> 0L then struct (false, fa, fe)
            else
                let rsp = rdGpr REG_RSP
                for k = 0 to 7 do tmp.[k] <- byte ((int64 nextRip >>> (k * 8)) &&& 0xFFL)
                let struct (fa2, fe2) = guestWriteBytes cr3Phys (rsp - 8L) tmp 8
                if fe2 <> 0L then struct (false, fa2, fe2)
                else wrGpr REG_RSP (rsp - 8L); wr64 (c + int64 OFF_RIP) target; struct (true, 0L, 0L)

        | IK_JMP_RM ->
            let ea = computeGuestEa insn.Dst nextRip
            let struct (fa, fe) = guestReadBytes cr3Phys ea tmp 8
            if fe <> 0L then struct (false, fa, fe)
            else
                let mutable v = 0L
                for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                wr64 (c + int64 OFF_RIP) v
                struct (true, 0L, 0L)

        | IK_RET ->
            let rsp = rdGpr REG_RSP
            let struct (fa, fe) = guestReadBytes cr3Phys rsp tmp 8
            if fe <> 0L then struct (false, fa, fe)
            else
                let mutable v = 0L
                for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                wrGpr REG_RSP (rsp + 8L + insn.Dst.Disp)
                wr64 (c + int64 OFF_RIP) v
                struct (true, 0L, 0L)

        | IK_IRETQ ->
            let rsp = rdGpr REG_RSP
            let frame = Array.zeroCreate<byte> 40
            let struct (fa, fe) = guestReadBytes cr3Phys rsp frame 40
            if fe <> 0L then struct (false, fa, fe)
            else
                let rdQ off =
                    let mutable v = 0L
                    for k = 0 to 7 do v <- v ||| ((int64 frame.[off + k] &&& 0xFFL) <<< (k * 8))
                    v
                let newRip = rdQ 0
                let newRflags = rdQ 16
                let newRsp = rdQ 24
                wrGpr REG_RSP newRsp
                wr64 (c + int64 OFF_NZCV) (rflagsToNzcv newRflags)
                wr64 (c + int64 OFF_DF) (if (newRflags &&& 0x400L) <> 0L then 1L else 0L)
                wr64 (c + int64 OFF_RIP) newRip
                struct (true, 0L, 0L)

        | IK_LEAVE ->
            let rbp = rdGpr REG_RBP
            let struct (fa, fe) = guestReadBytes cr3Phys rbp tmp 8
            if fe <> 0L then struct (false, fa, fe)
            else
                let mutable v = 0L
                for k = 0 to 7 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                wrGpr REG_RSP (rbp + 8L)
                wrGpr REG_RBP v
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)

        | IK_MOVS | IK_REP_MOVS ->
            let sz = insn.OpSize
            let step = if rd64 (c + int64 OFF_DF) <> 0L then -int64 sz else int64 sz
            let isRep = insn.Kind = IK_REP_MOVS
            let rcx = rdGpr REG_RCX
            if isRep && rcx = 0L then
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)
            else
                let rsi = rdGpr REG_RSI
                let rdi = rdGpr REG_RDI
                let struct (fa1, fe1) = guestReadBytes cr3Phys rsi tmp sz
                if fe1 <> 0L then struct (false, fa1, fe1)
                else
                    let struct (fa2, fe2) = guestWriteBytes cr3Phys rdi tmp sz
                    if fe2 <> 0L then struct (false, fa2, fe2)
                    else
                        wrGpr REG_RSI (rsi + step)
                        wrGpr REG_RDI (rdi + step)
                        if isRep then
                            wrGpr REG_RCX (rcx - 1L)
                            wr64 (c + int64 OFF_RIP) (if rcx - 1L = 0L then int64 nextRip else int64 guestRip)
                        else
                            wr64 (c + int64 OFF_RIP) (int64 nextRip)
                        struct (true, 0L, 0L)

        | IK_STOS | IK_REP_STOS ->
            let sz = insn.OpSize
            let step = if rd64 (c + int64 OFF_DF) <> 0L then -int64 sz else int64 sz
            let isRep = insn.Kind = IK_REP_STOS
            let rcx = rdGpr REG_RCX
            if isRep && rcx = 0L then
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)
            else
                let rax = rdGpr REG_RAX
                let rdi = rdGpr REG_RDI
                for k = 0 to sz - 1 do tmp.[k] <- byte ((rax >>> (k * 8)) &&& 0xFFL)
                let struct (fa, fe) = guestWriteBytes cr3Phys rdi tmp sz
                if fe <> 0L then struct (false, fa, fe)
                else
                    wrGpr REG_RDI (rdi + step)
                    if isRep then
                        wrGpr REG_RCX (rcx - 1L)
                        wr64 (c + int64 OFF_RIP) (if rcx - 1L = 0L then int64 nextRip else int64 guestRip)
                    else
                        wr64 (c + int64 OFF_RIP) (int64 nextRip)
                    struct (true, 0L, 0L)

        | IK_LODS | IK_REP_LODS ->
            let sz = insn.OpSize
            let step = if rd64 (c + int64 OFF_DF) <> 0L then -int64 sz else int64 sz
            let isRep = insn.Kind = IK_REP_LODS
            let rcx = rdGpr REG_RCX
            if isRep && rcx = 0L then
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)
            else
                let rsi = rdGpr REG_RSI
                let struct (fa1, fe1) = guestReadBytes cr3Phys rsi tmp sz
                if fe1 <> 0L then struct (false, fa1, fe1)
                else
                    let mutable v = 0L
                    for k = 0 to sz - 1 do v <- v ||| ((int64 tmp.[k] &&& 0xFFL) <<< (k * 8))
                    let oldRax = rdGpr REG_RAX
                    let newRax =
                        match sz with
                        | 1 -> (oldRax &&& ~~~0xFFL) ||| (v &&& 0xFFL)
                        | 2 -> (oldRax &&& ~~~0xFFFFL) ||| (v &&& 0xFFFFL)
                        | 4 -> v &&& 0xFFFFFFFFL
                        | _ -> v
                    wrGpr REG_RAX newRax
                    wrGpr REG_RSI (rsi + step)
                    if isRep then
                        wrGpr REG_RCX (rcx - 1L)
                        wr64 (c + int64 OFF_RIP) (if rcx - 1L = 0L then int64 nextRip else int64 guestRip)
                    else
                        wr64 (c + int64 OFF_RIP) (int64 nextRip)
                    struct (true, 0L, 0L)

        | IK_CMPS | IK_REP_CMPS ->
            let sz = insn.OpSize
            let step = if rd64 (c + int64 OFF_DF) <> 0L then -int64 sz else int64 sz
            let isRep = insn.Kind = IK_REP_CMPS
            let isRepe = insn.Cond = 1
            let rcx = rdGpr REG_RCX
            if isRep && rcx = 0L then
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)
            else
                let rsi = rdGpr REG_RSI
                let rdi = rdGpr REG_RDI
                let tmp2 = Array.zeroCreate<byte> 16
                let struct (fa1, fe1) = guestReadBytes cr3Phys rsi tmp sz
                if fe1 <> 0L then struct (false, fa1, fe1)
                else
                    let struct (fa2, fe2) = guestReadBytes cr3Phys rdi tmp2 sz
                    if fe2 <> 0L then struct (false, fa2, fe2)
                    else
                        let mutable a = 0UL
                        let mutable b = 0UL
                        for k = 0 to sz - 1 do
                            a <- a ||| (uint64 tmp.[k] <<< (k * 8))
                            b <- b ||| (uint64 tmp2.[k] <<< (k * 8))
                        let bits = sz * 8
                        let mask = if bits = 64 then 0xFFFFFFFFFFFFFFFFUL else (1UL <<< bits) - 1UL
                        let res = (a - b) &&& mask
                        let signBit = 1UL <<< (bits - 1)
                        let zf = if res = 0UL then 1L else 0L
                        let sf = if (res &&& signBit) <> 0UL then 1L else 0L
                        let cf = if a < b then 1L else 0L
                        let of_ = if (((a ^^^ b) &&& (a ^^^ res)) &&& signBit) <> 0UL then 1L else 0L
                        let nzcv = (sf <<< 31) ||| (zf <<< 30) ||| ((cf ^^^ 1L) <<< 29) ||| (of_ <<< 28)
                        wr64 (c + int64 OFF_NZCV) nzcv
                        wrGpr REG_RSI (rsi + step)
                        wrGpr REG_RDI (rdi + step)
                        if isRep then
                            let rem = rcx - 1L
                            wrGpr REG_RCX rem
                            let cont = rem <> 0L && (if isRepe then zf = 1L else zf = 0L)
                            wr64 (c + int64 OFF_RIP) (if cont then int64 guestRip else int64 nextRip)
                        else
                            wr64 (c + int64 OFF_RIP) (int64 nextRip)
                        struct (true, 0L, 0L)

        | IK_SCAS | IK_REP_SCAS ->
            let sz = insn.OpSize
            let step = if rd64 (c + int64 OFF_DF) <> 0L then -int64 sz else int64 sz
            let isRep = insn.Kind = IK_REP_SCAS
            let isRepe = insn.Cond = 1
            let rcx = rdGpr REG_RCX
            if isRep && rcx = 0L then
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)
            else
                let rdi = rdGpr REG_RDI
                let struct (fa1, fe1) = guestReadBytes cr3Phys rdi tmp sz
                if fe1 <> 0L then struct (false, fa1, fe1)
                else
                    let bits = sz * 8
                    let mask = if bits = 64 then 0xFFFFFFFFFFFFFFFFUL else (1UL <<< bits) - 1UL
                    let a = uint64 (rdGpr REG_RAX) &&& mask
                    let mutable b = 0UL
                    for k = 0 to sz - 1 do b <- b ||| (uint64 tmp.[k] <<< (k * 8))
                    let res = (a - b) &&& mask
                    let signBit = 1UL <<< (bits - 1)
                    let zf = if res = 0UL then 1L else 0L
                    let sf = if (res &&& signBit) <> 0UL then 1L else 0L
                    let cf = if a < b then 1L else 0L
                    let of_ = if (((a ^^^ b) &&& (a ^^^ res)) &&& signBit) <> 0UL then 1L else 0L
                    let nzcv = (sf <<< 31) ||| (zf <<< 30) ||| ((cf ^^^ 1L) <<< 29) ||| (of_ <<< 28)
                    wr64 (c + int64 OFF_NZCV) nzcv
                    wrGpr REG_RDI (rdi + step)
                    if isRep then
                        let rem = rcx - 1L
                        wrGpr REG_RCX rem
                        let cont = rem <> 0L && (if isRepe then zf = 1L else zf = 0L)
                        wr64 (c + int64 OFF_RIP) (if cont then int64 guestRip else int64 nextRip)
                    else
                        wr64 (c + int64 OFF_RIP) (int64 nextRip)
                    struct (true, 0L, 0L)

        | IK_FXSAVE ->
            let ea = computeGuestEa insn.Dst nextRip
            let fx = Array.zeroCreate<byte> 512
            let fcw = rd64 (c + int64 OFF_FCW)
            let mxcsr = rd64 (c + int64 OFF_MXCSR)
            fx.[0] <- byte (fcw &&& 0xFFL)
            fx.[1] <- byte ((fcw >>> 8) &&& 0xFFL)
            fx.[24] <- byte (mxcsr &&& 0xFFL)
            fx.[25] <- byte ((mxcsr >>> 8) &&& 0xFFL)
            fx.[26] <- byte ((mxcsr >>> 16) &&& 0xFFL)
            fx.[27] <- byte ((mxcsr >>> 24) &&& 0xFFL)
            fx.[28] <- 0xFFuy; fx.[29] <- 0xFFuy
            for k = 0 to 255 do fx.[160 + k] <- byte (rd8 (c + int64 OFF_XMM + int64 k))
            let struct (fa, fe) = guestWriteBytes cr3Phys ea fx 512
            if fe <> 0L then struct (false, fa, fe)
            else wr64 (c + int64 OFF_RIP) (int64 nextRip); struct (true, 0L, 0L)

        | IK_FXRSTOR ->
            let ea = computeGuestEa insn.Dst nextRip
            let fx = Array.zeroCreate<byte> 512
            let struct (fa, fe) = guestReadBytes cr3Phys ea fx 512
            if fe <> 0L then struct (false, fa, fe)
            else
                let fcw = int64 fx.[0] ||| (int64 fx.[1] <<< 8)
                let mxcsr = int64 fx.[24] ||| (int64 fx.[25] <<< 8) ||| (int64 fx.[26] <<< 16) ||| (int64 fx.[27] <<< 24)
                wr64 (c + int64 OFF_FCW) fcw
                wr64 (c + int64 OFF_MXCSR) mxcsr
                for k = 0 to 255 do wr8 (c + int64 OFF_XMM + int64 k) (int fx.[160 + k])
                wr64 (c + int64 OFF_RIP) (int64 nextRip)
                struct (true, 0L, 0L)

        | _ ->
            // Universal bounce-buffer handler for ALL remaining OP_MEM instructions (GPR & SIMD)!
            let dstIsMem = insn.Dst.Kind = OP_MEM
            let srcIsMem = insn.Src.Kind = OP_MEM
            if not dstIsMem && not srcIsMem then
                putS "[ARM64-DBT] CROSSPAGE non-mem insn kind="; putd insn.Kind
                putS " rip="; putxL (int64 guestRip); nl ()
                struct (false, 0L, 4L)
            else
            let memOp = if dstIsMem then insn.Dst else insn.Src
            let isBitTestReg =
                dstIsMem && insn.Src.Kind = OP_REG &&
                (insn.Kind = IK_BT || insn.Kind = IK_BTS || insn.Kind = IK_BTR || insn.Kind = IK_BTC)
            let memSz =
                if isBitTestReg then 1
                elif memOp.Size > 0 && memOp.Size <= 16 then memOp.Size
                else 8
            let ea =
                let baseEa = computeGuestEa memOp nextRip
                if isBitTestReg then
                    let bitRaw = rdGpr insn.Src.Reg
                    let bitSigned = if insn.OpSize = 8 then bitRaw else int64 (int32 bitRaw)
                    baseEa + (bitSigned >>> 3)
                else baseEa
            let isPureWrite =
                dstIsMem && (insn.Kind = IK_MOV || insn.Kind = IK_MOVSS || insn.Kind = IK_MOVSD ||
                             insn.Kind = IK_MOVAPS || insn.Kind = IK_MOVD || insn.Kind = IK_MOVQ ||
                             insn.Kind = IK_MOVLPS || insn.Kind = IK_MOVHPS || insn.Kind = IK_SETCC ||
                             insn.Kind = IK_PEXTR || insn.Kind = IK_STMXCSR || insn.Kind = IK_MOV_FROM_SEG ||
                             insn.Kind = IK_FNSTCW || insn.Kind = IK_FNSTSW)
            let isReadOnly =
                (srcIsMem && insn.Kind <> IK_XCHG) ||
                insn.Kind = IK_CMP || insn.Kind = IK_TEST || insn.Kind = IK_BT ||
                insn.Kind = IK_LDMXCSR || insn.Kind = IK_FLDCW || insn.Kind = IK_MOV_TO_SEG ||
                insn.Kind = IK_MUL || insn.Kind = IK_IMUL1 || insn.Kind = IK_DIV || insn.Kind = IK_IDIV
            let isWriteMem = (dstIsMem && not isReadOnly) || (srcIsMem && insn.Kind = IK_XCHG)
            // 1. Validate permissions BEFORE executing so faults are 100% atomic!
            let struct (fva1, ferr1) =
                if not isPureWrite then guestReadBytes cr3Phys ea tmp memSz else struct (0L, 0L)
            if ferr1 <> 0L then struct (false, fva1, ferr1)
            else
                let struct (fva2, ferr2) =
                    if isWriteMem then guestCheckWrite cr3Phys ea memSz else struct (0L, 0L)
                if ferr2 <> 0L then struct (false, fva2, ferr2)
                else
                    // Copy input bytes to bounceBuf
                    if not isPureWrite then
                        for k = 0 to memSz - 1 do wr8 (bounceAddr + int64 k) (int tmp.[k])
                    // Rewrite the memory operand to flat [bounceAddr] and execute natively!
                    let flatMem = opMem memSz REG_NONE REG_NONE 1 ADDR_NORMAL bounceAddr
                    let patched =
                        if isBitTestReg then
                            let bitImm = int64 (int (rdGpr insn.Src.Reg) &&& 7)
                            { insn with OpSize = 1; Dst = flatMem; Src = opImm 1 bitImm }
                        elif dstIsMem then { insn with Dst = flatMem }
                        else { insn with Src = flatMem }
                    runSingleStepInsn patched nextRip
                    // Copy result bytes back to guest memory if instruction wrote to memory
                    if isWriteMem then
                        for k = 0 to memSz - 1 do tmp.[k] <- byte (rd8 (bounceAddr + int64 k))
                        guestWriteBytes cr3Phys ea tmp memSz |> ignore
                    wr64 (c + int64 OFF_RIP) (int64 nextRip)
                    struct (true, 0L, 0L)

// ---- Loud Diagnostic Logger for Unimplemented x86_64 Opcodes ----
let private logInvalidOpcode (cr3Phys: int64) (rip: uint64) =
    putS "[ARM64-DBT] UNIMPLEMENTED X64 OPCODE rip="
    putxL (int64 rip)
    putS " cr3="
    putxL cr3Phys
    putS " bytes="
    let buf = Array.zeroCreate<byte> 16
    let struct (_, _) = guestReadBytes cr3Phys (int64 rip) buf 16
    for i = 0 to 15 do
        let b = int buf.[i]
        let hi = (b >>> 4) &&& 0xF
        let lo = b &&& 0xF
        putc (if hi < 10 then 48 + hi else 87 + hi)
        putc (if lo < 10 then 48 + lo else 87 + lo)
        putc 32
    nl ()

// ---- Main Ring-3 Guest Dispatch Entry Point (Drop-in ARM64 Twin of x64 ring3Dispatch!) ----
/// Executes the Ring-3 x86_64 guest thread described by `gate.Ring3State` using
/// `Rbt.X64ToArm64` dynamic binary translation on ARM64 hardware.
/// Returns: 1 = SYSCALL, 2 = timer preemption, 3 = exception/fault (`umNativeFaultOff`/`faultAddress`/`faultError`).
let private ring3DispatchLocked (gate: Ring3Gate) (guestTeb: int64) (guestFs: int64) (armedDeadline: int64) : int =
    let st = gate.Ring3State
    let targetState = kRdPtr st 1200<bytes>
    let cr3Phys = kRd64 st 160<bytes> &&& umPageAddressMask
    let slot = getOrAllocCr3Slot cr3Phys

    // Hardware-exact CR3-reload TLB flush (512 entries = 16 KiB, ~0.2 us on Apple M1!)
    flushSoftTlb ()
    loadFromRing3State st targetState cr3Phys slot guestTeb guestFs

    let entryFn = codeCacheBase + int64 entryTrampOff
    // Always enforce a strictly bounded local slice deadline (<= 2 ms) even if another
    // thread cleared the shared timer deadline while we yielded on dbtLock!
    let now0 = ArchHw.rdCounter ()
    let freq = ArchHw.counterFreqHz ()
    let maxSliceTicks = if freq >= 500L then freq / 500L else 48000L
    let deadline =
        if armedDeadline > now0 && armedDeadline - now0 <= maxSliceTicks then armedDeadline
        else now0 + maxSliceTicks
    let mutable exitCode = 0
    let mutable running = true

    while running do
        try
            let rip = uint64 (rd64 (cpuStateBase + int64 OFF_RIP))
            let struct (blkOff, pfVa, pfErr) = ensureBlockTranslated cr3Phys slot rip
            if pfErr <> 0L then
                // Code-fetch page fault (demand-paged PE page / NX violation)
                dbtTotalPageFaults <- dbtTotalPageFaults + 1L
                saveToRing3State st targetState
                kWr64 st 1232<bytes> 14L        // vector 14 = #PF
                kWr64 st 1248<bytes> pfVa       // CR2
                kWr64 st 1256<bytes> pfErr      // 20 (not-present exec) or 21 (NX)
                exitCode <- 3
                running <- false
            else
                wr64 (cpuStateBase + int64 OFF_EXIT_REASON) 0L
                dbtTotalDispatches <- dbtTotalDispatches + 1L
                callRaw2 entryFn cpuStateBase (codeCacheBase + int64 blkOff) |> ignore
                let reason = int (rd64 (cpuStateBase + int64 OFF_EXIT_REASON))
                match reason with
                | EXIT_MISS ->
                    dbtTotalMisses <- dbtTotalMisses + 1L
                    // Check timer slice deadline on miss too so JIT compilation never starves host
                    if ArchHw.rdCounter () >= deadline then
                        dbtTotalTimerPreempts <- dbtTotalTimerPreempts + 1L
                        saveToRing3State st targetState
                        exitCode <- 2
                        running <- false
                | EXIT_BUDGET ->
                    if ArchHw.rdCounter () >= deadline then
                        dbtTotalTimerPreempts <- dbtTotalTimerPreempts + 1L
                        if dbtTotalTimerPreempts % 10000L = 0L then
                            putS "[ARM64-DBT-HB] preempts="; putd (int dbtTotalTimerPreempts)
                            putS " rip="; putxL (rd64 (cpuStateBase + int64 OFF_RIP))
                            putS " blocks="; putd (int dbtTotalBlocks)
                            putS " syscalls="; putd (int dbtTotalSyscalls)
                            putS " pf="; putd (int dbtTotalPageFaults)
                            putS " cross="; putd (int dbtTotalCrossPage)
                            nl ()
                        saveToRing3State st targetState
                        exitCode <- 2
                        running <- false
                    else
                        wr64 (cpuStateBase + int64 OFF_BUDGET) DefaultSliceBudget
                | EXIT_SYSCALL ->
                    dbtTotalSyscalls <- dbtTotalSyscalls + 1L
                    if dbtTotalSyscalls = 1L || dbtTotalSyscalls = 100L || dbtTotalSyscalls = 1000L ||
                       dbtTotalSyscalls = 5000L || (dbtTotalSyscalls - dbtLastTelemetrySyscalls >= 25000L) then
                        if dbtTotalSyscalls >= 25000L then dbtLastTelemetrySyscalls <- dbtTotalSyscalls
                        putS "[ARM64-DBT] blocks="; putd (int dbtTotalBlocks)
                        putS " x64_insns="; putd (int dbtTotalX64Insns)
                        putS " arm64_insns="; putd (int dbtTotalArm64Insns)
                        putS " patches="; putd (int dbtTotalDirectPatches)
                        putS " syscalls="; putd (int dbtTotalSyscalls)
                        putS " pf="; putd (int dbtTotalPageFaults)
                        putS " cross="; putd (int dbtTotalCrossPage)
                        putS " preempts="; putd (int dbtTotalTimerPreempts)
                        nl ()
                    saveToRing3State st targetState
                    exitCode <- 1
                    running <- false
                | EXIT_PF ->
                    dbtTotalPageFaults <- dbtTotalPageFaults + 1L
                    let lr = rd64 (cpuStateBase + int64 OFF_FAULT_LR)
                    let faultRip = lookupFaultRipRaw lr
                    if faultRip <> 0UL then wr64 (cpuStateBase + int64 OFF_RIP) (int64 faultRip)
                    let fAddr = rd64 (cpuStateBase + int64 OFF_FAULT_ADDR)
                    let fErr = rd64 (cpuStateBase + int64 OFF_FAULT_ERR)
                    if fAddr >= 0L && fAddr < 0x10000L then
                        putS "[ARM64-DBT] NULL-PF rip="; putxL (int64 faultRip)
                        putS " va="; putxL fAddr
                        putS " err="; putd (int fErr)
                        nl ()
                    saveToRing3State st targetState
                    kWr64 st 1232<bytes> 14L
                    kWr64 st 1248<bytes> fAddr
                    kWr64 st 1256<bytes> fErr
                    exitCode <- 3
                    running <- false
                | EXIT_CROSSPAGE ->
                    let lr = rd64 (cpuStateBase + int64 OFF_FAULT_LR)
                    let faultRip = lookupFaultRipRaw lr
                    if faultRip = 0UL then
                        putS "[ARM64-DBT] CROSSPAGE unknown LR="; putxL (lr - codeCacheBase); nl ()
                        saveToRing3State st targetState
                        kWr64 st 1232<bytes> 13L
                        kWr64 st 1248<bytes> 0L
                        kWr64 st 1256<bytes> 0L
                        exitCode <- 3
                        running <- false
                    else
                        let struct (ok, cva, cerr) = handleCrossPage cr3Phys faultRip
                        if not ok then
                            dbtTotalPageFaults <- dbtTotalPageFaults + 1L
                            wr64 (cpuStateBase + int64 OFF_RIP) (int64 faultRip)
                            saveToRing3State st targetState
                            kWr64 st 1232<bytes> 14L
                            kWr64 st 1248<bytes> cva
                            kWr64 st 1256<bytes> cerr
                            exitCode <- 3
                            running <- false
                | EXIT_INT3 ->
                    putS "[ARM64-DBT] INT3 rip="; putxL (rd64 (cpuStateBase + int64 OFF_RIP))
                    putS " rax="; putxL (rd64 (cpuStateBase + int64 (OFF_GPR + REG_RAX * 8)))
                    putS " rcx="; putxL (rd64 (cpuStateBase + int64 (OFF_GPR + REG_RCX * 8)))
                    nl ()
                    saveToRing3State st targetState
                    kWr64 st 1232<bytes> 3L
                    kWr64 st 1248<bytes> 0L
                    kWr64 st 1256<bytes> 0L
                    exitCode <- 3
                    running <- false
                | EXIT_INT ->
                    let vec = rd64 (cpuStateBase + int64 OFF_INT_VEC)
                    saveToRing3State st targetState
                    if vec = 0x2EL then
                        // Legacy Windows INT 0x2E syscall gate
                        exitCode <- 1
                    else
                        putS "[ARM64-DBT] INT vec="; putxL vec
                        putS " rip="; putxL (rd64 (cpuStateBase + int64 OFF_RIP))
                        putS " rcx="; putxL (rd64 (cpuStateBase + int64 (OFF_GPR + REG_RCX * 8)))
                        putS " rsp="; putxL (rd64 (cpuStateBase + int64 (OFF_GPR + REG_RSP * 8)))
                        nl ()
                        kWr64 st 1232<bytes> vec
                        kWr64 st 1248<bytes> 0L
                        kWr64 st 1256<bytes> 0L
                        exitCode <- 3
                    running <- false
                | EXIT_DIV0 ->
                    putS "[ARM64-DBT] DIV0 rip="; putxL (rd64 (cpuStateBase + int64 OFF_RIP)); nl ()
                    saveToRing3State st targetState
                    kWr64 st 1232<bytes> 0L
                    kWr64 st 1248<bytes> 0L
                    kWr64 st 1256<bytes> 0L
                    exitCode <- 3
                    running <- false
                | EXIT_UD ->
                    let badRip = uint64 (rd64 (cpuStateBase + int64 OFF_RIP))
                    logInvalidOpcode cr3Phys badRip
                    saveToRing3State st targetState
                    kWr64 st 1232<bytes> 6L
                    kWr64 st 1248<bytes> 0L
                    kWr64 st 1256<bytes> 0L
                    exitCode <- 3
                    running <- false
                | _ ->
                    let badRip = uint64 (rd64 (cpuStateBase + int64 OFF_RIP))
                    logInvalidOpcode cr3Phys badRip
                    saveToRing3State st targetState
                    kWr64 st 1232<bytes> 6L
                    kWr64 st 1248<bytes> 0L
                    kWr64 st 1256<bytes> 0L
                    exitCode <- 3
                    running <- false
        with ex ->
            let curRip = uint64 (rd64 (cpuStateBase + int64 OFF_RIP))
            putS "[ARM64-DBT] INTERNAL EXCEPTION: "
            putS ex.Message
            putS " blocks="; putd (int dbtTotalBlocks)
            putS " syscalls="; putd (int dbtTotalSyscalls)
            nl ()
            logInvalidOpcode cr3Phys curRip
            saveToRing3State st targetState
            kWr64 st 1232<bytes> 6L
            kWr64 st 1248<bytes> 0L
            kWr64 st 1256<bytes> 0L
            exitCode <- 3
            running <- false
    exitCode

let ring3Dispatch (gate: Ring3Gate) : int =
    ensureDbtInit ()
    // Capture per-call TLS MSRs & slice deadline BEFORE acquiring dbtLock so another
    // thread's procTimerStop / hwWriteMsr restore cannot clobber ours while yielding!
    let savedTeb = hwReadMsr 0xC0000102
    let savedFs = hwReadMsr 0xC0000100
    let savedArmDl = ArchIrq.arm64SliceDeadline ()
    acquireDbtLock ()
    try ring3DispatchLocked gate savedTeb savedFs savedArmDl
    finally releaseDbtLock ()
