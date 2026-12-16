[<AutoOpen>]
module GpuComp

// ============================================================================
// Compositor (track J).  Client surfaces are bufs (ipc.fs).  A client draws
// into a buf and hands one reference to the GPU proc with GPU_SURF_PRESENT
// (a hand-off: the client does not release it).  The GPU proc composes every
// surface -- slot order is z order, back to front -- over the desktop colour
// into the draw buffer and presents the damaged box (a flip on Intel).  It
// keeps each surface's current buf until the next present replaces it or
// the surface is destroyed, so moves and overlaps recompose without the
// client; the replaced buf is released right after the compose that stops
// showing it.  Screen work runs under the GPU proc's screen lock (state
// buf +2056); only the GPU proc draws.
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
let mutable gpuSurfTab = 0          // state buf: +0 gpuSurfMax slots x 16 i64 (used buf x y w h stride owner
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
let mutable gpuOutSvcT = 0
let mutable gpuOutSvcRuns = 0
let gpuOutServiceMaybe () =
    let now = cpuRdtsc ()
    if now - gpuOutSvcT >= gpuOutPeriodUs * tscPerUs then
        gpuOutSvcT <- now
        gpuOutSvcRuns <- gpuOutSvcRuns + 1
        if gpuBackend = 2 && mdCoreUp = 1 then mdHpdService ()
let mutable gpuSurfReleased = 0

let gpuSurfF (sid: int) (f: int) = gpuSurfTab + sid * 128 + f * 8
let gpuSurfGet (sid: int) (f: int) = ptrRead64 (gpuSurfF sid f)
let gpuSurfSet (sid: int) (f: int) (v: int) = ptrWrite64 (gpuSurfF sid f) v

let gpuSurfInit () =
    if gpuSurfTab = 0 then
        let h = bufAlloc 4096
        if h <> 0 then
            bufFill h 0 4096 0
            gpuSurfTab <- bufAddr h

// Screen work happens only in the GPU proc once it runs (the console is a
// surface then, see gpuConAdopt); the lock guards against anything else.
let gpuScreenLock () = spinLock (gpuSurfTab + 2056)
let gpuScreenUnlock () = spinUnlock (gpuSurfTab + 2056)

// Pixels of a surface: its buf, or raw kernel memory (the console store).
let gpuSurfPix (s: int) =
    let b = gpuSurfGet s 1
    if b <> 0 then bufAddr b else gpuSurfGet s 8

let gpuSurfBlitBox (s: int) (bx0: int) (by0: int) (bx1: int) (by1: int) =
    if gpuSurfGet s 0 = 1 && gpuSurfPix s <> 0 then
        let x = gpuSurfGet s 2
        let y = gpuSurfGet s 3
        let ix0 = gpuMax bx0 x
        let iy0 = gpuMax by0 y
        let ix1 = gpuMin bx1 (x + gpuSurfGet s 4)
        let iy1 = gpuMin by1 (y + gpuSurfGet s 5)
        if ix1 > ix0 && iy1 > iy0 then
            let _ = gpuBlit (gpuSurfPix s) (ix0 - x) (iy0 - y) ix0 iy0 (ix1 - ix0) (iy1 - iy0) (gpuSurfGet s 6)
            ()

// ----------------------------------------------------------------------------
// Window manager state (C1).  Surface fields 12 flags (GPU_DECOR_*), 13 z
// (stacking key, larger = nearer; set at create and raise), 14/15 title (16
// ASCII bytes, little endian).  A decorated surface gets a 1-pixel border and
// a title bar of gpuTitleH rows above its content; x/y/w/h stay the content
// rect, the frame is what composes, hit-tests and damages.
// ----------------------------------------------------------------------------
let GPU_DECOR_ON = 1
let mutable gpuConStore = 0          // the console surface (see gpuConAdopt)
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
            let row = gpuFbAddr + py * gpuFbStride
            let mutable i = 0
            while i < 8 do
                let px = x + i
                if ((bits >>> (7 - i)) &&& 1) = 1 && px >= bx0 && px < bx1 then ptrWrite32 (row + px * 4) fg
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
    let row = gpuFbAddr + (gpuPtrY + r) * gpuFbStride
    let mutable i = 0
    while i < gpuCurW do
        let px = gpuPtrX + i
        if px >= bx0 && px < bx1 && px < gpuFbWidth then
            if ((bm >>> i) &&& 1) = 1 then ptrWrite32 (row + px * 4) 0
            elif ((wm >>> i) &&& 1) = 1 then ptrWrite32 (row + px * 4) 0xFFFFFF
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
let mutable gpuWallStore = 0
let mutable gpuWallStride = 0

