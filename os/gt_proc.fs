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
//   GT_OPEN                         -> client id (own PPGTT, lazy engine contexts)
//   GT_CLOSE cid                    -> 1 (waits for its jobs, unmaps, frees)
//   GT_BO_NEW cid bytes place       -> bo (the client owns one reference)
//   GT_BO_MAP cid bo                -> va (lo) / +4 va (hi) in the client PPGTT
//   GT_BO_UNMAP cid bo              -> 1 (PTEs cleared, TLB invalidated, ref dropped)
//   GT_EXEC cid eng bo vaLo vaHi n bo1..bo5 -> fence (batch at va, holds bos)
//   GT_FILL bo off pitch x y w h argb       -> fence (kernel blitter job)
//   GT_COPY sbo soff spitch sx sy dbo doff dpitch dx dy w h -> fence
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
let GT_SET_HANG_US = 12
let GT_BO_MIGRATE = 13              // bo target(BO_SYS/BO_VRAM) -> 1 / 0 busy / -1
let GT_BO_INFO = 14                 // bo -> current placement | refs << 8 | pins << 16

// The opt-in legacy batch diagnostics use this ring; the compositor does not
// receive it and normal boot does not create it.
let mutable gtReqRing = 0
let mutable gtProcPid = -1

// ---- clients ----
let gtCliMax = gtVmMax
let gtCliUsed : int[] = Array.zeroCreate gtCliMax
let gtCliVm : int[] = Array.zeroCreate gtCliMax
let gtCliCtx : int[] = Array.zeroCreate (gtCliMax * gtEngMax)
let gtCliCtxSlot (cid: int) (e: int) = cid * gtEngMax + e
let gtMapMax = 64
let gtMapBo : int[] = Array.zeroCreate 1024     // cid*64 + i
let gtMapVa : GpuVa[] = Array.zeroCreate 1024
let gtMapPages : int[] = Array.zeroCreate 1024

// ---- fence waiters ----
let gtWaitMax = 64
let gtWaitFence : int[] = Array.zeroCreate 64
let gtWaitRing : int[] = Array.zeroCreate 64
let mutable gtWaitN = 0

// A diagnostic GT may have no display IRQ route. In that case a submitted
// transaction must wait directly on its DMA completion, never on an idle
// timer. Only inspect engines with pending ownership, and stop at the same
// no-progress deadline used by the interrupt path.
let private gtDmaReady () =
    let mutable ready = gucHasEvents ()
    let mutable e = 0
    while not ready && gtGuc = 0 && e < gtEngCount do
        if gtEngQuarantined.[e] = 0 && (gtEngPending.[e] > 0 || gtEngInflight.[e] > 0) then
            ready <- gtCsbReady e
        e <- e + 1
    let mutable c = 0
    while not ready && gtJobsLive <> 0 && c < gtCtxMax do
        if gtCtxUsed.[c] = 1 && gtCtxBanned.[c] = 0 then
            let bc = gtCtxBc c
            ready <- kRd32 bc 0<bytes> &&& 0xFFFFFF <> kRd32 bc 12<bytes>
        c <- c + 1
    ready

let private gtAwait events limit =
    if gtIrqOn = 1 || deadlineIsNever limit then syncUntil events limit
    else
        while not (deadlinePassed limit) && not (gtDmaReady ()) do
            cpuPause ()
            procCheckpoint () |> ignore
        trySync events

