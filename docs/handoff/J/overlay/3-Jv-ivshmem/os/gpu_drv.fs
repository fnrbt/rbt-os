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
// int32 port (os/addr.fs): the draw buffer is read as a KPtr through gpuFbK ()
// and set through gpuSetFb.  Its storage stays the raw gpuFbAddr until the
// files that still assign it directly (gpu_intel, gpu_comp) are ported; then
// the storage becomes a KPtr and gpuFbAddr goes.
let mutable gpuFbAddr   = 0
let mutable gpuFbWidth  = 0
let mutable gpuFbHeight = 0
let mutable gpuFbStride = 0
let mutable gpuFbBpp    = 32
let mutable gpuReady    = 0

let gpuFbK () : KPtr = kptrOf (int64 gpuFbAddr)
let gpuSetFb (k: KPtr) = gpuFbAddr <- int k

// --- Backend dispatch ---
// No closures: gpu_disp.fs (after every backend) calls the bound backend
// directly by gpuBackend.  (A closure the GPU proc stored in a global would
// dangle after that proc's next collection: GC roots are only the stack and
// the cleaner table.)
let mutable gpuBrightnessPct = -1      // current backlight level (-1 = no backlight)
// UEFI memory map as handed to the kernel (ctx fields are per proc, so the
// GPU proc reads this copy; gpu_main.fs gpuStart fills it at boot).
let mutable gpuBootMapBase = 0                 // raw address (gpu_main/gpu_intel port it with their files)
let mutable gpuBootMapCount = 0
let mutable gpuBootMapDescSize = 0

// --- Helpers ---
let gpuMin (a: int) (b: int) = if a < b then a else b
let gpuMax (a: int) (b: int) = if a > b then a else b
let gpuClamp (v: int) (lo: int) (hi: int) = gpuMax lo (gpuMin v hi)

// Latency rule: drawing (demo scene, composes, presents, console) never runs
// more than ~1 ms without yielding when it runs in a proc.  Long loops call
// gpuYieldPoint once per row.  Not in the kernel (pid 0, not a proc).  All
// drawing runs in the GPU proc, so no other proc waits on its screen lock.
let mutable gpuSliceT0 = 0L                   // TSC (int64)
let mutable gpuYields = 0
let gpuSliceTsc () = 1000L * int64 (gpuMax 1 tscPerUs)

// 1 while the GPU proc binds and draws the boot demo (as at boot before it
// moved into the proc: one-off init, no yields), 0 once it serves.
let mutable gpuYieldOff = 0

let gpuYieldPoint () =
    let now = int64 (cpuRdtsc ())
    if now - gpuSliceT0 > gpuSliceTsc () && gpuYieldOff = 0 && getMyPid () <> 0 then
        yield_ ()
        gpuYields <- gpuYields + 1
        gpuSliceT0 <- int64 (cpuRdtsc ())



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
// KPtr + int byte offsets (a span is < 2 GiB).
let gpuFillSpanK (addr: KPtr) (n: int) (color: int) =
    let c = color &&& 0xFFFFFF
    let c2 = int64 c ||| (int64 c <<< 32)
    let bytes = n * 4
    let mutable i = 0
    if bytes > 0 && (int64 addr &&& 7L) <> 0L then
        kWr32 addr 0<bytes> c
        i <- 4
    while i + 8 <= bytes do
        kWr64 addr (i * 1<bytes>) c2
        i <- i + 8
    if i < bytes then kWr32 addr (i * 1<bytes>) c

let gpuCopySpan64K (dst: KPtr) (src: KPtr) (bytes: int) =
    let mutable i = 0
    while i + 8 <= bytes do
        kWr64 dst (i * 1<bytes>) (kRd64 src (i * 1<bytes>))
        i <- i + 8
    if i < bytes then kWr32 dst (i * 1<bytes>) (kRd32 src (i * 1<bytes>))

let gpuCopySpan32K (dst: KPtr) (src: KPtr) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        kWr32 dst (i * 1<bytes>) (kRd32 src (i * 1<bytes>))
        i <- i + 4