let gpuWallCapture () =
    if gpuWallStore = 0 && gpuFbAddr <> 0 then
        let stride = gpuFbWidth * 4
        let st = pageAllocContiguous ((stride * gpuFbHeight + 4095) / 4096)
        if st <> 0 then
            let mutable r = 0
            while r < gpuFbHeight do
                gpuCopySpan (st + r * stride) (gpuFbAddr + r * gpuFbStride) gpuFbWidth
                gpuYieldPoint ()
                r <- r + 1
            gpuWallStride <- stride
            gpuWallStore <- st

let gpuWallBox (x0: int) (y0: int) (x1: int) (y1: int) =
    if gpuWallStore <> 0 then
        let _ = gpuBlit gpuWallStore x0 y0 x0 y0 (x1 - x0) (y1 - y0) gpuWallStride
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

let gpuSurfFlushDirty () =
    if gpuDirtyAny = 1 then
        let x = gpuDirtyX0
        let y = gpuDirtyY0
        let _ = gpuFlush x y (gpuDirtyX1 - x) (gpuDirtyY1 - y)
        ()

let gpuSurfOk (sid: int) = if gpuSurfTab <> 0 && sid >= 0 && sid < gpuSurfMax && gpuSurfGet sid 0 = 1 then 1 else 0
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
        gpuSurfSet sid 7 owner
        gpuSurfSet sid 8 0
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
    while s < gpuSurfMax && gpuSurfTab <> 0 do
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
// read): for the panic screen, which must not follow gpuFbAddr while the GPU
// proc has the drawing target switched to an off-screen store.
let mutable gpuScanAddr = 0
let mutable gpuScanStride = 0
let mutable gpuScanW = 0
let mutable gpuScanH = 0
let gpuCliMax = 8
let gpuTagShift = 40                // sync value tag: 0 kernel ring, 1 connect, 2 input, 3 wake, 5 quiesce, 8 + c client c
let mutable gpuProcPid = 0
let mutable gpuConnRing = 0
let mutable gpuCliConnects = 0
let mutable gpuCliReaped = 0

let gpuCliF (c: int) (f: int) = gpuSurfTab + 1024 + c * 64 + f * 8  // used req resp lease pid evt
let gpuCliGet (c: int) (f: int) = ptrRead64 (gpuCliF c f)
let gpuCliSet (c: int) (f: int) (v: int) = ptrWrite64 (gpuCliF c f) v
let gpuConnLockAddr () = gpuSurfTab + 2048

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

let gpuCliAdd (c: int) (req: int) (resp: int) (lease: int) (pid: int) (evt: int) =
    gpuCliSet c 5 evt
    gpuCliSet c 1 req
    gpuCliSet c 2 resp
    gpuCliSet c 3 lease
    gpuCliSet c 4 pid
    gpuCliSet c 0 1
    bufRetain lease                 // the client's reference, handed over in the reply
    gpuCliConnects <- gpuCliConnects + 1
    gpuCliLog c pid "connected"

