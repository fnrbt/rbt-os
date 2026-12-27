[<AutoOpen>]
module GpuVirtio

// Capsets are not ordered. Venus uses capset version zero, unlike VirGL.
// Keep GET_CAPSET inside the dedicated 4 KiB response page.
let vgpuCapsetVersion features id maxVersion size =
    if features &&& 1 = 0 || maxVersion < 0 || size <= 0 || size > 4096 - 24 then -1
    elif id = 1 && maxVersion >= 1 then 1
    elif id = 2 && maxVersion >= 1 && features &&& 16 <> 0 then min 2 maxVersion
    elif id = 4 && features &&& 24 = 24 && size >= 20 then 0
    else -1

let vgpuShmWindowValid (barSize: int64) (offset: int64) (length: int64) =
    offset >= 0L && offset &&& 4095L = 0L && length >= 4096L &&
    length <= barSize && offset <= barSize - length

// Venus wire format 1: vkSetReplyCommandStreamMESA followed by
// vkEnumerateInstanceVersion with GENERATE_REPLY. Simple pointers and
// size_t are 64-bit on the wire, with no alignment padding between fields.
let vgpuVenusVersionWords resource =
    [| 178; 0; 1; 0; resource; 0; 0; 4096; 0
       137; 1; 1; 0 |]

let vgpuVenusReply command result presentLo presentHi version =
    if command = 137 && result = 0 && presentLo = 1 && presentHi = 0 &&
       version >= 0x400000 && version < 0x20000000 then version
    else 0

#if !HOST_TEST
open Rbt.Renderer.Virgl

// ============================================================================
// Virtio-GPU backend — extracted from gpu.fs
// ============================================================================

// Capability BARs may be above 4 GiB. Keep MMIO, CPU and DMA addresses distinct.
let mutable private vgpuCommon : MmioBase = mmioOf 0L
let mutable private vgpuDevice : MmioBase = mmioOf 0L
let mutable private vgpuNotify : MmioBase = mmioOf 0L
let mutable private vgpuNotifyMul = 0
let private vgpuQI = 4
let private vgpuCmdBufPages = 18<pages>   // 64 KiB request buffer + 4 KiB dedicated response page + 4 KiB lock page
let private vgpuCmdRespOff = 65536<bytes>
let private vgpuLockOff = 69632<bytes>
let mutable private vgpuCmdBuf : KPtr = kptrNull
let mutable private vgpuControlLive = false
let mutable private vgpuVirgl = false
let mutable private vgpuVirglInit = 0
let mutable private vgpuVenusVersion = 0
// A successful version query is not a Vulkan queue or an ICD.
let vgpuVenusInstanceVersion () = if vgpuControlLive then vgpuVenusVersion else 0
let vgpuUsesVirgl () = vgpuVirgl
let mutable private vgpuFenceId = 0L
let mutable private vgpuPitch = 0<bytes>
let mutable private vgpuResource = 1
let mutable private vgpuSpare = 2
let mutable private vgpuBacking = kptrNull
let mutable private vgpuWake = 0<irqwait>
let mutable private vgpuCommandWake = 0<irqwait>
let mutable private vgpuResume = 0
let mutable private vgpuDisplayPid = 0
let mutable private vgpuHead = -1
let mutable private vgpuTail = -1
let mutable private vgpuExpires = deadlineNever
let mutable private vgpuPresenting = false
let mutable private vgpuDue = deadlineNever
let mutable private vgpuIndex = 0
let mutable private vgpuFlushing = false
let mutable private vgpuRetries = 0
let mutable private vgpuAsync = false
let mutable private vgpuBlocked = false

// The GPU proc owns the queue. Keep the immutable batch and the next batch
// in the unused part of the lock page, outside both DMA descriptors.
let private vgpuActive () = kAdd vgpuCmdBuf (vgpuLockOff + 64<bytes>)
let private vgpuPending () = kAdd (vgpuActive ()) gpuRegionBytes

// Explicit VirGL/PalHost clients can enter from another proc. Never hold a
// spinlock across a frame copy, DMA wait or yield, and never make the display
// event loop wait for the control client. Only synchronous callers queue here.
let private vgpuTryLock () =
    not (kIsNull vgpuCmdBuf) && kXchg64 vgpuCmdBuf vgpuLockOff 1L = 0L

// Sample before trying the lock. Publish the new generation only after
// releasing the command page, serializing with the next owner and armers.
let private vgpuLockWatch () = kAdd vgpuCmdBuf (vgpuLockOff + 8<bytes>)

let private vgpuLock () =
    if not (kIsNull vgpuCmdBuf) then
        let watch = vgpuLockWatch ()
        let mutable epoch = kRd64 watch 8<bytes>
        while not (vgpuTryLock ()) do
            syncUntil (WatchChanged(watch, epoch)) deadlineNever |> ignore
            epoch <- kRd64 watch 8<bytes>

let private vgpuUnlock () =
    if not (kIsNull vgpuCmdBuf) then
        let watch = vgpuLockWatch ()
        spinLockK watch
        kXchg64 vgpuCmdBuf vgpuLockOff 0L |> ignore
        kWr64 watch 8<bytes> (kRd64 watch 8<bytes> + 1L)
        spinUnlockK watch
        rtWatchWake watch
        // A synchronous client may have consumed a presentation completion,
        // or held the page while a resize/damage enqueue was blocked.
        if vgpuAsync && getMyPid () <> vgpuDisplayPid then
            ringTryWriteSerialized vgpuResume 1 |> ignore

let vgpuIsVirglReady () = vgpuControlLive && vgpuVirgl

let private vgpuOk = 0x1100                 // RESP_OK_NODATA
let private vgpuDisplayInfo = 0x1101        // RESP_OK_DISPLAY_INFO
let private vgpuOutOfMemory = 0x1201        // RESP_ERR_OUT_OF_MEMORY
let private vgpuEventDisplay = 1           // VIRTIO_GPU_EVENT_DISPLAY
let private vgpuDefaultW = 1024
let private vgpuDefaultH = 768

let private vgpuWriteHdr (buf: KPtr) (cmdType: int) =
    kWr32 buf 0<bytes> cmdType
    kWr32 buf 4<bytes> 0
    kWr64 buf 8<bytes> 0L
    kWr32 buf 16<bytes> 0
    kWr32 buf 20<bytes> 0

// A used descriptor by itself only returns the command buffers. Ask for
// execution completion before reusing the resource's backing. VirGL's
// context-zero fence cookie is 32-bit even though VirtIO's field is 64-bit.
let private vgpuFence () =
    vgpuFenceId <- if vgpuFenceId = 0xffffffffL then 1L else vgpuFenceId + 1L
    kWr32 vgpuCmdBuf 4<bytes> 1
    kWr64 vgpuCmdBuf 8<bytes> vgpuFenceId

let private vgpuPublish (reqLen: int<bytes>) (respLen: int<bytes>) =
    if not vgpuControlLive || vgpuHead >= 0 || reqLen <= 0<bytes> || reqLen > vgpuCmdRespOff ||
       respLen < 24<bytes> || respLen > 4096<bytes> then false
    else
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    // Dedicated response page keeps multi-page SUBMIT_3D streams strictly disjoint.
    let respAddr = kAdd vgpuCmdBuf vgpuCmdRespOff
    let d0 = vqAllocDescQ qi
    if d0 < 0 then false
    else
    let d1 = vqAllocDescQ qi
    if d1 < 0 then
        vqFreeDescQ qi d0
        false
    else
    kWr32 respAddr 0<bytes> 0
    vqSetDescChainD qi d0 (dmaOfKva reqAddr) reqLen 0 d1
    vqSetDescD qi d1 (dmaOfKva respAddr) respLen 2
    vgpuHead <- d0
    vgpuTail <- d1
    vqPushAvail qi d0
    vqNotifyModernM vgpuCommon vgpuNotify vgpuNotifyMul 0
    true

let private vgpuPost reqLen respLen =
    if not (vgpuPublish reqLen respLen) then false
    else
        vgpuExpires <- deadlineInMs 2000L<ms>
        true

// Don't recycle a descriptor on timeout or on a mismatched completion.
let private vgpuFinish (respLen: int<bytes>) =
    let qi = vgpuQI
    let respAddr = kAdd vgpuCmdBuf vgpuCmdRespOff
    if vqPollUsed qi <> vgpuHead then
        // Until reset the device may still own both descriptors and buffers.
        putS "[GPU-V] control timeout or unexpected descriptor, command="
        putx32 (kRd32 vgpuCmdBuf 0<bytes>)
        nl ()
        vgpuControlLive <- false
        0
    else
        vqFreeDescQ qi vgpuTail
        vqFreeDescQ qi vgpuHead
        vgpuHead <- -1
        let len = vqUsedLenQ qi * 1<bytes>
        if len <> respLen then
            putS "[GPU-V] response length="
            putd (int len)
            putS " status="
            putx32 (kRd32 respAddr 0<bytes>)
            nl ()
        if len >= 24<bytes> && len <= respLen then
            let status = kRd32 respAddr 0<bytes>
            // Successful replies must include the requested payload; errors
            // only return a header.
            let fenced =
                kRd32 vgpuCmdBuf 4<bytes> &&& 1 = 0 ||
                (kRd32 respAddr 4<bytes> &&& 1 = 1 && kRd64 respAddr 8<bytes> = vgpuFenceId &&
                 kRd32 respAddr 16<bytes> = kRd32 vgpuCmdBuf 16<bytes>)
            if (status >= 0x1200 && status <= 0x1205 && len = 24<bytes>) ||
               (status >= vgpuOk && status < 0x1200 && len = respLen && fenced) then status
            else
                vgpuControlLive <- false
                0
        else
            vgpuControlLive <- false
            0

