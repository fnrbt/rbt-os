[<AutoOpen>]
module GpuVirtioHost

module V = VirtioGpuWire
module D = DriverDevice

// Capability BARs may be above 4 GiB. Keep MMIO, CPU and DMA addresses distinct.
let mutable private vgpuCommon : MmioBase = mmioOf 0L
let mutable private vgpuDevice : MmioBase = mmioOf 0L
let mutable private vgpuNotify : MmioBase = mmioOf 0L
let mutable private vgpuNotifyMul = 0
let private vgpuQI = 4
let private vgpuCmdBufPages = 108<pages>  // 256 KiB request + 4 KiB resp + 4 KiB lock + 100 KiB retained/cache + 56 KiB contexts
let private vgpuCmdRespOff = 262144<bytes>
let private vgpuLockOff = 266240<bytes>
let private vgpuExportOff = 270336<bytes>  // never part of a DMA descriptor
let private vgpuContextOff = 372736<bytes> // nor is this
let mutable private vgpuCmdBuf : KPtr = kptrNull
let mutable private vgpuControlLive = false
let mutable private vgpuVirgl = false
let mutable private vgpuVirglInit = 0
let mutable private vgpuVenusVersion = 0
// A successful version query is not a Vulkan queue or an ICD.
let vgpuVenusInstanceVersion () = if vgpuControlLive then vgpuVenusVersion else 0
let vgpuUsesVirgl () = vgpuControlLive && vgpuVirgl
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

// Then the last composed desktop images: a count (0 = unknown) and, for each
// layer from back to front, its position, size, source position and device ID.
// While it is set, the desktop is the scanout, shows exactly these layers and
// holds the framebuffer around them. Guarded by vgpuLock.
let private vgpuFootprint () = kAdd (vgpuPending ()) gpuRegionBytes
let private vgpuFootprintMax = 96 // at least the compositor's Slices.Capacity
let private vgpuFootprintBytes = 4<bytes> + vgpuFootprintMax * 16<bytes>
let private vgpuFootprintRec i = kAdd (vgpuFootprint ()) (4<bytes> + i * 16<bytes>)

// The rest of the page is scratch for one composition: damage boxes, one for
// each dirty box and old layer, and then the disjoint boxes to upload. Two
// coordinates share a word: a mode has at most 8192 pixels on a side, and an
// image at most RENDER_GPU1_MAX_SIDE.
let private vgpuDamageMax = vgpuFootprintMax + gpuRegionBytes / 16<bytes>
let private vgpuDamageRec i = kAdd (vgpuFootprint ()) (vgpuFootprintBytes + i * 8<bytes>)
let private vgpuUploadMax =
    (vgpuExportOff - vgpuLockOff - 64<bytes> - 2 * gpuRegionBytes - vgpuFootprintBytes) / 8<bytes> - vgpuDamageMax
let private vgpuUploadRec i = vgpuDamageRec (vgpuDamageMax + i)
let private vgpuPack x y = x ||| (y <<< 16)
let private vgpuFootprintClear () = kWr32 (vgpuFootprint ()) 0<bytes> 0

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
        let mutable got = vgpuTryLock ()
        if not got && getMyPid () <> 0 then
            let mutable spin = 0
            while not got && spin < 8 do
                spinUs 25L<us>
                got <- vgpuTryLock ()
                spin <- spin + 1
        if not got then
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

// One device, one permanent actor window. Only scalar entry tokens may
// outlive the binding proc. All later calls run under the command-page lease.
let mutable private vgpuEntry = 0L
let mutable private vgpuRecord = 0L
let mutable private vgpuContext = 0L

let private vgpuFault () =
    vgpuControlLive <- false
    vgpuVirgl <- false
    vgpuEntry <- 0L
    0

let private vgpuCall key value =
    if vgpuEntry = 0L then 0
    else
        let result = rtActorInvoke vgpuEntry vgpuRecord vgpuContext (V.message key value)
        if V.key result <> 1 then vgpuFault () else V.value result

let private vgpuArgs a b c d e f =
    vgpuCall V.arg a |> ignore
    vgpuCall (V.arg + 1) b |> ignore
    vgpuCall (V.arg + 2) c |> ignore
    vgpuCall (V.arg + 3) d |> ignore
    vgpuCall (V.arg + 4) e |> ignore
    vgpuCall (V.arg + 5) f |> ignore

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

// Permit only GPU control records. In particular, never let a payload
// supply a guest-physical address, a descriptor length, or a render stream.
let private vgpuPrepare operation a b c d e f =
    if not vgpuControlLive || vgpuHead >= 0 then 0<bytes>
    else
        vgpuArgs a b c d e f
        let hdr = vgpuCall operation 0
        let op = V.opcode hdr
        let size = V.size hdr
        let flags = V.flags hdr
        let ctx = V.context hdr
        let context =
            if operation = V.bind || operation = V.unbind then b
            elif operation = V.submit || operation = V.upload || operation = V.readback then f
            else a
        if not (V.permits operation hdr context) then
            vgpuFault () |> ignore
            0<bytes>
        else
            let cmd = vgpuCmdBuf
            vgpuWriteHdr cmd op
            if flags &&& 1 <> 0 then vgpuFence ()
            kWr32 cmd 4<bytes> flags
            kWr32 cmd 16<bytes> ctx
            for i = 0 to (size - 24) / 4 - 1 do
                kWr32 cmd (24<bytes> + i * 4<bytes>) (vgpuCall V.read i)
            let id = kRd32 cmd 24<bytes>
            let second = kRd32 cmd 28<bytes>
            let mutable valid = vgpuControlLive
            if op = 0x106 then valid <- valid && id = a && second = 1 && kRd32 cmd 40<bytes> = b
            elif op = 0x107 then valid <- valid && id = a && second = 0
            elif op = 0x102 || op = 0x202 || op = 0x203 || op = 0x208 || op = 0x209 then
                valid <- valid && id = a && (op <> 0x208 || kRd64 cmd 32<bytes> = 0L)
            elif op = 0x101 then valid <- valid && id = a && second = 1 && kRd32 cmd 32<bytes> = b && kRd32 cmd 36<bytes> = c
            elif op = 0x103 then
                valid <- valid && id = 0 && second = 0 && kRd32 cmd 32<bytes> = b && kRd32 cmd 36<bytes> = c &&
                         kRd32 cmd 40<bytes> = 0 && kRd32 cmd 44<bytes> = a
            elif op = 0x104 || op = 0x105 then
                valid <- valid && id = b && second = c && kRd32 cmd 32<bytes> = d && kRd32 cmd 36<bytes> = e
                if op = 0x104 then valid <- valid && kRd32 cmd 40<bytes> = a
                else valid <- valid && kRd32 cmd 48<bytes> = a && kRd64 cmd 40<bytes> = int64 c * int64 f + int64 b * 4L
            elif op = 0x108 then valid <- valid && id = a
            elif op = 0x109 then valid <- valid && id = a && second = b
            elif op = 0x200 then valid <- valid && second = b && id >= 0 && id <= 64
            elif op = 0x204 then
                let lastLvl = kRd32 cmd 56<bytes>
                let lvlOk =
                    lastLvl = 0 ||
                    (b = RENDER_TARGET_TEX2D && (c = 1 || c = 67) && (d &&& 0xA) = 0xA &&
                     e >= 2 && f >= 2 && (e &&& (e - 1)) = 0 && (f &&& (f - 1)) = 0 && lastLvl > 0 && lastLvl <= 12)
                valid <- valid && id = a && second = b && kRd32 cmd 32<bytes> = c && kRd32 cmd 36<bytes> = d &&
                         kRd32 cmd 40<bytes> = e && kRd32 cmd 44<bytes> = f && kRd32 cmd 48<bytes> = 1 &&
                         kRd32 cmd 52<bytes> = (if b = RENDER_TARGET_CUBE then 6 else 1) &&
                         (b <> RENDER_TARGET_CUBE || e = f) &&
                         lvlOk && kRd32 cmd 60<bytes> = 0 && kRd32 cmd 64<bytes> = 0
            elif operation = V.readback && b = RENDER_TARGET_CUBE then valid <- false
            elif operation = V.upload && b = RENDER_TARGET_CUBE then
                // One face of a packed cube: c = side, d = face, e = bytes of one face.
                valid <- valid && c > 0 && d >= 0 && d < 6 && int64 e = int64 c * int64 c * 4L &&
                         id = 0 && second = 0 && kRd32 cmd 32<bytes> = d &&
                         kRd32 cmd 36<bytes> = c && kRd32 cmd 40<bytes> = c && kRd32 cmd 44<bytes> = 1 &&
                         kRd64 cmd 48<bytes> = int64 d * int64 e && kRd32 cmd 56<bytes> = a &&
                         kRd32 cmd 60<bytes> = 0 && kRd32 cmd 64<bytes> = c * 4 && kRd32 cmd 68<bytes> = e
            elif op = 0x205 || op = 0x206 then
                let buffer = b = RENDER_TARGET_BUFFER
                valid <- valid && id = 0 && second = 0 && kRd32 cmd 32<bytes> = 0 &&
                         kRd32 cmd 36<bytes> = (if buffer then e else c) && kRd32 cmd 40<bytes> = (if buffer then 1 else d) &&
                         kRd32 cmd 44<bytes> = 1 && kRd64 cmd 48<bytes> = 0L && kRd32 cmd 56<bytes> = a &&
                         kRd32 cmd 60<bytes> = 0 && kRd32 cmd 64<bytes> = (if buffer then e else c * 4) && kRd32 cmd 68<bytes> = e
            elif op = 0x10c then
                valid <- valid && id = V.blobId && second = 2 && kRd32 cmd 32<bytes> = 1 &&
                         kRd32 cmd 36<bytes> = 0 && kRd64 cmd 40<bytes> = 0L && kRd64 cmd 48<bytes> = 4096L
            elif operation = V.submit then valid <- valid && ctx = f && id = a
            elif op = 0x207 then
                // This one fixed boot probe is the only driver-supplied render stream.
                valid <- valid && id = 52 && kRd32 cmd 32<bytes> = 178 && kRd32 cmd 36<bytes> = 0 &&
                         kRd64 cmd 40<bytes> = 1L && kRd32 cmd 48<bytes> = V.blobId &&
                         kRd64 cmd 52<bytes> = 0L && kRd64 cmd 60<bytes> = 4096L &&
                         kRd32 cmd 68<bytes> = 137 && kRd32 cmd 72<bytes> = 1 && kRd64 cmd 76<bytes> = 1L
            if not valid then vgpuFault () |> ignore
            if vgpuControlLive then size * 1<bytes> else 0<bytes>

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

let private vgpuPost (reqLen: int<bytes>) (respLen: int<bytes>) =
    let chain = if vgpuControlLive then vgpuCall V.descriptor 0 else 0
    if not (D.canSubmit chain (int reqLen) (int respLen) (vgpuHead >= 0)) ||
       D.requestBytes chain <> int reqLen || D.responseBytes chain <> int respLen then
        vgpuFault () |> ignore
        false
    elif not (vgpuPublish (D.requestBytes chain * 1<bytes>) (D.responseBytes chain * 1<bytes>)) then false
    else
        vgpuExpires <- deadlineInMs 2000L<ms>
        true

// Don't recycle a descriptor on timeout or on a mismatched completion.
let private vgpuFinish (respLen: int<bytes>) =
    let qi = vgpuQI
    let respAddr = kAdd vgpuCmdBuf vgpuCmdRespOff
    let head = vgpuHead
    let used = vqPollUsed qi
    if used <> head || head < 0 then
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
        if D.completed head used (int len) 24 (int respLen) then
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
    else
        let status = vgpuFinish respLen
        if status <> 0 && vgpuCall V.complete status = 1 then status else vgpuFault ()

// Initial discovery may precede interrupt installation.
let private vgpuWaitBoot respLen =
    let mutable status = vgpuPoll respLen
    while status < 0 do
        cpuPause ()
        status <- vgpuPoll respLen
    status

let mutable private profVhostCmds = 0
let mutable private profVhostFnc = 0
let mutable private profVhostNdg = 0
let mutable private profVhostWaitUs = 0L
let mutable private profVhostSub3dN = 0
let mutable private profVhostSub3dUs = 0L
let mutable private profVhostLockUs = 0L
let mutable private profVhostUpUs = 0L
let mutable private profVhostSubmitUs = 0L

let private vgpuWait respLen =
    if vgpuCommandWake = 0<irqwait> || getMyPid () = 0 then vgpuWaitBoot respLen
    else
        let wt0 = nowUs ()
        let isFenced = (kRd32 vgpuCmdBuf 4<bytes> &&& 1) <> 0
        profVhostCmds <- profVhostCmds + 1
        if isFenced then profVhostFnc <- profVhostFnc + 1
        let mutable status = vgpuPoll respLen
        // Fast spin-poll before parking in syncUntil:
        // - Unfenced ctrl commands (CREATE_3D, ATTACH, BIND, UPLOAD, UNBIND, UNREF) complete
        //   in ~5-20 us on QEMU's ctrl thread; tight cpuPause + 5us spin avoids scheduler wakeup overhead.
        // - Fenced SUBMIT_3D polls up to ~960 us with progressive kicks to catch GPU completions
        //   without paying ~1.0-1.3 ms of scheduler/timer wakeup latency.
        if status < 0 then
            if isFenced && vgpuUsesVirgl () then
                let mutable spin = 0
                while status < 0 && spin < 24 do
                    spinUs 40L<us>
                    status <- vgpuPoll respLen
                    if status < 0 && (spin = 4 || spin = 8 || spin = 13 || spin = 19) then
                        if (kRd16 (vqGetK vgpuQI vqfUsedBase) 0<bytes> &&& 1) = 0 then
                            vqNotifyModernM vgpuCommon vgpuNotify vgpuNotifyMul 0
                            profVhostNdg <- profVhostNdg + 1
                    spin <- spin + 1
            else
                let mutable p = 0
                while status < 0 && p < 400 do
                    cpuPause ()
                    status <- vgpuPoll respLen
                    p <- p + 1
                let mutable spin = 0
                while status < 0 && spin < 20 do
                    spinUs 5L<us>
                    status <- vgpuPoll respLen
                    spin <- spin + 1
        // QEMU's VirGL backend polls GL fences only on a queue notification or
        // a 10 ms timer. Progressive microsecond nudges collect remaining completions.
        let mutable nudgeDelayUs =
            if status < 0 && vgpuUsesVirgl () && isFenced then 250L<us> else 0L<us>
        let mutable nudgeAt = if nudgeDelayUs > 0L<us> then deadlineInUs nudgeDelayUs else deadlineNever
        while status < 0 do
            syncUntil (WaitIrq vgpuCommandWake) (deadlineEarliest nudgeAt vgpuExpires) |> ignore
            status <- vgpuPoll respLen
            if status < 0 && deadlinePassed nudgeAt then
                // Respect VIRTQ_USED_F_NO_NOTIFY (split used flags, bit 0). The GPU
                // negotiates only low bits 0x19 and VERSION_1, never EVENT_IDX, so
                // this flag is authoritative.
                if (kRd16 (vqGetK vgpuQI vqfUsedBase) 0<bytes> &&& 1) = 0 then
                    vqNotifyModernM vgpuCommon vgpuNotify vgpuNotifyMul 0
                    profVhostNdg <- profVhostNdg + 1
                nudgeDelayUs <- min 2000L<us> (nudgeDelayUs * 2L)
                nudgeAt <- deadlineInUs nudgeDelayUs
        profVhostWaitUs <- profVhostWaitUs + int64 (nowUs () - wt0)
        status

let private vgpuCmd reqLen respLen =
    if vgpuPost reqLen respLen then vgpuWait respLen else 0

let private vgpuRect flushing resource x y w h =
    let op = if flushing then V.flush else V.transfer
    vgpuPrepare op resource x y w h (int vgpuPitch)

let private vgpuConfig action =
    if not (D.registerAllowed action V.deviceConfig 16) then vgpuFault ()
    elif action = D.read32 V.deviceConfig 0 || action = D.read32 V.deviceConfig 12 then
        regRd32 vgpuDevice (D.registerOffset action * 1<regoff>)
    elif action = D.acknowledge V.deviceConfig 4 then
        regWr32 vgpuDevice 4<regoff> 1
        1
    else vgpuFault ()

let private vgpuReportFailure (command: string) (response: int) =
    putS "[GPU-V] "
    putS command
    putS " failed, resp="
    putx32 response
    nl ()

let private vgpuResetBatch () =
    vgpuFootprintClear ()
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

let private vgpuAdvance active state =
    if state &&& (1 <<< 17) <> 0 then gpuRegionClear active
    struct (state &&& 65535, state &&& 65536 <> 0)

