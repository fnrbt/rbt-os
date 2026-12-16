[<AutoOpen>]
module GpuComp

// ============================================================================
// Compositor (track J).  Client surfaces are bufs (ipc.fs).  A client draws
// into a buf and hands it to the GPU proc with CompSurfPresent (an M3 grant:
// bufGive, the GPU proc bufTakes it; the client does not touch it again).
// The GPU proc composes every surface back to front (z order) with its
// decoration over the desktop (the screen as the demo left it) and presents
// the damaged box (a flip on Intel).  It keeps each surface's current buf
// until the next present replaces it or the surface is destroyed, so moves
// and overlaps recompose without the client; the replaced buf is released
// right after the compose that stops showing it.  Screen work runs under the
// GPU proc's screen lock (state buf +2056); only the GPU proc draws.
//
// Clients speak protocol v1 (comp_proto.fs, generated; client helpers
// gpuConnect / gpuCCreate / gpuCPresent / gpuCMove / gpuCDestroy / gpuCTitle
// at the end of this file).  Requests -> one CompReply each:
//   CompSurfCreate   -> sid, or -1 (table full / bad size); Flags DECORATED
//   CompSurfPresent  -> 1, or 0 (bad sid / buf too small: released anyway),
//                       -1 (buf not given to the GPU proc, or scattered)
//   CompSurfMove / CompSurfDestroy / CompSurfSetTitle -> 1 / 0
//   CompCaptureStart -> cap id / -1 args / -2 not granted / -3 busy / -4 big
//   CompCaptureStop  -> 1 / -1
// The kernel control ring (gpuStart's req ring) keeps the old fixed-layout
// kernel ops (GPU_GET_INFO .. GPU_SURF_DESTROY, owner 0) and takes CompGrant.
// ============================================================================
let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let gpuSurfMax = 8
let gpuSurfBg = 0x1E2430
let mutable gpuSurfTab : KPtr = kptrNull  // state buf: +0 gpuSurfMax slots x 16 i64 (used buf x y w h stride owner
                                    // raw pendBuf pendFence pendStride), +1024 client slots,
                                    // +2048 connect lock, +2056 screen lock, +2072 wake flag
let mutable gpuSurfComposes = 0
// GT fence test for fenced presents: J3's gpuFenceDone (gpu_bo.fs, a
// lock-free read of the timeline breadcrumb).  GT work itself goes by
// message to gtReqRing.
let gpuFenceSignaled (f: int) = gpuFenceDone f
// Output service (J2: hotplug detect/report, a library run in this proc):
// the GPU proc loop runs gpuOutServiceMaybe at least every gpuOutPeriodUs.
// J2's code is called directly from here (no hooks): mdHpdService
// (intel_hpd.fs) is a no-op unless the Intel hotplug service is on.
let gpuOutPeriodUs = 20000
let mutable gpuOutSvcT = 0L                 // TSC
let mutable gpuOutSvcRuns = 0
let gpuOutServiceMaybe () =
    let now = int64 (cpuRdtsc ())
    if now - gpuOutSvcT >= int64 gpuOutPeriodUs * int64 tscPerUs then
        gpuOutSvcT <- now
        gpuOutSvcRuns <- gpuOutSvcRuns + 1
        if gpuBackend = 2 && mdCoreUp = 1 then mdHpdService ()
let mutable gpuSurfReleased = 0

// Surface fields are 64-bit slots; int fields go through gpuSurfGet/Set,
// field 8 (raw pixels, the console store) through gpuSurfGetK/SetK.
let gpuTabOk () = if int64 gpuSurfTab <> 0L then 1 else 0
let gpuSurfGet (sid: int) (f: int) = int (kRd64 gpuSurfTab (sid * 128 + f * 8))
let gpuSurfSet (sid: int) (f: int) (v: int) = kWr64 gpuSurfTab (sid * 128 + f * 8) (int64 v)
let gpuSurfGetK (sid: int) (f: int) : KPtr = kRdPtr gpuSurfTab (sid * 128 + f * 8)
let gpuSurfSetK (sid: int) (f: int) (k: KPtr) = kWrPtr gpuSurfTab (sid * 128 + f * 8) k
// A 32-bit message field read back as a signed value (struct int fields
// load zero-extended: -1 would read as 0xFFFFFFFF).
let gpuS32 (v: int) = inputS32 v

let gpuSurfInit () =
    if gpuTabOk () = 0 then
        let h = bufAlloc 4096
        if h <> 0 then
            bufFill h 0 4096 0
            gpuSurfTab <- bufAddrK (bufH h)

// Screen work happens only in the GPU proc once it runs (the console is a
// surface then, see gpuConAdopt); the lock guards against anything else.
let gpuScreenLock () = spinLock (int (kAdd gpuSurfTab 2056))
let gpuScreenUnlock () = spinUnlock (int (kAdd gpuSurfTab 2056))

// Pixels of a surface: its buf, or raw kernel memory (the console store).
let gpuSurfPix (s: int) : KPtr =
    let b = gpuSurfGet s 1
    if b <> 0 then bufAddrK (bufH b) else gpuSurfGetK s 8

