module VirtioBalloon

// ============================================================================
// Guest-Side VirtIO 1.2 Memory Balloon Driver (PCI 0x1AF4:0x1045, Device ID 5)
// OASIS VirtIO 1.2 §5.5 (Traditional Memory Balloon Device).
//
// Features supported:
//   - VIRTIO_BALLOON_F_MUST_TELL_HOST (bit 0)
//   - VIRTIO_BALLOON_F_STATS_VQ (bit 1)
//   - VIRTIO_BALLOON_F_DEFLATE_ON_OOM (bit 2)
//   - VIRTIO_BALLOON_F_FREE_PAGE_REPORTING (bit 5)
//
// Architecture compliance (os/ARCHITECTURE.md):
//   - Zero ambient authority: receives an explicit attenuated VirtioTransport
//     plus an explicit BalloonPagePool capability (never touching raw RAM).
//   - Zero globals, zero [<NoAlloc>], zero manual free/bail ladders.
//   - Speaks Rbt.Contracts Memory.IMemBudget / BudgetRequest / BudgetResponse.
// ============================================================================

open VirtioRng.Transport

[<Literal>]
let VIRTIO_ID_BALLOON = 5

[<Literal>]
let VIRTIO_PCI_DEVICE_BALLOON = 0x1045

// OASIS VirtIO 1.2 §5.5.3 Feature bits
[<Literal>]
let VIRTIO_BALLOON_F_MUST_TELL_HOST = 1UL

[<Literal>]
let VIRTIO_BALLOON_F_STATS_VQ = 2UL

[<Literal>]
let VIRTIO_BALLOON_F_DEFLATE_ON_OOM = 4UL

[<Literal>]
let VIRTIO_BALLOON_F_FREE_PAGE_HINT = 8UL

[<Literal>]
let VIRTIO_BALLOON_F_PAGE_POISON = 16UL

[<Literal>]
let VIRTIO_BALLOON_F_FREE_PAGE_REPORTING = 32UL

// OASIS VirtIO 1.2 §5.5.2 Virtqueue indices
[<Literal>]
let Q_INFLATE = 0

[<Literal>]
let Q_DEFLATE = 1

// OASIS VirtIO 1.2 §5.5.4 Device config offsets (always little-endian le32)
[<Literal>]
let CFG_NUM_PAGES = 0

[<Literal>]
let CFG_ACTUAL = 4

// OASIS VirtIO 1.2 §5.5.6.3 Memory statistics tags (10-byte wire entries: le16 tag + le64 val)
[<Literal>]
let VIRTIO_BALLOON_S_SWAP_IN = 0us

[<Literal>]
let VIRTIO_BALLOON_S_SWAP_OUT = 1us

[<Literal>]
let VIRTIO_BALLOON_S_MAJFLT = 2us

[<Literal>]
let VIRTIO_BALLOON_S_MINFLT = 3us

[<Literal>]
let VIRTIO_BALLOON_S_MEMFREE = 4us

[<Literal>]
let VIRTIO_BALLOON_S_MEMTOT = 5us

[<Literal>]
let VIRTIO_BALLOON_S_AVAIL = 6us

[<Literal>]
let VIRTIO_BALLOON_S_CACHES = 7us

[<Literal>]
let BALLOON_PAGE_BYTES = 4096

[<Literal>]
let maxBatchPfns = 256

/// Typed 4 KiB guest physical page frame number (PFN = guest_phys >>> 12).
[<Struct>]
type PageFrame = PageFrame of uint32

/// Explicit capability for physical 4 KiB page allocation/accounting used by ballooning.
[<NoEquality; NoComparison>]
type BalloonPagePool =
    { AllocPage: unit -> PageFrame option
      FreePage: PageFrame -> unit
      FreePages: unit -> int
      TotalPages: unit -> int
      ReserveMinFreePages: int }

#if !HOST_TEST
/// Kernel BalloonPagePool adapter bound to the OS page allocator with a conservative safety reserve.
let createKernelPagePool (totalPages: int) (reserveMinFreePages: int) : BalloonPagePool =
    { AllocPage = fun () ->
          let pa = pageAllocP ()
          if int64 pa <= 0L then None
          else Some (PageFrame (uint32 (int64 pa >>> 12)))
      FreePage = fun (PageFrame pfn) ->
          pageFreeP (paddrOf (int64 (uint64 pfn) <<< 12))
      FreePages = fun () -> pageFreeCount ()
      TotalPages = fun () -> max totalPages (pageFreeCount ())
      ReserveMinFreePages = max 256 reserveMinFreePages }
