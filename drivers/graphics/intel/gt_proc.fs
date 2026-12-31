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
//   GT_BO_LOOKUP cid bo             -> existing va (lo) / +4 va (hi), 0 if unmapped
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
let GT_BO_LOOKUP = 15               // cid bo -> existing va lo / hi, 0 = not mapped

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
    if gtCliOk cid = 0 || boCheckOwned bo cid gtCliVm.[cid] = 0 then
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
    // Fail closed on scatter-gather SYS BOs (bufIsContig <> 1) or null DMA base (phys 0x0).
    let contig = boIsVram bo = 1 || bufIsContig (boBuf bo) = 1
    let phys = if contig then boDmaAddr bo 0<bytes> else dmaOfDevice 0L
    if bytes <= 0 || pages <= 0 || not contig || dmaRaw phys <= 0L then gpuVaOf 0L
    else
    let va = gtVmAllocVa vm bytes
    let before = gtVmMapped.[vm]
    let ok = gtVmMapPhys vm va phys pages (boCache bo)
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

// Existing VA of a BO in the client's PPGTT, or 0. Never creates a mapping.
let gtCliLookup (cid: int) (bo: int) =
    let mutable va = gpuVaOf 0L
    if gtCliOk cid = 1 && boCheckOwned bo cid gtCliVm.[cid] = 1 then
        let mutable i = 0
        while i < gtMapMax && int64 va = 0L do
            let slot = cid * gtMapMax + i
            if gtMapBo.[slot] = bo then va <- gtMapVa.[slot]
            i <- i + 1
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
        if boCheckOwned bos.[k] cid gtCliVm.[cid] = 0 then ok <- 0
        k <- k + 1
    let va = gpuVaOf (gtA64 m 3)
    if ok = 0 || (int64 va &&& 7L) <> 0L || not (gtMappedBatch cid bos.[0] va) then -1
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

let private gtBoDmaReady (bo: int) (off: int) =
    if boValid bo = 0 || off < 0 || off >= boSize bo then false
    elif boIsVram bo = 0 && bufIsContig (boBuf bo) <> 1 then false
    else
        let owner = boOwner bo
        if owner <= 0 || gtCliOk owner = 0 || boCheckOwned bo owner gtCliVm.[owner] = 0 then false
        else dmaRaw (boDmaAddr bo (off * 1<bytes>)) > 0L

let gtDoFill (m: int) =
    let bo = gtA m 0
    let off = gtA m 1
    if not (gtBoDmaReady bo off) then -1
    else
    let bas = boDmaAddr bo (off * 1<bytes>)
    gtBlitFill bas (boSize bo - off) (gtA m 2) (gtA m 3) (gtA m 4) (gtA m 5) (gtA m 6) (gtA m 7) (boCache bo) bo

let gtDoCopy (m: int) =
    let sbo = gtA m 0
    let soff = gtA m 1
    let dbo = gtA m 5
    let doff = gtA m 6
    if not (gtBoDmaReady sbo soff) || not (gtBoDmaReady dbo doff) || boOwner sbo <> boOwner dbo then -1
    else
    let s = boDmaAddr sbo (soff * 1<bytes>)
    let d = boDmaAddr dbo (doff * 1<bytes>)
    gtBlitCopy s (boSize sbo - soff) (gtA m 2) (gtA m 3) (gtA m 4) d (boSize dbo - doff) (gtA m 7) (gtA m 8) (gtA m 9) (gtA m 10) (gtA m 11) sbo dbo

let gtHandle irq (m: int) =
    let op = msgReadI32 m 0
    let ring = msgReadI32 m 56
    let mutable r = 0
    let mutable r2 = 0
    let mutable deferred = 0
    if gtUp = 0 then r <- -1
    elif op = GT_OPEN then r <- gtCliOpen ()
    elif op = GT_BO_NEW then
        let reqDev = gtA m 3
        let dev = if reqDev > 0 then reqDev else gtDev
        let size = gtA m 1
        let cid = gtA m 0
        r <- if gtCliOk cid = 1 && size > 0 && gpuDevOk dev = 1 && (gdCopyKind (dev)) = 1 then boCreate (gtDevOps irq) dev size (gtA m 2) else 0
        if r > 0 then boSetOwner r cid gtCliVm.[cid]
    elif op = GT_BO_MAP then
        let va = gtCliMap (gtA m 0) (gtA m 1)
        r <- int (int64 va &&& 4294967295L)
        r2 <- int (int64 va >>> 32)
    elif op = GT_BO_LOOKUP then
        let va = gtCliLookup (gtA m 0) (gtA m 1)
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

