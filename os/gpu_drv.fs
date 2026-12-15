[<AutoOpen>]
module GpuDrv

// ============================================================================
// GPU abstraction layer — dispatch table + IPC protocol + detection
// ============================================================================

// --- IPC opcodes ---
let GPU_GET_INFO     = 1
let GPU_SET_MODE     = 2
let GPU_FILL_RECT    = 3
let GPU_BLIT         = 4
let GPU_FLIP         = 5
let GPU_ALLOC_BUF    = 6
let GPU_FREE_BUF     = 7
let GPU_FLUSH        = 8
let GPU_SUBMIT_BATCH = 9
let GPU_WAIT_FENCE   = 10
let GPU_MAP_BO       = 11

// --- GPU info (filled by backend init or GOP) ---
let mutable gpuFbAddr   = 0
let mutable gpuFbWidth  = 0
let mutable gpuFbHeight = 0
let mutable gpuFbStride = 0
let mutable gpuFbBpp    = 32
let mutable gpuReady    = 0

// --- Closure dispatch table ---
// Backends set these at init time. Default = software fallback.

let mutable gpuDoInit    : unit -> int = fun () -> 0
let mutable gpuDoSetMode : int -> int -> int -> int = fun _ _ _ -> 0
let mutable gpuDoFlip    : int -> int = fun _ -> 0
let mutable gpuDoFlush   : int -> int -> int -> int -> int = fun _ _ _ _ -> 0
// Panel backlight, percent 0..100 (laptops); returns 0 when there is none.
let mutable gpuDoSetBrightness : int -> int = fun _ -> 0
let mutable gpuBrightnessPct = -1      // current backlight level (-1 = no backlight)

// --- Helpers ---
let gpuMin (a: int) (b: int) = if a < b then a else b
let gpuMax (a: int) (b: int) = if a > b then a else b
let gpuClamp (v: int) (lo: int) (hi: int) = gpuMax lo (gpuMin v hi)

let gpuSetBrightness (percent: int) = gpuDoSetBrightness (gpuClamp percent 0 100)

// Console command "brightness [0-100]" (line = chars, len = count), for
// xhci.fs conExec: returns 1 when the line was this command.
let gpuConWordIs (line: int[]) (len: int) (w: string) =
    let a = objAddr w
    let n = (ptrRead64 a >>> 16) &&& 0xFFFF
    let mutable same = if len = n || (len > n && line.[n] = 32) then 1 else 0
    let mutable i = 0
    while same = 1 && i < n do
        if ptrRead8 (a + 16 + i) <> line.[i] then same <- 0
        i <- i + 1
    same

let gpuConNumber (line: int[]) (len: int) (start: int) =
    let mutable v = 0
    let mutable digits = 0
    let mutable i = start
    while i < len do
        let c = line.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10 + (c - 48)
            digits <- digits + 1
        i <- i + 1
    if digits = 0 then -1 else v

let gpuConBrightnessSet (v: int) =
    if gpuSetBrightness v = 1 then
        putS "[CON] brightness set to "
        putd (gpuClamp v 0 100)
        putS "%\n"
    else putS "[CON] no backlight on this display\n"

let gpuConBrightness (line: int[]) (len: int) =
    if gpuConWordIs line len "brightness" = 0 then 0
    else
    let v = gpuConNumber line len 10
    if v >= 0 then gpuConBrightnessSet v
    elif gpuBrightnessPct >= 0 then
        putS "[CON] brightness "
        putd gpuBrightnessPct
        putS "% (brightness 0-100 to change)\n"
    else putS "[CON] no backlight on this display\n"
    1

// --- Dirty-rectangle tracking ---
// One bounding box [x0,x1) x [y0,y1) of pixels changed since the last
// present.  Backends that double buffer (gpu_intel.fs) copy only this box
// into the new back buffer after a flip.
let mutable gpuDirtyAny = 0
let mutable gpuDirtyX0 = 0
let mutable gpuDirtyY0 = 0
let mutable gpuDirtyX1 = 0
let mutable gpuDirtyY1 = 0

let gpuDirtyClear () =
    gpuDirtyAny <- 0
    gpuDirtyX0 <- 0
    gpuDirtyY0 <- 0
    gpuDirtyX1 <- 0
    gpuDirtyY1 <- 0