let private vgpuCompletePresent status =
    vgpuPresenting <- false
    let active = vgpuActive ()
    vgpuArgs vgpuIndex (gpuRegionCount active) (if vgpuFlushing then 1 else 0) vgpuRetries 0 0
    let state = vgpuCall V.present status
    if not vgpuControlLive || state < 0 then
        vgpuReportFailure "presentation stopped; retaining DMA" status
        vgpuControlLive <- false
        vgpuDue <- deadlineNever
    elif (state &&& 65535) >= gpuRegionCount active || state >>> 18 > 3 then
        vgpuFault () |> ignore
        vgpuDue <- deadlineNever
    elif state >>> 18 <> 0 then
        vgpuRetries <- state >>> 18
        vgpuDue <- deadlineInMs 16L<ms>
    else
        vgpuRetries <- 0
        let struct (index, flushing) = vgpuAdvance active state
        vgpuIndex <- index
        vgpuFlushing <- flushing
        vgpuDue <- deadlineInUs 0L<us>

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
            let length = vgpuRect vgpuFlushing vgpuResource x y (x1 - x) (y1 - y)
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
        vgpuFootprintClear ()
        let pending = vgpuPending ()
        for i = 0 to gpuDirtyCount () - 1 do
            let struct (x, y, x1, y1) = gpuDirtyBox i
            gpuRegionAdd pending x y x1 y1
        if not vgpuPresenting then vgpuStep ()
        vgpuUnlock ()
        1

let private vgpuMode op w h enabled =
    vgpuCall V.arg w |> ignore
    vgpuCall (V.arg + 1) h |> ignore
    let mode = vgpuCall op enabled
    let width = V.modeWidth mode
    let height = V.modeHeight mode
    // Bound the host allocation even if the provider returns a bad mode.
    if mode <> 0 && (width < 1 || height < 1 || width > 8192 || height > 8192) then
        vgpuControlLive <- false
        struct (0, 0)
    else struct (width, height)

let private vgpuValidMode w h =
    let struct (width, height) = vgpuMode V.validMode w h 1
    width <> 0 && width = w && height = h

let private vgpuGetDisplay () =
    let status = vgpuCmd (vgpuPrepare V.displayInfo 0 0 0 0 0 0) 408<bytes>
    if status = V.displayReply then
        let resp = kAdd vgpuCmdBuf vgpuCmdRespOff
        vgpuArgs (kRd32 resp 32<bytes>) (kRd32 resp 36<bytes>) (kRd32 resp 40<bytes>) 0 0 0
    status

let private vgpuCreate resource w h =
    vgpuCmd (vgpuPrepare V.createSurface resource w h 0 0 0) 24<bytes>

let private vgpuAttach resource (fb: KPtr) (fbBytes: int<bytes>) =
    let size = vgpuPrepare V.attach resource (int fbBytes) 0 0 0 0
    if size <> 0<bytes> then kWr64 vgpuCmdBuf 32<bytes> (dmaRaw (dmaOfKva fb))
    let status = vgpuCmd size 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "RESOURCE_ATTACH_BACKING" status
    status = vgpuOk

let private vgpuSetScanout resource w h =
    vgpuFootprintClear ()
    let status = vgpuCmd (vgpuPrepare V.scanout resource w h 0 0 0) 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "SET_SCANOUT" status
    status = vgpuOk

let private vgpuReleaseResource resource (fb: KPtr) (pages: int<pages>) =
    if not vgpuControlLive then false
    else
        let status = vgpuCmd (vgpuPrepare V.release resource 0 0 0 0 0) 24<bytes>
        if status <> vgpuOk then
            vgpuReportFailure "RESOURCE_UNREF (retaining backing)" status
            false
        else
            if fb <> kptrNull then pageFreeContiguousK fb pages
            true

let private vgpu3dFinish size =
    let status = vgpuCmd size 24<bytes>
    if status <> vgpuOk then vgpuReportFailure "3D command" status
    status = vgpuOk

// Only the host sends this, never at the driver's request. True = the device has
// confirmed, behind a fence, that it no longer uses the resource's guest pages.
let private vgpuDetachBacking resource =
    vgpu3dFinish (vgpuPrepare V.detachBacking resource 0 0 0 0 0)

let private vgpu3dCreateContext context init =
    vgpu3dFinish (vgpuPrepare V.createContext context init 0 0 0 0)

let private vgpu3dDestroyContext context =
    vgpu3dFinish (vgpuPrepare V.destroyContext context 0 0 0 0 0)

let private vgpu3dResource id target format bind width height =
    vgpu3dFinish (vgpuPrepare V.createResource id target format bind width height)

let private vgpu3dContextResource op context id =
    vgpu3dFinish (vgpuPrepare op id context 0 0 0 0)

let private vgpu3dBind context id = vgpu3dContextResource V.bind context id
let private vgpu3dUnbind context id = vgpu3dContextResource V.unbind context id

// The compositor's own context, kept across frames. It holds the desktop
// resource and, during one draw, the images of that draw. Guarded by vgpuLock.
let mutable private vgpuDesktopState = 0 // 0 = none, 1 = live, -1 = teardown failed: never reuse the ID
let mutable private vgpuDesktopBound = 0 // desktop resource attached to it, 0 = none

let private vgpuDesktopClose () =
    if vgpuDesktopState = 1 then
        if vgpuControlLive && vgpu3dDestroyContext V.desktopContext then
            vgpuDesktopState <- 0
            vgpuDesktopBound <- 0
        else
            vgpuDesktopState <- -1
            vgpuVirgl <- false
    vgpuDesktopState = 0

// Before a desktop resource is released: its ID will name another resource
// after the next resize. False = still attached, so keep the resource.
let private vgpuDesktopDetach resource =
    if vgpuDesktopBound <> resource then true
    elif vgpuDesktopState = 1 && vgpu3dUnbind V.desktopContext resource then
        vgpuDesktopBound <- 0
        true
    else vgpuDesktopClose ()

// One fenced SUBMIT_3D of `count` words from `start`. Append only the validated and
// rewritten stream, never a client pointer.
let private vgpu3dSubmitSlice context (words: int[]) (start: int) (count: int) =
    if start < 0 || count < 1 || count > RENDER_MAX_SUBMIT_BYTES / 4 || start > words.Length - count then false
    else
        let prefix = vgpuPrepare V.submit (count * 4) 0 0 0 0 context
        if prefix = 0<bytes> then false
        else
            for i = 0 to count - 1 do
                kWr32 vgpuCmdBuf (prefix + i * 4<bytes>) words.[start + i]
            vgpu3dFinish (prefix + count * 4<bytes>)

let private vgpu3dSubmit context (words: int[]) = vgpu3dSubmitSlice context words 0 words.Length

// A stream that renderPrepareReplay may have made longer than one command. Each slice
// has completed before the next is sent, and none follows a failed one: the caller
// must then destroy the context.
let private vgpu3dSubmitStream context (words: int[]) =
    let mutable at = 0
    let mutable good = words.Length > 0
    while good && at < words.Length do
        let count = renderNextSlice words at
        good <- vgpu3dSubmitSlice context words at count // refuses a count of 0
        at <- at + count
    good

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
                if baseAddr > 0L && V.vgpuShmWindowValid (int64 (barBytes bar)) offset length &&
                   baseAddr <= 0x7fffffffffffffffL - offset - 4095L then
                    let start = paddrOf (baseAddr + offset)
                    if pageMapIdentityRangeP start 4096 <> 0 then window <- mmioOf (int64 (kvaOfPaddr start))
        ptr <- pciRd8 bdf (cap + 1<regoff>) &&& 0xfc
        remaining <- remaining - 1
    window

// Discovery has a read grant for num_capsets, one isolated context/blob,
// and a five-dword reply view only while the host-visible map is live.
let private vgpuDiscover features window =
    let mutable action = vgpuCall V.discover (if window = mmioOf 0L then 0 else 1)
    let mutable budget = 2 * 256 + 16
    let mutable limit = 0
    let mutable capId = 0
    let mutable capSize = 0
    let mutable mapped = false
    let mutable replied = false
    let mutable closed = true
    let id = V.blobId
    let resp = kAdd vgpuCmdBuf vgpuCmdRespOff
    while vgpuControlLive && D.kind action <> 0 && budget > 0 do
        budget <- budget - 1
        let op = D.operand action
        let mutable status = 0
        if action = D.read32 V.deviceConfig 12 then
            limit <- vgpuConfig action
            status <- limit
        elif D.kind action = 11 && op < limit && op < 256 then
            status <- vgpuCmd (vgpuPrepare V.capsetInfo op 0 0 0 0 0) 40<bytes>
            capId <- 0
            if status = 0x1102 then
                capId <- kRd32 resp 24<bytes>
                capSize <- kRd32 resp 32<bytes>
                vgpuArgs capId (kRd32 resp 28<bytes>) capSize 0 0 0
        elif D.kind action = 12 && capId > 0 && (op &&& 255) = capId && capSize > 0 && capSize <= 4072 then
            status <- vgpuCmd (vgpuPrepare V.capset capId (op >>> 8) capSize 0 0 0) ((24 + capSize) * 1<bytes>)
            if status = 0x1103 && capSize >= 20 then
                vgpuArgs (kRd32 resp 24<bytes>) (kRd32 resp 36<bytes>) (kRd32 resp 40<bytes>) 0 0 0
            capId <- 0
        elif window = mmioOf 0L then vgpuFault () |> ignore
        elif action = V.clearReply && mapped then
            for i = 0 to 4 do regWr32 window (i * 4<regoff>) 0
            replied <- false
            status <- 1
        elif action = V.readReply && mapped && replied then
            for i = 0 to 4 do vgpuCall (V.arg + i) (regRd32 window (i * 4<regoff>)) |> ignore
            status <- 1
        elif action = V.command V.mapBlob && not mapped then
            status <- vgpuCmd (vgpuPrepare V.mapBlob id 0 0 0 0 0) 32<bytes>
            mapped <- status = 0x1106
        elif action = V.command V.venusVersion && mapped then
            status <- vgpuCmd (vgpuPrepare V.venusVersion id 0 0 0 0 0) 24<bytes>
            replied <- status = vgpuOk
        elif action = V.command V.unmapBlob && mapped then
            mapped <- false
            status <- vgpuCmd (vgpuPrepare V.unmapBlob id 0 0 0 0 0) 24<bytes>
            closed <- closed && status = vgpuOk
        elif D.kind action = 8 && not mapped then
            if op = V.createContext || op = V.destroyContext then
                status <- vgpuCmd (vgpuPrepare op 2 (if op = V.createContext then 4 else 0) 0 0 0 0) 24<bytes>
            elif op = V.bind || op = V.unbind || op = V.createBlob || op = V.release then
                status <- vgpuCmd (vgpuPrepare op id 2 0 0 0 0) 24<bytes>
            else vgpuFault () |> ignore
            if op = V.unbind || op = V.destroyContext || op = V.release then closed <- closed && status = vgpuOk
        else vgpuFault () |> ignore
        if vgpuControlLive then action <- vgpuCall V.resume status
    if action <> D.finish 1 || mapped then vgpuFault () |> ignore
    if vgpuControlLive then
        let caps = vgpuCall V.capabilities 0
        let version = vgpuCall V.version 0
        let init = caps &&& 255
        if init > 2 || (init > 0 && features &&& 16 = 0) then vgpuFault () |> ignore
        vgpuVirglInit <- init
        vgpuVirgl <- vgpuControlLive && features &&& 1 <> 0 && caps &&& 256 <> 0
        vgpuVenusVersion <- if closed && replied && vgpuControlLive then version else 0
        if replied then
            putS "[GPU-V] Venus instance version="
            putx32 vgpuVenusVersion
            nl ()

let private vgpu3dTransferBox op context id target w h byteSize =
    vgpu3dFinish (vgpuPrepare op id target w h byteSize context)

// All six faces, packed in order in the attached backing. Each has its own fence, and
// none follows a failed one.
let private vgpu3dUploadCube context id side (byteSize: int) =
    let faceBytes = byteSize / 6
    let mutable face = 0
    let mutable good = side > 0 && int64 byteSize = int64 side * int64 side * 24L
    while good && face < 6 do
        good <- vgpu3dTransferBox V.upload context id RENDER_TARGET_CUBE side face faceBytes
        face <- face + 1
    good

let private vgpuCopyGrant upload buf start staging (bytes: int<bytes>) =
    let mutable pos = 0
    while pos < int bytes do
        let count = min (int bytes - pos) (bufSpan buf (start + pos))
        let client = bufAtPtr buf (start + pos) count
        let device = kAdd staging (pos * 1<bytes>)
        if upload then kCopy device client (count * 1<bytes>)
        else kCopy client device (count * 1<bytes>)
        pos <- pos + count

// Host textures behind persistent Gpu/1 attachments, and the immutable vertex and
// index buffers behind geometry leases. Stored in dedicated pages at vgpuCacheOff.
// Every change happens under vgpuLock.
//   record: 0 device ID (0 = free, -1 = release failed, never reuse the record),
//           4 owner (-1 = expired, not yet released)
let private vgpuCacheOff = vgpuExportOff + 2112<bytes> // 64 + 32 * 64
let private vgpuCacheSlots = 12288                     // fits in 100 KiB export+cache region
let mutable private vgpuCacheFreeCount = vgpuCacheSlots
let mutable private vgpuCacheNeedsReap = false

let private vgpuCacheRec i = kAdd vgpuCmdBuf (vgpuCacheOff + i * 8<bytes>)

// Device IDs are issued in sequence, so probing from the ID's own slot usually
// hits at once. Only a miss reads the whole table.
let private vgpuCacheSeek (id: int) (wanted: int) =
    let mutable found = -1
    let mutable i = id % vgpuCacheSlots
    let mutable left = vgpuCacheSlots
    while left > 0 && found < 0 do
        if kRd32 (vgpuCacheRec i) 0<bytes> = wanted then found <- i
        i <- if i + 1 = vgpuCacheSlots then 0 else i + 1
        left <- left - 1
    found

let private vgpuCacheFind (id: int) = if id > 0 then vgpuCacheSeek id id else -1

let private vgpuCacheFree () = vgpuCacheFreeCount

// Host contexts kept across the submissions of one granted render client. Raw
// memory shared by all procs, in its own page; every change is under vgpuLock.
//   record i, for context V.firstContext + i:
//     0 state, 4 owner, 8 serial (i64)
//   then one word per texture record above: the context it is attached to, or 0
//   then one upload buffer record per context, described below
// The client's table holds the ID and serial. A serial is issued once, so a
// recycled ID, or a table from before a reset, cannot name another's context.
let private vgpuContextFree = 0
let private vgpuContextLive = 1
let private vgpuContextRetired = 2   // revoked, not yet destroyed
let private vgpuContextLost = -1     // teardown failed: never reuse the ID
let mutable private vgpuContextSerial = 0L // survives a device reset
let mutable private vgpuContextCount = 0   // records that are not free

let private vgpuContextRec i = kAdd vgpuCmdBuf (vgpuContextOff + i * 16<bytes>)
let private vgpuCacheContext i =
    kAdd vgpuCmdBuf (vgpuContextOff + V.contextSlots * 16<bytes> + i * 4<bytes>)

// Does this client still own the live context it names?
let private vgpuContextValid (conn: RenderClientTable) =
    let i = conn.ContextId - V.firstContext
    if kIsNull vgpuCmdBuf || conn.ContextSerial <= 0L || i < 0 || i >= V.contextSlots then false
    else
        let r = vgpuContextRec i
        kRd32 r 0<bytes> = vgpuContextLive && kRd32 r 4<bytes> = bufMe () &&
        kRd64 r 8<bytes> = conn.ContextSerial

// The ID of a free context, or 0.
let private vgpuContextPick () =
    let mutable found = 0
    let mutable i = 0
    while i < V.contextSlots && found = 0 do
        if kRd32 (vgpuContextRec i) 0<bytes> = vgpuContextFree then found <- V.firstContext + i
        i <- i + 1
    found

let private vgpuContextForget (conn: RenderClientTable) =
    conn.ContextId <- 0
    conn.ContextSerial <- 0L
    conn.Replay <- renderEmptyReplay ()

let private vgpuContextOpen (conn: RenderClientTable) id =
    vgpuContextForget conn
    if not (vgpu3dCreateContext id vgpuVirglInit) then false
    else
        vgpuContextSerial <- vgpuContextSerial + 1L
        let r = vgpuContextRec (id - V.firstContext)
        kWr32 r 4<bytes> (bufMe ())
        kWr64 r 8<bytes> vgpuContextSerial
        kWr32 r 0<bytes> vgpuContextLive
        vgpuContextCount <- vgpuContextCount + 1
        conn.ContextId <- id
        conn.ContextSerial <- vgpuContextSerial
        true

// The vertex buffer a kept context reuses, with DMA pages of its own. It stays
// attached to that context and is uploaded in full by each draw that uses it.
//   record: 0 device ID (0 = none, -1 = release failed: its pages stay allocated),
//           4 bytes, 8 bind mask, 16 backing, 24 context serial (i64)
// The record owns the pages from the resource's creation until its confirmed unref.
let private vgpuBufferOff = vgpuContextOff + V.contextSlots * 16<bytes> + vgpuCacheSlots * 4<bytes>
let private vgpuBufferTotal = 16 * 1024 * 1024 // DMA bytes, over all contexts

