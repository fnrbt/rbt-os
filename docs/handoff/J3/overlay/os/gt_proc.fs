[<AutoOpen>]
module GtProc

// ============================================================================
// GT owner proc + client API (track J3).
// ============================================================================
// gtProc owns the engines (gt_intel.fs).  Clients are procs that talk to it
// over one shared request ring; each request is a msg (ipc.fs msgAlloc 64):
//   +0 op  +4.. i32 args  +56 i64 reply ring of the client
// The reply is a msg on the client's ring: +0 result, +4.. extra.
// BO handles, VAs and fences travel as ints: zero copy (gpu_bo.fs).
//
//   GT_OPEN                         -> client id (own PPGTT + bcs/rcs contexts)
//   GT_CLOSE cid                    -> 1 (waits for its jobs, unmaps, frees)
//   GT_BO_NEW cid bytes place       -> bo (the client owns one reference)
//   GT_BO_MAP cid bo                -> va (lo) / +4 va (hi) in the client PPGTT
//   GT_BO_UNMAP cid bo              -> 1 (PTEs cleared, TLB invalidated, ref dropped)
//   GT_EXEC cid eng bo vaLo vaHi n bo1..bo5 -> fence (batch at va, holds bos)
//   GT_FILL bo off pitch x y w h argb       -> fence (kernel blitter job)
//   GT_COPY sbo soff spitch sx sy dbo doff dpitch dx dy w h -> fence
//   GT_FILL_PHYS lo hi bytesK pitch x y w h argb uc -> fence (compositor targets)
//   GT_WAIT fence                   -> 1 ok / -1 error (replied when signalled)
//   GT_STATS                        -> prints counters, 1
let GT_OPEN = 1
let GT_CLOSE = 2
let GT_BO_NEW = 3
let GT_BO_MAP = 4
let GT_BO_UNMAP = 5
let GT_EXEC = 6
let GT_FILL = 7
let GT_COPY = 8
let GT_WAIT = 9
let GT_STATS = 10
let GT_FILL_PHYS = 11
let GT_SET_HANG_US = 12
let GT_BO_MIGRATE = 13              // bo target(BO_SYS/BO_VRAM) -> 1 / 0 busy / -1
let GT_BO_INFO = 14                 // bo -> current placement | refs << 8 | pins << 16

let mutable gtReqRing = 0
let mutable gtIrqFlag = 0          // page: +0 flag (ISR sets), +4 waiter state
let mutable gtProcPid = -1
let mutable gtWantIrq = 0          // J's MSI stub carries our GT handler

// ---- clients ----
let gtCliMax = 16
let gtCliUsed : int[] = Array.zeroCreate 16
let gtCliVm : int[] = Array.zeroCreate 16
let gtCliCtx : int[] = Array.zeroCreate 32      // cid*2 + engine
let gtMapMax = 64
let gtMapBo : int[] = Array.zeroCreate 1024     // cid*64 + i
let gtMapVa : int[] = Array.zeroCreate 1024
let gtMapPages : int[] = Array.zeroCreate 1024

// ---- fence waiters ----
let gtWaitMax = 64
let gtWaitFence : int[] = Array.zeroCreate 64
let gtWaitRing : int[] = Array.zeroCreate 64
let mutable gtWaitN = 0

// Device operations of the GT, handed to the BO layer per call (runs here,
// in the GT proc; nothing is stored).
let gtDevOps (op: int) (d: int) (a: int) (b: int) (c: int) =
    if op = GPU_OP_COPY then gtDevCopy d a b c
    elif op = GPU_OP_CLEAR then gtDevClear d a b c
    else
        gtService ()
        0

let gtReply (ring: int) (v: int) (v2: int) =
    let r = msgAlloc 16
    if r > 0 then
        msgWriteI32 r 0 v
        msgWriteI32 r 4 v2
        if ringTryWriteWake ring r <> 1 then msgRelease r

let gtCliOpen () =
    let mutable cid = 1
    while cid < gtCliMax && gtCliUsed.[cid] = 1 do cid <- cid + 1
    if cid >= gtCliMax then -1
    else
    let vm = gtVmNew ()
    if vm = 0 then -1
    else
    let cb = gtCtxNew GT_BCS vm cid
    let cr = gtCtxNew GT_RCS vm cid
    if cb < 0 || cr < 0 then -1
    else
    gtCliVm.[cid] <- vm
    gtCliCtx.[cid * 2 + GT_RCS] <- cr
    gtCliCtx.[cid * 2 + GT_BCS] <- cb
    gtCliUsed.[cid] <- 1
    let mutable i = 0
    while i < gtMapMax do
        gtMapBo.[cid * gtMapMax + i] <- 0
        i <- i + 1
    cid

