[<AutoOpen>]
module GpuMain

// ============================================================================
// GPU proc entry (track J).  Everything display runs in the GPU proc: the
// kernel only calls gpuStart, which creates the shared state (surface table,
// connect ring) and the proc.  The proc detects and binds the backend
// itself (backend dispatch is by gpuBackend, no closures: gpu_disp.fs), then
// draws the demo and the console band and serves clients (gpu_comp.fs
// gpuProc).  Last of the GPU files: after every backend, gfx.fs and
// gpu_comp.fs.  Also the compositor demo clients (gfx*), which use the
// client API.
// ============================================================================

// ============================================================================
// Compositor demo client (gpu_drv.fs GPU_SURF_*): surfaces are bufs, painted
// by the client and handed to the GPU proc.  Off by default (it changes the
// screen, so the demo goldens would not hold); QEMU
// -fw_cfg name=opt/fsc/compdemo,string=1 turns it on.  It runs as its own
// proc once the scheduler starts and the GPU proc is up.
// ============================================================================
let mutable gfxCompDemoForce = 0

let gfxSurfPaint (h: int) (w: int) (hh: int) (c0: int) (c1: int) (edge: int) =
    let p0 = bufAddrK (bufH h)
    let stride = w * 4
    let mutable y = 0
    while y < hh do
        let c = if y < 3 || y >= hh - 3 then edge else gfxLerpRgb c0 c1 y hh
        let row = kAdd p0 ((y * stride) * 1<bytes>)
        let mutable x = 0
        while x < w do
            let px = if x < 3 || x >= w - 3 then edge else c
            kWr32 row ((x * 4) * 1<bytes>) px
            x <- x + 1
        gpuYieldPoint ()
        y <- y + 1

let gfxCompLog (what: string) (rc: int) =
    putS "[GFX] compositor client: "
    putS what
    putS " -> "
    putd rc
    nl ()

let gfxCompSurf (w: int) (h: int) (c0: int) (c1: int) =
    let b = bufAlloc (w * h * 4)
    if b <> 0 then gfxSurfPaint b w h c0 c1 0xFFFFFF
    b

// Client B: its own connection; a surface over A's; it may not touch A's
// surface; then it exits without cleaning up -- the GPU proc reaps it.
let mutable gfxCompSidA = -1

// Latency probe: yields in a loop and records the longest time until it runs
// again, i.e. the longest stretch another proc kept the CPU.
let mutable gfxProbeOn = 0
let mutable gfxProbeMax = 0L                // TSC
let mutable gfxProbeRounds = 0

let gfxProbe () =
    while gfxProbeOn = 1 do
        let t0 = int64 (cpuRdtsc ())
        yield_ ()
        let d = int64 (cpuRdtsc ()) - t0
        if d > gfxProbeMax then gfxProbeMax <- d
        gfxProbeRounds <- gfxProbeRounds + 1

let gfxCompClientB () =
    let c = gpuConnect ()
    gfxCompLog "B connect" c.Cid
    let b = gpuReq c GPU_SURF_CREATE 300 220 260 160
    gfxCompLog "B create 260x160 at 300,220" b
    gfxCompLog "B present orange (over A)" (gpuReq c GPU_SURF_PRESENT b (gfxCompSurf 260 160 0xC06020 0xFFC080) 0 0)
    gfxCompLog "B destroy A's surface (not its own)" (gpuReq c GPU_SURF_DESTROY gfxCompSidA 0 0 0)
    gfxCompLog "B present to a stale sid" (gpuReq c GPU_SURF_PRESENT 7 (gfxCompSurf 16 16 0 0) 0 0)
    putS "[GFX] compositor client B exits without cleanup\n"

// Client A: connects, presents twice (the second buf replaces the first),
// starts B, waits until the GPU proc has reaped B, moves its surface, then
// stays connected (blocks on its reply ring) so its surface stays up.
// putc hammer: procs that print log lines while the clients present.  putc
// only appends to the log ring; the GPU proc draws it, so this checks that
// concurrent printers never draw (or race the compositor) themselves.
// Lock word in raw memory (an F# array's data offset is compiler layout).
let mutable gfxHamLockK : KPtr = kptrNull
let gfxHamProcs = 3
let gfxHamLines = 200
let mutable gfxHamDone = 0

let gfxHammer (k: int) =
    let mutable i = 0
    while i < gfxHamLines do
        putS "[HAM] proc "
        putd k
        putS " line "
        putd i
        nl ()
        if (i &&& 7) = 7 then yield_ ()
        i <- i + 1
    let lk = int gfxHamLockK
    spinLock lk
    gfxHamDone <- gfxHamDone + 1
    spinUnlock lk