let private vgpuBufferRec context = kAdd vgpuCmdBuf (vgpuBufferOff + (context - V.firstContext) * 32<bytes>)
let private vgpuBufferPages (bytes: int) = bytesToPagesCeil (int64 bytes * 1L<bytes>)

// DMA bytes held for one context, including pages that could not be released.
let private vgpuBufferHeld context =
    let r = vgpuBufferRec context
    if kRd32 r 0<bytes> = 0 then 0 else int (vgpuBufferPages (kRd32 r 4<bytes>)) * 4096

// The submission's only backed resource, if that is a fully uploaded vertex
// buffer, or -1. A readback has backing too, so there is none.
let private vgpuBufferPick (resources: RenderUser3dResource[]) (sliceOff: int[]) =
    let mutable found = -1
    let mutable backed = 0
    for i = 0 to resources.Length - 1 do
        if sliceOff.[i] >= 0 then
            backed <- backed + 1
            found <- i
    if backed <> 1 then -1
    else
        let r = resources.[found]
        // A negative offset is a lease, which has a resource of its own.
        if r.Target = RENDER_TARGET_BUFFER && r.UploadOffset >= 0 && r.Bind &&& RENDER_BIND_VERTEX_BUFFER <> 0 &&
           r.Width = r.ByteSize && r.UploadBytes = r.ByteSize && r.ByteSize <= RENDER_GPU1_MAX_BUFFER_BYTES then found
        else -1

// Does the client's valid context hold a buffer big enough for this upload?
let private vgpuBufferMatches (conn: RenderClientTable) (r: RenderUser3dResource) =
    let e = vgpuBufferRec conn.ContextId
    kRd32 e 0<bytes> > 0 && kRd32 e 4<bytes> >= r.ByteSize && (kRd32 e 8<bytes> &&& r.Bind) = r.Bind &&
    kRd64 e 24<bytes> = conn.ContextSerial

// May this context keep a new buffer, in place of any it has now?
let private vgpuBufferFits context (bytes: int) =
    let mutable total = int (vgpuBufferPages bytes) * 4096
    for other = V.firstContext to V.firstContext + V.contextSlots - 1 do
        if other <> context then total <- total + vgpuBufferHeld other
    kRd32 (vgpuBufferRec context) 0<bytes> >= 0 && total <= vgpuBufferTotal

let private vgpuBufferStore (conn: RenderClientTable) id (allocBytes: int) (allocBind: int) (backing: KPtr) =
    let e = vgpuBufferRec conn.ContextId
    kWr32 e 4<bytes> allocBytes
    kWr32 e 8<bytes> allocBind
    kWrPtr e 16<bytes> backing
    kWr64 e 24<bytes> conn.ContextSerial
    kWr32 e 0<bytes> id

// Release a buffer that its context no longer has. False = its pages stay allocated.
let private vgpuBufferRelease context =
    let r = vgpuBufferRec context
    let id = kRd32 r 0<bytes>
    if id = 0 then true
    elif id > 0 && vgpuReleaseResource id (kRdPtr r 16<bytes>) (vgpuBufferPages (kRd32 r 4<bytes>)) then
        kZero r 32<bytes>
        true
    else
        kWr32 r 0<bytes> (-1)
        vgpuVirgl <- false
        false

// The guest pages of the one submission whose teardown the device did not confirm.
// That failure stops VirGL for good, so there is never a second one. No context's
// buffer record names these pages. Only vgpuFreeAfterReset may free them.
let mutable private vgpuQuarantineBacking : KPtr = kptrNull
let mutable private vgpuQuarantinePages = 0<pages>

// `pages` counts only what the submission itself still owns: 0 if a context's buffer
// record has taken the backing.
let private vgpuQuarantine (backing: KPtr) (pages: int<pages>) =
    // Never lose the first pages. Others would just stay allocated.
    if pages > 0<pages> && kIsNull vgpuQuarantineBacking then
        vgpuQuarantineBacking <- backing
        vgpuQuarantinePages <- pages

// Only after the device has acknowledged a reset: it then has no context, no resource
// and no use for guest pages. Free those that the 3D records and a failed submission
// still own, and the command page with the records. Context serials and device IDs go
// on counting, so nothing from before the reset can name anything after it.
let private vgpuFreeAfterReset () =
    vgpuDesktopState <- 0
    vgpuDesktopBound <- 0
    vgpuContextCount <- 0
    vgpuCacheFreeCount <- vgpuCacheSlots
    vgpuCacheNeedsReap <- false
    if not (kIsNull vgpuQuarantineBacking) then
        let backing = vgpuQuarantineBacking
        let pages = vgpuQuarantinePages
        vgpuQuarantineBacking <- kptrNull
        vgpuQuarantinePages <- 0<pages>
        pageFreeContiguousK backing pages
    if not (kIsNull vgpuCmdBuf) then
        for context = V.firstContext to V.firstContext + V.contextSlots - 1 do
            let r = vgpuBufferRec context
            if kRd32 r 0<bytes> <> 0 then
                pageFreeContiguousK (kRdPtr r 16<bytes>) (vgpuBufferPages (kRd32 r 4<bytes>))
        pageFreeContiguousK vgpuCmdBuf vgpuCmdBufPages
        vgpuCmdBuf <- kptrNull

// Take the buffer out of a context that lives on. After a failure the caller must
// close the context, which releases a buffer that is still attached.
let private vgpuBufferEvict context =
    vgpu3dUnbind context (kRd32 (vgpuBufferRec context) 0<bytes>) && vgpuBufferRelease context

// Destroy a context, which detaches everything from it, and release its buffer.
// True = the context is gone.
let private vgpuContextClose id =
    let r = vgpuContextRec (id - V.firstContext)
    if vgpuTakeControl () && vgpu3dDestroyContext id then
        for i = 0 to vgpuCacheSlots - 1 do
            if kRd32 (vgpuCacheContext i) 0<bytes> = id then kWr32 (vgpuCacheContext i) 0<bytes> 0
        kWr32 r 4<bytes> 0
        kWr64 r 8<bytes> 0L
        kWr32 r 0<bytes> vgpuContextFree
        vgpuContextCount <- vgpuContextCount - 1
        vgpuBufferRelease id |> ignore
        true
    else
        // The device may still use the buffer, so its pages are never freed.
        let buffer = vgpuBufferRec id
        if kRd32 buffer 0<bytes> <> 0 then kWr32 buffer 0<bytes> (-1)
        kWr32 r 0<bytes> vgpuContextLost
        vgpuVirgl <- false
        false

// Revoke a client's context. vgpuContextReapLocked destroys it when the queue is
// available. What the client believed about its contents dies here.
let private vgpuContextDrop (conn: RenderClientTable) =
    if vgpuContextValid conn then
        kWr32 (vgpuContextRec (conn.ContextId - V.firstContext)) 0<bytes> vgpuContextRetired
    vgpuContextForget conn

// Before a texture is released. False = it may still be attached: keep it.
let private vgpuCacheDetach i id =
    let context = kRd32 (vgpuCacheContext i) 0<bytes>
    if context = 0 then true
    elif kRd32 (vgpuContextRec (context - V.firstContext)) 0<bytes> <= 0 then false
    elif vgpu3dUnbind context id then
        kWr32 (vgpuCacheContext i) 0<bytes> 0
        true
    else vgpuContextClose context

let private vgpuCacheRecord id =
    let i = vgpuCacheSeek id 0
    if i >= 0 then
        kWr32 (vgpuCacheContext i) 0<bytes> 0
        kWr32 (vgpuCacheRec i) 4<bytes> (bufMe ())
        kWr32 (vgpuCacheRec i) 0<bytes> id
        vgpuCacheFreeCount <- vgpuCacheFreeCount - 1
    i >= 0

// Expire a texture. vgpuCacheReapLocked releases it when the queue is available.
let private vgpuCacheRetire (id: int) : unit =
    if id > 0 && not (kIsNull vgpuCmdBuf) then
        let i = vgpuCacheFind id
        if i >= 0 then
            kWr32 (vgpuCacheRec i) 4<bytes> (-1)
            vgpuCacheNeedsReap <- true

// An immutable vertex or index buffer named by a key. Its first submission uploads
// all of it and detaches its guest pages; later ones upload nothing.
let private vgpuIsLease (r: RenderUser3dResource) = r.Target = RENDER_TARGET_BUFFER && r.UploadOffset < 0

// Check planned leases against the raw records, before any table changes. A key
// whose resource is gone, or is not this proc's, is a miss, and stays as it is.
let private vgpuLeaseCheck (seam: RenderTable) (client: int) (resources: RenderUser3dResource[]) : int =
    let mutable rc = RENDER_OK
    for i = 0 to resources.Length - 1 do
        let r = resources.[i]
        if rc = RENDER_OK && vgpuIsLease r then
            let key = renderCacheKey r
            let device = renderCacheDevice seam client key
            if key = 0 || not seam.Clients.[client].ContextGranted then rc <- RENDER_ERR_BAD_ARG
            elif r.UploadBytes = 0 then
                let slot = vgpuCacheFind device
                if slot < 0 || kRd32 (vgpuCacheRec slot) 4<bytes> <> bufMe () then rc <- RENDER_ERR_LEASE_MISS
            elif device <> 0 then rc <- RENDER_ERR_BAD_HANDLE
            elif r.UploadBytes <> r.ByteSize || renderLeaseSourceOffset resources i < 0 then rc <- RENDER_ERR_BAD_BOUNDS
    rc

// Unref a lease that may still have guest pages, and settle its record here, so
// that the reaper never sees it. False = the device may still use the pages: the
// caller must not free them, and the record is lost.
let private vgpuLeaseAbandon id =
    let freed = vgpuReleaseResource id kptrNull 0<pages>
    let slot = vgpuCacheFind id
    if slot >= 0 then
        if freed then
            kWr32 (vgpuCacheContext slot) 0<bytes> 0
            kWr32 (vgpuCacheRec slot) 4<bytes> 0
            vgpuCacheFreeCount <- vgpuCacheFreeCount + 1
        kWr32 (vgpuCacheRec slot) 0<bytes> (if freed then 0 else -1)
    freed

let private vgpuRetireRelease (info: RenderReleaseInfo) =
    if info.DeviceId <> 0 && info.HadPendingDma then
        putS "[VIRGL] retired resource with pending DMA id="
        putd info.DeviceId
        nl ()

let vgpuRetireRenderClient (seam: RenderTable) (client: int) =
    // Only a Gpu/1 submission, which holds vgpuLock, can have any of these.
    if client >= 0 && client < seam.Clients.Length then
        vgpuContextDrop seam.Clients.[client]
        seam.Clients.[client].ContextGranted <- false
    renderCacheDrop seam client vgpuCacheRetire |> ignore
    let count = renderRetireClient seam client vgpuRetireRelease
    if count > 0 then
        putS "[VIRGL] retired client "
        putd client
        putS " resources="
        putd count
        nl ()
    count

// Render targets kept alive on the host GPU after their submission. They have
// no guest backing, so there is never DMA memory to pin or to free early. The
// table is raw memory shared by all procs; every change happens under vgpuLock.
//   header: 0 last session (i64), 8 last serial (i64), 16 watch on revocations
//           of live images, to the end of the header
//   record: 0 state, 4 buffer, 8 serial (i64), 16 session (i64), 24 ticket,
//           28 device ID, 32 VirGL format, 36 width, 40 height, 44 owner
// A serial names one retained image forever. It is also stamped into the
// buffer's metadata, so a recycled buffer handle cannot revive a dead image.
let private vgpuExportSlots = 32
let private vgpuExportPerOwner = 8         // images one proc may hold, over all its sessions
let private vgpuExportOwnerBytes = 268435456L // and their total size: 256 MiB
let private vgpuExportFirstId = 0x40000000 // seam-local transient IDs stay below
let private vgpuExportIds = 0x3ffffffe     // the last one precedes V.blobId
let private vgpuExportFree = 0
let private vgpuExportPending = 1          // has a ticket, not yet redeemed
let private vgpuExportLive = 2             // named by a buffer capability
let private vgpuExportRetired = 3          // revoked, host resource not yet released
let private vgpuExportLost = 4             // release failed: never reuse the record

let private vgpuExportTable () = kAdd vgpuCmdBuf vgpuExportOff
let private vgpuExportRec i = kAdd (vgpuExportTable ()) (64<bytes> + i * 64<bytes>)

// A standard runtime watch: its generation is at 8. Setup checks that it fits.
let private vgpuExportWatchMax = 48<bytes>
let private vgpuExportWatch () = kAdd (vgpuExportTable ()) 16<bytes>

let private vgpuExportNext (off: int<bytes>) =
    let next = kRd64 (vgpuExportTable ()) off + 1L
    kWr64 (vgpuExportTable ()) off next
    next

// A device ID that no other resource ever had, or 0 when they are used up. It
// is spent even if the resource is never created. The count is not in the table,
// which a device reset clears: a key from before it must not name a new resource.
let mutable private vgpuExportIssued = 0

let private vgpuExportNextDevice () =
    let issued = vgpuExportIssued
    if issued >= vgpuExportIds then 0
    else
        vgpuExportIssued <- issued + 1
        vgpuExportFirstId + issued

let private vgpuExportStamp buf =
    ipcLock bufLock
    let e = bufCheck buf
    let serial = if kIsNull e then 0L else (bufEnt e).Meta0
    ipcUnlock bufLock
    serial

// Class of a buffer made by vgpuTakeImage. It does not fit in 32 bits, so the
// generic bufMetaSet cannot forge it, though a holder could overwrite it.
// Revocation leaves it alone, so that a dead image is not taken for pixels;
// the allocator clears it when the table entry is reused.
let private vgpuImageMark = 0x56475055494D4731L

let private vgpuExportSetStamp buf (serial: int64) =
    ipcLock bufLock
    let e = bufCheck buf
    if not (kIsNull e) then
        let mutable b = bufEnt e
        b.Meta0 <- serial
        b.Meta1 <- vgpuImageMark
    ipcUnlock bufLock

// Is this buffer an image token, live or revoked, rather than pixels? This is
// a classification and NOT an authorization: only vgpuImageFits and the locked
// lookup accept an image. Like bufLen it takes no lock. The mark is written
// before the handle leaves the driver, and is stable while a reference is held.
let vgpuIsImage (buf: int) : bool =
    let e = bufCheck buf
    not (kIsNull e) && (bufEnt e).Meta1 = vgpuImageMark

// Require a reference already held by this proc. The generic accessors would
// accept a pending grant, or infer a transfer in the legacy audit mode.
let private vgpuExportHeld buf (serial: int64) =
    ipcLock bufLock
    let e = bufCheck buf
    let mutable held = false
    if not (kIsNull e) && (bufEnt e).Meta0 = serial then
        let me = bufMe ()
        let mutable i = bufEHolders e
        while i <> 0 && not held do
            let a = bufHR (i - 1)
            held <- bufHSerial a = me && bufHeld a > 0
            i <- bufHNextOf a
    ipcUnlock bufLock
    held

let private vgpuExportOwnerGone owner =
    ipcLock bufLock
    let gone = owner > 0 && not (bufDestinationLive owner)
    ipcUnlock bufLock
    gone

// Revoke authority first. The host resource goes when the queue is available.
let private vgpuExportRetire r =
    kWr32 r 0<bytes> vgpuExportRetired
    kWr32 r 4<bytes> 0

// Destroy revoked contexts, and those whose worker exited without cleanup. This
// goes before the textures, which are then detached already.
let private vgpuContextReapLocked () =
    let mutable left = vgpuContextCount
    let mutable i = 0
    while left > 0 && i < V.contextSlots do
        let r = vgpuContextRec i
        let state = kRd32 r 0<bytes>
        if state <> vgpuContextFree then
            left <- left - 1
            if (state = vgpuContextRetired || (state = vgpuContextLive && vgpuExportOwnerGone (kRd32 r 4<bytes>))) &&
               vgpuTakeControl () then
                vgpuContextClose (V.firstContext + i) |> ignore
        i <- i + 1

// Release expired persistent textures, and those whose worker exited without
// cleanup. Records of one worker are mostly adjacent, so look it up only once.
let private vgpuCacheReapLocked () =
    if vgpuCacheNeedsReap && not (kIsNull vgpuCmdBuf) then
        vgpuCacheNeedsReap <- false
        let mutable lastOwner = 0
        let mutable lastGone = false
        for i = 0 to vgpuCacheSlots - 1 do
            let r = vgpuCacheRec i
            let id = kRd32 r 0<bytes>
            if id > 0 then
                let owner = kRd32 r 4<bytes>
                if owner > 0 && owner <> lastOwner then
                    lastOwner <- owner
                    lastGone <- vgpuExportOwnerGone owner
                if (owner < 0 || (owner > 0 && lastGone)) && vgpuTakeControl () then
                    if vgpuCacheDetach i id && vgpuReleaseResource id kptrNull 0<pages> then
                        kWr32 r 4<bytes> 0
                        kWr32 r 0<bytes> 0
                        vgpuCacheFreeCount <- vgpuCacheFreeCount + 1
                    else
                        kWr32 r 0<bytes> (-1)
                        vgpuVirgl <- false