// One ordered display queue. Gen9 can first render the scene on RCS;
// only its completed flush fence releases the BCS scanout copies.
// The target is fixed at wiring:
// one linear shadow plus two display-owned scanout allocations. One request
// holds a frame's ordered blits, with one read-only grant per distinct input.
// Header: command count, source count, handles. Copy records name a slot,
// never a physical address. The worker validates the entire frame before kick.
let private gtSurfaceFillOp = 1
let private gtSurfaceCopyOp = 2
let private gtSurfacePresentOp = 3
let private gtSurfaceBlendOp = 4
let private gtSurfaceRequestBytes = 4096
let private gtSurfaceSources = 9 // eight clients and the chrome atlas
let private gtSurfaceMax = gt9MaxQuads
let private gtSurfaceBatchVa = gpuVaOf 0x400000L
let private gtRenderFlag = 60<bytes>
let private gtRecord request index = kAdd request (64<bytes> + index * 36<bytes>)
let private gtHandleOff i = 8<bytes> + i * 4<bytes>
let private gtSurfaceShadowVa = gpuVaOf 0x100000000L
let private gtSurfaceScanout0Va = gpuVaOf 0x200000000L
let private gtSurfaceScanout1Va = gpuVaOf 0x300000000L
let private gtSurfaceSourceVa i = gpuVaOf ((4L + int64 i) <<< 32)

[<Struct>]
type GtSurfacePort =
    private
        { Commands: SendEndpoint
          Completions: RecvEndpoint
          Worker: int
          Snapshot: int
          Request: int
          SceneTimeout: int64<ms> }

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
      mutable RenderCtx: int
      mutable Batch: int
      Position: int[]
      mutable Draws: int
      mutable Pending: int
      Sources: int[]
      Required: int[]
      Mapped: int[]
      mutable Pinned: int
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

let private gtSurfaceDropSources (d: GtSurfaceOwner) =
    for i = 0 to gtSurfaceSources - 1 do
        let src = d.Sources.[i]
        if src <> 0 then
            if d.Mapped.[i] > 0 then gtVmClearRange d.Vm (gtSurfaceSourceVa i) d.Mapped.[i]
            if i < d.Pinned then bufCancelGrant src 0
            bufRelease src
            d.Sources.[i] <- 0
            d.Mapped.[i] <- 0
            d.Required.[i] <- 0
    d.Pinned <- 0

let private gtSurfaceMapSource (d: GtSurfaceOwner) i =
    let src = d.Sources.[i]
    let bytes = d.Required.[i]
    if bytes <= 0 || src = d.Target.Shadow || bytes > bufCap src || bufShareTo src 0 <> 1 then false
    else
        // A kernel grant survives even abrupt worker death during DMA.
        d.Pinned <- i + 1
        let pages = (bytes - 1) / 4096 + 1
        let mutable chunk = 0
        let mutable ok = true
        let baseCount = gtVmMapped.[d.Vm]
        while ok && d.Mapped.[i] < pages do
            let ptr = bufChunkPtr src chunk
            let n = min (pages - d.Mapped.[i]) (bufChunkBytes src chunk / 4096)
            let va = gpuVaAdd (gtSurfaceSourceVa i) (d.Mapped.[i] * 4096<bytes>)
            ok <- n > 0 && not (kIsNull ptr) && gtVmMapReadOnly d.Vm va (gpuDmaMap gtDev ptr) n = 1
            d.Mapped.[i] <- gtVmMapped.[d.Vm] - baseCount
            chunk <- chunk + 1
        ok

let private gtSurfaceRearm (c: int) =
    // A private timeline is reused only after all failed work retired and
    // the hardware context stopped. No old completion escapes the port.
    let tl = gtCtxTl.[c]
    gtCtxInitRegs c
    kWr32 (gtCtxBc c) 0<bytes> (fenceTlLast tl)
    fenceTimelineResume tl
    gtCtxBanned.[c] <- 0
    gucCtxSince.[c] <- 0L<us>
    putS (if gtCtxEng.[c] = GT_RCS then "[GT-D] RCS context rearmed\n" else "[GT-D] BCS context rearmed\n")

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