let gpuSurfBlitBox (s: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    if gpuSurfGet s 0 = 1 && int64 (gpuSurfPix s) <> 0L then
        let x = gpuSurfGet s 2
        let y = gpuSurfGet s 3
        let ix0 = gpuMax bx0 x
        let iy0 = gpuMax by0 y
        let ix1 = gpuMin bx1 (x + gpuSurfGet s 4)
        let iy1 = gpuMin by1 (y + gpuSurfGet s 5)
        if ix1 > ix0 && iy1 > iy0 then
            let _ = gpuBlitK (gpuSurfPix s) (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) (gpuSurfGet s 6)
            ()

// ----------------------------------------------------------------------------
// Window manager state (C1).  Surface fields 12 flags (GPU_DECOR_*), 13 z
// (stacking key, larger = nearer; set at create and raise), 14/15 title (16
// ASCII bytes, little endian).  A decorated surface gets a 1-pixel border and
// a title bar of gpuTitleH rows above its content; x/y/w/h stay the content
// rect, the frame is what composes, hit-tests and damages.
// ----------------------------------------------------------------------------
let GPU_DECOR_ON = 1
let mutable gpuConStore : KPtr = kptrNull  // the console surface (see gpuConAdopt)
let mutable gpuConSid = -1
let gpuTitleH = 22
let mutable gpuZNext = 1
let mutable gpuFocusSid = -1         // -1: nothing focused (keys go to the console)
let gpuDecorFocus = 0x2E6CC8
let gpuDecorIdle = 0x4A5262
let gpuDecorText = 0xFFFFFF

let gpuSurfDec (s: int) = (gpuSurfGet s 12) &&& GPU_DECOR_ON
let gpuSurfFx0 (s: int) = gpuSurfGet s 2 - gpuSurfDec s
let gpuSurfFy0 (s: int) = gpuSurfGet s 3 - (gpuTitleH + 1) * gpuSurfDec s
let gpuSurfFx1 (s: int) = gpuSurfGet s 2 + gpuSurfGet s 4 + gpuSurfDec s
let gpuSurfFy1 (s: int) = gpuSurfGet s 3 + gpuSurfGet s 5 + gpuSurfDec s

// Fill the part of a rect that lies in the box.
let gpuFillClip (x0: int) (y0: int) (x1: int) (y1: int) (bx0: int) (by0: int) (bx1: int) (by1: int) (c: int) =
    let ix0 = gpuMax x0 bx0
    let iy0 = gpuMax y0 by0
    let ix1 = gpuMin x1 bx1
    let iy1 = gpuMin y1 by1
    if ix1 > ix0 && iy1 > iy0 then
        let _ = gpuFillRect ix0 iy0 (ix1 - ix0) (iy1 - iy0) c
        ()

// One glyph, foreground pixels only, clipped to the box (the box was filled).
let gpuGlyphClip (x: int) (y: int) (ch: int) (fg: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    let g = (ch &&& 0x7F) * fontH
    let mutable r = 0
    while r < fontH do
        let py = y + r
        if py >= by0 && py < by1 then
            let bits = fontGlyphs.[g + r]
            let row = kAdd (gpuFbK ()) (py * gpuFbStride)
            let mutable i = 0
            while i < 8 do
                let px = x + i
                if ((bits >>> (7 - i)) &&& 1) = 1 && px >= bx0 && px < bx1 then kWr32 row (px * 4) fg
                i <- i + 1
        r <- r + 1

let gpuTitleByte (s: int) (i: int) =
    let w = if i < 8 then gpuSurfGet s 14 else gpuSurfGet s 15
    (w >>> ((i &&& 7) * 8)) &&& 0xFF

let gpuSurfTitleBox (s: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    let x = gpuSurfGet s 2
    let ty = gpuSurfGet s 3 - gpuTitleH + 3
    let maxc = gpuMin 16 ((gpuSurfGet s 4 - 16) / 8)
    let mutable i = 0
    while i < maxc do
        let c = gpuTitleByte s i
        if c > 32 then gpuGlyphClip (x + 8 + i * 8) ty c gpuDecorText bx0 by0 bx1 by1
        if c = 0 then i <- maxc else i <- i + 1

// Border + title bar of a decorated surface, clipped to the box.
let gpuSurfDecoBox (s: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    if gpuSurfDec s = 1 then
        let fx0 = gpuSurfFx0 s
        let fy0 = gpuSurfFy0 s
        let fx1 = gpuSurfFx1 s
        let fy1 = gpuSurfFy1 s
        let x = gpuSurfGet s 2
        let y = gpuSurfGet s 3
        let col = if s = gpuFocusSid then gpuDecorFocus else gpuDecorIdle
        gpuFillClip fx0 fy0 fx1 y bx0 by0 bx1 by1 col
        gpuFillClip fx0 y x fy1 bx0 by0 bx1 by1 col
        gpuFillClip (fx1 - 1) y fx1 fy1 bx0 by0 bx1 by1 col
        gpuFillClip x (fy1 - 1) (fx1 - 1) fy1 bx0 by0 bx1 by1 col
        gpuSurfTitleBox s bx0 by0 bx1 by1

// Next surface up the stack: smallest z above `z`, or -1.
let gpuSurfNextZ (z: int) =
    let mutable best = -1
    let mutable bz = 0
    let mutable s = 0
    while s < gpuSurfMax do
        if gpuSurfGet s 0 = 1 then
            let sz = gpuSurfGet s 13
            if sz > z && (best < 0 || sz < bz) then
                best <- s
                bz <- sz
        s <- s + 1
    best

// ----------------------------------------------------------------------------
// Pointer (software cursor, drawn last in every compose box it touches).
// Hidden until the first pointer event, so screens without a mouse don't change.
// ----------------------------------------------------------------------------
let gpuCurW = 12
let gpuCurH = 19
// Arrow, one int per row: bit i = column i (black outline, white fill).
let gpuCurBlack : int[] = [| 1; 3; 5; 9; 17; 33; 65; 129; 257; 513; 1025; 3969; 145; 153; 293; 291; 577; 576; 384 |]
let gpuCurWhite : int[] = [| 0; 0; 2; 6; 14; 30; 62; 126; 254; 510; 1022; 126; 110; 102; 194; 192; 384; 384; 0 |]
let mutable gpuPtrOn = 0
let mutable gpuPtrX = 0
let mutable gpuPtrY = 0

let gpuCursorRow (r: int) (bx0: int) (bx1: int) =
    let bm = gpuCurBlack.[r]
    let wm = gpuCurWhite.[r]
    let row = kAdd (gpuFbK ()) ((gpuPtrY + r) * gpuFbStride)
    let mutable i = 0
    while i < gpuCurW do
        let px = gpuPtrX + i
        if px >= bx0 && px < bx1 && px < gpuFbWidth then
            if ((bm >>> i) &&& 1) = 1 then kWr32 row (px * 4) 0
            elif ((wm >>> i) &&& 1) = 1 then kWr32 row (px * 4) 0xFFFFFF
        i <- i + 1

let gpuCursorBox (bx0: int) (by0: int) (bx1: int) (by1: int) =
    if gpuPtrOn = 1 then
        let mutable r = 0
        while r < gpuCurH do
            let py = gpuPtrY + r
            if py >= by0 && py < by1 && py < gpuFbHeight then gpuCursorRow r bx0 bx1
            r <- r + 1

// Desktop background: the screen as the GPU proc found it when it started
// serving (the demo scene), kept in a GPU-proc store; damage under moved or
// closed windows is redrawn from it.  Without a store (too big for one
// contiguous allocation): the desktop colour.
let mutable gpuWallStore : KPtr = kptrNull
let mutable gpuWallStride = 0

let gpuWallCapture () =
    if int64 gpuWallStore = 0L && int64 (gpuFbK ()) <> 0L then
        let stride = gpuFbWidth * 4
        let st = pageAllocContiguousK ((stride * gpuFbHeight + 4095) / 4096)
        if int64 st <> 0L then
            let fb = gpuFbK ()
            let mutable r = 0
            while r < gpuFbHeight do
                gpuCopySpanK (kAdd st (r * stride)) (kAdd fb (r * gpuFbStride)) gpuFbWidth
                gpuYieldPoint ()
                r <- r + 1
            gpuWallStride <- stride
            gpuWallStore <- st

let gpuWallBox (x0: int) (y0: int) (x1: int) (y1: int) =
    if int64 gpuWallStore <> 0L then
        let _ = gpuBlitK gpuWallStore x0 y0 x0 y0 (x1 - x0) (y1 - y0) gpuWallStride
        ()
    else
        let _ = gpuFillRect x0 y0 (x1 - x0) (y1 - y0) gpuSurfBg
        ()

// Recompose a screen box: desktop background, then every surface back to
// front (z order) with its decoration, then the pointer.
let gpuSurfComposeBox (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx0 = gpuClamp x0 0 gpuFbWidth
    let cy0 = gpuClamp y0 0 gpuFbHeight
    let cx1 = gpuClamp x1 0 gpuFbWidth
    let cy1 = gpuClamp y1 0 gpuFbHeight
    if cx1 > cx0 && cy1 > cy0 then
        gpuWallBox cx0 cy0 cx1 cy1
        let mutable s = gpuSurfNextZ 0
        while s >= 0 do
            gpuSurfDecoBox s cx0 cy0 cx1 cy1
            gpuSurfBlitBox s cx0 cy0 cx1 cy1
            s <- gpuSurfNextZ (gpuSurfGet s 13)
        gpuCursorBox cx0 cy0 cx1 cy1
        gpuSurfComposes <- gpuSurfComposes + 1

let gpuSurfComposeSlot (s: int) =
    gpuSurfComposeBox (gpuSurfFx0 s) (gpuSurfFy0 s) (gpuSurfFx1 s) (gpuSurfFy1 s)

// ----------------------------------------------------------------------------
// Screen capture (protocol v1 CompCaptureStart / CompEvCaptureFrame, for E's
// recorder: one path feeds every encoder backend).  State is plain ints (the
// GPU proc is the only user); frames are bufs: the GPU proc keeps one
// reference per frame in gpuCapOut and shares one with the client, so a slot
// frees once the client released its reference (bufRefs back to 1).
// Composed damage inside the captured rect accumulates in gpuCapD*.
// ----------------------------------------------------------------------------
let mutable gpuCapCli = -1           // client index capturing, -1 none
let mutable gpuCapId = 0
let mutable gpuCapX = 0
let mutable gpuCapY = 0
let mutable gpuCapW = 0
let mutable gpuCapH = 0
let mutable gpuCapFmt = 1
let mutable gpuCapFps = 0
let mutable gpuCapDepth = 2
let mutable gpuCapSeq = 0
let mutable gpuCapT0 = 0L                   // TSC
let mutable gpuCapLastT = 0L
let mutable gpuCapDmg = 0
let mutable gpuCapDx0 = 0
let mutable gpuCapDy0 = 0
let mutable gpuCapDx1 = 0
let mutable gpuCapDy1 = 0
let mutable gpuCapCoalesced = 0      // composes folded into one frame since the last frame
let mutable gpuCapDropped = 0        // total, for the end message
let mutable gpuCapFrames = 0
let gpuCapOut : int[] = Array.zeroCreate 4

let gpuCapDamage (x0: int) (y0: int) (x1: int) (y1: int) =
    if gpuCapCli >= 0 then
        let ix0 = gpuMax x0 gpuCapX
        let iy0 = gpuMax y0 gpuCapY
        let ix1 = gpuMin x1 (gpuCapX + gpuCapW)
        let iy1 = gpuMin y1 (gpuCapY + gpuCapH)
        if ix1 > ix0 && iy1 > iy0 then
            if gpuCapDmg = 0 then
                gpuCapDmg <- 1
                gpuCapDx0 <- ix0
                gpuCapDy0 <- iy0
                gpuCapDx1 <- ix1
                gpuCapDy1 <- iy1
            else
                gpuCapCoalesced <- gpuCapCoalesced + 1
                gpuCapDx0 <- gpuMin gpuCapDx0 ix0
                gpuCapDy0 <- gpuMin gpuCapDy0 iy0
                gpuCapDx1 <- gpuMax gpuCapDx1 ix1
                gpuCapDy1 <- gpuMax gpuCapDy1 iy1

let gpuSurfFlushDirty () =
    if gpuDirtyAny = 1 then
        let x = gpuDirtyX0
        let y = gpuDirtyY0
        gpuCapDamage x y gpuDirtyX1 gpuDirtyY1
        let _ = gpuFlush x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
        ()

let gpuSurfOk (sid: int) = if gpuTabOk () = 1 && sid >= 0 && sid < gpuSurfMax && gpuSurfGet sid 0 = 1 then 1 else 0
// owner 0 = the kernel ring, c + 1 = client c: a client may only touch its own surfaces.
let gpuSurfMine (sid: int) (owner: int) = if gpuSurfOk sid = 1 && gpuSurfGet sid 7 = owner then 1 else 0

let gpuSurfRelease (h: int) =
    if h <> 0 then
        bufRelease h
        gpuSurfReleased <- gpuSurfReleased + 1

let gpuSurfCreate (owner: int) (x: int) (y: int) (w: int) (h: int) =
    gpuSurfInit ()
    let mutable sid = -1
    let mutable s = 0
    while s < gpuSurfMax && gpuTabOk () = 1 do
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
        gpuSurfSet sid 7 owner
        gpuSurfSetK sid 8 kptrNull
        gpuSurfSet sid 9 0
        gpuSurfSet sid 12 0
        gpuSurfSet sid 13 gpuZNext
        gpuSurfSet sid 14 0
        gpuSurfSet sid 15 0
        gpuZNext <- gpuZNext + 1
        sid
    else -1

// Show buf on sid now: compose, present, release the buf it replaces.
let gpuSurfShow (sid: int) (buf: int) (stride: int) =
    let old = gpuSurfGet sid 1
    gpuSurfSet sid 1 buf
    gpuSurfSet sid 6 stride
    gpuScreenLock ()
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    gpuSurfRelease old

// Fenced present whose fence has not signalled: park the buf (a newer one
// replaces and releases it); gpuSurfPromote shows it once the fence fires.
let gpuSurfPark (sid: int) (buf: int) (stride: int) (fence: int) =
    let pend = gpuSurfGet sid 9
    gpuSurfSet sid 9 buf
    gpuSurfSet sid 10 fence
    gpuSurfSet sid 11 stride
    gpuSurfRelease pend

let gpuSurfPromote () =
    let mutable s = 0
    while s < gpuSurfMax && gpuTabOk () = 1 do
        let pend = gpuSurfGet s 9
        if pend <> 0 && gpuFenceSignaled (gpuSurfGet s 10) = 1 then
            gpuSurfSet s 9 0
            gpuSurfShow s pend (gpuSurfGet s 11)
        s <- s + 1

let gpuSurfPresent (owner: int) (sid: int) (buf: int) (stride0: int) (fence: int) =
    let ok = gpuSurfMine sid owner
    let w = if ok = 1 then gpuSurfGet sid 4 else 0
    let h = if ok = 1 then gpuSurfGet sid 5 else 0
    let stride = if stride0 > 0 then stride0 else w * 4
    let fits = if ok = 1 && bufValid buf = 1 && stride >= w * 4 && bufCap buf >= stride * h then 1 else 0
    if fits = 0 then
        if bufValid buf = 1 then gpuSurfRelease buf
        0
    elif fence <> 0 && gpuFenceSignaled fence = 0 then
        gpuSurfPark sid buf stride fence
        1
    else
        gpuSurfShow sid buf stride
        1

let gpuSurfMove (owner: int) (sid: int) (nx: int) (ny: int) =
    if gpuSurfMine sid owner = 0 then 0
    else
    gpuScreenLock ()
    let ox0 = gpuSurfFx0 sid
    let oy0 = gpuSurfFy0 sid
    let ox1 = gpuSurfFx1 sid
    let oy1 = gpuSurfFy1 sid
    gpuSurfSet sid 2 nx
    gpuSurfSet sid 3 ny
    gpuSurfComposeBox ox0 oy0 ox1 oy1
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    1

// Remove a surface whoever owns it (destroy request, client reaping).
let gpuSurfDrop (sid: int) =
    let pend = gpuSurfGet sid 9
    gpuSurfSet sid 9 0
    gpuSurfRelease pend
    let old = gpuSurfGet sid 1
    if gpuFocusSid = sid then gpuFocusSid <- -1
    gpuScreenLock ()
    gpuSurfSet sid 1 0
    let fx0 = gpuSurfFx0 sid
    let fy0 = gpuSurfFy0 sid
    let fx1 = gpuSurfFx1 sid
    let fy1 = gpuSurfFy1 sid
    gpuSurfSet sid 0 0
    gpuSurfComposeBox fx0 fy0 fx1 fy1
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    gpuSurfRelease old
    1

let gpuSurfDestroy (owner: int) (sid: int) =
    if gpuSurfMine sid owner = 0 then 0 else gpuSurfDrop sid

// ============================================================================
// GPU clients.  Rings are SPSC, so every client gets its own request/reply
// ring pair.  Handshake: the client creates both rings and sends GPU_CONNECT
// [op][pid][req:i64 @8][resp:i64 @16] on the shared connect ring (producers
// serialised by a lock word); the reply on its own reply ring is [cid][lease].
// The lease is a small buf: the GPU proc keeps one reference and hands the
// other to the client, which holds it as a BufRef (gpuConnect).  When the
// client exits (or drops its GpuConn), M's exit cleaners release that
// reference; the GPU proc sees the lease back at one reference and reaps the
// client: its surfaces are destroyed (bufs released, screen recomposed), its
// rings drained and freed.  The GPU proc wakes at least every gpuOutPeriodUs.
// ============================================================================
let GPU_CONNECT = 16
let GPU_SET_BRIGHTNESS = 17         // percent -> 1, or 0 (no backlight)
// 0 = starting (bind in progress), 1 = serving, -1 = no display (clients fail fast)
let mutable gpuState = 0
// Scanout as bound (written once by the GPU proc after the bind, then only
// read): for the panic screen, which must not follow the draw buffer (gpuFbK) while the GPU
// proc has the drawing target switched to an off-screen store.
let mutable gpuScanAddr : KPtr = kptrNull
let mutable gpuScanStride = 0
let mutable gpuScanW = 0
let mutable gpuScanH = 0
let gpuCliMax = 8
let gpuTagShift = 40                // sync value tag: 0 kernel ring, 1 connect, 2 input, 3 wake, 5 quiesce, 8 + c client c
let mutable gpuProcPid = 0
let mutable gpuCtlRing = 0           // the kernel control ring (gpuStart); producers serialised by gpuCtlLock
let mutable gpuCtlLockK : KPtr = kptrNull   // lock word in raw memory (gpuStart allocates it)
let mutable gpuConnRing = 0
let mutable gpuCliConnects = 0
let mutable gpuCliReaped = 0

// Client slots (+1024, 8 x 64 bytes): used req resp lease pid evt caps
let gpuCliGet (c: int) (f: int) = int (kRd64 gpuSurfTab (1024 + c * 64 + f * 8))
let gpuCliSet (c: int) (f: int) (v: int) = kWr64 gpuSurfTab (1024 + c * 64 + f * 8) (int64 v)
let gpuConnLockAddr () = int (kAdd gpuSurfTab 2048)

// --- capture: start / stop / end and the per-loop frame tick ---------------
let gpuCapLog (what: string) =
    putS "[CAP] "
    putS what
    putS " cap="
    putd gpuCapId
    putS " frames="
    putd gpuCapFrames
    putS " dropped="
    putd gpuCapDropped
    nl ()

// Frames the client still holds; frees the slots it released.
let gpuCapReap () =
    let mutable n = 0
    let mutable i = 0
    while i < 4 do
        let h = gpuCapOut.[i]
        if h <> 0 then
            if bufRefs h <= 1 then
                bufRelease h
                gpuCapOut.[i] <- 0
            else n <- n + 1
        i <- i + 1
    n

let gpuCapFreeSlot () =
    let mutable f = -1
    let mutable i = 0
    while i < gpuCapDepth do
        if f < 0 && gpuCapOut.[i] = 0 then f <- i
        i <- i + 1
    f

// reason: 0 stopped, 1 client gone, 2 mode change, 3 quiesce
let gpuCapEnd (reason: int) =
    if gpuCapCli >= 0 then
        let evt = gpuCliGet gpuCapCli 5
        let m = if evt <> 0 && reason <> 1 then msgAlloc COMP_EV_CAPTURE_END_SIZE else 0
        if m > 0 then
            let _ = compMsgInit (m + 8) COMP_EV_CAPTURE_END_HDR
            let mutable e = structAt<CompEvCaptureEnd> (m + 8)
            e.Cap <- gpuCapId
            e.Reason <- reason
            e.Frames <- gpuCapFrames
            e.Dropped <- gpuCapDropped
            if ringTryWriteWake evt m <> 1 then msgRelease m
        let mutable i = 0
        while i < 4 do
            if gpuCapOut.[i] <> 0 then bufRelease gpuCapOut.[i]   // our reference; the client keeps its own
            gpuCapOut.[i] <- 0
            i <- i + 1
        gpuCapLog "end"
        gpuCapCli <- -1
        gpuCapDmg <- 0

// CompCaptureStart -> cap id, -1 args, -2 not granted, -3 busy, -4 too big
let gpuCapStart (c: int) (out: int) (fps: int) (x: int) (y: int) (w0: int) (h0: int) (fmt: int) (depth: int) =
    let full = if w0 = 0 && h0 = 0 then 1 else 0
    let cx = if full = 1 then 0 else x
    let cy = if full = 1 then 0 else y
    let w = if full = 1 then gpuScanW else w0
    let h = if full = 1 then gpuScanH else h0
    if (gpuCliGet c 6 &&& COMP_CAP_CAPTURE) = 0 then -2
    elif gpuCapCli >= 0 then -3
    elif out <> 0 || fps < 0 || cx < 0 || cy < 0 || w <= 0 || h <= 0 || cx + w > gpuScanW || cy + h > gpuScanH then -1
    elif fmt <> COMP_FMT_XRGB8888 && fmt <> COMP_FMT_ARGB8888PM then -1
    elif w * h * 4 > 0x40000000 then -4
    else
        gpuCapId <- gpuCapId + 1
        gpuCapCli <- c
        gpuCapX <- cx
        gpuCapY <- cy
        gpuCapW <- w
        gpuCapH <- h
        gpuCapFmt <- fmt
        gpuCapFps <- fps
        gpuCapDepth <- (if depth < 1 then 2 elif depth > 4 then 4 else depth)
        gpuCapSeq <- 0
        gpuCapFrames <- 0
        gpuCapDropped <- 0
        gpuCapCoalesced <- 0
        gpuCapT0 <- int64 (cpuRdtsc ())
        gpuCapLastT <- 0L
        gpuCapDmg <- 1                   // the first frame: the whole rect
        gpuCapDx0 <- cx
        gpuCapDy0 <- cy
        gpuCapDx1 <- cx + w
        gpuCapDy1 <- cy + h
        putS "[CAP] start cap="
        putd gpuCapId
        putc 32
        putd w
        putc 120
        putd h
        putS " at "
        putd cx
        putc 44
        putd cy
        putS " fps="
        putd fps
        putS " depth="
        putd gpuCapDepth
        putS " client="
        putd c
        nl ()
        gpuCapId

// Copy n bytes from src to buf h at off, across chunks (M3 scatter bufs).
let gpuCapPut (h: int) (off: int) (src: KPtr) (n: int) =
    let cb = bufChunkBytes h 0
    let mutable o = off
    let mutable sp = src
    let mutable left = n
    while left > 0 && cb > 0 do
        let i = o / cb
        let co = o - i * cb
        let k = gpuMin left (cb - co)
        gpuCopySpan64K (kAdd (kptrOf (int64 (bufChunkAddr h i))) co) sp k
        o <- o + k
        sp <- kAdd sp k
        left <- left - k

// One frame: copy the rect, share the buf, post CompEvCaptureFrame.
let gpuCapFrame (now: int64) =
    let c = gpuCapCli
    let evt = gpuCliGet c 5
    let slot = gpuCapFreeSlot ()
    let stride = gpuCapW * 4
    let h = if slot >= 0 && evt <> 0 then bufAlloc (stride * gpuCapH) else 0
    let m = if h <> 0 then msgAlloc COMP_EV_CAPTURE_FRAME_SIZE else 0
    if m <= 0 then
        if h <> 0 then bufRelease h
        0
    else
        let mutable r = 0
        while r < gpuCapH do
            gpuCapPut h (r * stride) (kAdd gpuScanAddr ((gpuCapY + r) * gpuScanStride + gpuCapX * 4)) stride
            r <- r + 1
        bufSetLen h (stride * gpuCapH)
        let _ = compMsgInit (m + 8) COMP_EV_CAPTURE_FRAME_HDR
        let mutable e = structAt<CompEvCaptureFrame> (m + 8)
        e.Cap <- gpuCapId
        e.Seq <- gpuCapSeq
        e.Buf <- int64 h
        e.Tsc <- now
        e.PtsUs <- (now - gpuCapT0) / int64 (gpuMax 1 tscPerUs)
        e.W <- gpuCapW
        e.H <- gpuCapH
        e.Stride <- stride
        e.Fmt <- gpuCapFmt
        e.Dx <- (if gpuCapDmg = 1 then gpuCapDx0 - gpuCapX else 0)
        e.Dy <- (if gpuCapDmg = 1 then gpuCapDy0 - gpuCapY else 0)
        e.Dw <- (if gpuCapDmg = 1 then gpuCapDx1 - gpuCapDx0 else 0)
        e.Dh <- (if gpuCapDmg = 1 then gpuCapDy1 - gpuCapDy0 else 0)
        e.Dropped <- gpuCapCoalesced
        e.Flags <- (if gpuCapSeq = 0 then 1 else 0)      // bit 0: first frame of the capture
        let pid = gpuCliGet c 4
        if bufShare h pid = 0 then
            msgRelease m
            bufRelease h
            0
        elif ringTryWriteWake evt m <> 1 then
            msgRelease m
            bufReclaim h (procSerialOf pid)
            bufRelease h
            0
        else
            gpuCapOut.[slot] <- h
            gpuCapSeq <- gpuCapSeq + 1
            gpuCapFrames <- gpuCapFrames + 1
            gpuCapDropped <- gpuCapDropped + gpuCapCoalesced
            gpuCapCoalesced <- 0
            gpuCapDmg <- 0
            gpuCapLastT <- now
            1

// Every GPU proc loop: a frame when the rect was damaged (or 1 s passed,
// as a keyframe cadence for the encoder), within FpsCap and Depth.
let gpuCapTick () =
    if gpuCapCli >= 0 then
        let _ = gpuCapReap ()
        let now = int64 (cpuRdtsc ())
        let gap = if gpuCapFps > 0 then int64 (1000000 / gpuCapFps) * int64 tscPerUs else 0L
        let idle = if now - gpuCapLastT >= 1000000L * int64 tscPerUs then 1 else 0
        if (gpuCapDmg = 1 || idle = 1) && now - gpuCapLastT >= gap then
            if gpuCapFreeSlot () >= 0 then
                let _ = gpuCapFrame now
                ()

let gpuCliFree () =
    let mutable cid = -1
    let mutable c = 0
    while c < gpuCliMax do
        if cid < 0 && gpuCliGet c 0 = 0 then cid <- c
        c <- c + 1
    cid

let gpuCliLog (c: int) (pid: int) (what: string) =
    putS "[GPU-P] client "
    putd c
    putS " (pid "
    putd pid
    putS ") "
    putS what
    nl ()

let gpuCliAdd (c: int) (req: int) (resp: int) (lease: int) (pid: int) (evt: int) (caps: int) =
    gpuCliSet c 5 evt
    gpuCliSet c 6 caps
    gpuCliSet c 1 req
    gpuCliSet c 2 resp
    gpuCliSet c 3 lease
    gpuCliSet c 4 pid
    gpuCliSet c 0 1
    let _ = bufShare lease pid      // the client's reference (M3 grant; it bufTakes it)
    gpuCliConnects <- gpuCliConnects + 1
    gpuCliLog c pid "connected"

// Protocol v1 (comp_proto.fs): CompConnect on the connect ring, or CompGrant
// on the kernel control ring (a connect on behalf of Pid with Caps, e.g.
// COMP_CAP_CAPTURE for E's recorder).  Reply CompConnectReply {Cid, Lease}:
// Lease is a buf the GPU proc shares with the client (M3 grant, bufTake).
let gpuCliOpen (pid: int) (req: int) (resp: int) (evt: int) (caps: int) =
    let c = gpuCliFree ()
    let lease = if c >= 0 && req <> 0 && resp <> 0 then bufAlloc 64 else 0
    if lease <> 0 then gpuCliAdd c req resp lease pid evt caps
    let r = if resp <> 0 then msgAlloc COMP_CONNECT_REPLY_SIZE else 0
    if r > 0 then
        let _ = compMsgInit (r + 8) COMP_CONNECT_REPLY_HDR
        let mutable cr = structAt<CompConnectReply> (r + 8)
        cr.Cid <- (if lease <> 0 then c else -1)
        cr.Lease <- int64 lease
        if ringTryWriteWake resp r <> 1 then msgRelease r

let gpuCliAccept (msg: int) =
    if compMsgOk (msg + 8) COMP_CONNECT_HDR = 1 then
        let mutable m = structAt<CompConnect> (msg + 8)
        let pid = m.Pid
        let req = int m.Req
        let resp = int m.Resp
        let evt = int m.Ev
        msgRelease msg
        gpuCliOpen pid req resp evt 0
    else
        msgRelease msg                  // not a v1 connect: no reply ring known, drop

// CompGrant (control ring only): Caps 0 on a connected Req revokes.
let gpuCliGrant (msg: int) =
    let mutable m = structAt<CompGrant> (msg + 8)
    let pid = m.Pid
    let caps = m.Caps
    let req = int m.Req
    let resp = int m.Resp
    let evt = int m.Ev
    msgRelease msg
    let mutable found = -1
    let mutable c = 0
    while c < gpuCliMax do
        if gpuCliGet c 0 = 1 && gpuCliGet c 1 = req then found <- c
        c <- c + 1
    if found >= 0 then gpuCliSet found 6 caps
    elif caps <> 0 then gpuCliOpen pid req resp evt caps

let gpuCliDrainRing (rb: int) =
    let mutable m = ringTryRead rb
    while m <> NOT_READY do
        if m > 0 then msgRelease m
        m <- ringTryRead rb

let gpuCliDropSurfaces (owner: int) =
    let mutable s = 0
    while s < gpuSurfMax do
        if gpuSurfMine s owner = 1 then
            let _ = gpuSurfDrop s
            ()
        s <- s + 1

let gpuCliDrop (c: int) =
    if gpuCapCli = c then gpuCapEnd 1
    gpuCliDropSurfaces (c + 1)
    gpuCliDrainRing (gpuCliGet c 1)
    gpuCliDrainRing (gpuCliGet c 2)
    pageFree (gpuCliGet c 1)
    pageFree (gpuCliGet c 2)
    let evt = gpuCliGet c 5
    if evt <> 0 then
        gpuCliDrainRing evt
        pageFree evt
    gpuCliSet c 5 0
    bufRelease (gpuCliGet c 3)
    gpuCliSet c 0 0
    gpuCliReaped <- gpuCliReaped + 1
    gpuCliLog c (gpuCliGet c 4) "gone: surfaces destroyed, bufs released"

let gpuCliReapAll () =
    let mutable c = 0
    while c < gpuCliMax && gpuTabOk () = 1 do
        if gpuCliGet c 0 = 1 && bufRefs (gpuCliGet c 3) <= 1 then gpuCliDrop c
        c <- c + 1

// ============================================================================
// Window management + input routing (C1).  The GPU proc subscribes to the
// input rings (input.fs, track T) and owns the pointer and keyboard focus:
//   - pointer motion moves the software cursor; a left press on a window
//     focuses it and raises it (decorated windows); a press on a title bar
//     drags the window until release;
//   - key events go to the focused window's client as an event message on
//     the client's event ring, or, with no window focused, to the kernel
//     console (gpuConKeyRing: the GPU proc takes over the console's input
//     subscription and forwards to it, so the ring keeps one producer).
// Events to clients are protocol v1 messages (comp_proto.fs) on the
// client's event ring: CompEvKey (evdev code, value 0/1/2), CompEvPointer +
// CompEvButton (surface-local, 24.8; BTN_LEFT 0x110 + n), CompEvFocus.
// ============================================================================
let mutable gpuInRing = 0
let mutable gpuConKeyRing = 0         // kernel.fs: the console's input ring
let mutable gpuConKeysTaken = 0
let mutable gpuInDx = 0
let mutable gpuInDy = 0
let mutable gpuDragSid = -1
let mutable gpuDragOx = 0
let mutable gpuDragOy = 0
let mutable gpuWmMoves = 0
let mutable gpuWmKeys = 0
let gpuInEv : int[] = Array.zeroCreate 4

let gpuSurfDecor (owner: int) (sid: int) (flags: int) =
    if gpuSurfMine sid owner = 0 then 0
    else
    gpuScreenLock ()
    gpuSurfComposeSlot sid
    gpuSurfSet sid 12 flags
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    1

let gpuSurfTitle (owner: int) (sid: int) (lo: int) (hi: int) =
    if gpuSurfMine sid owner = 0 then 0
    else
    gpuSurfSet sid 14 lo
    gpuSurfSet sid 15 hi
    gpuScreenLock ()
    gpuSurfComposeSlot sid
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()
    1

// HID keyboard usage -> evdev KEY_* (Linux hid-input hid_keyboard[]):
// COMP_EV_KEY carries evdev codes.  0 = no mapping (not sent).
let gpuHidToEvdev : int[] = [|
    0; 0; 0; 0; 30; 48; 46; 32; 18; 33; 34; 35; 23; 36; 37; 38;
    50; 49; 24; 25; 16; 19; 31; 20; 22; 47; 17; 45; 21; 44; 2; 3;
    4; 5; 6; 7; 8; 9; 10; 11; 28; 1; 14; 15; 57; 12; 13; 26;
    27; 43; 43; 39; 40; 41; 51; 52; 53; 58; 59; 60; 61; 62; 63; 64;
    65; 66; 67; 68; 87; 88; 99; 70; 119; 110; 102; 104; 111; 107; 109; 106;
    105; 108; 103; 69; 98; 55; 74; 78; 96; 79; 80; 81; 75; 76; 77; 71;
    72; 73; 82; 83; 86; 127; 116; 117 |]
let gpuHidModEvdev : int[] = [| 29; 42; 56; 125; 97; 54; 100; 126 |]
let gpuEvdevKey (u: int) =
    if u >= 0 && u < 0x68 then gpuHidToEvdev.[u]
    elif u >= 0xE0 && u <= 0xE7 then gpuHidModEvdev.[u - 0xE0]
    else 0

// Event ring of the client owning sid (0: none / kernel surface).
let gpuEvRing (sid: int) =
    let owner = gpuSurfGet sid 7
    if owner > 0 then gpuCliGet (owner - 1) 5 else 0
let mutable gpuEvDropped = 0
// Send m on ring (dropped, never blocking, when the client's ring is full).
let gpuEvPost (evt: int) (m: int) =
    if ringTryWriteWake evt m <> 1 then
        msgRelease m
        gpuEvDropped <- gpuEvDropped + 1

let gpuEvKey (sid: int) (code: int) (value: int) (tsc: int) =
    let evt = gpuEvRing sid
    let m = if evt <> 0 && code > 0 then msgAlloc COMP_EV_KEY_SIZE else 0
    if m > 0 then
        let _ = compMsgInit (m + 8) COMP_EV_KEY_HDR
        let mutable e = structAt<CompEvKey> (m + 8)
        e.Sid <- sid
        e.Code <- code
        e.Tsc <- int64 tsc
        e.Value <- value
        e.Mods <- 0
        gpuEvPost evt m

let gpuEvFocus (sid: int) (on: int) =
    let evt = gpuEvRing sid
    let m = if evt <> 0 then msgAlloc COMP_EV_FOCUS_SIZE else 0
    if m > 0 then
        let _ = compMsgInit (m + 8) COMP_EV_FOCUS_HDR
        let mutable e = structAt<CompEvFocus> (m + 8)
        e.Sid <- sid
        e.In <- on
        e.Tsc <- int64 (cpuRdtsc ())
        gpuEvPost evt m

// Pointer position (surface-local, 24.8) then the button (evdev BTN_LEFT
// 0x110 + n), so a client always knows where a click landed.
let gpuEvPointer (sid: int) (lx: int) (ly: int) (buttons: int) =
    let evt = gpuEvRing sid
    let m = if evt <> 0 then msgAlloc COMP_EV_POINTER_SIZE else 0
    if m > 0 then
        let _ = compMsgInit (m + 8) COMP_EV_POINTER_HDR
        let mutable e = structAt<CompEvPointer> (m + 8)
        e.Sid <- sid
        e.X <- lx <<< 8
        e.Y <- ly <<< 8
        e.Tsc <- int64 (cpuRdtsc ())
        e.Buttons <- buttons
        gpuEvPost evt m

let gpuEvButton (sid: int) (button: int) (down: int) =
    let evt = gpuEvRing sid
    let m = if evt <> 0 then msgAlloc COMP_EV_BUTTON_SIZE else 0
    if m > 0 then
        let _ = compMsgInit (m + 8) COMP_EV_BUTTON_HDR
        let mutable e = structAt<CompEvButton> (m + 8)
        e.Sid <- sid
        e.Code <- 0x110 + button
        e.Tsc <- int64 (cpuRdtsc ())
        e.Value <- down
        gpuEvPost evt m

// Topmost surface whose frame holds the point, or -1.
let gpuSurfHit (px: int) (py: int) =
    let mutable hit = -1
    let mutable s = gpuSurfNextZ 0
    while s >= 0 do
        if px >= gpuSurfFx0 s && px < gpuSurfFx1 s && py >= gpuSurfFy0 s && py < gpuSurfFy1 s then hit <- s
        s <- gpuSurfNextZ (gpuSurfGet s 13)
    hit

let gpuWmFocus (sid: int) =
    let old = gpuFocusSid
    if old <> sid then
        gpuFocusSid <- sid
        if old >= 0 && gpuSurfGet old 0 = 1 then
            gpuSurfComposeSlot old
            gpuEvFocus old 0
        if sid >= 0 then
            gpuSurfComposeSlot sid
            gpuEvFocus sid 1

let gpuWmRaise (sid: int) =
    if gpuSurfDec sid = 1 && gpuSurfGet sid 13 <> gpuZNext - 1 then
        gpuSurfSet sid 13 gpuZNext
        gpuZNext <- gpuZNext + 1
        gpuSurfComposeSlot sid

// Left press: focus + raise; title bar starts a drag, content gets the click.
let gpuWmPress (button: int) (down: int) =
    let s = gpuSurfHit gpuPtrX gpuPtrY
    if down = 1 && button = 0 then
        if s >= 0 && gpuSurfDec s = 1 then
            gpuWmFocus s
            gpuWmRaise s
            if gpuPtrY < gpuSurfGet s 3 then
                gpuDragSid <- s
                gpuDragOx <- gpuPtrX - gpuSurfGet s 2
                gpuDragOy <- gpuPtrY - gpuSurfGet s 3
        elif s >= 0 && s = gpuConSid then gpuWmFocus -1
    if down = 0 && button = 0 && gpuDragSid >= 0 then
        putS "[WM] moved window "
        putd gpuDragSid
        putS " to "
        putd (gpuSurfGet gpuDragSid 2)
        putc 44
        putd (gpuSurfGet gpuDragSid 3)
        nl ()
        gpuDragSid <- -1
    if s >= 0 && gpuDragSid < 0 && gpuSurfDec s = 1 && gpuPtrY >= gpuSurfGet s 3 then
        gpuEvPointer s (gpuPtrX - gpuSurfGet s 2) (gpuPtrY - gpuSurfGet s 3) (if down = 1 then 1 <<< button else 0)
        gpuEvButton s button down

// Pointer motion (accumulated up to SYN): cursor, and the dragged window.
let gpuWmMotion () =
    let ox = gpuPtrX
    let oy = gpuPtrY
    gpuPtrX <- gpuClamp (gpuPtrX + gpuInDx) 0 (gpuFbWidth - 1)
    gpuPtrY <- gpuClamp (gpuPtrY + gpuInDy) 0 (gpuFbHeight - 1)
    gpuInDx <- 0
    gpuInDy <- 0
    let first = 1 - gpuPtrOn
    gpuPtrOn <- 1
    if gpuDragSid >= 0 then
        let s = gpuDragSid
        let ox0 = gpuSurfFx0 s
        let oy0 = gpuSurfFy0 s
        let ox1 = gpuSurfFx1 s
        let oy1 = gpuSurfFy1 s
        gpuSurfSet s 2 (gpuPtrX - gpuDragOx)
        gpuSurfSet s 3 (gpuClamp (gpuPtrY - gpuDragOy) (gpuTitleH + 1) (gpuFbHeight - 8))
        gpuSurfComposeBox ox0 oy0 ox1 oy1
        gpuSurfComposeSlot s
        gpuWmMoves <- gpuWmMoves + 1
    if first = 0 then gpuSurfComposeBox ox oy (ox + gpuCurW) (oy + gpuCurH)
    gpuSurfComposeBox gpuPtrX gpuPtrY (gpuPtrX + gpuCurW) (gpuPtrY + gpuCurH)

// The console's own subscription stops (mask 0); from now on the GPU proc is
// the only producer on that ring.  Returns 1 when it was taken just now.
let gpuConKeysTake () =
    if gpuConKeysTaken = 0 && gpuConKeyRing <> 0 then
        gpuConKeysTaken <- 1
        inputEvLock ()
        let mutable i = 0
        while i < inputSubCount do
            if inputSubRing.[i] = gpuConKeyRing then inputSubMask.[i] <- 0
            i <- i + 1
        inputEvUnlock ()
        1
    else 0

let gpuWmKey (w0: int) (v: int) (tsc: int) =
    gpuWmKeys <- gpuWmKeys + 1
    let fresh = gpuConKeysTake ()
    if gpuFocusSid >= 0 then gpuEvKey gpuFocusSid (gpuEvdevKey (inputCode w0)) v tsc
    elif fresh = 0 && gpuConKeysTaken = 1 then
        if inputRingPut gpuConKeyRing w0 v tsc = 1 then inputWake gpuConKeyRing

// One input event (w0 from the Recv, the other words follow on the ring).
let gpuInput (w0: int) =
    let v = inputS32 (ringTryRead gpuInRing)
    let lo = ringTryRead gpuInRing
    let hi = ringTryRead gpuInRing
    let tsc = ((hi &&& 0xFFFFFFFF) <<< 32) ||| (lo &&& 0xFFFFFFFF)
    let k = inputKind w0
    gpuScreenLock ()
    if k = INPUT_REL then
        if inputCode w0 = 0 then gpuInDx <- gpuInDx + v
        elif inputCode w0 = 1 then gpuInDy <- gpuInDy + v
    elif k = INPUT_SYN then
        if gpuInDx <> 0 || gpuInDy <> 0 then gpuWmMotion ()
    elif k = INPUT_BTN then
        putS "[WM] button "
        putd (inputCode w0)
        putS (if v <> 0 then " down at " else " up at ")
        putd gpuPtrX
        putc 44
        putd gpuPtrY
        nl ()
        if gpuInDx <> 0 || gpuInDy <> 0 then gpuWmMotion ()
        gpuWmPress (inputCode w0) (if v <> 0 then 1 else 0)
    elif k = INPUT_KEY then gpuWmKey w0 v tsc
    gpuSurfFlushDirty ()
    gpuScreenUnlock ()

let gpuInputStart () =
    if gpuInRing = 0 then
        gpuPtrX <- gpuFbWidth / 2
        gpuPtrY <- gpuFbHeight / 2
        gpuInRing <- inputSubscribe ((1 <<< INPUT_KEY) ||| (1 <<< INPUT_REL) ||| (1 <<< INPUT_BTN) ||| (1 <<< INPUT_SYN))

let rec gpuEvtClients (c: int) (acc: Event) : Event =
    if c >= gpuCliMax then acc
    elif gpuCliGet c 0 = 1 then
        let tag = (c + 8) <<< gpuTagShift
        gpuEvtClients (c + 1) (Choose(Wrap(Recv (gpuCliGet c 1), fun m -> m ||| tag), acc))
    else gpuEvtClients (c + 1) acc

// Wake flag (+2072: [flag:i32][waiter state addr:i32], the WaitFlag
// protocol): an ISR sets the flag and moves the waiter SLEEPING -> READY with
// lock cmpxchg; procs call gpuKick.  The GPU proc then re-checks fences.
let gpuWakeFlagK () = kAdd gpuSurfTab 2072
let gpuWakeFlagAddr () = int (gpuWakeFlagK ())

let gpuKick () =
    if gpuTabOk () = 1 then
        let f = gpuWakeFlagK ()
        kWr32 f 0 1
        let st = kptrOf (int64 (kRd32 f 4) &&& 0xFFFFFFFFL)   // waiter's proc state slot (WaitFlag: 32-bit)
        if int64 st <> 0L then
            spinLock schedLock
            if kRd64 st 0 = int64 PROC_SLEEPING then kWr64 st 0 (int64 PROC_READY)
            spinUnlock schedLock

// Power service QUIESCE (P's acpi_client.fs): before poweroff / reboot / S3
// the display is shut down in order (outputs, PLLs, Type-C PHYs off), then
// acked; nothing touches the device after the ack.
let mutable gpuQuiesceRing = 0
let mutable gpuQuiesced = 0

let gpuQuiesceStart () =
    if gpuQuiesceRing = 0 then
        gpuQuiesceRing <- ringCreate 4
        let rc = acpiQuiesceRegister gpuQuiesceRing 300 10 "DISP"
        if rc <> 0 then
            pageFree gpuQuiesceRing         // no power service (yet): nothing will come
            gpuQuiesceRing <- 0

let gpuQuiesce (m: int) =
    if msgReadI32 m 0 = 15 then
        putS "[GPU-P] quiesce: display off\n"
        gpuCapEnd 3
        if gpuBackend = 2 && mdCoreUp = 1 then mdShutdown ()
        gpuQuiesced <- 1
        acpiQuiesceAck m
    else msgRelease m

let gpuWaitEvt (reqRing: int) =
    let base00 = Choose(Recv reqRing, Wrap(Recv gpuConnRing, fun m -> m ||| (1 <<< gpuTagShift)))
    let base01 = if gpuInRing <> 0 then Choose(Wrap(Recv gpuInRing, fun m -> m ||| (2 <<< gpuTagShift)), base00) else base00
    let base0 = if gpuQuiesceRing <> 0 then Choose(Wrap(Recv gpuQuiesceRing, fun m -> m ||| (5 <<< gpuTagShift)), base01) else base01
    let base1 = Choose(Wrap(WaitFlag (gpuWakeFlagAddr ()), fun _ -> 3 <<< gpuTagShift), base0)
    gpuEvtClients 0 base1

// One request -> reply fields in resp (owner: 0 kernel ring, c + 1 client c).
let gpuHandle (msg: int) (owner: int) (resp: int) =
    let reqOp = msgReadI32 msg 0   // (not `op`: collides with an fsc temporary before K's naming fix)
    if reqOp = GPU_GET_INFO then
        msgWriteI32 resp 0 1  // status OK
        msgWriteI32 resp 4 gpuFbWidth
        msgWriteI32 resp 8 gpuFbHeight
        msgWriteI32 resp 12 gpuFbStride
        msgWriteI32 resp 16 (int (gpuFbK ()))
        msgWriteI32 resp 20 gpuBackend
    elif reqOp = GPU_SET_MODE then
        let w = msgReadI32 msg 4
        let h = msgReadI32 msg 8
        let bpp = msgReadI32 msg 12
        let rc = gpuSetMode w h bpp
        msgWriteI32 resp 0 rc
    elif reqOp = GPU_FILL_RECT then
        let x = msgReadI32 msg 4
        let y = msgReadI32 msg 8
        let w = msgReadI32 msg 12
        let h = msgReadI32 msg 16
        let c = msgReadI32 msg 20
        let rc = gpuFillRect x y w h c
        msgWriteI32 resp 0 rc
    elif reqOp = GPU_FLIP then
        let buf = msgReadI32 msg 4
        let rc = gpuFlip buf
        msgWriteI32 resp 0 rc
    elif reqOp = GPU_FLUSH then
        let x = msgReadI32 msg 4
        let y = msgReadI32 msg 8
        let w = msgReadI32 msg 12
        let h = msgReadI32 msg 16
        let rc = gpuFlush x y w h
        msgWriteI32 resp 0 rc
    elif reqOp = GPU_BLIT then
        let sf = msgReadI32 msg 4
        let sx = msgReadI32 msg 8
        let sy = msgReadI32 msg 12
        let dx = msgReadI32 msg 16
        let dy = msgReadI32 msg 20
        let w  = msgReadI32 msg 24
        let h  = msgReadI32 msg 28
        let ss = if msgReadI32 msg 32 > 0 then msgReadI32 msg 32 else gpuFbStride
        let rc = gpuBlit sf sx sy dx dy w h ss
        msgWriteI32 resp 0 rc
    elif reqOp = GPU_SURF_CREATE then
        msgWriteI32 resp 0 (gpuSurfCreate owner (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12) (msgReadI32 msg 16))
    elif reqOp = GPU_SURF_PRESENT then
        msgWriteI32 resp 0 (gpuSurfPresent owner (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12) (msgReadI32 msg 16))
    elif reqOp = GPU_SURF_MOVE then
        msgWriteI32 resp 0 (gpuSurfMove owner (msgReadI32 msg 4) (msgReadI32 msg 8) (msgReadI32 msg 12))
    elif reqOp = GPU_SURF_DESTROY then
        msgWriteI32 resp 0 (gpuSurfDestroy owner (msgReadI32 msg 4))
    elif reqOp = GPU_SET_BRIGHTNESS then
        msgWriteI32 resp 0 (gpuSetBrightness (msgReadI32 msg 4))
    else
        msgWriteI32 resp 0 0  // unknown op

// ----------------------------------------------------------------------------
// Protocol v1 requests (comp_proto.fs) from client c: every message is
// checked for kind + size + layout hash (compMsgOk) and answered with one
// CompReply.  Bufs arrive as M3 grants (the client bufGives them to the GPU
// proc); bufTake makes them ours, a buf we cannot take is refused.
// Not implemented yet (Rc -1): SetAlpha, SetLimits, Resize (C2).
// ----------------------------------------------------------------------------
let gpuV1Title (owner: int) (msg: int) =
    let mutable m = structAt<CompSurfSetTitle> (msg + 8)
    let n = gpuClamp m.Len 0 16
    let lo = int m.T0
    let hi = int m.T1
    let lo2 = if n >= 8 then lo else lo &&& ((1 <<< (n * 8)) - 1)
    let hi2 = if n >= 16 then hi elif n <= 8 then 0 else hi &&& ((1 <<< ((n - 8) * 8)) - 1)
    gpuSurfTitle owner m.Sid lo2 hi2

let gpuV1Create (owner: int) (msg: int) =
    let mutable m = structAt<CompSurfCreate> (msg + 8)
    let sid = if m.W <= gpuScanW && m.H <= gpuScanH then gpuSurfCreate owner (gpuS32 m.X) (gpuS32 m.Y) m.W m.H else -1
    if sid >= 0 && (m.Flags &&& COMP_F_DECORATED) <> 0 then gpuSurfSet sid 12 GPU_DECOR_ON
    sid

let gpuV1Present (owner: int) (msg: int) =
    let mutable m = structAt<CompSurfPresent> (msg + 8)
    let buf = int m.Buf
    if bufTake buf = 0 then -1
    elif bufIsContig buf = 0 then
        bufRelease buf
        -1
    else gpuSurfPresent owner m.Sid buf m.Stride (int m.Fence)

let gpuV1Capture (c: int) (msg: int) =
    let mutable m = structAt<CompCaptureStart> (msg + 8)
    gpuCapStart c m.Out m.FpsCap m.X m.Y m.W m.H m.Fmt m.Depth

let gpuV1CaptureStop (c: int) (msg: int) =
    let mutable m = structAt<CompCaptureStop> (msg + 8)
    if gpuCapCli = c && m.Cap = gpuCapId then
        gpuCapEnd 0
        1
    else -1

let gpuV1Move (owner: int) (msg: int) =
    let mutable m = structAt<CompSurfMove> (msg + 8)
    gpuSurfMove owner m.Sid (gpuS32 m.X) (gpuS32 m.Y)

let gpuV1Destroy (owner: int) (msg: int) =
    let mutable m = structAt<CompSurfDestroy> (msg + 8)
    gpuSurfDestroy owner m.Sid

let gpuHandleV1 (c: int) (msg: int) =
    let owner = c + 1
    let a = msg + 8
    let k = compMsgKind a
    if k = COMP_SURF_CREATE_KIND && compMsgOk a COMP_SURF_CREATE_HDR = 1 then gpuV1Create owner msg
    elif k = COMP_SURF_PRESENT_KIND && compMsgOk a COMP_SURF_PRESENT_HDR = 1 then gpuV1Present owner msg
    elif k = COMP_SURF_MOVE_KIND && compMsgOk a COMP_SURF_MOVE_HDR = 1 then gpuV1Move owner msg
    elif k = COMP_SURF_DESTROY_KIND && compMsgOk a COMP_SURF_DESTROY_HDR = 1 then gpuV1Destroy owner msg
    elif k = COMP_SURF_SET_TITLE_KIND && compMsgOk a COMP_SURF_SET_TITLE_HDR = 1 then gpuV1Title owner msg
    elif k = COMP_CAPTURE_START_KIND && compMsgOk a COMP_CAPTURE_START_HDR = 1 then gpuV1Capture c msg
    elif k = COMP_CAPTURE_STOP_KIND && compMsgOk a COMP_CAPTURE_STOP_HDR = 1 then gpuV1CaptureStop c msg
    elif msgReadI32 msg 0 = GPU_SET_BRIGHTNESS then gpuSetBrightness (msgReadI32 msg 4)   // console command (not in v1 yet)
    else -1

let gpuServeClient (c: int) (msg: int) =
    let rc = gpuHandleV1 c msg
    msgRelease msg
    let r = msgAlloc COMP_REPLY_SIZE
    if r > 0 then
        let _ = compMsgInit (r + 8) COMP_REPLY_HDR
        let mutable p = structAt<CompReply> (r + 8)
        p.Rc <- rc
        if ringTryWriteWake (gpuCliGet c 2) r <> 1 then msgRelease r

// The kernel control ring (tag 0): CompGrant, or the legacy kernel ops.
let gpuServeKernel (msg: int) (respRing: int) =
    if compMsgOk (msg + 8) COMP_GRANT_HDR = 1 then gpuCliGrant msg
    else
        let resp = msgAlloc 32
        if resp > 0 then
            gpuHandle msg 0 resp
            msgRelease msg
            let _ = ringTryWriteWake respRing resp
            ()
        else
            msgRelease msg

let gpuServe (v: int) (reqRing: int) (respRing: int) =
    let tag = v >>> gpuTagShift
    let msg = v &&& ((1 <<< gpuTagShift) - 1)
    if tag = 1 then gpuCliAccept msg
    elif tag = 2 then gpuInput msg
    elif tag = 3 then ()
    elif tag = 5 then gpuQuiesce msg
    elif tag = 0 then gpuServeKernel msg respRing
    else gpuServeClient (tag - 8) msg

// ============================================================================
// Kernel console as a surface (track J).  putc only appends to base.fs's
// log ring (logRingPos counts every byte ever written); nothing draws on the
// printing CPU.  The GPU proc owns the console: gpuConAdopt (at its start,
// after the bind) allocates a kernel store for the band (it can exceed a
// buf's 2 MiB) and registers it as the bottom surface.  At every wake
// (requests, or every gpuOutPeriodUs) the GPU proc tails the ring from
// gpuLogTail to logRingPos, renders the new bytes into the store with gfx's
// console renderer (drawing target temporarily switched to the store) and
// composes the damaged box.  When the ring has lapped the tail, the lost
// bytes are counted in gpuLogDrops and the tail jumps forward.
// ============================================================================

// Drawing target switch (the gfx primitives draw into gpuFb*).
let mutable gpuSavAddr : KPtr = kptrNull
let mutable gpuSavStride = 0
let mutable gpuSavW = 0
let mutable gpuSavH = 0
let mutable gpuSavDirty = 0
let mutable gpuSavX0 = 0
let mutable gpuSavY0 = 0
let mutable gpuSavX1 = 0
let mutable gpuSavY1 = 0

let gpuTargetPush (addr: KPtr) (stride: int) (w: int) (h: int) =
    gpuSavAddr <- gpuFbK ()
    gpuSavStride <- gpuFbStride
    gpuSavW <- gpuFbWidth
    gpuSavH <- gpuFbHeight
    gpuSavDirty <- gpuDirtyAny
    gpuSavX0 <- gpuDirtyX0
    gpuSavY0 <- gpuDirtyY0
    gpuSavX1 <- gpuDirtyX1
    gpuSavY1 <- gpuDirtyY1
    gpuSetFb addr
    gpuFbStride <- stride
    gpuFbWidth <- w
    gpuFbHeight <- h
    gpuDirtyAny <- 0

let gpuTargetPop () =
    gpuSetFb gpuSavAddr
    gpuFbStride <- gpuSavStride
    gpuFbWidth <- gpuSavW
    gpuFbHeight <- gpuSavH
    gpuDirtyAny <- gpuSavDirty
    gpuDirtyX0 <- gpuSavX0
    gpuDirtyY0 <- gpuSavY0
    gpuDirtyX1 <- gpuSavX1
    gpuDirtyY1 <- gpuSavY1


let gpuConDrain () =
    if gpuConSid >= 0 && gpuLogAvail () > 0 then
        gpuScreenLock ()
        let w = gpuSurfGet gpuConSid 4
        gpuTargetPush gpuConStore (w * 4) w gpuConBandH
        conDrainQueued ()
        let any = gpuDirtyAny
        let x0 = gpuDirtyX0
        let y0 = gpuDirtyY0 + gpuConBandY
        let x1 = gpuDirtyX1
        let y1 = gpuDirtyY1 + gpuConBandY
        gpuTargetPop ()
        if any = 1 then gpuSurfComposeBox x0 y0 x1 y1
        gpuSurfFlushDirty ()
        gpuScreenUnlock ()

let gpuConCopyBand (store: KPtr) (w: int) (h: int) =
    let fb = gpuFbK ()
    let mutable r = 0
    while r < h do
        gpuCopySpanK (kAdd store (r * w * 4)) (kAdd fb ((gpuConBandY + r) * gpuFbStride)) w
        gpuYieldPoint ()
        r <- r + 1

// The console becomes surface 0 (the bottom of the z order): called in
// gpuProc after the bind, before any client surface exists.  The band was
// drawn by gfx (separator, empty console); the copy seeds the store with it.
// The tail starts at what the ring still holds, so the band shows the end of
// the boot log.
// Start of the last n lines the ring still holds (only those can show).
let gpuConLastLines (n: int) =
    let head = logRingPos
    let lo = gpuMax 0 (head - (logRingSize - 1024))
    let mutable i = head - 1
    let mutable k = 0
    while i > lo && k <= n do
        if gpuLogByte (i - 1) = 10 then k <- k + 1
        if k <= n then i <- i - 1
    i

let gpuConAdoptAt (store: KPtr) (w: int) (h: int) =
    gpuConCopyBand store w h
    let sid = gpuSurfCreate 0 0 gpuConBandY w h
    if sid >= 0 then
        gpuSurfSetK sid 8 store
        gpuConStore <- store
        gpuConSid <- sid
        conY <- conY - gpuConBandY
        gpuLogTail <- gpuConLastLines conRows
    putS "[GPU-P] console is surface "
    putd sid
    putS " band=0,"
    putd gpuConBandY
    putc 44
    putd w
    putc 44
    putd h
    putS ": the GPU proc tails the log ring and draws it\n"

let gpuConAdopt () =
    if gpuConBandH > 0 && gpuConSid < 0 && int64 (gpuFbK ()) <> 0L then
        let w = gpuFbWidth
        let h = gpuConBandH
        let store = pageAllocContiguousK ((w * h * 4 + 4095) / 4096)
        if int64 store <> 0L then gpuConAdoptAt store w h

// --- GPU driver process (IPC server) ---
let gpuProc (reqRing: int) (respRing: int) =
    putS "[GPU-P] started\n"
    gpuSurfInit ()
    gpuProcPid <- getMyPid ()
    gpuWallCapture ()
    gpuConAdopt ()
    gpuInputStart ()
    gpuQuiesceStart ()
    if gpuConnRing = 0 then gpuConnRing <- ringCreate 16
    gpuState <- 1
    let mutable running = 1
    while running = 1 do
        let v = sync (gpuWaitEvt reqRing) (gpuOutPeriodUs * tscPerUs)
        gpuSliceT0 <- int64 (cpuRdtsc ())
        if v <> NOT_READY then gpuServe v reqRing respRing
        gpuOutServiceMaybe ()
        gpuCliReapAll ()
        gpuSurfPromote ()
        gpuConDrain ()
        gpuCapTick ()

// --- Client side (protocol v1, comp_proto.fs) ---
// Keep the GpuConn reachable while connected: its Lease is what tells the
// GPU proc the client is alive (dropping it disconnects at the next GC).
// Requests go on Req and get one CompReply each on Resp; events (CompEv*)
// arrive on Evt.  Bufs are handed over as M3 grants (bufGive to the GPU
// proc); the client must not touch a buf after presenting it.
type GpuConn = { Cid: int; Req: int; Resp: int; Evt: int; Lease: BufRef }

let gpuConnFail () = { Cid = -1; Req = 0; Resp = 0; Evt = 0; Lease = { BufH = 0 } }

let gpuConnSend (msg: int) =
    spinLock (gpuConnLockAddr ())
    let ok = ringTryWriteWake gpuConnRing msg
    spinUnlock (gpuConnLockAddr ())
    ok

let gpuConnect () : GpuConn =
    let mutable spins = 0
    while gpuState = 0 && spins < 1000000 do
        yield_ ()
        spins <- spins + 1
    let req = if gpuState = 1 && gpuConnRing <> 0 then ringCreate 16 else 0
    let resp = if req <> 0 then ringCreate 16 else 0
    let evt = if resp <> 0 then ringCreate 64 else 0
    let msg = if evt <> 0 then msgAlloc COMP_CONNECT_SIZE else 0
    if msg <= 0 then gpuConnFail ()
    else
    let _ = compMsgInit (msg + 8) COMP_CONNECT_HDR
    let mutable m = structAt<CompConnect> (msg + 8)
    m.Pid <- getMyPid ()
    m.Req <- int64 req
    m.Resp <- int64 resp
    m.Ev <- int64 evt
    if gpuConnSend msg <> 1 then
        msgRelease msg
        gpuConnFail ()
    else
    let r = sync (Recv resp) 0
    let ok = compMsgOk (r + 8) COMP_CONNECT_REPLY_HDR
    let mutable cr = structAt<CompConnectReply> (r + 8)
    let cid = if ok = 1 then gpuS32 cr.Cid else -1
    let lease = if ok = 1 then int cr.Lease else 0
    msgRelease r
    if cid < 0 || lease = 0 || bufTake lease = 0 then gpuConnFail ()
    else { Cid = cid; Req = req; Resp = resp; Evt = evt; Lease = bufHold lease }

// Send a request message, wait for its CompReply: Rc (-1 on any failure).
let gpuCall (c: GpuConn) (msg: int) =
    if c.Req = 0 then
        msgRelease msg
        -1
    elif ringTryWriteWake c.Req msg <> 1 then
        msgRelease msg
        -1
    else
    let r = sync (Recv c.Resp) 0
    let ok = compMsgOk (r + 8) COMP_REPLY_HDR
    let mutable p = structAt<CompReply> (r + 8)
    let rc = if ok = 1 then gpuS32 p.Rc else -1
    msgRelease r
    rc

// CompSurfCreate -> sid / -1 (flags COMP_F_*)
let gpuCCreate (c: GpuConn) (x: int) (y: int) (w: int) (h: int) (flags: int) =
    let msg = msgAlloc COMP_SURF_CREATE_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_SURF_CREATE_HDR
    let mutable m = structAt<CompSurfCreate> (msg + 8)
    m.W <- w
    m.H <- h
    m.Flags <- flags
    m.X <- x
    m.Y <- y
    gpuCall c msg

// CompSurfPresent: buf (stride w*4, whole surface damaged) is given to the
// GPU proc -> 1 shown / 0 refused (the buf is gone either way).
let gpuCPresent (c: GpuConn) (sid: int) (buf: int) =
    let msg = msgAlloc COMP_SURF_PRESENT_SIZE
    if msg <= 0 then -1
    elif bufGive buf gpuProcPid = 0 then
        msgRelease msg
        -1
    else
    let _ = compMsgInit (msg + 8) COMP_SURF_PRESENT_HDR
    let mutable m = structAt<CompSurfPresent> (msg + 8)
    m.Sid <- sid
    m.Stride <- 0
    m.Buf <- int64 buf
    m.Fence <- 0L
    m.Fmt <- COMP_FMT_XRGB8888
    m.Serial <- 0
    m.Dx <- 0
    m.Dy <- 0
    m.Dw <- 0
    m.Dh <- 0
    gpuCall c msg

let gpuCMove (c: GpuConn) (sid: int) (x: int) (y: int) =
    let msg = msgAlloc COMP_SURF_MOVE_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_SURF_MOVE_HDR
    let mutable m = structAt<CompSurfMove> (msg + 8)
    m.Sid <- sid
    m.X <- x
    m.Y <- y
    gpuCall c msg

let gpuCDestroy (c: GpuConn) (sid: int) =
    let msg = msgAlloc COMP_SURF_DESTROY_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_SURF_DESTROY_HDR
    let mutable m = structAt<CompSurfDestroy> (msg + 8)
    m.Sid <- sid
    gpuCall c msg

// Window title (the first 16 ASCII bytes of t are shown).
let gpuCTitle (c: GpuConn) (sid: int) (t: string) =
    let n = gpuMin 16 (int (strByteLen t))
    let mutable lo = 0
    let mutable hi = 0
    let mutable i = 0
    while i < n do
        let b = strByteAt t i
        if i < 8 then lo <- lo ||| (b <<< (i * 8)) else hi <- hi ||| (b <<< ((i - 8) * 8))
        i <- i + 1
    let msg = msgAlloc COMP_SURF_SET_TITLE_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_SURF_SET_TITLE_HDR
    let mutable m = structAt<CompSurfSetTitle> (msg + 8)
    m.Sid <- sid
    m.Len <- n
    m.T0 <- int64 lo
    m.T1 <- int64 hi
    m.T2 <- 0L
    m.T3 <- 0L
    m.T4 <- 0L
    gpuCall c msg

// Kernel-side code only (the recorder E spawns, self-tests): a connection
// with capabilities, granted on the control ring (CompGrant) instead of the
// connect ring.  Same reply and lease as gpuConnect.
let gpuConnectGranted (caps: int) : GpuConn =
    let mutable spins = 0
    while gpuState = 0 && spins < 1000000 do
        yield_ ()
        spins <- spins + 1
    let req = if gpuState = 1 && gpuCtlRing <> 0 then ringCreate 16 else 0
    let resp = if req <> 0 then ringCreate 16 else 0
    let evt = if resp <> 0 then ringCreate 64 else 0
    let msg = if evt <> 0 then msgAlloc COMP_GRANT_SIZE else 0
    if msg <= 0 then gpuConnFail ()
    else
    let _ = compMsgInit (msg + 8) COMP_GRANT_HDR
    let mutable m = structAt<CompGrant> (msg + 8)
    m.Pid <- getMyPid ()
    m.Caps <- caps
    m.Req <- int64 req
    m.Resp <- int64 resp
    m.Ev <- int64 evt
    let lk = int gpuCtlLockK
    spinLock lk
    let sent = ringTryWriteWake gpuCtlRing msg
    spinUnlock lk
    if sent <> 1 then
        msgRelease msg
        gpuConnFail ()
    else
    let r = sync (Recv resp) 0
    let ok = compMsgOk (r + 8) COMP_CONNECT_REPLY_HDR
    let mutable cr = structAt<CompConnectReply> (r + 8)
    let cid = if ok = 1 then gpuS32 cr.Cid else -1
    let lease = if ok = 1 then int cr.Lease else 0
    msgRelease r
    if cid < 0 || lease = 0 || bufTake lease = 0 then gpuConnFail ()
    else { Cid = cid; Req = req; Resp = resp; Evt = evt; Lease = bufHold lease }

// CompCaptureStart of the whole screen -> cap id (< 0: refused, see above)
let gpuCCapStart (c: GpuConn) (fps: int) (depth: int) =
    let msg = msgAlloc COMP_CAPTURE_START_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_CAPTURE_START_HDR
    let mutable m = structAt<CompCaptureStart> (msg + 8)
    m.Out <- 0
    m.FpsCap <- fps
    m.X <- 0
    m.Y <- 0
    m.W <- 0
    m.H <- 0
    m.Fmt <- COMP_FMT_XRGB8888
    m.Depth <- depth
    gpuCall c msg

let gpuCCapStop (c: GpuConn) (cap: int) =
    let msg = msgAlloc COMP_CAPTURE_STOP_SIZE
    if msg <= 0 then -1
    else
    let _ = compMsgInit (msg + 8) COMP_CAPTURE_STOP_HDR
    let mutable m = structAt<CompCaptureStop> (msg + 8)
    m.Cap <- cap
    gpuCall c msg

// Console command "brightness [0-100]" (line = chars, len = count), for
// xhci.fs conExec: returns 1 when the line was this command.
let gpuConWordIs (line: int[]) (len: int) (w: string) =
    let n = int (strByteLen w)
    let mutable same = if len = n || (len > n && line.[n] = 32) then 1 else 0
    let mutable i = 0
    while same = 1 && i < n do
        if strByteAt w i <> line.[i] then same <- 0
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
    let c = gpuConnect ()
    let msg = if c.Cid < 0 then 0 else msgAlloc 32
    if msg > 0 then
        msgWriteI32 msg 0 GPU_SET_BRIGHTNESS
        msgWriteI32 msg 4 v
    let rc = if msg > 0 then gpuCall c msg else 0
    if rc = 1 then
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