let gfxCompClient () =
    if int64 gfxHamLockK = 0L then
        gfxHamLockK <- pageAllocK ()
        kWr64 gfxHamLockK 0<bytes> 0L
    gfxProbeOn <- 1
    let _ = spawnWith 0 0 0 gfxProbe
    let mutable hk = 0
    while hk < gfxHamProcs do
        let k = hk
        let _ = spawnWith 0 0 0 (fun () -> gfxHammer k)
        hk <- hk + 1
    let c = gpuConnect ()
    gfxCompLog "A connect" c.Cid
    let a = gpuReq c GPU_SURF_CREATE 120 140 320 200
    gfxCompLog "A create 320x200 at 120,140" a
    gfxCompSidA <- a
    gfxCompLog "A present blue" (gpuReq c GPU_SURF_PRESENT a (gfxCompSurf 320 200 0x2050C0 0x60A0FF) 0 0)
    gfxCompLog "A present green (replaces blue)" (gpuReq c GPU_SURF_PRESENT a (gfxCompSurf 320 200 0x208040 0x80E0A0) 0 0)
    let _ = spawnWith 0 0 0 gfxCompClientB
    let mutable spins = 0
    while gpuCliReaped < 1 && spins < 5000000 do
        yield_ ()
        spins <- spins + 1
    gfxCompLog "B reaped by the GPU proc" gpuCliReaped
    gfxCompLog "A move to 160,180" (gpuReq c GPU_SURF_MOVE a 160 180 0)
    spins <- 0
    while gfxHamDone < gfxHamProcs && spins < 5000000 do
        yield_ ()
        spins <- spins + 1
    putS "[GFX] putc hammer: procs done="
    putd gfxHamDone
    putS " of "
    putd gfxHamProcs
    nl ()
    putS "[GFX] compositor client done: composes="
    putd gpuSurfComposes
    putS " bufs released by the GPU proc="
    putd gpuSurfReleased
    putS " clients connected="
    putd gpuCliConnects
    putS " reaped="
    putd gpuCliReaped
    nl ()
    gfxProbeOn <- 0
    putS "[GFX] latency probe: worst wait="
    putd (int (gfxProbeMax / int64 (gpuMax 1 tscPerUs)))
    putS "us rounds="
    putd gfxProbeRounds
    putS " gpu yields="
    putd gpuYields
    nl ()
    putS "[GFX] console: rendered by the GPU proc bytes="
    putd gpuConBytes
    putS " queued="
    putd (logRingPos - gpuLogTail)
    putS " drops="
    putd gpuLogDrops
    nl ()
    bufStatsPrint ()
    let _ = sync (Recv c.Resp) 0      // stay connected (nothing is ever sent here)
    ()

let gfxCompDemoStart () =
    let on = if gfxCompDemoForce = 1 || fwcfgFind "opt/fsc/compdemo" <> 0 then 1 else 0
    if on = 1 && gfxReady () = 1 then
        let pid = spawnWith 0 0 0 gfxCompClient
        putS "[GFX] compositor demo client pid="
        putd pid
        nl ()

let gfxAfterBind () =
    gfxDemoAnimate ()
    gfxBrightnessDemo ()
    gfxLogMirrorOn ()
    gfxCompDemoStart ()

// Bind the backend gpuDetect picked (direct calls, no registration closures).
let gpuBindDetected () =
    if gpuBackend = 2 then mdBind ()          // J2: cold-start modeset when firmware lit nothing, then intelGpuBind
    elif gpuBackend = 3 then amdGpuBind ()
    elif gpuBackend = 1 then virtioGpuBind ()
    elif gpuBackend = 4 then swGpuBind ()

// Probe order as at boot before: the ivshmem / vfio-user fake devices first
// (host-side experiments), then UEFI GOP info and the PCI display scan.
let gpuDetectAndBind () =
    let _ = gpuDetectIvshmemFake ()
    if gpuReady = 0 then
        let _ = gpuDetectFakeDisplay ()
        ()
    if gpuReady = 0 then
        let _ = gopReadInfo ()
        gpuDetect ()
        gpuBindDetected ()

let gpuMain (reqRing: int) (respRing: int) =
    putS "[GPU-P] detect + bind in the GPU proc\n"
    gpuYieldOff <- 1
    gpuDetectAndBind ()
    if gpuReady = 1 then
        gpuScanAddr <- gpuFbK ()
        gpuScanStride <- gpuFbStride
        gpuScanW <- gpuFbWidth
        gpuScanH <- gpuFbHeight
        gfxDemoScene ()
        // J3's GT owner proc: needs the bound BAR and our MSI stub (built
        // at the first present) for its ISR bytes; no-op unless Intel.
        gtBoot ()
        gfxAfterBind ()
        gpuYieldOff <- 0
        gpuSliceT0 <- int64 (cpuRdtsc ())
        gpuProc reqRing respRing
    else
        gpuYieldOff <- 0
        gpuState <- -1
        putS "[GPU-P] no display: the GPU proc exits\n"

// Kernel side: shared state first (clients may connect as soon as the proc
// exists), then the proc.
let gpuStart () =
    gpuBootMapBase <- int (ctxRead64 ctxMemoryMapBase)   // RC-RT
    gpuBootMapCount <- int (ctxRead64 ctxMemoryMapCount)   // RC-RT
    gpuBootMapDescSize <- int (ctxRead64 ctxMemoryMapDescSize)   // RC-RT
    gpuSurfInit ()
    gpuConnRing <- ringCreate 16
    let req = ringCreate 16
    let resp = ringCreate 16
    let pid = spawn (fun () -> gpuMain req resp)
    putS "[GPU] pid="
    putd pid
    nl ()

// Panic path (ap.fs): no closures, no locks; draws were already made to the
// scanout by the panic screen code.  virtio-gpu needs a transfer + flush to
// show them (best effort: the GPU proc may have been mid-command).
let gpuPanicFlush () =
    if gpuReady = 1 && gpuBackend = 1 then
        let _ = vgpuDoFlush 0 0 gpuFbWidth gpuFbHeight
        ()