let private gtSurfaceValidate (d: GtSurfaceOwner) request count sources =
    let t = d.Target
    let pitch = if t.Tiling = 0 then int t.ScanoutPitch else int t.ScanoutPitch / 4
    let render = kRd32 request gtRenderFlag <> 0
    let mutable ok = count > 0 && count <= gtSurfaceMax && int t.Pitch > 0 && int t.Pitch <= gtPitchMax () &&
                     (not render || (gtIsGen9 () && t.Height <= 16384 && t.Width <= 16384))
    let mutable draws = 0
    let mutable i = 0
    while ok && i < count do
        let r = gtRecord request i
        let op = kRd32 r 0<bytes>
        let a = kRd32 r 4<bytes>
        let x = kRd32 r 20<bytes>
        let y = kRd32 r 24<bytes>
        let w = kRd32 r 28<bytes>
        let h = kRd32 r 32<bytes>
        ok <- x >= 0 && y >= 0 && w > 0 && h > 0 && w <= t.Width - x && h <= t.Height - y &&
              x + w <= 32767 && y + h <= 32767
        if op <> gtSurfacePresentOp then
            ok <- ok && draws = i // never reorder writes across a present
            draws <- draws + 1
        if ok && (op = gtSurfaceCopyOp || (render && op = gtSurfaceBlendOp)) then
            let sp = kRd32 r 8<bytes>
            // Blend records address a clipped tile in the packed atlas.
            // Its byte offset replaces sx; the sampler starts at (0,0).
            let blend = op = gtSurfaceBlendOp
            let offset = if blend then kRd32 r 12<bytes> else 0
            let sx = if blend then 0 else kRd32 r 12<bytes>
            let sy = kRd32 r 16<bytes>
            ok <- a >= 0 && a < sources && sx >= 0 && sy >= 0 && sp > 0 && sp <= gtPitchMax () &&
                  (sp &&& 3) = 0 && w <= sp / 4 - sx && sy <= (if render then 16384 else 32767) - h &&
                  offset >= 0 && (offset &&& 63) = 0
            if ok then
                let last = (sy + h - 1) * sp + 4 * (sx + w)
                if offset > 2147483647 - last then ok <- false
                else d.Required.[a] <- max d.Required.[a] (offset + last)
        elif ok && op = gtSurfacePresentOp then
            ok <- a >= 0 && a <= 1 && pitch > 0 && pitch <= gtPitchMax ()
        elif op <> gtSurfaceFillOp then ok <- false
        i <- i + 1
    if not ok then -1 elif render then draws else 0

let private gtSurfaceEmit (d: GtSurfaceOwner) request start count =
    let c = d.Ctx
    let p = int d.Target.Pitch
    gtEmit c MI_ARB_CHECK
    if d.StallAt > 0 then
        d.StallAt <- d.StallAt - 1
        if d.StallAt = 0 then gtSurfaceStall c
    let mutable written = false
    for i = start to count - 1 do
        // Keep packets (including the final breadcrumb) contiguous at wrap.
        if gtRingBytes - gtCtxTail.[c] < 128 then
            while gtCtxTail.[c] <> 0 do gtEmit c MI_NOOP
        let r = gtRecord request i
        let op = kRd32 r 0<bytes>
        let a = kRd32 r 4<bytes>
        let x = kRd32 r 20<bytes>
        let y = kRd32 r 24<bytes>
        let w = kRd32 r 28<bytes>
        let h = kRd32 r 32<bytes>
        if op = gtSurfacePresentOp then
            if written then
                gtEmit c (MI_FLUSH_DW ||| 2)
                gtEmit c 0
                gtEmit c 0
                gtEmit c 0
                written <- false
            gtEmitCopy c gtSurfaceShadowVa p x y (gtSurfaceScanoutVa a) (int d.Target.ScanoutPitch) x y w h d.Target.Tiling
        else
            written <- true
            if op = gtSurfaceFillOp then gtEmitColor c gtSurfaceShadowVa p x y w h a gtMocsWb
            else
                gtEmitCopy c (gtSurfaceSourceVa a) (kRd32 r 8<bytes>) (kRd32 r 12<bytes>) (kRd32 r 16<bytes>)
                    gtSurfaceShadowVa p x y w h 0

