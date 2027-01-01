module HvBalloon

// ============================================================================
// Pure-F# OASIS VirtIO 1.2 Memory Balloon Device (Device ID 5, PCI 0x1045).
//
// Runs strictly on PciSlotCap + MemBudgetCap + VmSpaceReclaimCap:
//   - Full OASIS VirtIO 1.2 Balloon features:
//       * VIRTIO_BALLOON_F_MUST_TELL_HOST (bit 0)
//       * VIRTIO_BALLOON_F_STATS_VQ (bit 1)
//       * VIRTIO_BALLOON_F_DEFLATE_ON_OOM (bit 2)
//       * VIRTIO_BALLOON_F_FREE_PAGE_REPORTING (bit 5)
//   - Virtqueues: inflateq (0), deflateq (1), statsq (2), reporting_vq (3)
//   - Whole 2 MiB Hugepage Reclaim on reporting_vq & contiguous inflate runs
//     via VmSpaceReclaimCap (reclaimGuestRange -> hvNptUnmap2M / hvNptUnmap4K),
//     crediting MemBudgetCap.CurrentBytes accurately without fragmenting 2 MiB
//     hugepages.
//   - Generic MemoryPressure integration: subscribes to MemBudgetCap's
//     pressure port (SoftShrink / UrgentShrink / Relieved / ReclaimTarget),
//     updating `num_pages` within [MinBytes, MaxBytes] and triggering a
//     config-change IRQ strictly through IrqInjectCap.
//
// Zero global mutable state, zero [<NoAlloc>], zero ambient authority.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVirtioPci

#if !HOST_TEST
open Units
open Addr
open Page
open HvVirtio
#endif

// ============================================================================
// OASIS VirtIO 1.2 §5.5 Constants
// ============================================================================

[<Literal>]
let VIRTIO_ID_BALLOON = 5

[<Literal>]
let VIRTIO_BALLOON_PCI_CLASS = 0x00FF00

[<Literal>]
let VIRTIO_BALLOON_CONFIG_SIZE = 8

[<Literal>]
let VIRTIO_BALLOON_QUEUE_MAX = 128

// Feature bits (OASIS VirtIO 1.2 §5.5.3)
let VIRTIO_BALLOON_F_MUST_TELL_HOST      = 1UL <<< 0
let VIRTIO_BALLOON_F_STATS_VQ            = 1UL <<< 1
let VIRTIO_BALLOON_F_DEFLATE_ON_OOM      = 1UL <<< 2
let VIRTIO_BALLOON_F_FREE_PAGE_REPORTING = 1UL <<< 5

let VIRTIO_BALLOON_FEATURES_DEFAULT =
    VIRTIO_BALLOON_F_MUST_TELL_HOST
    ||| VIRTIO_BALLOON_F_STATS_VQ
    ||| VIRTIO_BALLOON_F_DEFLATE_ON_OOM
    ||| VIRTIO_BALLOON_F_FREE_PAGE_REPORTING
    ||| VIRTIO_F_VERSION_1

// Virtqueue indices when STATS_VQ + FREE_PAGE_REPORTING are both offered
[<Literal>]
let VIRTIO_BALLOON_VQ_INFLATE   = 0

[<Literal>]
let VIRTIO_BALLOON_VQ_DEFLATE   = 1

[<Literal>]
let VIRTIO_BALLOON_VQ_STATS     = 2

[<Literal>]
let VIRTIO_BALLOON_VQ_REPORTING = 3

// Memory statistics tags (OASIS VirtIO 1.2 §5.5.6.3)
[<Literal>]
let VIRTIO_BALLOON_S_SWAP_IN       = 0us

[<Literal>]
let VIRTIO_BALLOON_S_SWAP_OUT      = 1us

[<Literal>]
let VIRTIO_BALLOON_S_MAJFLT        = 2us

[<Literal>]
let VIRTIO_BALLOON_S_MINFLT        = 3us

[<Literal>]
let VIRTIO_BALLOON_S_MEMFREE       = 4us

[<Literal>]
let VIRTIO_BALLOON_S_MEMTOT        = 5us

[<Literal>]
let VIRTIO_BALLOON_S_AVAIL         = 6us

[<Literal>]
let VIRTIO_BALLOON_S_CACHES        = 7us

[<Literal>]
let VIRTIO_BALLOON_S_HTLB_PGALLOC  = 8us