let gpuDirtyUnion (x0: int) (y0: int) (x1: int) (y1: int) =
    if gpuDirtyAny = 0 then
        gpuDirtyX0 <- x0
        gpuDirtyY0 <- y0
        gpuDirtyX1 <- x1
        gpuDirtyY1 <- y1
        gpuDirtyAny <- 1
    else
        gpuDirtyX0 <- gpuMin gpuDirtyX0 x0
        gpuDirtyY0 <- gpuMin gpuDirtyY0 y0
        gpuDirtyX1 <- gpuMax gpuDirtyX1 x1
        gpuDirtyY1 <- gpuMax gpuDirtyY1 y1

// Mark a rectangle dirty (clipped to the framebuffer; w/h <= 0 = whole screen).
let gpuMarkDirty (x: int) (y: int) (w: int) (h: int) =
    let full = if w <= 0 || h <= 0 then 1 else 0
    let x0 = if full = 1 then 0 else gpuClamp x 0 gpuFbWidth
    let y0 = if full = 1 then 0 else gpuClamp y 0 gpuFbHeight
    let x1 = if full = 1 then gpuFbWidth else gpuClamp (x + w) 0 gpuFbWidth
    let y1 = if full = 1 then gpuFbHeight else gpuClamp (y + h) 0 gpuFbHeight
    if x1 > x0 && y1 > y0 then gpuDirtyUnion x0 y0 x1 y1

// --- Fast span primitives (64-bit stores; XRGB8888, alpha byte ignored) ---
let gpuFillSpan (addr: int) (n: int) (color: int) =
    let c = color &&& 0xFFFFFF
    let c2 = c ||| (c <<< 32)
    let e = addr + n * 4
    let mutable p = addr
    if p < e && (p &&& 7) <> 0 then
        ptrWrite32 p c
        p <- p + 4
    while p + 8 <= e do
        ptrWrite64 p c2
        p <- p + 8
    if p < e then ptrWrite32 p c

let gpuCopySpan64 (dst: int) (src: int) (bytes: int) =
    let mutable i = 0
    while i + 8 <= bytes do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8
    if i < bytes then ptrWrite32 (dst + i) (ptrRead32 (src + i))