let gpuCliAccept (msg: int) =
    let pid = msgReadI32 msg 4
    let req = msgReadI64 msg 8
    let resp = msgReadI64 msg 16
    let evt = msgReadI64 msg 24
    msgRelease msg
    let c = gpuCliFree ()
    let lease = if c >= 0 then bufAlloc 64 else 0
    if lease <> 0 then gpuCliAdd c req resp lease pid evt
    let r = msgAlloc 32
    if r > 0 then
        msgWriteI32 r 0 (if lease <> 0 then c else -1)
        msgWriteI32 r 4 lease
        let _ = ringTryWriteWake resp r
        ()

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
    while c < gpuCliMax && gpuSurfTab <> 0 do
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
// Event messages to clients (32 bytes, i32): [kind][sid][a][b]
//   GPU_EV_KEY     sid usage down
//   GPU_EV_BUTTON  sid (x | y << 16, surface-local) (button | down << 8)
//   GPU_EV_FOCUS   sid 1/0
// Requests: GPU_SURF_DECOR sid flags -> 1/0; GPU_SURF_TITLE sid, 16 ASCII
// bytes as two i64 at +8/+16 -> 1/0.
// ============================================================================
let GPU_SURF_DECOR = 18
let GPU_SURF_TITLE = 19
let GPU_EV_KEY = 0x0443
let GPU_EV_BUTTON = 0x0445
let GPU_EV_FOCUS = 0x0442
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

// Event to the client owning sid (dropped when its ring is full).
let gpuSendEv (sid: int) (kind: int) (a: int) (b: int) =
    let owner = gpuSurfGet sid 7
    let evt = if owner > 0 then gpuCliGet (owner - 1) 5 else 0
    if evt <> 0 then
        let m = msgAlloc 32
        if m > 0 then
            msgWriteI32 m 0 kind
            msgWriteI32 m 4 sid
            msgWriteI32 m 8 a
            msgWriteI32 m 12 b
            if ringTryWriteWake evt m <> 1 then msgRelease m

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
            gpuSendEv old GPU_EV_FOCUS 0 0
        if sid >= 0 then
            gpuSurfComposeSlot sid
            gpuSendEv sid GPU_EV_FOCUS 1 0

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
        let lx = gpuPtrX - gpuSurfGet s 2
        let ly = gpuPtrY - gpuSurfGet s 3
        gpuSendEv s GPU_EV_BUTTON (lx ||| (ly <<< 16)) (button ||| (down <<< 8))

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
    if gpuFocusSid >= 0 then gpuSendEv gpuFocusSid GPU_EV_KEY (inputCode w0) v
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
        msgWriteI32 resp 16 gpuFbAddr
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
    elif reqOp = GPU_SURF_DECOR then
        msgWriteI32 resp 0 (gpuSurfDecor owner (msgReadI32 msg 4) (msgReadI32 msg 8))
    elif reqOp = GPU_SURF_TITLE then
        msgWriteI32 resp 0 (gpuSurfTitle owner (msgReadI32 msg 4) (msgReadI64 msg 8) (msgReadI64 msg 16))
    elif reqOp = GPU_SET_BRIGHTNESS then
        msgWriteI32 resp 0 (gpuSetBrightness (msgReadI32 msg 4))
    else
        msgWriteI32 resp 0 0  // unknown op

// ============================================================================
// Screen capture (track E, compositor protocol rows 0x0409 / 0x040A / 0x0448 /
// 0x0449).  A client asks CompCaptureStart on its request ring; the GPU proc
// then copies the composed scanout every 1/FpsCap s into a buf from a small
// pool (BGRA, or NV12 converted here: what a GPU CSC kernel does on Intel)
// and sends CompEvCaptureFrame (one buf reference handed over, read-only by
// convention) on that client's event ring.  A frame is dropped (counted) when
// no pool buf is free or the client's ring is full: the GPU proc never
// blocks on a client.  State lives in a page (no proc-heap pointers kept).
// Demo gate: any connected client may capture (CompGrant / caps come with
// the C1 protocol conversion).
// ============================================================================
let GPU_CAP_FMT_NV12 = 3
let mutable gpuCapPage = 0
let GCP_ON = 0
let GCP_CLI = 8
let GCP_W = 16
let GCP_H = 24
let GCP_FPS = 32
let GCP_DEPTH = 40
let GCP_FMT = 48
let GCP_SCALE = 56
let GCP_T0 = 64
let GCP_SEQ = 72
let GCP_DROP = 80
let GCP_DROPT = 88
let GCP_SENT = 96
let GCP_POOL = 128    // up to 4 buf handles
let gcpG (o: int) = ptrRead64 (gpuCapPage + o)
let gcpS (o: int) (v: int) = ptrWrite64 (gpuCapPage + o) v

