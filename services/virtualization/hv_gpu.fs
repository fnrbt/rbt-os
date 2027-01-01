[<AutoOpen>]
module HvGpu

// virtio-gpu 2D: guest backing and queue data are accessed through the current
// NPT, and only handle-owned presentation buffers cross to the compositor.
let private vgMaxDim = 4096
let private vgResourceCount = 1024
let private vgResourceBytes = 48<bytes>
let private vgHostLimit = 512 * 1048576<bytes>
let private vgStatePages = (2 * BQ_SIZE * 1<bytes> + vgResourceCount * vgResourceBytes + 4095<bytes>) / 4096<bytes>
let private vgMaxEntries = vgMaxDim * vgMaxDim * 4 / 4096
let private vgMaxRequest = 32<bytes> + vgMaxEntries * 16<bytes>
let private vgEdidResponse = 1056<bytes>
let private vgMaxResponse = max vgEdidResponse ((HvGpuVirgl.VIRTIO_GPU_CAPSET_VIRGL2_SIZE + 24) * 1<bytes>)
let private vgQueueMax = 256
let private vgCursorDim = 64
let private vgCursorPages = 4
let private vgStagePages = (vgMaxRequest + vgMaxResponse + 4095<bytes>) / 4096<bytes>

let private vgOk = 0x1100
let private vgErr = 0x1200
let private vgOom = 0x1201
let private vgInvalidScanout = 0x1202
let private vgInvalidResource = 0x1203
let private vgInvalidParam = 0x1205

let private vgExportRequest = 32<bytes>
let private vgExportReply = 24<bytes>
let private vgRejectLimit = 8
let private vgExportReportLimit = 16
let private vgContextReportLimit = 16

/// Everything a headless 3D device owns: one direct VirGL capability port, and optionally one
/// record lane each way to the Wayland broker. The lanes are both present or both 0.
type WorkerPort = { Worker: DirectVirgl.Port; Exports: RecvEndpoint; Images: SendEndpoint }

[<Struct; RawOverlay>]
type private VgResource = {
    mutable Pixels: KPtr
    mutable Entries: KPtr
    mutable Total: int64<bytes>
    mutable Id: int
    mutable Format: int
    mutable W: int
    mutable H: int
    mutable Pages: int
    mutable EntryCount: int
}

[<Struct>]
type private VgBox = { X0: int; Y0: int; X1: int; Y1: int }

type private VgBuffer = { mutable Handle: BufH; mutable Dirty: VgBox; mutable Cursor: VgBox }

type private VgState = {
    Resources: KPtr
    Ctrl: KPtr
    Cursorq: KPtr
    Request: KPtr
    Response: KPtr
    WriteDesc: KPtr
    mutable Writes: int
    mutable Capacity: int<bytes> // writable bytes of the current chain, up to vgMaxResponse
    mutable HostBytes: int<bytes>
    mutable ScanId: int
    mutable Scan: VgBox
    mutable Cursor: KPtr
    mutable CursorId: int
    mutable CursorW: int
    mutable CursorH: int
    mutable CursorX: int
    mutable CursorY: int
    mutable HotX: int
    mutable HotY: int
    mutable DisplayW: int
    mutable DisplayH: int
    Compositor: GpuClient
    mutable Sid: int
    mutable SurfaceW: int
    mutable SurfaceH: int
    mutable Serial: int
    mutable ResizeW: int
    mutable ResizeH: int
    mutable AwaitSerial: bool
    mutable AwaitScanout: bool
    mutable Keyboard: SendEndpoint
    mutable Tablet: SendEndpoint
    mutable InputMsg: int
    mutable InputTo: int
    mutable Damage: VgBox
    mutable Front: int
    Buffers: VgBuffer[]
    mutable VirglEnabled: bool
    mutable Virgl: HvGpuVirgl.VirglState option
    mutable DirectSession: DirectVirgl.Session option
    Binding: WorkerPort option    // Some = headless: no 2D, display, cursor or input
    mutable WorkerDecided: bool   // the first live control queue has claimed or refused it
    mutable WorkerRevoked: bool
    mutable ExportsOpen: bool
    mutable ExportPeer: int       // broker's spawn serial, fixed by its first request
    mutable ExportTransaction: int
    mutable Rejects: int
    mutable CreateReported: bool
    mutable SubmitReported: bool
    mutable DownloadReported: bool
    mutable ExportReports: int
    mutable ContextReports: int
    mutable StaleRenderSkips: int
    mutable PreDrainHits: int
}

let private vgEmpty = { X0 = 0; Y0 = 0; X1 = 0; Y1 = 0 }
let private vgIsEmpty (b: VgBox) = b.X0 >= b.X1 || b.Y0 >= b.Y1
let private vgBox x y w h = { X0 = x; Y0 = y; X1 = x + w; Y1 = y + h }
let private vgIntersect (a: VgBox) (b: VgBox) =
    { X0 = max a.X0 b.X0; Y0 = max a.Y0 b.Y0; X1 = min a.X1 b.X1; Y1 = min a.Y1 b.Y1 }
let private vgUnion (a: VgBox) (b: VgBox) =
    if vgIsEmpty a then b
    elif vgIsEmpty b then a
    else { X0 = min a.X0 b.X0; Y0 = min a.Y0 b.Y0; X1 = max a.X1 b.X1; Y1 = max a.Y1 b.Y1 }
let private vgSize (s: VgState) = vgBox 0 0 (s.Scan.X1 - s.Scan.X0) (s.Scan.Y1 - s.Scan.Y0)
let private vgPageCount (n: int<bytes>) = (n + 4095<bytes>) / 4096<bytes>
let private vgFreePages (p: KPtr) count =
    if not (kIsNull p) then
        for i = 0 to count - 1 do pageFreeK (kAdd p (i * 4096<bytes>))

let private vgResource (s: VgState) index = kAdd s.Resources (index * vgResourceBytes)
let private vgFind (s: VgState) id =
    let mutable p = kptrNull
    let mutable i = 0
    while i < vgResourceCount && kIsNull p do
        let q = vgResource s i
        if (kStruct<VgResource> q).Id = id then p <- q
        i <- i + 1
    p

let private vgAttachPages n = vgPageCount (n * 24<bytes>)

let private vgDetach (s: VgState) (p: KPtr) =
    let mutable e = kStruct<VgResource> p
    if not (kIsNull e.Entries) then
        let n = vgAttachPages e.EntryCount
        vgFreePages e.Entries n
        s.HostBytes <- s.HostBytes - n * 4096<bytes>
        e.Entries <- kptrNull
        e.EntryCount <- 0
        e.Total <- 0L<bytes>

let private vgUnref (s: VgState) (p: KPtr) =
    vgDetach s p
    let e = kStruct<VgResource> p
    vgFreePages e.Pixels e.Pages
    s.HostBytes <- s.HostBytes - e.Pages * 4096<bytes>
    kZero p vgResourceBytes

let private vgFormatOk f = f = 1 || f = 2 || f = 3 || f = 4 || f = 67 || f = 68 || f = 121 || f = 134

let hvGpuVirglFeature = HvGpuVirgl.VIRTIO_GPU_F_VIRGL

/// Capability-gated VirtIO 1.2 GPU feature bits (`VIRTIO_GPU_F_RESOURCE_UUID |
/// VIRTIO_GPU_F_RESOURCE_BLOB | VIRTIO_GPU_F_CONTEXT_INIT`, plus `VIRTIO_GPU_F_VIRGL`
/// strictly when permitted by `gpuCap.AllowedCapsets.AllowVirgl`).
let hvGpuModernFeatures (gpuCap: HvGpuVenus.GpuCap) : uint64 =
    HvGpuVenus.gpuCapFeatureBits gpuCap

/// Attach a capability-governed VirtIO 1.2 GPU (`CONTEXT_INIT` + `RESOURCE_BLOB`
/// + PCI SHM `cap64` BAR + Venus `capset=4` + `cross-domain` `capset=5`) to a
/// `PciSlotCap` with optional MSI-X vector IRQs and `CompositorCap`.
let hvGpuAttachModernPciSlot
    (gpuCap: HvGpuVenus.GpuCap)
    (compositor: CompositorCap.CompositorCap option)
    (virglState: HvGpuVirgl.VirglState option)
    (venusHook: HvGpuVenus.VenusSubmitHook option)
    (slotCap: HvCaps.PciSlotCap)
    (vectorIrqs: HvCaps.IrqInjectCap[])
    (bar0Base: int64)
    : HvCaps.HvCapResult<HvGpuVenus.VirtioGpuState * HvVirtioPci.VirtioPciTransport> =
    match HvGpuVenus.createGpuState gpuCap compositor virglState venusHook with
    | HvCaps.Err e -> HvCaps.Err e
    | HvCaps.Ok gpuState ->
        match HvGpuVenus.attachVirtioGpuToSlot gpuState slotCap vectorIrqs bar0Base with
        | HvCaps.Err e -> HvCaps.Err e
        | HvCaps.Ok transport -> HvCaps.Ok (gpuState, transport)

let private vgHeadless (s: VgState) = s.Binding.IsSome

// The only call of revoke once the state exists. The engine and every cleanup
// path come through here, in any order.
let private vgRevokeWorker (s: VgState) =
    match s.DirectSession with
    | Some ds ->
        s.DirectSession <- None
        DirectVirgl.retireSession ds
    | None -> ()
    match s.Binding with
    | Some binding when not s.WorkerRevoked ->
        s.WorkerRevoked <- true
        DirectVirgl.revoke binding.Worker
        if s.VirglEnabled then
            putS "[HV-VIRGL] retired"
            nl ()
    | _ -> ()

// The direct VirGL port still holds, with the profile it was admitted with.
// Anything else revokes it for good.
let private vgWorkerHolds (s: VgState) (binding: WorkerPort) (profile: int) : bool =
    if s.WorkerRevoked then false
    elif DirectVirgl.acceleratedProfile binding.Worker = profile && DirectVirgl.ready binding.Worker then true
    else
        vgRevokeWorker s
        false

// Direct in-process VirGL transport (zero worker process, zero VGW1 IPC).
let private vgExchange (s: VgState) (binding: WorkerPort) (ds: DirectVirgl.Session) (profile: int) (packet: byte[]) : byte[] option =
    if not (vgWorkerHolds s binding profile) then None
    else
        let reply = DirectVirgl.exchange binding.Worker ds packet
        if vgWorkerHolds s binding profile then reply else None

// Retires the engine if the direct VirGL port no longer holds.
let private vgCheckWorker (s: VgState) : bool =
    match s.Binding with
    | None -> false
    | Some binding ->
        match s.Virgl with
        | None -> false
        | Some vs ->
            match vs.Delegate with
            | None -> false
            | Some d ->
                if vgWorkerHolds s binding d.Profile then true
                else
                    HvGpuVirgl.retireDelegated vs
                    false