let gpuCopySpan32 (dst: int) (src: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite32 (dst + i) (ptrRead32 (src + i))
        i <- i + 4

// Forward copy of n pixels; safe for overlapping spans when dst <= src.
let gpuCopySpan (dst: int) (src: int) (n: int) =
    if ((dst ||| src) &&& 7) = 0 then gpuCopySpan64 dst src (n * 4)
    else gpuCopySpan32 dst src (n * 4)

// Software fill: clipped, 64-bit stores, marks the rect dirty.
let swFillRect (x: int) (y: int) (w: int) (h: int) (color: int) : int =
    if gpuFbAddr = 0 then 0
    else
    let x0 = gpuClamp x 0 gpuFbWidth
    let y0 = gpuClamp y 0 gpuFbHeight
    let x1 = gpuClamp (x + w) 0 gpuFbWidth
    let y1 = gpuClamp (y + h) 0 gpuFbHeight
    let n = x1 - x0
    let mutable py = y0
    while py < y1 && n > 0 do
        gpuFillSpan (gpuFbAddr + py * gpuFbStride + x0 * 4) n color
        py <- py + 1
    if n > 0 && y1 > y0 then gpuDirtyUnion x0 y0 x1 y1
    1

// Software blit from another surface (srcFb/srcStride) into the framebuffer;
// destination-clipped, row copies, marks the rect dirty.
let swBlit (srcFb: int) (srcX: int) (srcY: int) (dstX: int) (dstY: int) (w: int) (h: int) (srcStride: int) : int =
    if gpuFbAddr = 0 then 0
    else
    let dx0 = gpuClamp dstX 0 gpuFbWidth
    let dy0 = gpuClamp dstY 0 gpuFbHeight
    let dx1 = gpuClamp (dstX + w) 0 gpuFbWidth
    let dy1 = gpuClamp (dstY + h) 0 gpuFbHeight
    let n = dx1 - dx0
    let mutable py = dy0
    while py < dy1 && n > 0 do
        let srcRow = srcFb + (srcY + py - dstY) * srcStride + (srcX + dx0 - dstX) * 4
        gpuCopySpan (gpuFbAddr + py * gpuFbStride + dx0 * 4) srcRow n
        py <- py + 1
    if n > 0 && dy1 > dy0 then gpuDirtyUnion dx0 dy0 dx1 dy1
    1

let mutable gpuDoFillRect : int -> int -> int -> int -> int -> int = fun x y w h c -> swFillRect x y w h c
let mutable gpuDoBlit     : int -> int -> int -> int -> int -> int -> int -> int -> int = fun sf sx sy dx dy w h ss -> swBlit sf sx sy dx dy w h ss

// --- Fake GPU MMIO ABI ---
// This is a deliberately small device contract for QEMU experiments. A fake
// Intel/AMD PCI display device can expose these registers in BAR0 while the OS
// exercises vendor-specific discovery and generic framebuffer paths.
let fakeGpuMagic = 0x46534750  // "FSGP"
let fakeGpuVersion = 1
let fakeGpuRegMagic = 0x00
let fakeGpuRegVersion = 0x04
let fakeGpuRegFbBase = 0x10
let fakeGpuRegWidth = 0x20
let fakeGpuRegHeight = 0x24
let fakeGpuRegStride = 0x28
let fakeGpuRegFormat = 0x2C
let fakeGpuRegControl = 0x30
let fakeGpuRegFlushX = 0x40
let fakeGpuRegFlushY = 0x44
let fakeGpuRegFlushW = 0x48
let fakeGpuRegFlushH = 0x4C
let fakeGpuRegFlushCmd = 0x50
let fakeGpuRegModeW = 0x60
let fakeGpuRegModeH = 0x64
let fakeGpuRegModeBpp = 0x68
let fakeGpuSharedFbOffset = 0x1000
let fakeGpuSharedBytes = 16 * 1024 * 1024
let mutable fakeGpuActiveBar = 0

let fakeGpuFlush (bar: int) (x: int) (y: int) (w: int) (h: int) =
    let flushW = if w > 0 then w else gpuFbWidth
    let flushH = if h > 0 then h else gpuFbHeight
    ptrWrite32Off bar fakeGpuRegFlushX x
    ptrWrite32Off bar fakeGpuRegFlushY y
    ptrWrite32Off bar fakeGpuRegFlushW flushW
    ptrWrite32Off bar fakeGpuRegFlushH flushH
    cpuMfence ()
    ptrWrite32Off bar fakeGpuRegFlushCmd 1
    1

let fakeGpuSetMode (bar: int) (w: int) (h: int) (bpp: int) =
    ptrWrite32Off bar fakeGpuRegModeW w
    ptrWrite32Off bar fakeGpuRegModeH h
    ptrWrite32Off bar fakeGpuRegModeBpp bpp
    ptrWrite32Off bar fakeGpuRegControl 2
    1

let fakeGpuActiveFlush (x: int) (y: int) (w: int) (h: int) =
    fakeGpuFlush fakeGpuActiveBar x y w h

let fakeGpuActiveSetMode (w: int) (h: int) (bpp: int) =
    fakeGpuSetMode fakeGpuActiveBar w h bpp

let fakeGpuTryBind (name: string) (bar: int) =
    if bar = 0 then 0
    else
    let mapped = pageMapIdentityRange bar fakeGpuSharedBytes
    if mapped = 0 then
        putS "[GPU-FAKE] Failed to map "
        putS name
        putS " BAR\n"
        0
    else
    let magic = ptrRead32 (bar + fakeGpuRegMagic)
    let version = ptrRead32 (bar + fakeGpuRegVersion)
    if magic <> fakeGpuMagic || version <> fakeGpuVersion then 0
    else
    let rawFb = ptrRead64 (bar + fakeGpuRegFbBase)
    let fb =
        if rawFb > 0 && rawFb < fakeGpuSharedBytes then bar + rawFb
        else rawFb
    let w = ptrRead32 (bar + fakeGpuRegWidth)
    let h = ptrRead32 (bar + fakeGpuRegHeight)
    let stride = ptrRead32 (bar + fakeGpuRegStride)
    let fmt = ptrRead32 (bar + fakeGpuRegFormat)
    if fb = 0 || w <= 0 || h <= 0 || stride < w * 4 then
        putS "[GPU-FAKE] Bad "
        putS name
        putS " device\n"
        0
    else
        gpuFbAddr <- fb
        gpuFbWidth <- w
        gpuFbHeight <- h
        gpuFbStride <- stride
        gpuFbBpp <- 32
        gpuReady <- 1
        fakeGpuActiveBar <- bar
        gpuDoFlush <- fakeGpuActiveFlush
        gpuDoSetMode <- fakeGpuActiveSetMode
        putS "[GPU-FAKE] "
        putS name
        putS " fb="
        putx32 fb
        putS " "
        putd w
        putc 120
        putd h
        putS " stride="
        putd stride
        putS " fmt="
        putd fmt
        nl ()
        1

let fakeGpuTryBindShared (bar: int) =
    if bar = 0 then 0
    else
    let mapped = pageMapIdentityRange bar fakeGpuSharedBytes
    if mapped = 0 then
        putS "[GPU-IVSHMEM] Failed to map BAR\n"
        0
    else
    let magic = ptrRead32 (bar + fakeGpuRegMagic)
    let version = ptrRead32 (bar + fakeGpuRegVersion)
    if magic <> fakeGpuMagic || version <> fakeGpuVersion then 0
    else
    let w = ptrRead32 (bar + fakeGpuRegWidth)
    let h = ptrRead32 (bar + fakeGpuRegHeight)
    let stride = ptrRead32 (bar + fakeGpuRegStride)
    let fmt = ptrRead32 (bar + fakeGpuRegFormat)
    if w <= 0 || h <= 0 || stride < w * 4 then
        putS "[GPU-IVSHMEM] Bad config\n"
        0
    else
        let fb = bar + fakeGpuSharedFbOffset
        ptrWrite64 (bar + fakeGpuRegFbBase) fb
        gpuFbAddr <- fb
        gpuFbWidth <- w
        gpuFbHeight <- h
        gpuFbStride <- stride
        gpuFbBpp <- 32
        gpuReady <- 1
        fakeGpuActiveBar <- bar
        gpuDoFlush <- fakeGpuActiveFlush
        gpuDoSetMode <- fakeGpuActiveSetMode
        putS "[GPU-IVSHMEM] fb="
        putx fb
        putS " "
        putd w
        putc 120
        putd h
        putS " stride="
        putd stride
        putS " fmt="
        putd fmt
        nl ()
        1

// --- GOP info reader ---
// UEFI stub stores GOP info at physical 0x1000 if signature 0x474F5021 present
let gopSignatureAddr = 0x1020

let gopReadInfo () =
    let gi = bootGopInfo ()   // pci.fs: ctx[64] boot-info page, else legacy 0x1000, else 0
    if gi <> 0 then
        gpuFbAddr   <- ptrRead64 gi
        let fbSize  = ptrRead64 (gi + 0x08)
        gpuFbWidth  <- ptrRead32 (gi + 0x10)
        gpuFbHeight <- ptrRead32 (gi + 0x14)
        gpuFbStride <- (ptrRead32 (gi + 0x18)) * 4  // pixelsPerScanLine * 4 bytes
        gpuFbBpp    <- 32
        putS "[GPU] GOP fb="
        putx32 gpuFbAddr
        putS " "
        putd gpuFbWidth
        putc 120
        putd gpuFbHeight
        nl ()
        1
    else 0

// --- GPU detection via PCI class 03h ---
// Scans PCI bus, picks best available GPU, binds backend.
// Priority: Intel Gen12 > Intel Gen9 > AMD RDNA > Virtio-GPU > BGA

let mutable gpuPciBus  = 0
let mutable gpuPciDev  = 0
let mutable gpuPciFunc = 0
let mutable gpuPciVid  = 0
let mutable gpuPciDid  = 0
let mutable gpuPciBar0 = 0
let mutable gpuBackend = 0  // 0=none, 1=virtio, 2=intel, 3=amd, 4=bga, 5=ivshmem-fake

let gpuReadBar (bus: int) (dev: int) (func: int) (barIdx: int) =
    let lo = pciRead32 bus dev func (0x10 + barIdx * 4)
    if lo &&& 1 = 1 then
        lo &&& ~~~0x3
    else
        let baseLo = lo &&& ~~~0xF
        let barType = lo &&& 0x6
        if barType = 0x4 then
            let hi = pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)
            baseLo + hi * (0x10000 * 0x10000)
        else
            baseLo