// Drop images whose buffer has no reference left, and tickets whose issuer
// exited. Touch the control queue only if there is something to release.
let private vgpuExportReapLocked () =
    vgpuContextReapLocked ()
    vgpuCacheReapLocked ()
    if not (kIsNull vgpuCmdBuf) then
        for i = 0 to vgpuExportSlots - 1 do
            let r = vgpuExportRec i
            let state = kRd32 r 0<bytes>
            if (state = vgpuExportPending && vgpuExportOwnerGone (kRd32 r 44<bytes>)) ||
               (state = vgpuExportLive && vgpuExportStamp (kRd32 r 4<bytes>) <> kRd64 r 8<bytes>) then
                vgpuExportRetire r
            if kRd32 r 0<bytes> = vgpuExportRetired && vgpuTakeControl () then
                if vgpuReleaseResource (kRd32 r 28<bytes>) kptrNull 0<pages> then
                    kWr32 r 0<bytes> vgpuExportFree
                else
                    kWr32 r 0<bytes> vgpuExportLost
                    vgpuVirgl <- false

// Retire this session's records in the given state, or all of them for -1. If any
// was live, wake the observers of vgpuImageRevocations once, after the last of them.
let private vgpuExportRevoke (session: int64) only =
    let mutable revoked = false
    for i = 0 to vgpuExportSlots - 1 do
        let r = vgpuExportRec i
        let state = kRd32 r 0<bytes>
        if (state = vgpuExportPending || state = vgpuExportLive) &&
           (only < 0 || state = only) && kRd64 r 16<bytes> = session then
            vgpuExportRetire r
            if state = vgpuExportLive then revoked <- true
    if revoked then
        let row = vgpuExportWatch ()
        kWr64 row 8<bytes> (kRd64 row 8<bytes> + 1L)
        rtWatchWake row

// Fires after redeemed images were revoked explicitly, not when a ticket ends or a
// last reference goes. It samples the generation now, so an observer must make the
// event before it checks its images, or it can miss a revocation in between. The
// table is permanent once setup has succeeded, so this takes no vgpuLock.
let internal vgpuImageRevocations () : Event =
    if kIsNull vgpuCmdBuf then Never
    else
        let row = vgpuExportWatch ()
        WatchChanged(row, kRd64 row 8<bytes>)

// A free record, or -1 when the table or the calling proc's share is full. The
// share covers all its sessions, so opening more of them gains nothing. This
// session's pending image does not count: a successful submission replaces it.
let private vgpuExportSlot (session: int64) (width: int) (height: int) =
    let owner = bufMe ()
    let mutable free = -1
    let mutable held = 0
    let mutable bytes = int64 width * int64 height * 4L
    for i = 0 to vgpuExportSlots - 1 do
        let r = vgpuExportRec i
        let state = kRd32 r 0<bytes>
        if state = vgpuExportFree then
            if free < 0 then free <- i
        elif kRd32 r 44<bytes> = owner &&
             (state = vgpuExportLive || (state = vgpuExportPending && kRd64 r 16<bytes> <> session)) then
            held <- held + 1
            bytes <- bytes + int64 (kRd32 r 36<bytes>) * int64 (kRd32 r 40<bytes>) * 4L
    if held >= vgpuExportPerOwner || bytes > vgpuExportOwnerBytes then -1 else free

// One command that runs clear before anything in stream.
let private vgpuPrepend (clear: int[]) (stream: int[]) =
    let words = Array.zeroCreate<int> (clear.Length + stream.Length)
    for i = 0 to clear.Length - 1 do words.[i] <- clear.[i]
    for i = 0 to stream.Length - 1 do words.[clear.Length + i] <- stream.[i]
    words

// Trusted compositor only, with vgpuLock held and a layer plan that already
// passed vgpuImageFits: struct (device ID, VirGL format, width, height).
let private vgpuImageLookupLocked (buf: int) : struct (int * int * int * int) =
    let mutable found = -1
    if buf > 0 && vgpuIsVirglReady () && not (kIsNull vgpuCmdBuf) then
        for i = 0 to vgpuExportSlots - 1 do
            let r = vgpuExportRec i
            if kRd32 r 0<bytes> = vgpuExportLive && kRd32 r 4<bytes> = buf &&
               vgpuExportStamp buf = kRd64 r 8<bytes> then found <- i
    if found < 0 then struct (0, 0, 0, 0)
    else
        let r = vgpuExportRec found
        struct (kRd32 r 28<bytes>, kRd32 r 32<bytes>, kRd32 r 36<bytes>, kRd32 r 40<bytes>)

// Generic, capability-bounded VirGL3D userland submission seam (NO shader compiler in driver).
// A nonnegative outputIdx names a render target created under the driver-owned
// outputId, which survives a successful submission and no other outcome.
// Client supplies resource descriptors using logical ClientResId values, a compiled VirGL3D
// command stream, optional upload/readback client buf grants, and optional readbackResIdx.
// Every resource handle, packet header, opcode, object handle, shader stage, and resource ID
// is validated fail-closed before touching the device. ClientResIds are rewritten in a private
// buffer to per-client driver-owned device IDs. Returns RENDER_OK (0) or negative RENDER_ERR_*.
// A descriptor naming a persistent key binds that texture instead of a new one. A key's first
// submission creates and zeroes it, and keeps it only if that whole submission succeeds.
// A geometry lease is a buffer with such a key. Its first submission uploads all of it and
// detaches its guest pages before the client's stream runs, instead of zeroing it.
// A client with ContextGranted runs in a host context of its own, which outlives every
// successful submission and no failed one. All others get a new context each time.
// That context also keeps the last vertex buffer that was its submission's only backed
// resource. A later one of the same shape skips its setup and release, not its upload.
let mutable private vgpuProfN = 0
let mutable private vgpuProfValUs = 0L
let mutable private vgpuProfRepUs = 0L
let mutable private vgpuProfDevUs = 0L
let mutable private vgpuProfSubUs = 0L

let private vgpuSubmitUser3dForUnlocked
    (seam: RenderTable)
    (client: int)
    (resources: RenderUser3dResource[])
    (words: int[])
    (uploadBuf: int)
    (readbackBuf: int)
    (readbackResIdx: int)
    (outputIdx: int)
    (outputId: int)
    : int =
    let nRes = resources.Length
    if not vgpuVirgl || not (vgpuTakeControl ()) then RENDER_ERR_RETIRED
    elif nRes < 1 || nRes > renderUser3dLimit seam client then RENDER_ERR_BAD_ARG
    elif words.Length < 1 || words.Length > RENDER_MAX_STREAM_BYTES / 4 then RENDER_ERR_BAD_BOUNDS
    else
        let uploadLen = if uploadBuf <> 0 && bufRefs uploadBuf > 0 then bufLen uploadBuf else 0
        let rbLen = if readbackBuf <> 0 then bufLen readbackBuf else 0
        let sliceOff = Array.create nRes -1
        let struct (planned, backingBytes) =
            renderPlanUser3d seam client resources (int64 uploadLen) readbackResIdx outputIdx sliceOff
        let mutable err = planned
        if err = RENDER_OK && readbackResIdx >= 0 then
            if readbackBuf = 0 || bufRefs readbackBuf < 1 then err <- RENDER_ERR_BAD_ARG
            elif rbLen < resources.[readbackResIdx].ByteSize then err <- RENDER_ERR_BAD_BOUNDS
        if err = RENDER_OK then err <- vgpuLeaseCheck seam client resources
        let mutable valid = err = RENDER_OK
        if not valid then err
        else
            // -1 = no handle: a scoped persistent texture needs none.
            let handles = Array.create nRes -1
            let deviceIds = Array.create nRes 0
            // Persistent textures and leases: any key, a key's first use, and whether
            // that first use has a host resource that a failure must expire.
            let cached = Array.create nRes false
            let fresh = Array.create nRes false
            let made = Array.create nRes false
            let mutable freshCount = 0
            let mutable k = 0
            while valid && k < nRes do
                let r = resources.[k]
                if renderNeedsHandle seam client r then
                    let req =
                        { Target = r.Target
                          Format = r.Format
                          Bind = r.Bind
                          Width = r.Width
                          Height = r.Height
                          ByteSize = r.ByteSize }
                    let struct (rc, h) = renderCreateGpu1 seam client req 0
                    if rc <> RENDER_OK then
                        valid <- false; err <- rc
                    else
                        handles.[k] <- h
                        deviceIds.[k] <- renderDeviceId seam client h
                        // Never let a transient ID name another client's retained image.
                        if deviceIds.[k] >= vgpuExportFirstId then
                            valid <- false; err <- RENDER_ERR_GEN_EXHAUSTED
                if valid then
                    if k = outputIdx then deviceIds.[k] <- outputId
                    elif renderCacheKey r <> 0 then
                        cached.[k] <- true
                        let existing = renderCacheDevice seam client (renderCacheKey r)
                        if existing <> 0 then deviceIds.[k] <- existing
                        else
                            fresh.[k] <- true
                            freshCount <- freshCount + 1
                            deviceIds.[k] <- vgpuExportNextDevice ()
                            if deviceIds.[k] = 0 then
                                valid <- false; err <- RENDER_ERR_GEN_EXHAUSTED
                k <- k + 1
            // The lock is held, so these records are still free when needed.
            if valid && freshCount > 0 && freshCount > vgpuCacheFree () then
                putS "[VIRGL-ERR] TABLE_FULL: vgpuCacheFree fresh="; putd freshCount; nl ()
                valid <- false; err <- RENDER_ERR_TABLE_FULL
            let destroyHandles () =
                // Visit every entry: those without a handle may lie between the others.
                for idx = nRes - 1 downto 0 do
                    if handles.[idx] >= 0 then
                        renderDestroy seam client handles.[idx] (fun _ -> ()) |> ignore
            if not valid then
                destroyHandles ()
                err
            else
                let conn = seam.Clients.[client]
                let warm = conn.ContextGranted && vgpuContextValid conn
                // The lock is held, so a context that is free now can still be opened.
                let offered =
                    if warm then conn.ContextId
                    elif conn.ContextGranted then vgpuContextPick ()
                    else 0
                // The resource that is, or will be, that context's kept buffer. Its
                // device ID must be settled before the stream names it.
                let candidate = if offered <> 0 then vgpuBufferPick resources sliceOff else -1
                let reused = candidate >= 0 && warm && vgpuBufferMatches conn resources.[candidate]
                let mutable slotted = if reused then candidate else -1
                let mutable slottedBytes = if candidate >= 0 then max resources.[candidate].ByteSize 2097152 else 0
                if reused then deviceIds.[candidate] <- kRd32 (vgpuBufferRec offered) 0<bytes>
                elif candidate >= 0 && vgpuBufferFits offered slottedBytes then
                    let id = vgpuExportNextDevice ()
                    if id <> 0 then
                        deviceIds.[candidate] <- id
                        slotted <- candidate
                let tVal0 = int64 (nowUs ())
                let rewritten = Array.zeroCreate<int> words.Length
                let mutable vrc = renderValidateAndRewriteStream words resources deviceIds rewritten
                let tVal1 = int64 (nowUs ())
                vgpuProfValUs <- vgpuProfValUs + (tVal1 - tVal0)
                // Choose the context and its stream now: a rejection here has sent
                // nothing to the device and leaves the client's context as it was.
                let mutable stream = rewritten
                let mutable replay = conn.Replay
                let mutable contextId = V.legacyContext
                if vrc = RENDER_OK && conn.ContextGranted then
                    // A new context holds nothing, whatever the last one held.
                    let previous = if warm then conn.Replay else renderEmptyReplay ()
                    let struct (prc, packed, next) = renderPrepareReplay previous rewritten
                    if prc <> RENDER_OK then vrc <- prc
                    // With every context in use, the stream runs as it was in a one-shot
                    // one. No buffer was chosen for keeping then.
                    elif offered <> 0 then
                        contextId <- offered
                        stream <- packed // may take several commands
                        replay <- next
                let tRep1 = int64 (nowUs ())
                vgpuProfRepUs <- vgpuProfRepUs + (tRep1 - tVal1)
                let retained = contextId <> V.legacyContext
                // A buffer of another shape makes way, and an idle one must not add to
                // what one client may back.
                let idle = if warm && not reused then vgpuBufferHeld conn.ContextId else 0
                let evict =
                    idle > 0 &&
                    ((retained && candidate >= 0) || int64 idle + backingBytes > int64 RENDER_GPU1_MAX_BACKED_BYTES)
                if vrc <> RENDER_OK then
                    let mutable maxPkt = 0
                    let mutable pp = 0
                    while pp < words.Length do
                        let l = ((words.[pp] >>> 16) &&& 0xFFFF) + 1
                        if l > maxPkt then maxPkt <- l
                        pp <- pp + l
                    putS "[VIRGL-VRC] vrc="; putd vrc; putS " words="; putd words.Length
                    putS " maxPkt="; putd maxPkt; putS " nRes="; putd nRes; nl ()
                    destroyHandles ()
                    vrc
                elif evict && not (vgpuBufferEvict conn.ContextId) then
                    vgpuContextDrop conn
                    vgpuContextReapLocked ()
                    destroyHandles ()
                    RENDER_ERR_BAD_STREAM
                else
                    // Pages that this submission must free. A kept buffer's are not.
                    let mutable pages =
                        if slotted >= 0 && not reused then bytesToPagesCeil (int64 slottedBytes * 1L<bytes>)
                        elif backingBytes > 0L && not reused then bytesToPagesCeil (backingBytes * 1L<bytes>)
                        else 0<pages>
                    let backing =
                        if reused then kRdPtr (vgpuBufferRec contextId) 16<bytes>
                        elif pages > 0<pages> then vqAllocPages pages
                        else kptrNull
                    if pages > 0<pages> && kIsNull backing then
                        putS "[VIRGL-ERR] TABLE_FULL: vqAllocPages pages="; putd (int pages); nl ()
                        destroyHandles ()
                        RENDER_ERR_TABLE_FULL
                    else
                        // Each command spends a grant for this submission only.
                        // Track actual device ownership independently of the driver:
                        // an early finish or a fault cannot reclaim attached pages.
                        vgpuCall V.arg readbackResIdx |> ignore
                        let mutable action = vgpuCall V.render nRes
                        let mutable budget = nRes * 5 + 4
                        let mutable context = false // the actor's lease on it
                        let mutable held = false    // lease over, context kept
                        let mutable closed = true
                        let mutable created = 0
                        let mutable ready = 0
                        let mutable attached = false
                        let mutable bound = false
                        let mutable submitted = false
                        let mutable copied = false
                        let mutable detached = true
                        // The new lease that may have guest pages, or -1. Each one
                        // loses them before the next resource is created.
                        let mutable leaseBacked = -1
                        let mutable activeFence = 0L
                        let mutable activeHandle = -1
                        let mutable kept = false
                        let mutable failed = false
                        while vgpuControlLive && D.kind action = 8 && budget > 0 do
                            budget <- budget - 1
                            let op = D.operand action &&& 255
                            let idx = D.operand action >>> 8
                            let mutable success = false
                            if action = V.command V.createContext && budget = nRes * 5 + 3 then
                                context <-
                                    if not retained then vgpu3dCreateContext contextId vgpuVirglInit
                                    else warm || vgpuContextOpen conn contextId
                                closed <- not context
                                success <- context
                            elif action = V.command V.destroyContext && context then
                                // Judge by what completed here, not by the driver's word: a
                                // context that stopped early is in an unknown state.
                                held <- retained && not failed && submitted && (copied || readbackResIdx < 0)
                                closed <-
                                    if held then true
                                    elif retained then vgpuContextClose contextId
                                    else vgpu3dDestroyContext contextId
                                context <- false
                                success <- closed
                            elif op = V.release && not context && idx < created && idx = created - 1 then
                                // A persistent texture or a lease outlives this submission,
                                // or is expired below. It has no backing, except a lease
                                // whose upload or detach failed: that one goes now, before
                                // the pages do.
                                // Take any other, except the context's own buffer, out of a
                                // kept context first. If that fails, destroying the context
                                // detaches it as well.
                                let mutable loose = true
                                if held && not cached.[idx] && idx <> slotted && not (vgpu3dUnbind contextId deviceIds.[idx]) then
                                    failed <- true
                                    held <- false
                                    closed <- vgpuContextClose contextId
                                    loose <- closed
                                if idx = leaseBacked then
                                    success <- vgpuLeaseAbandon deviceIds.[idx]
                                    made.[idx] <- false // released or lost, not to be reaped
                                    if success then leaseBacked <- -1
                                elif cached.[idx] then success <- true
                                // The buffer stays with its context, or went with it.
                                elif idx = slotted then success <- held || vgpuBufferHeld contextId = 0
                                elif not loose then success <- false
                                elif idx = outputIdx && submitted && closed && detached && not failed then
                                    // No context has it now; the resource lives on.
                                    kept <- true
                                    success <- true
                                else success <- vgpuReleaseResource deviceIds.[idx] kptrNull 0<pages>
                                detached <- detached && success
                                created <- created - 1
                            elif not context || failed || idx >= nRes then vgpuFault () |> ignore
                            elif op = V.createResource && idx = created && idx = ready && not submitted then
                                let r = resources.[idx]
                                // The compositor samples a retained target, and the driver
                                // clears a persistent cube, which clients may only sample.
                                let bind =
                                    if idx = outputIdx then r.Bind ||| RENDER_BIND_SAMPLER_VIEW
                                    elif cached.[idx] && r.Target = RENDER_TARGET_CUBE then r.Bind ||| RENDER_BIND_RENDER_TARGET
                                    else r.Bind
                                let createW = if idx = slotted && not reused then slottedBytes else r.Width
                                success <-
                                    (cached.[idx] && not fresh.[idx]) || (reused && idx = slotted) ||
                                    vgpu3dResource deviceIds.[idx] r.Target (renderVirglFormat r.Format) bind createW r.Height
                                if success && idx = slotted && not reused then
                                    // Before the device learns of the pages: from here on
                                    // they live and die with the context.
                                    vgpuBufferStore conn deviceIds.[idx] slottedBytes (bind ||| RENDER_BIND_BUFFER_MASK) backing
                                    pages <- 0<pages>
                                if success && fresh.[idx] then
                                    made.[idx] <- true
                                    success <- vgpuCacheRecord deviceIds.[idx]
                                if success then
                                    created <- created + 1
                                    attached <- false
                                    bound <- false
                                    let grants = (if sliceOff.[idx] >= 0 then 1 else 0) ||| (if r.UploadBytes > 0 then 2 else 0)
                                    vgpuCall V.arg grants |> ignore
                            elif op = V.attach && idx = ready && idx < created && not attached && sliceOff.[idx] >= 0 then
                                let ptr = kAdd backing (sliceOff.[idx] * 1<bytes>)
                                // Even a failed command may have attached them.
                                if cached.[idx] then leaseBacked <- idx
                                let attachBytes = if idx = slotted && not reused then slottedBytes else resources.[idx].ByteSize
                                attached <-
                                    (reused && idx = slotted) ||
                                    vgpuAttach deviceIds.[idx] ptr (attachBytes * 1<bytes>)
                                success <- attached
                            elif op = V.bind && idx = ready && idx < created && not bound && (attached || sliceOff.[idx] < 0) then
                                if retained && cached.[idx] then
                                    // Attached once per context, then only looked up.
                                    let slot = vgpuCacheFind deviceIds.[idx]
                                    if slot >= 0 then
                                        let attachment = vgpuCacheContext slot
                                        bound <- kRd32 attachment 0<bytes> = contextId
                                        if not bound && vgpu3dBind contextId deviceIds.[idx] then
                                            kWr32 attachment 0<bytes> contextId
                                            bound <- true
                                else bound <- (reused && idx = slotted) || vgpu3dBind contextId deviceIds.[idx]
                                success <- bound
                                if bound && resources.[idx].UploadBytes = 0 then ready <- ready + 1
                            elif op = V.upload && idx = ready && bound && attached && idx < created && resources.[idx].UploadBytes > 0 then
                                let r = resources.[idx]
                                // A lease's own offset is its key, not a place in the grant.
                                let source =
                                    if vgpuIsLease r then renderLeaseSourceOffset resources idx else r.UploadOffset
                                let upReq =
                                    { Handle = handles.[idx]
                                      Offset = 0
                                      Length = r.UploadBytes
                                      SrcBytes = uploadLen - source
                                      RowStride = if r.Target = RENDER_TARGET_BUFFER then r.UploadBytes else r.Width * 4
                                      Width = if r.Target = RENDER_TARGET_BUFFER then r.UploadBytes else r.Width
                                      Height = if r.Target = RENDER_TARGET_BUFFER then 1 else r.Height }
                                if source >= 0 && renderBeginUpload seam client upReq = RENDER_OK then
                                    let ptr = kAdd backing (sliceOff.[idx] * 1<bytes>)
                                    vgpuCopyGrant true uploadBuf source ptr (r.UploadBytes * 1<bytes>)
                                    let ut0 = nowUs ()
                                    success <-
                                        if r.Target = RENDER_TARGET_CUBE then
                                            r.Height = r.Width && r.UploadBytes = r.ByteSize &&
                                            vgpu3dUploadCube contextId deviceIds.[idx] r.Width r.UploadBytes
                                        else vgpu3dTransferBox V.upload contextId deviceIds.[idx] r.Target r.Width r.Height r.UploadBytes
                                    profVhostUpUs <- profVhostUpUs + int64 (nowUs () - ut0)
                                    renderEndUpload seam client handles.[idx] |> ignore
                                    if success && idx = leaseBacked then
                                        success <- vgpuDetachBacking deviceIds.[idx]
                                        if success then
                                            leaseBacked <- -1
                                            attached <- false
                                    if success then ready <- ready + 1
                            elif action = V.command V.submit && ready = nRes && not submitted then
                                // New textures that will outlive this submission must not
                                // show another client's old memory. In a kept context the
                                // clear leads the client's own command if both fit in one.
                                // Otherwise it is fenced by itself, before that command.
                                // A lease was uploaded in full instead.
                                let mutable cleared = true
                                for n = 0 to nRes - 1 do
                                    if cleared && (n = outputIdx || (fresh.[n] && not (vgpuIsLease resources.[n]))) then
                                        let clear = renderInitialResourceClear deviceIds.[n] resources.[n]
                                        if retained && clear.Length + stream.Length <= RENDER_MAX_SUBMIT_BYTES / 4 then
                                            stream <- vgpuPrepend clear stream
                                        else cleared <- vgpu3dSubmit contextId clear
                                let st0 = nowUs ()
                                submitted <- cleared && vgpu3dSubmitStream contextId stream
                                let dtSub = int64 (nowUs () - st0)
                                profVhostSubmitUs <- profVhostSubmitUs + dtSub
                                vgpuProfSubUs <- vgpuProfSubUs + dtSub
                                success <- submitted
                            elif op = V.readback && idx = readbackResIdx && submitted && not copied then
                                let rb = resources.[idx]
                                let handle = handles.[idx]
                                let presentReq =
                                    { Handle = handle
                                      Offset = 0
                                      Length = rb.ByteSize
                                      Stride = rb.Width * 4
                                      Format = rb.Format }
                                let struct (prc, fence) = renderAcquirePresent seam client presentReq
                                if prc = RENDER_OK then
                                    activeFence <- fence
                                    activeHandle <- handle
                                    if vgpu3dTransferBox V.readback contextId deviceIds.[idx] rb.Target rb.Width rb.Height rb.ByteSize then
                                        let ptr = kAdd backing (sliceOff.[idx] * 1<bytes>)
                                        vgpuCopyGrant false readbackBuf 0 ptr (rb.ByteSize * 1<bytes>)
                                        copied <- renderReleaseFence seam client handle fence = RENDER_OK
                                        if copied then activeFence <- 0L
                                        success <- copied
                            else vgpuFault () |> ignore
                            if not success then failed <- true
                            if vgpuControlLive then action <- vgpuCall V.resume (if success then vgpuOk else 0)
                        if context || created <> 0 || D.kind action <> 0 then vgpuFault () |> ignore
                        detached <- detached && leaseBacked < 0
                        if detached && created = 0 then
                            if pages > 0<pages> then pageFreeContiguousK backing pages
                            if activeFence <> 0L && activeHandle >= 0 then
                                renderReleaseFence seam client activeHandle activeFence |> ignore
                            destroyHandles ()
                        else
                            // The device may still use the pages: keep them until a reset.
                            vgpuQuarantine backing pages
                            vgpuRetireRenderClient seam client |> ignore
                        if not closed || not detached then vgpuVirgl <- false
                        let mutable complete =
                            vgpuControlLive && not failed && closed && detached && submitted && (copied || readbackResIdx < 0) &&
                            action = D.finish 1 && (outputIdx < 0 || kept)
                        // The plan reserved room for all of these. Keys that were live
                        // before a failed submission stay live.
                        for n = 0 to nRes - 1 do
                            if complete && fresh.[n] then
                                complete <- renderCacheCommit seam client resources.[n] deviceIds.[n] = RENDER_OK
                        // The context and what it is known to hold change together: either
                        // the whole submission counts, or the next one starts afresh.
                        if retained then
                            if complete then conn.Replay <- replay
                            else
                                vgpuContextDrop conn
                                vgpuContextReapLocked ()
                        if not complete && freshCount > 0 then
                            for n = 0 to nRes - 1 do
                                if made.[n] then
                                    if renderCacheDevice seam client (renderCacheKey resources.[n]) = deviceIds.[n] then
                                        renderCacheRelease seam client (renderCacheKey resources.[n]) vgpuCacheRetire |> ignore
                                    else vgpuCacheRetire deviceIds.[n]
                            vgpuCacheReapLocked ()
                        // A later teardown step can still fail after the target was kept.
                        if kept && not complete && not (vgpuReleaseResource outputId kptrNull 0<pages>) then
                            vgpuVirgl <- false
                        if not complete then
                            putS "[VIRGL-FAIL] live="; putd (if vgpuControlLive then 1 else 0)
                            putS " failed="; putd (if failed then 1 else 0)
                            putS " sub="; putd (if submitted then 1 else 0)
                            putS " words="; putd stream.Length
                            putS " nRes="; putd nRes; nl ()
                        vgpuProfDevUs <- vgpuProfDevUs + (int64 (nowUs ()) - tRep1)
                        vgpuProfN <- vgpuProfN + 1
                        if vgpuProfN % 250 = 0 then
                            putS "[VGPU-PROF] n="; putd vgpuProfN
                            putS " valMs="; putd (int (vgpuProfValUs / 1000L))
                            putS " repMs="; putd (int (vgpuProfRepUs / 1000L))
                            putS " devMs="; putd (int (vgpuProfDevUs / 1000L))
                            putS " subMs="; putd (int (vgpuProfSubUs / 1000L)); nl ()
                            vgpuProfValUs <- 0L
                            vgpuProfRepUs <- 0L
                            vgpuProfDevUs <- 0L
                            vgpuProfSubUs <- 0L
                        if complete then RENDER_OK else RENDER_ERR_BAD_STREAM

