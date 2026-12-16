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
// Compositor demo client (protocol v1, gpu_comp.fs gpuC*): surfaces are bufs, painted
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
        let row = kAdd p0 (y * stride)
        let mutable x = 0
        while x < w do
            let px = if x < 3 || x >= w - 3 then edge else c
            kWr32 row (x * 4) px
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
    let b = gpuCCreate c 300 220 260 160 0
    gfxCompLog "B create 260x160 at 300,220" b
    gfxCompLog "B present orange (over A)" (gpuCPresent c b (gfxCompSurf 260 160 0xC06020 0xFFC080))
    gfxCompLog "B destroy A's surface (not its own)" (gpuCDestroy c gfxCompSidA)
    gfxCompLog "B present to a stale sid" (gpuCPresent c 7 (gfxCompSurf 16 16 0 0))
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
        kWr64 gfxHamLockK 0 0L
    gfxProbeOn <- 1
    let _ = spawnWith 0 0 0 gfxProbe
    let mutable hk = 0
    while hk < gfxHamProcs do
        let k = hk
        let _ = spawnWith 0 0 0 (fun () -> gfxHammer k)
        hk <- hk + 1
    let c = gpuConnect ()
    gfxCompLog "A connect" c.Cid
    let a = gpuCCreate c 120 140 320 200 0
    gfxCompLog "A create 320x200 at 120,140" a
    gfxCompSidA <- a
    gfxCompLog "A present blue" (gpuCPresent c a (gfxCompSurf 320 200 0x2050C0 0x60A0FF))
    gfxCompLog "A present green (replaces blue)" (gpuCPresent c a (gfxCompSurf 320 200 0x208040 0x80E0A0))
    let _ = spawnWith 0 0 0 gfxCompClientB
    let mutable spins = 0
    while gpuCliReaped < 1 && spins < 5000000 do
        yield_ ()
        spins <- spins + 1
    gfxCompLog "B reaped by the GPU proc" gpuCliReaped
    gfxCompLog "A move to 160,180" (gpuCMove c a 160 180)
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

// ============================================================================
// Desktop demo (C1): two decorated windows from two client procs.  "Notes"
// shows what is typed while it has the focus (click it first); "About" is
// static.  Drag either by its title bar.  QEMU -fw_cfg
// name=opt/fsc/windows,string=1 turns it on.
// ============================================================================
let gfxWinBg = 0x101820
let gfxWinFg = 0xD8E0E8

// Text into a client's own pixels (never the screen): 8x16 glyph at x,y.
let gfxWinGlyph (p: KPtr) (stride: int) (x: int) (y: int) (ch: int) (fg: int) =
    let g = (ch &&& 0x7F) * fontH
    let mutable r = 0
    while r < fontH do
        let bits = fontGlyphs.[g + r]
        let row = kAdd p ((y + r) * stride + x * 4)
        let mutable i = 0
        while i < 8 do
            if ((bits >>> (7 - i)) &&& 1) = 1 then kWr32 row (i * 4) fg
            i <- i + 1
        r <- r + 1

let gfxWinText (p: KPtr) (stride: int) (x: int) (y: int) (s: string) (fg: int) =
    let n = int (strByteLen s)
    let mutable i = 0
    while i < n do
        gfxWinGlyph p stride (x + i * 8) y (strByteAt s i) fg
        i <- i + 1

let gfxWinFill (p: KPtr) (stride: int) (w: int) (h: int) (c: int) =
    let mutable y = 0
    while y < h do
        let row = kAdd p (y * stride)
        let mutable x = 0
        while x < w do
            kWr32 row (x * 4) c
            x <- x + 1
        y <- y + 1

// evdev KEY_* (CompEvKey.Code) -> ASCII, US layout; 0 = not printable.
// Letter rows: KEY_Q..KEY_P = 16..25, KEY_A..KEY_L = 30..38, KEY_Z..KEY_M = 44..50.
let gfxKeyRows = "qwertyuiop....asdfghjkl.....zxcvbnm"
let gfxWinAscii (k: int) (shift: int) =
    let l = if k >= 16 && k <= 50 then strByteAt gfxKeyRows (k - 16) else 46
    if l <> 46 then (if shift = 1 then l - 32 else l)
    elif k >= 2 && k <= 10 then (if shift = 1 then 0 else 47 + k)
    elif k = 11 then (if shift = 1 then 0 else 48)
    elif k = 57 then 32
    elif k = 12 then (if shift = 1 then 95 else 45)
    elif k = 51 then 44
    elif k = 52 then 46
    elif k = 53 then (if shift = 1 then 63 else 47)
    else 0