let gpuReadBar0 (bus: int) (dev: int) (func: int) =
    gpuReadBar bus dev func 0

// Backend bind functions — set by gpu_virtio.fs, gpu_intel.fs, gpu_amd.fs
let mutable gpuBindVirtio : unit -> unit = fun () -> ()
let mutable gpuBindIntel  : unit -> unit = fun () -> ()
let mutable gpuBindAmd    : unit -> unit = fun () -> ()
let mutable gpuBindSw     : unit -> unit = fun () -> ()

let gpuTryBindIvshmemFakeAt (dev: int) (func: int) =
    let id = pciRead32 0 dev func 0x00
    let vid = id &&& 0xFFFF
    let did = (id >>> 16) &&& 0xFFFF
    let mutable result = 0
    if vid = 0x1AF4 && did = 0x1110 then
        let sharedBar = gpuReadBar 0 dev func 2
        putS "[GPU-IVSHMEM] bar2="
        putx sharedBar
        nl ()
        let rc = fakeGpuTryBindShared sharedBar
        if rc = 1 then
            gpuPciBus <- 0
            gpuPciDev <- dev
            gpuPciFunc <- func
            gpuPciVid <- vid
            gpuPciDid <- did
            gpuPciBar0 <- sharedBar
            gpuBackend <- 5
            result <- 1
    result