let vgpuSubmitUser3dFor
    (seam: RenderTable)
    (client: int)
    (resources: RenderUser3dResource[])
    (words: int[])
    (uploadBuf: int)
    (readbackBuf: int)
    (readbackResIdx: int)
    : int =
    let t0 = nowUs ()
    vgpuLock ()
    let t1 = nowUs ()
    let rc = vgpuSubmitUser3dForUnlocked seam client resources words uploadBuf readbackBuf readbackResIdx -1 0
    vgpuExportReapLocked ()
    let t2 = nowUs ()
    profVhostSub3dN <- profVhostSub3dN + 1
    profVhostLockUs <- profVhostLockUs + int64 (t1 - t0)
    profVhostSub3dUs <- profVhostSub3dUs + int64 (t2 - t1)
    if profVhostSub3dN >= 240 then
        putS "[PROF-VHOST] sub3d="; putd profVhostSub3dN
        putS " lock_ms="; putd (int (profVhostLockUs / 1000L))
        putS " body_ms="; putd (int (profVhostSub3dUs / 1000L))
        putS " wait_ms="; putd (int (profVhostWaitUs / 1000L))
        putS " up_ms="; putd (int (profVhostUpUs / 1000L))
        putS " sub_ms="; putd (int (profVhostSubmitUs / 1000L))
        putS " cmds="; putd profVhostCmds
        putS " fnc="; putd profVhostFnc
        putS " ndg="; putd profVhostNdg
        nl ()
        profVhostSub3dN <- 0; profVhostLockUs <- 0L; profVhostSub3dUs <- 0L
        profVhostWaitUs <- 0L; profVhostUpUs <- 0L; profVhostSubmitUs <- 0L
        profVhostCmds <- 0; profVhostFnc <- 0; profVhostNdg <- 0
    vgpuUnlock ()
    rc

let private vgpuSubmitImageLocked (seam: RenderTable) (resources: RenderUser3dResource[]) (words: int[]) uploadBuf index =
    if not (vgpuIsVirglReady ()) || kIsNull vgpuCmdBuf then RENDER_ERR_RETIRED
    elif index < 0 || index >= resources.Length then RENDER_ERR_BAD_ARG
    else
        let r = resources.[index]
        // A persistent texture is exported by copying it to an ordinary target.
        if r.UploadOffset < 0 then RENDER_ERR_BAD_ARG
        elif r.Target <> RENDER_TARGET_TEX2D || r.Bind &&& RENDER_BIND_RENDER_TARGET = 0 then RENDER_ERR_BAD_BIND
        elif r.Format <> RENDER_FMT_BGRA8_UNORM && r.Format <> RENDER_FMT_RGBA8_UNORM then RENDER_ERR_BAD_FORMAT
        // Bound the size before it is counted; the plan checks the rest.
        elif r.Width < 1 || r.Width > RENDER_GPU1_MAX_SIDE || r.Height < 1 || r.Height > RENDER_GPU1_MAX_SIDE then
            RENDER_ERR_BAD_DIMS
        elif seam.LastImageTicket = 0x7fffffff then RENDER_ERR_GEN_EXHAUSTED
        else
            vgpuExportReapLocked ()
            if seam.ImageSession = 0L then seam.ImageSession <- vgpuExportNext 0<bytes>
            let session = seam.ImageSession
            let slot = vgpuExportSlot session r.Width r.Height
            let device = if slot < 0 then 0 else vgpuExportNextDevice ()
            if slot < 0 then RENDER_ERR_TABLE_FULL
            elif device = 0 then RENDER_ERR_GEN_EXHAUSTED
            else
                let rc = vgpuSubmitUser3dForUnlocked seam 0 resources words uploadBuf 0 -1 index device
                if rc <> RENDER_OK then rc
                else
                    // Every submission was fenced, so rendering has finished.
                    vgpuExportRevoke session vgpuExportPending
                    let ticket = seam.LastImageTicket + 1
                    seam.LastImageTicket <- ticket
                    let e = vgpuExportRec slot
                    // Serial before the fields and state last, for the unlocked
                    // reader in vgpuImageFits.
                    kWr64 e 8<bytes> (vgpuExportNext 8<bytes>)
                    kWr32 e 4<bytes> 0
                    kWr64 e 16<bytes> session
                    kWr32 e 24<bytes> ticket
                    kWr32 e 28<bytes> device
                    kWr32 e 32<bytes> (renderVirglFormat r.Format)
                    kWr32 e 36<bytes> r.Width
                    kWr32 e 40<bytes> r.Height
                    kWr32 e 44<bytes> (bufMe ())
                    kWr32 e 0<bytes> vgpuExportPending
                    vgpuExportReapLocked ()
                    ticket

// Submit as client 0 and keep resources.[index] on the GPU, without a pixel
// readback. Returns a ticket for this seam only, or a negative RENDER_ERR_*.
// Success replaces the seam's unredeemed image; failure leaves it redeemable.
let vgpuSubmitImageFor (seam: RenderTable) (resources: RenderUser3dResource[]) (words: int[]) (uploadBuf: int) (index: int) : int =
    vgpuLock ()
    let result = vgpuSubmitImageLocked seam resources words uploadBuf index
    vgpuUnlock ()
    result

// The record of this seam's unredeemed ticket, or -1. Requires vgpuLock.
let private vgpuPendingImageLocked (seam: RenderTable) ticket =
    let mutable found = -1
    if ticket > 0 && seam.ImageSession > 0L && not (kIsNull vgpuCmdBuf) then
        for i = 0 to vgpuExportSlots - 1 do
            let r = vgpuExportRec i
            if kRd32 r 0<bytes> = vgpuExportPending && kRd64 r 16<bytes> = seam.ImageSession &&
               kRd32 r 24<bytes> = ticket then found <- i
    found

let private vgpuTakeImageLocked (seam: RenderTable) ticket =
    let mutable buf = 0
    if vgpuIsVirglReady () then
        let found = vgpuPendingImageLocked seam ticket
        if found >= 0 then
            buf <- bufAllocTry 4
            if buf <> 0 then
                // Its page may be recycled, and the capability will be shared.
                kZero (bufAddrPtr buf) (bufCap buf * 1<bytes>)
                let r = vgpuExportRec found
                vgpuExportSetStamp buf (kRd64 r 8<bytes>)
                kWr32 r 4<bytes> buf
                kWr32 r 0<bytes> vgpuExportLive
    buf

// Redeem a ticket once for a four-byte buffer owned by the caller. Its
// contents mean nothing; possession is the authority. 0 = failed. The ticket
// survives only a failed allocation.
let vgpuTakeImage (seam: RenderTable) (ticket: int) : int =
    vgpuLock ()
    let buf = vgpuTakeImageLocked seam ticket
    vgpuExportReapLocked ()
    vgpuUnlock ()
    buf

// Trusted host only: cancel a ticket superseded by one from another seam. A
// stale, redeemed or foreign ticket changes nothing. Tickets keep counting.
let vgpuCancelImageFor (seam: RenderTable) (ticket: int) : unit =
    vgpuLock ()
    let found = vgpuPendingImageLocked seam ticket
    if found >= 0 then
        vgpuExportRetire (vgpuExportRec found)
        vgpuExportReapLocked ()
    vgpuUnlock ()