let gtCliOk (cid: int) = if cid > 0 && cid < gtCliMax && gtCliUsed.[cid] = 1 then 1 else 0

// Map a BO into the client's PPGTT (only that client's address space).
// Map a BO's pages at va (chunked BOs piece by piece); 1 = ok.
let gtVmMapBo (vm: int) (va: int) (bo: int) (pages: int) =
    let mutable ok = 1
    let mutable p = 0
    while ok = 1 && p < pages do
        let run = boRunBytes bo (p * 4096) / 4096
        let n = if run > pages - p then pages - p else run
        if gtVmMapPhys vm (va + p * 4096) (boDmaAddr bo (p * 4096)) n (boCache bo) = 0 then ok <- 0
        p <- p + n
    ok

let gtCliMap (cid: int) (bo: int) =
    if gtCliOk cid = 0 || boValid bo = 0 then
        0
    else
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < gtMapMax do
        if gtMapBo.[cid * gtMapMax + i] = 0 then slot <- i
        i <- i + 1
    if slot < 0 then 0
    else
    let vm = gtCliVm.[cid]
    let bytes = boSize bo
    let pages = bytes / 4096
    let va = gtVmAllocVa vm bytes
    let ok = gtVmMapBo vm va bo pages
    if ok = 0 then 0
    else
    boRetain bo                                 // the mapping holds a reference
    boPin bo                                    // and keeps it in place
    gtMapBo.[cid * gtMapMax + slot] <- bo
    gtMapVa.[cid * gtMapMax + slot] <- va
    gtMapPages.[cid * gtMapMax + slot] <- pages
    va

// Unmap: clear PTEs, invalidate TLBs, then drop the reference.
let gtCliUnmapSlot (cid: int) (i: int) =
    let k = cid * gtMapMax + i
    let bo = gtMapBo.[k]
    if bo <> 0 then
        gtUnpark ()
        gtVmUnmapRange gtCliVm.[cid] gtMapVa.[k] gtMapPages.[k]
        gtTlbInvalidate ()
        gtMapBo.[k] <- 0
        boUnpin bo
        boRelease bo

let gtCliUnmap (cid: int) (bo: int) =
    if gtCliOk cid = 0 then 0
    else
    let mutable r = 0
    let mutable i = 0
    while i < gtMapMax do
        if gtMapBo.[cid * gtMapMax + i] = bo && bo <> 0 then
            gtCliUnmapSlot cid i
            r <- 1
        i <- i + 1
    r

let gtCtxIdle (c: int) =
    if gtGuc = 1 then gtGucCtxIdle c
    elif gtJobOldest c < 0 && gtEngInflight.[gtCtxEng.[c]] - 1 <> c && gtEngPending.[gtCtxEng.[c]] - 1 <> c then 1 else 0

let gtCliCanClose (cid: int) =
    if gtCtxIdle gtCliCtx.[cid * 2] = 1 && gtCtxIdle gtCliCtx.[cid * 2 + 1] = 1 then 1 else 0

let gtCtxFree (c: int) =
    gtGgttUnmap gtCtxLrcGgtt.[c] gtCtxLrcPages.[c]
    gtGgttUnmap gtCtxRingGgtt.[c] (gtRingBytes / 4096)
    bufRelease gtCtxLrcH.[c]
    bufRelease gtCtxRingH.[c]
    gtCtxUsed.[c] <- 0

// ---- per-client objects of the compositor API (gt_comp.fs) ----
// BOs a client may name: by BO index, its owner cid and full handle.
let gtBoOwner : int[] = Array.zeroCreate 1024
let gtBoHandle : int[] = Array.zeroCreate 1024
let gtBoGgtt : int[] = Array.zeroCreate 1024        // scanout BO: GGTT offset (0 = none)
let gtBoGgttPages : int[] = Array.zeroCreate 1024
let gtBoIdx (bo: int) = bo &&& 0xFFFF
let gtBoOwned (cid: int) (bo: int) =
    let i = gtBoIdx bo
    if bo <= 0 || i >= 1024 || boValid bo = 0 then 0
    elif gtBoHandle.[i] = bo && gtBoOwner.[i] = cid then 1
    else 0