let private gtSurfaceBlits (d: GtSurfaceOwner) request start count =
    let c = d.Ctx
    let j =
        if gtUp = 0 || gtEngQuarantined.[GT_BCS] <> 0 || gtCtxBanned.[c] = 1 ||
           gtRingSpace c < 256 + (count - start) * 64 then -1
        else gtJobNew c
    if j < 0 then 0
    else
        gtSurfaceEmit d request start count
        gtJobClose j c

// Commands, shader immediates and bindings are built by the owner, never
// supplied as executable bytes by a display client. Keep an independent
// kernel pin on the batch for the same reason as on the shadow.
let private gtSurfaceBatch (d: GtSurfaceOwner) =
    if d.Batch = 0 then
        let batch = bufAllocFrameTry gt9BatchBytes
        if batch <> 0 then
            if bufIsContig batch <> 1 || bufShareTo batch 0 <> 1 then bufRelease batch
            else
                let phys = gpuDmaMap gtDev (bufAddrPtr batch)
                if gtVmMapReadOnly d.Vm gtSurfaceBatchVa phys (gt9BatchBytes / 4096) = 1 then d.Batch <- batch
                else
                    bufCancelGrant batch 0
                    bufRelease batch
    if d.Batch <> 0 && d.RenderCtx < 0 then d.RenderCtx <- gtCtxNew GT_RCS d.Vm 0
    d.RenderCtx

let private gtSurfaceRender (d: GtSurfaceOwner) request draws =
    let c = gtSurfaceBatch d
    if c < 0 || (gtCtxBanned.[c] = 1 && gtCtxIdle c = 0) then 0
    else
        if gtCtxBanned.[c] = 1 then gtSurfaceRearm c
        let b = bufAddrPtr d.Batch
        let t = d.Target
        gt9FrameBegin d.Position b gtSurfaceBatchVa gtSurfaceShadowVa t.Width t.Height (int t.Pitch) draws
        for i = 0 to draws - 1 do
            let r = gtRecord request i
            let op = kRd32 r 0<bytes>
            let a = kRd32 r 4<bytes>
            let blend = op = gtSurfaceBlendOp
            let sx = kRd32 r 12<bytes>
            let src =
                if op = gtSurfaceFillOp then gpuVaOf 0L
                elif blend then gpuVaAdd (gtSurfaceSourceVa a) (sx * 1<bytes>)
                else gtSurfaceSourceVa a
            let pitch = if op = gtSurfaceFillOp then 0 else kRd32 r 8<bytes>
            gt9FrameQuad d.Position b i src pitch (if blend then 0 else sx) (kRd32 r 16<bytes>)
                (kRd32 r 20<bytes>) (kRd32 r 24<bytes>) (kRd32 r 28<bytes>) (kRd32 r 32<bytes>) a blend
        gt9FrameEnd d.Position b
        dmaWmb ()
        // gtSubmitBatch invalidates the RCS TLB before execution. Grants,
        // rather than BO references, own all the PPGTT mappings here.
        let fence = gtSubmitBatch c (gpuVaAdd gtSurfaceBatchVa (gt9Commands * 1<bytes>)) d.Sources 0
        if fence > 0 then d.Draws <- draws
        max fence 0

let private gtSurfaceSubmit (d: GtSurfaceOwner) request sources =
    let count = kRd32 request 0<bytes>
    let draws = gtSurfaceValidate d request count sources
    if gtUp = 0 || gtEngQuarantined.[GT_BCS] <> 0 || draws < 0 ||
       (draws > 0 && (draws = count || gtEngQuarantined.[GT_RCS] <> 0)) then 0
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
            let mutable i = 0
            while i < sources && gtSurfaceMapSource d i do i <- i + 1
            if i <> sources then 0
            elif draws > 0 then gtSurfaceRender d request draws
            elif sources > 0 && not (gtInvalidateEngineTlb GT_BCS) then 0
            else gtSurfaceBlits d request 0 count

let private gtSurfaceReceiveSources (d: GtSurfaceOwner) request =
    let n = kRd32 request 4<bytes>
    let mutable ok = n >= 0 && n <= gtSurfaceSources
    for i = 0 to max 0 (min n gtSurfaceSources) - 1 do
        let src = kRd32 request (gtHandleOff i)
        if bufTakeFrom src d.DisplaySerial = 1 then d.Sources.[i] <- src
        else ok <- false
    if ok then n else -1