// Forward copy of n pixels; safe for overlapping spans when dst <= src.
let gpuCopySpanK (dst: KPtr) (src: KPtr) (n: int) =
    if ((int64 dst ||| int64 src) &&& 7L) = 0L then gpuCopySpan64K dst src (n * 4)
    else gpuCopySpan32K dst src (n * 4)

// Raw-int forms for files not yet ported (gpu_intel, gpu_comp); they go with them.
let gpuFillSpan (addr: int) (n: int) (color: int) = gpuFillSpanK (kptrOf (int64 addr)) n color
let gpuCopySpan64 (dst: int) (src: int) (bytes: int) = gpuCopySpan64K (kptrOf (int64 dst)) (kptrOf (int64 src)) bytes
let gpuCopySpan32 (dst: int) (src: int) (bytes: int) = gpuCopySpan32K (kptrOf (int64 dst)) (kptrOf (int64 src)) bytes
let gpuCopySpan (dst: int) (src: int) (n: int) = gpuCopySpanK (kptrOf (int64 dst)) (kptrOf (int64 src)) n

// Software fill: clipped, 64-bit stores, marks the rect dirty.
let swFillRect (x: int) (y: int) (w: int) (h: int) (color: int) : int =
    if int64 (gpuFbK ()) = 0L then 0
    else
    let x0 = gpuClamp x 0 gpuFbWidth
    let y0 = gpuClamp y 0 gpuFbHeight
    let x1 = gpuClamp (x + w) 0 gpuFbWidth
    let y1 = gpuClamp (y + h) 0 gpuFbHeight
    let n = x1 - x0
    let mutable py = y0
    while py < y1 && n > 0 do
        gpuFillSpanK (kAdd (gpuFbK ()) ((py * gpuFbStride + x0 * 4) * 1<bytes>)) n color
        gpuYieldPoint ()
        py <- py + 1
    if n > 0 && y1 > y0 then gpuDirtyUnion x0 y0 x1 y1
    1

// Software blit from another surface (srcFb/srcStride) into the framebuffer;
// destination-clipped, row copies, marks the rect dirty.
let swBlit (srcFb: KPtr) (srcX: int) (srcY: int) (dstX: int) (dstY: int) (w: int) (h: int) (srcStride: int) : int =
    if int64 (gpuFbK ()) = 0L then 0
    else
    let dx0 = gpuClamp dstX 0 gpuFbWidth
    let dy0 = gpuClamp dstY 0 gpuFbHeight
    let dx1 = gpuClamp (dstX + w) 0 gpuFbWidth
    let dy1 = gpuClamp (dstY + h) 0 gpuFbHeight
    let n = dx1 - dx0
    let mutable py = dy0
    while py < dy1 && n > 0 do
        let srcRow = kAdd srcFb (((srcY + py - dstY) * srcStride + (srcX + dx0 - dstX) * 4) * 1<bytes>)
        gpuCopySpanK (kAdd (gpuFbK ()) ((py * gpuFbStride + dx0 * 4) * 1<bytes>)) srcRow n
        gpuYieldPoint ()
        py <- py + 1
    if n > 0 && dy1 > dy0 then gpuDirtyUnion dx0 dy0 dx1 dy1
    1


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
// The ivshmem fake GPU (scripts/run_fake_gpu_ivshmem.sh) is an ivshmem-plain
// device (1AF4:1110). Several ivshmem roles share that ID (E's encoder is
// another), so the role is identified by the magic at offset 0 of BAR2
// (fakeGpuRegMagic = fakeGpuMagic), read through a mapping that is undone when
// it does not match. The BAR size is only a cheap prefilter: at least the
// register page plus a small framebuffer.
let fakeGpuIvshmemMinBytes = 1L * 1024L * 1024L * 1L<bytes>
let mutable fakeGpuActiveBar : MmioBase = mmioOf 0L
// ivshmem: the register block is shared RAM (mapped write-back), not MMIO.
let mutable fakeGpuShmRegs : KPtr = kptrNull
let fakeGpuActive () = if int64 fakeGpuActiveBar <> 0L || int64 fakeGpuShmRegs <> 0L then 1 else 0

