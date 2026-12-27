[<AutoOpen>]
module GpuDrv

// ============================================================================
// GPU abstraction layer — dispatch table + IPC protocol + detection
// ============================================================================

// --- IPC opcodes ---
let GPU_GET_INFO     = 1
let GPU_SET_MODE     = 2
let GPU_FILL_RECT    = 3
let GPU_FLIP         = 5
let GPU_ALLOC_BUF    = 6
let GPU_FREE_BUF     = 7
let GPU_FLUSH        = 8
let GPU_SUBMIT_BATCH = 9
let GPU_WAIT_FENCE   = 10
let GPU_MAP_BO       = 11

// --- GPU info (filled by backend init or GOP) ---
let mutable gpuFbAddr : KPtr = kptrNull
let mutable gpuFbWidth  = 0
let mutable gpuFbHeight = 0
let mutable gpuFbStride = 0
let mutable gpuFbBpp    = 32
let mutable gpuReady    = 0

let gpuFbK () : KPtr = gpuFbAddr
let gpuSetFb (k: KPtr) = gpuFbAddr <- k

// Legacy PCI lines can be shared. Their common ISR masks the line and
// signals each subscriber. Run the same device-specific acknowledge prefix
// as MSI in a dedicated actor (also while the display waits on a GT RPC).
// The native prefix restores its registers. Tail-call the counted signal
// with caller-saved RAX/RDX, returning normally, not via EOI/IRET.
let mutable private gpuIntxCode = codeOf 0L

let gpuIrqCode legacy (prefix: byte[]) (counter: KPtr) =
    if not legacy then isrWakePrefixed prefix counter
    else
        let tail =
            [| 0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
               0x48uy; 0xBAuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
               0xFFuy; 0xE2uy |]
        let off = prefix.Length * 1<bytes>
        stubInstall "gpuIntx" (Array.append prefix tail)
            [ (off + 2<bytes>, int64 counter); (off + 12<bytes>, isrSignalEntry ()) ]

let gpuIrqInstall legacy vector code =
    if legacy then gpuIntxCode <- code
    else Stubs.idtSetEntry vector code

let private gpuIntxRelay (route, irq) =
    let event = WaitIrq irq
    while true do
        syncUntil event deadlineNever |> ignore
        callCode0 gpuIntxCode |> ignore
        ioapicRearmIntx route irq

let gpuIntxStart route =
    let irq = irqWaitAlloc ()
    let bound = ioapicBindIntx route irq
    if bound && int64 (Rt.spawnWithIdentity "gpu-intx" 0 (heapSize 1048576L<bytes>) 0L<bytes> (route, irq) gpuIntxRelay) <> 0L then true
    else
        if bound then ioapicUnbindIntx route irq
        irqWaitFree irq true |> ignore
        false

// --- Backend dispatch ---
// No closures: gpu_disp.fs (after every backend) calls the bound backend
// directly by gpuBackend.  (A closure the GPU proc stored in a global would
// dangle after that proc's next collection: GC roots are only the stack and
// the cleaner table.)
let mutable gpuBrightnessPct = -1      // current backlight level (-1 = no backlight)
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

// Both compositors use one bit per slot in their eight-surface tables.
let gpuFirstSlot mask =
    let low = mask &&& -mask
    (if low &&& 0xAA <> 0 then 1 else 0) +
    (if low &&& 0xCC <> 0 then 2 else 0) +
    (if low &&& 0xF0 <> 0 then 4 else 0)

// 1 while the GPU proc binds and draws the boot demo (as at boot before it
// moved into the proc: one-off init, no yields), 0 once it serves.
let mutable gpuYieldOff = 0

let gpuYieldPoint () =
    let now = int64 (cycles ())
    if now - gpuSliceT0 > gpuSliceTsc () && gpuYieldOff = 0 && getMyPid () <> 0 then
        yield_ ()
        gpuYields <- gpuYields + 1
        gpuSliceT0 <- int64 (cycles ())