let gfxNotesW = 400
let gfxNotesH = 168
let gfxNotesText : int[] = Array.zeroCreate 512
let mutable gfxNotesLen = 0
let mutable gfxNotesShift = 0

let gfxNotesPaint () =
    let w = gfxNotesW
    let h = gfxNotesH
    let b = bufAlloc (w * h * 4)
    if b <> 0 then
        let p = bufAddrK (bufH b)
        let stride = w * 4
        gfxWinFill p stride w h gfxWinBg
        let mutable cx = 0
        let mutable cy = 0
        let mutable i = 0
        while i < gfxNotesLen do
            let c = gfxNotesText.[i]
            if c = 10 then
                cx <- 0
                cy <- cy + 1
            elif cy < (h - 8) / 16 then
                if cx >= (w - 16) / 8 then
                    cx <- 0
                    cy <- cy + 1
                if cy < (h - 8) / 16 then gfxWinGlyph p stride (8 + cx * 8) (4 + cy * 16) c gfxWinFg
                cx <- cx + 1
            i <- i + 1
        // caret
        if cy < (h - 8) / 16 then gfxWinFill (kAdd p ((4 + cy * 16 + 14) * stride + (8 + cx * 8) * 4)) stride 8 2 0x60C0FF
    b

let gfxNotesLogLine () =
    // the last line typed, for the log
    let mutable st = gfxNotesLen
    while st > 0 && gfxNotesText.[st - 1] <> 10 do st <- st - 1
    putS "[WIN] notes line: "
    let mutable i = gpuMax 0 st
    while i < gfxNotesLen do
        if gfxNotesText.[i] <> 10 then putc gfxNotesText.[i]
        i <- i + 1
    nl ()

let gfxNotesKey (u: int) (down: int) =
    if u = 42 || u = 54 then
        gfxNotesShift <- (if down <> 0 then 1 else 0)
        0
    elif down = 0 then 0
    elif u = 14 then
        if gfxNotesLen > 0 then gfxNotesLen <- gfxNotesLen - 1
        1
    elif u = 28 || u = 96 then
        gfxNotesLogLine ()
        if gfxNotesLen < 511 then
            gfxNotesText.[gfxNotesLen] <- 10
            gfxNotesLen <- gfxNotesLen + 1
        1
    else
        let a = gfxWinAscii u gfxNotesShift
        if a <> 0 && gfxNotesLen < 511 then
            gfxNotesText.[gfxNotesLen] <- a
            gfxNotesLen <- gfxNotesLen + 1
            1
        else 0

let gfxNotes () =
    let c = gpuConnect ()
    let sid = gpuCCreate c 120 330 gfxNotesW gfxNotesH COMP_F_DECORATED
    let _ = gpuCTitle c sid "Notes"
    let _ = gpuCPresent c sid (gfxNotesPaint ())
    putS "[WIN] notes window sid="
    putd sid
    putS " at 120,330 400x168\n"
    let mutable on = 1
    while on = 1 do
        let m = sync (Recv c.Evt) 0
        let a = m + 8
        if compMsgOk a COMP_EV_KEY_HDR = 1 then
            let mutable e = structAt<CompEvKey> a
            let code = e.Code
            let value = e.Value
            msgRelease m
            if gfxNotesKey code value = 1 then
                let _ = gpuCPresent c sid (gfxNotesPaint ())
                ()
        elif compMsgOk a COMP_EV_FOCUS_HDR = 1 then
            let mutable e = structAt<CompEvFocus> a
            let fin = e.In
            msgRelease m
            putS "[WIN] notes focus="
            putd fin
            nl ()
        else msgRelease m

let gfxAbout () =
    let c = gpuConnect ()
    let w = 360
    let h = 150
    let sid = gpuCCreate c 700 150 w h COMP_F_DECORATED
    let _ = gpuCTitle c sid "About"
    let b = bufAlloc (w * h * 4)
    if b <> 0 then
        let p = bufAddrK (bufH b)
        let stride = w * 4
        let mutable y = 0
        while y < h do
            gfxWinFill (kAdd p (y * stride)) stride w 1 (gfxLerpRgb 0x203A60 0x0E1420 y h)
            y <- y + 1
        gfxWinText p stride 16 16 "fsc OS desktop" 0xFFFFFF
        gfxWinText p stride 16 44 "two windows, two client procs" gfxWinFg
        gfxWinText p stride 16 64 "click Notes, then type" gfxWinFg
        gfxWinText p stride 16 84 "drag a window by its title" gfxWinFg
        let _ = gpuCPresent c sid b
        ()
    putS "[WIN] about window sid="
    putd sid
    putS " at 700,150 360x150\n"
    let mutable on = 1
    while on = 1 do                   // stay up; events (clicks, focus) are not used
        let m = sync (Recv c.Evt) 0
        msgRelease m