// Expire one persistent texture or geometry lease of client 0. Every submission was
// fenced, so nothing is using it, and exported images are copies. A texture's key may
// be reused at once, and then names a new, zeroed texture. A lease's key may not.
let vgpuReleaseTexture (seam: RenderTable) (key: int) : int =
    vgpuLock ()
    let rc = renderCacheRelease seam 0 key vgpuCacheRetire
    vgpuCacheReapLocked ()
    vgpuUnlock ()
    rc

// Revoke all of a seam's images, including redeemed ones still referenced, expire
// its persistent textures, and end its contexts and their grants. Tickets keep
// counting, so none issued earlier can match a later session.
let vgpuDropImages (seam: RenderTable) : unit =
    let mutable cached = 0
    let mutable contexts = false
    for client = 0 to seam.Clients.Length - 1 do
        let conn = seam.Clients.[client]
        cached <- cached + renderCacheLive seam client + renderLeaseLive seam client
        if conn.ContextGranted || conn.ContextId <> 0 then contexts <- true
    if seam.ImageSession > 0L || cached > 0 || contexts then
        vgpuLock ()
        for client = 0 to seam.Clients.Length - 1 do
            vgpuContextDrop seam.Clients.[client]
            seam.Clients.[client].ContextGranted <- false
            renderCacheDrop seam client vgpuCacheRetire |> ignore
        if not (kIsNull vgpuCmdBuf) then
            if seam.ImageSession > 0L then vgpuExportRevoke seam.ImageSession -1
            vgpuExportReapLocked ()
        seam.ImageSession <- 0L
        vgpuUnlock ()

// Does the caller hold a live image of exactly this size? This must not make
// a display loop wait for another client's rendering, so it takes no vgpuLock.
// A serial is never reused: if it is unchanged around the reads, the fields
// belong to it. Composition looks the image up again under the lock.
let vgpuImageFits (buf: int) (w: int) (h: int) : bool =
    let mutable fits = false
    if buf > 0 && w > 0 && h > 0 && vgpuIsVirglReady () && not (kIsNull vgpuCmdBuf) then
        for i = 0 to vgpuExportSlots - 1 do
            let r = vgpuExportRec i
            if kRd32 r 0<bytes> = vgpuExportLive && kRd32 r 4<bytes> = buf then
                let serial = kRd64 r 8<bytes>
                let sized = kRd32 r 36<bytes> = w && kRd32 r 40<bytes> = h
                if sized && vgpuExportHeld buf serial && kRd64 r 8<bytes> = serial &&
                   kRd32 r 0<bytes> = vgpuExportLive then fits <- true
    fits

// Release images whose last buffer reference is gone. Never make a display
// loop queue behind a client: if the lock is taken, a later reap, submission
// or redemption releases them instead.
let vgpuReapImages () : unit =
    if vgpuControlLive && vgpuTryLock () then
        vgpuExportReapLocked ()
        vgpuUnlock ()

let vgpuSubmitUser3d (resources: RenderUser3dResource[]) (words: int[]) uploadBuf readbackBuf readbackResIdx =
    let seam = renderTableCreate 1
    vgpuSubmitUser3dFor seam 0 resources words uploadBuf readbackBuf readbackResIdx

// Two sparse updates separated by delayed TRANSFER and FLUSH replies.
// Exercise the actual snapshot and retirement code without a live device.
let private vgpuTestBatches instance =
    let page = vqAllocPages 1<pages>
    if kIsNull page then false
    else
        let active = page
        let pending = kAdd active gpuRegionBytes
        let src = kAdd pending gpuRegionBytes
        let dst = kAdd src 128<bytes>
        let advance index flushing =
            let call key value =
                match rtActorCall instance (V.message key value) with
                | Some reply -> V.value reply
                | None -> -1
            call V.arg index |> ignore
            call (V.arg + 1) (gpuRegionCount active) |> ignore
            call (V.arg + 2) (if flushing then 1 else 0) |> ignore
            call (V.arg + 3) 0 |> ignore
            vgpuAdvance active (call V.present vgpuOk)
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
        let struct (i1, f1) = advance 0 false
        let struct (i2, f2) = advance i1 f1
        let struct (i3, f3) = advance i2 f2
        snapshot ()
        let held = not f1 && f2 && f3 && kRd32 dst 36<bytes> = 11 && kRd32 dst 40<bytes> = 0
        let struct (i4, f4) = advance i3 f3
        snapshot ()
        let released = i4 = 0 && not f4 && kRd32 dst 36<bytes> = 44 &&
                       kRd32 dst 40<bytes> = 22 && kRd32 dst 92<bytes> = 33
        pageFreeContiguousK page 1<pages>
        sparse && held && released

let private vgpuCheckBatches () =
    match rtActorOpen 4 with
    | None -> false
    | Some instance ->
        let ok = vgpuTestBatches instance
        rtActorClose instance
        ok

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
        vgpuFreeAfterReset ()
    else
        putS "[GPU-V] Reset did not complete; retaining DMA memory\n"

let private vgpuRouteCommands bus dev func =
    let bdf = bdfOf bus dev func
    if vgpuWake = 0<irqwait> then
        let isr = virtioPciFindCfgM bus dev func 3
        if ArchHw.isArm64 then
            if isr <> mmioOf 0L then
                pciIntxDisable bdf
                vgpuWake <- irqWaitAlloc ()
                vgpuCommandWake <- irqWaitAlloc ()
                if ArchIrq.registerPciVirtioIntx bus dev func isr (rtIrqCounter vgpuWake) (rtIrqCounter vgpuCommandWake) then
                    pciWr16 bdf 4<regoff> (pciRd16 bdf 4<regoff> &&& ~~~0x400)
                else
                    irqWaitFree vgpuWake true |> ignore
                    irqWaitFree vgpuCommandWake true |> ignore
                    vgpuWake <- 0<irqwait>
                    vgpuCommandWake <- 0<irqwait>
        else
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

// One spare ID and its backing are the entire resize grant. Until publication
// only the spare may be unreferenced; after publication only the old target.
// A failed unref quarantines both its ID and its DMA allocation.
let private vgpuModeTransaction boot requested =
    let resource = if boot then vgpuResource else vgpuSpare
    let previous = vgpuResource
    let mutable action = vgpuCall (if boot then V.configure else V.resize) requested
    let mutable budget = 9
    let mutable dimensions = 0
    let mutable fb = kptrNull
    let mutable backing = kptrNull
    let mutable pages = 0<pages>
    let mutable attached = false
    let mutable selected = false
    let mutable published = false
    let mutable released = false
    while vgpuControlLive && D.kind action <> 0 && budget > 0 do
        budget <- budget - 1
        let arg = D.operand action
        let mutable status = 0
        if action = V.command V.displayInfo && boot && dimensions = 0 then
            status <- vgpuGetDisplay ()
        elif D.kind action = 15 && dimensions = 0 && (boot || requested = arg) &&
             V.modeWidth arg > 0 && V.modeWidth arg <= 8192 && V.modeHeight arg > 0 && V.modeHeight arg <= 8192 then
            status <- vgpuCreate resource (V.modeWidth arg) (V.modeHeight arg)
            if status = vgpuOk then dimensions <- arg
            else vgpuReportFailure "RESOURCE_CREATE_2D" status
        elif D.kind action = 9 && dimensions <> 0 && arg = dimensions && pages = 0<pages> then
            let bytes = V.modeWidth arg * V.modeHeight arg * 4<bytes>
            pages <- bytesToPagesCeil (bytesI64 bytes)
            if boot then
                backing <- vqAllocPages pages
                if backing <> kptrNull then fb <- vqAllocPages pages
            else
                fb <- pageAllocContiguousK (int pages)
                if fb <> kptrNull then backing <- pageAllocContiguousK (int pages)
                if backing <> kptrNull then
                    let mutable off = 0<bytes>
                    while off < bytes do
                        let n = min (256 * 1024<bytes>) (bytes - off)
                        kZero (kAdd fb off) n
                        kZero (kAdd backing off) n
                        off <- off + n
                        gpuYieldPoint ()
            if fb <> kptrNull && backing <> kptrNull then status <- 1
            else putS "[GPU-V] No framebuffer memory\n"
        elif action = V.command V.attach && not attached && fb <> kptrNull && backing <> kptrNull then
            attached <- vgpuAttach resource backing (V.modeWidth dimensions * V.modeHeight dimensions * 4<bytes>)
            if attached then status <- vgpuOk
        elif action = V.command V.scanout && attached && not selected then
            selected <- vgpuSetScanout resource (V.modeWidth dimensions) (V.modeHeight dimensions)
            if selected then status <- vgpuOk
        elif D.kind action = 10 && selected && arg = dimensions && not published then
            published <- true
            if not boot then
                let oldFb = gpuFbK ()
                let oldBacking = vgpuBacking
                let oldPages = bytesToPagesCeil (int64 gpuFbWidth * int64 gpuFbHeight * 4L<bytes>)
                // Panic rendering must never see mismatched address and dimensions.
                gpuSetFb kptrNull
                vgpuResource <- resource
                vgpuSpare <- 0
                vgpuPublishMode fb backing (V.modeWidth arg) (V.modeHeight arg)
                gpuDirtyClear ()
                pageFreeContiguousK oldFb oldPages
                fb <- kptrNull
                backing <- oldBacking
                pages <- oldPages
            status <- 1
        elif action = V.command V.release && dimensions <> 0 && not released &&
             (not selected || (published && not boot)) then
            let retiring = if published then previous else resource
            released <- true
            if vgpuDesktopDetach retiring && vgpuReleaseResource retiring backing pages then
                if not boot then vgpuSpare <- retiring
                status <- vgpuOk
                backing <- kptrNull
            elif not boot then vgpuSpare <- 0
        else vgpuFault () |> ignore
        if vgpuControlLive then action <- vgpuCall V.resume status
    if budget = 0 || (dimensions <> 0 && not released && not (published && boot)) then
        vgpuFault () |> ignore
    let success = vgpuControlLive && action = D.finish 1 && published
    if not success && fb <> kptrNull then pageFreeContiguousK fb pages
    struct (success, fb, backing, pages, dimensions)

let private vgpuReserveInterrupt bdf =
    if not ArchHw.isArm64 && msixCount bdf > 0 && msixOn bdf then
        let mutable cfg = regStruct<VirtioCommonCfg> vgpuCommon
        cfg.queueSelect <- 0s
        cfg.queueMsixVector <- 0s
        cfg.msixConfig <- 0s
        if cfg.queueMsixVector = 0s && cfg.msixConfig = 0s then
            vgpuWake <- irqWaitAlloc ()
            vgpuInstallWake false (mmioOf 0L)
            msixSetVector bdf 0 (irqWaitVector vgpuWake) bspLapicId
        else msixReset bdf |> ignore
    if vgpuWake <> 0<irqwait> then 1 else 0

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
    elif rtWatchBytes > vgpuExportWatchMax then
        putS "[GPU-V] Watch does not fit the image table header\n"
        0
    else
    vgpuCmdBuf <- vqAllocPages vgpuCmdBufPages
    if vgpuCmdBuf = kptrNull then 0
    else
    kZero (kAdd vgpuCmdBuf vgpuLockOff) 64<bytes>
    kZero (kAdd vgpuCmdBuf vgpuExportOff) 102400<bytes>
    kZero (kAdd vgpuCmdBuf vgpuContextOff) 57344<bytes>
    let mutable cfg = regStruct<VirtioCommonCfg> vgpuCommon
    cfg.deviceStatus <- 0uy
    let bdf = bdfOf bus dev func
    let mutable action = vgpuCall V.features 0
    let mutable features = 0
    let mutable negotiated = false
    let mutable reserved = false
    let mutable enabled = false
    let mutable qSize = 0
    let mutable window = mmioOf 0L
    let mutable budget = 4
    while vgpuEntry <> 0L && budget > 0 && action <> D.interrupt 1 do
        budget <- budget - 1
        let mutable status = -1
        if D.kind action = 1 && D.operand action &&& ~~~0x19 = 0 && not negotiated then
            let struct (accepted, bits) = virtioModernNegotiateM vgpuCommon (D.operand action) 1
            negotiated <- accepted
            if accepted then
                features <- bits
                status <- bits
                if bits &&& 1 <> 0 then putS "[GPU-V] VIRGL accepted\n"
                else putS "[GPU-V] VIRGL not offered (2D-only)\n"
                if bits &&& 0x19 = 0x19 then window <- vgpuHostWindow bdf
        elif action = D.interrupt 0 && negotiated && not reserved then
            reserved <- true
            status <- vgpuReserveInterrupt bdf
        elif action = D.queue 0 && reserved && qSize = 0 then
            qSize <- vqInitQueueModernM vgpuQI vgpuCommon 0
            status <- qSize
            putS "[GPU-V] Q="
            putd qSize
            nl ()
        elif action = D.enable 0 && qSize >= 2 && not enabled then
            cfg.deviceStatus <- 15uy
            enabled <- true
            status <- 1
        else vgpuFault () |> ignore
        action <- vgpuCall V.resume status
    // The final interrupt grant installs a permanent relay on legacy PCI.
    // Commit it only after all fallible actor and DMA work has succeeded.
    if not enabled || action <> D.interrupt 1 then
        vgpuReleaseFailedSetup qSize kptrNull 0<pages>
        0
    else
        vgpuControlLive <- true
        let struct (ready, fb, backing, pages, dimensions) = vgpuModeTransaction true 0
        if ready then vgpuDiscover features window
        if not ready || not vgpuControlLive || not (vgpuRouteCommands bus dev func) then
            if ready then pageFreeContiguousK fb pages
            vgpuReleaseFailedSetup qSize backing (if backing = kptrNull then 0<pages> else pages)
            0
        else
            let w = V.modeWidth dimensions
            let h = V.modeHeight dimensions
            vgpuPublishMode fb backing w h
            gpuReady <- 1
            putS "[GPU-V] Disp "
            putd w
            putc 120
            putd h
            nl ()
            1


// Emergency output cannot enter a moving heap or wait for a lease held by
// a stopped CPU. Only these two fixed, full-screen commands run here.
[<NoAlloc>]
let private vgpuPanicRect flushing w h =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd (if flushing then 0x104 else 0x105)
    kWr64 cmd 24<bytes> 0L
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    if flushing then
        kWr32 cmd 40<bytes> vgpuResource
        kWr32 cmd 44<bytes> 0
    else
        vgpuFence ()
        kWr64 cmd 40<bytes> 0L
        kWr32 cmd 48<bytes> vgpuResource
        kWr32 cmd 52<bytes> 0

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
        vgpuPanicRect false w h
        if vgpuPanicCmd 56<bytes> then
            vgpuPanicRect true w h
            vgpuPanicCmd 48<bytes> |> ignore

let private vgpuPresentRegion flow resource x y w h =
    let mutable action = vgpuCall flow 0
    let mutable prepared = false
    let mutable flushed = false
    while vgpuControlLive && D.kind action <> 0 && not flushed do
        let mutable status = 0
        if action = V.command V.transfer && flow = V.flushRegion && not prepared then
            status <- vgpuCmd (vgpuRect false resource x y w h) 24<bytes>
            prepared <- status = vgpuOk
        elif action = V.command V.scanout && flow = V.scanResource && not prepared then
            prepared <- vgpuSetScanout resource w h
            if prepared then status <- vgpuOk
        elif action = V.command V.flush && prepared then
            status <- vgpuCmd (vgpuRect true resource x y w h) 24<bytes>
            flushed <- status = vgpuOk
        else vgpuFault () |> ignore
        if vgpuControlLive then action <- vgpuCall V.resume status
        if status <> vgpuOk && action <> D.finish 0 then vgpuFault () |> ignore
    vgpuControlLive && flushed && action = D.finish 1

// Compose client images into the physical desktop texture on the host GPU.
// Each layer is seven ints: buffer handle, source x/y, desktop x/y, size.
let private vgpuImageFields = 7
let private vgpuBlitWords = RENDER_IMAGE_BLIT_WORDS
let mutable private vgpuImageSeen = false
let mutable private vgpuRetainSeen = false
let mutable private vgpuImageError = 0

// A broken layer can recur every frame. Report only a change of reason, and
// identify it by its position in the request, never by a device resource ID.
let private vgpuImageFail code (reason: string) layer =
    if vgpuImageError <> code then
        vgpuImageError <- code
        putS "[GPU-IMAGE] failed: "
        putS reason
        if layer >= 0 then
            putS " layer="
            putd layer
        nl ()
    false

