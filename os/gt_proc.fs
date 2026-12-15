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
    let ok = gtVmMapPhys vm va (boDmaAddr bo 0) pages (boCache bo)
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

let gtCtxIdle (c: int) = if gtJobOldest c < 0 && gtEngInflight.[gtCtxEng.[c]] - 1 <> c && gtEngPending.[gtCtxEng.[c]] - 1 <> c then 1 else 0

let gtCliCanClose (cid: int) =
    if gtCtxIdle gtCliCtx.[cid * 2] = 1 && gtCtxIdle gtCliCtx.[cid * 2 + 1] = 1 then 1 else 0

let gtCtxFree (c: int) =
    gtGgttUnmap gtCtxLrcGgtt.[c] gtCtxLrcPages.[c]
    gtGgttUnmap gtCtxRingGgtt.[c] (gtRingBytes / 4096)
    bufRelease gtCtxLrcH.[c]
    bufRelease gtCtxRingH.[c]
    gtCtxUsed.[c] <- 0

let gtCliClose (cid: int) =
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

let gtA (m: int) (i: int) = msgReadI32 m (4 + 4 * i)
let gtA64 (m: int) (i: int) = (msgReadI32 m (4 + 4 * i)) ||| ((msgReadI32 m (8 + 4 * i)) <<< 32)

let gtDoExec (m: int) =
    let cid = gtA m 0
    let eng = gtA m 1
    if gtCliOk cid = 0 || eng < 0 || eng > 1 then -1
    else
    let bos : int[] = Array.zeroCreate 6
    bos.[0] <- gtA m 2
    let n = gtA m 5
    let mutable k = 0
    while k < n && k < 5 do
        bos.[k + 1] <- gtA m (6 + k)
        k <- k + 1
    let mutable ok = 1
    k <- 0
    while k <= n && k < 6 do
        if boValid bos.[k] = 0 then ok <- 0
        k <- k + 1
    if ok = 0 then -1
    else gtSubmitBatch gtCliCtx.[cid * 2 + eng] (gtA64 m 3) bos (if n + 1 > 6 then 6 else n + 1)