let private gtSurfaceRequest (d: GtSurfaceOwner) =
    if d.Pending = 0 && bufTakeFrom d.Request d.DisplaySerial = 1 then
        let request = bufAddrPtr d.Request
        let sources = gtSurfaceReceiveSources d request
        if sources >= 0 then d.Pending <- gtSurfaceSubmit d request sources
        if d.Pending = 0 then
            gtSurfaceDropSources d
            gtSurfaceReply d 0

let private gtSurfacePoll (d: GtSurfaceOwner) =
    // On a reset timeout the engine can still DMA; do not acknowledge and
    // do not release or unmap memory. The previous scanout remains live.
    if d.Pending <> 0 && gtFenceReady d.Pending = 1 then
        let error = gpuFenceError d.Pending = 1
        let c = if d.Draws > 0 then d.RenderCtx else d.Ctx
        if not error || gtCtxIdle c = 1 then
            let upload = d.Draws > 0 && not error && not d.Closed
            d.Pending <- 0
            if upload then
                let request = bufAddrPtr d.Request
                d.Pending <- gtSurfaceBlits d request d.Draws (kRd32 request 0<bytes>)
            d.Draws <- 0
            if d.Pending = 0 then
                gtSurfaceDropSources d
                if d.Closed then bufRelease d.Request
                else gtSurfaceReply d (if error then 2 elif upload then 0 else 1)
    if d.Closed && d.Pending = 0 && (d.Ctx < 0 || gtCtxIdle d.Ctx = 1) &&
       (d.RenderCtx < 0 || gtCtxIdle d.RenderCtx = 1) then
        // Controller death cancels unread endpoint words. The exclusively
        // transferred request still carries its source grant, if any.
        if bufTakeFrom d.Request d.DisplaySerial = 1 then
            let request = bufAddrPtr d.Request
            gtSurfaceReceiveSources d request |> ignore
            gtSurfaceDropSources d
            bufRelease d.Request
        if d.Ctx >= 0 then
            gtUnpark ()
            gtCtxFree d.Ctx
        if d.RenderCtx >= 0 then gtCtxFree d.RenderCtx
        if d.Vm <> 0 then gtVmFree d.Vm
        if d.Batch <> 0 then
            bufCancelGrant d.Batch 0
            bufRelease d.Batch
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
    gtInitWithRev w.DeviceId w.Revision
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
        endpointTrySendTo d.Completions d.DisplaySerial (if gtUp = 1 && gtIrqOn = 1 then 3 else 0) |> ignore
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
        // The in-QEMU EU interpreter runs synchronously on the host. A full
        // desktop quad can take seconds of KVM guest time. Only the explicit
        // model comparison opts in; keep hang injection and normal GT timings.
        let slowModel =
            surface && not diagnostics && stallAt = 0 && gtIsGen9Device did &&
            fwcfgFind "opt/fsc/gtcompose" <> 0 && fwcfgFind "opt/fsc/gt-slow-model" <> 0
        if slowModel then
            gtHangUs <- 15000000
            putS "[GT] slow model: 15s engine watchdog, 32s scene deadline\n"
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
                                          Request = request; StallAt = stallAt; Vm = 0; Ctx = -1; Pending = 0
                                          RenderCtx = -1; Batch = 0; Position = Array.zeroCreate 1; Draws = 0
                                          Sources = Array.zeroCreate gtSurfaceSources; Required = Array.zeroCreate gtSurfaceSources
                                          Mapped = Array.zeroCreate gtSurfaceSources; Pinned = 0; Closed = false }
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
                       Snapshot = snapshot; Request = request
                       SceneTimeout = if slowModel then 32000L<ms> else 500L<ms> }
            else None

// Scene completion covers two sequential fences (RCS then BCS).
let gtcFrameDeadline (port: GtSurfacePort) = deadlineInMs port.SceneTimeout

let gtcFrameBegin (port: GtSurfacePort) =
    let request = bufAddrPtr port.Request
    kWr64 request 0<bytes> 0L
    kWr32 request gtRenderFlag 0
    request

let gtcFrameRender request = kWr32 request gtRenderFlag 1
let gtcFrameInvalid request = kWr32 request 0<bytes> (gtSurfaceMax + 1)