// Check every layer before touching the device or the CPU queue. This fills in
// four entries per layer, each `count` after the last: its device ID, its
// format, which is never 0, and the packed corners of the box to draw, which
// is its whole destination until vgpuImageKeep trims it.
let private vgpuImageCheck (layers: int[]) count (images: int[]) =
    let mutable valid = true
    let mutable i = 0
    while valid && i < count do
        let p = i * vgpuImageFields
        let sx = layers.[p + 1]
        let sy = layers.[p + 2]
        let dx = layers.[p + 3]
        let dy = layers.[p + 4]
        let w = layers.[p + 5]
        let h = layers.[p + 6]
        // Subtract from the extents so a hostile coordinate cannot overflow.
        if w < 1 || h < 1 || w > gpuFbWidth || h > gpuFbHeight || dx < 0 || dy < 0 ||
           dx > gpuFbWidth - w || dy > gpuFbHeight - h then
            valid <- vgpuImageFail 1 "destination outside desktop" i
        else
            let struct (id, format, width, height) = vgpuImageLookupLocked layers.[p]
            if id = 0 then valid <- vgpuImageFail 2 "stale or revoked image" i
            // 1 and 2 are the desktop and its resize spare.
            elif id < 3 || id = V.blobId then valid <- vgpuImageFail 3 "reserved resource" i
            elif format <> renderVirglFormat RENDER_FMT_BGRA8_UNORM &&
                 format <> renderVirglFormat RENDER_FMT_RGBA8_UNORM then
                valid <- vgpuImageFail 4 "unsupported image format" i
            elif sx < 0 || sy < 0 || w > width || h > height || sx > width - w || sy > height - h then
                valid <- vgpuImageFail 5 "source outside image" i
            else
                images.[i] <- id
                images.[count + i] <- format
                images.[2 * count + i] <- vgpuPack dx dy
                images.[3 * count + i] <- vgpuPack (dx + w) (dy + h)
        i <- i + 1
    valid

// After upload planning the damage scratch is dead. Its first gpuRegionBytes
// hold pending cuts, then the flush region. The rest can hold a split draw
// list (validated layer index and two corners), separate from the uploads.
let private vgpuCutMax = gpuRegionBytes / 8<bytes>
let private vgpuPieceMax = (vgpuDamageMax * 8<bytes> - gpuRegionBytes) / 12<bytes>
let private vgpuPieceRec i = kAdd (vgpuDamageRec 0) (gpuRegionBytes + i * 12<bytes>)

// A negative piece count means the original one-box-per-layer plan.
let private vgpuDrawBox (images: int[]) count pieces n =
    if pieces < 0 then struct (n, images.[2 * count + n], images.[3 * count + n])
    else
        let r = vgpuPieceRec n
        struct (kRd32 r 0<bytes>, kRd32 r 4<bytes>, kRd32 r 8<bytes>)

// Encode only the box to draw, from the matching part of the source.
let private vgpuImageEncode (layers: int[]) count (images: int[]) pieces (ids: int[]) (words: int[]) =
    // CREATE_2D in VirtioActor uses B8G8R8A8_UNORM.
    let desktopFormat = renderVirglFormat RENDER_FMT_BGRA8_UNORM
    let mutable n = 0
    let entries = if pieces < 0 then count else pieces
    for j = 0 to entries - 1 do
        let struct (i, low, high) = vgpuDrawBox images count pieces j
        let format = images.[count + i]
        if format <> 0 then
            let p = i * vgpuImageFields
            let x = low &&& 65535
            let y = low >>> 16
            let sx = layers.[p + 1] + x - layers.[p + 3]
            let sy = layers.[p + 2] + y - layers.[p + 4]
            ids.[n] <- images.[i]
            renderEncodeImageBlit words (n * vgpuBlitWords) images.[i] format vgpuResource desktopFormat
                sx sy x y ((high &&& 65535) - x) ((high >>> 16) - y)
            n <- n + 1

// Is this the first layer showing its image?
let private vgpuImageFirst (ids: int[]) i =
    let mutable first = true
    for j = 0 to i - 1 do
        if ids.[j] = ids.[i] then first <- false
    first

// The submission carries a fence, so its reply follows GPU completion. Then the
// images are detached, but not released; only the desktop stays attached. These
// are only the layers to redraw, so a failure counts its layer among them.
let private vgpuImageDraw (ids: int[]) (words: int[]) =
    // A resize detaches the desktop it releases, so this is only a safeguard.
    if vgpuDesktopBound <> 0 && vgpuDesktopBound <> vgpuResource then vgpuDesktopClose () |> ignore
    if vgpuDesktopState = 0 && vgpu3dCreateContext V.desktopContext vgpuVirglInit then vgpuDesktopState <- 1
    if vgpuDesktopState <> 1 then vgpuImageFail 6 "context creation" -1
    else
        if vgpuDesktopBound = 0 && vgpu3dBind V.desktopContext vgpuResource then vgpuDesktopBound <- vgpuResource
        let mutable bound = vgpuDesktopBound = vgpuResource
        let mutable i = 0
        while bound && i < ids.Length do
            if vgpuImageFirst ids i then bound <- vgpu3dBind V.desktopContext ids.[i]
            i <- i + 1
        let drawn = bound && vgpu3dSubmit V.desktopContext words
        let mutable detached = drawn
        for n = 0 to ids.Length - 1 do
            if detached && vgpuImageFirst ids n then detached <- vgpu3dUnbind V.desktopContext ids.[n]
        // After any failure destroy the context, which detaches the rest.
        let closed = detached || vgpuDesktopClose ()
        if not bound then vgpuImageFail 7 "resource binding" (i - 1)
        elif not drawn then vgpuImageFail 8 "blit submission" -1
        elif not closed then vgpuImageFail 9 "context teardown" -1
        else true

let private vgpuFootprintSave (layers: int[]) count (images: int[]) =
    if count <= vgpuFootprintMax then
        for i = 0 to count - 1 do
            let r = vgpuFootprintRec i
            let p = i * vgpuImageFields
            kWr32 r 0<bytes> (vgpuPack layers.[p + 3] layers.[p + 4])
            kWr32 r 4<bytes> (vgpuPack layers.[p + 5] layers.[p + 6])
            kWr32 r 8<bytes> (vgpuPack layers.[p + 1] layers.[p + 2])
            kWr32 r 12<bytes> images.[i]
        kWr32 (vgpuFootprint ()) 0<bytes> count

// The number of saved destinations, or 0 if they are unknown.
let private vgpuFootprintCount () =
    let count = kRd32 (vgpuFootprint ()) 0<bytes>
    if count > 0 && count <= vgpuFootprintMax then count else 0

// A saved destination as a half-open box. The caller checks its bounds.
let private vgpuFootprintBox i =
    let r = vgpuFootprintRec i
    let at = kRd32 r 0<bytes>
    let size = kRd32 r 4<bytes>
    let x = at &&& 65535
    let y = at >>> 16
    struct (x, y, x + (size &&& 65535), y + (size >>> 16))

// Does layer i show the same pixels at the same place as saved layer j? A
// device ID is never reused, and its image never changes once exported. A
// buffer handle can be recycled, so it proves nothing.
let private vgpuFootprintSame (layers: int[]) (images: int[]) i j =
    let r = vgpuFootprintRec j
    let p = i * vgpuImageFields
    kRd32 r 12<bytes> = images.[i] &&
    kRd32 r 0<bytes> = vgpuPack layers.[p + 3] layers.[p + 4] &&
    kRd32 r 4<bytes> = vgpuPack layers.[p + 5] layers.[p + 6] &&
    kRd32 r 8<bytes> = vgpuPack layers.[p + 1] layers.[p + 2]

let private vgpuFootprintUnchanged (layers: int[]) count (images: int[]) previous =
    let mutable i = 0
    if count = previous then
        while i < count && vgpuFootprintSame layers images i i do i <- i + 1
    i = count

// Is layer i on the desktop already? It must have been there, without
// touching any other layer then or now. No upload touches a layer.
let private vgpuLayerKept (layers: int[]) count (images: int[]) previous i =
    let p = i * vgpuImageFields
    let x = layers.[p + 3]
    let y = layers.[p + 4]
    let x1 = x + layers.[p + 5]
    let y1 = y + layers.[p + 6]
    let mutable matched = false
    let mutable alone = true
    let mutable j = 0
    while alone && j < previous do
        let struct (l, t, r, b) = vgpuFootprintBox j
        if x < r && l < x1 && y < b && t < y1 then
            if not matched && vgpuFootprintSame layers images i j then matched <- true
            else alone <- false
        j <- j + 1
    j <- 0
    while alone && matched && j < count do
        let q = j * vgpuImageFields
        let l = layers.[q + 3]
        let t = layers.[q + 4]
        if j <> i && x < l + layers.[q + 5] && l < x1 && y < t + layers.[q + 6] && t < y1 then alone <- false
        j <- j + 1
    alone && matched

// Pure: are the destinations of these layers disjoint?
let private vgpuLayersDisjoint (layers: int[]) count =
    let mutable disjoint = true
    let mutable i = 1
    while disjoint && i < count do
        let p = i * vgpuImageFields
        let x = layers.[p + 3]
        let y = layers.[p + 4]
        let x1 = x + layers.[p + 5]
        let y1 = y + layers.[p + 6]
        let mutable j = 0
        while disjoint && j < i do
            let q = j * vgpuImageFields
            let l = layers.[q + 3]
            let t = layers.[q + 4]
            if x < l + layers.[q + 5] && l < x1 && y < t + layers.[q + 6] && t < y1 then disjoint <- false
            j <- j + 1
        i <- i + 1
    disjoint

// The same for the saved layers.
let private vgpuFootprintDisjoint previous =
    let mutable disjoint = true
    let mutable i = 1
    while disjoint && i < previous do
        let struct (x, y, x1, y1) = vgpuFootprintBox i
        let mutable j = 0
        while disjoint && j < i do
            let struct (l, t, r, b) = vgpuFootprintBox j
            if x < r && l < x1 && y < b && t < y1 then disjoint <- false
            j <- j + 1
        i <- i + 1
    disjoint

// Equal device ID and translation mean the same immutable source pixels,
// even when the compositor partitioned the image differently last time.
let private vgpuSameMapping id sx sy j =
    let r = vgpuFootprintRec j
    if kRd32 r 12<bytes> <> id then false
    else
        let pos = kRd32 r 0<bytes>
        let src = kRd32 r 8<bytes>
        (src &&& 65535) - (pos &&& 65535) = sx && (src >>> 16) - (pos >>> 16) = sy

// Trim from the box to draw for layer i what the desktop already shows of it.
// Return whether nothing is left, and whether an interior match needs a split.
// The caller has checked that the saved layers are disjoint, so each is still
// intact, and that the new ones are, so no other draw touches this box.
// A saved box must span a whole side of the remaining box to cut it, so that a
// box remains. It cannot meet the rest afterwards, which bounds the cuts by
// `previous`. A cut can enable an earlier saved box, so go around until a whole
// round cuts nothing.
let private vgpuLayerTrim (layers: int[]) count (images: int[]) previous i =
    let p = i * vgpuImageFields
    let mutable x = layers.[p + 3]
    let mutable y = layers.[p + 4]
    let mutable x1 = x + layers.[p + 5]
    let mutable y1 = y + layers.[p + 6]
    let shiftX = layers.[p + 1] - x
    let shiftY = layers.[p + 2] - y
    let mutable j = 0
    let mutable idle = 0 // saved layers tried since the last cut
    let mutable split = false
    while idle < previous && x < x1 && y < y1 do
        idle <- idle + 1
        if vgpuSameMapping images.[i] shiftX shiftY j then
            let struct (l, t, r, b) = vgpuFootprintBox j
            if x < r && l < x1 && y < b && t < y1 then
                if l <= x && r >= x1 then
                    if t <= y then
                        y <- min b y1
                        idle <- 0
                    elif b >= y1 then
                        y1 <- t
                        idle <- 0
                elif t <= y && b >= y1 then
                    // It does not span the width, so it covers one end at most.
                    if l <= x then
                        x <- r
                        idle <- 0
                    elif r >= x1 then
                        x1 <- l
                        idle <- 0
                // A cut restarts the search; only the final round matters.
                split <- idle <> 0
        j <- if j + 1 = previous then 0 else j + 1
    images.[2 * count + i] <- vgpuPack x y
    images.[3 * count + i] <- vgpuPack x1 y1
    struct (x >= x1 || y >= y1, split)

// Keep the one-box fast path for ordinary changes, including cursor motion.
// If occlusion or interior matches remain, the boxes are a safe fallback.
let private vgpuImageKeep (layers: int[]) count (images: int[]) previous =
    let disjoint = vgpuLayersDisjoint layers count && vgpuFootprintDisjoint previous
    let mutable draws = 0
    let mutable refine = not disjoint
    for i = 0 to count - 1 do
        let struct (shown, split) =
            if disjoint then vgpuLayerTrim layers count images previous i
            else struct (vgpuLayerKept layers count images previous i, false)
        if shown then images.[count + i] <- 0
        else
            draws <- draws + 1
            if split then refine <- true
    struct (draws, refine)

// Pure: is this half-open box inside the destination of one opaque layer?
let private vgpuBoxCovered (layers: int[]) count x y x1 y1 =
    let mutable covered = false
    let mutable i = 0
    while not covered && i < count do
        let p = i * vgpuImageFields
        let dx = layers.[p + 3]
        let dy = layers.[p + 4]
        covered <- x >= dx && y >= dy && x1 <= dx + layers.[p + 5] && y1 <= dy + layers.[p + 6]
        i <- i + 1
    covered

// A half-open scratch box, from vgpuDamageRec or vgpuUploadRec.
let private vgpuBoxRead (r: KPtr) =
    let low = kRd32 r 0<bytes>
    let high = kRd32 r 4<bytes>
    struct (low &&& 65535, low >>> 16, high &&& 65535, high >>> 16)

let private vgpuBoxWrite (r: KPtr) x y x1 y1 =
    kWr32 r 0<bytes> (vgpuPack x y)
    kWr32 r 4<bytes> (vgpuPack x1 y1)

let private vgpuCutPush n x y x1 y1 =
    if n < 0 || x >= x1 || y >= y1 then n
    elif n >= vgpuCutMax then -1
    else
        vgpuBoxWrite (vgpuDamageRec n) x y x1 y1
        n + 1

// A single trimmed box can still span two distant reveals. Resolve each
// remaining box front to back: discard what a new foreground layer hides,
// then consult only the topmost previous image at each pixel. Newly visible
// pixels without an old image must be drawn. Never mutate the conservative
// plan: on fragmentation or excessive work it is still valid in its entirety.
let private vgpuImagePieces (layers: int[]) count (images: int[]) previous =
    let mutable pieces = 0
    let mutable budget = vgpuDamageMax * 4
    let mutable i = 0
    while pieces >= 0 && i < count do
        if images.[count + i] <> 0 then
            let p = i * vgpuImageFields
            let sx = layers.[p + 1] - layers.[p + 3]
            let sy = layers.[p + 2] - layers.[p + 4]
            let struct (_, low, high) = vgpuDrawBox images count -1 i
            let x = low &&& 65535
            let y = low >>> 16
            let x1 = high &&& 65535
            let y1 = high >>> 16
            // Do not split an entirely new image along unrelated old edges.
            let mutable first = 0
            let mutable found = false
            while not found && first < previous do
                if vgpuSameMapping images.[i] sx sy first then
                    let struct (l, t, r, b) = vgpuFootprintBox first
                    found <- l < x1 && x < r && t < y1 && y < b
                if not found then first <- first + 1
            let start = pieces
            let mutable omitted = false
            let mutable pending = vgpuCutPush 0 x y x1 y1
            while pending > 0 && pieces >= 0 && budget > 0 do
                pending <- pending - 1
                budget <- budget - 1
                let struct (l, t, r, b) = vgpuBoxRead (vgpuDamageRec pending)
                let mutable left = l
                let mutable top = t
                let mutable right = r
                let mutable bottom = b
                let mutable draw = true
                let mutable hit = false
                // New layers above i, then old layers down through first.
                let mutable j = previous + count - i - 2
                while not hit && j >= first do
                    let struct (x0, y0, u, v) =
                        if j < previous then vgpuFootprintBox j
                        else
                            let q = (i + 1 + j - previous) * vgpuImageFields
                            let u = layers.[q + 3]
                            let v = layers.[q + 4]
                            struct (u, v, u + layers.[q + 5], v + layers.[q + 6])
                    if x0 < r && l < u && y0 < b && t < v then
                        hit <- true
                        left <- max l x0
                        top <- max t y0
                        right <- min r u
                        bottom <- min b v
                        draw <- j < previous && not (vgpuSameMapping images.[i] sx sy j)
                        if not draw then omitted <- true
                        pending <- vgpuCutPush pending l t r top
                        pending <- vgpuCutPush pending l bottom r b
                        pending <- vgpuCutPush pending l top left bottom
                        pending <- vgpuCutPush pending right top r bottom
                    j <- j - 1
                if draw then
                    if pieces >= vgpuPieceMax then pieces <- -1
                    else
                        let recPtr = vgpuPieceRec pieces
                        kWr32 recPtr 0<bytes> i
                        vgpuBoxWrite (kAdd recPtr 4<bytes>) left top right bottom
                        pieces <- pieces + 1
            if pending <> 0 then pieces <- -1
            elif not omitted && pieces > start + 1 then
                // A matching image can itself have been completely hidden.
                // Its old occluders are not useful cuts in the new blit.
                vgpuBoxWrite (kAdd (vgpuPieceRec start) 4<bytes>) x y x1 y1
                pieces <- start + 1
        i <- i + 1
    pieces

