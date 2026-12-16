[<AutoOpen>]
module CapStub

// ============================================================================
// Capture source stub (track E): the compositor side of J's capture protocol
// (comp_proto.fs: CompGrant / CompCaptureStart / CompCaptureStop /
// CompEvCaptureFrame / CompEvCaptureEnd), driven by a scripted scene instead
// of composed output.  It stands in for the GPU proc until J's C1 implements
// capture, and stays as the deterministic source for the record test: the
// host renders the same scene (harness/h264/scene.py) as the golden frames.
//
// One proc; its control ring is given only to the launcher (CompGrant is
// accepted there and nowhere else).  Frames are BGRA premultiplied
// (COMP_FMT_ARGB8888PM, alpha 255), full region per buf, pool of Depth bufs;
// a buf is reused only when the client released it (bufRefs = 1).
// Scripted timing: frame f has PtsUs = f * 1e6 / FpsCap and shows scene
// frame f, so the recording is reproducible.  Wall-clock pacing follows the
// TSC; when the client is behind, frames are dropped and counted.
// int32-clean (os/addr.fs): pixels / state page are KPtr, TSC and PTS
// int64; handles stay int until M6.
// ============================================================================

// --- scene (keep in sync with harness/h264/scene.py) -----------------------
let capSceneBg (x: int) (y: int) (w: int) (h: int) =
    let r = 30 + (x * 60) / w
    let g = 40 + (y * 80) / h
    (255 <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| 120

let capSceneWin (x: int) (y: int) =
    if y < 10 then 0xFF3050C0
    elif (x / 4 + y / 6) % 5 = 0 then 0xFF202020
    else 0xFFF0F0F0

let capSceneText (x: int) (sy: int) =
    if (x * 7 + sy * 13 + (x / 6) * (sy / 9) * 3) % 11 < 3 then 0xFF000000 else 0xFFFFFFFF

// render scene frame f (w x h) into BGRA memory at a (stride bytes)
let capSceneRender (a: KPtr) (stride: int) (w: int) (h: int) (f: int) =
    let mutable y = 0
    while y < h do
        let row = y * stride
        let mutable x = 0
        while x < w do
            kWr32 a (row + x * 4) (capSceneBg x y w h)
            x <- x + 1
        y <- y + 1
    // a "window" (w/2 x h/2) moving 3 px right, 1 px down per frame (wraps)
    let ww = w / 2
    let wh = h / 2
    let wx = (10 + f * 3) % w
    let wy = (20 + f) % h
    y <- 0
    while y < wh do
        let yy = wy + y
        if yy < h then
            let row = yy * stride
            let mutable x = 0
            while x < ww do
                let xx = wx + x
                if xx < w then kWr32 a (row + xx * 4) (capSceneWin x y)
                x <- x + 1
        y <- y + 1
    // scrolling "text" block, 2 px per frame
    let tx = w - w / 3
    let ty = h - h / 3
    y <- 0
    while y < h / 4 do
        let row = (ty + y) * stride
        let mutable x = 0
        while x < w / 4 do
            kWr32 a (row + (tx + x) * 4) (capSceneText x (y + f * 2))
            x <- x + 1
        y <- y + 1

// --- stub proc ----------------------------------------------------------------
// state words (in a small state page, not the heap)
let CS_REQ = 0
let CS_RESP = 8
let CS_EV = 16
let CS_CAPS = 24
let CS_ON = 32       // capture running
let CS_W = 40
let CS_H = 48
let CS_FPS = 56
let CS_DEPTH = 64
let CS_SEQ = 72      // next scene frame
let CS_T0 = 80       // TSC at start
let CS_DROP = 88     // dropped since the last delivered frame
let CS_DROPT = 96    // dropped in total
let CS_SENT = 104
let CS_POOL = 128    // Depth buf handles (max 4)

let csG (s: KPtr) (o: int) : int = int (kRd64 s o)
let csS (s: KPtr) (o: int) (v: int) = kWr64 s o (int64 v)
// payload of msg m as a KPtr (one place to change when M6 makes msgs MsgH)
let csPay (m: int) : KPtr = kptrOf (int64 (msgPayload m))
let csAt (p: int) : KPtr = kptrOf (int64 p)
let csTsc () : int64 = int64 (cpuRdtsc ())

let capReply (s: KPtr) (rc: int) =
    let r = msgAlloc COMP_REPLY_SIZE
    if r > 0 then
        let p = compMsgInit (msgPayload r) COMP_REPLY_HDR
        let mutable m = kStruct<CompReply> (csAt p)
        m.Rc <- rc
        let _ = ringTryWriteWake (csG s CS_RESP) r
        ()

let capPoolFree (s: KPtr) =
    let mutable i = 0
    while i < 4 do
        let h = csG s (CS_POOL + i * 8)
        if h <> 0 then bufRelease h
        csS s (CS_POOL + i * 8) 0
        i <- i + 1

let capEnd (s: KPtr) (reason: int) =
    if csG s CS_ON = 1 then
        csS s CS_ON 0
        let r = msgAlloc COMP_EV_CAPTURE_END_SIZE
        if r > 0 then
            let p = compMsgInit (msgPayload r) COMP_EV_CAPTURE_END_HDR
            let mutable m = kStruct<CompEvCaptureEnd> (csAt p)
            m.Cap <- 0
            m.Reason <- reason
            m.Frames <- csG s CS_SENT
            m.Dropped <- csG s CS_DROPT
            let _ = ringTryWriteWake (csG s CS_EV) r
            ()
        // the pool goes away as the client releases its references
        capPoolFree s

let capStart (s: KPtr) (msg: int) =
    let mutable q = kStruct<CompCaptureStart> (csPay msg)
    let w = q.W
    let h = q.H
    let fps = q.FpsCap
    let depth = q.Depth
    let fmt = q.Fmt
    if (csG s CS_CAPS &&& COMP_CAP_CAPTURE) = 0 then capReply s (-2)
    elif csG s CS_ON = 1 then capReply s (-3)
    elif w < 16 || h < 16 || (w &&& 1) <> 0 || (h &&& 1) <> 0 || fps < 1 || fps > 120 || depth < 2 || depth > 4
         || (fmt <> COMP_FMT_ARGB8888PM && fmt <> COMP_FMT_XRGB8888) then capReply s (-1)
    elif w * h * 4 > 2097152 then capReply s (-4)
    else
        let mutable ok = 1
        let mutable i = 0
        while i < depth do
            let b = bufAlloc (w * h * 4)
            if b = 0 then ok <- 0
            else bufSetLen b (w * h * 4)
            csS s (CS_POOL + i * 8) b
            i <- i + 1
        if ok = 0 then
            capPoolFree s
            capReply s (-4)
        else
            csS s CS_W w
            csS s CS_H h
            csS s CS_FPS fps
            csS s CS_DEPTH depth
            csS s CS_SEQ 0
            csS s CS_DROP 0
            csS s CS_DROPT 0
            csS s CS_SENT 0
            kWr64 s CS_T0 (csTsc ())
            csS s CS_ON 1
            capReply s 0

// a pool buf only we hold, or 0
let capFreeBuf (s: KPtr) =
    let mutable r = 0
    let mutable i = 0
    while i < csG s CS_DEPTH && r = 0 do
        let b = csG s (CS_POOL + i * 8)
        if b <> 0 && bufRefs b = 1 then r <- b
        i <- i + 1
    r

let capUsPerFrame (s: KPtr) = 1000000 / csG s CS_FPS

// emit scene frame CS_SEQ (or drop it)
let capFrame (s: KPtr) =
    let f = csG s CS_SEQ
    let w = csG s CS_W
    let h = csG s CS_H
    let b = capFreeBuf s
    if b = 0 then
        csS s CS_DROP (csG s CS_DROP + 1)
        csS s CS_DROPT (csG s CS_DROPT + 1)
    else
        capSceneRender (bufAddrK (bufH b)) (w * 4) w h f
        let r = msgAlloc COMP_EV_CAPTURE_FRAME_SIZE
        if r > 0 then
            bufRetain b
            let p = compMsgInit (msgPayload r) COMP_EV_CAPTURE_FRAME_HDR
            let mutable m = kStruct<CompEvCaptureFrame> (csAt p)
            m.Cap <- 0
            m.Seq <- f
            m.Buf <- int64 (b)
            m.Tsc <- csTsc ()
            m.PtsUs <- int64 f * int64 (capUsPerFrame s)
            m.W <- w
            m.H <- h
            m.Stride <- w * 4
            m.Fmt <- COMP_FMT_ARGB8888PM
            m.Dx <- 0
            m.Dy <- 0
            m.Dw <- w
            m.Dh <- h
            m.Dropped <- csG s CS_DROP
            m.Flags <- (if csG s CS_SENT = 0 then 1 else 0)
            if ringTryWriteWake (csG s CS_EV) r = 1 then
                csS s CS_DROP 0
                csS s CS_SENT (csG s CS_SENT + 1)
            else
                bufRelease b
                msgRelease r
                csS s CS_DROP (csG s CS_DROP + 1)
                csS s CS_DROPT (csG s CS_DROPT + 1)
    csS s CS_SEQ (f + 1)

let capGrant (s: KPtr) (msg: int) =
    let mutable g = kStruct<CompGrant> (csPay msg)
    if g.Caps = 0 && (int g.Req) = csG s CS_REQ then
        capEnd s 2
        csS s CS_CAPS 0
    elif csG s CS_REQ = 0 then
        csS s CS_REQ (int g.Req)
        csS s CS_RESP (int g.Resp)
        csS s CS_EV (int g.Ev)
        csS s CS_CAPS g.Caps
        let r = msgAlloc COMP_CONNECT_REPLY_SIZE
        if r > 0 then
            let p = compMsgInit (msgPayload r) COMP_CONNECT_REPLY_HDR
            let mutable m = kStruct<CompConnectReply> (csAt p)
            m.Cid <- 0
            m.Lease <- int64 (0)
            let _ = ringTryWriteWake (csG s CS_RESP) r
            ()

let capHandleReq (s: KPtr) (msg: int) =
    if compMsgOk (msgPayload msg) COMP_CAPTURE_START_HDR = 1 then capStart s msg
    elif compMsgOk (msgPayload msg) COMP_CAPTURE_STOP_HDR = 1 then
        capReply s (if csG s CS_ON = 1 then 1 else 0)
        capEnd s 0
    else capReply s (-1)
    msgRelease msg

let capStubProc (ctl: int) =
    let s = pageAllocK ()
    kZero s 4096
    putS "[CAPSTUB] up\n"
    let mutable run = 1
    while run = 1 do
        let tick =
            if csG s CS_ON = 1 then
                let due = kRd64 s CS_T0 + int64 (csG s CS_SEQ) * int64 (capUsPerFrame s) * int64 tscPerUs
                let now = csTsc ()
                // sync takes int TSC ticks: one frame period fits
                if due > now then int (due - now) else 1
            else 0
        let req = csG s CS_REQ
        let v =
            if req <> 0 then sync (Choose(Recv ctl, Wrap(Recv req, fun m -> -2 - m))) tick
            else sync (Recv ctl) tick
        if v = NOT_READY then
            if csG s CS_ON = 1 then capFrame s
        // second ring tagged -2 - m (msg handles >= 0, NOT_READY = -1)
        elif v <= -2 then capHandleReq s (-2 - v)
        elif v > 0 then
            if compMsgOk (msgPayload v) COMP_GRANT_HDR = 1 then capGrant s v
            msgRelease v