let gfxWindowsStart () =
    if fwcfgFind "opt/fsc/windows" <> 0 && gfxReady () = 1 then
        let a = spawnWith 0 0 0 gfxAbout
        let n = spawnWith 0 0 0 gfxNotes
        putS "[WIN] desktop demo: about pid="
        putd a
        putS " notes pid="
        putd n
        nl ()

// Capture self-test (fw_cfg opt/fsc/captest): a granted client captures the
// screen, checks 3 frames (size, first-frame flag, content) and stops.
// A plain client is refused (-2) first.
let gfxCapTestFrame (m: int) (n: int) =
    let mutable e = structAt<CompEvCaptureFrame> (m + 8)
    let h = int e.Buf
    let w = e.W
    let hh = e.H
    let flags = e.Flags
    let seq = e.Seq
    msgRelease m
    let took = bufTake h
    let len = if took = 1 then bufLen h else 0
    let mutable nz = 0
    let mutable x = 0
    while took = 1 && x < w do
        if bufRd32 h (((hh / 2) * w + x) * 4) <> 0 then nz <- nz + 1
        x <- x + 1
    if took = 1 then bufRelease h
    putS "[CAPTEST] frame seq="
    putd seq
    putS " flags="
    putd flags
    putc 32
    putd w
    putc 120
    putd hh
    putS " len="
    putd len
    putS " nonzero-mid-row="
    putd nz
    nl ()
    if took = 1 && len = w * hh * 4 && w = gpuScanW && hh = gpuScanH && nz > 0 && (n > 0 || flags = 1) then 1 else 0

let gfxCapTest () =
    let plain = gpuConnect ()
    let refused = gpuCCapStart plain 0 2
    let c = gpuConnectGranted COMP_CAP_CAPTURE
    let cap = gpuCCapStart c 0 2
    putS "[CAPTEST] plain client -> "
    putd refused
    putS ", granted client cap="
    putd cap
    nl ()
    let mutable good = 0
    let mutable n = 0
    let mutable ended = 0
    let mutable tries = 0
    while cap > 0 && n < 3 && tries < 50 do
        let m = sync (Recv c.Evt) (200000 * tscPerUs)
        if m = NOT_READY then tries <- tries + 1
        elif compMsgOk (m + 8) COMP_EV_CAPTURE_FRAME_HDR = 1 then
            good <- good + gfxCapTestFrame m n
            n <- n + 1
        else msgRelease m
    let stop = if cap > 0 then gpuCCapStop c cap else -1
    tries <- 0
    while cap > 0 && ended = 0 && tries < 10 do
        let m = sync (Recv c.Evt) (200000 * tscPerUs)
        if m = NOT_READY then tries <- tries + 1
        elif compMsgOk (m + 8) COMP_EV_CAPTURE_END_HDR = 1 then
            ended <- 1
            msgRelease m
        elif compMsgOk (m + 8) COMP_EV_CAPTURE_FRAME_HDR = 1 then
            let mutable e = structAt<CompEvCaptureFrame> (m + 8)
            let h = int e.Buf
            msgRelease m
            if bufTake h = 1 then bufRelease h
        else msgRelease m
    let ok = if refused = -2 && cap > 0 && good = 3 && stop = 1 && ended = 1 then 1 else 0
    putS (if ok = 1 then "[CAPTEST] PASS" else "[CAPTEST] FAIL")
    putS " frames="
    putd n
    putS " good="
    putd good
    putS " stop="
    putd stop
    putS " end="
    putd ended
    nl ()

let gfxCapTestStart () =
    if fwcfgFind "opt/fsc/captest" <> 0 && gfxReady () = 1 then
        let _ = spawnWith 0 0 0 gfxCapTest
        ()

let gfxAfterBind () =
    gfxDemoAnimate ()
    gfxBrightnessDemo ()
    gfxLogMirrorOn ()
    gfxCompDemoStart ()
    gfxWindowsStart ()
    gfxCapTestStart ()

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
    gpuCtlRing <- req                    // control ring: CompGrant (gpuConnectGranted)
    gpuCtlLockK <- pageAllocK ()
    kWr64 gpuCtlLockK 0 0L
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