#endif

[<NoEquality; NoComparison>]
type BalloonDevice =
    { Transport: VirtioTransport
      Pages: BalloonPagePool
      Features: uint64
      InflateQSize: int
      DeflateQSize: int
      StatsQIdx: int
      StatsQSize: int
      ReportingQIdx: int
      ReportingQSize: int
      Inflated: ResizeArray<PageFrame>
      mutable ActualPages: uint32
      mutable TotalReportedPages: int64
      mutable StatsPublished: int
      mutable LastPressure: Memory.PressureLevel }

let hasMustTellHost (dev: BalloonDevice) : bool =
    (dev.Features &&& VIRTIO_BALLOON_F_MUST_TELL_HOST) <> 0UL

let hasStatsVq (dev: BalloonDevice) : bool =
    (dev.Features &&& VIRTIO_BALLOON_F_STATS_VQ) <> 0UL && dev.StatsQIdx >= 0 && dev.StatsQSize > 0

let hasDeflateOnOom (dev: BalloonDevice) : bool =
    (dev.Features &&& VIRTIO_BALLOON_F_DEFLATE_ON_OOM) <> 0UL

let hasFreePageReporting (dev: BalloonDevice) : bool =
    (dev.Features &&& VIRTIO_BALLOON_F_FREE_PAGE_REPORTING) <> 0UL && dev.ReportingQIdx >= 0 && dev.ReportingQSize > 0

/// Read host-requested balloon target size (`num_pages` in 4 KiB units).
let readHostTargetPages (dev: BalloonDevice) : uint32 =
    dev.Transport.ReadConfig32 CFG_NUM_PAGES

/// Publish guest's current balloon size (`actual` in 4 KiB units) to device config.
let private writeActualPages (dev: BalloonDevice) (actual: uint32) : unit =
    dev.ActualPages <- actual
    dev.Transport.WriteConfig32 CFG_ACTUAL actual

/// Inflate the balloon by up to `count` 4 KiB pages (returning pages to host hypervisor).
let inflate (dev: BalloonDevice) (count: int) : VirtioResult<int> =
    if count <= 0 then Ok 0
    else
        let mutable remaining = count
        let mutable totalInflated = 0
        let mutable errMsg : string option = None
        while remaining > 0 && Option.isNone errMsg do
            let avail = dev.Pages.FreePages () - dev.Pages.ReserveMinFreePages
            if avail <= 0 then
                remaining <- 0
            else
                let batch = min remaining (min maxBatchPfns avail)
                let grabbed = Array.zeroCreate<PageFrame> batch
                let mutable got = 0
                let mutable more = true
                while got < batch && more do
                    match dev.Pages.AllocPage () with
                    | Some pf ->
                        grabbed.[got] <- pf
                        got <- got + 1
                    | None -> more <- false
                if got = 0 then
                    remaining <- 0
                else
                    match dev.Transport.AllocBuf (got * 4) with
                    | None ->
                        for i = 0 to got - 1 do dev.Pages.FreePage grabbed.[i]
                        errMsg <- Some "virtio-balloon: inflate OwnedBuf alloc failed"
                    | Some pfnBuf ->
                        for i = 0 to got - 1 do
                            let (PageFrame pfn) = grabbed.[i]
                            bufWrite32 pfnBuf (i * 4) pfn
                        match dev.Transport.Transact Q_INFLATE [| ReadSeg (pfnBuf, 0, got * 4) |] 500000 with
                        | None ->
                            for i = 0 to got - 1 do dev.Pages.FreePage grabbed.[i]
                            errMsg <- Some "virtio-balloon: inflateq timeout"
                        | Some _ ->
                            for i = 0 to got - 1 do
                                dev.Inflated.Add grabbed.[i]
                            totalInflated <- totalInflated + got
                            remaining <- remaining - got
                            writeActualPages dev (uint32 dev.Inflated.Count)
        match errMsg with
        | Some m -> Err m
        | None -> Ok totalInflated