// -1 means the descriptor is still owned by the device.
let private vgpuPoll respLen =
    if vqUsedPending vgpuQI = 0 && not (deadlinePassed vgpuExpires) then -1
    else vgpuFinish respLen

// Initial discovery may precede interrupt installation.
let private vgpuWaitBoot respLen =
    let mutable status = vgpuPoll respLen
    while status < 0 do
        cpuPause ()
        status <- vgpuPoll respLen
    status

let private vgpuWait respLen =
    if vgpuCommandWake = 0<irqwait> || getMyPid () = 0 then vgpuWaitBoot respLen
    else
        let mutable status = vgpuPoll respLen
        while status < 0 do
            syncUntil (WaitIrq vgpuCommandWake) vgpuExpires |> ignore
            status <- vgpuPoll respLen
        status

let private vgpuCmd reqLen respLen =
    if vgpuPost reqLen respLen then vgpuWait respLen else 0

let private vgpuWriteTransfer (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0105
    vgpuFence ()
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    // offset: where the rect starts in the backing (QEMU copies row r from
    // offset + r * stride, so 0 would send the top-left rows for any y/x)
    let offset = int64 y * bytesI64 vgpuPitch + int64 x * 4L<bytes>
    kWr64 cmd 40<bytes> (int64 offset)
    kWr32 cmd 48<bytes> vgpuResource
    kWr32 cmd 52<bytes> 0

let private vgpuProbeCapsets features =
    let count = regRd32 vgpuDevice 12<regoff>
    let cmd = vgpuCmdBuf
    let resp = kAdd cmd vgpuCmdRespOff
    let mutable virgl = 0
    let mutable venus = false
    let mutable index = 0
    // context_init reserves eight bits for the capset ID.
    while vgpuControlLive && count <= 256 && index < count do
        vgpuWriteHdr cmd 0x0108
        kWr32 cmd 24<bytes> index
        kWr32 cmd 28<bytes> 0
        if vgpuCmd 32<bytes> 40<bytes> = 0x1102 then
            let id = kRd32 resp 24<bytes>
            let size = kRd32 resp 32<bytes>
            let version = vgpuCapsetVersion features id (kRd32 resp 28<bytes>) size
            if version >= 0 then
                vgpuWriteHdr cmd 0x0109
                kWr32 cmd 24<bytes> id
                kWr32 cmd 28<bytes> version
                if vgpuCmd 32<bytes> ((24 + size) * 1<bytes>) = 0x1103 then
                    if id = 4 then
                        // virgl_renderer_capset_venus: wire_format_version,
                        // VK_MESA_venus_protocol spec version, supports_blob_id_0.
                        venus <- kRd32 resp 24<bytes> = 1 && kRd32 resp 36<bytes> > 0 && kRd32 resp 40<bytes> = 1
                    elif id > virgl then virgl <- id
        index <- index + 1
    vgpuVirglInit <- if features &&& 16 <> 0 then virgl else 0
    struct (virgl <> 0, venus)

let private vgpuWriteFlush (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0104
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    kWr32 cmd 40<bytes> vgpuResource
    kWr32 cmd 44<bytes> 0

let private vgpuReportFailure (command: string) (response: int) =
    putS "[GPU-V] "
    putS command
    putS " failed, resp="
    putx32 response
    nl ()

let private vgpuResetBatch () =
    gpuRegionClear (vgpuActive ())
    gpuRegionClear (vgpuPending ())
    vgpuIndex <- 0
    vgpuFlushing <- false
    vgpuRetries <- 0
    vgpuDue <- deadlineNever

let private vgpuSnapshot dst src (pitch: int<bytes>) x y w h =
    let off = y * pitch + x * 4<bytes>
    kCopyRows (kAdd dst off) pitch (kAdd src off) pitch (w * 4<bytes>) h

let private vgpuBeginBatch active pending dst src pitch =
    if gpuRegionCount active = 0 && gpuRegionCount pending <> 0 then
        gpuRegionCopy active pending
        gpuRegionClear pending
        for i = 0 to gpuRegionCount active - 1 do
            let struct (x, y, x1, y1) = gpuRegionBox active i
            vgpuSnapshot dst src pitch x y (x1 - x) (y1 - y)

let private vgpuAdvance active index flushing =
    if index + 1 < gpuRegionCount active then struct (index + 1, flushing)
    else
        if flushing then gpuRegionClear active
        struct (0, not flushing)

let private vgpuCompletePresent status =
    vgpuPresenting <- false
    if status = vgpuOk then
        // Finish every transfer from the same snapshot before flushing.
        vgpuRetries <- 0
        let struct (index, flushing) = vgpuAdvance (vgpuActive ()) vgpuIndex vgpuFlushing
        vgpuIndex <- index
        vgpuFlushing <- flushing
        vgpuDue <- deadlineInUs 0L<us>
    elif vgpuControlLive && vgpuRetries < 3 then
        // An explicit rejection hands back both descriptors. Retry the same
        // operation, not a fresh snapshot that would lose intervening draws.
        vgpuRetries <- vgpuRetries + 1
        vgpuDue <- deadlineInMs 16L<ms>
    else
        vgpuReportFailure "presentation stopped; retaining DMA" status
        vgpuControlLive <- false
        vgpuDue <- deadlineNever

// A resize or an explicit VirGL transaction can arrive between interrupts.
// Reap the posted request before touching the shared command page; leave
// the next step for the normal event loop, including on resize rollback.
let private vgpuTakeControl () =
    if vgpuControlLive && vgpuPresenting then vgpuCompletePresent (vgpuWait 24<bytes>)
    vgpuControlLive && vgpuHead < 0

// The display and the one command-page owner can be different processes.
// Give each its own counted wake; neither can steal the other's completion.
// With INTx the read of ISR_STATUS deasserts the line before rearm.
let private vgpuInstallWake legacy (isr: MmioBase) =
    vgpuCommandWake <- irqWaitAlloc ()
    let prefix =
        [| 0x50uy; 0x52uy
           0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           0x48uy; 0x85uy; 0xC0uy; 0x74uy; 2uy; 0x8Auy; 0x00uy
           0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           0x48uy; 0xBAuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           0xFFuy; 0xD2uy; 0x5Auy; 0x58uy |]
    let code = gpuIrqCode legacy prefix (rtIrqCounter vgpuWake)
    stubPatch64 code 4<bytes> (int64 isr)
    stubPatch64 code 21<bytes> (int64 (rtIrqCounter vgpuCommandWake))
    stubPatch64 code 31<bytes> (isrSignalEntry ())
    gpuIrqInstall legacy (irqWaitVector vgpuWake) code

let vgpuPresentStart () =
    vgpuResume <- ringCreate 2
    if vgpuResume = 0 then failwith "virtio GPU: no control wake ring"
    vgpuDisplayPid <- getMyPid ()
    vgpuAsync <- true

let vgpuPresentEvent () =
    let resumed = Recv vgpuResume
    Choose(WaitIrq vgpuWake, resumed)

let vgpuPresentDeadline () =
    if not vgpuControlLive || vgpuBlocked then deadlineNever else vgpuDue

let private vgpuStep () =
    if vgpuControlLive && vgpuPresenting then
        let status = vgpuPoll 24<bytes>
        if status >= 0 then vgpuCompletePresent status
    if vgpuControlLive && not vgpuPresenting && (vgpuRetries = 0 || deadlinePassed vgpuDue) then
        let active = vgpuActive ()
        vgpuBeginBatch active (vgpuPending ()) vgpuBacking (gpuFbK ()) vgpuPitch
        if gpuRegionCount active = 0 then vgpuDue <- deadlineNever
        else
            let struct (x, y, x1, y1) = gpuRegionBox active vgpuIndex
            let length =
                if vgpuFlushing then
                    vgpuWriteFlush x y (x1 - x) (y1 - y)
                    48<bytes>
                else
                    vgpuWriteTransfer x y (x1 - x) (y1 - y)
                    56<bytes>
            if vgpuPost length 24<bytes> then
                vgpuPresenting <- true
                vgpuDue <- vgpuExpires
            else vgpuCompletePresent 0

let vgpuPresentService wake =
    if vgpuControlLive && (wake || (not vgpuBlocked && deadlinePassed vgpuDue)) then
        vgpuBlocked <- not (vgpuTryLock ())
        if not vgpuBlocked then
            vgpuStep ()
            vgpuUnlock ()

let vgpuQueueDirty () =
    if not vgpuControlLive then 0
    elif not (vgpuTryLock ()) then
        // Leave the compositor's regions intact for its next flush.
        vgpuBlocked <- true
        0
    else
        vgpuBlocked <- false
        let pending = vgpuPending ()
        for i = 0 to gpuDirtyCount () - 1 do
            let struct (x, y, x1, y1) = gpuDirtyBox i
            gpuRegionAdd pending x y x1 y1
        if not vgpuPresenting then vgpuStep ()
        vgpuUnlock ()
        1

let private vgpuValidMode w h = w >= 32 && w <= 8192 && h >= 32 && h <= 8192

let private vgpuGetDisplay () =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0100      // GET_DISPLAY_INFO
    let status = vgpuCmd 24<bytes> 408<bytes>
    if status <> vgpuDisplayInfo then struct (status, 0, 0)
    else
        let resp = kAdd cmd vgpuCmdRespOff
        let w = kRd32 resp 32<bytes>
        let h = kRd32 resp 36<bytes>
        let enabled = kRd32 resp 40<bytes>
        if enabled <> 0 && vgpuValidMode w h then struct (status, w, h)
        else struct (status, 0, 0)

let private vgpuCreate resource w h =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0101
    kWr32 cmd 24<bytes> resource
    kWr32 cmd 28<bytes> 1       // format B8G8R8A8_UNORM
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    vgpuCmd 40<bytes> 24<bytes>

let private vgpuAttach resource (fb: KPtr) (fbBytes: int<bytes>) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0106      // RESOURCE_ATTACH_BACKING
    kWr32 cmd 24<bytes> resource
    kWr32 cmd 28<bytes> 1
    kWr64 cmd 32<bytes> (dmaRaw (dmaOfKva fb))
    kWr32 cmd 40<bytes> (int fbBytes)
    kWr32 cmd 44<bytes> 0
    let status = vgpuCmd 48<bytes> 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "RESOURCE_ATTACH_BACKING" status
    status = vgpuOk

let private vgpuSetScanout resource w h =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0103      // SET_SCANOUT
    kWr32 cmd 24<bytes> 0
    kWr32 cmd 28<bytes> 0
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    kWr32 cmd 40<bytes> 0
    kWr32 cmd 44<bytes> resource
    let status = vgpuCmd 48<bytes> 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "SET_SCANOUT" status
    status = vgpuOk

let private vgpuReleaseResource resource (fb: KPtr) (pages: int<pages>) =
    if not vgpuControlLive then false
    else
        vgpuWriteHdr vgpuCmdBuf 0x0102   // RESOURCE_UNREF also releases backing
        vgpuFence ()
        kWr32 vgpuCmdBuf 24<bytes> resource
        kWr32 vgpuCmdBuf 28<bytes> 0
        let status = vgpuCmd 32<bytes> 24<bytes>
        if status <> vgpuOk then
            vgpuReportFailure "RESOURCE_UNREF (retaining backing)" status
            false
        else
            if fb <> kptrNull then pageFreeContiguousK fb pages
            true

// Only the device owner builds commands. A client can request one fixed
// pipeline, never submit GPU addresses, context IDs or untrusted shaders.
let private vgpu3dStart op context =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd op
    kWr32 cmd 16<bytes> context
    cmd

let private vgpu3dFinish size =
    let status = vgpuCmd size 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "3D command" status
    status = vgpuOk

let private vgpu3dFence size =
    vgpuFence ()
    vgpu3dFinish size

let private vgpu3dCreateContext context init =
    let cmd = vgpu3dStart 0x200 context
    kZero (kAdd cmd 24<bytes>) 72<bytes>
    kWr32 cmd 24<bytes> 3
    kWr32 cmd 28<bytes> init
    kWr32 cmd 32<bytes> 0x544252
    vgpu3dFinish 96<bytes>

let private vgpu3dResource id target format bind width height =
    let cmd = vgpu3dStart 0x204 0
    kWr32 cmd 24<bytes> id
    kWr32 cmd 28<bytes> target
    kWr32 cmd 32<bytes> format
    kWr32 cmd 36<bytes> bind
    kWr32 cmd 40<bytes> width
    kWr32 cmd 44<bytes> height
    kWr32 cmd 48<bytes> 1
    kWr32 cmd 52<bytes> 1
    kZero (kAdd cmd 56<bytes>) 16<bytes>
    vgpu3dFinish 72<bytes>

let private vgpu3dContextResource op context id =
    let cmd = vgpu3dStart op context
    kWr32 cmd 24<bytes> id
    kWr32 cmd 28<bytes> 0
    vgpu3dFinish 32<bytes>

let private vgpu3dBind id = vgpu3dContextResource 0x202 1 id

let private vgpuSubmitContext context (words: int[]) =
    if words.Length = 0 || words.Length > RENDER_MAX_SUBMIT_BYTES / 4 then false
    else
        let cmd = vgpu3dStart 0x207 context
        kWr32 cmd 24<bytes> (words.Length * 4)
        kWr32 cmd 28<bytes> 0
        for i = 0 to words.Length - 1 do
            kWr32 cmd (32<bytes> + i * 4<bytes>) words.[i]
        vgpuFence ()
        // Venus CPU timeline zero, not the unrelated default GL fence.
        if context = 2 then kWr32 cmd 4<bytes> 3
        vgpu3dFinish (32<bytes> + words.Length * 4<bytes>)

let private vgpu3dSubmit words = vgpuSubmitContext 1 words

// VIRTIO_PCI_CAP_SHARED_MEMORY_CFG, VIRTIO_GPU_SHM_ID_HOST_VISIBLE.
// Size BARs before enabling the queue. Map only the first page and only
// access it between successful RESOURCE_MAP_BLOB and RESOURCE_UNMAP_BLOB.
let private vgpuHostWindow bdf =
    let mutable ptr = pciRd8 bdf 0x34<regoff> &&& 0xfc
    let mutable remaining = 48
    let mutable window = mmioOf 0L
    while ptr >= 0x40 && remaining > 0 && window = mmioOf 0L do
        let cap = ptr * 1<regoff>
        if ptr <= 0xe8 && pciRd8 bdf cap = 9 && pciRd8 bdf (cap + 2<regoff>) >= 24 &&
           pciRd8 bdf (cap + 3<regoff>) = 8 && pciRd8 bdf (cap + 5<regoff>) = 1 then
            let index = pciRd8 bdf (cap + 4<regoff>)
            let bar = pciBarOf bdf index
            if index < 6 && barIsMem bar && (index < 5 || not (barIs64 bar)) then
                let offset = u32ToI64 (pciRd32 bdf (cap + 8<regoff>)) ||| (int64 (pciRd32 bdf (cap + 16<regoff>)) <<< 32)
                let length = u32ToI64 (pciRd32 bdf (cap + 12<regoff>)) ||| (int64 (pciRd32 bdf (cap + 20<regoff>)) <<< 32)
                let baseAddr = int64 (barPhys bar)
                if baseAddr > 0L && vgpuShmWindowValid (int64 (barBytes bar)) offset length &&
                   baseAddr <= 0x7fffffffffffffffL - offset - 4095L then
                    let start = paddrOf (baseAddr + offset)
                    if pageMapIdentityRangeP start 4096 <> 0 then window <- mmioOf (int64 (kvaOfPaddr start))
        ptr <- pciRd8 bdf (cap + 1<regoff>) &&& 0xfc
        remaining <- remaining - 1
    window

// Boot owns the queue exclusively. A separate ID from scanout and VirGL
// lets a rejected teardown leave its blob quarantined until device reset.
let private vgpuProbeVenus window =
    let id = 0x7ffffffe
    let mutable version = 0
    if vgpu3dCreateContext 2 4 then
        let cmd = vgpu3dStart 0x10c 2
        kWr32 cmd 24<bytes> id
        kWr32 cmd 28<bytes> 2    // HOST3D
        kWr32 cmd 32<bytes> 1    // USE_MAPPABLE
        kWr32 cmd 36<bytes> 0
        kWr64 cmd 40<bytes> 0L   // Venus shared memory blob
        kWr64 cmd 48<bytes> 4096L
        let created = vgpu3dFinish 56<bytes>
        let attached = created && vgpu3dContextResource 0x202 2 id
        let mutable closed = true
        if attached then
            vgpu3dStart 0x208 0 |> ignore
            kWr32 cmd 24<bytes> id
            kWr32 cmd 28<bytes> 0
            kWr64 cmd 32<bytes> 0L
            if vgpuCmd 40<bytes> 32<bytes> = 0x1106 then
                for i = 0 to 4 do regWr32 window (i * 4<regoff>) 0
                if vgpuSubmitContext 2 (vgpuVenusVersionWords id) then
                    version <- vgpuVenusReply (regRd32 window 0<regoff>) (regRd32 window 4<regoff>)
                                   (regRd32 window 8<regoff>) (regRd32 window 12<regoff>) (regRd32 window 16<regoff>)
                if vgpuControlLive then closed <- vgpu3dContextResource 0x209 0 id
            if vgpuControlLive && not (vgpu3dContextResource 0x203 2 id) then closed <- false
        if vgpuControlLive then
            vgpu3dStart 0x201 2 |> ignore
            if not (vgpu3dFinish 24<bytes>) then closed <- false
        if created && not (vgpuReleaseResource id kptrNull 0<pages>) then closed <- false
        if not closed || not vgpuControlLive then version <- 0
    version

let private vgpu3dTransfer op id w h =
    let cmd = vgpu3dStart op 1
    kZero (kAdd cmd 24<bytes>) 48<bytes>
    kWr32 cmd 36<bytes> w
    kWr32 cmd 40<bytes> h
    kWr32 cmd 44<bytes> 1
    kWr32 cmd 56<bytes> id
    kWr32 cmd 64<bytes> (w * 4)
    kWr32 cmd 68<bytes> (w * h * 4)
    vgpu3dFence 72<bytes>

let private vgpu3dTransferBox op id target w h (byteSize: int) =
    let cmd = vgpu3dStart op 1
    kZero (kAdd cmd 24<bytes>) 48<bytes>
    let boxW = if target = RENDER_TARGET_BUFFER then byteSize else w
    let boxH = if target = RENDER_TARGET_BUFFER then 1 else h
    let stride = if target = RENDER_TARGET_BUFFER then byteSize else w * 4
    kWr32 cmd 36<bytes> boxW
    kWr32 cmd 40<bytes> boxH
    kWr32 cmd 44<bytes> 1
    kWr32 cmd 56<bytes> id
    kWr32 cmd 64<bytes> stride
    kWr32 cmd 68<bytes> byteSize
    vgpu3dFence 72<bytes>

// The grant starts with tightly packed images in draw order. Validate the
// entire request before creating any context or reading a single client byte.
let private vgpuTextureBytes (commands: Solid[]) =
    let mutable pixels = 0
    let mutable glyphs = 0
    let mutable valid = commands.Length > 0 && commands.Length <= 4
    for command in commands do
        match command with
        | Image (x0,y0,x1,y1,w,h) ->
            if x0 >= x1 || y0 >= y1 || w < 1 || w > 160 || h < 1 || h > 120 then valid <- false
            else pixels <- pixels + w * h
        | Glyph (x0,y0,x1,y1,ch,_) ->
            if x0 >= x1 || y0 >= y1 || ch < 0 || ch >= fontGlyphs.Length / fontH then valid <- false
            glyphs <- glyphs + 1
        | _ -> ()
    if valid && pixels <= 160 * 120 then (pixels + glyphs * fontW * fontH) * 4<bytes>
    else -1<bytes>

let private vgpuCopyGrant upload buf start staging (bytes: int<bytes>) =
    let mutable pos = 0
    while pos < int bytes do
        let count = min (int bytes - pos) (bufSpan buf (start + pos))
        let client = bufAtPtr buf (start + pos) count
        let device = kAdd staging (pos * 1<bytes>)
        if upload then kCopy device client (count * 1<bytes>)
        else kCopy client device (count * 1<bytes>)
        pos <- pos + count

let private vgpuGlyph target ch rgb =
    for y = 0 to fontH - 1 do
        let row = fontGlyphs.[ch * fontH + y]
        for x = 0 to fontW - 1 do
            let ink = if row &&& (128 >>> x) <> 0 then 0xff000000 ||| rgb else 0
            kWr32 target ((y * fontW + x) * 4<bytes>) ink

let private vgpuRetireRelease (info: RenderReleaseInfo) =
    if info.DeviceId <> 0 && info.HadPendingDma then
        putS "[VIRGL] retired resource with pending DMA id="
        putd info.DeviceId
        nl ()

let vgpuRetireRenderClient (seam: RenderTable) (client: int) =
    let count = renderRetireClient seam client vgpuRetireRelease
    if count > 0 then
        putS "[VIRGL] retired client "
        putd client
        putS " resources="
        putd count
        nl ()
    count

let private vgpuRenderSolidsLocked (seam: RenderTable) (client: int) buf clear (commands: Solid[]) =
    let bytes = 160 * 120 * 4<bytes>
    let sources = vgpuTextureBytes commands
    if not vgpuVirgl || sources < 0<bytes> || bufLen buf < int bytes ||
       bufRefs buf <> 2 || not (vgpuTakeControl ()) then false
    else
        let streamWords = solidWords clear commands
        let streamBytes = streamWords.Length * 4
        let vertBytes = commands.Length * 6 * 32
        let targetReq =
            { Target = RENDER_TARGET_TEX2D
              Format = RENDER_FMT_BGRA8_UNORM
              Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SCANOUT
              Width = 160
              Height = 120
              ByteSize = int bytes }
        let vertReq =
            { Target = RENDER_TARGET_BUFFER
              Format = RENDER_FMT_R8_UNORM
              Bind = RENDER_BIND_VERTEX_BUFFER
              Width = vertBytes
              Height = 1
              ByteSize = vertBytes }
        let struct (trc, targetHandle) = renderCreate seam client targetReq 0
        if trc <> RENDER_OK then false
        else
            let struct (vrc, vertexHandle) = renderCreate seam client vertReq 0
            if vrc <> RENDER_OK then
                renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                false
            else
                let pages = bytesToPagesCeil (bytesI64 (bytes + sources))
                let fb = vqAllocPages pages
                if kIsNull fb then
                    renderDestroy seam client vertexHandle (fun _ -> ()) |> ignore
                    renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                    false
                else
                    // Never expose a client page to DMA. Readback and all sampler
                    // resources own disjoint slices of a single zeroed allocation.
                    let texHandles = Array.create commands.Length -1
                    let mutable texCount = 0
                    let context = vgpu3dCreateContext 1 vgpuVirglInit
                    let target = context && vgpu3dResource 3 2 (renderVirglFormat RENDER_FMT_BGRA8_UNORM) 0x40002 160 120
                    let vertices = target && vgpu3dResource 4 0 (renderVirglFormat RENDER_FMT_R8_UNORM) 16 vertBytes 1
                    let mutable ready = vertices && vgpuAttach 3 fb bytes && vgpu3dBind 3 && vgpu3dBind 4
                    let mutable last = if vertices then 4 elif target then 3 else 2
                    let mutable source = kAdd fb bytes
                    let mutable offset = 0
                    let upload w h srcBytes isImage =
                        let len = w * h * 4<bytes>
                        let texReq =
                            { Target = RENDER_TARGET_TEX2D
                              Format = RENDER_FMT_BGRA8_UNORM
                              Bind = RENDER_BIND_SAMPLER_VIEW
                              Width = w
                              Height = h
                              ByteSize = int len }
                        let struct (rc, texHandle) = renderCreate seam client texReq 0
                        if rc <> RENDER_OK then
                            ready <- false
                        else
                            texHandles.[texCount] <- texHandle
                            texCount <- texCount + 1
                            let upReq =
                                { Handle = texHandle
                                  Offset = 0
                                  Length = int len
                                  SrcBytes = srcBytes
                                  RowStride = w * 4
                                  Width = w
                                  Height = h }
                            if renderBeginUpload seam client upReq <> RENDER_OK then
                                ready <- false
                            else
                                if isImage then
                                    vgpuCopyGrant true buf offset source len
                                    offset <- offset + int len
                                let id = last + 1
                                ready <- vgpu3dResource id 2 (renderVirglFormat RENDER_FMT_BGRA8_UNORM) 8 w h
                                if ready then
                                    last <- id
                                    ready <- vgpuAttach id source len && vgpu3dBind id && vgpu3dTransfer 0x205 id w h
                                    source <- kAdd source len
                                renderEndUpload seam client texHandle |> ignore
                    for command in commands do
                        if ready then
                            match command with
                            | Image (_,_,_,_,w,h) ->
                                upload w h (bufLen buf - offset) true
                            | Glyph (_,_,_,_,ch,rgb) ->
                                let len = fontW * fontH * 4<bytes>
                                vgpuGlyph source ch rgb
                                upload fontW fontH (int len) false
                            | _ -> ()
                    let mutable drawOk = false
                    if ready then
                        let drawReq =
                            { TargetHandle = targetHandle
                              VertexHandle = vertexHandle
                              ClearRgb = clear
                              CommandCount = commands.Length
                              StreamBytes = streamBytes }
                        if renderBeginDraw seam client drawReq = RENDER_OK then
                            drawOk <- vgpu3dSubmit streamWords
                            renderEndDraw seam client targetHandle |> ignore
                    let mutable ok = false
                    let mutable activeFence = 0L
                    if drawOk then
                        let presentReq =
                            { Handle = targetHandle
                              Offset = 0
                              Length = int bytes
                              Stride = 160 * 4
                              Format = RENDER_FMT_BGRA8_UNORM }
                        let struct (prc, fence) = renderAcquirePresent seam client presentReq
                        if prc = RENDER_OK then
                            activeFence <- fence
                            let transferred = vgpu3dTransfer 0x206 3 160 120
                            if transferred then
                                vgpuCopyGrant false buf 0 fb bytes
                                ok <- renderReleaseFence seam client targetHandle fence = RENDER_OK
                                if ok then activeFence <- 0L
                    let mutable closed = not context
                    if context && vgpuControlLive then
                        vgpu3dStart 0x201 1 |> ignore
                        closed <- vgpu3dFinish 24<bytes>
                    // Teardown even after a partial upload. Do not recycle the shared
                    // allocation while any backing may still be attached, nor reuse
                    // context/resource IDs after a teardown failure.
                    let mutable detached = true
                    for id = 3 to last do
                        if not (vgpuReleaseResource id kptrNull 0<pages>) then
                            if id <> 4 then detached <- false
                            closed <- false
                    if detached then
                        pageFreeContiguousK fb pages
                        if activeFence <> 0L then
                            renderReleaseFence seam client targetHandle activeFence |> ignore
                        for i = texCount - 1 downto 0 do
                            if texHandles.[i] >= 0 then
                                renderDestroy seam client texHandles.[i] (fun _ -> ()) |> ignore
                        renderDestroy seam client vertexHandle (fun _ -> ()) |> ignore
                        renderDestroy seam client targetHandle (fun _ -> ()) |> ignore
                    else
                        vgpuRetireRenderClient seam client |> ignore
                    if not closed then vgpuVirgl <- false
                    if ok && closed then putS "[VIRGL] draw fenced readback PASS\n"
                    ok && closed

let vgpuRenderSolidsFor seam client buf clear commands =
    vgpuLock ()
    let ok = vgpuRenderSolidsLocked seam client buf clear commands
    vgpuUnlock ()
    ok

let vgpuRenderSolids buf clear (commands: Solid[]) =
    let seam = renderTableCreate 1
    vgpuRenderSolidsFor seam 0 buf clear commands

// Generic, capability-bounded VirGL3D userland submission seam (NO shader compiler in driver).
// Client supplies resource descriptors using logical ClientResId values, a compiled VirGL3D
// command stream, optional upload/readback client buf grants, and optional readbackResIdx.
// Every resource handle, packet header, opcode, object handle, shader stage, and resource ID
// is validated fail-closed before touching the device. ClientResIds are rewritten in a private
// buffer to per-client driver-owned device IDs. Returns RENDER_OK (0) or negative RENDER_ERR_*.
let private vgpuSubmitUser3dForUnlocked
    (seam: RenderTable)
    (client: int)
    (resources: RenderUser3dResource[])
    (words: int[])
    (uploadBuf: int)
    (readbackBuf: int)
    (readbackResIdx: int)
    : int =
    let nRes = resources.Length
    if not vgpuVirgl || not (vgpuTakeControl ()) then RENDER_ERR_RETIRED
    elif nRes < 1 || nRes > RENDER_MAX_USER3D_RESOURCES then RENDER_ERR_BAD_ARG
    elif words.Length < 1 || words.Length > RENDER_MAX_SUBMIT_BYTES / 4 then RENDER_ERR_BAD_BOUNDS
    elif readbackResIdx < -1 || readbackResIdx >= nRes then RENDER_ERR_BAD_ARG
    else
        let mutable valid = true
        let mutable err = RENDER_OK
        let uploadLen = if uploadBuf <> 0 then bufLen uploadBuf else 0
        let rbLen = if readbackBuf <> 0 then bufLen readbackBuf else 0
        if readbackResIdx >= 0 then
            let rb = resources.[readbackResIdx]
            if readbackBuf = 0 || bufRefs readbackBuf < 1 then
                valid <- false; err <- RENDER_ERR_BAD_ARG
            elif rb.Target <> RENDER_TARGET_TEX2D || rb.Format = RENDER_FMT_DEPTH32F then
                valid <- false; err <- RENDER_ERR_BAD_FORMAT
            elif rbLen < rb.ByteSize then
                valid <- false; err <- RENDER_ERR_BAD_BOUNDS
        let mutable backingBytes = 0L
        let sliceOff = Array.create nRes -1
        let mutable i = 0
        while valid && i < nRes do
            let r = resources.[i]
            if r.ClientResId <= 0 then
                valid <- false; err <- RENDER_ERR_BAD_HANDLE
            else
                let mutable j = 0
                while valid && j < i do
                    if resources.[j].ClientResId = r.ClientResId then
                        valid <- false; err <- RENDER_ERR_BAD_HANDLE
                    j <- j + 1
            if valid && r.UploadBytes < 0 then
                valid <- false; err <- RENDER_ERR_BAD_BOUNDS
            elif valid && r.UploadBytes > 0 then
                if uploadBuf = 0 || bufRefs uploadBuf < 1 then
                    valid <- false; err <- RENDER_ERR_BAD_ARG
                elif r.UploadOffset < 0 || int64 r.UploadOffset + int64 r.UploadBytes > int64 uploadLen || r.UploadBytes > r.ByteSize then
                    valid <- false; err <- RENDER_ERR_BAD_BOUNDS
            if valid && (r.UploadBytes > 0 || i = readbackResIdx) then
                let aligned = (int64 r.ByteSize + 4095L) &&& ~~~4095L
                if r.ByteSize <= 0 || (r.Target = RENDER_TARGET_BUFFER && r.UploadBytes > r.Width) ||
                   backingBytes + aligned > 16L * 1024L * 1024L then
                    valid <- false; err <- RENDER_ERR_BAD_BOUNDS
                else
                    sliceOff.[i] <- int backingBytes
                    backingBytes <- backingBytes + aligned
            i <- i + 1
        if not valid then err
        else
            let handles = Array.create nRes -1
            let clientIds = Array.create nRes 0
            let deviceIds = Array.create nRes 0
            let mutable createdCount = 0
            let mutable k = 0
            while valid && k < nRes do
                let r = resources.[k]
                let req =
                    { Target = r.Target
                      Format = r.Format
                      Bind = r.Bind
                      Width = r.Width
                      Height = r.Height
                      ByteSize = r.ByteSize }
                let struct (rc, h) = renderCreate seam client req 0
                if rc <> RENDER_OK then
                    valid <- false; err <- rc
                else
                    handles.[k] <- h
                    clientIds.[k] <- r.ClientResId
                    deviceIds.[k] <- renderDeviceId seam client h
                    createdCount <- createdCount + 1
                k <- k + 1
            let destroyHandles () =
                for idx = createdCount - 1 downto 0 do
                    if handles.[idx] >= 0 then
                        renderDestroy seam client handles.[idx] (fun _ -> ()) |> ignore
            if not valid then
                destroyHandles ()
                err
            else
                let rewritten = Array.zeroCreate<int> words.Length
                let vrc = renderValidateAndRewriteStream words clientIds deviceIds rewritten
                if vrc <> RENDER_OK then
                    destroyHandles ()
                    vrc
                else
                    let pages =
                        if backingBytes > 0L then bytesToPagesCeil (backingBytes * 1L<bytes>)
                        else 0<pages>
                    let backing = if pages > 0<pages> then vqAllocPages pages else kptrNull
                    if pages > 0<pages> && kIsNull backing then
                        destroyHandles ()
                        RENDER_ERR_TABLE_FULL
                    else
                        let context = vgpu3dCreateContext 1 vgpuVirglInit
                        let mutable ready = context
                        let createdDev = Array.create nRes 0
                        let mutable devCreated = 0
                        let mutable idx = 0
                        while ready && idx < nRes do
                            let r = resources.[idx]
                            let devId = deviceIds.[idx]
                            ready <- vgpu3dResource devId r.Target (renderVirglFormat r.Format) r.Bind r.Width r.Height
                            if ready then
                                createdDev.[devCreated] <- devId
                                devCreated <- devCreated + 1
                                if sliceOff.[idx] >= 0 then
                                    let ptr = kAdd backing (sliceOff.[idx] * 1<bytes>)
                                    ready <- vgpuAttach devId ptr (r.ByteSize * 1<bytes>)
                                ready <- ready && vgpu3dBind devId
                                if ready && r.UploadBytes > 0 then
                                    let upReq =
                                        { Handle = handles.[idx]
                                          Offset = 0
                                          Length = r.UploadBytes
                                          SrcBytes = uploadLen - r.UploadOffset
                                          RowStride = if r.Target = RENDER_TARGET_BUFFER then r.UploadBytes else r.Width * 4
                                          Width = if r.Target = RENDER_TARGET_BUFFER then r.UploadBytes else r.Width
                                          Height = if r.Target = RENDER_TARGET_BUFFER then 1 else r.Height }
                                    if renderBeginUpload seam client upReq <> RENDER_OK then
                                        ready <- false
                                    else
                                        let ptr = kAdd backing (sliceOff.[idx] * 1<bytes>)
                                        vgpuCopyGrant true uploadBuf r.UploadOffset ptr (r.UploadBytes * 1<bytes>)
                                        ready <- vgpu3dTransferBox 0x205 devId r.Target r.Width r.Height r.UploadBytes
                                        renderEndUpload seam client handles.[idx] |> ignore
                            idx <- idx + 1
                        let submitOk = ready && vgpu3dSubmit rewritten
                        let mutable ok = submitOk
                        let mutable activeFence = 0L
                        let mutable activeHandle = -1
                        if submitOk && readbackResIdx >= 0 then
                            let rb = resources.[readbackResIdx]
                            let rbHandle = handles.[readbackResIdx]
                            let rbDev = deviceIds.[readbackResIdx]
                            let rbPtr = kAdd backing (sliceOff.[readbackResIdx] * 1<bytes>)
                            let presentReq =
                                { Handle = rbHandle
                                  Offset = 0
                                  Length = rb.ByteSize
                                  Stride = rb.Width * 4
                                  Format = rb.Format }
                            let struct (prc, fence) = renderAcquirePresent seam client presentReq
                            if prc <> RENDER_OK then ok <- false
                            else
                                activeFence <- fence
                                activeHandle <- rbHandle
                                if vgpu3dTransferBox 0x206 rbDev rb.Target rb.Width rb.Height rb.ByteSize then
                                    vgpuCopyGrant false readbackBuf 0 rbPtr (rb.ByteSize * 1<bytes>)
                                    ok <- renderReleaseFence seam client rbHandle fence = RENDER_OK
                                    if ok then activeFence <- 0L
                                else
                                    ok <- false
                        let mutable closed = not context
                        if context && vgpuControlLive then
                            vgpu3dStart 0x201 1 |> ignore
                            closed <- vgpu3dFinish 24<bytes>
                        let mutable detached = true
                        for d = devCreated - 1 downto 0 do
                            if not (vgpuReleaseResource createdDev.[d] kptrNull 0<pages>) then
                                detached <- false
                                closed <- false
                        if detached then
                            if pages > 0<pages> then pageFreeContiguousK backing pages
                            if activeFence <> 0L && activeHandle >= 0 then
                                renderReleaseFence seam client activeHandle activeFence |> ignore
                            destroyHandles ()
                        else
                            vgpuRetireRenderClient seam client |> ignore
                        if not closed then vgpuVirgl <- false
                        if ok && closed then RENDER_OK else RENDER_ERR_BAD_STREAM

let vgpuSubmitUser3dFor
    (seam: RenderTable)
    (client: int)
    (resources: RenderUser3dResource[])
    (words: int[])
    (uploadBuf: int)
    (readbackBuf: int)
    (readbackResIdx: int)
    : int =
    vgpuLock ()
    let rc = vgpuSubmitUser3dForUnlocked seam client resources words uploadBuf readbackBuf readbackResIdx
    vgpuUnlock ()
    rc

let vgpuSubmitUser3d (resources: RenderUser3dResource[]) (words: int[]) uploadBuf readbackBuf readbackResIdx =
    let seam = renderTableCreate 1
    vgpuSubmitUser3dFor seam 0 resources words uploadBuf readbackBuf readbackResIdx

// Two sparse updates separated by delayed TRANSFER and FLUSH replies.
// Exercise the actual snapshot and retirement code without a live device.
let private vgpuCheckBatches () =
    let page = vqAllocPages 1<pages>
    if kIsNull page then false
    else
        let active = page
        let pending = kAdd active gpuRegionBytes
        let src = kAdd pending gpuRegionBytes
        let dst = kAdd src 128<bytes>
        let snapshot () = vgpuBeginBatch active pending dst src 32<bytes>
        kWr32 src 36<bytes> 11
        kWr32 src 40<bytes> 22
        kWr32 src 92<bytes> 33
        gpuRegionAdd pending 1 1 2 2
        gpuRegionAdd pending 7 2 8 3
        snapshot ()
        let sparse = kRd32 dst 36<bytes> = 11 && kRd32 dst 40<bytes> = 0 && kRd32 dst 92<bytes> = 33
        kWr32 src 36<bytes> 44
        gpuRegionAdd pending 1 1 3 2
        let struct (i1, f1) = vgpuAdvance active 0 false
        let struct (i2, f2) = vgpuAdvance active i1 f1
        let struct (i3, f3) = vgpuAdvance active i2 f2
        snapshot ()
        let held = not f1 && f2 && f3 && kRd32 dst 36<bytes> = 11 && kRd32 dst 40<bytes> = 0
        let struct (i4, f4) = vgpuAdvance active i3 f3
        snapshot ()
        let released = i4 = 0 && not f4 && kRd32 dst 36<bytes> = 44 &&
                       kRd32 dst 40<bytes> = 22 && kRd32 dst 92<bytes> = 33
        pageFreeContiguousK page 1<pages>
        sparse && held && released

// Exercise the render-grant seam in-guest (works in both software and VirGL runs).
let vgpuCheckRenderSeam () =
    let seam = renderTableCreate 2
    let texReq w h fmt =
        { Target = RENDER_TARGET_TEX2D
          Format = fmt
          Bind = RENDER_BIND_RENDER_TARGET ||| RENDER_BIND_SAMPLER_VIEW
          Width = w
          Height = h
          ByteSize = w * h * 4 }
    let struct (rc0, h0) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 10
    let struct (rc0Extra, h0Extra) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 11
    let struct (rc1, h1) = renderCreate seam 1 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 20
    let crossDenied =
        rc0 = RENDER_OK && rc0Extra = RENDER_OK && rc1 = RENDER_OK &&
        renderDeviceId seam 0 h0 <> renderDeviceId seam 1 h1 &&
        renderDeviceId seam 1 h0Extra = 0 &&
        renderDestroy seam 1 h0Extra (fun _ -> ()) = RENDER_ERR_BAD_HANDLE
    let mutable releases = 0
    let countRelease (_: RenderReleaseInfo) = releases <- releases + 1
    let destroyed =
        renderDestroy seam 0 h0Extra countRelease = RENDER_OK &&
        renderDestroy seam 0 h0 countRelease = RENDER_OK && releases = 2
    let struct (rc0b, h0b) = renderCreate seam 0 (texReq 16 16 RENDER_FMT_BGRA8_UNORM) 12
    let staleDenied =
        destroyed && rc0b = RENDER_OK && h0b <> h0 &&
        renderDeviceId seam 0 h0 = 0 &&
        renderDeviceId seam 1 h0b = 0 &&
        renderDestroy seam 0 h0 countRelease = RENDER_ERR_BAD_HANDLE
    let badFormat =
        renderCreate seam 0 (texReq 16 16 99) 13 = struct (RENDER_ERR_BAD_FORMAT, -1)
    let badDims =
        renderCreate seam 0 { texReq 16 16 RENDER_FMT_BGRA8_UNORM with Width = RENDER_MAX_WIDTH + 1 } 14 =
            struct (RENDER_ERR_BAD_DIMS, -1)
    let oobUpload =
        renderBeginUpload seam 0
            { Handle = h0b; Offset = 1000; Length = 64; SrcBytes = 64
              RowStride = 64; Width = 16; Height = 1 } = RENDER_ERR_BAD_BOUNDS &&
        seam.PendingOps = 0
    let presentReq =
        { Handle = h0b; Offset = 0; Length = 16 * 16 * 4; Stride = 16 * 4; Format = RENDER_FMT_BGRA8_UNORM }
    let struct (prc, fence) = renderAcquirePresent seam 0 presentReq
    let fenceOk =
        prc = RENDER_OK && fence > 0L &&
        not (renderCanReuse seam 0 h0b) &&
        renderBeginUpload seam 0
            { Handle = h0b; Offset = 0; Length = 16 * 16 * 4; SrcBytes = 16 * 16 * 4
              RowStride = 16 * 4; Width = 16; Height = 16 } = RENDER_ERR_FENCE_BUSY &&
        renderReleaseFence seam 0 h0b (fence + 1L) = RENDER_ERR_BAD_FENCE &&
        renderReleaseFence seam 0 h0b fence = RENDER_OK &&
        renderCanReuse seam 0 h0b
    let mutable retired0 = 0
    let retiredOk =
        renderRetireClient seam 0 (fun _ -> retired0 <- retired0 + 1) = 1 &&
        retired0 = 1 &&
        renderRetireClient seam 0 (fun _ -> retired0 <- retired0 + 1) = 0 &&
        retired0 = 1 &&
        renderCanReuse seam 1 h1 &&
        renderDestroy seam 1 h1 countRelease = RENDER_OK &&
        releases = 3 &&
        seam.LiveResources = 0 &&
        seam.PendingOps = 0
    crossDenied && staleDenied && badFormat && badDims && oobUpload && fenceOk && retiredOk && vgpuCheckBatches ()

// Compare the entire readback with the CPU pixel rules, including clipped
// texture coordinates and transparent glyph holes. The second frame reuses
// the same context and resource IDs with new dimensions, pixels and ink.
let vgpuCheckTextures draw buf =
    let check w h scale ch ink =
        let clear = 0x14283c
        let backdrop = 0x804020
        let width = w * scale
        let height = h * scale
        let source x y =
            if (x + y) % 5 = 0 then 0u
            elif (x + 2*y) % 3 = 0 then 0x80302060u
            else 0xff000000u ||| uint32 ((x * 13 <<< 16) ||| (y * 17 <<< 8) ||| (x + y))
        let commands =
            [| SetClip (12, 18, 136, 98)
               FillRect (0, 0, 80, 120, backdrop)
               Image (4, 8, 4 + width, 8 + height, w, h)
               Glyph (48, 20, 96, 116, ch, ink) |]
        let pixels = bufAddrPtr buf
        let mutable ok = bufRefs buf = 1 && not (kIsNull pixels)
        if ok then
            for y = 0 to h - 1 do
                for x = 0 to w - 1 do
                    kWr32 pixels ((y * w + x) * 4<bytes>) (int (source x y))
            ok <- draw clear commands && bufRefs buf = 1
        if ok then
            for y = 0 to 119 do
                for x = 0 to 159 do
                    let mutable color = clear
                    if x >= 12 && x < 136 && y >= 18 && y < 98 then
                        if x < 80 then color <- backdrop
                        if x < 4 + width && y < 8 + height then
                            let src = source ((x - 4) / scale) ((y - 8) / scale)
                            color <- int (Rbt.Renderer.PixelRaster.blend src (uint32 color)) &&& 0xffffff
                        if x >= 48 && x < 96 && y >= 20 then
                            let bits = fontGlyphs.[ch * fontH + (y - 20) / 6]
                            if bits &&& (128 >>> ((x - 48) / 6)) <> 0 then color <- ink
                    let actual = kRd32 pixels ((y * 160 + x) * 4<bytes>) &&& 0xffffff
                    if ok && actual <> color then
                        putS "[VIRGL] pixel "
                        putd x; putc 44; putd y
                        putS " expected="; putx32 color
                        putS " actual="; putx32 actual; nl ()
                        ok <- false
        ok
    // Each image is legal in isolation, but their concatenation overruns
    // the grant. Rejection must return ownership without touching the frame.
    let reject () =
        let pixels = bufAddrPtr buf
        let before = kRd32 pixels 0<bytes>
        not (draw 0 [| Image (0,0,160,120,160,120); Image (0,0,1,1,1,1) |]) &&
        bufRefs buf = 1 && kRd32 pixels 0<bytes> = before
    let passed = check 18 13 8 82 0xfab512 && reject () && check 11 8 11 66 0x23efad
    if passed then putS "[VIRGL] texture glyph pixels and reuse PASS\n"
    else putS "[VIRGL] texture glyph pixels and reuse FAIL\n"
    passed

let private vgpuPublishMode fb backing w h =
    vgpuResetBatch ()
    vgpuBacking <- backing
    gpuFbWidth <- w
    gpuFbHeight <- h
    vgpuPitch <- w * 4<bytes>
    gpuFbStride <- int vgpuPitch
    gpuFbBpp <- 32
    gpuSetFb fb

let private vgpuReleaseFailedSetup (qSize: int) (fb: KPtr) (fbPages: int<pages>) =
    vgpuControlLive <- false
    let mutable cfg = regStruct<VirtioCommonCfg> vgpuCommon
    cfg.deviceStatus <- 0uy
    let mutable timeout = 1000000
    while cfg.deviceStatus <> 0uy && timeout > 0 do
        timeout <- timeout - 1
        cpuPause ()
    // Do not recycle DMA memory until the device acknowledges reset.
    if cfg.deviceStatus = 0uy then
        if vgpuWake <> 0<irqwait> then
            msixMaskEntry (bdfOf gpuPciBus gpuPciDev gpuPciFunc) 0 true
            isrWakeStub (irqWaitVector vgpuWake) (rtIrqCounter vgpuWake)
            irqWaitFree vgpuWake true |> ignore
            irqWaitFree vgpuCommandWake true |> ignore
            vgpuWake <- 0<irqwait>
            vgpuCommandWake <- 0<irqwait>
        if fbPages > 0<pages> then pageFreeContiguousK fb fbPages
        if qSize > 0 then
            let ring = vqGetK vgpuQI vqfDescBase
            kZero (vqCtxK vgpuQI) vqCtxStride
            pageFreeContiguousK ring (vqPages qSize (vqUsedOff qSize))
        if vgpuCmdBuf <> kptrNull then
            pageFreeContiguousK vgpuCmdBuf vgpuCmdBufPages
            vgpuCmdBuf <- kptrNull
    else
        putS "[GPU-V] Reset did not complete; retaining DMA memory\n"

let private vgpuRouteCommands bus dev func =
    let bdf = bdfOf bus dev func
    if vgpuWake = 0<irqwait> then
        let isr = virtioPciFindCfgM bus dev func 3
        let route = pciIntxRoute None bdf
        if isr <> mmioOf 0L && (pciCapFind bdf 0x05 <> 0<regoff> || route >= 0) then
            pciIntxDisable bdf
            vgpuWake <- irqWaitAlloc ()
            let legacy = pciCapFind bdf 0x05 = 0<regoff>
            vgpuInstallWake legacy isr
            let vector = irqWaitVector vgpuWake
            if not (msiProgram bdf vector bspLapicId) then
                if route >= 0 && gpuIntxStart route then
                    pciWr16 bdf 4<regoff> (pciRd16 bdf 4<regoff> &&& ~~~0x400)
                else
                    isrWakeStub vector (rtIrqCounter vgpuWake)
                    irqWaitFree vgpuWake true |> ignore
                    irqWaitFree vgpuCommandWake true |> ignore
                    vgpuWake <- 0<irqwait>
                    vgpuCommandWake <- 0<irqwait>
    vgpuWake <> 0<irqwait>

let private vgpuSetupDisplay (qSize: int) features window =
    let struct (display, dispW, dispH) = vgpuGetDisplay ()
    if display <> vgpuDisplayInfo then
        vgpuReportFailure "GET_DISPLAY_INFO" display
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let mutable w = if dispW = 0 then vgpuDefaultW else dispW
    let mutable h = if dispH = 0 then vgpuDefaultH else dispH
    let mutable created = vgpuCreate vgpuResource w h
    if created = vgpuOutOfMemory && w * h > vgpuDefaultW * vgpuDefaultH then
        // A preferred size is not a promise that the host can allocate it.
        // OUT_OF_MEMORY leaves resource 1 absent, so reuse that ID.
        vgpuReportFailure "Preferred RESOURCE_CREATE_2D" created
        w <- vgpuDefaultW
        h <- vgpuDefaultH
        created <- vgpuCreate vgpuResource w h
    if created <> vgpuOk then
        vgpuReportFailure "RESOURCE_CREATE_2D" created
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let fbBytes = w * h * 4<bytes>
    let fbPages = bytesToPagesCeil (bytesI64 fbBytes)
    let backing = vqAllocPages fbPages
    let fb = if backing = kptrNull then kptrNull else vqAllocPages fbPages
    if fb = kptrNull then
        putS "[GPU-V] No framebuffer memory\n"
        if backing <> kptrNull then pageFreeContiguousK backing fbPages
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
    let ready = vgpuAttach vgpuResource backing fbBytes && vgpuSetScanout vgpuResource w h
    vgpuVirgl <- false
    vgpuVenusVersion <- 0
    if ready && features &&& 1 <> 0 then
        let struct (virgl, venus) = vgpuProbeCapsets features
        if venus && vgpuControlLive && window <> mmioOf 0L then
            vgpuVenusVersion <- vgpuProbeVenus window
            putS "[GPU-V] Venus instance version="
            putx32 vgpuVenusVersion
            nl ()
        vgpuVirgl <- virgl && vgpuControlLive
    if not ready || not vgpuControlLive then
        pageFreeContiguousK fb fbPages
        vgpuReleaseFailedSetup qSize backing fbPages
        0
    else
    if not (vgpuRouteCommands gpuPciBus gpuPciDev gpuPciFunc) then
        putS "[GPU-V] no interrupt route for control queue\n"
        vgpuVirgl <- false
        pageFreeContiguousK fb fbPages
        vgpuReleaseFailedSetup qSize backing fbPages
        0
    else
    vgpuPublishMode fb backing w h
    gpuReady <- 1
    putS "[GPU-V] Disp "
    putd w
    putc 120
    putd h
    nl ()
    1

let private vgpuBackendInit () : int =
    let bus = gpuPciBus
    let dev = gpuPciDev
    let func = gpuPciFunc
    pciEnableBusMaster bus dev func
    vgpuCommon <- virtioPciFindCfgM bus dev func 1
    vgpuNotify <- virtioPciFindCfgM bus dev func 2
    vgpuDevice <- virtioPciFindCfgM bus dev func 4
    vgpuNotifyMul <- virtioNotifyMul bus dev func
    if vgpuCommon = mmioOf 0L || vgpuNotify = mmioOf 0L || vgpuDevice = mmioOf 0L then
        putS "[GPU-V] No caps\n"
        0
    else
    vgpuCmdBuf <- vqAllocPages vgpuCmdBufPages
    if vgpuCmdBuf = kptrNull then 0
    else
    kZero (kAdd vgpuCmdBuf vgpuLockOff) 64<bytes>
    // VERSION_1 plus optional VIRGL, RESOURCE_BLOB and CONTEXT_INIT.
    let mutable cfg = regStruct<VirtioCommonCfg> vgpuCommon
    cfg.deviceStatus <- 0uy
    let struct (negotiated, features) = virtioModernNegotiateM vgpuCommon 0x19 1
    let virgl = features &&& 1 <> 0
    if virgl then putS "[GPU-V] VIRGL accepted\n"
    else putS "[GPU-V] VIRGL not offered (2D-only)\n"
    let bdf = bdfOf bus dev func
    let window = if negotiated && features &&& 0x19 = 0x19 then vgpuHostWindow bdf else mmioOf 0L
    if negotiated && msixCount bdf > 0 && msixOn bdf then
        // Both queue and config must have a route before queue_enable.
        cfg.queueSelect <- 0s
        cfg.queueMsixVector <- 0s
        cfg.msixConfig <- 0s
        if cfg.queueMsixVector = 0s && cfg.msixConfig = 0s then
            vgpuWake <- irqWaitAlloc ()
            vgpuInstallWake false (mmioOf 0L)
            msixSetVector bdf 0 (irqWaitVector vgpuWake) bspLapicId
        else msixReset bdf |> ignore
    let qSize = if negotiated then vqInitQueueModernM vgpuQI vgpuCommon 0 else 0
    putS "[GPU-V] Q="
    putd qSize
    nl ()
    if qSize < 2 then
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
        cfg.deviceStatus <- 15uy
        vgpuControlLive <- true
        vgpuSetupDisplay qSize features window

// CPUs and the timer may be stopped, and an interrupted proc can own the
// lock or command page. Never wait on either. A finite spin budget is the
// only completion mechanism available on the emergency stack.
[<NoAlloc>]
let private vgpuPanicCmd length =
    if not (vgpuPublish length 24<bytes>) then false
    else
        let mutable budget = 1000000
        while budget > 0 && vqUsedPending vgpuQI = 0 do
            cpuPause ()
            budget <- budget - 1
        vgpuFinish 24<bytes> = vgpuOk

[<NoAlloc>]
let vgpuPanicPresent () =
    if vgpuControlLive && vgpuHead < 0 then
        let w = gpuFbWidth
        let h = gpuFbHeight
        vgpuSnapshot vgpuBacking (gpuFbK ()) vgpuPitch 0 0 w h
        vgpuWriteTransfer 0 0 w h
        if vgpuPanicCmd 56<bytes> then
            vgpuWriteFlush 0 0 w h
            vgpuPanicCmd 48<bytes> |> ignore

let private vgpuDoFlushUnlocked x y w h =
    if not (vgpuTakeControl ()) then 0
    else
        vgpuSnapshot vgpuBacking (gpuFbK ()) vgpuPitch x y w h
        vgpuWriteTransfer x y w h
        if vgpuCmd 56<bytes> 24<bytes> <> vgpuOk then 0
        else
            vgpuWriteFlush x y w h
            if vgpuCmd 48<bytes> 24<bytes> = vgpuOk then 1 else 0

let vgpuDoFlush x y w h =
    if not (vgpuTryLock ()) then 0
    else
        let rc = vgpuDoFlushUnlocked x y w h
        vgpuUnlock ()
        rc

// Zero-copy GPU resource scanout/present (NO TRANSFER_FROM_HOST_3D CPU readback).
// Points VirtIO-GPU scanout 0 directly at an existing GPU-resident resource
// and flushes the region when VirGL is live. Returns true on direct scanout.
let vgpuTrySetScanoutResource (resourceId: int) (w: int) (h: int) : bool =
    if resourceId <= 0 || not (vgpuValidMode w h) then false
    else
        vgpuLock ()
        let ok =
            if not vgpuVirgl || not (vgpuTakeControl ()) then false
            elif vgpuSetScanout resourceId w h then
                let cmd = vgpuCmdBuf
                vgpuWriteHdr cmd 0x0104
                kWr32 cmd 24<bytes> 0
                kWr32 cmd 28<bytes> 0
                kWr32 cmd 32<bytes> w
                kWr32 cmd 36<bytes> h
                kWr32 cmd 40<bytes> resourceId
                kWr32 cmd 44<bytes> 0
                vgpuCmd 48<bytes> 24<bytes> = vgpuOk
            else false
        if ok then gpuPresentFullscreen <- true
        vgpuUnlock ()
        ok

// Zero-copy present of a validated RenderTable texture handle directly to
// VirtIO-GPU scanout without any CPU TRANSFER_FROM_HOST_3D readback.
let vgpuPresentResourceZeroCopy (seam: RenderTable) (client: int) (texHandle: int) (w: int) (h: int) (stride: int) (fmt: int) : int =
    if not vgpuControlLive || not vgpuVirgl then RENDER_ERR_RETIRED
    elif not (gpuCanDirectScanout w h stride fmt) then RENDER_ERR_BAD_BOUNDS
    else
        let req =
            { Handle = texHandle
              Offset = 0
              Length = stride * h
              Stride = stride
              Format = fmt }
        let struct (prc, fence) = renderAcquirePresent seam client req
        if prc <> RENDER_OK then prc
        else
            let devId = renderDeviceId seam client texHandle
            let ok = devId > 0 && vgpuTrySetScanoutResource devId w h
            renderReleaseFence seam client texHandle fence |> ignore
            if ok then RENDER_OK else RENDER_ERR_BAD_ARG

// Present a BGRA8888 pixel buffer centered on the scanout (2x upscale when it fits).
let private vgpuDrawBgra32 (pixels: byte[]) (w: int) (h: int) : bool =
    let fb = gpuFbK ()
    let stride = gpuFbStride
    if kIsNull fb || gpuFbWidth < 1 || gpuFbHeight < 1 || w < 1 || h < 1 || w > pixels.Length / 4 / h then
        false
    else
        gpuPresentFullscreen <- true
        let scale = if w * 2 <= gpuFbWidth && h * 2 <= gpuFbHeight then 2 else 1
        let dw = if w * scale <= gpuFbWidth then w * scale else gpuFbWidth
        let dh = if h * scale <= gpuFbHeight then h * scale else gpuFbHeight
        let ox = (gpuFbWidth - dw) / 2
        let oy = (gpuFbHeight - dh) / 2
        for y = 0 to gpuFbHeight - 1 do
            let row = kAdd fb (y * stride * 1<bytes>)
            if y < oy || y >= oy + dh then kFill32 row gpuFbWidth 0x0A0E17
            else
                if ox > 0 then kFill32 row ox 0x0A0E17
                let right = ox + dw
                if right < gpuFbWidth then kFill32 (kAdd row (right * 4<bytes>)) (gpuFbWidth - right) 0x0A0E17
        let srcW = dw / scale
        let srcH = dh / scale
        for y = 0 to srcH - 1 do
            let sy = y * w
            if scale = 2 then
                let r0 = kAdd fb (((oy + y * 2) * stride) * 1<bytes>)
                let r1 = kAdd fb (((oy + y * 2 + 1) * stride) * 1<bytes>)
                for x = 0 to srcW - 1 do
                    let off = (sy + x) * 4
                    let c =
                        (int pixels.[off]) |||
                        (int pixels.[off + 1] <<< 8) |||
                        (int pixels.[off + 2] <<< 16) |||
                        (int pixels.[off + 3] <<< 24)
                    let dx = (ox + x * 2) * 4<bytes>
                    let pair = (int64 c <<< 32) ||| (int64 c &&& 0xFFFFFFFFL)
                    kWr64 r0 dx pair
                    kWr64 r1 dx pair
            else
                let r0 = kAdd fb (((oy + y) * stride + ox * 4) * 1<bytes>)
                kCopyArrayBytes r0 pixels (sy * 4) (srcW * 4)
        if vgpuAsync then
            gpuRegionAdd (vgpuPending ()) 0 0 gpuFbWidth gpuFbHeight
            if not vgpuPresenting then vgpuStep ()
            vgpuControlLive
        else vgpuDoFlushUnlocked 0 0 gpuFbWidth gpuFbHeight <> 0

let vgpuPresentBgra32 pixels w h =
    if not vgpuControlLive || not (vgpuTryLock ()) then false
    else
        let ok = vgpuDrawBgra32 pixels w h
        vgpuUnlock ()
        ok

// Attempt zero-copy GPU resource scanout first; fall back safely to BGRA32 present.
// Returns struct (presented, usedZeroCopy).
let vgpuPresentZeroCopyOrBgra32 (seam: RenderTable) (client: int) (texHandle: int) (fallbackPixels: byte[]) (w: int) (h: int) (stride: int) (fmt: int) =
    if texHandle >= 0 && vgpuPresentResourceZeroCopy seam client texHandle w h stride fmt = RENDER_OK then
        struct (true, true)
    elif fallbackPixels.Length >= w * h * 4 && vgpuPresentBgra32 fallbackPixels w h then
        struct (true, false)
    else
        struct (false, false)

// The display event is a hint, not a mode change. Acknowledge it before
// querying so a new hint arriving during the request stays pending.
let vgpuDisplayResize () =
    if not vgpuControlLive || regRd32 vgpuDevice 0<regoff> &&& vgpuEventDisplay = 0 ||
       not (vgpuTryLock ()) then struct (0, 0)
    else
        let result =
            if not (vgpuTakeControl ()) then struct (0, 0)
            else
                regWr32 vgpuDevice 4<regoff> vgpuEventDisplay
                let struct (status, w, h) = vgpuGetDisplay ()
                if status <> vgpuDisplayInfo then vgpuReportFailure "GET_DISPLAY_INFO" status
                if w = gpuFbWidth && h = gpuFbHeight then struct (0, 0) else struct (w, h)
        vgpuUnlock ()
        result

// Keep the current resource (and CPU drawing target) until QEMU accepts the
// new scanout. Never release DMA backing or reuse its ID without UNREF's ack.
let private vgpuSetModeLocked (w: int) (h: int) (bpp: int) : int =
    if not vgpuControlLive || bpp <> 32 || not (vgpuValidMode w h) then 0
    elif w = gpuFbWidth && h = gpuFbHeight then 1
    elif vgpuSpare = 0 || not (vgpuTakeControl ()) then 0
    else
        let resource = vgpuSpare
        let created = vgpuCreate resource w h
        if created <> vgpuOk then
            vgpuReportFailure "Resize RESOURCE_CREATE_2D" created
            0
        else
            let fbBytes = w * h * 4<bytes>
            let pages = bytesToPagesCeil (bytesI64 fbBytes)
            let fb = pageAllocContiguousK (int pages)
            let backing = if fb = kptrNull then kptrNull else pageAllocContiguousK (int pages)
            if backing = kptrNull then putS "[GPU-V] No resize framebuffer memory\n"
            else
                // Never place stale kernel pixels in the device's backing.
                let mutable off = 0<bytes>
                while off < fbBytes do
                    let n = min (256 * 1024<bytes>) (fbBytes - off)
                    kZero (kAdd fb off) n
                    kZero (kAdd backing off) n
                    off <- off + n
                    gpuYieldPoint ()
            if backing = kptrNull || not (vgpuAttach resource backing fbBytes && vgpuSetScanout resource w h) then
                if fb <> kptrNull then pageFreeContiguousK fb pages
                if not (vgpuReleaseResource resource backing pages) then vgpuSpare <- 0
                0
            else
                let previous = vgpuResource
                let oldFb = gpuFbK ()
                let oldBacking = vgpuBacking
                let oldPages = bytesToPagesCeil (int64 gpuFbWidth * int64 gpuFbHeight * 4L<bytes>)
                // Panic rendering may inspect the target after stopping this CPU.
                // A null target is safer than mixed old/new address and dimensions.
                gpuSetFb kptrNull
                vgpuResource <- resource
                vgpuPublishMode fb backing w h
                gpuDirtyClear ()
                pageFreeContiguousK oldFb oldPages
                vgpuSpare <- if vgpuReleaseResource previous oldBacking oldPages then previous else 0
                1

let vgpuDoSetMode w h bpp =
    vgpuLock ()
    let rc = vgpuSetModeLocked w h bpp
    vgpuUnlock ()
    rc

// Bind virtio-GPU backend (gpu_disp.fs dispatches on vgpuBound)
let mutable vgpuBound = 0
let virtioGpuBind () =
    let rc = vgpuBackendInit ()
    if rc = 1 then
        vgpuBound <- 1           // gpu_disp.fs dispatches to vgpuDo* (no closures)
        putS "[GPU-V] Bound\n"
    else
        putS "[GPU-V] Init failed\n"

// Plain framebuffer backend (std VGA / bochs-display, i.e. the BGA PCI id).
// Keep the mode firmware set up (UEFI GOP, read by gopReadInfo) when there is
// one: bochs-display has no legacy dispi ports, so a mode set through them
// would not take and the drawing would not match the scanout.  Without GOP
// info, program 1024x768 through the dispi ports (std VGA).
let swGpuBind () =
    if not (kIsNull (gpuFbK ())) && gpuFbWidth > 0 && gpuFbHeight > 0 && gpuFbStride >= gpuFbWidth * 4 then
        putS "[GPU-BGA] keeping the GOP mode\n"
    else
        bgaSetModeM bgaFb 1024 768
        gpuSetFb (kptrOf (int64 bgaFb))
        gpuFbWidth  <- bgaFbWidth
        gpuFbHeight <- bgaFbHeight
        gpuFbStride <- bgaFbWidth * 4
    gpuReady    <- 1
    putS "[GPU-BGA] Bound "
    putd gpuFbWidth
    putc 120
    putd gpuFbHeight
    putS " stride="
    putd gpuFbStride
    nl ()
#endif