// Bounded damage in untraced storage: a count and half-open pixel boxes.
// A seventeenth scratch slot lets overflow choose the cheapest pair across
// the whole set rather than forcing a distant new box into an old one.
let private gpuRegionMax = 16
let gpuRegionBytes = 4<bytes> + (gpuRegionMax + 1) * 16<bytes>
let gpuRegionCount (r: KPtr) = kRd32 r 0<bytes>
let gpuRegionClear (r: KPtr) = kWr32 r 0<bytes> 0
let gpuRegionCopy dst src = kCopy dst src (4<bytes> + gpuRegionCount src * 16<bytes>)

let gpuRegionBox (r: KPtr) i =
    let off = i * 16<bytes>
    struct (kRd32 r (off + 4<bytes>), kRd32 r (off + 8<bytes>),
            kRd32 r (off + 12<bytes>), kRd32 r (off + 16<bytes>))

let private gpuRegionSet r i x0 y0 x1 y1 =
    let off = i * 16<bytes>
    kWr32 r (off + 4<bytes>) x0
    kWr32 r (off + 8<bytes>) y0
    kWr32 r (off + 12<bytes>) x1
    kWr32 r (off + 16<bytes>) y1

let private gpuRegionRemove r i last =
    if i <> last then
        let struct (x0, y0, x1, y1) = gpuRegionBox r last
        gpuRegionSet r i x0 y0 x1 y1

let private gpuRegionArea x0 y0 x1 y1 = int64 (x1 - x0) * int64 (y1 - y0)

// Also used when reducing to the smaller inline nested-present budget.
let gpuRegionLimit r limit =
    let mutable n = gpuRegionCount r
    while n > limit do
        let mutable best = 0x7FFFFFFFFFFFFFFFL
        let mutable first = 0
        let mutable second = 1
        for i = 0 to n - 2 do
            let struct (x0, y0, x1, y1) = gpuRegionBox r i
            let area = gpuRegionArea x0 y0 x1 y1
            for j = i + 1 to n - 1 do
                let struct (a, b, c, d) = gpuRegionBox r j
                let cost = gpuRegionArea (gpuMin x0 a) (gpuMin y0 b) (gpuMax x1 c) (gpuMax y1 d) - area - gpuRegionArea a b c d
                if cost < best then
                    best <- cost
                    first <- i
                    second <- j
        let struct (x0, y0, x1, y1) = gpuRegionBox r first
        let struct (a, b, c, d) = gpuRegionBox r second
        gpuRegionSet r first (gpuMin x0 a) (gpuMin y0 b) (gpuMax x1 c) (gpuMax y1 d)
        n <- n - 1
        gpuRegionRemove r second n
    kWr32 r 0<bytes> n

let gpuRegionAdd r x0 y0 x1 y1 =
    if x1 > x0 && y1 > y0 then
        let mutable left = x0
        let mutable top = y0
        let mutable right = x1
        let mutable bottom = y1
        let mutable n = gpuRegionCount r
        let mutable i = 0
        while i < n do
            let struct (a, b, c, d) = gpuRegionBox r i
            if left >= a && top >= b && right <= c && bottom <= d then
                i <- n + 1
            elif left > c || right < a || top > d || bottom < b then i <- i + 1
            else
                let l = gpuMin left a
                let t = gpuMin top b
                let u = gpuMax right c
                let v = gpuMax bottom d
                // Merge adjacent runs and overlapping boxes only if the
                // union costs no more pixel work than drawing both.
                if gpuRegionArea l t u v <= gpuRegionArea left top right bottom + gpuRegionArea a b c d then
                    left <- l
                    top <- t
                    right <- u
                    bottom <- v
                    n <- n - 1
                    gpuRegionRemove r i n
                    i <- 0
                else i <- i + 1
        if i = n then
            gpuRegionSet r n left top right bottom
            n <- n + 1
        kWr32 r 0<bytes> n
        if n > gpuRegionMax then gpuRegionLimit r gpuRegionMax

let gpuRegionUnion dst src =
    for i = 0 to gpuRegionCount src - 1 do
        let struct (x0, y0, x1, y1) = gpuRegionBox src i
        gpuRegionAdd dst x0 y0 x1 y1