// Setup message m has just been applied to the control queue. The first queue to
// go live decides the direct VirGL session's fate for good.
let private vgAdmitWorker (s: VgState) (m: int) =
    match s.Binding with
    | Some binding when not s.WorkerDecided && bqReady s.Ctrl = 1 ->
        s.WorkerDecided <- true
        let features = if msgSize m >= 56 then uint64 (msgReadI64 m 48) else 0UL
        if HvGpuVirgl.admitWorker (not s.WorkerRevoked) features && DirectVirgl.ready binding.Worker then
            match DirectVirgl.openSession binding.Worker with
            | Some ds ->
                let profile = DirectVirgl.sessionProfile ds
                if HvGpuVirgl.isValidWorkerProfile profile && vgWorkerHolds s binding profile then
                    s.DirectSession <- Some ds
                    s.VirglEnabled <- true
                    s.Virgl <-
                        Some (HvGpuVirgl.createDelegatedState profile 1u
                                (fun packet -> vgExchange s binding ds profile packet)
                                (fun () -> vgRevokeWorker s))
                    putS "[HV-VIRGL] negotiated (direct shared-.text Rbt.Gpu)"
                    nl ()
                else
                    DirectVirgl.retireSession ds
                    vgRevokeWorker s
            | None -> vgRevokeWorker s
        else vgRevokeWorker s
    | _ -> ()

// The 2D and 3D engines share one resource id space, one resource count and
// one host memory quota, whichever engine holds the allocation.
let private vgVirgl (s: VgState) = if s.VirglEnabled then s.Virgl else None

let private vgRoute (s: VgState) (q: KPtr) typ =
    let id = kRd32 q 24<bytes>
    let owned = id <> 0 && not (kIsNull (vgFind s id))
    HvGpuVirgl.routeResource typ (uint32 id) owned (vgVirgl s)

let private vgCount2D (s: VgState) =
    let mutable n = 0
    for i = 0 to vgResourceCount - 1 do
        if (kStruct<VgResource> (vgResource s i)).Id <> 0 then n <- n + 1
    n

let private vgCount3D (s: VgState) =
    match vgVirgl s with
    | Some vs -> HvGpuVirgl.activeResourceCount vs
    | None -> 0

let private vgHostUsed (s: VgState) =
    match vgVirgl s with
    | Some vs -> s.HostBytes + int (HvGpuVirgl.hostBytesUsed vs) * 1<bytes>
    | None -> s.HostBytes

// The control queue's DMA ticket is going away; 3D backing was checked under it.
// This also retires a delegated engine for good.
let private vgDropVirglBacking (s: VgState) =
    match s.Virgl with
    | Some vs -> HvGpuVirgl.dropAllBacking vs
    | None -> ()

let private vgIsVirglCmd (typ: int) =
    typ = HvGpuVirgl.VIRTIO_GPU_CMD_GET_CAPSET_INFO
    || typ = HvGpuVirgl.VIRTIO_GPU_CMD_GET_CAPSET
    || (typ >= HvGpuVirgl.VIRTIO_GPU_CMD_CTX_CREATE && typ <= HvGpuVirgl.VIRTIO_GPU_CMD_SUBMIT_3D)

let private vgSubmitVirgl (s: VgState) (q: KPtr) (len: int<bytes>) =
    match s.Virgl with
    | None -> vgErr, 24<bytes>
    | Some vs ->
        let reqLen = int len
        if reqLen < HvGpuVirgl.VIRTIO_GPU_HDR_SIZE || reqLen > int vgMaxRequest then
            vgInvalidParam, 24<bytes>
        else
            let req = Rt.bytesCopyOut q (reqLen * 1<bytes>)
            let bq = s.Ctrl
            // Lent for this call only. Backing serves both transfer directions,
            // so attaching it needs both rights.
            let dma : HvGpuVirgl.VirglDma =
                { Check = fun address length ->
                      bqRange bq GuestDmaDirection.GuestDmaReadWrite (guestIOVA address) (length * 1L<bytes>)
                  Transfer = fun toHost pixels walk ->
                      let direction =
                          if toHost then GuestDmaDirection.GuestDmaRead else GuestDmaDirection.GuestDmaWrite
                      bqTransferArray bq direction pixels walk
                  SharedResources = vgCount2D s
                  SharedBytes = int64 s.HostBytes }
            let resp = HvGpuVirgl.processControl vs req (Some dma)
            // Refuse a reply that does not fit, rather than cut it short.
            if resp.Length < HvGpuVirgl.VIRTIO_GPU_HDR_SIZE || resp.Length > int vgMaxResponse then
                vgErr, 24<bytes>
            else
                let mutable j = 0
                while j < resp.Length do
                    kWr8 s.Response (j * 1<bytes>) (int resp.[j] &&& 0xFF)
                    j <- j + 1
                kRd32 s.Response 0<bytes>, resp.Length * 1<bytes>

let private vgCreate (s: VgState) (q: KPtr) =
    let id = kRd32 q 24<bytes>
    let fmt = kRd32 q 28<bytes>
    let w = kRd32 q 32<bytes>
    let h = kRd32 q 36<bytes>
    if id = 0 || not (kIsNull (vgFind s id)) then vgInvalidResource
    elif not (vgFormatOk fmt) || w <= 0 || h <= 0 || w > vgMaxDim || h > vgMaxDim then vgInvalidParam
    else
        let n = vgPageCount (w * h * 4<bytes>)
        let slot = vgFind s 0
        if kIsNull slot || vgCount2D s + vgCount3D s >= vgResourceCount ||
           vgHostUsed s + n * 4096<bytes> > vgHostLimit then vgOom
        else
            let p = pageAllocContiguousK n
            if kIsNull p then vgOom
            else
                kZero p (n * 4096<bytes>)
                let mutable e = kStruct<VgResource> slot
                e.Pixels <- p
                e.Id <- id
                e.Format <- fmt
                e.W <- w
                e.H <- h
                e.Pages <- n
                s.HostBytes <- s.HostBytes + n * 4096<bytes>
                vgOk

// Return a valid backing resource for a nonzero wire id, never a free slot.
let private vgGet (s: VgState) id = if id = 0 then kptrNull else vgFind s id

let private vgAttach (s: VgState) (q: KPtr) (len: int<bytes>) =
    let p = vgGet s (kRd32 q 24<bytes>)
    let n = kRd32 q 28<bytes>
    if kIsNull p then vgInvalidResource
    elif n <= 0 || n > vgMaxEntries || n * 16<bytes> > len - 32<bytes> then vgInvalidParam
    else
        let mutable e = kStruct<VgResource> p
        let pages = vgAttachPages n
        if not (kIsNull e.Entries) then vgErr
        elif vgHostUsed s + pages * 4096<bytes> > vgHostLimit then vgOom
        else
            let entries = pageAllocContiguousK pages
            if kIsNull entries then vgOom
            else
                let mutable total = 0L<bytes>
                let mutable valid = true
                let mutable i = 0
                while i < n && valid do
                    let src = 32<bytes> + i * 16<bytes>
                    let address = kRd64 q src
                    let bytes = (int64 (kRd32 q (src + 8<bytes>)) &&& 0xFFFFFFFFL) * 1L<bytes>
                    if bytes = 0L<bytes> || not (bqRange s.Ctrl GuestDmaDirection.GuestDmaRead (guestIOVA address) bytes) then valid <- false
                    else
                        let dst = i * 24<bytes>
                        kWr64 entries dst address
                        kWr64 entries (dst + 8<bytes>) (int64 bytes)
                        kWr64 entries (dst + 16<bytes>) (int64 total)
                        total <- total + bytes
                    i <- i + 1
                if not valid then
                    vgFreePages entries pages
                    vgInvalidParam
                else
                    e.Entries <- entries
                    e.EntryCount <- n
                    e.Total <- total
                    s.HostBytes <- s.HostBytes + pages * 4096<bytes>
                    vgOk

let private vgCopyBacking (bq: KPtr) (entries: KPtr) count (offset: int64<bytes>) (dst: KPtr) (len: int<bytes>) =
    let mutable lo = 0
    let mutable hi = count - 1
    while lo < hi do
        let mid = (lo + hi + 1) / 2
        if kRd64 entries (mid * 24<bytes> + 16<bytes>) <= int64 offset then lo <- mid else hi <- mid - 1
    let mutable i = lo
    let mutable doneBytes = 0<bytes>
    let mutable ok = true
    while doneBytes < len && i < count && ok do
        let at = i * 24<bytes>
        let within = int64 offset + int64 doneBytes - kRd64 entries (at + 16<bytes>)
        let take = int (min (int64 (len - doneBytes)) (kRd64 entries (at + 8<bytes>) - within)) * 1<bytes>
        ok <- bqCopy bq (guestIOVA (kRd64 entries at + within)) (kAdd dst doneBytes) take GuestDmaDirection.GuestDmaRead
        doneBytes <- doneBytes + take
        i <- i + 1
    ok && doneBytes = len

// Virtio coordinates are unsigned. Reject the upper half before performing
// any sum or computing a pointer. Subtraction makes the containment test safe.
let private vgRect (q: KPtr) w h =
    let x = kRd32 q 24<bytes>
    let y = kRd32 q 28<bytes>
    let rw = kRd32 q 32<bytes>
    let rh = kRd32 q 36<bytes>
    if x >= 0 && y >= 0 && rw >= 0 && rh >= 0 && x <= w && y <= h && rw <= w - x && rh <= h - y then
        vgBox x y rw rh
    else vgBox -1 0 0 0

let private vgTransfer (s: VgState) (q: KPtr) =
    let p = vgGet s (kRd32 q 48<bytes>)
    if kIsNull p then vgInvalidResource
    else
        let e = kStruct<VgResource> p
        let b = vgRect q e.W e.H
        let offset = kRd64 q 40<bytes> * 1L<bytes>
        if b.X0 < 0 then vgInvalidParam
        elif kIsNull e.Entries then vgErr
        elif vgIsEmpty b then vgOk
        else
            let len = (b.X1 - b.X0) * 4<bytes>
            let stride = e.W * 4<bytes>
            let extent = int64 ((b.Y1 - b.Y0 - 1) * stride + len) * 1L<bytes>
            if offset < 0L<bytes> || extent > e.Total || offset > e.Total - extent then vgInvalidParam
            else
                let mutable y = b.Y0
                let mutable ok = true
                while y < b.Y1 && ok do
                    let src = offset + int64 ((y - b.Y0) * stride) * 1L<bytes>
                    let dst = kAdd e.Pixels (y * stride + b.X0 * 4<bytes>)
                    ok <- vgCopyBacking s.Ctrl e.Entries e.EntryCount src dst len
                    y <- y + 1
                if ok then vgOk else vgInvalidParam