let fakeGpuFlush (bar: MmioBase) (x: int) (y: int) (w: int) (h: int) =
    let flushW = if w > 0 then w else gpuFbWidth
    let flushH = if h > 0 then h else gpuFbHeight
    mmioWr32 bar fakeGpuRegFlushX x
    mmioWr32 bar fakeGpuRegFlushY y
    mmioWr32 bar fakeGpuRegFlushW flushW
    mmioWr32 bar fakeGpuRegFlushH flushH
    cpuMfence ()
    mmioWr32 bar fakeGpuRegFlushCmd 1
    1

let fakeGpuSetMode (bar: MmioBase) (w: int) (h: int) (bpp: int) =
    mmioWr32 bar fakeGpuRegModeW w
    mmioWr32 bar fakeGpuRegModeH h
    mmioWr32 bar fakeGpuRegModeBpp bpp
    mmioWr32 bar fakeGpuRegControl 2
    1

let fakeGpuShmFlush (k: KPtr) (x: int) (y: int) (w: int) (h: int) =
    let flushW = if w > 0 then w else gpuFbWidth
    let flushH = if h > 0 then h else gpuFbHeight
    kWr32 k (fakeGpuRegFlushX * 1<bytes>) x
    kWr32 k (fakeGpuRegFlushY * 1<bytes>) y
    kWr32 k (fakeGpuRegFlushW * 1<bytes>) flushW
    kWr32 k (fakeGpuRegFlushH * 1<bytes>) flushH
    cpuMfence ()
    kWr32 k (fakeGpuRegFlushCmd * 1<bytes>) 1
    1

let fakeGpuShmSetMode (k: KPtr) (w: int) (h: int) (bpp: int) =
    kWr32 k (fakeGpuRegModeW * 1<bytes>) w
    kWr32 k (fakeGpuRegModeH * 1<bytes>) h
    kWr32 k (fakeGpuRegModeBpp * 1<bytes>) bpp
    kWr32 k (fakeGpuRegControl * 1<bytes>) 2
    1

let fakeGpuActiveFlush (x: int) (y: int) (w: int) (h: int) =
    if int64 fakeGpuShmRegs <> 0L then fakeGpuShmFlush fakeGpuShmRegs x y w h
    else fakeGpuFlush fakeGpuActiveBar x y w h

let fakeGpuActiveSetMode (w: int) (h: int) (bpp: int) =
    if int64 fakeGpuShmRegs <> 0L then fakeGpuShmSetMode fakeGpuShmRegs w h bpp
    else fakeGpuSetMode fakeGpuActiveBar w h bpp

// bar: the BAR's physical address (identity-mapped here, so it is also the
// MMIO base; the shared fb inside it is plain memory, a KPtr).
let fakeGpuTryBindP (name: string) (barP: PAddr) =
    let bar = mmioOf (int64 barP)
    if int64 barP = 0L then 0
    else
    let mapped = pageMapIdentityRange (int barP) fakeGpuSharedBytes
    if mapped = 0 then
        putS "[GPU-FAKE] Failed to map "
        putS name
        putS " BAR\n"
        0
    else
    let magic = mmioRd32 bar fakeGpuRegMagic
    let version = mmioRd32 bar fakeGpuRegVersion
    if magic <> fakeGpuMagic || version <> fakeGpuVersion then 0
    else
    let rawFb = mmioRd64 bar fakeGpuRegFbBase
    let fb =
        if rawFb > 0L && rawFb < int64 fakeGpuSharedBytes then kAddL (kvaOfPaddr barP) (rawFb * 1L<bytes>)
        else kvaOfPaddr (paddrOf rawFb)
    let w = mmioRd32 bar fakeGpuRegWidth
    let h = mmioRd32 bar fakeGpuRegHeight
    let stride = mmioRd32 bar fakeGpuRegStride
    let fmt = mmioRd32 bar fakeGpuRegFormat
    if int64 fb = 0L || w <= 0 || h <= 0 || stride < w * 4 then
        putS "[GPU-FAKE] Bad "
        putS name
        putS " device\n"
        0
    else
        gpuSetFb fb
        gpuFbWidth <- w
        gpuFbHeight <- h
        gpuFbStride <- stride
        gpuFbBpp <- 32
        gpuReady <- 1
        fakeGpuActiveBar <- bar
        putS "[GPU-FAKE] "
        putS name
        putS " fb="
        putx32 (int fb)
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

