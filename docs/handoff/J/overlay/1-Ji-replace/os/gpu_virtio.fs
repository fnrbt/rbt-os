[<AutoOpen>]
module GpuVirtio

// ============================================================================
// Virtio-GPU backend — extracted from gpu.fs
// ============================================================================

// int32 port (os/addr.fs): the virtio cfg windows are MmioBase, the command
// page and the scanout backing are KPtr; virtio.fs/base.fs still take raw
// ints, so their call sites convert with `int` until those files are ported.
let mutable vgpuCommon : MmioBase = mmioOf 0L
let mutable vgpuNotify : MmioBase = mmioOf 0L
let mutable vgpuNotifyMul = 0
let mutable vgpuQI = 4
let mutable vgpuCmdBuf : KPtr = kptrNull
let mutable vgpuFbAddr : KPtr = kptrNull
let mutable vgpuFbW = 0
let mutable vgpuFbH = 0
let mutable vgpuVirgl = 0              // 1 if host accepted VIRTIO_GPU_F_VIRGL
let mutable vgpuCapsetId = 0           // virgl capset id (1 = virgl, 2 = virgl2)
let mutable vgpuCapsetMaxVer = 0
let mutable vgpuCapsetMaxSize = 0

let vgpuWriteHdr (buf: KPtr) (cmdType: int) =
    kWr32 buf 0<bytes> cmdType
    kWr32 buf 4<bytes> 0
    kWr64 buf 8<bytes> 0L
    kWr32 buf 16<bytes> 0
    kWr32 buf 20<bytes> 0

// Bus address of a spot in the command page, for a descriptor.
let vgpuDma (k: KPtr) : int = int (dmaRaw (dmaOfKva k))

let vgpuCmd (reqLen: int) (respLen: int) =
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    let respAddr = kAdd vgpuCmdBuf 512<bytes>
    let mutable zi = 0
    while zi < respLen do
        kWr8 respAddr (zi * 1<bytes>) 0
        zi <- zi + 1
    let d0 = vqAllocDescQ qi
    let d1 = vqAllocDescQ qi
    if d0 < 0 || d1 < 0 then 0
    else
        vqSetDescChain qi d0 (vgpuDma reqAddr) reqLen 0 d1
        vqSetDesc qi d1 (vgpuDma respAddr) respLen 2
        vqPushAvail qi d0
        vqNotifyModern (int vgpuCommon) (int vgpuNotify) vgpuNotifyMul 0
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            let ud = vqPollUsed qi
            if ud >= 0 then done_ <- 1
            else
                timeout <- timeout - 1
                cpuPause ()
        vqFreeDescQ qi d1
        vqFreeDescQ qi d0
        if done_ = 1 then kRd32 respAddr 0<bytes>
        else 0