// 32-bit virtio pixel formats to little-endian B,G,R,X.
let private vgPixel fmt (p: int) =
    if fmt = 1 || fmt = 2 then p
    elif fmt = 3 || fmt = 4 then
        ((p >>> 24) &&& 255) ||| ((p >>> 8) &&& 0xFF00) ||| ((p <<< 8) &&& 0xFF0000)
    elif fmt = 67 || fmt = 134 then
        ((p >>> 16) &&& 255) ||| (p &&& 0xFF00) ||| ((p &&& 255) <<< 16)
    else (p >>> 8) &&& 0xFFFFFF

// Linux can upload its ARGB cursor in a dumb XRGB resource. The scanout
// ignores X, but the cursor plane must preserve that byte as coverage.
let private vgCursorAlpha fmt (p: int) =
    if fmt = 1 || fmt = 2 || fmt = 67 || fmt = 134 then (p >>> 24) &&& 255
    else p &&& 255

let private vgCursorBox (s: VgState) =
    if s.CursorId = 0 then vgEmpty
    else vgIntersect (vgSize s) (vgBox (s.CursorX - s.HotX) (s.CursorY - s.HotY) s.CursorW s.CursorH)

let private vgDamage (s: VgState) (box: VgBox) =
    if not (vgIsEmpty box) then
        s.Damage <- vgUnion s.Damage box
        for i = 0 to s.Buffers.Length - 1 do
            let b = s.Buffers.[i]
            if bufRaw b.Handle <> 0 then b.Dirty <- vgUnion b.Dirty box

let private vgScanChanged (s: VgState) =
    let size = vgSize s
    s.Damage <- size
    for i = 0 to s.Buffers.Length - 1 do
        let b = s.Buffers.[i]
        if bufRaw b.Handle <> 0 then b.Dirty <- size

let private vgContains (a: VgBox) (b: VgBox) =
    a.X0 <= b.X0 && a.Y0 <= b.Y0 && a.X1 >= b.X1 && a.Y1 >= b.Y1

let private vgRowEqual (e: VgResource) (scan: VgBox) (handle: BufH) (linear: KPtr) y x0 x1 =
    let stride = (scan.X1 - scan.X0) * 4
    let src = kAdd e.Pixels (((scan.Y0 + y) * e.W + scan.X0 + x0) * 4<bytes>)
    let row = y * stride + x0 * 4
    let len = (x1 - x0) * 4
    if not (kIsNull linear) then kEq src (kAdd linear (row * 1<bytes>)) (len * 1<bytes>)
    else
        let mutable same = true
        let mutable off = 0
        while same && off < len do
            let start = row + off
            let n = min (len - off) (bufSpan (bufRaw handle) start)
            same <- kEq (kAdd src (off * 1<bytes>)) (bufAtK handle start n) (n * 1<bytes>)
            off <- off + n
        same

// Some guest stacks upload and flush the entire scanout for a tiny write.
// Compare that request against the last submitted immutable RGB buffer, not
// a partially updated reusable buffer. Narrow only when their layouts match
// and nothing has composited a cursor into the front image.
let private vgFlushDamage (s: VgState) (e: VgResource) (box: VgBox) =
    let size = vgSize s
    if s.Front < 0 || box <> size || vgContains s.Damage box || (e.Format <> 1 && e.Format <> 2) then box
    else
        let front = s.Buffers.[s.Front]
        if not (vgIsEmpty front.Cursor) then box
        else
            let handle = front.Handle
            let linear = if bufChunks (bufRaw handle) = 1 then bufAddrK handle else kptrNull
            let mutable top = box.Y0
            while top < box.Y1 && vgRowEqual e s.Scan handle linear top box.X0 box.X1 do top <- top + 1
            if top = box.Y1 then vgEmpty
            else
                let mutable bottom = box.Y1 - 1
                while bottom > top && vgRowEqual e s.Scan handle linear bottom box.X0 box.X1 do bottom <- bottom - 1
                let mutable left = box.X1
                let mutable right = box.X0
                let mutable y = top
                while y <= bottom && (left > box.X0 || right < box.X1) do
                    if not (vgRowEqual e s.Scan handle linear y box.X0 left) then
                        let mutable lo = box.X0
                        let mutable hi = left - 1
                        while lo < hi do
                            let mid = (lo + hi) / 2
                            if vgRowEqual e s.Scan handle linear y lo (mid + 1) then lo <- mid + 1 else hi <- mid
                        left <- lo
                    if not (vgRowEqual e s.Scan handle linear y right box.X1) then
                        let mutable lo = right + 1
                        let mutable hi = box.X1
                        while lo < hi do
                            let mid = (lo + hi) / 2
                            if vgRowEqual e s.Scan handle linear y mid hi then hi <- mid else lo <- mid + 1
                        right <- hi
                    y <- y + 1
                { X0 = left; Y0 = top; X1 = right; Y1 = bottom + 1 }

let private vgCopyBox (s: VgState) (p: KPtr) (handle: BufH) (box: VgBox) =
    let e = kStruct<VgResource> p
    let w = s.Scan.X1 - s.Scan.X0
    let h = bufRaw handle
    let stride = w * 4<bytes>
    let mutable y = box.Y0
    while y < box.Y1 do
        let src = kAdd e.Pixels (((s.Scan.Y0 + y) * e.W + s.Scan.X0 + box.X0) * 4<bytes>)
        let row = y * stride + box.X0 * 4<bytes>
        let len = (box.X1 - box.X0) * 4<bytes>
        let mutable off = 0<bytes>
        while off < len do
            let start = row + off
            let n = min (len - off) (bufSpan h (int start) * 1<bytes>)
            let dst = bufAtK handle (int start) (int n)
            if e.Format = 1 || e.Format = 2 then kCopy dst (kAdd src off) n
            else
                let mutable x = 0<bytes>
                while x < n do
                    kWr32 dst x (vgPixel e.Format (kRd32 src (off + x)))
                    x <- x + 4<bytes>
            off <- off + n
        y <- y + 1

let private vgBlend (src: int) (dst: int) alpha =
    let mutable p = 0
    let mutable shift = 0
    while shift < 24 do
        let sc = (src >>> shift) &&& 255
        let dc = (dst >>> shift) &&& 255
        p <- p ||| (((sc * alpha + dc * (255 - alpha)) / 255) <<< shift)
        shift <- shift + 8
    p

let private vgDrawCursor (s: VgState) (handle: BufH) (box: VgBox) =
    let w = s.Scan.X1 - s.Scan.X0
    let ox = s.CursorX - s.HotX
    let oy = s.CursorY - s.HotY
    let mutable y = box.Y0
    while y < box.Y1 do
        let mutable x = box.X0
        while x < box.X1 do
            let pixel = kRd32 s.Cursor (((y - oy) * s.CursorW + x - ox) * 4<bytes>)
            let a = (pixel >>> 24) &&& 255
            if a > 0 then
                let dst = bufAtK handle ((y * w + x) * 4) 4
                let color = if a = 255 then pixel else vgBlend pixel (kRd32 dst 0<bytes>) a
                kWr32 dst 0<bytes> color
            x <- x + 1
        y <- y + 1

let private vgReleaseBuffers (s: VgState) =
    s.Front <- -1
    for i = 0 to s.Buffers.Length - 1 do
        let b = s.Buffers.[i]
        if bufRaw b.Handle <> 0 then bufRelease (bufRaw b.Handle)
        b.Handle <- bufH 0
        b.Dirty <- vgEmpty
        b.Cursor <- vgEmpty

let private vgUpdateCursor (s: VgState) (q: KPtr) =
    let id = kRd32 q 40<bytes>
    if id = 0 then
        s.CursorId <- 0
        true
    else
        let p = vgGet s id
        if kIsNull p then false
        else
            let e = kStruct<VgResource> p
            let hx = kRd32 q 44<bytes>
            let hy = kRd32 q 48<bytes>
            if e.W > vgCursorDim || e.H > vgCursorDim || hx < 0 || hx >= e.W || hy < 0 || hy >= e.H then false
            else
                if kIsNull s.Cursor then s.Cursor <- pageAllocContiguousK vgCursorPages
                if kIsNull s.Cursor then false
                else
                    for i = 0 to e.W * e.H - 1 do
                        let at = i * 4<bytes>
                        let raw = kRd32 e.Pixels at
                        let rgb = vgPixel e.Format raw &&& 0xFFFFFF
                        kWr32 s.Cursor at (rgb ||| (vgCursorAlpha e.Format raw <<< 24))
                    s.CursorId <- id
                    s.CursorW <- e.W
                    s.CursorH <- e.H
                    s.HotX <- hx
                    s.HotY <- hy
                    true

let private vgCursorCommand (s: VgState) (q: KPtr) =
    let typ = kRd32 q 0<bytes>
    if kRd32 q 24<bytes> = 0 && (typ = 0x0300 || typ = 0x0301) then
        let x = max (-vgCursorDim) (min (vgMaxDim + vgCursorDim) (kRd32 q 28<bytes>))
        let y = max (-vgCursorDim) (min (vgMaxDim + vgCursorDim) (kRd32 q 32<bytes>))
        let old = vgCursorBox s
        if (typ = 0x0301 && (x <> s.CursorX || y <> s.CursorY)) || (typ = 0x0300 && vgUpdateCursor s q) then
            s.CursorX <- x
            s.CursorY <- y
            s.Damage <- vgUnion s.Damage (vgUnion old (vgCursorBox s))

// Retain the window through a disabled scanout. During a compositor
// resize, leave its last good image in place until the new mode arrives.
let private vgDisableScanout (s: VgState) =
    if s.ScanId <> 0 then
        s.ScanId <- 0
        s.Scan <- vgEmpty
        s.Damage <- vgBox 0 0 s.SurfaceW s.SurfaceH

let private vgSetScanout (s: VgState) (q: KPtr) =
    let id = kRd32 q 44<bytes>
    if kRd32 q 40<bytes> <> 0 then vgInvalidScanout
    elif id = 0 then
        vgDisableScanout s
        vgOk
    else
        let p = vgGet s id
        if kIsNull p then vgInvalidResource
        else
            let e = kStruct<VgResource> p
            let b = vgRect q e.W e.H
            if vgIsEmpty b then vgInvalidParam
            else
                if s.ScanId <> id || s.Scan <> b then
                    s.ScanId <- id
                    s.Scan <- b
                    if not s.AwaitSerial then
                        s.ResizeW <- 0
                        s.ResizeH <- 0
                    vgScanChanged s
                vgOk

let private vgFlush (s: VgState) (q: KPtr) =
    let id = kRd32 q 40<bytes>
    let p = vgGet s id
    if kIsNull p then vgInvalidResource
    else
        let e = kStruct<VgResource> p
        let b = vgRect q e.W e.H
        if b.X0 < 0 then vgInvalidParam
        else
            if id = s.ScanId then
                let b = vgIntersect b s.Scan
                let damage = { X0 = b.X0 - s.Scan.X0; Y0 = b.Y0 - s.Scan.Y0
                               X1 = b.X1 - s.Scan.X0; Y1 = b.Y1 - s.Scan.Y0 }
                vgDamage s (vgFlushDamage s e damage)
            vgOk