// The physical GPU proc owns one page for the active target and the Intel
// repair snapshots. Keep bounds for single-rectangle hardware and as a
// conservative fallback if the initial page allocation fails.
let mutable gpuDirtyRegions = kptrNull
let mutable gpuDirtyAny = 0
let mutable gpuDirtyX0 = 0
let mutable gpuDirtyY0 = 0
let mutable gpuDirtyX1 = 0
let mutable gpuDirtyY1 = 0

let gpuDirtyCount () =
    if kIsNull gpuDirtyRegions then gpuDirtyAny else gpuRegionCount gpuDirtyRegions

let gpuDirtyBox i =
    if kIsNull gpuDirtyRegions then struct (gpuDirtyX0, gpuDirtyY0, gpuDirtyX1, gpuDirtyY1)
    else gpuRegionBox gpuDirtyRegions i

let gpuDirtyClear () =
    if not (kIsNull gpuDirtyRegions) then gpuRegionClear gpuDirtyRegions
    gpuDirtyAny <- 0
    gpuDirtyX0 <- 0
    gpuDirtyY0 <- 0
    gpuDirtyX1 <- 0
    gpuDirtyY1 <- 0

let gpuDirtyUnion (x0: int) (y0: int) (x1: int) (y1: int) =
    if gpuDirtyAny = 0 && kIsNull gpuDirtyRegions then
        gpuDirtyRegions <- pageAllocK ()
        if not (kIsNull gpuDirtyRegions) then kZero gpuDirtyRegions pageBytes
    if not (kIsNull gpuDirtyRegions) then gpuRegionAdd gpuDirtyRegions x0 y0 x1 y1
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

// XRGB8888. Keep the inner loops in mem.fs, not in the driver. A row
// can overlap on a horizontal scroll, so use the memmove operation.
let gpuFillSpanK (addr: KPtr) (n: int) (color: int) =
    kFill32 addr n (color &&& 0xFFFFFF)

let gpuCopySpanK (dst: KPtr) (src: KPtr) (n: int) =
    kCopyL dst src (int64 n * 4L<bytes>)

// The Intel tiler still supplies byte counts and raw addresses. Its
// shadow and scanout buffers are disjoint, with whole-pixel tails.
let gpuCopySpan64 (dst: int) (src: int) (bytes: int) =
    let row = bytes * 1<bytes>
    kCopyRows (kptrOf (int64 dst)) row (kptrOf (int64 src)) row row 1
let gpuCopySpan (dst: int) (src: int) (n: int) = gpuCopySpanK (kptrOf (int64 dst)) (kptrOf (int64 src)) n

// Software fill: clipped, marks the rect dirty.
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
let mutable fakeGpuActiveBar : MmioBase = mmioOf 0L
let fakeGpuActive () = if int64 fakeGpuActiveBar <> 0L then 1 else 0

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

let fakeGpuActiveFlush (x: int) (y: int) (w: int) (h: int) =
    fakeGpuFlush fakeGpuActiveBar x y w h

let fakeGpuActiveSetMode (w: int) (h: int) (bpp: int) =
    fakeGpuSetMode fakeGpuActiveBar w h bpp

// bar: the BAR's physical address (identity-mapped here, so it is also the
// MMIO base; the shared fb inside it is plain memory, a KPtr).
let fakeGpuTryBindP (name: string) (barP: PAddr) =
    let bar = mmioOf (int64 barP)
    if int64 barP = 0L then 0
    else
    let mapped = pageMapIdentityRangeP barP fakeGpuSharedBytes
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