let gtDoFill (m: int) =
    let bo = gtA m 0
    if boValid bo = 0 then -1
    else
    let bas = boDmaAddr bo (gtA m 1)
    gtBlitFill bas (boSize bo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (boCache bo) bo

let gtDoCopy (m: int) =
    let sbo = gtA m 0
    let dbo = gtA m 5
    if boValid sbo = 0 || boValid dbo = 0 then -1
    else
    let s = boDmaAddr sbo (gtA m 1)
    let d = boDmaAddr dbo (gtA m 6)
    gtBlitCopy s (boSize sbo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) d (boSize dbo - gtA m 6) (gtA m 7) (gtA m 8) (gtA m 9) (gtA m 10) (gtA m 11) sbo dbo

let gtHandle (m: int) =
    let op = msgReadI32 m 0
    let ring = msgReadI64 m 56
    let mutable r = 0
    let mutable r2 = 0
    let mutable deferred = 0
    if op = GT_OPEN then r <- gtCliOpen ()
    elif op = GT_BO_NEW then
        let dev = if gtA m 3 > 0 then gtA m 3 else gtDev
        r <- if gtCliOk (gtA m 0) = 1 && gdCopyKind.[dev] = 1 then boCreate gtDevOps dev (gtA m 1) (gtA m 2) else 0
    elif op = GT_BO_MAP then
        let va = gtCliMap (gtA m 0) (gtA m 1)
        r <- va &&& gpuM32
        r2 <- va >>> 32
    elif op = GT_BO_UNMAP then r <- gtCliUnmap (gtA m 0) (gtA m 1)
    elif op = GT_EXEC then r <- gtDoExec m
    elif op = GT_FILL then r <- gtDoFill m
    elif op = GT_COPY then r <- gtDoCopy m
    elif op = GT_FILL_PHYS then
        r <- gtBlitFill (gtA64 m 0) (gtA m 2 * 1024) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (gtA m 8) (if gtA m 9 = 1 then BO_CACHE_UC else BO_CACHE_WB) 0
    elif op = GT_WAIT then
        let f = gtA m 0
        gtService ()                        // faults / retire before answering
        if gpuFenceDone f = 1 then r <- gtFenceStatus f
        else
            gtAddWaiter f ring
            deferred <- 1
    elif op = GT_CLOSE then
        let cid = gtA m 0
        if gtCliOk cid = 0 then r <- 0
        else
            gtCloseCid.[cid] <- 1
            gtCloseRing.[cid] <- ring
            deferred <- 1
    elif op = GT_STATS then
        gtStatsPrint ()
        r <- 1
    elif op = GT_BO_MIGRATE then r <- boMigrate gtDevOps (gtA m 0) (gtA m 1)
    elif op = GT_BO_INFO then
        let b = gtA m 0
        r <- boField b boOCur ||| (boRefs b <<< 8) ||| (boField b boOPins <<< 16)
    elif op = GT_SET_HANG_US then
        gtHangUs <- gtA m 0
        r <- 1
    else r <- 0
    msgRelease m
    if deferred = 0 then gtReply ring r r2

let gtProcMain () =
    gpuDevSetOwner gtDev (getMyPid ())
    gtInit ()
    if gtWantIrq = 1 && gtUp = 1 then gtIrqArm ()
    putS "[GT-P] started irq="
    putd gtIrqOn
    nl ()
    let req = gtReqRing
    let flag = gtIrqFlag
    let mutable running = 1
    while running = 1 do
        // Without the GT interrupt (or while it is not armed) poll every
        // 100 us while the GPU has work; block otherwise.
        let busy = gtAnyBusy ()
        // With the GT interrupt armed the poll is only a safety net.
        let tmo = if busy = 1 || gtWaitN > 0 then gtUs (if gtIrqOn = 1 then 2000 else 100) else 0
        let m = sync (Choose(Recv req, Wrap(WaitFlag flag, fun _ -> 1))) tmo
        if m > 1 then gtHandle m
        if m = 1 then gtIrqs <- gtIrqs + 1
        gtService ()
        gtWaitersPoll ()

// Start the GT owner proc (Intel GPU bound).
let gtStart () =
    if intelBar0 <> 0 && gtProcPid < 0 then
        // generic BO layer (tables only) + this device
        gpuBoInit ()
        gtDev <- gpuDevRegister GPU_DEV_IGPU_INTEL GPU_DF_SYS_COHERENT
        gdCopyKind.[gtDev] <- 1
        gtReqRing <- ringCreate 64
        let pg = pageAlloc ()
        if pg <> 0 && gtReqRing <> 0 then
            memzero pg 4096
            gtIrqFlag <- pg
            gtIrqFlagPage <- pg
            // GT interrupt: our handshake bytes go into J's MSI stub; the
            // emitter runs here and now (kernel, at boot, by intelRebuildIsr),
            // never in another proc.  Armed by the GT proc after bring-up.
            intelIsrEmitExtra <- (fun () -> gtEmitIsrGt ())
            gtWantIrq <- intelRebuildIsr ()
            intelIsrEmitExtra <- (fun () -> ())
            gtProcPid <- spawnWith 0 0 50 (fun () -> gtProcMain ())
            putS "[GT] owner proc pid="
            putd gtProcPid
            nl ()

// ============================================================================
// Client side (any proc).  Each client proc owns a reply ring.
// ============================================================================
let gtcRingNew () = ringCreate 16
let gtSx32 (v: int) = (v <<< 32) >>> 32

let gtcCall (rr: int) (op: int) (args: int[]) (n: int) =
    let m = msgAlloc 64
    if m <= 0 || gtReqRing = 0 then -1
    else
    msgWriteI32 m 0 op
    let mutable i = 0
    while i < 13 do
        msgWriteI32 m (4 + 4 * i) (if i < n then args.[i] else 0)
        i <- i + 1
    msgWriteI64 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = sync (Recv rr) 0
    let v = gtSx32 (msgReadI32 resp 0)
    msgRelease resp
    v

let gtcCall2 (rr: int) (op: int) (args: int[]) (n: int) (hiOut: int[]) =
    let m = msgAlloc 64
    if m <= 0 || gtReqRing = 0 then -1
    else
    msgWriteI32 m 0 op
    let mutable i = 0
    while i < 13 do
        msgWriteI32 m (4 + 4 * i) (if i < n then args.[i] else 0)
        i <- i + 1
    msgWriteI64 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = sync (Recv rr) 0
    let v = msgReadI32 resp 0
    hiOut.[0] <- msgReadI32 resp 4
    msgRelease resp
    v