let vgpuTransfer (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0105
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    // offset: where the rect starts in the backing (QEMU copies row r from
    // offset + r * stride, so 0 would send the top-left rows for any y/x)
    kWr64 cmd 40<bytes> (int64 y * int64 vgpuFbW * 4L + int64 x * 4L)
    kWr32 cmd 48<bytes> 1
    kWr32 cmd 52<bytes> 0
    vgpuCmd 56 24

// GET_CAPSET_INFO probe: ask the host which 3D capset lives at capsetIndex.
// On success records id/max-version/max-size; on failure returns 0.
let vgpuGetCapsetInfo (capsetIndex: int) : int =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0107            // GET_CAPSET_INFO
    kWr32 cmd 24<bytes> capsetIndex
    kWr32 cmd 28<bytes> 0
    let respType = vgpuCmd 32 40
    let resp = kAdd vgpuCmdBuf 512<bytes>
    // 0x1102 = RESP_OK_CAPSET_INFO. Any other code (e.g. 0x1100 OK_NODATA)
    // means virglrenderer didn't enumerate a capset for this index, even
    // though the VIRGL feature was negotiated — the host GL context can be
    // up but unable to expose a virgl capset.
    if respType = 0x1102 then
        vgpuCapsetId      <- kRd32 resp 24<bytes>
        vgpuCapsetMaxVer  <- kRd32 resp 28<bytes>
        vgpuCapsetMaxSize <- kRd32 resp 32<bytes>
        1
    else
        putS "[GPU-V] CapsetInfo["
        putd capsetIndex
        putS "] resp="
        putx32 respType
        nl ()
        0

let vgpuFlushRect (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0104
    kWr32 cmd 24<bytes> x
    kWr32 cmd 28<bytes> y
    kWr32 cmd 32<bytes> w
    kWr32 cmd 36<bytes> h
    kWr32 cmd 40<bytes> 1
    kWr32 cmd 44<bytes> 0
    vgpuCmd 48 24

// Virtio-GPU backend init — called by gpuDetect
let vgpuBackendInit () : int =
    // Use PCI info from gpuDetect
    let bus = gpuPciBus
    let dev = gpuPciDev
    let func = gpuPciFunc
    pciEnableBusMaster bus dev func
    vgpuCommon <- mmioOf (int64 (virtioPciFindCfg bus dev func 1))
    vgpuNotify <- mmioOf (int64 (virtioPciFindCfg bus dev func 2))
    vgpuNotifyMul <- virtioNotifyMul bus dev func
    if int64 vgpuCommon = 0L || int64 vgpuNotify = 0L then
        putS "[GPU-V] No caps\n"
        0
    else

    putS "[GPU-V] common="
    putx32 (int vgpuCommon)
    putS " notify="
    putx32 (int vgpuNotify)
    nl ()

    // Negotiate VIRTIO_F_VERSION_1 (bit 32 = high word bit 0) and
    // VIRTIO_GPU_F_VIRGL (low word bit 0).
    let acceptedLo = virtioModernInitWithFeatures (int vgpuCommon) 0x1 0x1
    vgpuVirgl <- acceptedLo &&& 0x1
    if vgpuVirgl = 1 then putS "[GPU-V] VIRGL accepted\n"
    else putS "[GPU-V] VIRGL not offered (2D-only)\n"
    let qSize = vqInitQueueModern vgpuQI (int vgpuCommon) 0
    putS "[GPU-V] Q="
    putd qSize
    nl ()

    vgpuCmdBuf <- pageAllocK ()
    if int64 vgpuCmdBuf = 0L then 0
    else
    memzero (int vgpuCmdBuf) 4096

    // GET_DISPLAY_INFO
    vgpuWriteHdr vgpuCmdBuf 0x0100
    let r1 = vgpuCmd 24 408
    let resp = kAdd vgpuCmdBuf 512<bytes>
    let dispW = kRd32 resp ((24 + 8) * 1<bytes>)
    let dispH = kRd32 resp ((24 + 12) * 1<bytes>)
    if dispW = 0 || dispH = 0 then
        vgpuFbW <- 1024
        vgpuFbH <- 768
    else
        vgpuFbW <- dispW
        vgpuFbH <- dispH
    putS "[GPU-V] Disp "
    putd vgpuFbW; putc 120; putd vgpuFbH
    nl ()

    // RESOURCE_CREATE_2D
    let cmd2 = vgpuCmdBuf
    vgpuWriteHdr cmd2 0x0101
    kWr32 cmd2 24<bytes> 1       // resource_id
    kWr32 cmd2 28<bytes> 1       // format B8G8R8A8_UNORM
    kWr32 cmd2 32<bytes> vgpuFbW
    kWr32 cmd2 36<bytes> vgpuFbH
    let _ = vgpuCmd 40 24

    // Allocate framebuffer
    let fbBytes = vgpuFbW * vgpuFbH * 4
    let fbPages = (fbBytes + 4095) / 4096
    vgpuFbAddr <- pageAllocContiguousK fbPages
    if int64 vgpuFbAddr = 0L then 0
    else
    memzero (int vgpuFbAddr) (fbPages * 4096)

    // RESOURCE_ATTACH_BACKING
    let cmd3 = vgpuCmdBuf
    vgpuWriteHdr cmd3 0x0106
    kWr32 cmd3 24<bytes> 1
    kWr32 cmd3 28<bytes> 1
    kWr64 cmd3 32<bytes> (dmaRaw (dmaOfKva vgpuFbAddr))
    kWr32 cmd3 40<bytes> fbBytes
    kWr32 cmd3 44<bytes> 0
    let _ = vgpuCmd 48 24

    // SET_SCANOUT
    let cmd4 = vgpuCmdBuf
    vgpuWriteHdr cmd4 0x0103
    kWr32 cmd4 24<bytes> 0
    kWr32 cmd4 28<bytes> 0
    kWr32 cmd4 32<bytes> vgpuFbW
    kWr32 cmd4 36<bytes> vgpuFbH
    kWr32 cmd4 40<bytes> 0
    kWr32 cmd4 44<bytes> 1
    let _ = vgpuCmd 48 24

    // If VIRGL was accepted, probe capset 0 and report what the host offers.
    if vgpuVirgl = 1 then
        let ok = vgpuGetCapsetInfo 0
        if ok = 1 then
            putS "[GPU-V] Capset id="
            putd vgpuCapsetId
            putS " maxVer="
            putd vgpuCapsetMaxVer
            putS " maxSize="
            putd vgpuCapsetMaxSize
            nl ()
        else
            putS "[GPU-V] Capset probe failed\n"

    // Update global GPU state
    gpuSetFb vgpuFbAddr
    gpuFbWidth  <- vgpuFbW
    gpuFbHeight <- vgpuFbH
    gpuFbStride <- vgpuFbW * 4
    gpuReady    <- 1
    1

// Virtio-GPU flush: transfer + flush for a region
let vgpuDoFlush (x: int) (y: int) (w: int) (h: int) : int =
    let _ = vgpuTransfer x y w h
    let _ = vgpuFlushRect x y w h
    1

// Virtio-GPU set mode (re-create resource at new size)
let vgpuDoSetMode (w: int) (h: int) (bpp: int) : int =
    // For now, only support re-init at current size
    // Full resize would need destroy + recreate resource
    0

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
    if gpuFbAddr <> 0 && gpuFbWidth > 0 && gpuFbHeight > 0 && gpuFbStride >= gpuFbWidth * 4 then
        putS "[GPU-BGA] keeping the GOP mode\n"
    else
        bgaSetMode bgaFbAddr 1024 768
        gpuFbAddr   <- bgaFbAddr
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