let fakeGpuTryBind (name: string) (bar: int) = fakeGpuTryBindP name (paddrOf (int64 bar))

// k: BAR2 mapped as memory, already identified by its magic.
let fakeGpuBindSharedK (k: KPtr) =
    if kRd32 k (fakeGpuRegVersion * 1<bytes>) <> fakeGpuVersion then
        putS "[GPU-IVSHMEM] fake-GPU magic, unsupported version\n"
        0
    else
    let w = kRd32 k (fakeGpuRegWidth * 1<bytes>)
    let h = kRd32 k (fakeGpuRegHeight * 1<bytes>)
    let stride = kRd32 k (fakeGpuRegStride * 1<bytes>)
    let fmt = kRd32 k (fakeGpuRegFormat * 1<bytes>)
    if w <= 0 || h <= 0 || stride < w * 4 then
        putS "[GPU-IVSHMEM] Bad config\n"
        0
    else
        let fb = kAdd k (fakeGpuSharedFbOffset * 1<bytes>)
        kWr64 k (fakeGpuRegFbBase * 1<bytes>) (int64 fb)
        gpuSetFb fb
        gpuFbWidth <- w
        gpuFbHeight <- h
        gpuFbStride <- stride
        gpuFbBpp <- 32
        gpuReady <- 1
        fakeGpuShmRegs <- k
        putS "[GPU-IVSHMEM] fb="
        putx (int fb)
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

// Map BAR2, check the role magic, bind on a match; the layer undoes the mapping
// unless the callback keeps it (returns nonzero).
let fakeGpuTryBindShared (bar: Bar) =
    barWithMappingMem bar (fun k ->
        let magic = kRd32 k (fakeGpuRegMagic * 1<bytes>)
        if magic = fakeGpuMagic then fakeGpuBindSharedK k
        else
            putS "[GPU-IVSHMEM] not the fake GPU (magic "
            putx32 magic
            putS "), mapping released\n"
            0)

// --- GOP info reader ---
// UEFI stub stores GOP info at physical 0x1000 if signature 0x474F5021 present
let gopSignatureAddr = 0x1020

let gopReadInfo () =
    let gi = kptrOf (int64 (bootGopInfo ()))   // pci.fs: ctx[64] boot-info page, else legacy 0x1000, else 0
    if int64 gi <> 0L then
        gpuSetFb (kvaOfPaddr (paddrOf (kRd64 gi 0<bytes>)))
        gpuFbWidth  <- kRd32 gi 0x10<bytes>
        gpuFbHeight <- kRd32 gi 0x14<bytes>
        gpuFbStride <- (kRd32 gi 0x18<bytes>) * 4  // pixelsPerScanLine * 4 bytes
        gpuFbBpp    <- 32
        putS "[GPU] GOP fb="
        putx32 (int (gpuFbK ()))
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
let mutable gpuPciBar0 = 0                     // raw mirror of gpuPciBar0P (gpu_intel/intel_hpd port it)
let mutable gpuPciBar0P : PAddr = paddrOf 0L
let mutable gpuBackend = 0  // 0=none, 1=virtio, 2=intel, 3=amd, 4=bga, 5=ivshmem-fake

// BAR as a 64-bit physical address (I/O BARs: the port number).
let gpuReadBarP (bus: int) (dev: int) (func: int) (barIdx: int) : PAddr =
    let lo = int64 (pciRead32 bus dev func (0x10 + barIdx * 4)) &&& 0xFFFFFFFFL
    if lo &&& 1L = 1L then
        paddrOf (lo &&& ~~~0x3L)
    else
        let baseLo = lo &&& ~~~0xFL
        let barType = lo &&& 0x6L
        if barType = 0x4L then
            let hi = int64 (pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)) &&& 0xFFFFFFFFL
            paddrOf (baseLo ||| (hi <<< 32))
        else
            paddrOf baseLo

