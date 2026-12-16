[<AutoOpen>]
module GpuVirtio

// ============================================================================
// Virtio-GPU backend — extracted from gpu.fs
// ============================================================================

let mutable vgpuCommon = 0
let mutable vgpuNotify = 0
let mutable vgpuNotifyMul = 0
let mutable vgpuQI = 4
let mutable vgpuCmdBuf = 0
let mutable vgpuFbAddr = 0
let mutable vgpuFbW = 0
let mutable vgpuFbH = 0
let mutable vgpuVirgl = 0              // 1 if host accepted VIRTIO_GPU_F_VIRGL
let mutable vgpuCapsetId = 0           // virgl capset id (1 = virgl, 2 = virgl2)
let mutable vgpuCapsetMaxVer = 0
let mutable vgpuCapsetMaxSize = 0

let vgpuWriteHdr (buf: int) (cmdType: int) =
    ptrWrite32 buf cmdType
    ptrWrite32 (buf + 4) 0
    ptrWrite64 (buf + 8) 0
    ptrWrite32 (buf + 16) 0
    ptrWrite32 (buf + 20) 0

let vgpuCmd (reqLen: int) (respLen: int) =
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    let respAddr = vgpuCmdBuf + 512
    let mutable zi = 0
    while zi < respLen do
        ptrWrite8 (respAddr + zi) 0
        zi <- zi + 1
    let d0 = vqAllocDescQ qi
    let d1 = vqAllocDescQ qi
    if d0 < 0 || d1 < 0 then 0
    else
        vqSetDescChain qi d0 reqAddr reqLen 0 d1
        vqSetDesc qi d1 respAddr respLen 2
        vqPushAvail qi d0
        vqNotifyModern vgpuCommon vgpuNotify vgpuNotifyMul 0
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
        if done_ = 1 then ptrRead32 respAddr
        else 0

let vgpuTransfer (x: int) (y: int) (w: int) (h: int) =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0105
    ptrWrite32 (cmd + 24) x
    ptrWrite32 (cmd + 28) y
    ptrWrite32 (cmd + 32) w
    ptrWrite32 (cmd + 36) h
    // offset: where the rect starts in the backing (QEMU copies row r from
    // offset + r * stride, so 0 would send the top-left rows for any y/x)
    ptrWrite64 (cmd + 40) (y * vgpuFbW * 4 + x * 4)
    ptrWrite32 (cmd + 48) 1
    ptrWrite32 (cmd + 52) 0
    vgpuCmd 56 24

// GET_CAPSET_INFO probe: ask the host which 3D capset lives at capsetIndex.
// On success records id/max-version/max-size; on failure returns 0.
let vgpuGetCapsetInfo (capsetIndex: int) : int =
    let cmd = vgpuCmdBuf
    vgpuWriteHdr cmd 0x0107            // GET_CAPSET_INFO
    ptrWrite32 (cmd + 24) capsetIndex
    ptrWrite32 (cmd + 28) 0
    let respType = vgpuCmd 32 40
    let resp = vgpuCmdBuf + 512
    // 0x1102 = RESP_OK_CAPSET_INFO. Any other code (e.g. 0x1100 OK_NODATA)
    // means virglrenderer didn't enumerate a capset for this index, even
    // though the VIRGL feature was negotiated — the host GL context can be
    // up but unable to expose a virgl capset.
    if respType = 0x1102 then
        vgpuCapsetId      <- ptrRead32 (resp + 24)
        vgpuCapsetMaxVer  <- ptrRead32 (resp + 28)
        vgpuCapsetMaxSize <- ptrRead32 (resp + 32)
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
    ptrWrite32 (cmd + 24) x
    ptrWrite32 (cmd + 28) y
    ptrWrite32 (cmd + 32) w
    ptrWrite32 (cmd + 36) h
    ptrWrite32 (cmd + 40) 1
    ptrWrite32 (cmd + 44) 0
    vgpuCmd 48 24

// Virtio-GPU backend init — called by gpuDetect
let vgpuBackendInit () : int =
    // Use PCI info from gpuDetect
    let bus = gpuPciBus
    let dev = gpuPciDev
    let func = gpuPciFunc
    pciEnableBusMaster bus dev func
    vgpuCommon <- virtioPciFindCfg bus dev func 1
    vgpuNotify <- virtioPciFindCfg bus dev func 2
    vgpuNotifyMul <- virtioNotifyMul bus dev func
    if vgpuCommon = 0 || vgpuNotify = 0 then
        putS "[GPU-V] No caps\n"
        0
    else

    putS "[GPU-V] common="
    putx32 vgpuCommon
    putS " notify="
    putx32 vgpuNotify
    nl ()

    // Negotiate VIRTIO_F_VERSION_1 (bit 32 = high word bit 0) and
    // VIRTIO_GPU_F_VIRGL (low word bit 0).
    let acceptedLo = virtioModernInitWithFeatures vgpuCommon 0x1 0x1
    vgpuVirgl <- acceptedLo &&& 0x1
    if vgpuVirgl = 1 then putS "[GPU-V] VIRGL accepted\n"
    else putS "[GPU-V] VIRGL not offered (2D-only)\n"
    let qSize = vqInitQueueModern vgpuQI vgpuCommon 0
    putS "[GPU-V] Q="
    putd qSize
    nl ()

    vgpuCmdBuf <- pageAlloc ()
    if vgpuCmdBuf = 0 then 0
    else
    memzero vgpuCmdBuf 4096

    // GET_DISPLAY_INFO
    vgpuWriteHdr vgpuCmdBuf 0x0100
    let r1 = vgpuCmd 24 408
    let resp = vgpuCmdBuf + 512
    let dispW = ptrRead32 (resp + 24 + 8)
    let dispH = ptrRead32 (resp + 24 + 12)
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
    ptrWrite32 (cmd2 + 24) 1       // resource_id
    ptrWrite32 (cmd2 + 28) 1       // format B8G8R8A8_UNORM
    ptrWrite32 (cmd2 + 32) vgpuFbW
    ptrWrite32 (cmd2 + 36) vgpuFbH
    let _ = vgpuCmd 40 24

    // Allocate framebuffer
    let fbBytes = vgpuFbW * vgpuFbH * 4
    let fbPages = (fbBytes + 4095) / 4096
    vgpuFbAddr <- pageAllocContiguous fbPages
    if vgpuFbAddr = 0 then 0
    else
    memzero vgpuFbAddr (fbPages * 4096)

    // RESOURCE_ATTACH_BACKING
    let cmd3 = vgpuCmdBuf
    vgpuWriteHdr cmd3 0x0106
    ptrWrite32 (cmd3 + 24) 1
    ptrWrite32 (cmd3 + 28) 1
    ptrWrite64 (cmd3 + 32) vgpuFbAddr
    ptrWrite32 (cmd3 + 40) fbBytes
    ptrWrite32 (cmd3 + 44) 0
    let _ = vgpuCmd 48 24

    // SET_SCANOUT
    let cmd4 = vgpuCmdBuf
    vgpuWriteHdr cmd4 0x0103
    ptrWrite32 (cmd4 + 24) 0
    ptrWrite32 (cmd4 + 28) 0
    ptrWrite32 (cmd4 + 32) vgpuFbW
    ptrWrite32 (cmd4 + 36) vgpuFbH
    ptrWrite32 (cmd4 + 40) 0
    ptrWrite32 (cmd4 + 44) 1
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
    gpuFbAddr   <- vgpuFbAddr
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