// Device operations handed to the BO layer per call (nothing is stored).
let gtDevOps irq (op: int) (d: int) (a: DmaAddr) (b: DmaAddr) (c: int) =
    if op = GPU_OP_COPY then gtDevCopy d a b c
    elif op = GPU_OP_CLEAR then gtDevClear d a c 0
    elif op = GPU_OP_WAIT then
        // The owner itself issues eviction copies. It must submit GuC
        // tails and service the IRQ before its CPU fence can advance.
        let limit = deadlineInMs 50L<ms>
        gtSvc ()
        while gpuFenceDone c = 0 && not (deadlinePassed limit) do
            if not (gucHasEvents ()) then gtAwait irq limit |> ignore
            gtSvc ()
        gpuFenceDone c
    else 0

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
    gtCliVm.[cid] <- vm
    let mutable e = 0
    while e < gtEngCount do
        gtCliCtx.[gtCliCtxSlot cid e] <- -1
        e <- e + 1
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
        gpuVaOf 0L
    else
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < gtMapMax do
        if gtMapBo.[cid * gtMapMax + i] = 0 then slot <- i
        i <- i + 1
    if slot < 0 then gpuVaOf 0L
    else
    let vm = gtCliVm.[cid]
    let bytes = boSize bo
    let pages = bytes / 4096
    let va = gtVmAllocVa vm bytes
    let before = gtVmMapped.[vm]
    let ok = gtVmMapPhys vm va (boDmaAddr bo 0<bytes>) pages (boCache bo)
    if ok = 0 then
        gtVmClearRange vm va (gtVmMapped.[vm] - before)
        gpuVaOf 0L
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
    let mutable e = 0
    let mutable idle = 1
    while idle = 1 && e < gtEngCount do
        let c = gtCliCtx.[gtCliCtxSlot cid e]
        if c >= 0 then idle <- gtCtxIdle c
        e <- e + 1
    idle

let gtCtxFree (c: int) =
    let e = gtCtxEng.[c]
    if gtEngLast.[e] = c + 1 then gtEngLast.[e] <- 0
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
    let mutable e = 0
    while e < gtEngCount do
        let c = gtCliCtx.[gtCliCtxSlot cid e]
        if c >= 0 then gtCtxFree c
        e <- e + 1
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

// Error fences cannot be observed as finished while the GuC can still DMA
// through the failed job's BOs.
let gtFenceReady (f: int) =
    let mutable ready = gpuFenceDone f
    let mutable j = 0
    while ready = 1 && j < gtJobMax do
        if gtJobUsed.[j] = 1 && gtJobFence.[j] = f then
            let c = gtJobCtx.[j]
            if gtEngQuarantined.[gtCtxEng.[c]] = 1 || (gtGuc = 1 && gtCtxBanned.[c] = 1) then ready <- 0
        j <- j + 1
    ready

let gtWaitersPoll () =
    let mutable i = 0
    while i < gtWaitN do
        let f = gtWaitFence.[i]
        if gtFenceReady f = 1 then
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
let gtA64 (m: int) (i: int) = (int64 (msgReadI32 m (4 + 4 * i)) &&& 4294967295L) ||| ((int64 (msgReadI32 m (8 + 4 * i)) &&& 4294967295L) <<< 32)

// GT_EXEC is a trusted diagnostic, not a public raw-command interface.
// Even here require the batch address to name the pinned BO in this VM.
let private gtMappedBatch cid bo (va: GpuVa) =
    let mutable found = false
    let mutable i = 0
    while not found && i < gtMapMax do
        let k = cid * gtMapMax + i
        if gtMapBo.[k] = bo then
            let offset = int64 va - int64 gtMapVa.[k]
            found <- offset >= 0L && offset <= int64 gtMapPages.[k] * 4096L - 4L
        i <- i + 1
    found

let gtDoExec (m: int) =
    let cid = gtA m 0
    let eng = gtA m 1
    if gtCliOk cid = 0 || eng < 0 || eng >= gtEngCount || gtA m 5 < 0 || gtA m 5 > 5 then -1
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
    let va = gpuVaOf (gtA64 m 3)
    if ok = 0 || (gtIsGen9 () && not (gtMappedBatch cid bos.[0] va)) then -1
    else
        gtUnpark ()
        let slot = gtCliCtxSlot cid eng
        let c =
            if gtUp = 0 then -1
            elif gtCliCtx.[slot] >= 0 then gtCliCtx.[slot]
            else
                let next = gtCtxNew eng gtCliVm.[cid] cid
                gtCliCtx.[slot] <- next
                next
        if c < 0 then -1
        else gtSubmitBatch c va bos (n + 1)