let gpuReadBar (bus: int) (dev: int) (func: int) (barIdx: int) = int (gpuReadBarP bus dev func barIdx)

let gpuReadBar0P (bus: int) (dev: int) (func: int) = gpuReadBarP bus dev func 0

let gpuSetPciBar0 (p: PAddr) =
    gpuPciBar0P <- p
    gpuPciBar0 <- int p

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
    let bar = pciBarOf (bdfOf 0 dev func) 2
    // Prefilter from config space (ID, memory BAR, minimum size); identity is the
    // magic, checked in fakeGpuTryBindShared under a temporary mapping.
    if vid = 0x1AF4 && did = 0x1110 && barIsMem bar && barBytes bar >= fakeGpuIvshmemMinBytes then
        let sharedBar = barPhys bar
        putS "[GPU-IVSHMEM] bar2="
        putx (int sharedBar)
        nl ()
        let rc = fakeGpuTryBindShared bar
        if rc = 1 then
            gpuPciBus <- 0
            gpuPciDev <- dev
            gpuPciFunc <- func
            gpuPciVid <- vid
            gpuPciDid <- did
            gpuSetPciBar0 sharedBar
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
            let bar = gpuReadBar0P 0 dev func
            pciEnableMemoryBusMaster 0 dev func
            let rc = fakeGpuTryBindP "PCI" bar
            if rc = 1 then
                gpuPciBus <- 0
                gpuPciDev <- dev
                gpuPciFunc <- func
                gpuPciVid <- vid
                gpuPciDid <- did
                gpuSetPciBar0 bar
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
                            gpuSetPciBar0 (gpuReadBar0P 0 dev func)
                    if func = 0 then
                        let hdr = pciRead32 0 dev 0 0x0C
                        if (hdr >>> 16) &&& 0x80 = 0 then scanExtraFuncs <- 0
                else
                    if func = 0 then scanExtraFuncs <- 0
            func <- func + 1
        dev <- dev + 1

    // Pick the backend; the GPU proc binds it (gpu_main.fs gpuBindDetected),
    // so every dispatch closure is created by the proc that calls it.
    if found >= 10 then
        gpuBackend <- 2
        putS "[GPU] Intel "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
    elif found >= 8 then
        gpuBackend <- 3
        putS "[GPU] AMD "
        putx16 gpuPciDid
        putS " bar0="
        putx32 gpuPciBar0
        nl ()
    elif found >= 5 then
        gpuBackend <- 1
        putS "[GPU] Virtio "
        putx16 gpuPciDid
        nl ()
    elif found >= 2 then
        gpuBackend <- 4
        putS "[GPU] BGA bar0="
        putx32 gpuPciBar0
        nl ()
    else
        let fake = gpuDetectIvshmemFake ()
        if fake = 0 then
            putS "[GPU] No display controller\n"

// Console log tail (the GPU proc draws the kernel log ring into the console
// band; gfx.fs renders, gpu_comp.fs drives).  Here so gfx.fs can use them.
let mutable gpuConBandY = 0
let mutable gpuConBandH = 0                             // 0: no console band (gfx sets it)
let mutable gpuConBytes = 0
let mutable gpuLogTail = 0                              // consumer (GPU proc): next logRingPos to draw
let mutable gpuLogDrops = 0

// Bytes ready to draw, after skipping what the ring has overwritten (keep a
// 1 KiB margin: the writer may be filling the slot just behind the tail).
let gpuLogAvail () =
    let head = logRingPos
    let keep = logRingSize - 1024
    if head - gpuLogTail > keep then
        gpuLogDrops <- gpuLogDrops + (head - keep - gpuLogTail)
        gpuLogTail <- head - keep
    head - gpuLogTail

let gpuLogByte (i: int) =
    if logRingBase = 0 then 32 else kRd8 (kptrOf (int64 logRingBase)) ((i &&& (logRingSize - 1)) * 1<bytes>)