let fakeGpuTryBindShared (barP: PAddr) =
    let bar = mmioOf (int64 barP)
    if int64 barP = 0L then 0
    else
    let mapped = pageMapIdentityRangeP barP fakeGpuSharedBytes
    if mapped = 0 then
        putS "[GPU-IVSHMEM] Failed to map BAR\n"
        0
    else
    let magic = mmioRd32 bar fakeGpuRegMagic
    let version = mmioRd32 bar fakeGpuRegVersion
    if magic <> fakeGpuMagic || version <> fakeGpuVersion then 0
    else
    let w = mmioRd32 bar fakeGpuRegWidth
    let h = mmioRd32 bar fakeGpuRegHeight
    let stride = mmioRd32 bar fakeGpuRegStride
    let fmt = mmioRd32 bar fakeGpuRegFormat
    if w <= 0 || h <= 0 || stride < w * 4 then
        putS "[GPU-IVSHMEM] Bad config\n"
        0
    else
        let fb = kAdd (kvaOfPaddr barP) (fakeGpuSharedFbOffset * 1<bytes>)
        mmioWr64 bar fakeGpuRegFbBase (int64 fb)
        gpuSetFb fb
        gpuFbWidth <- w
        gpuFbHeight <- h
        gpuFbStride <- stride
        gpuFbBpp <- 32
        gpuReady <- 1
        fakeGpuActiveBar <- bar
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

// The GPU owns only boot-selected functions and the firmware scanout, not
// the boot page or PCI inventory. Keep the panic scanout kernel-readable.
type GopScanout = { Base: PAddr; Width: int; Height: int; Pitch: int<bytes> }
type DisplayFunction = { Bdf: Bdf; Vendor: int; Device: int; Revision: int }
type DisplayRoot = { Gop: GopScanout option; Shared: Bdf list; Displays: DisplayFunction list }

let gopReadInfo gop =
    match gop with
    | None -> ()
    | Some (info: GopScanout) ->
        gpuSetFb (kvaOfPaddr info.Base)
        gpuFbWidth <- info.Width
        gpuFbHeight <- info.Height
        gpuFbStride <- int info.Pitch
        gpuFbBpp    <- 32
        putS "[GPU] GOP fb="
        putxL (int64 (gpuFbK ()))
        putS " "
        putd gpuFbWidth
        putc 120
        putd gpuFbHeight
        nl ()
[<PerProc>]
let mutable gpuPciBus = 0
[<PerProc>]
let mutable gpuPciDev = 0
[<PerProc>]
let mutable gpuPciFunc = 0
[<PerProc>]
let mutable gpuPciVid = 0
[<PerProc>]
let mutable gpuPciDid = 0
[<PerProc>]
let mutable gpuPciRevision = 0
[<PerProc>]
let mutable gpuPciBar0P : PAddr = paddrOf 0L
let mutable gpuBackend = 0  // 0=none/GOP, 1=virtio, 2=intel, 3=amd, 4=bga, 5=ivshmem-fake, 6=Intel aperture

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


let gpuTryBindIvshmemFakeAt (bus: int) (dev: int) (func: int) =
    let id = pciRead32 bus dev func 0x00
    let vid = id &&& 0xFFFF
    let did = (id >>> 16) &&& 0xFFFF
    let mutable result = 0
    if vid = 0x1AF4 && did = 0x1110 then
        let sharedBar = gpuReadBarP bus dev func 2
        putS "[GPU-IVSHMEM] bar2="
        putx (int sharedBar)
        nl ()
        let rc = fakeGpuTryBindShared sharedBar
        if rc = 1 then
            gpuPciBus <- bus
            gpuPciDev <- dev
            gpuPciFunc <- func
            gpuPciVid <- vid
            gpuPciDid <- did
            gpuSetPciBar0 sharedBar
            gpuBackend <- 5
            result <- 1
    result

// Every ivshmem device on any bus, first that binds wins.

let gpuTryBindDisplayFakeAt (bus: int) (dev: int) (func: int) =
    let id = pciRead32 bus dev func 0x00
    let vid = id &&& 0xFFFF
    let did = (id >>> 16) &&& 0xFFFF
    let mutable result = 0
    if vid <> 0xFFFF then
        let classCode = pciRead32 bus dev func 0x08
        let baseClass = (classCode >>> 24) &&& 0xFF
        // Intel display devices are left to gpuDetect -> gpuBindIntel
        // (gpu_intel.fs: GOP takeover, else the fake ABI / GOP fallback).
        if baseClass = 0x03 && vid <> 0x8086 then
            let bar = gpuReadBar0P bus dev func
            pciEnableMemoryBusMaster bus dev func
            let rc = fakeGpuTryBindP "PCI" bar
            if rc = 1 then
                gpuPciBus <- bus
                gpuPciDev <- dev
                gpuPciFunc <- func
                gpuPciVid <- vid
                gpuPciDid <- did
                gpuSetPciBar0 bar
                gpuBackend <- 5
                result <- 1
    result