let gtBoAdopt (cid: int) (bo: int) =
    let i = gtBoIdx bo
    if bo > 0 && i < 1024 then
        gtBoOwner.[i] <- cid
        gtBoHandle.[i] <- bo
        gtBoGgtt.[i] <- 0
        gtBoGgttPages.[i] <- 0
// Forget a client BO: unbind its GGTT range, drop the creation reference
// (jobs and VM mappings hold their own).
let gtBoDrop (bo: int) =
    let i = gtBoIdx bo
    if gtBoGgtt.[i] <> 0 then
        gtGgttUnmap gtBoGgtt.[i] gtBoGgttPages.[i]
        boUnpin bo
    gtBoGgtt.[i] <- 0
    gtBoOwner.[i] <- 0
    gtBoHandle.[i] <- 0
    boRelease bo

// Loaded kernels (GT_KERNEL_LOAD): id = index + 1.
let gtKMax = 32
let gtKCid : int[] = Array.zeroCreate 32
let gtKIsa : int[] = Array.zeroCreate 32           // ISA BO (mapped in the client VM)
let gtKIsaVa : int[] = Array.zeroCreate 32
let gtKPkg : int[] = Array.zeroCreate 32           // buf: our copy of the package
// Per-client scratch BO for kernel state + batches: 4 slots of 256 KiB.
let gtScrSlots = 4
let gtScrSlotBytes = 262144
let gtScrBo : int[] = Array.zeroCreate 16
let gtScrVa : int[] = Array.zeroCreate 16
let gtScrFence : int[] = Array.zeroCreate 64       // cid*4 + slot: last job fence
let gtScrNext : int[] = Array.zeroCreate 16

let gtCliFreeOwned (cid: int) =
    let mutable i = 1
    while i < 1024 do
        if gtBoOwner.[i] = cid && gtBoHandle.[i] <> 0 then gtBoDrop gtBoHandle.[i]
        i <- i + 1
    let mutable k = 0
    while k < gtKMax do
        if gtKCid.[k] = cid then
            boRelease gtKIsa.[k]
            bufRelease gtKPkg.[k]
            gtKCid.[k] <- 0
        k <- k + 1
    if gtScrBo.[cid] <> 0 then
        boRelease gtScrBo.[cid]
        gtScrBo.[cid] <- 0

let gtCliClose (cid: int) =
    gtCliFreeOwned cid
    let mutable i = 0
    while i < gtMapMax do
        gtCliUnmapSlot cid i
        i <- i + 1
    gtCtxFree gtCliCtx.[cid * 2]
    gtCtxFree gtCliCtx.[cid * 2 + 1]
    gtVmFree gtCliVm.[cid]
    gtCliUsed.[cid] <- 0

// Pending closes (a client's jobs must finish first).
let gtCloseCid : int[] = Array.zeroCreate 16
let gtCloseRing : int[] = Array.zeroCreate 16

let gtAddWaiter (f: int) (ring: int) =
    if gtWaitN < gtWaitMax then
        gtWaitFence.[gtWaitN] <- f
        gtWaitRing.[gtWaitN] <- ring
        gtWaitN <- gtWaitN + 1
    else gtReply ring 0 0

let gtFenceStatus (f: int) = if gpuFenceError f = 1 then -1 else 1

let gtWaitersPoll () =
    let mutable i = 0
    while i < gtWaitN do
        let f = gtWaitFence.[i]
        if gpuFenceDone f = 1 then
            gtReply gtWaitRing.[i] (gtFenceStatus f) 0
            gtWaitN <- gtWaitN - 1
            gtWaitFence.[i] <- gtWaitFence.[gtWaitN]
            gtWaitRing.[i] <- gtWaitRing.[gtWaitN]
        else i <- i + 1
    let mutable k = 1
    while k < gtCliMax do
        if gtCloseCid.[k] = 1 && gtCliCanClose k = 1 then
            gtCliClose k
            gtCloseCid.[k] <- 0
            gtReply gtCloseRing.[k] 1 0
        k <- k + 1

let gtStatsPrint () =
    putS "[GT] stats: submits="
    putd gtSubmits
    putS " csb="
    putd gtCsbEvents
    putS " retired="
    putd gtRetired
    putS " jobs-live="
    putd gtJobsLive
    putS " job-errors="
    putd gtJobErrors
    putS " resets="
    putd gtResets
    putS " faults="
    putd gtFaults
    putS " irqs="
    putd gtIrqs
    putS " ggtt-pages="
    putd gtGgttUsed
    putS " bo-live="
    putd boLive
    putS " tlb-timeouts="
    putd gtTlbTimeouts
    nl ()