/// Deflate the balloon by up to `count` 4 KiB pages (reclaiming pages from host back to guest).
/// Strictly honors VIRTIO_BALLOON_F_MUST_TELL_HOST: waits for host used-ring completion
/// BEFORE returning deflated pages to `dev.Pages`.
let deflate (dev: BalloonDevice) (count: int) : VirtioResult<int> =
    if count <= 0 || dev.Inflated.Count = 0 then Ok 0
    else
        let mutable remaining = min count dev.Inflated.Count
        let mutable totalDeflated = 0
        let mutable errMsg : string option = None
        while remaining > 0 && dev.Inflated.Count > 0 && Option.isNone errMsg do
            let batch = min remaining (min maxBatchPfns dev.Inflated.Count)
            match dev.Transport.AllocBuf (batch * 4) with
            | None -> errMsg <- Some "virtio-balloon: deflate OwnedBuf alloc failed"
            | Some pfnBuf ->
                let startIdx = dev.Inflated.Count - batch
                for i = 0 to batch - 1 do
                    let (PageFrame pfn) = dev.Inflated.[startIdx + i]
                    bufWrite32 pfnBuf (i * 4) pfn
                // Tell host first and wait for completion (mandatory when F_MUST_TELL_HOST is set).
                match dev.Transport.Transact Q_DEFLATE [| ReadSeg (pfnBuf, 0, batch * 4) |] 500000 with
                | None -> errMsg <- Some "virtio-balloon: deflateq timeout"
                | Some _ ->
                    for i = batch - 1 downto 0 do
                        let pf = dev.Inflated.[startIdx + i]
                        dev.Inflated.RemoveAt (startIdx + i)
                        dev.Pages.FreePage pf
                    totalDeflated <- totalDeflated + batch
                    remaining <- remaining - batch
                    writeActualPages dev (uint32 dev.Inflated.Count)
        match errMsg with
        | Some m -> Err m
        | None -> Ok totalDeflated

/// Emergency OOM deflation when VIRTIO_BALLOON_F_DEFLATE_ON_OOM is negotiated.
let deflateOnOom (dev: BalloonDevice) (reclaimPages: int) : VirtioResult<int> =
    if not (hasDeflateOnOom dev) then Err "virtio-balloon: DEFLATE_ON_OOM not negotiated"
    else deflate dev reclaimPages

/// Publish current guest memory statistics over `statsq` (VIRTIO_BALLOON_F_STATS_VQ).
/// Wire format: array of 10-byte packed (le16 tag, le64 value) records.
let publishStats (dev: BalloonDevice) : VirtioResult<int> =
    if not (hasStatsVq dev) then Err "virtio-balloon: STATS_VQ not negotiated"
    else
        let statCount = 6
        let statBytes = statCount * 10
        match dev.Transport.AllocBuf statBytes with
        | None -> Err "virtio-balloon: stats OwnedBuf alloc failed"
        | Some buf ->
            let freeBytes = uint64 (max 0 (dev.Pages.FreePages ())) * uint64 BALLOON_PAGE_BYTES
            let totalBytes = uint64 (max 0 (dev.Pages.TotalPages ())) * uint64 BALLOON_PAGE_BYTES
            let writeStat (idx: int) (tag: uint16) (value: uint64) =
                let off = idx * 10
                bufWrite16 buf off tag
                bufWrite64 buf (off + 2) value
            writeStat 0 VIRTIO_BALLOON_S_MEMFREE freeBytes
            writeStat 1 VIRTIO_BALLOON_S_MEMTOT totalBytes
            writeStat 2 VIRTIO_BALLOON_S_AVAIL freeBytes
            writeStat 3 VIRTIO_BALLOON_S_CACHES 0UL
            writeStat 4 VIRTIO_BALLOON_S_MAJFLT 0UL
            writeStat 5 VIRTIO_BALLOON_S_MINFLT 0UL
            // Statsq is async on real QEMU (host holds buffer until next stats query);
            // submit + kick without blocking indefinitely if host defers consumption.
            let head = dev.Transport.Submit dev.StatsQIdx [| ReadSeg (buf, 0, statBytes) |]
            if head < 0 then Err "virtio-balloon: statsq full"
            else
                dev.Transport.Kick dev.StatsQIdx
                // Drain any completed prior stats buffer.
                dev.Transport.PollUsed dev.StatsQIdx |> ignore
                dev.StatsPublished <- dev.StatsPublished + 1
                Ok statCount