let gpuDetectIvshmemFake () =
    let mutable result = 0
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if result = 0 then
                result <- gpuTryBindIvshmemFakeAt dev func
            func <- func + 1
        dev <- dev + 1
    result

let gpuTryBindDisplayFakeAt (dev: int) (func: int) =
    let id = pciRead32 0 dev func 0x00
    let vid = id &&& 0xFFFF
    let did = (id >>> 16) &&& 0xFFFF
    let mutable result = 0
    if vid <> 0xFFFF then
        let classCode = pciRead32 0 dev func 0x08
        let baseClass = (classCode >>> 24) &&& 0xFF
        // Intel display devices are left to gpuDetect -> gpuBindIntel
        // (gpu_intel.fs: GOP takeover, else the fake ABI / GOP fallback).
        if baseClass = 0x03 && vid <> 0x8086 then
            let bar = gpuReadBar0 0 dev func
            pciEnableMemoryBusMaster 0 dev func
            let rc = fakeGpuTryBind "PCI" bar
            if rc = 1 then
                gpuPciBus <- 0
                gpuPciDev <- dev
                gpuPciFunc <- func
                gpuPciVid <- vid
                gpuPciDid <- did
                gpuPciBar0 <- bar
                gpuBackend <- 5
                result <- 1
    result

let gpuDetectFakeDisplay () =
    let mutable result = 0
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if result = 0 then
                result <- gpuTryBindDisplayFakeAt dev func
            func <- func + 1
        dev <- dev + 1
    result

let gpuDetect () =
    // Scan for display controllers (PCI class 03h)
    let mutable dev = 0
    let mutable found = 0
    while dev < 32 do
        let mutable func = 0
        let mutable scanExtraFuncs = 1
        while func < 8 do
            if func = 0 || scanExtraFuncs = 1 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                let did = (id >>> 16) &&& 0xFFFF
                if vid <> 0xFFFF then
                    let classCode = pciRead32 0 dev func 0x08
                    let baseClass = (classCode >>> 24) &&& 0xFF
                    if baseClass = 0x03 then
                        let priority =
                            if vid = 0x8086 then 10       // Intel
                            elif vid = 0x1002 then 8      // AMD
                            elif vid = 0x1AF4 && did = 0x1050 then 5  // Virtio-GPU
                            elif vid = 0x1234 && did = 0x1111 then 2  // BGA
                            else 1
                        if priority > found then
                            found <- priority
                            gpuPciBus  <- 0
                            gpuPciDev  <- dev
                            gpuPciFunc <- func
                            gpuPciVid  <- vid
                            gpuPciDid  <- did
                            gpuPciBar0 <- gpuReadBar0 0 dev func
                    if func = 0 then
                        let hdr = pciRead32 0 dev 0 0x0C
                        if (hdr >>> 16) &&& 0x80 = 0 then scanExtraFuncs <- 0
                else
                    if func = 0 then scanExtraFuncs <- 0
            func <- func + 1
        dev <- dev + 1

    // Bind backend
    if found >= 10 then
        gpuBackend <- 2
        putS "[GPU] Intel "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindIntel ()
    elif found >= 8 then
        gpuBackend <- 3
        putS "[GPU] AMD "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindAmd ()
    elif found >= 5 then
        gpuBackend <- 1
        putS "[GPU] Virtio "
        putx16 gpuPciDid
        nl ()
        gpuBindVirtio ()
    elif found >= 2 then
        gpuBackend <- 4
        putS "[GPU] BGA bar0="
        putx32 gpuPciBar0
        nl ()
        gpuBindSw ()
    else
        let fake = gpuDetectIvshmemFake ()
        if fake = 0 then
            putS "[GPU] No display controller\n"