let gpuCapReply (c: int) (rc: int) =
    let r = msgAlloc COMP_REPLY_SIZE
    if r > 0 then
        let p = compMsgInit (msgPayload r) COMP_REPLY_HDR
        let mutable m = structAt<CompReply> p
        m.Rc <- rc
        m.Pad <- 0
        if ringTryWriteWake (gpuCliGet c 2) r = 0 then msgRelease r

let gpuCapPoolFree () =
    let mutable i = 0
    while i < 4 do
        let b = gcpG (GCP_POOL + i * 8)
        if b <> 0 then bufRelease b
        gcpS (GCP_POOL + i * 8) 0
        i <- i + 1

let gpuCapEnd (reason: int) =
    if gpuCapPage <> 0 && gcpG GCP_ON = 1 then
        gcpS GCP_ON 0
        let c = gcpG GCP_CLI
        let evt = gpuCliGet c 5
        let r = msgAlloc COMP_EV_CAPTURE_END_SIZE
        if r > 0 then
            let p = compMsgInit (msgPayload r) COMP_EV_CAPTURE_END_HDR
            let mutable m = structAt<CompEvCaptureEnd> p
            m.Cap <- 0
            m.Reason <- reason
            m.Frames <- gcpG GCP_SENT
            m.Dropped <- gcpG GCP_DROPT
            if evt = 0 || ringTryWriteWake evt r = 0 then msgRelease r
        gpuCapPoolFree ()
        putS "[CAP] end frames="
        putd (gcpG GCP_SENT)
        putS " dropped="
        putd (gcpG GCP_DROPT)
        nl ()

let gpuCapStart (c: int) (msg: int) =
    if gpuCapPage = 0 then
        gpuCapPage <- pageAlloc ()
        memzero gpuCapPage 4096
    let mutable q = structAt<CompCaptureStart> (msgPayload msg)
    let w = q.W
    let h = q.H
    let fps = q.FpsCap
    let depth = q.Depth
    let fmt = q.Fmt
    let scale = if w = gpuScanW && h = gpuScanH then 1 elif w * 2 = gpuScanW && h * 2 = gpuScanH then 2 else 0
    let bytes = if fmt = GPU_CAP_FMT_NV12 then w * h * 3 / 2 else w * h * 4
    if gcpG GCP_ON = 1 then gpuCapReply c (-3)
    elif scale = 0 || gpuScanAddr = 0 || fps < 1 || fps > 60 || depth < 2 || depth > 4 || (w &&& 1) <> 0 || (h &&& 1) <> 0
         || (fmt <> COMP_FMT_ARGB8888PM && fmt <> COMP_FMT_XRGB8888 && fmt <> GPU_CAP_FMT_NV12)
         || (fmt = GPU_CAP_FMT_NV12 && scale <> 1) then gpuCapReply c (-1)
    elif bytes > 2097152 then gpuCapReply c (-4)
    else
        let mutable ok = 1
        let mutable i = 0
        while i < depth do
            let b = bufAlloc bytes
            if b = 0 then ok <- 0 else bufSetLen b bytes
            gcpS (GCP_POOL + i * 8) b
            i <- i + 1
        if ok = 0 then
            gpuCapPoolFree ()
            gpuCapReply c (-4)
        else
            gcpS GCP_CLI c
            gcpS GCP_W w
            gcpS GCP_H h
            gcpS GCP_FPS fps
            gcpS GCP_DEPTH depth
            gcpS GCP_FMT fmt
            gcpS GCP_SCALE scale
            gcpS GCP_T0 (cpuRdtsc ())
            gcpS GCP_SEQ 0
            gcpS GCP_DROP 0
            gcpS GCP_DROPT 0
            gcpS GCP_SENT 0
            gcpS GCP_ON 1
            putS "[CAP] start "
            putd w
            putc 120
            putd h
            putS " fmt="
            putd fmt
            putS " fps="
            putd fps
            nl ()
            gpuCapReply c 0