[<Literal>]
let VIRTIO_BALLOON_S_HTLB_PGFAIL   = 9us

// ============================================================================
// Idiomatic F# State & Stats Types
// ============================================================================

type BalloonQueueRole =
    | InflateQueue
    | DeflateQueue
    | StatsQueue
    | ReportingQueue
    | UnknownQueue

type BalloonStats = {
    mutable SwapIn: uint64
    mutable SwapOut: uint64
    mutable MajFlt: uint64
    mutable MinFlt: uint64
    mutable MemFree: uint64
    mutable MemTot: uint64
    mutable Avail: uint64
    mutable Caches: uint64
    mutable HtlbPgAlloc: uint64
    mutable HtlbPgFail: uint64
    mutable SamplesReceived: int
}

let createBalloonStats () : BalloonStats = {
    SwapIn = 0UL
    SwapOut = 0UL
    MajFlt = 0UL
    MinFlt = 0UL
    MemFree = 0UL
    MemTot = 0UL
    Avail = 0UL
    Caches = 0UL
    HtlbPgAlloc = 0UL
    HtlbPgFail = 0UL
    SamplesReceived = 0
}

type BalloonState = {
    Budget: MemBudgetCap
    Reclaim: VmSpaceReclaimCap
    Stats: BalloonStats
    mutable NegotiatedFeatures: uint64
    mutable NumPages: uint32
    mutable ActualPages: uint32
    mutable InflatedBytes: int64
    mutable DeflatedBytes: int64
    mutable ReportedBytes: int64
    mutable ReportedRanges: int
    mutable OobRejected: int
    mutable QuotaRejected: int
    mutable PressureEventsHandled: int
    mutable OnConfigChanged: unit -> unit
    mutable PressureSub: PressureSubscription option
}

let createBalloonState (budget: MemBudgetCap) (reclaim: VmSpaceReclaimCap) : BalloonState =
    let ramBytes = int64 reclaim.RamBytes
    let initialMinBalloon =
        if ramBytes > budget.MaxBytes then (ramBytes - budget.MaxBytes) / PageSize64 else 0L
    { Budget = budget
      Reclaim = reclaim
      Stats = createBalloonStats ()
      NegotiatedFeatures = VIRTIO_BALLOON_FEATURES_DEFAULT
      NumPages = uint32 initialMinBalloon
      ActualPages = 0u
      InflatedBytes = 0L
      DeflatedBytes = 0L
      ReportedBytes = 0L
      ReportedRanges = 0
      OobRejected = 0
      QuotaRejected = 0
      PressureEventsHandled = 0
      OnConfigChanged = fun () -> ()
      PressureSub = None }

// ============================================================================
// Queue Role Resolution (OASIS VirtIO 1.2 §5.5.2 dynamic compaction)
// ============================================================================

let resolveQueueRole (state: BalloonState) (qIdx: int) : BalloonQueueRole =
    let hasStats = (state.NegotiatedFeatures &&& VIRTIO_BALLOON_F_STATS_VQ) <> 0UL
    let hasReporting = (state.NegotiatedFeatures &&& VIRTIO_BALLOON_F_FREE_PAGE_REPORTING) <> 0UL
    if qIdx = 0 then InflateQueue
    elif qIdx = 1 then DeflateQueue
    elif qIdx = 2 then
        if hasStats then StatsQueue
        elif hasReporting then ReportingQueue
        else UnknownQueue
    elif qIdx = 3 then
        if hasStats && hasReporting then ReportingQueue
        else UnknownQueue
    else UnknownQueue

// ============================================================================
// Config Space (8 bytes LE: [0..3] num_pages, [4..7] actual)
// ============================================================================

let private readConfigByte (state: BalloonState) (off: int) : byte =
    if off >= 0 && off < 4 then
        byte ((state.NumPages >>> (off * 8)) &&& 0xFFu)
    elif off >= 4 && off < 8 then
        byte ((state.ActualPages >>> ((off - 4) * 8)) &&& 0xFFu)
    else 0uy