let gtDoFill (m: int) =
    let bo = gtA m 0
    if boValid bo = 0 then -1
    else
    let bas = boDmaAddr bo (gtA m 1 * 1<bytes>)
    gtBlitFill bas (boSize bo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (boCache bo) bo

let gtDoCopy (m: int) =
    let sbo = gtA m 0
    let dbo = gtA m 5
    if boValid sbo = 0 || boValid dbo = 0 then -1
    else
    let s = boDmaAddr sbo (gtA m 1 * 1<bytes>)
    let d = boDmaAddr dbo (gtA m 6 * 1<bytes>)
    gtBlitCopy s (boSize sbo - gtA m 1) (gtA m 2) (gtA m 3) (gtA m 4) d (boSize dbo - gtA m 6) (gtA m 7) (gtA m 8) (gtA m 9) (gtA m 10) (gtA m 11) sbo dbo

let gtHandle irq (m: int) =
    let op = msgReadI32 m 0
    let ring = msgReadI32 m 56
    let mutable r = 0
    let mutable r2 = 0
    let mutable deferred = 0
    if gtUp = 0 then r <- -1
    elif op = GT_OPEN then r <- gtCliOpen ()
    elif op = GT_BO_NEW then
        let dev = if gtA m 3 > 0 then gtA m 3 else gtDev
        r <- if gtCliOk (gtA m 0) = 1 && (gdCopyKind (dev)) = 1 then boCreate (gtDevOps irq) dev (gtA m 1) (gtA m 2) else 0
    elif op = GT_BO_MAP then
        let va = gtCliMap (gtA m 0) (gtA m 1)
        r <- int (int64 va &&& 4294967295L)
        r2 <- int (int64 va >>> 32)
    elif op = GT_BO_UNMAP then
        let cid = gtA m 0
        // A job can address any VA in its own PPGTT, not just the named
        // BOs. Don't drop a mapping's pin while that VM still owns DMA.
        if gtCliOk cid = 1 && gtCliCanClose cid = 1 then r <- gtCliUnmap cid (gtA m 1)
    elif op = GT_EXEC then r <- gtDoExec m
    elif op = GT_FILL then r <- gtDoFill m
    elif op = GT_COPY then r <- gtDoCopy m
    elif op = GT_WAIT then
        let f = gtA m 0
        gtSvc ()                        // faults / retire before answering
        if gtFenceReady f = 1 then r <- gtFenceStatus f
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
    elif op = GT_BO_MIGRATE then r <- boMigrate (gtDevOps irq) (gtA m 0) (gtA m 1)
    elif op = GT_BO_INFO then
        let b = gtA m 0
        r <- boField b boOCur ||| (boRefs b <<< 8) ||| (boField b boOPins <<< 16)
    elif op = GT_SET_HANG_US then
        gtHangUs <- gtA m 0
        r <- 1
    else r <- 0
    msgRelease m
    if deferred = 0 then gtReply ring r r2

// The display gets a single ordered BCS queue. The target is fixed at wiring:
// one linear shadow plus two display-owned scanout allocations. Copy inputs
// must be separately granted for each operation, and are mapped read-only.
let private gtSurfaceFillOp = 1
let private gtSurfaceCopyOp = 2
let private gtSurfacePresentOp = 3
let private gtSurfaceRequestBytes = 36
let private gtSurfaceShadowVa = gpuVaOf 0x100000000L
let private gtSurfaceScanout0Va = gpuVaOf 0x200000000L
let private gtSurfaceScanout1Va = gpuVaOf 0x300000000L
let private gtSurfaceSourceVa = gpuVaOf 0x400000000L

[<Struct>]
type GtSurfacePort =
    private
        { Commands: SendEndpoint
          Completions: RecvEndpoint
          Worker: int
          Snapshot: int
          Request: int }

[<Struct>]
type private GtSurfaceTarget =
    { Shadow: int
      Pitch: int<bytes>
      Width: int
      Height: int
      Scanout0: DmaAddr
      Scanout1: DmaAddr
      ScanoutPitch: int<bytes>
      ScanoutPages: int
      Tiling: int }

type private GtSurfaceOwner =
    { Target: GtSurfaceTarget
      Commands: RecvEndpoint
      Completions: SendEndpoint
      DisplaySerial: int
      Request: int
      mutable StallAt: int
      mutable Vm: int
      mutable Ctx: int
      mutable Pending: int
      mutable Source: int
      mutable SourcePages: int
      mutable Closed: bool }

let private gtSurfaceScanoutVa slot =
    if slot = 0 then gtSurfaceScanout0Va else gtSurfaceScanout1Va

let private gtSurfaceMapTarget (d: GtSurfaceOwner) =
    let t = d.Target
    let bytes = (int t.Pitch) * t.Height
    let pages = (bytes + 4095) / 4096
    let shadow = bufAddrPtr t.Shadow
    let vm = gtVmNew ()
    d.Vm <- vm
    if vm = 0 || kIsNull shadow || bytes > bufCap t.Shadow then false
    else
    gtVmMapPhys vm gtSurfaceShadowVa (gpuDmaMap gtDev shadow) pages BO_CACHE_WB = 1 &&
        gtVmMapPhys vm gtSurfaceScanout0Va t.Scanout0 t.ScanoutPages BO_CACHE_WB = 1 &&
        gtVmMapPhys vm gtSurfaceScanout1Va t.Scanout1 t.ScanoutPages BO_CACHE_WB = 1 &&
        gtInvalidateEngineTlb GT_BCS

let private gtSurfaceDropSource (d: GtSurfaceOwner) =
    if d.Source <> 0 then
        // The preceding fence has been retired, or no job was submitted.
        // Invalidate before a future submission can reference this VA.
        if d.SourcePages > 0 then gtVmClearRange d.Vm gtSurfaceSourceVa d.SourcePages
        d.SourcePages <- 0
        bufRelease d.Source
        d.Source <- 0

let private gtSurfaceMapSource (d: GtSurfaceOwner) (bytes: int64<bytes>) =
    let src = d.Source
    if src = 0 || src = d.Target.Shadow || bytes > int64 (bufCap src) * 1L<bytes> then false
    else
        let pages = int ((bytes + 4095L<bytes>) / 4096L<bytes>)
        let mutable chunk = 0
        let mutable ok = true
        let baseCount = gtVmMapped.[d.Vm]
        while ok && d.SourcePages < pages do
            let ptr = bufChunkPtr src chunk
            let n = min (pages - d.SourcePages) (bufChunkBytes src chunk / 4096)
            ok <- n > 0 && not (kIsNull ptr) &&
                  gtVmMapReadOnly d.Vm (gpuVaAdd gtSurfaceSourceVa (d.SourcePages * 4096<bytes>)) (gpuDmaMap gtDev ptr) n = 1
            d.SourcePages <- gtVmMapped.[d.Vm] - baseCount
            chunk <- chunk + 1
        ok && gtInvalidateEngineTlb GT_BCS

let private gtSurfaceRearm (c: int) =
    // A private timeline is reused only after all failed work retired and
    // the hardware context stopped. No old completion escapes the port.
    let tl = gtCtxTl.[c]
    gtCtxInitRegs c
    kWr32 (gtCtxBc c) 0<bytes> (fenceTlLast tl)
    fenceTimelineResume tl
    gtCtxBanned.[c] <- 0
    gucCtxSince.[c] <- 0L<us>
    putS "[GT-D] BCS context rearmed\n"

let private gtSurfaceStall (c: int) =
    let scratch = gtCtxBcGgtt c + 16
    kWr32 (gtCtxBc c) 16<bytes> 0
    gtEmit c ((0x1C <<< 23) ||| (1 <<< 22) ||| (1 <<< 15) ||| (4 <<< 12) ||| 2)
    gtEmit c 1
    gtEmit c scratch
    gtEmit c 0

let private gtSurfaceReply (d: GtSurfaceOwner) status =
    if bufGiveTo d.Request d.DisplaySerial = 1 then
        let _ = endpointTrySendTo d.Completions d.DisplaySerial status
        ()
    else
        bufRelease d.Request
        d.Closed <- true

let private gtSurfaceSubmit (d: GtSurfaceOwner) op a b sx sy x y w h =
    let t = d.Target
    let p = int t.Pitch
    let slot = a
    let sp = b
    let validRect =
        x >= 0 && y >= 0 && w > 0 && h > 0 && w <= t.Width - x && h <= t.Height - y &&
        x + w <= 32767 && y + h <= 32767
    let validSource =
        op <> gtSurfaceCopyOp ||
        (sx >= 0 && sy >= 0 && sp > 0 && sp <= gtPitchMax () && (sp &&& 3) = 0 &&
         w <= sp / 4 - sx && sy <= 32767 - h)
    let scanoutPitch = if t.Tiling = 0 then int t.ScanoutPitch else int t.ScanoutPitch / 4
    if gtUp = 0 || d.Closed || d.Pending <> 0 || gtEngQuarantined.[GT_BCS] <> 0 ||
       not validRect || not validSource || p <= 0 || p > gtPitchMax () ||
       (op = gtSurfacePresentOp && (slot < 0 || slot > 1 || scanoutPitch <= 0 || scanoutPitch > gtPitchMax ())) then 0
    else
        gtUnpark ()
        if gtUp = 1 && d.Ctx < 0 && d.Vm = 0 then
            if gtSurfaceMapTarget d then d.Ctx <- gtCtxNew GT_BCS d.Vm 0
            if d.Ctx < 0 && d.Vm <> 0 then
                gtVmFree d.Vm
                d.Vm <- 0
        let c = d.Ctx
        if gtUp = 0 || c < 0 || (gtCtxBanned.[c] = 1 && gtCtxIdle c = 0) then 0
        else
            if gtCtxBanned.[c] = 1 then gtSurfaceRearm c
            let mapped =
                if op <> gtSurfaceCopyOp then true
                else
                    let last = (int64 (sy + h - 1) * int64 sp + 4L * int64 (sx + w)) * 1L<bytes>
                    gtSurfaceMapSource d last
            let j = if mapped && gtRingSpace c >= 256 then gtJobNew c else -1
            if j < 0 then
                gtSurfaceDropSource d
                0
            else
                gtEmit c MI_ARB_CHECK
                if d.StallAt > 0 then
                    d.StallAt <- d.StallAt - 1
                    if d.StallAt = 0 then gtSurfaceStall c
                if op = gtSurfaceFillOp then gtEmitColor c gtSurfaceShadowVa p x y w h a gtMocsWb
                elif op = gtSurfaceCopyOp then gtEmitCopy c gtSurfaceSourceVa sp sx sy gtSurfaceShadowVa p x y w h 0
                else gtEmitCopy c gtSurfaceShadowVa p x y (gtSurfaceScanoutVa slot) (int t.ScanoutPitch) x y w h t.Tiling
                gtJobClose j c

let private gtSurfaceReceiveSource (d: GtSurfaceOwner) (request: KPtr) op =
    if op = gtSurfaceCopyOp then
        let src = kRd32 request 4<bytes>
        if bufTakeFrom src d.DisplaySerial = 1 then d.Source <- src

let private gtSurfaceRequest (d: GtSurfaceOwner) =
    if bufTakeFrom d.Request d.DisplaySerial = 1 then
        let request = bufAddrPtr d.Request
        let op = kRd32 request 0<bytes>
        gtSurfaceReceiveSource d request op
        if op = gtSurfaceFillOp || op = gtSurfaceCopyOp || op = gtSurfacePresentOp then
            d.Pending <-
                gtSurfaceSubmit d op (kRd32 request 4<bytes>) (kRd32 request 8<bytes>)
                    (kRd32 request 12<bytes>) (kRd32 request 16<bytes>) (kRd32 request 20<bytes>)
                    (kRd32 request 24<bytes>) (kRd32 request 28<bytes>) (kRd32 request 32<bytes>)
        if d.Pending = 0 then
            gtSurfaceDropSource d
            gtSurfaceReply d 0

let private gtSurfacePoll (d: GtSurfaceOwner) =
    // On a reset timeout the engine can still DMA; do not acknowledge and
    // do not release or unmap memory. The previous scanout remains live.
    if d.Pending <> 0 && gtFenceReady d.Pending = 1 then
        let error = gpuFenceError d.Pending = 1
        if not error || gtCtxIdle d.Ctx = 1 then
            gtSurfaceDropSource d
            d.Pending <- 0
            if not d.Closed then gtSurfaceReply d (if error then 2 else 1)
            else bufRelease d.Request
    if d.Closed && d.Pending = 0 && (d.Ctx < 0 || gtCtxIdle d.Ctx = 1) then
        // Controller death cancels unread endpoint words. The exclusively
        // transferred request still carries its source grant, if any.
        if bufTakeFrom d.Request d.DisplaySerial = 1 then
            let request = bufAddrPtr d.Request
            gtSurfaceReceiveSource d request (kRd32 request 0<bytes>)
            gtSurfaceDropSource d
            bufRelease d.Request
        if d.Ctx >= 0 then
            gtUnpark ()
            gtCtxFree d.Ctx
        if d.Vm <> 0 then gtVmFree d.Vm
        bufRelease d.Target.Shadow
        true
    else false

type private GtProcWiring =
    { DiagnosticRequests: int
      Irq: IrqWait
      UseIrq: bool
      DeviceId: int
      Revision: int
      Firmware: FwPort
      Display: GtSurfaceOwner option }

// A job has an absolute no-progress deadline. Requests, unrelated IRQs
// and diagnostic waiters never restart it or create a new periodic wake.
let private gtServiceDeadline () =
    if gtGuc = 1 then
        if gucHasEvents () then deadlineInUs 0L<us> else gucHangDue
    else
        let mutable due = deadlineNever
        for e = 0 to gtEngCount - 1 do
            if gtEngQuarantined.[e] = 0 && (gtEngInflight.[e] > 0 || gtEngPending.[e] > 0) then
                if gtCsbReady e then due <- deadlineInUs 0L<us>
                else due <- deadlineEarliest due (lyrDeadlineAt gtEngBusySince.[e] (gtUs gtHangUs))
        due

let private gtProcMain (w: GtProcWiring) =
    gpuDevSetOwner gtDev (int (selfPid ()))
    gtInit w.DeviceId
    if gtUp = 1 && gtInfo.Guc = 1 then gtGucBringUp w.UseIrq w.DeviceId w.Revision (fwClientOpen w.Firmware) "i915/adlp_guc_70.bin" "i915/tgl_huc.bin"
    if w.UseIrq && gtUp = 1 then gtIrqArm ()
    putS "[GT-P] started irq="
    putd gtIrqOn
    nl ()
    bufCapStrict ()
    let mutable display =
        match w.Display with
        | Some d when bufTakeFrom d.Target.Shadow d.DisplaySerial = 1 -> w.Display
        | _ -> None
    // Start in CPU mode; firmware startup never holds up first paint.
    match display with
    | Some d when d.StallAt = 0 ->
        endpointTrySendTo d.Completions d.DisplaySerial (if gtUp = 1 then 3 else 0) |> ignore
    | _ -> ()
    let mutable surfaceEvent = false
    let irq = Wrap(WaitIrq w.Irq, fun _ -> 1)
    let diagnostic = if w.DiagnosticRequests <> 0 then Choose(Recv w.DiagnosticRequests, irq) else irq
    let displayEvents =
        match display with
        | Some d ->
            let receive =
                Wrap(endpointRecvEvent d.Commands, fun m ->
                    surfaceEvent <- true
                    m)
            Choose(receive, diagnostic)
        | None -> diagnostic
    // The engine owner outlives a display connection. Device-wide HWSP,
    // interrupt and GuC allocations are not display-owned and must remain
    // pinned until the device itself is shut down.
    while true do
        let deadline = gtServiceDeadline ()
        surfaceEvent <- false
        let events = match display with Some d when not d.Closed -> displayEvents | _ -> diagnostic
        let m = gtAwait events deadline
        if surfaceEvent then
            match display with
            | Some d ->
                if m = ENDPOINT_CLOSED || procSerialAlive d.DisplaySerial = 0 then d.Closed <- true
                elif m = 1 then gtSurfaceRequest d
            | None -> ()
        elif m > 1 then gtHandle irq m
        elif m = 1 then gtIrqs <- gtIrqs + 1
        gtSvc ()
        if w.DiagnosticRequests <> 0 then gtWaitersPoll ()
        match display with
        | Some d ->
            if procSerialAlive d.DisplaySerial = 0 then d.Closed <- true
            if gtSurfacePoll d then display <- None
        | None -> ()

// Compose the fixed display grant from the bound Intel primary. Only the
// endpoints and a buffer recipient are returned to the compositor.
let gtStart (firmware: FwPort) (diagnostics: bool) (stallAt: int) : GtSurfacePort option =
    let did = if int64 intelMmio <> 0L then gpuPciDid else 0
    let eligible =
        intelDispOn = 1 && intelShadowBuf <> 0 && intelIsDgfx = 0 &&
        (not (gtIsGen9Device did) || intelTiling = planeTileLinear || intelTiling = planeTileX)
    if not (gtSupportsSurfaceCommands did) then
        if diagnostics && did <> 0 then putS "[GT] init FAILED: no supported GT record\n"
        None
    elif not eligible && not diagnostics then None
    else
        // The desktop keeps drawing during a blit. Only the opt-in, ordered
        // hardware proof maps the canonical shadow directly into the GT.
        let snapshot =
            if not eligible then 0
            elif stallAt <> 0 then intelShadowBuf
            else bufAlloc (intelShadowStride * intelModeH)
        // Serial zero is the kernel. Keep the fixed DMA backing pinned even
        // if both endpoint owners die before the device retires a command.
        let surface = snapshot <> 0 && bufIsContig snapshot = 1 && bufShareTo snapshot 0 = 1
        if not surface && snapshot <> 0 && snapshot <> intelShadowBuf then bufRelease snapshot
        let target =
            if not surface then None
            else
                Some
                    { Shadow = snapshot; Pitch = intelShadowStride * 1<bytes>; Width = intelModeW; Height = intelModeH
                      Scanout0 = dmaOfPaddr (paddrOf (intelBufPhys 0)); Scanout1 = dmaOfPaddr (paddrOf (intelBufPhys 1))
                      ScanoutPitch = intelFbStride * 1<bytes>; ScanoutPages = intelFbPages
                      Tiling = if intelTiling = planeTileX then 1 elif intelTiling = planeTileY then 2 else 0 }
        let req = if diagnostics then ringCreate 64 else 0
        let struct (cmdCtl, cmdTx, cmdRx) =
            if surface then endpointCreate 2 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        let struct (doneCtl, doneTx, doneRx) =
            if surface then endpointCreate 2 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        let h = bufAlloc 4096
        let request = if surface then bufAlloc gtSurfaceRequestBytes else 0
        let serial = bufMe ()
        let identity =
            if not (surface || diagnostics) || h = 0 || (diagnostics && req = 0) || (surface && (request = 0 || int64 cmdTx = 0L || int64 doneRx = 0L)) then 0L<procidentity>
            else
                gpuBoInit ()
                gtDev <- gpuDevRegister GPU_DEV_IGPU_INTEL GPU_DF_SYS_COHERENT
                gdSetCopyKind gtDev 1
                let irq = irqWaitAlloc ()
                let useIrq =
                    let extra = bufAddrPtr h
                    let extraBytes = gtBuildIsrExtra did extra (rtIrqCounter irq)
                    intelRebuildIsr extra extraBytes = 1
                spawnWithEndpointWiring "gt" 0 (heapSize 1048576L<bytes>) 0L<bytes>
                    (fun child ->
                        let fw = if gtWantsGuCFirmware did then fwMovePort firmware child false else Some fwNoPort
                        match fw with
                        | None -> None
                        | Some assigned ->
                            match target with
                            | None ->
                                Some { DiagnosticRequests = req; Irq = irq; UseIrq = useIrq; DeviceId = did; Revision = gpuPciRevision; Firmware = assigned; Display = None }
                            | Some target ->
                                let rx = endpointMoveRecv cmdRx child false
                                let tx = endpointMoveSend doneTx child false
                                let childSerial = int (int64 child >>> 32)
                                if int64 rx = 0L || int64 tx = 0L || bufShareTo target.Shadow childSerial <> 1 then None
                                else
                                    let d =
                                        { Target = target; Commands = rx; Completions = tx; DisplaySerial = serial
                                          Request = request; StallAt = stallAt; Vm = 0; Ctx = -1; Pending = 0; Source = 0
                                          SourcePages = 0; Closed = false }
                                    Some { DiagnosticRequests = req; Irq = irq; UseIrq = useIrq; DeviceId = did; Revision = gpuPciRevision; Firmware = assigned; Display = Some d })
                    gtProcMain
        if h <> 0 then bufRelease h
        if int64 identity = 0L then
            if surface then
                bufCancelGrant snapshot 0
                if snapshot <> intelShadowBuf then bufRelease snapshot
            let _ = endpointRevoke cmdCtl
            let _ = endpointRevoke doneCtl
            if request <> 0 then bufRelease request
            if req <> 0 then ringFree req
            None
        else
            if diagnostics then
                gtReqRing <- req
                gtProcPid <- int (procIdentityPid identity)
            if surface then
                Some { Commands = cmdTx; Completions = doneRx; Worker = int (int64 identity >>> 32)
                       Snapshot = snapshot; Request = request }
            else None

// Move the reusable request buffer to the worker, which moves it back after
// retirement. Endpoint closure is not evidence that dispatched DMA stopped.
let private gtcSurfaceSend (port: GtSurfacePort) op a b sx sy x y w h =
    let worker = endpointReceiverForSend port.Commands
    if worker <= 0 || worker <> port.Worker then 0
    elif op = gtSurfaceCopyOp && bufShareTo a worker <> 1 then 0
    else
        let request = bufAddrPtr port.Request
        kWr32 request 0<bytes> op
        kWr32 request 4<bytes> a
        kWr32 request 8<bytes> b
        kWr32 request 12<bytes> sx
        kWr32 request 16<bytes> sy
        kWr32 request 20<bytes> x
        kWr32 request 24<bytes> y
        kWr32 request 28<bytes> w
        kWr32 request 32<bytes> h
        dmaWmb ()
        if bufGiveTo port.Request worker <> 1 then
            if op = gtSurfaceCopyOp then bufCancelGrant a worker
            0
        elif endpointTrySendTo port.Commands worker 1 <> 1 then
            bufReclaim port.Request worker
            if op = gtSurfaceCopyOp then bufCancelGrant a worker
            0
        else 1

let gtcPresentEvent (port: GtSurfacePort) = endpointRecvEvent port.Completions

// A completion without the returned grant cannot certify quiescence.
let gtcSurfaceComplete (port: GtSurfacePort) status =
    if status < 0 || bufTakeFrom port.Request port.Worker <> 1 then ENDPOINT_CLOSED
    else status

let gtcQueuePresent (port: GtSurfacePort) slot x y w h =
    let stride = intelShadowStride * 1<bytes>
    let off = (y * intelShadowStride + x * 4) * 1<bytes>
    let dst = kAdd (bufAddrPtr port.Snapshot) off
    kCopyRows dst stride (kAdd intelShadow off) stride (w * 4<bytes>) h
    gtcSurfaceSend port gtSurfacePresentOp slot 0 0 0 x y w h

// Synchronous operations are confined to the hardware proof, including
// its injected 200ms hang. No timeout or endpoint death returns a buffer
// to the allocator, nor permits a second use of that request or shadow.
[<PerProc>]
let mutable gtcProofLost = false

let private gtcSurfaceCall (port: GtSurfacePort) op a b sx sy x y w h =
    let copy = op = gtSurfaceCopyOp
    if gtcProofLost || port.Snapshot <> intelShadowBuf || (copy && bufShareTo a 0 <> 1) then 0
    else
        let status =
            if gtcSurfaceSend port op a b sx sy x y w h <> 1 then 0
            else
                let reply = syncUntil (gtcPresentEvent port) (deadlineInMs 1000L<ms>)
                gtcSurfaceComplete port reply
        if status = ENDPOINT_CLOSED then
            gtcProofLost <- true
            putS "[GT-D] proof lost completion; DMA backing quarantined\n"
        elif copy then bufCancelGrant a 0
        status

let gtcSurfaceFill port x y w h color =
    gtcSurfaceCall port gtSurfaceFillOp color 0 0 0 x y w h

let gtcSurfaceCopy port source (pitch: int<bytes>) sx sy x y w h =
    gtcSurfaceCall port gtSurfaceCopyOp source (int pitch) sx sy x y w h

let gtcSurfacePresent port slot x y w h =
    gtcSurfaceCall port gtSurfacePresentOp slot 0 0 0 x y w h

// Legacy diagnostic client.
let gtcRingNew () = ringCreate 16

let gtcCall (rr: int) (op: int) (args: int[]) (n: int) =
    let m = msgAlloc 64
    if m <= 0 || gtReqRing = 0 then -1
    else
    msgWriteI32 m 0 op
    let mutable i = 0
    while i < 13 do
        msgWriteI32 m (4 + 4 * i) (if i < n then args.[i] else 0)
        i <- i + 1
    msgWriteI32 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = syncUntil (Recv rr) deadlineNever
    let v = sx32 (int64 (msgReadI32 resp 0))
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
    msgWriteI32 m 56 rr
    if ringTryWriteWake gtReqRing m <> 1 then
        msgRelease m
        -1
    else
    let resp = syncUntil (Recv rr) deadlineNever
    let v = msgReadI32 resp 0
    hiOut.[0] <- msgReadI32 resp 4
    msgRelease resp
    v