let gpuCapFreeBuf () =
    let mutable r = 0
    let mutable i = 0
    while i < gcpG GCP_DEPTH && r = 0 do
        let b = gcpG (GCP_POOL + i * 8)
        if b <> 0 && bufRefs b = 1 then r <- b
        i <- i + 1
    r

// 2:1 box downscale of the scanout into BGRA at dst
let gpuCapHalf (dst: int) (w: int) (h: int) =
    let mutable y = 0
    while y < h do
        let s0 = gpuScanAddr + (2 * y) * gpuScanStride
        let s1 = s0 + gpuScanStride
        let d = dst + y * w * 4
        let mutable x = 0
        while x < w do
            let a = ptrRead32 (s0 + x * 8)
            let b = ptrRead32 (s0 + x * 8 + 4)
            let c = ptrRead32 (s1 + x * 8)
            let e = ptrRead32 (s1 + x * 8 + 4)
            let bl = ((a &&& 255) + (b &&& 255) + (c &&& 255) + (e &&& 255) + 2) >>> 2
            let gr = (((a >>> 8) &&& 255) + ((b >>> 8) &&& 255) + ((c >>> 8) &&& 255) + ((e >>> 8) &&& 255) + 2) >>> 2
            let rd = (((a >>> 16) &&& 255) + ((b >>> 16) &&& 255) + ((c >>> 16) &&& 255) + ((e >>> 16) &&& 255) + 2) >>> 2
            ptrWrite32 (d + x * 4) (bl ||| (gr <<< 8) ||| (rd <<< 16) ||| (255 <<< 24))
            x <- x + 1
        y <- y + 1

let gpuCapFrame (seq: int) =
    let w = gcpG GCP_W
    let h = gcpG GCP_H
    let fmt = gcpG GCP_FMT
    let b = gpuCapFreeBuf ()
    let c = gcpG GCP_CLI
    let evt = gpuCliGet c 5
    if b = 0 || evt = 0 then
        gcpS GCP_DROP (gcpG GCP_DROP + 1)
        gcpS GCP_DROPT (gcpG GCP_DROPT + 1)
    else
        let d = bufAddr b
        let tc0 = cpuRdtsc ()
        if fmt = GPU_CAP_FMT_NV12 then bgraToNv12 gpuScanAddr gpuScanStride d (d + w * h) w w h
        elif gcpG GCP_SCALE = 2 then gpuCapHalf d w h
        else
            let mutable y = 0
            while y < h do
                memCopy (d + y * w * 4) (gpuScanAddr + y * gpuScanStride) (w * 4)
                y <- y + 1
        if seq % 10 = 0 then
            putS "[CAPT] seq="
            putd seq
            putS " copy_us="
            putd ((cpuRdtsc () - tc0) / tscPerUs)
            putS " slice_us="
            putd ((cpuRdtsc () - gpuSliceT0) / tscPerUs)
            nl ()
        let r = msgAlloc COMP_EV_CAPTURE_FRAME_SIZE
        if r > 0 then
            bufRetain b
            let p = compMsgInit (msgPayload r) COMP_EV_CAPTURE_FRAME_HDR
            let mutable m = structAt<CompEvCaptureFrame> p
            m.Cap <- 0
            m.Seq <- seq
            m.Buf <- int64 (b)
            m.Tsc <- int64 (cpuRdtsc ())
            m.PtsUs <- int64 (seq * (1000000 / gcpG GCP_FPS))
            m.W <- w
            m.H <- h
            m.Stride <- (if fmt = GPU_CAP_FMT_NV12 then w else w * 4)
            m.Fmt <- fmt
            m.Dx <- 0
            m.Dy <- 0
            m.Dw <- w
            m.Dh <- h
            m.Dropped <- gcpG GCP_DROP
            m.Flags <- (if gcpG GCP_SENT = 0 then 1 else 0)
            if ringTryWriteWake evt r = 1 then
                gcpS GCP_DROP 0
                gcpS GCP_SENT (gcpG GCP_SENT + 1)
            else
                bufRelease b
                msgRelease r
                gcpS GCP_DROP (gcpG GCP_DROP + 1)
                gcpS GCP_DROPT (gcpG GCP_DROPT + 1)