let private vgDisplayInfo (s: VgState) =
    kZero (kAdd s.Response 24<bytes>) (16 * 24<bytes>)
    kWr32 s.Response 32<bytes> s.DisplayW
    kWr32 s.Response 36<bytes> s.DisplayH
    kWr32 s.Response 40<bytes> 1

let private vgEdid (s: VgState) =
    let r = s.Response
    kZero (kAdd r 24<bytes>) (vgEdidResponse - 24<bytes>)
    kWr32 r 24<bytes> 128
    let e = kAdd r 32<bytes>
    kWr64 e 0<bytes> 0x00FFFFFFFFFFFF00L
    kWr16 e 8<bytes> 0x631A // FSC manufacturer letters, big-endian
    kWr16 e 10<bytes> 1
    kWr8 e 16<bytes> 1
    kWr8 e 17<bytes> 36 // 2026
    kWr8 e 18<bytes> 1
    kWr8 e 19<bytes> 4
    kWr8 e 20<bytes> 0x80 // digital
    kWr8 e 23<bytes> 120 // gamma 2.2
    kWr8 e 24<bytes> 2 // preferred timing is the first DTD
    kWr64 e 38<bytes> 0x0101010101010101L // no standard timings
    kWr64 e 46<bytes> 0x0101010101010101L
    let w = s.DisplayW
    let h = s.DisplayH
    let d = kAdd e 54<bytes>
    // Preferred timing: active pixels plus fixed digital blanking, nominal
    // 60 Hz. The largest modes fit the 16-bit 10 kHz pixel clock at lower Hz.
    kWr16 d 0<bytes> (min 65535 ((w + 160) * (h + 32) * 6 / 1000))
    kWr8 d 2<bytes> (w &&& 255)
    kWr8 d 3<bytes> 160
    kWr8 d 4<bytes> ((w >>> 8) <<< 4)
    kWr8 d 5<bytes> (h &&& 255)
    kWr8 d 6<bytes> 32
    kWr8 d 7<bytes> ((h >>> 8) <<< 4)
    kWr8 d 8<bytes> 48
    kWr8 d 9<bytes> 32
    kWr8 d 10<bytes> 0x35
    kWr8 d 17<bytes> 0x1A
    kWr8 e 75<bytes> 0xFC
    let _ = strCopyBytes "FSC display\n " (kAdd e 77<bytes>) 13<bytes>
    kWr8 e 93<bytes> 0x10
    kWr8 e 111<bytes> 0x10
    let mutable sum = 0
    for i = 0 to 126 do sum <- sum + kRd8 e (i * 1<bytes>)
    kWr8 e 127<bytes> ((-sum) &&& 255)

let private vgPutField (label: string) (value: int) =
    putS label
    putd value

// Ids, epochs and leases are unsigned on the wire.
let private vgPutWord (label: string) (value: uint32) =
    putS label
    putdU (int64 value)

// Bounded diagnostics of a headless device: sizes, ids and codes, never addresses
// or contents. q is the host's copy of the request.
let private vgReport (s: VgState) (q: KPtr) (len: int<bytes>) typ rc =
    if rc >= vgErr then
        if s.Rejects < vgRejectLimit then
            s.Rejects <- s.Rejects + 1
            vgPutField "[HV-VIRGL] rejected cmd=" typ
            vgPutField " rc=" rc
            nl ()
            if typ = HvGpuVirgl.VIRTIO_GPU_CMD_RESOURCE_CREATE_3D && len >= 72<bytes> && not s.CreateReported then
                s.CreateReported <- true
                vgPutField "[HV-VIRGL] create3d id=" (kRd32 q 24<bytes>)
                vgPutField " target=" (kRd32 q 28<bytes>)
                vgPutField " format=" (kRd32 q 32<bytes>)
                vgPutField " bind=" (kRd32 q 36<bytes>)
                vgPutField " width=" (kRd32 q 40<bytes>)
                vgPutField " height=" (kRd32 q 44<bytes>)
                vgPutField " depth=" (kRd32 q 48<bytes>)
                vgPutField " array=" (kRd32 q 52<bytes>)
                vgPutField " level=" (kRd32 q 56<bytes>)
                vgPutField " samples=" (kRd32 q 60<bytes>)
                vgPutField " flags=" (kRd32 q 64<bytes>)
                nl ()
    elif typ = HvGpuVirgl.VIRTIO_GPU_CMD_SUBMIT_3D && not s.SubmitReported then
        s.SubmitReported <- true
        vgPutField "[HV-VIRGL] submit bytes=" (kRd32 q 24<bytes>)
        vgPutField " ctx=" (kRd32 q 16<bytes>)
        nl ()
    elif typ = HvGpuVirgl.VIRTIO_GPU_CMD_TRANSFER_FROM_HOST_3D && not s.DownloadReported then
        s.DownloadReported <- true
        vgPutField "[HV-VIRGL] download id=" (kRd32 q 56<bytes>)
        vgPutField " width=" (kRd32 q 36<bytes>)
        vgPutField " height=" (kRd32 q 40<bytes>)
        nl ()
    elif typ = HvGpuVirgl.VIRTIO_GPU_CMD_CTX_CREATE && s.ContextReports < vgContextReportLimit then
        match vgVirgl s with
        | Some vs ->
            let guest = uint32 (kRd32 q 16<bytes>)
            let epoch, worker = HvGpuVirgl.workerIdentity vs guest
            // Zero names no live worker context.
            if epoch <> 0u && worker <> 0u then
                s.ContextReports <- s.ContextReports + 1
                vgPutWord "[HV-VIRGL] context id=" guest
                vgPutWord " epoch=" epoch
                vgPutWord " worker=" worker
                nl ()
        | None -> ()

// Commands that name a display or belong to the 2D engine alone.
let private vgIsDesktopCmd typ =
    typ = 0x0100 || typ = 0x0101 || typ = 0x0103 || typ = 0x0104 || typ = 0x0105 || typ = 0x010A

let private vgControl (s: VgState) (q: KPtr) (len: int<bytes>) =
    let r = s.Response
    let typ = kRd32 q 0<bytes>
    let headless = vgHeadless s
    // Before routing and capability queries too: a retired engine refuses them all.
    if headless then vgCheckWorker s |> ignore
    let mutable responseLen = 24<bytes>
    let result =
        if headless && vgIsDesktopCmd typ then vgErr
        elif typ = 0x0100 then
            vgDisplayInfo s
            responseLen <- 408<bytes>
            0x1101
        elif typ = 0x0101 && len >= 40<bytes> then
            match vgRoute s q typ with
            | HvGpuVirgl.VirglRoute.Route2D -> vgCreate s q
            | _ -> vgInvalidResource
        elif s.VirglEnabled && vgIsVirglCmd typ then
            let shadows =
                typ = HvGpuVirgl.VIRTIO_GPU_CMD_RESOURCE_CREATE_3D && len >= 72<bytes> &&
                (match vgRoute s q typ with
                 | HvGpuVirgl.VirglRoute.Route3D -> false
                 | _ -> true)
            if shadows then vgInvalidResource
            else
                let vrc, vlen = vgSubmitVirgl s q len
                responseLen <- vlen
                vrc
        elif (typ = 0x0102 || typ = 0x0106 || typ = 0x0107) && len >= 32<bytes> then
            match vgRoute s q typ with
            | HvGpuVirgl.VirglRoute.RouteInvalid -> vgInvalidResource
            | HvGpuVirgl.VirglRoute.Route3D ->
                let vrc, vlen = vgSubmitVirgl s q len
                responseLen <- vlen
                vrc
            | HvGpuVirgl.VirglRoute.Route2D ->
                let id = kRd32 q 24<bytes>
                let p = vgGet s id
                if typ = 0x0106 then vgAttach s q len
                elif typ = 0x0107 then
                    vgDetach s p
                    vgOk
                else
                    if id = s.CursorId then
                        let old = vgCursorBox s
                        s.CursorId <- 0
                        s.Damage <- vgUnion s.Damage old
                    if id = s.ScanId then vgDisableScanout s
                    vgUnref s p
                    vgOk
        elif typ = 0x0103 && len >= 48<bytes> then vgSetScanout s q
        elif typ = 0x0104 && len >= 48<bytes> then vgFlush s q
        elif typ = 0x0105 && len >= 56<bytes> then vgTransfer s q
        elif typ = 0x010A && len >= 32<bytes> then
            if kRd32 q 24<bytes> <> 0 then vgInvalidScanout
            else
                vgEdid s
                responseLen <- vgEdidResponse
                0x1104
        else vgErr
    // Only capability queries answer with more than a header, and they change nothing.
    let truncated = headless && responseLen > s.Capacity
    if truncated then responseLen <- 24<bytes>
    let rc = if truncated && result < vgErr then vgInvalidParam else result
    kWr32 r 0<bytes> rc
    let flags = kRd32 q 4<bytes> &&& 1
    kWr32 r 4<bytes> flags
    kWr64 r 8<bytes> (if flags = 1 then kRd64 q 8<bytes> else 0L)
    // Context id, then the ring index, which stays 0: CONTEXT_INIT is never offered.
    kWr64 r 16<bytes> (if headless && flags = 1 then int64 (kRd32 q 16<bytes>) &&& 0xFFFFFFFFL else 0L)
    if headless then vgReport s q len typ rc
    responseLen

// Read each descriptor once and snapshot the writable spans before running
// the request. SPLIT descriptors only: INDIRECT_DESC was not negotiated.
let private vgGather (s: VgState) (bq: KPtr) head (cursor: bool) =
    let num = bqNum bq
    let mutable d = head
    let mutable count = 0
    let mutable writes = 0
    let mutable readLen = 0<bytes>
    let mutable capacity = 0<bytes>
    let mutable doneChain = false
    let mutable ok = true
    while not doneChain && ok && count < num do
        let struct (valid, iova, len, flags, next) = bqDesc bq d
        if not valid || len < 0<bytes> || flags &&& ~~~3 <> 0 then ok <- false
        elif flags &&& 2 <> 0 then
            if cursor || not (bqRange bq GuestDmaDirection.GuestDmaWrite iova (int64 len * 1L<bytes>)) then ok <- false
            else
                let o = writes * 16<bytes>
                kWr64 s.WriteDesc o (int64 iova)
                kWr32 s.WriteDesc (o + 8<bytes>) (int len)
                capacity <- capacity + min len (vgMaxResponse - capacity)
                writes <- writes + 1
        elif writes > 0 || len > vgMaxRequest - readLen then ok <- false
        else
            ok <- bqCopy bq iova (kAdd s.Request readLen) len GuestDmaDirection.GuestDmaRead
            readLen <- readLen + len
        doneChain <- flags &&& 1 = 0
        d <- next
        count <- count + 1
    s.Writes <- writes
    s.Capacity <- capacity
    if ok && doneChain && (cursor || capacity >= 24<bytes>) then readLen else 0<bytes>