/// Report free physical pages back to the hypervisor (`VIRTIO_BALLOON_F_FREE_PAGE_REPORTING`,
/// OASIS VirtIO 1.2 §5.5.6.4): temporarily isolates up to `maxPages` free pages (preserving
/// safety reserve), submits them as device-writable descriptors on `reporting_vq`, waits for
/// host reclaim completion, and immediately returns every page to `dev.Pages`.
let reportFreePages (dev: BalloonDevice) (maxPages: int) : VirtioResult<int> =
    if not (hasFreePageReporting dev) then Err "virtio-balloon: FREE_PAGE_REPORTING not negotiated"
    elif maxPages <= 0 then Ok 0
    else
        let avail = dev.Pages.FreePages () - dev.Pages.ReserveMinFreePages
        let cap = min maxPages (min (max 1 (dev.ReportingQSize / 2)) (min 32 avail))
        if cap <= 0 then Ok 0
        else
            let isolated = Array.zeroCreate<PageFrame> cap
            let mutable got = 0
            let mutable more = true
            while got < cap && more do
                match dev.Pages.AllocPage () with
                | Some pf ->
                    isolated.[got] <- pf
                    got <- got + 1
                | None -> more <- false
            if got = 0 then Ok 0
            else
                let entries =
                    Array.init got (fun i ->
                        let (PageFrame pfn) = isolated.[i]
                        pfn, BALLOON_PAGE_BYTES)
                let reported = dev.Transport.SubmitPfnReport dev.ReportingQIdx entries
                // Always return every isolated page back to the guest page pool.
                for i = 0 to got - 1 do
                    dev.Pages.FreePage isolated.[i]
                if reported then
                    dev.TotalReportedPages <- dev.TotalReportedPages + int64 got
                    Ok got
                else
                    Err "virtio-balloon: reporting_vq submission failed"

/// Initialize guest VirtIO 1.2 Balloon device, negotiating MUST_TELL_HOST, STATS_VQ,
/// DEFLATE_ON_OOM, FREE_PAGE_REPORTING, and VERSION_1.
let init (transport: VirtioTransport) (pages: BalloonPagePool) : VirtioResult<BalloonDevice> =
    if transport.DeviceId <> VIRTIO_ID_BALLOON then
        Err "virtio-balloon: unexpected VirtIO device ID"
    else
        let wantFeatures =
            VIRTIO_F_VERSION_1
            ||| VIRTIO_BALLOON_F_MUST_TELL_HOST
            ||| VIRTIO_BALLOON_F_STATS_VQ
            ||| VIRTIO_BALLOON_F_DEFLATE_ON_OOM
            ||| VIRTIO_BALLOON_F_FREE_PAGE_REPORTING
        match transport.NegotiateFeatures wantFeatures with
        | None ->
            transport.SetFailed ()
            Err "virtio-balloon: feature negotiation failed"
        | Some accepted ->
            let infSz = transport.SetupQueue Q_INFLATE
            let defSz = transport.SetupQueue Q_DEFLATE
            if infSz <= 0 || defSz <= 0 then
                transport.SetFailed ()
                Err "virtio-balloon: inflateq/deflateq setup failed"
            else
                let wantStats = (accepted &&& VIRTIO_BALLOON_F_STATS_VQ) <> 0UL
                let wantReport = (accepted &&& VIRTIO_BALLOON_F_FREE_PAGE_REPORTING) <> 0UL
                let statsIdx = if wantStats then 2 else -1
                let statsSz = if statsIdx >= 0 then transport.SetupQueue statsIdx else 0
                // OASIS VirtIO 1.2 §5.5.2: reporting_vq follows statsq (and free_page_vq if negotiated).
                let reportIdx = if wantReport then (if wantStats then 3 else 2) else -1
                let reportSz = if reportIdx >= 0 then transport.SetupQueue reportIdx else 0
                transport.SetDriverOk ()
                let dev =
                    { Transport = transport
                      Pages = pages
                      Features = accepted
                      InflateQSize = infSz
                      DeflateQSize = defSz
                      StatsQIdx = statsIdx
                      StatsQSize = statsSz
                      ReportingQIdx = reportIdx
                      ReportingQSize = reportSz
                      Inflated = ResizeArray<PageFrame>()
                      ActualPages = 0u
                      TotalReportedPages = 0L
                      StatsPublished = 0
                      LastPressure = Memory.PressureLevel.Nominal }
                writeActualPages dev 0u
                Ok dev

// ============================================================================
// Rbt.Contracts Memory (`IMemBudget` / `BudgetRequest` / `BudgetResponse`)
// ============================================================================

let computeBudgetStats (dev: BalloonDevice) : Memory.BudgetStats =
    let totalBytes = int64 (max 0 (dev.Pages.TotalPages ())) * int64 BALLOON_PAGE_BYTES
    let balloonBytes = int64 dev.Inflated.Count * int64 BALLOON_PAGE_BYTES
    let freeBytes = int64 (max 0 (dev.Pages.FreePages ())) * int64 BALLOON_PAGE_BYTES
    let limitBytes = max 0L (totalBytes - balloonBytes)
    let usedBytes = max 0L (limitBytes - freeBytes)
    let pressure =
        if limitBytes <= 0L then Memory.PressureLevel.Critical
        elif freeBytes * 10L < limitBytes then Memory.PressureLevel.Critical
        elif freeBytes * 4L < limitBytes then Memory.PressureLevel.High
        elif freeBytes * 2L < limitBytes then Memory.PressureLevel.Moderate
        else Memory.PressureLevel.Nominal
    dev.LastPressure <- pressure
    { LimitBytes = limitBytes
      UsedBytes = usedBytes
      ChildBudgets = 0
      Pressure = pressure }