// From the GPU proc loop: emit the frame that is due (frames missed while the
// proc was busy count as dropped; PTS = frame index / FpsCap).
let gpuCapTick () =
    if gpuCapPage <> 0 && gcpG GCP_ON = 1 then
        let c = gcpG GCP_CLI
        if gpuCliGet c 0 = 0 then gpuCapEnd 1
        else
            let per = 1000000 / gcpG GCP_FPS * tscPerUs
            let now = cpuRdtsc ()
            let seq = gcpG GCP_SEQ
            let due = gcpG GCP_T0 + seq * per
            if now >= due then
                let cur = (now - gcpG GCP_T0) / per
                if cur > seq then
                    gcpS GCP_DROP (gcpG GCP_DROP + cur - seq)
                    gcpS GCP_DROPT (gcpG GCP_DROPT + cur - seq)
                gpuCapFrame cur
                gcpS GCP_SEQ (cur + 1)

// typed capture requests on a client ring; 1 = handled
let gpuCapReq (c: int) (msg: int) =
    let p = msgPayload msg
    if compMsgOk p COMP_CAPTURE_START_HDR = 1 then
        gpuCapStart c msg
        msgRelease msg
        1
    elif compMsgOk p COMP_CAPTURE_STOP_HDR = 1 then
        let on = if gpuCapPage <> 0 && gcpG GCP_ON = 1 && gcpG GCP_CLI = c then 1 else 0
        if on = 1 then gpuCapEnd 0
        gpuCapReply c on
        msgRelease msg
        1
    else 0

let gpuServe (v: int) (reqRing: int) (respRing: int) =
    let tag = v >>> gpuTagShift
    let msg = v &&& ((1 <<< gpuTagShift) - 1)
    if tag = 1 then gpuCliAccept msg
    elif tag = 2 then gpuInput msg
    elif tag = 3 then ()
    elif tag = 5 then gpuQuiesce msg
    else
    let c = tag - 8
    if tag >= 8 && gpuCapReq c msg = 1 then ()
    else
    let replyRing = if tag = 0 then respRing else gpuCliGet c 2
    let owner = if tag = 0 then 0 else c + 1
    let resp = msgAlloc 32
    if resp > 0 then
        gpuHandle msg owner resp
        msgRelease msg
        let _ = ringTryWriteWake replyRing resp
        ()
    else
        msgRelease msg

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
let mutable gpuSavAddr = 0
let mutable gpuSavStride = 0
let mutable gpuSavW = 0
let mutable gpuSavH = 0
let mutable gpuSavDirty = 0
let mutable gpuSavX0 = 0
let mutable gpuSavY0 = 0
let mutable gpuSavX1 = 0
let mutable gpuSavY1 = 0

let gpuTargetPush (addr: int) (stride: int) (w: int) (h: int) =
    gpuSavAddr <- gpuFbAddr
    gpuSavStride <- gpuFbStride
    gpuSavW <- gpuFbWidth
    gpuSavH <- gpuFbHeight
    gpuSavDirty <- gpuDirtyAny
    gpuSavX0 <- gpuDirtyX0
    gpuSavY0 <- gpuDirtyY0
    gpuSavX1 <- gpuDirtyX1
    gpuSavY1 <- gpuDirtyY1
    gpuFbAddr <- addr
    gpuFbStride <- stride
    gpuFbWidth <- w
    gpuFbHeight <- h
    gpuDirtyAny <- 0

let gpuTargetPop () =
    gpuFbAddr <- gpuSavAddr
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

let gpuConCopyBand (store: int) (w: int) (h: int) =
    let mutable r = 0
    while r < h do
        gpuCopySpan (store + r * w * 4) (gpuFbAddr + (gpuConBandY + r) * gpuFbStride) w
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