let private vgScatter (s: VgState) (bq: KPtr) (len: int<bytes>) =
    let mutable wrote = 0<bytes>
    let mutable i = 0
    let mutable ok = true
    while wrote < len && i < s.Writes && ok do
        let at = i * 16<bytes>
        let n = min (len - wrote) (kRd32 s.WriteDesc (at + 8<bytes>) * 1<bytes>)
        if n > 0<bytes> then
            ok <- bqCopy bq (guestIOVA (kRd64 s.WriteDesc at)) (kAdd s.Response wrote) n GuestDmaDirection.GuestDmaWrite
            if ok then wrote <- wrote + n
        i <- i + 1
    int wrote

let private vgDrain (s: VgState) (bq: KPtr) (cursor: bool) =
    bqNoNotify bq 1
    let mutable count = 0
    let mutable walked = 0
    let mutable head = bqPop bq
    while head >= 0 do
        let len = vgGather s bq head cursor
        let used =
            if cursor then
                if len >= 56<bytes> && not (vgHeadless s) then vgCursorCommand s s.Request
                0
            elif len >= 24<bytes> then
                let response = vgControl s s.Request len
                let wrote = vgScatter s bq response
                if vgHeadless s && wrote < int response then
                    // The guest unmapped part of its reply: do not leave a success there.
                    kWr32 s.Response 0<bytes> vgErr
                    vgScatter s bq 24<bytes>
                else wrote
            else 0
        if bqPush bq head used then count <- count + 1
        walked <- walked + 1
        // Recheck commands even against a perpetually replenished queue.
        head <- if walked < 16 then bqPop bq else -1
    bqNoNotify bq 0
    count

let private vgCompMsg (size: int) (header: int64) =
    let m = msgAlloc size
    if m > 0 then compMsgInit (msgPayloadK m) header |> ignore
    m

let private vgDropInput (s: VgState) =
    if s.InputMsg > 0 then msgRelease s.InputMsg
    s.InputMsg <- 0
    s.InputTo <- 0

let private vgDisconnect (s: VgState) =
    vgDropInput s
    if int64 s.Keyboard <> 0L then endpointCloseSend s.Keyboard |> ignore
    if int64 s.Tablet <> 0L then endpointCloseSend s.Tablet |> ignore
    s.Keyboard <- 0L<sendendpoint>
    s.Tablet <- 0L<sendendpoint>
    gpuClose s.Compositor
    s.Sid <- -1
    vgReleaseBuffers s


let private vgDestroy (s: VgState) =
    vgDropInput s
    if s.Sid >= 0 then
        let m = vgCompMsg COMP_EV_FOCUS_SIZE COMP_EV_FOCUS_HDR
        if m > 0 then
            let mutable e = kStruct<CompEvFocus> (msgPayloadK m)
            e.Sid <- s.Sid
            e.In <- 0
            e.Tsc <- int64 (cycles ())
            s.InputMsg <- m
            s.InputTo <- 3
        if not (gpuDestroyWindow s.Compositor s.Sid) then vgDisconnect s
    s.Sid <- -1
    s.SurfaceW <- 0
    s.SurfaceH <- 0
    s.ResizeW <- 0
    s.ResizeH <- 0
    s.Serial <- 0
    s.AwaitSerial <- false
    s.AwaitScanout <- false
    vgReleaseBuffers s

let private vgPresentDue (s: VgState) =
    not (vgIsEmpty s.Damage) && not s.AwaitSerial && not (gpuFramePending s.Compositor) &&
    (if s.ScanId = 0 then s.Sid >= 0 && not s.AwaitScanout
     else
         let size = vgSize s
         (size.X1 = s.SurfaceW && size.Y1 = s.SurfaceH) ||
         (not s.AwaitScanout && (size.X1 <> s.ResizeW || size.Y1 <> s.ResizeH)))

let private vgSurface (s: VgState) w h =
    if s.Sid < 0 then
        let flags = COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE ||| COMP_F_HIDE_POINTER
        s.Sid <- createWindow s.Compositor w h flags 0 0 false
        if not (gpuClientAvailable s.Compositor) then vgDisconnect s
        elif s.Sid >= 0 then
            s.ResizeW <- w
            s.ResizeH <- h
            s.AwaitSerial <- true
    elif w <> s.SurfaceW || h <> s.SurfaceH then
        // A refusal (e.g. fullscreen) is retried on geometry or scanout change.
        s.ResizeW <- w
        s.ResizeH <- h
        s.AwaitSerial <- resizeWindow s.Compositor s.Sid w h
        if not (gpuClientAvailable s.Compositor) then vgDisconnect s
    s.Sid >= 0 && not s.AwaitSerial && w = s.SurfaceW && h = s.SurfaceH

let private vgPresent (s: VgState) =
    if gpuClientAvailable s.Compositor && vgPresentDue s then
        let p = vgGet s s.ScanId
        let size = if s.ScanId = 0 then vgBox 0 0 s.SurfaceW s.SurfaceH else vgSize s
        let w = size.X1
        let h = size.Y1
        if vgSurface s w h then
            if s.ScanId <> 0 then s.AwaitScanout <- false
            let mutable pick = -1
            let mutable freeSlot = -1
            let mutable i = 0
            while pick < 0 && i < s.Buffers.Length do
                let handle = bufRaw s.Buffers.[i].Handle
                if handle = 0 then freeSlot <- i
                elif bufRefs handle = 1 then pick <- i
                i <- i + 1
            if pick < 0 && freeSlot >= 0 then
                let handle = bufAllocTry (w * h * 4)
                if handle > 0 then
                    pick <- freeSlot
                    s.Buffers.[pick].Handle <- bufH handle
                    s.Buffers.[pick].Dirty <- size
            if pick >= 0 then
                let b = s.Buffers.[pick]
                if kIsNull p then
                    bufFill (bufRaw b.Handle) 0 (w * h * 4) 0
                    b.Cursor <- vgEmpty
                else
                    // Repair this slot's source damage and previous cursor.
                    let cursor = vgCursorBox s
                    if not (vgIsEmpty b.Dirty) then vgCopyBox s p b.Handle b.Dirty
                    if not (vgIsEmpty b.Cursor) && not (vgContains b.Dirty b.Cursor) then
                        vgCopyBox s p b.Handle b.Cursor
                    vgDrawCursor s b.Handle cursor
                    b.Cursor <- cursor
                b.Dirty <- vgEmpty
                let d = vgIntersect size s.Damage
                if gpuQueueFrame s.Compositor s.Sid s.Serial (bufRaw b.Handle) (w * 4)
                                 d.X0 d.Y0 (d.X1 - d.X0) (d.Y1 - d.Y0) then
                    s.Front <- pick
                    s.Damage <- vgEmpty
                elif not (gpuClientAvailable s.Compositor) then vgDisconnect s

let private vgQueueInput (s: VgState) destinations m =
    s.InputMsg <- m
    s.InputTo <- destinations

// At most one retained record. Let the compositor's bounded event queue
// apply backpressure instead of losing releases or overtaking a focus change
// on either input link. VMM controls and GPU queues still run while waiting.
let private vgFlushInput (s: VgState) =
    if s.InputMsg > 0 then
        let p = msgPayloadK s.InputMsg
        let len = msgSize s.InputMsg * 1<bytes>
        let send (target: SendEndpoint) =
            let receiver = endpointReceiverForSend target
            endpointTrySendRecordTo target receiver p len <> 0
        if (s.InputTo &&& 1) <> 0 && send s.Keyboard then s.InputTo <- s.InputTo &&& ~~~1
        if (s.InputTo &&& 2) <> 0 && send s.Tablet then s.InputTo <- s.InputTo &&& ~~~2
        if s.InputTo = 0 then vgDropInput s

let private vgTabletCoord x size =
    if size <= 1 then 0
    else
        let span = (size - 1) * 256
        int (int64 (max 0 (min span x)) * 32767L / int64 span)

let private vgModeAxis n = max 64 (min (vgMaxDim - 1) n)

let private vgEvent (s: VgState) up slot acpiPower m =
    let p = msgPayloadK m
    let len = msgSize m
    // All surface events share the sid at payload offset 8.
    if len < 12 || s.Sid < 0 || kRd32 p 8<bytes> <> s.Sid then msgRelease m
    elif len = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 &&
         (kStruct<CompEvConfigure> p).Serial >= s.Serial then
        let c = kStruct<CompEvConfigure> p
        if s.SurfaceW <> c.W || s.SurfaceH <> c.H then vgReleaseBuffers s
        s.SurfaceW <- c.W
        s.SurfaceH <- c.H
        s.Serial <- c.Serial
        let size = vgSize s
        let matches = size.X1 = c.W && size.Y1 = c.H
        // If the scanout overtook our own create/resize request, negotiate
        // its latest size again rather than waiting for Linux to go back.
        let requested = s.AwaitSerial && c.W = s.ResizeW && c.H = s.ResizeH
        s.AwaitScanout <- not matches && not requested
        s.AwaitSerial <- false
        s.ResizeW <- 0
        s.ResizeH <- 0
        if matches then vgScanChanged s
        let w = vgModeAxis c.W
        let h = vgModeAxis c.H
        if s.DisplayW <> w || s.DisplayH <> h then
            s.DisplayW <- w
            s.DisplayH <- h
            vioBackendSend up slot VIO_CODE_CFG
        msgRelease m
    elif len = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then vgQueueInput s 1 m
    elif len = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then vgQueueInput s 3 m
    elif len = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
        let mutable e = kStruct<CompEvPointer> p
        e.X <- vgTabletCoord e.X s.SurfaceW
        e.Y <- vgTabletCoord e.Y s.SurfaceH
        vgQueueInput s 2 m
    elif (len = COMP_EV_BUTTON_SIZE && compMsgOk p COMP_EV_BUTTON_HDR = 1) ||
         (len = COMP_EV_AXIS_SIZE && compMsgOk p COMP_EV_AXIS_HDR = 1) then vgQueueInput s 2 m
    // Request guest shutdown, never bypass its filesystem shutdown.
    elif len = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
        if acpiPower then
            msgRelease m
            vioBackendSend up slot HVM_ACPI_POWER
        else vgQueueInput s 1 m
    else msgRelease m

let private vgReset (s: VgState) =
    for i = 0 to vgResourceCount - 1 do
        let p = vgResource s i
        if (kStruct<VgResource> p).Id <> 0 then vgUnref s p
    vgDropVirglBacking s
    kZero s.Ctrl (2 * BQ_SIZE * 1<bytes>)
    s.ScanId <- 0
    s.Scan <- vgEmpty
    s.CursorId <- 0
    vgFreePages s.Cursor vgCursorPages
    s.Cursor <- kptrNull
    s.Damage <- vgEmpty
    // A retired delegated engine stays in place and refuses every command. A
    // worker which no queue has claimed yet survives the driver's initial reset.