let private gtcAppend request op a b sx sy x y w h =
    let i = kRd32 request 0<bytes>
    if i < gtSurfaceMax then
        let r = gtRecord request i
        kWr32 r 0<bytes> op
        kWr32 r 4<bytes> a
        kWr32 r 8<bytes> b
        kWr32 r 12<bytes> sx
        kWr32 r 16<bytes> sy
        kWr32 r 20<bytes> x
        kWr32 r 24<bytes> y
        kWr32 r 28<bytes> w
        kWr32 r 32<bytes> h
    kWr32 request 0<bytes> (i + 1)

let gtcFrameFill request x y w h color =
    gtcAppend request gtSurfaceFillOp color 0 0 0 x y w h

let private gtcFrameTexture request op src pitch sx sy x y w h =
    let n = kRd32 request 4<bytes>
    let mutable i = 0
    while i < n && kRd32 request (gtHandleOff i) <> src do i <- i + 1
    if i = gtSurfaceSources then gtcFrameInvalid request
    else
        if i = n then
            kWr32 request (gtHandleOff i) src
            kWr32 request 4<bytes> (n + 1)
        gtcAppend request op i pitch sx sy x y w h

let gtcFrameCopy request src pitch sx sy x y w h =
    gtcFrameTexture request gtSurfaceCopyOp src pitch sx sy x y w h

let gtcFrameBlend request src pitch offset x y w h =
    // A single atlas grant is shared by all of the frame's blend records.
    kWr32 request gtRenderFlag 2
    gtcFrameTexture request gtSurfaceBlendOp src pitch offset 0 x y w h

let gtcFrameHasAtlas request = kRd32 request gtRenderFlag = 2

let gtcFramePresent request slot x y w h =
    gtcAppend request gtSurfacePresentOp slot 0 0 0 x y w h

let gtcFrameSources request = kRd32 request 4<bytes>
let gtcFrameFits request extra = kRd32 request 0<bytes> + extra <= gtSurfaceMax
let gtcFramePixels (port: GtSurfacePort) = bufAddrPtr port.Snapshot

// Move the reusable request only after sharing all inputs. A successful
// publish transfers their lifetime to GT; unwind every unpublished grant.
let gtcFrameSend (port: GtSurfacePort) =
    let worker = endpointReceiverForSend port.Commands
    let request = bufAddrPtr port.Request
    if worker <= 0 || worker <> port.Worker || not (gtcFrameFits request 0) then 0
    else
        let n = gtcFrameSources request
        let mutable sent = 0
        while sent < n && bufShareTo (kRd32 request (gtHandleOff sent)) worker = 1 do sent <- sent + 1
        dmaWmb ()
        // If the worker dies between the move and publication its sweep
        // may free the request before cancellation can read the handle list.
        if sent > 0 then bufRetain port.Request
        let moved = sent = n && bufGiveTo port.Request worker = 1
        let published = moved && endpointTrySendTo port.Commands worker 1 = 1
        if not published then
            if moved then bufReclaim port.Request worker
            for i = 0 to sent - 1 do bufCancelGrant (kRd32 request (gtHandleOff i)) worker
        if sent > 0 then bufRelease port.Request
        if published then 1 else 0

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
    gtcFramePresent (gtcFrameBegin port) slot x y w h
    gtcFrameSend port

// Synchronous operations are confined to the hardware proof, including
// its injected 200ms hang. No timeout or endpoint death returns a buffer
// to the allocator, nor permits a second use of that request or shadow.
[<PerProc>]
let mutable gtcProofLost = false

let private gtcSurfaceCall (port: GtSurfacePort) op a b sx sy x y w h =
    let copy = op = gtSurfaceCopyOp
    if gtcProofLost || port.Snapshot <> intelShadowBuf || endpointReceiverForSend port.Commands <> port.Worker then 0
    else
        let request = gtcFrameBegin port
        if copy then gtcFrameCopy request a b sx sy x y w h
        else gtcAppend request op a b sx sy x y w h
        let status =
            if gtcFrameSend port <> 1 then 0
            else
                let reply = syncUntil (gtcPresentEvent port) (deadlineInMs 1000L<ms>)
                gtcSurfaceComplete port reply
        if status = ENDPOINT_CLOSED then
            gtcProofLost <- true
            putS "[GT-D] proof lost completion; DMA backing quarantined\n"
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