// Collect the damage: the dirty boxes, clipped to the desktop, and the first
// `previous` old layers, which left image pixels behind. Skip a box inside one
// layer. The number of boxes, or -1 if an old layer is not on this desktop.
// The caller has checked that they all fit.
let private vgpuImageDamage (layers: int[]) count boxes previous w h =
    let mutable n = 0
    for i = 0 to boxes - 1 do
        let struct (l, t, r, b) = gpuDirtyBox i
        let x = max l 0
        let y = max t 0
        let x1 = min r w
        let y1 = min b h
        if x < x1 && y < y1 && not (vgpuBoxCovered layers count x y x1 y1) then
            vgpuBoxWrite (vgpuDamageRec n) x y x1 y1
            n <- n + 1
    let mutable i = 0
    while n >= 0 && i < previous do
        let struct (x, y, x1, y1) = vgpuFootprintBox i
        if x < 0 || y < 0 || x1 <= x || y1 <= y || x1 > w || y1 > h then n <- -1
        elif not (vgpuBoxCovered layers count x y x1 y1) then
            vgpuBoxWrite (vgpuDamageRec n) x y x1 y1
            n <- n + 1
        i <- i + 1
    n

// The next row after y where a damage box or a layer begins or ends. Between
// two such rows every row needs the same spans.
let private vgpuBandEnd (layers: int[]) count damage y =
    let mutable next = 0x7fffffff
    for i = 0 to damage - 1 do
        let struct (_, t, _, b) = vgpuBoxRead (vgpuDamageRec i)
        if t > y then next <- min next t
        elif b > y then next <- min next b
    for i = 0 to count - 1 do
        let p = i * vgpuImageFields
        let t = layers.[p + 4]
        let b = t + layers.[p + 6]
        if t > y then next <- min next t
        elif b > y then next <- min next b
    next

// The first column from x on that is damaged in row y and in no layer, or -1.
let private vgpuSpanStart (layers: int[]) count damage y x =
    let mutable at = x
    let mutable searching = true
    while searching do
        let mutable next = 0x7fffffff
        for i = 0 to damage - 1 do
            let struct (l, t, r, b) = vgpuBoxRead (vgpuDamageRec i)
            if t <= y && y < b && r > at then next <- min next (max at l)
        if next = 0x7fffffff then
            at <- -1
            searching <- false
        else
            at <- next
            // Step over the layers here. What follows one may be in another, or
            // undamaged, so look again.
            for i = 0 to count - 1 do
                let p = i * vgpuImageFields
                let l = layers.[p + 3]
                let t = layers.[p + 4]
                let r = l + layers.[p + 5]
                if t <= y && y < t + layers.[p + 6] && l <= at && at < r then at <- r
            searching <- at <> next
    at

// The end of the span that vgpuSpanStart found at x.
let private vgpuSpanEnd (layers: int[]) count damage y x =
    let mutable limit = 0x7fffffff
    for i = 0 to count - 1 do
        let p = i * vgpuImageFields
        let l = layers.[p + 3]
        let t = layers.[p + 4]
        if t <= y && y < t + layers.[p + 6] && l > x then limit <- min limit l
    let mutable right = x
    let mutable growing = true
    while growing && right < limit do
        growing <- false
        for i = 0 to damage - 1 do
            let struct (l, t, r, b) = vgpuBoxRead (vgpuDamageRec i)
            if t <= y && y < b && l <= right && r > right then
                right <- r
                growing <- true
    min right limit

// Extend an upload that ends at row y with the same columns, or add one. The
// new number of uploads, or -1 if there is no room.
let private vgpuUploadAdd n x y x1 y1 =
    let mutable i = n - 1
    let mutable merged = false
    while not merged && i >= 0 do
        let r = vgpuUploadRec i
        let struct (left, top, right, bottom) = vgpuBoxRead r
        if left = x && right = x1 && bottom = y then
            vgpuBoxWrite r left top right y1
            merged <- true
        i <- i - 1
    if merged then n
    elif n >= vgpuUploadMax then -1
    else
        vgpuBoxWrite (vgpuUploadRec n) x y x1 y1
        n + 1

// Plan the uploads: exactly the damage outside all layers, as disjoint boxes.
// Sweeping bands of rows, instead of cutting boxes apart, needs no space for
// intermediate pieces. The number of uploads, or -1 if they do not fit.
let private vgpuImageUpload (layers: int[]) count damage =
    let mutable y = 0x7fffffff
    let mutable bottom = 0
    for i = 0 to damage - 1 do
        let struct (_, t, _, b) = vgpuBoxRead (vgpuDamageRec i)
        y <- min y t
        bottom <- max bottom b
    let mutable n = 0
    while n >= 0 && y < bottom do
        let next = vgpuBandEnd layers count damage y
        let mutable x = vgpuSpanStart layers count damage y 0
        while x >= 0 do
            let right = vgpuSpanEnd layers count damage y x
            n <- vgpuUploadAdd n x y right next
            x <- if n < 0 then -1 else vgpuSpanStart layers count damage y right
        y <- next
    n

let private vgpuUploadBox x y x1 y1 =
    vgpuSnapshot vgpuBacking (gpuFbK ()) vgpuPitch x y (x1 - x) (y1 - y)
    vgpuCmd (vgpuRect false vgpuResource x y (x1 - x) (y1 - y)) 24<bytes>

// Send the planned uploads in order, up to the first failure. No command
// touches the plan, which is outside both DMA descriptors.
let private vgpuUploadPlanned uploads =
    let mutable status = vgpuOk
    let mutable i = 0
    while status = vgpuOk && i < uploads do
        let struct (x, y, x1, y1) = vgpuBoxRead (vgpuUploadRec i)
        status <- vgpuUploadBox x y x1 y1
        i <- i + 1
    status

// Flush what this composition wrote: the planned uploads and the trimmed box
// of each drawn layer. With no draws the formats mean nothing, since an
// unchanged request never clears them. The damage is dead once the uploads are
// planned, so its scratch holds the region, which bounds the number of
// commands. Stop at the first failure and return its status.
let private vgpuFlushWritten uploads draws count (images: int[]) pieces =
    let region = vgpuDamageRec 0
    gpuRegionClear region
    for i = 0 to uploads - 1 do
        let struct (x, y, x1, y1) = vgpuBoxRead (vgpuUploadRec i)
        gpuRegionAdd region x y x1 y1
    if draws > 0 then
        let entries = if pieces < 0 then count else pieces
        for j = 0 to entries - 1 do
            let struct (i, low, high) = vgpuDrawBox images count pieces j
            if images.[count + i] <> 0 then
                gpuRegionAdd region (low &&& 65535) (low >>> 16) (high &&& 65535) (high >>> 16)
    let mutable status = vgpuOk
    let mutable i = 0
    while status = vgpuOk && i < gpuRegionCount region do
        let struct (x, y, x1, y1) = gpuRegionBox region i
        status <- vgpuCmd (vgpuRect true vgpuResource x y (x1 - x) (y1 - y)) 24<bytes>
        i <- i + 1
    status

let private vgpuComposeImagesLocked (layers: int[]) count =
    if not vgpuControlLive || not vgpuVirgl then vgpuImageFail 10 "VirGL unavailable" -1
    elif count < 1 || count > layers.Length / vgpuImageFields ||
         count > RENDER_MAX_SUBMIT_BYTES / 4 / vgpuBlitWords then
        vgpuImageFail 11 "invalid layer count" -1
    elif kIsNull (gpuFbK ()) || kIsNull vgpuBacking || vgpuPitch <> gpuFbWidth * 4<bytes> then
        vgpuImageFail 12 "desktop unavailable" -1
    else
        let images = Array.zeroCreate<int> (4 * count)
        if not (vgpuImageCheck layers count images) then false
        elif not (vgpuTakeControl ()) then vgpuImageFail 13 "control queue unavailable" -1
        else
        let w = gpuFbWidth
        let h = gpuFbHeight
        // Plan from the last composition, if the desktop still shows it.
        let boxes = gpuDirtyCount ()
        let previous = vgpuFootprintCount ()
        let known =
            previous > 0 && count <= vgpuFootprintMax && boxes + previous <= vgpuDamageMax &&
            gpuRegionCount (vgpuActive ()) = 0 && gpuRegionCount (vgpuPending ()) = 0
        let same = known && vgpuFootprintUnchanged layers count images previous
        let damage =
            if known then vgpuImageDamage layers count boxes (if same then 0 else previous) w h else -1
        let uploads = if damage < 0 then -1 else vgpuImageUpload layers count damage
        // Otherwise upload the whole desktop and draw every layer.
        let reuse = uploads >= 0
        let struct (boxesToDraw, refine) =
            if not reuse then struct (count, false)
            elif same then struct (0, false)
            else vgpuImageKeep layers count images previous
        let pieces =
            if refine && boxesToDraw > 0 && boxesToDraw <= vgpuPieceMax then
                vgpuImagePieces layers count images previous
            else -1
        let draws = if pieces < 0 then boxesToDraw else pieces
        if reuse && uploads = 0 && draws = 0 then
            // New slices or hidden layers can change the footprint without
            // changing any visible pixels. Keep validated identities only.
            if not same then vgpuFootprintSave layers count images
            true
        else
            let ids = Array.zeroCreate<int> draws
            let words = Array.zeroCreate<int> (draws * vgpuBlitWords)
            if draws > 0 then vgpuImageEncode layers count images pieces ids words
            // A full snapshot supersedes the active and pending batches; reuse
            // requires them empty. Left queued, they would later paint
            // placeholders over the images. This also forgets the footprint
            // until the whole composition succeeds.
            vgpuResetBatch ()
            let status = if reuse then vgpuUploadPlanned uploads else vgpuUploadBox 0 0 w h
            let ok =
                if status <> vgpuOk then
                    vgpuReportFailure "desktop upload" status
                    vgpuImageFail 14 "desktop upload" -1
                elif draws > 0 && not (vgpuImageDraw ids words) then false
                elif reuse then
                    // The footprint proves that the desktop is still selected.
                    let flushed = vgpuFlushWritten uploads draws count images pieces
                    if flushed = vgpuOk then true
                    else
                        vgpuReportFailure "desktop flush" flushed
                        vgpuImageFail 15 "scanout flush" -1
                // Select the desktop in case a direct scanout replaced it. This
                // flow flushes without another CPU transfer over the images.
                elif not (vgpuPresentRegion V.scanResource vgpuResource 0 0 w h) then
                    vgpuImageFail 15 "scanout flush" -1
                else true
            if ok then
                vgpuFootprintSave layers count images
                if reuse && not vgpuRetainSeen then
                    vgpuRetainSeen <- true
                    putS "[GPU-IMAGE] retained uploads="
                    putd uploads
                    putS " draws="
                    putd draws
                    putS " desktop="
                    putd w
                    putS "x"
                    putd h
                    nl ()
            elif vgpuControlLive && vgpuAsync then
                // The discarded damage still has to reach the display.
                gpuRegionAdd (vgpuPending ()) 0 0 w h
                vgpuDue <- deadlineInUs 0L<us>
            ok

// Only the trusted compositor may call this, with visible regions already
// clipped and ordered back to front. On success it must also clear its own
// dirty set: a later CPU flush of those boxes would restore placeholders.
let vgpuComposeImages (layers: int[]) (count: int) : int =
    vgpuLock ()
    let ok = vgpuComposeImagesLocked layers count
    if ok then
        vgpuImageError <- 0
        if not vgpuImageSeen then
            vgpuImageSeen <- true
            putS "[GPU-IMAGE] composed count="
            putd count
            nl ()
    elif not (kIsNull vgpuCmdBuf) then vgpuFootprintClear ()
    vgpuUnlock ()
    if ok then 1 else 0

let private vgpuDoFlushUnlocked x y w h =
    vgpuFootprintClear ()
    if not (vgpuTakeControl ()) then 0
    else
        vgpuSnapshot vgpuBacking (gpuFbK ()) vgpuPitch x y w h
        if vgpuPresentRegion V.flushRegion vgpuResource x y w h then 1 else 0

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
    if resourceId <= 0 || not vgpuControlLive then false
    else
        vgpuLock ()
        let ok =
            if not vgpuVirgl || not (vgpuValidMode w h) || not (vgpuTakeControl ()) then false
            else vgpuPresentRegion V.scanResource resourceId 0 0 w h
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
        // This draws into the framebuffer without marking damage.
        vgpuFootprintClear ()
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
    if not vgpuControlLive || not (vgpuTryLock ()) then struct (0, 0)
    else
        let mutable action = vgpuCall V.checkDisplay 0
        let mutable dimensions = 0
        if action = D.read32 V.deviceConfig 0 then
            let events = vgpuConfig action
            action <- vgpuCall V.resume events
            if action = D.acknowledge V.deviceConfig 4 && events &&& 1 <> 0 && vgpuTakeControl () then
                action <- vgpuCall V.resume (vgpuConfig action)
                if action = V.command V.displayInfo then
                    let status = vgpuGetDisplay ()
                    action <- vgpuCall V.resume status
                    if status = V.displayReply && D.kind action = 0 then dimensions <- action
                    elif status <> V.displayReply then vgpuReportFailure "GET_DISPLAY_INFO" status
        if D.kind action <> 0 then vgpuFault () |> ignore
        let w = V.modeWidth dimensions
        let h = V.modeHeight dimensions
        vgpuUnlock ()
        if w > 8192 || h > 8192 || (w = gpuFbWidth && h = gpuFbHeight) then struct (0, 0)
        else struct (w, h)

let private vgpuSetModeLocked (w: int) (h: int) (bpp: int) : int =
    if not vgpuControlLive || bpp <> 32 || not (vgpuValidMode w h) then 0
    elif w = gpuFbWidth && h = gpuFbHeight then 1
    elif vgpuSpare = 0 || not (vgpuTakeControl ()) then 0
    else
        let struct (published, _, _, _, _) = vgpuModeTransaction false (V.mode w h)
        if published then 1 else 0

let vgpuDoSetMode w h bpp =
    vgpuLock ()
    let rc = vgpuSetModeLocked w h bpp
    vgpuUnlock ()
    rc

// Bind virtio-GPU backend (gpu_disp.fs dispatches on vgpuBound)
let mutable vgpuBound = 0

// One-shot completion of the one permanent binding, for the single strict
// startup coordinator. Negotiated features are visible before the bind ends.
// The waiter is a scalar identity; both are written only under rtLock.
let mutable private vgpuBindFinished = false
let mutable private vgpuBindWaiter : ProcIdentity = 0L<procidentity>

/// True only if the bind finished before the deadline and VirGL is ready.
/// Fails closed on a timeout, a failed bind or a second concurrent waiter.
let internal vgpuAwaitVirglBound (deadline: Deadline) : bool =
    let me = currentProcIdentity ()
    let lk = kptrOf (rtProcAreaGet ())
    rtLock lk
    let finished = vgpuBindFinished
    let registered = not finished && me <> 0L<procidentity> && vgpuBindWaiter = 0L<procidentity>
    if registered then vgpuBindWaiter <- me
    rtUnlock lk
    let completed =
        if finished then true
        elif not registered then false
        else
            try
                Proc.waitUntil (fun () -> vgpuBindFinished) deadline
            finally
                rtLock lk
                if vgpuBindWaiter = me then vgpuBindWaiter <- 0L<procidentity>
                rtUnlock lk
    // A wake can be scheduled late: check the deadline again.
    completed && vgpuBindFinished && not (deadlinePassed deadline) && vgpuBound = 1 && vgpuIsVirglReady ()

let private vgpuPublishBind () =
    // rtSpawn's PID reservation lock: no PID reuse across serial check + wake.
    let lk = kptrOf (rtProcAreaGet ())
    rtLock lk
    cpuMfence ()
    vgpuBindFinished <- true
    // Pairs with the waiter's fence between publishing its sleep and rechecking.
    cpuMfence ()
    let waiter = vgpuBindWaiter
    let pid = int (procIdentityPid waiter)
    let serial = int (int64 waiter >>> 32)
    // The waiter clears its own registration. Never wake a reused pid.
    if pid > 0 && serial > 0 && ipcSerialOfPid pid = serial then rtSignalWaiter pid
    rtUnlock lk

let virtioGpuBind () =
    match rtActorOpen 4 with
    | None -> putS "[GPU-V] provider unavailable\n"
    | Some instance ->
        let struct (entry, record, context) = rtActorToken instance
        vgpuEntry <- entry
        vgpuRecord <- record
        vgpuContext <- context
        if vgpuBackendInit () = 1 then
            vgpuBound <- 1
            putS "[GPU-V] Bound\n"
        else
            vgpuEntry <- 0L
            vgpuRecord <- 0L
            vgpuContext <- 0L
            rtActorClose instance
            putS "[GPU-V] Init failed\n"
    vgpuPublishBind ()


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