let private vgCloseLanes (binding: WorkerPort) =
    if int64 binding.Exports <> 0L then endpointCloseRecv binding.Exports |> ignore
    if int64 binding.Images <> 0L then endpointCloseSend binding.Images |> ignore

let private vgCloseExports (s: VgState) =
    match s.Binding with
    | Some binding when s.ExportsOpen ->
        s.ExportsOpen <- false
        vgCloseLanes binding
    | _ -> ()

// Answer the request in s.Request. The lane holds its own reference to an image it
// has accepted, so ours is dropped whatever happens. False = the reply was not sent.
let private vgAnswerExport (s: VgState) (binding: WorkerPort) (preDrained: int) =
    let q = s.Request
    let id = kRd32 q 4<bytes>
    let width = kRd32 q 8<bytes>
    let height = kRd32 q 12<bytes>
    let fourcc = uint32 (kRd32 q 16<bytes>)
    let wanted = uint32 (kRd32 q 20<bytes>)
    let minEpoch = uint32 (kRd32 q 24<bytes>)
    let minRenderSeq = uint32 (kRd32 q 28<bytes>)
    let mutable generation = 0u
    let mutable status = 0
    let mutable image = 0
    let mutable epoch = 0u
    let mutable leased = 0u
    let mutable outRenderSeq = 0u
    match vgVirgl s with
    // A generation or a cached lease is found without asking the worker.
    | Some vs when vgCheckWorker s ->
        if wanted = 0u then
            match HvGpuVirgl.exportGeneration vs (uint32 id) width height fourcc with
            | Some current when current <> 0u ->
                generation <- current
                status <- 1
            | _ -> ()
        else
            let curEpoch =
                match vs.Delegate with
                | Some d -> d.Epoch
                | None -> 0u
            let curRenderSeq = HvGpuVirgl.exportRenderSeq vs (uint32 id)
            if minEpoch <> 0u && curEpoch = minEpoch && curRenderSeq <> 0u && curRenderSeq < minRenderSeq then
                // Out-of-order commit of a swapchain buffer rendered earlier than the latest
                // already-presented frame: skip VGW_PRESENT completely (0 GPU cost, 0 backward jumps).
                generation <- wanted
                status <- 3
                epoch <- curEpoch
                outRenderSeq <- curRenderSeq
                s.StaleRenderSkips <- s.StaleRenderSkips + 1
            else
                match HvGpuVirgl.exportLease vs (uint32 id) width height fourcc wanted, s.DirectSession with
                | Some lease, Some ds when lease <> 0u && vgCheckWorker s ->
                    image <- DirectVirgl.image binding.Worker ds lease
                    if vgCheckWorker s && image > 0 && vgpuImageFits image width height then
                        generation <- wanted
                        status <- 2
                        leased <- lease
                        epoch <- curEpoch
                        outRenderSeq <- curRenderSeq
                        if preDrained > 0 then s.PreDrainHits <- s.PreDrainHits + 1
                | _ -> ()
    | _ -> ()
    let r = s.Response
    kWr32 r 0<bytes> s.ExportTransaction
    kWr32 r 4<bytes> id
    kWr32 r 8<bytes> (int generation)
    kWr32 r 12<bytes> status
    kWr32 r 16<bytes> (int epoch)
    kWr32 r 20<bytes> (int outRenderSeq)
    let grant = if status = 2 then image else 0
    let sent = endpointTrySendRecordBufTo binding.Images s.ExportPeer r vgExportReply grant = 1
    if image > 0 then bufRelease image
    if sent && status = 2 && s.ExportReports < vgExportReportLimit then
        s.ExportReports <- s.ExportReports + 1
        vgPutWord "[HV-VIRGL] export id=" (uint32 id)
        vgPutWord " generation=" generation
        vgPutField " tx=" s.ExportTransaction
        vgPutWord " epoch=" epoch
        vgPutWord " lease=" leased
        vgPutWord " rseq=" outRenderSeq
        nl ()
    sent

// length comes from the lane's event, which has consumed the record's header.
// Any violation closes both lanes and leaves the GPU running. Closing also drops
// the body, and the grant, of a record that was not read.
let private vgExportEvent (s: VgState) (length: int) (preDrained: int) =
    match s.Binding with
    | Some binding when s.ExportsOpen ->
        let peer = endpointSenderForRecv binding.Exports
        let trusted =
            length = int vgExportRequest && peer > 0 && endpointReceiverForSend binding.Images = peer &&
            (s.ExportPeer = 0 || s.ExportPeer = peer)
        let answered =
            if not trusted then false
            else
                s.ExportPeer <- peer
                let struct (status, grant) = endpointReadRecordBuf binding.Exports s.Request vgExportRequest
                if grant <> 0 then bufRelease grant
                if status <> 1 || grant <> 0 then false
                else
                    let transaction = kRd32 s.Request 0<bytes>
                    if transaction <= s.ExportTransaction then false
                    else
                        s.ExportTransaction <- transaction
                        vgAnswerExport s binding preDrained
        if not answered then vgCloseExports s
    | _ -> ()

// A worker comes with no window, mode or input rights, and with both lanes or none.
let private vgWorkerGrantOk (binding: WorkerPort) (port: GpuPort) (kbdEv: SendEndpoint) (tabEv: SendEndpoint) width height =
    let struct (send, reply, events) = gpuPortTokens port
    send = 0L && reply = 0L && events = 0L && int64 kbdEv = 0L && int64 tabEv = 0L &&
    width = 0 && height = 0 && (int64 binding.Exports = 0L) = (int64 binding.Images = 0L)

let hvGpuProc (r: int) (up: int) (slot: int) (port: GpuPort) (kbdEv: SendEndpoint) (tabEv: SendEndpoint) (width: int) (height: int) (acpiPower: bool) (worker: WorkerPort option) =
    bufCapStrict ()
    let granted =
        match worker with
        | Some binding -> vgWorkerGrantOk binding port kbdEv tabEv width height
        | None -> true
    let page = pageAllocContiguousK vgStatePages
    let stage = pageAllocContiguousK vgStagePages
    let writes = pageAllocK ()
    if not granted || kIsNull page || kIsNull stage || kIsNull writes then
        vgFreePages page vgStatePages
        vgFreePages stage vgStagePages
        vgFreePages writes 1
        match worker with
        | Some binding ->
            vgCloseLanes binding
            DirectVirgl.revoke binding.Worker
            // Rights that a headless device must not have been given.
            gpuClosePort port
            if int64 kbdEv <> 0L then endpointCloseSend kbdEv |> ignore
            if int64 tabEv <> 0L then endpointCloseSend tabEv |> ignore
        | None -> ()
        vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page (vgStatePages * 4096<bytes>)
        let bootW = vgModeAxis width
        let bootH = vgModeAxis height
        let s =
            { Resources = kAdd page (2 * BQ_SIZE * 1<bytes>); Ctrl = page; Cursorq = kAdd page (BQ_SIZE * 1<bytes>)
              Request = stage; Response = kAdd stage vgMaxRequest; WriteDesc = writes; Writes = 0; Capacity = 0<bytes>
              HostBytes = 0<bytes>; ScanId = 0; Scan = vgEmpty; Cursor = kptrNull; CursorId = 0
              CursorW = 0; CursorH = 0; CursorX = 0; CursorY = 0; HotX = 0; HotY = 0
              DisplayW = bootW; DisplayH = bootH
              Compositor = gpuOpen port; Sid = -1
              SurfaceW = 0; SurfaceH = 0; Serial = 0; ResizeW = 0; ResizeH = 0; AwaitSerial = false; AwaitScanout = false
              Keyboard = kbdEv; Tablet = tabEv; InputMsg = 0; InputTo = 0; Damage = vgEmpty; Front = -1
              Buffers = [| { Handle = bufH 0; Dirty = vgEmpty; Cursor = vgEmpty }
                           { Handle = bufH 0; Dirty = vgEmpty; Cursor = vgEmpty }
                           { Handle = bufH 0; Dirty = vgEmpty; Cursor = vgEmpty } |]
              VirglEnabled = false; Virgl = None; DirectSession = None; Binding = worker; WorkerDecided = false; WorkerRevoked = false
              ExportsOpen = (match worker with
                             | Some binding -> int64 binding.Exports <> 0L
                             | None -> false)
              ExportPeer = 0; ExportTransaction = 0; Rejects = 0; CreateReported = false
              SubmitReported = false; DownloadReported = false; ExportReports = 0; ContextReports = 0
              StaleRenderSkips = 0; PreDrainHits = 0 }
        let connected =
            match worker with
            | Some binding -> DirectVirgl.ready binding.Worker
            | None -> gpuClientAvailable s.Compositor
        if connected then vioBackendSend up slot VIO_CODE_READY
        elif worker.IsSome then putS "[HV] guest direct VirGL unavailable\n"
        else putS "[HV] guest compositor connection failed\n"
        let down = Recv r
        let mutable compositor = false
        let source =
            if worker.IsSome then down
            else Choose (down, Wrap(gpuFrameEvents s.Compositor, fun x -> compositor <- true; x))
        let mutable exported = false
        let exports =
            match worker with
            | Some binding when s.ExportsOpen ->
                Wrap(endpointRecvEvent binding.Exports, fun x -> exported <- true; x)
            | _ -> Never
        let mutable ctrl = false
        let mutable cursor = false
        let mutable paused = 0
        let mutable running = connected
        let mutable resources = Never
        while running do
            compositor <- false
            exported <- false
            let online = gpuClientAvailable s.Compositor
            let mutable events = if online && s.InputMsg = 0 then source else down
            if paused = 0 && s.ExportsOpen then events <- Choose(events, exports)
            if paused = 0 && s.InputMsg > 0 then
                let words = 1 + msgSize s.InputMsg / 4
                let ready tx = Wrap(EndpointWritable(tx, words), fun _ -> 0)
                if s.InputTo &&& 1 <> 0 then events <- Choose(events, ready s.Keyboard)
                if s.InputTo &&& 2 <> 0 then events <- Choose(events, ready s.Tablet)
            let x =
                if paused <> 0 then syncUntil down deadlineNever
                elif ctrl || cursor then trySync events
                elif online && vgPresentDue s then syncUntil (Choose(events, resources)) deadlineNever
                else syncUntil events deadlineNever
            if compositor then
                if x > 0 then
                    let m = gpuClientReadEvent s.Compositor x
                    if m > 0 then vgEvent s up slot acpiPower m
                elif x <> GPU_FRAME_RELEASED then vgDisconnect s
            elif exported then
                let mutable preDrained = 0
                if bqReady s.Ctrl = 1 && bqHasWork s.Ctrl = 1 then
                    let mutable usedPre = 0
                    let mutable rounds = 0
                    while rounds < 16 && bqHasWork s.Ctrl = 1 do
                        let n = vgDrain s s.Ctrl false
                        if n > 0 then
                            preDrained <- preDrained + n
                            usedPre <- 1
                        else
                            rounds <- 16
                        rounds <- rounds + 1
                    ctrl <- bqHasWork s.Ctrl = 1
                    if usedPre <> 0 then vioBackendQueuesUsed up slot usedPre
                vgExportEvent s x preDrained
            else
                let m = hvRingUnpack x
                if m <> 0 then
                    if msgSize m = VIO_SETUP_SIZE then
                        let payload = msgPayloadK m
                        let q = kRd64 payload 0<bytes>
                        let n = kRd64 payload 8<bytes>
                        if n > 0L && n <= int64 vgQueueMax then
                            if q = 0L then
                                // Backing exists only under a live queue, and the
                                // first setup must not retire a delegated engine.
                                if bqNum s.Ctrl <> 0 then vgDropVirglBacking s
                                bqSetup s.Ctrl m
                                vgAdmitWorker s m
                            elif q = 1L then bqSetup s.Cursorq m
                    msgRelease m
                elif vioIsPauseControl x then paused <- vioBackendPause up slot paused x
                elif x &&& 0xF000 = VIO_CODE_RESET then
                    ctrl <- false
                    cursor <- false
                    vgReset s
                    vgDestroy s
                    // The window is gone; its last resize is not the next
                    // driver's preferred mode or EDID.
                    s.DisplayW <- bootW
                    s.DisplayH <- bootH
                    paused <- paused &&& ~~~VIO_PAUSE_VM
                    vioBackendSend up slot VIO_CODE_RESET_DONE
                elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
                elif x &&& 0xF000 = VIO_CODE_DISABLE then
                    let q = x &&& 0xFF
                    if q = 0 then
                        ctrl <- false
                        vgDropVirglBacking s
                        kZero s.Ctrl (BQ_SIZE * 1<bytes>)
                    elif q = 1 then
                        cursor <- false
                        kZero s.Cursorq (BQ_SIZE * 1<bytes>)
                    vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
                elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                    if x &&& 0xFF = 0 then ctrl <- true
                    elif x &&& 0xFF = 1 then cursor <- true
            if running && paused = 0 then
                vgFlushInput s
                let mutable used = 0
                if ctrl then
                    if vgDrain s s.Ctrl false > 0 then used <- 1
                    ctrl <- bqHasWork s.Ctrl = 1
                if cursor then
                    if vgDrain s s.Cursorq true > 0 then used <- used ||| 2
                    cursor <- bqHasWork s.Cursorq = 1
                vioBackendQueuesUsed up slot used
                if gpuClientAvailable s.Compositor && vgPresentDue s then
                    let buffers = bufGeneration ()
                    let messages = msgGeneration ()
                    vgPresent s
                    if vgPresentDue s then resources <- Choose(BuffersChanged buffers, MessagesChanged messages)
                if ctrl || cursor then yield_ ()
        vgCloseExports s
        vgDisconnect s
        vgReset s
        // Not yet revoked if no driver ever claimed it.
        vgRevokeWorker s
        vgFreePages writes 1
        vgFreePages stage vgStagePages
        vgFreePages page vgStatePages
        vioBackendSend up slot (if connected then VIO_CODE_GONE else VIO_CODE_FAILED)