// ============================================================================
// Compositor (track J).  Client surfaces are bufs (ipc.fs).  A client draws
// into a buf and hands one reference to the GPU proc with GPU_SURF_PRESENT
// (a hand-off: the client does not release it).  The GPU proc composes every
// surface -- slot order is z order, back to front -- over the desktop colour
// into the draw buffer and presents the damaged box (a flip on Intel).  It
// keeps each surface's current buf until the next present replaces it or
// the surface is destroyed, so moves and overlaps recompose without the
// client; the replaced buf is released right after the compose that stops
// showing it.  Screen work runs under the console hook's lock (base.fs
// putcHookLock), so a log line mirrored from another CPU cannot interleave.
//
// Requests: [op][a][b][c][d] (i32), reply [rc]:
//   GPU_SURF_CREATE  x y w h       -> sid, or -1 (table full / bad size)
//   GPU_SURF_PRESENT sid buf stride -> 1, or 0 (bad sid / buf too small: the
//                                      reference is released anyway)
//   GPU_SURF_MOVE    sid x y        -> 1 / 0
//   GPU_SURF_DESTROY sid            -> 1 / 0
// ============================================================================
let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let gpuSurfMax = 8
let gpuSurfBg = 0x1E2430
let mutable gpuSurfTab = 0          // gpuSurfMax slots x 8 i64: used buf x y w h stride -
let mutable gpuSurfComposes = 0
// GT fence test (J3: a lock-free read of the GT seqno, no proc state), for
// fenced presents.  GT work itself goes by message to gtReqRing.
let mutable gpuFenceSignaled : int -> int = fun _ -> 1
// Output modeset hooks (J2's intel_*.fs sets them at bind time); called only
// from the GPU proc, the only toucher of display registers after boot.
let mutable gpuDoOutEnable : int -> int -> int = fun _ _ -> 0     // output, mode index
let mutable gpuDoOutDisable : int -> int = fun _ -> 0
let mutable gpuDoOutRetrain : int -> int = fun _ -> 0
// Output service (J2: hotplug detect/report, a library run in this proc):
// the GPU proc loop calls it at least every gpuOutPeriodUs.
let mutable gpuDoOutService : unit -> unit = fun () -> ()
let gpuOutPeriodUs = 20000
let mutable gpuOutSvcT = 0
let mutable gpuOutSvcRuns = 0
let gpuOutServiceMaybe () =
    let now = cpuRdtsc ()
    if now - gpuOutSvcT >= gpuOutPeriodUs * tscPerUs then
        gpuOutSvcT <- now
        gpuOutSvcRuns <- gpuOutSvcRuns + 1
        gpuDoOutService ()
let mutable gpuSurfReleased = 0
let mutable gpuReqRingG = 0         // set by gpuProc (one client at a time)
let mutable gpuRespRingG = 0

let gpuSurfF (sid: int) (f: int) = gpuSurfTab + sid * 64 + f * 8
let gpuSurfGet (sid: int) (f: int) = ptrRead64 (gpuSurfF sid f)
let gpuSurfSet (sid: int) (f: int) (v: int) = ptrWrite64 (gpuSurfF sid f) v

let gpuSurfInit () =
    if gpuSurfTab = 0 then
        let h = bufAlloc 4096
        if h <> 0 then
            bufFill h 0 4096 0
            gpuSurfTab <- bufAddr h

let gpuScreenLock () =
    let lk = objAddr putcHookLock + 16
    while cpuXchg64 lk 1 <> 0 do
        cpuPause ()
    ptrWrite64 (lk + 8) (putcCpuTag ())

let gpuScreenUnlock () =
    let lk = objAddr putcHookLock + 16
    ptrWrite64 (lk + 8) 0
    ptrWrite64 lk 0