let readConfig (state: BalloonState) (off: int) (size: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < size do
        v <- v ||| (uint64 (readConfigByte state (off + i)) <<< (i * 8))
        i <- i + 1
    v

let writeConfig (state: BalloonState) (off: int) (size: int) (value: uint64) : unit =
    // Per OASIS VirtIO 1.2 §5.5.4, only `actual` (bytes 4..7) is driver-writable.
    let mutable i = 0
    while i < size do
        let pos = off + i
        if pos >= 4 && pos < 8 then
            let shift = (pos - 4) * 8
            let b = uint32 ((value >>> (i * 8)) &&& 0xFFUL)
            let mask = ~~~(0xFFu <<< shift)
            state.ActualPages <- (state.ActualPages &&& mask) ||| (b <<< shift)
        i <- i + 1

// ============================================================================
// PFN Coalescing for Inflate / Deflate + Stats + Free Page Reporting
// ============================================================================

let private rdU16LE (buf: byte[]) (off: int) : uint16 =
    uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

let private rdU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private rdU64LE (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (rdU32LE buf off)
    let hi = uint64 (rdU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private flushPfnRun (state: BalloonState) (isInflate: bool) (runStart: int64) (runLen: int64) : HvCapResult<unit> =
    if runLen <= 0L then Ok ()
    elif isInflate then
        match reclaimGuestRange state.Reclaim (guestPA runStart) runLen with
        | Ok got ->
            state.InflatedBytes <- state.InflatedBytes + got
            Ok ()
        | Err OutOfBounds ->
            state.OobRejected <- state.OobRejected + 1
            Ok ()
        | Err e -> Err e
    else
        match restoreGuestRange state.Reclaim (guestPA runStart) runLen with
        | Ok got ->
            state.DeflatedBytes <- state.DeflatedBytes + got
            Ok ()
        | Err QuotaExceeded ->
            state.QuotaRejected <- state.QuotaRejected + 1
            Ok ()
        | Err OutOfBounds ->
            state.OobRejected <- state.OobRejected + 1
            Ok ()
        | Err e -> Err e

/// Process an inflateq (isInflate=true) or deflateq (isInflate=false) chain.
/// Reads __le32 PFNs via DmaViewCap, validates strict [0, RamBytes) bounds,
/// coalesces contiguous runs (so 512 contiguous 2 MiB-aligned PFNs reclaim as
/// one whole 2 MiB hugepage!), and enforces MemBudgetCap.MaxBytes on deflate.
let processPfnChain (state: BalloonState) (dma: DmaViewCap) (chain: VirtqChain) (isInflate: bool) : VirtioDeviceResponse =
    if not (reclaimIsLive state.Reclaim) || not (dmaIsLive dma) then
        DeviceFailed "balloon capability revoked"
    else
        let ramLimit = int64 state.Reclaim.RamBytes
        let staging = Array.zeroCreate<byte> 512
        let mutable revoked = false
        let mutable runStart = -1L
        let mutable runLen = 0L
        let mutable bufs = chain.Buffers
        while not bufs.IsEmpty && not revoked do
            let buf = bufs.Head
            bufs <- bufs.Tail
            if not buf.Writable && buf.Len >= 4u then
                let totalEntries = int (buf.Len / 4u)
                let mutable idx = 0
                while idx < totalEntries && not revoked do
                    let batch = min (totalEntries - idx) (staging.Length / 4)
                    let byteOff = int64 idx * 4L
                    let byteLen = batch * 4
                    match dmaRead dma (guestPA (int64 buf.Gpa + byteOff)) staging 0 byteLen with
                    | Err Revoked -> revoked <- true
                    | Err _ ->
                        state.OobRejected <- state.OobRejected + 1
                        idx <- totalEntries
                    | Ok () ->
                        let mutable k = 0
                        while k < batch && not revoked do
                            let pfn = uint64 (rdU32LE staging (k * 4))
                            let gpa = int64 (pfn * uint64 PageSize64)
                            if pfn >= (uint64 ramLimit / uint64 PageSize64) || gpa < 0L || gpa > ramLimit - PageSize64 then
                                // Flush pending valid run before rejecting OOB PFN.
                                if runLen > 0L then
                                    match flushPfnRun state isInflate runStart runLen with
                                    | Err Revoked -> revoked <- true
                                    | _ -> ()
                                    runStart <- -1L
                                    runLen <- 0L
                                state.OobRejected <- state.OobRejected + 1
                            elif runLen > 0L && runStart + runLen = gpa then
                                runLen <- runLen + PageSize64
                            else
                                if runLen > 0L then
                                    match flushPfnRun state isInflate runStart runLen with
                                    | Err Revoked -> revoked <- true
                                    | _ -> ()
                                runStart <- gpa
                                runLen <- PageSize64
                            k <- k + 1
                        idx <- idx + batch
        if not revoked && runLen > 0L then
            match flushPfnRun state isInflate runStart runLen with
            | Err Revoked -> revoked <- true
            | _ -> ()
        if revoked then DeviceFailed "balloon revoked mid-chain"
        else UsedBytes 0u

/// Process a statsq descriptor chain containing packed 10-byte
/// `struct virtio_balloon_stat { __le16 tag; __le64 val; }` entries.
let processStatsChain (state: BalloonState) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (reclaimIsLive state.Reclaim) || not (dmaIsLive dma) then
        DeviceFailed "balloon capability revoked"
    else
        let entry = Array.zeroCreate<byte> 10
        let mutable revoked = false
        let mutable bufs = chain.Buffers
        while not bufs.IsEmpty && not revoked do
            let buf = bufs.Head
            bufs <- bufs.Tail
            if not buf.Writable && buf.Len >= 10u then
                let count = int (buf.Len / 10u)
                let mutable i = 0
                while i < count && not revoked do
                    match dmaRead dma (guestPA (int64 buf.Gpa + int64 i * 10L)) entry 0 10 with
                    | Err Revoked -> revoked <- true
                    | Err _ ->
                        state.OobRejected <- state.OobRejected + 1
                        i <- count
                    | Ok () ->
                        let tag = rdU16LE entry 0
                        let value = rdU64LE entry 2
                        if tag = VIRTIO_BALLOON_S_SWAP_IN then state.Stats.SwapIn <- value
                        elif tag = VIRTIO_BALLOON_S_SWAP_OUT then state.Stats.SwapOut <- value
                        elif tag = VIRTIO_BALLOON_S_MAJFLT then state.Stats.MajFlt <- value
                        elif tag = VIRTIO_BALLOON_S_MINFLT then state.Stats.MinFlt <- value
                        elif tag = VIRTIO_BALLOON_S_MEMFREE then state.Stats.MemFree <- value
                        elif tag = VIRTIO_BALLOON_S_MEMTOT then state.Stats.MemTot <- value
                        elif tag = VIRTIO_BALLOON_S_AVAIL then state.Stats.Avail <- value
                        elif tag = VIRTIO_BALLOON_S_CACHES then state.Stats.Caches <- value
                        elif tag = VIRTIO_BALLOON_S_HTLB_PGALLOC then state.Stats.HtlbPgAlloc <- value
                        elif tag = VIRTIO_BALLOON_S_HTLB_PGFAIL then state.Stats.HtlbPgFail <- value
                        state.Stats.SamplesReceived <- state.Stats.SamplesReceived + 1
                        i <- i + 1
        if revoked then DeviceFailed "balloon revoked mid-stats"
        else UsedBytes 0u

/// Process a FREE_PAGE_REPORTING (reporting_vq) scatter-gather chain.
/// Per OASIS VirtIO 1.2 §5.5.6.4, each device-writable descriptor points
/// directly to an unused guest RAM range (Linux buddy MAX_ORDER 2–4 MiB chunks
/// or smaller 4 KiB-aligned ranges). Reclaims 2 MiB-aligned spans as whole
/// 2 MiB hugepages via `reclaimGuestRange` without fragmenting hugepages, and
/// handles arbitrary 4 KiB spans via `hvNptUnmap4K`, crediting `MemBudgetCap`.
let processReportingChain (state: BalloonState) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (reclaimIsLive state.Reclaim) then
        DeviceFailed "balloon reclaim capability revoked"
    else
        let ramLimit = int64 state.Reclaim.RamBytes
        let mutable revoked = false
        let mutable bufs = chain.Buffers
        while not bufs.IsEmpty && not revoked do
            let buf = bufs.Head
            bufs <- bufs.Tail
            if buf.Writable && buf.Len > 0u then
                let startGpa = int64 buf.Gpa
                let rawLen = int64 (uint64 buf.Len)
                if startGpa < 0L || rawLen <= 0L || startGpa > ramLimit || rawLen > ramLimit - startGpa then
                    state.OobRejected <- state.OobRejected + 1
                else
                    // Strictly interior page-aligned range so unaligned descriptors
                    // can never touch bytes outside the reported span.
                    let alignedStart = (startGpa + PageSize64 - 1L) &&& ~~~(PageSize64 - 1L)
                    let alignedEnd = (startGpa + rawLen) &&& ~~~(PageSize64 - 1L)
                    if alignedEnd > alignedStart then
                        let len = alignedEnd - alignedStart
                        match reclaimGuestRange state.Reclaim (guestPA alignedStart) len with
                        | Ok got ->
                            state.ReportedBytes <- state.ReportedBytes + got
                            state.ReportedRanges <- state.ReportedRanges + 1
                        | Err Revoked -> revoked <- true
                        | Err OutOfBounds -> state.OobRejected <- state.OobRejected + 1
                        | Err _ -> ()
        if revoked then DeviceFailed "balloon revoked mid-reporting"
        else UsedBytes 0u

let processQueueChain (state: BalloonState) (qIdx: int) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    match resolveQueueRole state qIdx with
    | InflateQueue -> processPfnChain state dma chain true
    | DeflateQueue -> processPfnChain state dma chain false
    | StatsQueue -> processStatsChain state dma chain
    | ReportingQueue -> processReportingChain state chain
    | UnknownQueue -> DeviceFailed "invalid virtio-balloon queue"

// ============================================================================
// Generic MemoryPressure Port Integration (SoftShrink / UrgentShrink / Relieved)
// ============================================================================

/// React to a generic MemBudgetCap MemoryPressureEvent, clamping the cooperative
/// balloon target strictly within `[Budget.MinBytes, Budget.MaxBytes]` and
/// firing a config-change IRQ whenever `num_pages` changes.
let applyPressureEvent (state: BalloonState) (ev: MemoryPressureEvent) : bool =
    if not (reclaimIsLive state.Reclaim) then false
    else
        let ramBytes = int64 state.Reclaim.RamBytes
        let minBytes = state.Budget.MinBytes
        let maxBytes = state.Budget.MaxBytes
        let minBalloonBytes = if ramBytes > maxBytes then ramBytes - maxBytes else 0L
        let maxBalloonBytes = if ramBytes > minBytes then ramBytes - minBytes else 0L
        let curTargetBytes = int64 state.NumPages * PageSize64
        let clamp (v: int64) =
            if v < minBalloonBytes then minBalloonBytes
            elif v > maxBalloonBytes then maxBalloonBytes
            else v
        let desiredBytes =
            match ev.Level with
            | Relieved | Normal ->
                minBalloonBytes
            | SoftShrink | Moderate ->
                let delta =
                    if ev.RequestedReclaimBytes > 0L then ev.RequestedReclaimBytes
                    else
                        let headroom = maxBalloonBytes - curTargetBytes
                        if headroom > 0L then headroom / 2L else 0L
                clamp (curTargetBytes + delta)
            | UrgentShrink | Critical ->
                maxBalloonBytes
            | ReclaimTarget req ->
                let add = if req > 0L then req else 0L
                clamp (curTargetBytes + add)
        let newPages = uint32 (desiredBytes / PageSize64)
        state.PressureEventsHandled <- state.PressureEventsHandled + 1
        if newPages <> state.NumPages then
            state.NumPages <- newPages
            state.OnConfigChanged ()
            true
        else false

/// Explicitly set a target guest RAM size in bytes (clamped to [MinBytes, MaxBytes]),
/// updating `num_pages` and signalling a config-change IRQ if changed.
let setTargetGuestBytes (state: BalloonState) (targetGuestBytes: int64) : bool =
    if not (reclaimIsLive state.Reclaim) then false
    else
        let ramBytes = int64 state.Reclaim.RamBytes
        let lo = state.Budget.MinBytes
        let hi = if state.Budget.MaxBytes < ramBytes then state.Budget.MaxBytes else ramBytes
        let clamped =
            if targetGuestBytes < lo then lo
            elif targetGuestBytes > hi then hi
            else targetGuestBytes
        let wantBalloonBytes = if ramBytes > clamped then ramBytes - clamped else 0L
        let newPages = uint32 (wantBalloonBytes / PageSize64)
        if newPages <> state.NumPages then
            state.NumPages <- newPages
            state.OnConfigChanged ()
            true
        else false

// ============================================================================
// Device Spec, PciSlotCap Attachment & PciDeviceFactory
// ============================================================================

let createDeviceSpec (state: BalloonState) : VirtioDeviceSpec = {
    VirtioDeviceId = VIRTIO_ID_BALLOON
    PciClassCode = VIRTIO_BALLOON_PCI_CLASS
    DeviceFeatures = VIRTIO_BALLOON_FEATURES_DEFAULT
    QueueSizes = [| VIRTIO_BALLOON_QUEUE_MAX; VIRTIO_BALLOON_QUEUE_MAX; VIRTIO_BALLOON_QUEUE_MAX; VIRTIO_BALLOON_QUEUE_MAX |]
    ConfigSpaceSize = VIRTIO_BALLOON_CONFIG_SIZE
    ShmRegions = [||]
    Handle = fun req ->
        match req with
        | Reset ->
            state.ActualPages <- 0u
            Ack
        | FeaturesNegotiated feats ->
            state.NegotiatedFeatures <- feats
            Ack
        | ConfigRead (off, size) ->
            ConfigValue (readConfig state off size)
        | ConfigWrite (off, size, value) ->
            writeConfig state off size value
            Ack
        | QueueNotify (qIdx, chain, dma, _) ->
            processQueueChain state qIdx dma chain
        | ShmMapRequest _ | ShmUnmapRequest _ ->
            DeviceFailed "virtio-balloon has no SHM BAR"
}

/// Bind a virtio-balloon device onto PciSlotCap + MemBudgetCap + VmSpaceReclaimCap.
/// Automatically subscribes to `budget`'s MemoryPressure port and cleanly
/// unsubscribes + revokes reclaim when `slotCap` is revoked.
let attachToSlot
    (budget: MemBudgetCap)
    (reclaim: VmSpaceReclaimCap)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    : HvCapResult<VirtioPciTransport * BalloonState> =
    if not (isBudgetLive budget) || not (reclaimIsLive reclaim) || not (pciSlotIsLive slotCap) then
        Err Revoked
    else
        let state = createBalloonState budget reclaim
        match createTransport (createDeviceSpec state) slotCap vectorIrqs bar0Base with
        | Err e -> Err e
        | Ok transport ->
            state.OnConfigChanged <- fun () -> signalConfigChange transport
            match subscribePressure budget (fun ev ->
                if pciSlotIsLive slotCap then applyPressureEvent state ev |> ignore) with
            | MemResult.Err e -> Err (mapMemError e)
            | MemResult.Ok sub ->
                state.PressureSub <- Some sub
                match registerRevocationHook slotCap.RevNode (fun () ->
                    unsubscribePressure sub
                    reclaimRevoke reclaim) with
                | MemResult.Err e ->
                    unsubscribePressure sub
                    Err (mapMemError e)
                | MemResult.Ok () ->
                    Ok (transport, state)

/// Non-special PciDeviceFactory for VmSpec composition.
let makeFactory
    (budget: MemBudgetCap)
    (reclaim: VmSpaceReclaimCap)
    (onAttached: VirtioPciTransport -> BalloonState -> unit)
    : PciDeviceFactory = {
    Name = "virtio-balloon"
    Kind = VirtioBalloon
    NeedsShmBar = false
    ShmBarBytes = 0L<bytes>
    Instantiate = fun slotCap ->
        match attachToSlot budget reclaim slotCap [| slotCap.Irq |] 0xD0050000L with
        | Err e -> Err e
        | Ok (transport, state) ->
            onAttached transport state
            Ok ()
}

#if !HOST_TEST
// ============================================================================
// Ring-0 VMM Backend Worker (uses the exact same pure-F# BalloonState core)
// ============================================================================

let hvBalloonSlot = 5
let hvBalloonIrq = 12

let private balloonQueuePtr (page: KPtr) (q: int) : KPtr =
    kAdd page ((q * BQ_SIZE) * 1<bytes>)

let private readKernelChain (bq: KPtr) (head: int) : VirtqChain option =
    let bufs = ResizeArray<VirtqBuffer>()
    let mutable cur = head
    let mutable steps = 0
    let mutable more = true
    let mutable valid = true
    let qNum = bqNum bq
    while more && valid && steps < qNum do
        let struct (ok, iova, len, flags, next) = bqDesc bq cur
        if not ok then valid <- false
        else
            bufs.Add {
                Gpa = guestPA (int64 iova)
                Len = uint32 (int len)
                Writable = (flags &&& int VRING_DESC_F_WRITE) <> 0
            }
            steps <- steps + 1
            if (flags &&& int VRING_DESC_F_NEXT) <> 0 then cur <- next
            else more <- false
    if not valid then None
    else
        let mutable listBufs = []
        let mutable i = bufs.Count - 1
        while i >= 0 do
            listBufs <- bufs.[i] :: listBufs
            i <- i - 1
        Some { HeadIndex = uint16 head; Buffers = listBufs }

/// Ring-0 virtio-balloon backend worker proc running on its own private Cheney
/// heap with MemBudgetCap + VmSpaceReclaimCap + DmaViewCap + BalloonState.
let hvBalloonProc (ring: int) (up: int) (slot: int) (maxRamBytes: int64) (vendor: int) (nptRoot: PAddr) =
    let page = pageAllocK ()
    if kIsNull page then vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page pageBytes
        let minRamBytes = if maxRamBytes > (64L * 1024L * 1024L) then 64L * 1024L * 1024L else maxRamBytes / 2L
        match createKernelPhysBudget minRamBytes maxRamBytes with
        | MemResult.Err _ ->
            pageFreeK page
            vioBackendSend up slot VIO_CODE_FAILED
        | MemResult.Ok budget ->
            chargeBudget budget maxRamBytes |> ignore
            match createKernelReclaimCap vendor nptRoot maxRamBytes budget with
            | Err _ ->
                revokeBudget budget
                pageFreeK page
                vioBackendSend up slot VIO_CODE_FAILED
            | Ok reclaim ->
                let qDmas = Array.init 4 (fun q ->
                    ofKernelBqDma (balloonQueuePtr page q) (maxRamBytes * 1L<bytes>) dmaReadWrite)
                let state = createBalloonState budget reclaim
                state.OnConfigChanged <- fun () -> vioBackendSend up slot VIO_CODE_CFG
                let control = Recv ring
                vioBackendSend up slot VIO_CODE_READY
                let mutable running = true
                let mutable paused = 0
                while running do
                    let x = syncUntil control deadlineNever
                    let msg = hvRingUnpack x
                    if msg <> 0 then
                        if msgSize msg = VIO_SETUP_SIZE then
                            let q = msgReadI64 msg 0
                            if q >= 0 && q < 4 then
                                bqSetup (balloonQueuePtr page q) msg
                        msgRelease msg
                    elif vioIsPauseControl x then
                        paused <- vioBackendPause up slot paused x
                    elif x &&& 0xF000 = VIO_CODE_RESET then
                        kZero page ((4 * BQ_SIZE) * 1<bytes>)
                        state.ActualPages <- 0u
                        paused <- paused &&& ~~~VIO_PAUSE_VM
                        vioBackendSend up slot VIO_CODE_RESET_DONE
                    elif x &&& 0xF000 = VIO_CODE_DISABLE then
                        let q = x &&& 0xFF
                        if q >= 0 && q < 4 then
                            kZero (balloonQueuePtr page q) (BQ_SIZE * 1<bytes>)
                        vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
                    elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then
                        running <- false
                    if running && paused = 0 then
                        let mutable usedMask = 0
                        let mutable q = 0
                        while q < 4 do
                            let bq = balloonQueuePtr page q
                            if bqReady bq = 1 then
                                let mutable usedAny = false
                                let mutable head = bqPop bq
                                while head >= 0 do
                                    let written =
                                        match readKernelChain bq head with
                                        | None -> 0
                                        | Some chain ->
                                            match processQueueChain state q qDmas.[q] chain with
                                            | UsedBytes n -> int n
                                            | _ -> 0
                                    if bqPush bq head written then usedAny <- true
                                    head <- bqPop bq
                                if usedAny then usedMask <- usedMask ||| (1 <<< q)
                            q <- q + 1
                        if usedMask <> 0 then vioBackendQueuesUsed up slot usedMask
                putS "[HV-BALLOON] telemetry: reported_bytes="; putd (int state.ReportedBytes)
                putS " reported_ranges="; putd state.ReportedRanges
                putS " reclaimed_2m="; putd reclaim.ReclaimedHugepages
                putS " reclaimed_4k="; putd reclaim.Reclaimed4KPages
                putS " inflated_pages="; putd (int state.ActualPages)
                nl ()
                let mutable i = 0
                while i < qDmas.Length do
                    dmaRevoke qDmas.[i]
                    i <- i + 1
                reclaimRevoke reclaim
                revokeBudget budget
                pageFreeK page
                vioBackendSend up slot VIO_CODE_GONE
#endif