// ============================================================================
// Wave M6 Crostini VirtIO 1.2 PCI GPU Backend (`hvGpuVenusProc`):
//   - `CONTEXT_INIT` + `RESOURCE_BLOB` mapped over 64-bit PCI SHM BAR4/5
//   - Venus (`capset=4`) executed live in-process via shared-.text `Rbt.Gpu`
//     `VenusHost` (0 proxy workers, 0 VirGL submits!)
//   - `cross-domain` (`capset=5`) -> `WaylandAdapter` -> `SurfaceCap` ->
//     `gpu_comp.fs` zero-copy `HostBufBacking` presentation (`pixel_copies=0`)!
//   - VirGL (`capset=2`) disabled by default on `GpuCap`, opt-in compat only!
// ============================================================================

type HvVenusGpuSpec = {
    Port: GpuPort
    Vendor: int
    NptRoot: PAddr
    AllowVirglCompat: bool
    CompartmentBadge: string
}

type private VenusWindowSlot = {
    SurfaceId: int64
    mutable CompSid: int
    mutable SurfaceW: int
    mutable SurfaceH: int
    mutable Serial: int
    mutable Title: string
    mutable PendingFrame: CompositorCap.CommittedSurfaceFrame option
}

let private venusDrainCtrlQueue (bq: KPtr) (gpuState: HvGpuVenus.VirtioGpuState) (shmWin: HvCaps.ShmWindowCap) : int =
    let mutable handled = 0
    while bqReady bq = 1 && handled < 64 do
        let head = bqPop bq
        if head < 0 then
            handled <- 64
        else
            // Walk descriptor chain to collect readable request bytes and writable reply descriptors.
            let qNum = bqNum bq
            let mutable cur = head
            let mutable hops = 0
            let mutable reqTotal = 0
            let mutable more = true
            let mutable valid = true
            let readAddrs = ResizeArray<int64 * int>()
            let writeAddrs = ResizeArray<int64 * int>()
            while more && valid && hops < qNum do
                let struct (ok, iova, dLenRaw, dFlags, dNext) = bqDesc bq cur
                if not ok then valid <- false
                else
                    let dLen = int dLenRaw
                    let dAddr = int64 iova
                    if dLen > 0 then
                        if (dFlags &&& 2) = 0 then
                            readAddrs.Add (dAddr, dLen)
                            reqTotal <- reqTotal + dLen
                        else
                            writeAddrs.Add (dAddr, dLen)
                    hops <- hops + 1
                    if (dFlags &&& 1) <> 0 then cur <- dNext else more <- false
            let mutable writtenTotal = 0
            if valid && reqTotal >= 24 && reqTotal <= 4 * 1024 * 1024 then
                let reqBytes = Array.zeroCreate<byte> reqTotal
                let mutable off = 0
                let mutable readOk = true
                let mutable i = 0
                while i < readAddrs.Count && readOk do
                    let (addr, len) = readAddrs.[i]
                    let ok =
                        bqTransferArray bq GuestDmaDirection.GuestDmaRead reqBytes (fun visit ->
                            visit addr off len)
                    if ok then off <- off + len else readOk <- false
                    i <- i + 1
                if readOk then
                    let respBytes = HvGpuVenus.processControlCommand gpuState reqBytes (Some shmWin)
                    let mutable wOff = 0
                    let mutable j = 0
                    let mutable writeOk = true
                    while j < writeAddrs.Count && wOff < respBytes.Length && writeOk do
                        let (addr, len) = writeAddrs.[j]
                        let chunk = min len (respBytes.Length - wOff)
                        let ok =
                            bqTransferArray bq GuestDmaDirection.GuestDmaWrite respBytes (fun visit ->
                                visit addr wOff chunk)
                        if ok then wOff <- wOff + chunk else writeOk <- false
                        j <- j + 1
                    writtenTotal <- wOff
            bqPush bq head writtenTotal |> ignore
            handled <- handled + 1
    handled

let private venusDrainCursorQueue (bq: KPtr) : int =
    let mutable handled = 0
    while bqReady bq = 1 && handled < 64 do
        let head = bqPop bq
        if head < 0 then handled <- 64
        else
            bqPush bq head 0 |> ignore
            handled <- handled + 1
    handled

