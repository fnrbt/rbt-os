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
let gpuSurfGet (sid: int) (f: int) = int (kRd64 gpuSurfTab ((sid * 128 + f * 8) * 1<bytes>))
let gpuSurfSet (sid: int) (f: int) (v: int) = kWr64 gpuSurfTab ((sid * 128 + f * 8) * 1<bytes>) (int64 v)
let gpuSurfGetK (sid: int) (f: int) : KPtr = kRdPtr gpuSurfTab ((sid * 128 + f * 8) * 1<bytes>)
let gpuSurfSetK (sid: int) (f: int) (k: KPtr) = kWrPtr gpuSurfTab ((sid * 128 + f * 8) * 1<bytes>) k

let gpuSurfInit () =
    if gpuTabOk () = 0 then
        let h = bufAlloc 4096
        if h <> 0 then
            bufFill h 0 4096 0
            gpuSurfTab <- bufAddrK (bufH h)

// Screen work happens only in the GPU proc once it runs (the console is a
// surface then, see gpuConAdopt); the lock guards against anything else.
let gpuScreenLock () = spinLock (int (kAdd gpuSurfTab 2056<bytes>))
let gpuScreenUnlock () = spinUnlock (int (kAdd gpuSurfTab 2056<bytes>))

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

// Recompose a screen box: desktop colour, then every surface back to front.
let gpuSurfComposeBox (x0: int) (y0: int) (x1: int) (y1: int) =
    let cx0 = gpuClamp x0 0 gpuFbWidth
    let cy0 = gpuClamp y0 0 gpuFbHeight
    let cx1 = gpuClamp x1 0 gpuFbWidth
    let cy1 = gpuClamp y1 0 gpuFbHeight
    if cx1 > cx0 && cy1 > cy0 then
        let _ = gpuFillRect cx0 cy0 (cx1 - cx0) (cy1 - cy0) gpuSurfBg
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
    let ox = gpuSurfGet sid 2
    let oy = gpuSurfGet sid 3
    gpuSurfSet sid 2 nx
    gpuSurfSet sid 3 ny
    gpuSurfComposeBox ox oy (ox + gpuSurfGet sid 4) (oy + gpuSurfGet sid 5)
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
    gpuScreenLock ()
    gpuSurfSet sid 0 0
    gpuSurfSet sid 1 0
    gpuSurfComposeSlot sid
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
let gpuTagShift = 40                // sync value tag: 0 kernel ring, 1 connect, 3 wake, 4 + c client c
let mutable gpuProcPid = 0
let mutable gpuConnRing = 0
let mutable gpuCliConnects = 0
let mutable gpuCliReaped = 0

// Client slots (+1024, 8 x 64 bytes): used req resp lease pid
let gpuCliGet (c: int) (f: int) = int (kRd64 gpuSurfTab ((1024 + c * 64 + f * 8) * 1<bytes>))
let gpuCliSet (c: int) (f: int) (v: int) = kWr64 gpuSurfTab ((1024 + c * 64 + f * 8) * 1<bytes>) (int64 v)
let gpuConnLockAddr () = int (kAdd gpuSurfTab 2048<bytes>)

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

let gpuCliAdd (c: int) (req: int) (resp: int) (lease: int) (pid: int) =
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
    msgRelease msg
    let c = gpuCliFree ()
    let lease = if c >= 0 then bufAlloc 64 else 0
    if lease <> 0 then gpuCliAdd c req resp lease pid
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
    bufRelease (gpuCliGet c 3)
    gpuCliSet c 0 0
    gpuCliReaped <- gpuCliReaped + 1
    gpuCliLog c (gpuCliGet c 4) "gone: surfaces destroyed, bufs released"

let gpuCliReapAll () =
    let mutable c = 0
    while c < gpuCliMax && gpuTabOk () = 1 do
        if gpuCliGet c 0 = 1 && bufRefs (gpuCliGet c 3) <= 1 then gpuCliDrop c
        c <- c + 1

let rec gpuEvtClients (c: int) (acc: Event) : Event =
    if c >= gpuCliMax then acc
    elif gpuCliGet c 0 = 1 then
        let tag = (c + 4) <<< gpuTagShift
        gpuEvtClients (c + 1) (Choose(Wrap(Recv (gpuCliGet c 1), fun m -> m ||| tag), acc))
    else gpuEvtClients (c + 1) acc

// Wake flag (+2072: [flag:i32][waiter state addr:i32], the WaitFlag
// protocol): an ISR sets the flag and moves the waiter SLEEPING -> READY with
// lock cmpxchg; procs call gpuKick.  The GPU proc then re-checks fences.
let gpuWakeFlagK () = kAdd gpuSurfTab 2072<bytes>
let gpuWakeFlagAddr () = int (gpuWakeFlagK ())

let gpuKick () =
    if gpuTabOk () = 1 then
        let f = gpuWakeFlagK ()
        kWr32 f 0<bytes> 1
        let st = kptrOf (int64 (kRd32 f 4<bytes>) &&& 0xFFFFFFFFL)   // waiter's proc state slot (WaitFlag: 32-bit)
        if int64 st <> 0L then
            spinLock schedLock
            if kRd64 st 0<bytes> = int64 PROC_SLEEPING then kWr64 st 0<bytes> (int64 PROC_READY)
            spinUnlock schedLock

let gpuWaitEvt (reqRing: int) =
    let base0 = Choose(Recv reqRing, Wrap(Recv gpuConnRing, fun m -> m ||| (1 <<< gpuTagShift)))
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

let gpuServe (v: int) (reqRing: int) (respRing: int) =
    let tag = v >>> gpuTagShift
    let msg = v &&& ((1 <<< gpuTagShift) - 1)
    if tag = 1 then gpuCliAccept msg
    elif tag = 3 then ()
    else
    let c = tag - 4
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
let mutable gpuConStore : KPtr = kptrNull
let mutable gpuConSid = -1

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
        gpuCopySpanK (kAdd store ((r * w * 4) * 1<bytes>)) (kAdd fb (((gpuConBandY + r) * gpuFbStride) * 1<bytes>)) w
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
    gpuConAdopt ()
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

// --- Client side ---
// Keep the GpuConn reachable while connected: its Lease is what tells the
// GPU proc the client is alive (dropping it disconnects at the next GC).
type GpuConn = { Cid: int; Req: int; Resp: int; Lease: BufRef }

let gpuConnFail () = { Cid = -1; Req = 0; Resp = 0; Lease = { BufH = 0 } }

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
    let msg = if resp <> 0 then msgAlloc 32 else 0
    if msg <= 0 then gpuConnFail ()
    else
    msgWriteI32 msg 0 GPU_CONNECT
    msgWriteI32 msg 4 (getMyPid ())
    msgWriteI64 msg 8 req
    msgWriteI64 msg 16 resp
    if gpuConnSend msg <> 1 then
        msgRelease msg
        gpuConnFail ()
    else
    let r = sync (Recv resp) 0
    let cid = msgReadI32 r 0
    let lease = msgReadI32 r 4
    msgRelease r
    if lease = 0 then gpuConnFail ()
    else { Cid = cid; Req = req; Resp = resp; Lease = bufHold lease }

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