let gpuDetectPriority (vid: int) (did: int) =
    if vid = 0x8086 && IntelScanout.generation did <> 0 then 10
    elif vid = 0x1002 then 8
    elif vid = 0x1AF4 && did = 0x1050 then 5
    elif vid = 0x1234 && did = 0x1111 then 2
    else 1

let gpuDetect (displays: DisplayFunction list) =
    let mutable found = 0
    for display in displays do
        let priority = gpuDetectPriority display.Vendor display.Device
        if priority > found then
            found <- priority
            gpuPciBus <- bdfBus display.Bdf
            gpuPciDev <- bdfDev display.Bdf
            gpuPciFunc <- bdfFn display.Bdf
            gpuPciVid <- display.Vendor
            gpuPciDid <- display.Device
            gpuPciRevision <- display.Revision
            gpuSetPciBar0 (gpuReadBar0P gpuPciBus gpuPciDev gpuPciFunc)

    // Pick the backend; the GPU proc binds it (gpu_main.fs gpuBindDetected),
    // so every dispatch closure is created by the proc that calls it.
    if found >= 10 then
        gpuBackend <- 2
        putS "[GPU] Intel "
        putx16 gpuPciDid
        putS " bar0="
        putxL (int64 gpuPciBar0P)
        nl ()
    elif found >= 8 then
        gpuBackend <- 3
        putS "[GPU] AMD "
        putx16 gpuPciDid
        putS " bar0="
        putxL (int64 gpuPciBar0P)
        nl ()
    elif found >= 5 then
        gpuBackend <- 1
        putS "[GPU] Virtio "
        putx16 gpuPciDid
        nl ()
    elif found >= 2 then
        gpuBackend <- 4
        putS "[GPU] BGA bar0="
        putxL (int64 gpuPciBar0P)
        nl ()
    else
        if not (kIsNull (gpuFbK ())) then
            gpuReady <- 1
            putS "[GPU] keeping firmware scanout\n"
        else putS "[GPU] No supported display controller\n"

// Console log tail (the GPU proc draws the kernel log ring into the console
// band; gfx.fs renders, gpu_comp.fs drives).  Here so gfx.fs can use them.
let mutable gpuConBandY = 0
let mutable gpuConBandH = 0                             // 0: no console band (gfx sets it)
let mutable gpuPresentFullscreen = false                // true once Gpu/1 present owns scanout (suppress console band overlap)
let mutable gpuConBytes = 0
let mutable gpuLogDrops = 0L

// Bytes ready to draw, after skipping what the ring has overwritten (keep a
// 1 KiB margin: the writer may be filling the slot just behind the tail).
let gpuLogAvail () =
    let head = logRingPos
    let keep = int64 (logRingSize - 1024)
    if head - gpuLogTail > keep then
        gpuLogDrops <- gpuLogDrops + (head - keep - gpuLogTail)
        gpuLogTail <- head - keep
    int (head - gpuLogTail)

let gpuLogByte (i: int64) =
    if logRingBase = kptrNull then 32 else kRd8 logRingBase ((int i &&& (logRingSize - 1)) * 1<bytes>)

// Track 2: validate whether a GPU BO/texture geometry is compatible with
// direct zero-copy scanout (no CPU TRANSFER_FROM_HOST_3D readback).
// fmt: 1 = BGRA8_UNORM, 2 = RGBA8_UNORM (matching GpuRenderSeam / Comp).
let gpuCanDirectScanout (w: int) (h: int) (stride: int) (fmt: int) : bool =
    if w < 1 || h < 1 || w > 4096 || h > 4096 then false
    elif fmt <> 1 && fmt <> 2 then false
    elif stride < w * 4 || (stride &&& 3) <> 0 then false
    elif gpuFbWidth > 0 && gpuFbHeight > 0 && (w > gpuFbWidth || h > gpuFbHeight) then false
    else true