/// Ring-0 VirtIO 1.2 PCI GPU worker for Wave M6 Crostini / Linux / Waydroid
/// compartments (`CONTEXT_INIT` + `RESOURCE_BLOB` + Venus `capset=4` +
/// `cross-domain` `capset=5` -> zero-copy `gpu_comp.fs`).
let hvGpuVenusProc (r: int) (up: int) (slot: int) (spec: HvVenusGpuSpec) =
    bufCapStrict ()
    let qPage = pageAllocK ()
    if kIsNull qPage then
        gpuClosePort spec.Port
        vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero qPage pageBytes
        let ctrlQ = qPage
        let cursorQ = kAdd qPage (BQ_SIZE * 1<bytes>)
        let compClient = gpuOpen spec.Port
        let hasDesktop = gpuClientAvailable compClient
        let windows = ResizeArray<VenusWindowSlot>()
        let mutable zeroCopyFrames = 0L
        let mutable pixelCopies = 0L
        let mutable reportedZeroCopy = false

        let findWinBySurf (sid: int64) : VenusWindowSlot option =
            let mutable found = None
            let mutable i = 0
            while i < windows.Count && found.IsNone do
                if windows.[i].SurfaceId = sid then found <- Some windows.[i]
                i <- i + 1
            found

        let findWinByCompSid (compSid: int) : VenusWindowSlot option =
            let mutable found = None
            let mutable i = 0
            while i < windows.Count && found.IsNone do
                if windows.[i].CompSid = compSid then found <- Some windows.[i]
                i <- i + 1
            found

        let tryPresentWindow (win: VenusWindowSlot) =
            if hasDesktop && gpuClientAvailable compClient && win.CompSid >= 0 && not (gpuFramePending compClient) then
                match win.PendingFrame with
                | Some frame when win.Serial >= 0 && win.SurfaceW = frame.Width && win.SurfaceH = frame.Height ->
                    match MemRegionCap.tryGetHostBufHandle frame.Buffer with
                    | Some bufHandle ->
                        let dx = frame.Damage.X
                        let dy = frame.Damage.Y
                        let dw = if frame.Damage.W > 0 then frame.Damage.W else frame.Width
                        let dh = if frame.Damage.H > 0 then frame.Damage.H else frame.Height
                        if gpuQueueFrame compClient win.CompSid win.Serial bufHandle frame.Stride dx dy dw dh then
                            win.PendingFrame <- None
                            MemRegionCap.release frame.Buffer
                            zeroCopyFrames <- zeroCopyFrames + 1L
                            if not reportedZeroCopy then
                                reportedZeroCopy <- true
                                putS "[HV-VENUS-CROSS] zero-copy frame presented to gpu_comp.fs sid="
                                putd win.CompSid
                                putS " "
                                putd frame.Width
                                putS "x"
                                putd frame.Height
                                putS " bufH="
                                putd bufHandle
                                putS " pixel_copies=0 badge="
                                putS spec.CompartmentBadge
                                putS " title="
                                putS win.Title
                                nl ()
                    | None ->
                        win.PendingFrame <- None
                        MemRegionCap.release frame.Buffer
                | _ -> ()

        let onSurfaceCommit (frame: CompositorCap.CommittedSurfaceFrame) : unit =
            if hasDesktop && gpuClientAvailable compClient then
                // Retain a zero-copy read-only reference for pending presentation.
                match MemRegionCap.attenuateRights frame.Buffer MemRegionCap.rightsReadOnly with
                | MemRegionCap.MemResult.Err _ -> ()
                | MemRegionCap.MemResult.Ok held ->
                    let heldFrame = { frame with Buffer = held }
                    let win =
                        match findWinBySurf frame.SurfaceId with
                        | Some existing -> existing
                        | None ->
                            let title =
                                if frame.Meta.Title.Length > 0 then frame.Meta.Title
                                else "Linux Venus 3D"
                            // Opaque + decorated (no COMP_F_RESIZABLE so Prism opens at exact
                            // guest buffer geometry for immediate 0-copy presentation).
                            // Prefer WindowFactory (`Create`) for multi-window rootless sessions,
                            // falling back to single-window `createWindow` when attenuated.
                            let flags = COMP_F_OPAQUE ||| COMP_F_DECORATED
                            let fx = 360 + (windows.Count * 32)
                            let fy = 180 + (windows.Count * 28)
                            let factorySid = (windowFactory compClient).Create(frame.Width, frame.Height, flags, fx, fy)
                            let compSid =
                                if factorySid >= 0 then factorySid
                                else createWindow compClient frame.Width frame.Height flags 0 0 false
                            if compSid >= 0 then
                                let tlen = min 40 title.Length
                                titleWindow compClient compSid tlen (fun i -> int title.[i]) |> ignore
                            else
                                putS "[HV-VENUS-CROSS] WARN window create failed\n"
                            let created : VenusWindowSlot = {
                                SurfaceId = frame.SurfaceId
                                CompSid = compSid
                                SurfaceW = 0
                                SurfaceH = 0
                                Serial = -1
                                Title = title
                                PendingFrame = None
                            }
                            windows.Add created
                            created
                    match win.PendingFrame with
                    | Some oldF -> MemRegionCap.release oldF.Buffer
                    | None -> ()
                    win.PendingFrame <- Some heldFrame
                    if frame.Meta.Title.Length > 0 && frame.Meta.Title <> win.Title && win.CompSid >= 0 then
                        win.Title <- frame.Meta.Title
                        let tlen = min 40 win.Title.Length
                        titleWindow compClient win.CompSid tlen (fun i -> int win.Title.[i]) |> ignore
                    tryPresentWindow win

        let onSurfaceClosed (sid: int64) : unit =
            let mutable idx = -1
            let mutable i = 0
            while i < windows.Count && idx < 0 do
                if windows.[i].SurfaceId = sid then idx <- i
                i <- i + 1
            if idx >= 0 then
                let win = windows.[idx]
                match win.PendingFrame with
                | Some f ->
                    win.PendingFrame <- None
                    MemRegionCap.release f.Buffer
                | None -> ()
                if win.CompSid >= 0 && gpuClientAvailable compClient then
                    gpuDestroyWindow compClient win.CompSid |> ignore
                windows.RemoveAt idx

        let budgetRes = MemRegionCap.createKernelBufBudget 0L (64L * 1024L * 1024L)
        let shmRes =
            HvCaps.createKernelShmWindow spec.Vendor spec.NptRoot 4
                (guestPA HvGpuVenus.HV_GPU_SHM_GPA) (HvGpuVenus.HV_GPU_SHM_BYTES * 1L<bytes>)
        let compPolicy : CompositorCap.CompositorPolicy = {
            MaxSurfaces = 16
            MaxPixels = 4096L * 4096L
            ForcedBadge = Some spec.CompartmentBadge
            AllowOverlays = false
        }
        let compRes = CompositorCap.createRootCompositor compPolicy onSurfaceCommit onSurfaceClosed
        let venusOpt = DirectVirgl.createVenusSubmitHook ()
        let venusHookOpt = Option.map fst venusOpt
        let venusClose = match venusOpt with Some (_, fn) -> fn | None -> ignore
        let capMask =
            if spec.AllowVirglCompat then HvGpuVenus.capsetsAll
            else HvGpuVenus.capsetsVenusAndCrossOnly

        match budgetRes, shmRes, compRes with
        | MemRegionCap.MemResult.Ok budget, HvCaps.Ok shmWin, CompositorCap.Ok compCap ->
            match HvGpuVenus.createGpuCap budget capMask 128 32 with
            | HvCaps.Err _ ->
                venusClose ()
                CompositorCap.revokeCompositor compCap
                HvCaps.shmRevoke shmWin
                MemRegionCap.revokeBudget budget
                gpuClose compClient
                pageFreeK qPage
                vioBackendSend up slot VIO_CODE_FAILED
            | HvCaps.Ok gpuCap ->
                match HvGpuVenus.createGpuState gpuCap (Some compCap) None venusHookOpt with
                | HvCaps.Err _ ->
                    HvGpuVenus.revokeGpuCap gpuCap
                    venusClose ()
                    CompositorCap.revokeCompositor compCap
                    HvCaps.shmRevoke shmWin
                    MemRegionCap.revokeBudget budget
                    gpuClose compClient
                    pageFreeK qPage
                    vioBackendSend up slot VIO_CODE_FAILED
                | HvCaps.Ok gpuState ->
                    gpuState.ActiveShmWindow <- Some shmWin
                    putS "[HV-VENUS] PCI virtio-gpu ready (Venus capset=4 + cross-domain capset=5, virgl_compat="
                    putd (if spec.AllowVirglCompat then 1 else 0)
                    putS ", shm=0xD4000000 32MiB, badge="
                    putS spec.CompartmentBadge
                    putS ")\n"
                    vioBackendSend up slot VIO_CODE_READY

                    let down = Recv r
                    let mutable compositorEvt = false
                    let source =
                        if hasDesktop then Choose (down, Wrap(gpuFrameEvents compClient, fun x -> compositorEvt <- true; x))
                        else down
                    let mutable ctrl = false
                    let mutable cursor = false
                    let mutable paused = 0
                    let mutable running = true

                    while running do
                        compositorEvt <- false
                        let events = if hasDesktop && gpuClientAvailable compClient then source else down
                        let x =
                            if paused <> 0 then syncUntil down deadlineNever
                            elif ctrl || cursor then trySync events
                            else syncUntil events deadlineNever
                        if compositorEvt then
                            if x > 0 then
                                let m = gpuClientReadEvent compClient x
                                if m > 0 then
                                    let len = msgSize m
                                    let hdrLo = int (COMP_EV_CONFIGURE_HDR &&& 0xFFFFFFFFL)
                                    let hdrHi = int (COMP_EV_CONFIGURE_HDR >>> 32)
                                    if len = COMP_EV_CONFIGURE_SIZE && msgReadI32 m 0 = hdrLo && msgReadI32 m 4 = hdrHi then
                                        let sid = msgReadI32 m 8
                                        let cw = msgReadI32 m 12
                                        let ch = msgReadI32 m 24
                                        let cser = msgReadI32 m 28
                                        match findWinByCompSid sid with
                                        | Some win ->
                                            win.SurfaceW <- cw
                                            win.SurfaceH <- ch
                                            win.Serial <- cser
                                            tryPresentWindow win
                                        | None -> ()
                                    msgRelease m
                            elif x = GPU_FRAME_RELEASED then
                                let mutable wi = 0
                                while wi < windows.Count do
                                    tryPresentWindow windows.[wi]
                                    wi <- wi + 1
                            else
                                gpuClose compClient
                        else
                            let m = hvRingUnpack x
                            if m <> 0 then
                                if msgSize m = VIO_SETUP_SIZE then
                                    let q = msgReadI64 m 0
                                    let n = msgReadI64 m 8
                                    if n > 0 && n <= vgQueueMax then
                                        if q = 0 then bqSetup ctrlQ m
                                        elif q = 1 then bqSetup cursorQ m
                                msgRelease m
                            elif vioIsPauseControl x then paused <- vioBackendPause up slot paused x
                            elif x &&& 0xF000 = VIO_CODE_RESET then
                                ctrl <- false
                                cursor <- false
                                HvGpuVenus.resetGpuState gpuState
                                kZero ctrlQ (2 * BQ_SIZE * 1<bytes>)
                                paused <- paused &&& ~~~VIO_PAUSE_VM
                                vioBackendSend up slot VIO_CODE_RESET_DONE
                            elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then running <- false
                            elif x &&& 0xF000 = VIO_CODE_DISABLE then
                                let q = x &&& 0xFF
                                if q = 0 then
                                    ctrl <- false
                                    kZero ctrlQ (BQ_SIZE * 1<bytes>)
                                elif q = 1 then
                                    cursor <- false
                                    kZero cursorQ (BQ_SIZE * 1<bytes>)
                                vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
                            elif x &&& 0xF000 = VIO_CODE_NOTIFY then
                                if x &&& 0xFF = 0 then ctrl <- true
                                elif x &&& 0xFF = 1 then cursor <- true

                        if running && paused = 0 then
                            let mutable used = 0
                            if ctrl then
                                if venusDrainCtrlQueue ctrlQ gpuState shmWin > 0 then used <- used ||| 1
                                ctrl <- bqHasWork ctrlQ = 1
                            if cursor then
                                if venusDrainCursorQueue cursorQ > 0 then used <- used ||| 2
                                cursor <- bqHasWork cursorQ = 1
                            vioBackendQueuesUsed up slot used
                            if ctrl || cursor then yield_ ()

                    let mutable wi = windows.Count - 1
                    while wi >= 0 do
                        match windows.[wi].PendingFrame with
                        | Some f ->
                            windows.[wi].PendingFrame <- None
                            MemRegionCap.release f.Buffer
                        | None -> ()
                        if windows.[wi].CompSid >= 0 && gpuClientAvailable compClient then
                            gpuDestroyWindow compClient windows.[wi].CompSid |> ignore
                        wi <- wi - 1
                    windows.Clear ()
                    HvGpuVenus.revokeGpuCap gpuCap
                    CompositorCap.revokeCompositor compCap
                    HvCaps.shmRevoke shmWin
                    venusClose ()
                    putS "[HV-VENUS] telemetry: venus_submits="; putd (int gpuState.VenusSubmits)
                    putS " virgl_submits="; putd (int gpuState.VirglSubmits)
                    putS " cross_submits="; putd (int gpuState.CrossDomainSubmits)
                    putS " zero_copy_frames="; putd (int zeroCopyFrames)
                    putS " pixel_copies="; putd (int pixelCopies)
                    putS " blobs_created="; putd (int gpuState.BlobsCreated)
                    putS " blobs_mapped="; putd (int gpuState.BlobsMapped)
                    putS " blobs_unmapped="; putd (int gpuState.BlobsUnmapped)
                    putS " blobs_active="; putd gpuState.Blobs.Count
                    putS " budget_bytes="; putd (int budget.CurrentBytes)
                    putS " virgl_rejected="; putd (int gpuState.VirglRejections)
                    nl ()
                    MemRegionCap.revokeBudget budget
                    gpuClose compClient
                    pageFreeK qPage
                    vioBackendSend up slot VIO_CODE_GONE
        | _ ->
            venusClose ()
            gpuClose compClient
            pageFreeK qPage
            vioBackendSend up slot VIO_CODE_FAILED