let gpuConAdoptAt (store: int) (w: int) (h: int) =
    gpuConCopyBand store w h
    let sid = gpuSurfCreate 0 0 gpuConBandY w h
    if sid >= 0 then
        gpuSurfSet sid 8 store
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
    if gpuConBandH > 0 && gpuConSid < 0 && gpuFbAddr <> 0 then
        let w = gpuFbWidth
        let h = gpuConBandH
        let store = pageAllocContiguous ((w * h * 4 + 4095) / 4096)
        if store <> 0 then gpuConAdoptAt store w h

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
        let tw0 = cpuRdtsc ()
        let v = sync (gpuWaitEvt reqRing) (gpuOutPeriodUs * tscPerUs)
        gpuSliceT0 <- cpuRdtsc ()
        let wus = (gpuSliceT0 - tw0) / tscPerUs
        if wus > 200000 then
            putS "[CAPT] gpu wait_us="
            putd wus
            nl ()
        if v <> NOT_READY then gpuServe v reqRing respRing
        gpuOutServiceMaybe ()
        gpuCliReapAll ()
        gpuSurfPromote ()
        gpuConDrain ()
        gpuCapTick ()

// --- Client side ---
// Keep the GpuConn reachable while connected: its Lease is what tells the
// GPU proc the client is alive (dropping it disconnects at the next GC).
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
    let msg = if evt <> 0 then msgAlloc 32 else 0
    if msg <= 0 then gpuConnFail ()
    else
    msgWriteI32 msg 0 GPU_CONNECT
    msgWriteI32 msg 4 (getMyPid ())
    msgWriteI64 msg 8 req
    msgWriteI64 msg 16 resp
    msgWriteI64 msg 24 evt
    if gpuConnSend msg <> 1 then
        msgRelease msg
        gpuConnFail ()
    else
    let r = sync (Recv resp) 0
    let cid = msgReadI32 r 0
    let lease = msgReadI32 r 4
    msgRelease r
    if lease = 0 then gpuConnFail ()
    else { Cid = cid; Req = req; Resp = resp; Evt = evt; Lease = bufHold lease }

let gpuReq (c: GpuConn) (op: int) (a: int) (b: int) (cc: int) (d: int) =
    let msg = msgAlloc 32
    if msg <= 0 || c.Req = 0 then -1
    else
    msgWriteI32 msg 0 op
    msgWriteI32 msg 4 a
    msgWriteI32 msg 8 b
    msgWriteI32 msg 12 cc
    msgWriteI32 msg 16 d
    if ringTryWriteWake c.Req msg <> 1 then
        msgRelease msg
        -1
    else
    let resp = sync (Recv c.Resp) 0
    let rc = msgReadI32 resp 0
    msgRelease resp
    rc

// Window title (up to 16 ASCII bytes of s).
let gpuReqTitle (c: GpuConn) (sid: int) (t: string) =
    let n = gpuMin 16 (gfxStrLen t)
    let mutable lo = 0
    let mutable hi = 0
    let mutable i = 0
    while i < n do
        let b = gfxStrByte t i
        if i < 8 then lo <- lo ||| (b <<< (i * 8)) else hi <- hi ||| (b <<< ((i - 8) * 8))
        i <- i + 1
    let msg = msgAlloc 32
    if msg <= 0 || c.Req = 0 then -1
    else
    msgWriteI32 msg 0 GPU_SURF_TITLE
    msgWriteI32 msg 4 sid
    msgWriteI64 msg 8 lo
    msgWriteI64 msg 16 hi
    if ringTryWriteWake c.Req msg <> 1 then
        msgRelease msg
        -1
    else
    let resp = sync (Recv c.Resp) 0
    let rc = msgReadI32 resp 0
    msgRelease resp
    rc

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
    let c = gpuConnect ()
    let rc = if c.Cid < 0 then 0 else gpuReq c GPU_SET_BRIGHTNESS v 0 0 0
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