/// Synchronize with the host hypervisor's `num_pages` target and notify RBT-OS's
/// `Memory.IMemBudget` consumer of any incoming host memory pressure.
let syncWithHost (dev: BalloonDevice) (budgetSink: Memory.IMemBudget option) : VirtioResult<int> =
    let target = int (readHostTargetPages dev)
    let current = dev.Inflated.Count
    if target > current then
        let delta = target - current
        let deltaBytes = int64 delta * int64 BALLOON_PAGE_BYTES
        let level =
            if delta > max 1 (dev.Pages.FreePages () / 2) then Memory.PressureLevel.High
            else Memory.PressureLevel.Moderate
        dev.LastPressure <- level
        match budgetSink with
        | Some sink -> sink.PressureHint(level, deltaBytes)
        | None -> ()
        inflate dev delta
    elif target < current then
        let delta = current - target
        match deflate dev delta with
        | Ok n ->
            dev.LastPressure <- Memory.PressureLevel.Nominal
            match budgetSink with
            | Some sink -> sink.PressureHint(Memory.PressureLevel.Nominal, 0L)
            | None -> ()
            Ok (-n)
        | Err e -> Err e
    else
        Ok 0

/// React to an RBT-OS `Memory.IMemBudget.PressureHint`:
///   - High / Critical: deflate balloon on OOM (when `DEFLATE_ON_OOM` is negotiated)
///   - Nominal / Moderate with reclaimBytes > 0: report free pages back to host hypervisor
let applyPressureHint (dev: BalloonDevice) (level: Memory.PressureLevel) (reclaimBytes: int64) : Memory.MemoryError =
    dev.LastPressure <- level
    let pagesWanted =
        if reclaimBytes <= 0L then 0
        else int ((reclaimBytes + int64 BALLOON_PAGE_BYTES - 1L) / int64 BALLOON_PAGE_BYTES)
    match level with
    | Memory.PressureLevel.High
    | Memory.PressureLevel.Critical ->
        if dev.Inflated.Count > 0 && hasDeflateOnOom dev then
            let want = if pagesWanted > 0 then pagesWanted else min 16 dev.Inflated.Count
            match deflateOnOom dev want with
            | Ok _ -> Memory.MemoryError.Ok
            | Err _ -> Memory.MemoryError.OutOfMemory
        else
            Memory.MemoryError.Ok
    | Memory.PressureLevel.Nominal
    | Memory.PressureLevel.Moderate ->
        if pagesWanted > 0 && hasFreePageReporting dev then
            match reportFreePages dev pagesWanted with
            | Ok _ -> Memory.MemoryError.Ok
            | Err _ -> Memory.MemoryError.OutOfBudget
        else
            Memory.MemoryError.Ok

/// Expose `BalloonDevice` as an attenuated `Memory.IMemBudget` capability.
let asMemBudget (dev: BalloonDevice) : Memory.IMemBudget =
    { new Memory.IMemBudget with
        member _.PressureHint(level, reclaimBytes) =
            applyPressureHint dev level reclaimBytes |> ignore }

/// Dispatch a `Memory.BudgetRequest` wire frame against `BalloonDevice`.
let handleBudgetFrame (dev: BalloonDevice) (frame: Wire.Frame) : Wire.Frame =
    let reply =
        match Memory.BudgetRequestCodec.tryDecode frame with
        | Some Memory.BudgetRequest.InspectBudget ->
            Memory.BudgetResponse.Stats (computeBudgetStats dev)
        | Some (Memory.BudgetRequest.PressureHint (level, reclaimBytes)) ->
            Memory.BudgetResponse.Ack (applyPressureHint dev level reclaimBytes)
        | Some (Memory.BudgetRequest.AllocRegion _)
        | Some (Memory.BudgetRequest.ReturnRegion _)
        | Some (Memory.BudgetRequest.AttenuateBudget _) ->
            Memory.BudgetResponse.Ack Memory.MemoryError.Denied
        | None ->
            Memory.BudgetResponse.Ack Memory.MemoryError.Denied
    Memory.BudgetResponseCodec.encode reply