let gpuSurfBlitBox (s: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    if gpuSurfGet s 0 = 1 && gpuSurfGet s 1 <> 0 then
        let x = gpuSurfGet s 2
        let y = gpuSurfGet s 3
        let ix0 = gpuMax bx0 x
        let iy0 = gpuMax by0 y
        let ix1 = gpuMin bx1 (x + gpuSurfGet s 4)
        let iy1 = gpuMin by1 (y + gpuSurfGet s 5)
        if ix1 > ix0 && iy1 > iy0 then
            let _ = gpuDoBlit (bufAddr (gpuSurfGet s 1)) (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) (gpuSurfGet s 6)
            ()

// Recompose a screen box: desktop colour, then every surface back to front.
let gpuSurfComposeBox (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx0 = gpuClamp x0 0 gpuFbWidth
    let cy0 = gpuClamp y0 0 gpuFbHeight
    let cx1 = gpuClamp x1 0 gpuFbWidth
    let cy1 = gpuClamp y1 0 gpuFbHeight
    if cx1 > cx0 && cy1 > cy0 then
        let _ = gpuDoFillRect cx0 cy0 (cx1 - cx0) (cy1 - cy0) gpuSurfBg
        let mutable s = 0
        while s < gpuSurfMax do
            gpuSurfBlitBox s cx0 cy0 cx1 cy1
            s <- s + 1
        gpuSurfComposes <- gpuSurfComposes + 1

let gpuSurfComposeSlot (s: int) =
    let x = gpuSurfGet s 2
    let y = gpuSurfGet s 3
    gpuSurfComposeBox x y (x + gpuSurfGet s 4) (y + gpuSurfGet s 5)

let gpuSurfFlushDirty () =
    if gpuDirtyAny = 1 then
        let x = gpuDirtyX0
        let y = gpuDirtyY0
        let _ = gpuDoFlush x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
        ()

let gpuSurfOk (sid: int) = if gpuSurfTab <> 0 && sid >= 0 && sid < gpuSurfMax && gpuSurfGet sid 0 = 1 then 1 else 0

let gpuSurfRelease (h: int) =
    if h <> 0 then
        bufRelease h
        gpuSurfReleased <- gpuSurfReleased + 1

let gpuSurfCreate (x: int) (y: int) (w: int) (h: int) =
    gpuSurfInit ()
    let mutable sid = -1
    let mutable s = 0
    while s < gpuSurfMax && gpuSurfTab <> 0 do
        if sid < 0 && gpuSurfGet s 0 = 0 then sid <- s
        s <- s + 1
    if sid >= 0 && w > 0 && h > 0 then
        gpuSurfSet sid 0 1
        gpuSurfSet sid 1 0
        gpuSurfSet sid 2 x
        gpuSurfSet sid 3 y
        gpuSurfSet sid 4 w
        gpuSurfSet sid 5 h
        gpuSurfSet sid 6 (w * 4)
        sid
    else -1

let gpuSurfPresent (sid: int) (buf: int) (stride0: int) =
    let ok = gpuSurfOk sid
    let w = if ok = 1 then gpuSurfGet sid 4 else 0
    let h = if ok = 1 then gpuSurfGet sid 5 else 0
    let stride = if stride0 > 0 then stride0 else w * 4
    let fits = if ok = 1 && bufValid buf = 1 && stride >= w * 4 && bufCap buf >= stride * h then 1 else 0
    if fits = 0 then
        if bufValid buf = 1 then gpuSurfRelease buf
        0
    else
    let old = gpuSurfGet sid 1
    gpuSurfSet sid 1 buf
    gpuSurfSet sid 6 stride
    gpuScreenLock ()
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    gpuSurfRelease old
    1

let gpuSurfMove (sid: int) (nx: int) (ny: int) =
    if gpuSurfOk sid = 0 then 0
    else
    gpuScreenLock ()
    let ox = gpuSurfGet sid 2
    let oy = gpuSurfGet sid 3
    gpuSurfSet sid 2 nx
    gpuSurfSet sid 3 ny
    gpuSurfComposeBox ox oy (ox + gpuSurfGet sid 4) (oy + gpuSurfGet sid 5)
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    1

let gpuSurfDestroy (sid: int) =
    if gpuSurfOk sid = 0 then 0
    else
    let old = gpuSurfGet sid 1
    gpuScreenLock ()
    gpuSurfSet sid 0 0
    gpuSurfSet sid 1 0
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    gpuSurfRelease old
    1

// Wake flag (state buf +2072: [flag:i32][waiter state addr:i32], the
// WaitFlag protocol).  An ISR sets the flag and moves the waiter SLEEPING ->
// READY with lock cmpxchg (proc.fs wake helper); procs call gpuKick.  The GPU
// proc then re-checks its work (fences, events).
let mutable gpuProcPid = 0
let mutable gpuKicks = 0
let gpuWakeFlagAddr () = gpuSurfTab + 2072

let gpuKick () =
    if gpuSurfTab <> 0 then
        let f = gpuWakeFlagAddr ()
        ptrWrite32 f 1
        let st = ptrRead32 (f + 4)
        if st <> 0 then
            spinLock schedLock
            if ptrRead64 st = PROC_SLEEPING then ptrWrite64 st PROC_READY
            spinUnlock schedLock

// Client side: one request, wait for the reply (one client at a time).
let gpuCall (op: int) (a: int) (b: int) (c: int) (d: int) =
    let msg = msgAlloc 32
    if msg <= 0 || gpuReqRingG = 0 then -1
    else
    msgWriteI32 msg 0 op
    msgWriteI32 msg 4 a
    msgWriteI32 msg 8 b
    msgWriteI32 msg 12 c
    msgWriteI32 msg 16 d
    if ringTryWriteWake gpuReqRingG msg <> 1 then
        msgRelease msg
        -1
    else
    let resp = sync (Recv gpuRespRingG) 0
    let rc = msgReadI32 resp 0
    msgRelease resp
    rc

// --- GPU driver process (IPC server) ---
let gpuProc (reqRing: int) (respRing: int) =
    putS "[GPU-P] started\n"
    gpuSurfInit ()
    gpuProcPid <- getMyPid ()
    gpuReqRingG <- reqRing
    gpuRespRingG <- respRing

    let mutable running = 1
    while running = 1 do
        let msg = sync (Choose(Recv reqRing, Wrap(WaitFlag (gpuWakeFlagAddr ()), fun _ -> 0))) (gpuOutPeriodUs * tscPerUs)
        if msg = 0 then gpuKicks <- gpuKicks + 1
        gpuOutServiceMaybe ()
        if msg > 0 then
            let op = msgReadI32 msg 0
            let resp = msgAlloc 32
            if resp > 0 then
                if op = GPU_GET_INFO then
                    msgWriteI32 resp 0 1  // status OK
                    msgWriteI32 resp 4 gpuFbWidth
                    msgWriteI32 resp 8 gpuFbHeight
                    msgWriteI32 resp 12 gpuFbStride
                    msgWriteI32 resp 16 gpuFbAddr
                    msgWriteI32 resp 20 gpuBackend
                elif op = GPU_SET_MODE then
                    let w = msgReadI32 msg 4
                    let h = msgReadI32 msg 8
                    let bpp = msgReadI32 msg 12
                    let rc = gpuDoSetMode w h bpp
                    msgWriteI32 resp 0 rc
                elif op = GPU_FILL_RECT then
                    let x = msgReadI32 msg 4
                    let y = msgReadI32 msg 8
                    let w = msgReadI32 msg 12
                    let h = msgReadI32 msg 16
                    let c = msgReadI32 msg 20
                    let rc = gpuDoFillRect x y w h c
                    msgWriteI32 resp 0 rc
                elif op = GPU_FLIP then
                    let buf = msgReadI32 msg 4
                    let rc = gpuDoFlip buf
                    msgWriteI32 resp 0 rc
                elif op = GPU_FLUSH then
                    let x = msgReadI32 msg 4
                    let y = msgReadI32 msg 8
                    let w = msgReadI32 msg 12
                    let h = msgReadI32 msg 16
                    let rc = gpuDoFlush x y w h
                    msgWriteI32 resp 0 rc
                elif op = GPU_BLIT then
                    let sf = msgReadI32 msg 4
                    let sx = msgReadI32 msg 8
                    let sy = msgReadI32 msg 12
                    let dx = msgReadI32 msg 16
                    let dy = msgReadI32 msg 20
                    let w  = msgReadI32 msg 24
                    let h  = msgReadI32 msg 28
                    let ss = if msgReadI32 msg 32 > 0 then msgReadI32 msg 32 else gpuFbStride
                    let rc = gpuDoBlit sf sx sy dx dy w h ss
                    msgWriteI32 resp 0 rc
                elif op = GPU_SURF_CREATE then
                    msgWriteI32 resp 0 (gpuSurfCreate (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12) (msgReadI32 msg 16))
                elif op = GPU_SURF_PRESENT then
                    msgWriteI32 resp 0 (gpuSurfPresent (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12))
                elif op = GPU_SURF_MOVE then
                    msgWriteI32 resp 0 (gpuSurfMove (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12))
                elif op = GPU_SURF_DESTROY then
                    msgWriteI32 resp 0 (gpuSurfDestroy (msgReadI32 msg 4))
                else
                    msgWriteI32 resp 0 0  // unknown op
                msgRelease msg
                let _ = ringTryWriteWake respRing resp
                ()
            else
                msgRelease msg
