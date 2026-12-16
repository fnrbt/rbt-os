[<AutoOpen>]
module EncSw

// ============================================================================
// Software H.264 encoder proc (track E): ENC_BACKEND_SW on the encoder
// protocol (enc_proto.fs).  Every encoder backend is its own proc speaking
// the same messages (EncCapsReq / EncOpen / EncFrame / EncSetRate / EncClose
// in; EncCaps / EncOpenReply / EncEvBits / EncEvEnd out), so the recorder
// never knows which one it drives.  This one is the CPU encoder of
// os/h264enc.fs (Constrained Baseline CAVLC): it runs everywhere, incl.
// stock QEMU, and is the correctness reference for the hardware backends.
//   - Clients send EncCapsReq / EncOpen on the proc's connect ring (their own
//     Req / Resp / Ev rings inside, the CompConnect convention), then
//     EncFrame messages carrying one buf reference each, and EncClose.
//   - Each frame is answered by EncEvBits: one access unit in a fresh buf
//     (one reference handed over); EncEvEnd on close.
//   - Rate control: CQP (Qp), CBR / VBR (frame-level QP from a leaky-bucket
//     model over the frames' PTS deltas, so dropped frames do not count).
// Bulk data (frames, recon, bitstream) lives in bufs; the proc heap holds
// only a few words of session state.  Input bufs are validated against the
// session's own W / H / Stride and bufCap before any pixel is read.
// ============================================================================

let ES_MAXSESS = 1
// session state page (one per session)
let SS_USED = 0
let SS_REQ = 8
let SS_RESP = 16
let SS_EV = 24
let SS_W = 32
let SS_H = 40
let SS_BACKEND = 48
let SS_CTXB = 56      // buf: encoder context + MB info
let SS_RECB = 64      // buf: two recon frames
let SS_NVB = 72       // buf: NV12 conversion scratch
let SS_FRAMES = 80
let SS_BYTES = 88
let SS_PID = 96
let SS_OUTCAP = 104
let SS_RC = 112       // ENC_RC_*
let SS_KBPS = 120
let SS_MAXK = 128
let SS_FULL = 136     // leaky bucket fullness, bits (CBR / VBR)
let SS_LASTPTS = 144  // PTS of the last coded frame, -1 = none
let SS_FPSN = 152
let SS_FPSD = 160
let SS_QPMIN = 168
let SS_QPMAX = 176
let SS_RECB2 = 184    // buf: second recon frame (each frame its own buf: 1080p > 2 MiB pairs)
let SS_PREVB = 192    // buf: previous input (unchanged-MB fast path)
let SS_CSC = 200      // TSC cycles spent in BGRA -> NV12

let esG (s: int) (o: int) = ptrRead64 (s + o)
let esS (s: int) (o: int) (v: int) = ptrWrite64 (s + o) v

let encSend (ring: int) (m: int) =
    if m > 0 then
        if ringTryWriteWake ring m = 0 then msgRelease m

let encOpenReply (resp: int) (sid: int) (rc: int) (kbps: int) (qp: int) =
    let m = encMsgNew ENC_OPEN_REPLY_HDR
    if m > 0 then
        let mutable r = structAt<EncOpenReply> (msgPayload m)
        r.Sid <- sid
        r.Backend <- ENC_BACKEND_SW
        r.Depth <- 2
        r.Profile <- ENC_PROF_CBASE
        r.RcMode <- rc
        r.BitrateKbps <- kbps
        r.Qp <- qp
        r.Pad <- 0
    encSend resp m

let ENC_SW_MAXW = 4096
let ENC_SW_MAXH = 2304

// EncCapsReq: answer on the client's Resp ring
let encCaps (msg: int) =
    let mutable q = structAt<EncCapsReq> (msgPayload msg)
    let resp = (int q.Resp)
    let m = encMsgNew ENC_CAPS_HDR
    if m > 0 then
        let mutable c = structAt<EncCaps> (msgPayload m)
        c.Backend <- ENC_BACKEND_SW
        c.Hw <- 0
        c.Profiles <- ENC_PROF_CBASE
        c.InFmts <- ENC_INFMT_BGRA ||| ENC_INFMT_NV12
        c.RcModes <- (1 <<< ENC_RC_CQP) ||| (1 <<< ENC_RC_CBR) ||| (1 <<< ENC_RC_VBR)
        c.MaxW <- ENC_SW_MAXW
        c.MaxH <- ENC_SW_MAXH
        c.MaxFps <- 60
        c.MinQp <- 10
        c.MaxQp <- 51
        c.Depth <- 2
        c.MaxSess <- 1
    if resp <> 0 then encSend resp m
    elif m > 0 then msgRelease m

// Initial QP for a bitrate: 26 at 0.1 bit per pixel, -6 per doubling
let encQpForRate (kbps: int) (w: int) (h: int) (fpsN: int) (fpsD: int) =
    // milli-bits per pixel
    let mbpp = kbps * 1000 * 1000 / (w * h * fpsN / fpsD + 1)
    let mutable qp = 26
    let mutable v = mbpp
    while v > 200 && qp > 10 do
        v <- v / 2
        qp <- qp - 6
    while v < 50 && v > 0 && qp < 51 do
        v <- v * 2
        qp <- qp + 6
    h264Clip 10 51 qp

let encFreeSession (s: int) =
    let b1 = esG s SS_CTXB
    let b2 = esG s SS_RECB
    let b3 = esG s SS_NVB
    let b4 = esG s SS_RECB2
    let b5 = esG s SS_PREVB
    if b4 <> 0 then bufRelease b4
    if b5 <> 0 then bufRelease b5
    if b1 <> 0 then bufRelease b1
    if b2 <> 0 then bufRelease b2
    if b3 <> 0 then bufRelease b3
    memzero s 4096

// output buf size: a frame's worst case at our QP range, capped at the
// largest buf; overflow is reported per frame (Len -1)
let encOutCap (w: int) (h: int) =
    let n = h264OutBytes w h
    if n > 2097152 then 2097152 else n

let encOpen (s: int) (msg: int) =
    let mutable o = structAt<EncOpen> (msgPayload msg)
    let w = o.W
    let h = o.H
    let resp = (int o.Resp)
    let rc = o.RcMode
    let kbps = o.BitrateKbps
    let fpsN = if o.FpsN > 0 then o.FpsN else 30
    let fpsD = if o.FpsD > 0 then o.FpsD else 1
    let okFmt = if o.InFmt = ENC_FMT_BGRA || o.InFmt = ENC_FMT_NV12 then 1 else 0
    if esG s SS_USED = 1 then encOpenReply resp (-3) 0 0 0
    elif w < 16 || h < 16 || (w &&& 1) <> 0 || (h &&& 1) <> 0 || (int o.Req) = 0 || (int o.Ev) = 0 then
        encOpenReply resp (-1) 0 0 0
    elif w > ENC_SW_MAXW || h > ENC_SW_MAXH || okFmt = 0 || (o.Profile <> 0 && o.Profile <> ENC_PROF_CBASE)
         || rc < 0 || rc > ENC_RC_VBR || (rc <> ENC_RC_CQP && kbps <= 0) then
        encOpenReply resp (-2) 0 0 0
    else
        let ctxBytes = ENC_CTXBYTES + h264MbInfoBytes w h
        let cb = bufAlloc ctxBytes
        let fb = h264FrameBytes w h
        let rb = bufAlloc fb
        let rb2 = bufAlloc fb
        let pb = bufAlloc fb
        let nb = bufAlloc (w * h * 3 / 2)
        if cb = 0 || rb = 0 || rb2 = 0 || pb = 0 || nb = 0 then
            if cb <> 0 then bufRelease cb
            if rb <> 0 then bufRelease rb
            if rb2 <> 0 then bufRelease rb2
            if pb <> 0 then bufRelease pb
            if nb <> 0 then bufRelease nb
            encOpenReply resp (-2) 0 0 0
        else
            bufFill cb 0 ctxBytes 0
            bufFill rb 0 fb 0
            bufFill rb2 0 fb 0
            let e = bufAddr cb
            let qp0 = if rc = ENC_RC_CQP then h264Clip 10 51 o.Qp else encQpForRate kbps w h fpsN fpsD
            h264Init e w h qp0 o.Gop fpsN fpsD
            h264Bind e (e + ENC_CTXBYTES) (bufAddr rb) (bufAddr rb2)
            h264BindPrev e (bufAddr pb)
            esS s SS_USED 1
            esS s SS_REQ (int o.Req)
            esS s SS_RESP resp
            esS s SS_EV (int o.Ev)
            esS s SS_W w
            esS s SS_H h
            esS s SS_BACKEND ENC_BACKEND_SW
            esS s SS_CTXB cb
            esS s SS_RECB rb
            esS s SS_NVB nb
            esS s SS_RECB2 rb2
            esS s SS_PREVB pb
            esS s SS_FRAMES 0
            esS s SS_BYTES 0
            esS s SS_PID o.Pid
            esS s SS_OUTCAP (encOutCap w h)
            esS s SS_RC rc
            esS s SS_KBPS kbps
            esS s SS_MAXK (if o.MaxKbps > kbps then o.MaxKbps else kbps * 2)
            esS s SS_FULL 0
            esS s SS_LASTPTS (-1)
            esS s SS_FPSN fpsN
            esS s SS_FPSD fpsD
            esS s SS_QPMIN 10
            esS s SS_QPMAX 51
            putS "[ENC] sw open "
            putd w
            putc 120
            putd h
            putS " rc="
            putd rc
            putS " kbps="
            putd kbps
            putS " qp="
            putd qp0
            nl ()
            encOpenReply resp 0 rc kbps qp0

// Rate control after a coded frame of `bits` at `pts`: leaky bucket drained
// at the target rate over the PTS delta (one frame period for the first);
// the next frame's QP follows the bucket level, at most 2 steps a frame.
// Bucket: 1 s of the target rate (CBR), 4 s (VBR, whose peak caps the drain
// credit for long gaps).
let encRcUpdate (s: int) (e: int) (bits: int) (pts: int) =
    let rc = esG s SS_RC
    if rc <> ENC_RC_CQP then
        let lp = esG s SS_LASTPTS
        let period = 1000000 * esG s SS_FPSD / esG s SS_FPSN
        let dt0 = if lp < 0 || pts <= lp then period else pts - lp
        let dt = if dt0 > 1000000 then 1000000 else dt0
        let kbps = esG s SS_KBPS
        let drain = kbps * dt / 1000
        let size = if rc = ENC_RC_CBR then kbps * 1000 else kbps * 4000
        let mutable full = esG s SS_FULL + bits - drain
        if full < 0 - size / 2 then full <- 0 - size / 2
        esS s SS_FULL full
        esS s SS_LASTPTS pts
        // QP offset: +-12 over +-half the bucket
        let frameBits = kbps * period / 1000 + 1
        let want0 = h264Qp e + (if full > frameBits then 1 else 0) + (if full > size / 4 then 1 else 0)
                    - (if full < 0 - frameBits then 1 else 0) - (if full < 0 - size / 4 then 1 else 0)
        h264SetQp e (h264Clip (esG s SS_QPMIN) (esG s SS_QPMAX) want0)

let encSetRate (s: int) (msg: int) =
    let mutable r = structAt<EncSetRate> (msgPayload msg)
    let e = bufAddr (esG s SS_CTXB)
    if r.Sid = 0 && r.RcMode >= 0 && r.RcMode <= ENC_RC_VBR then
        if r.RcMode = ENC_RC_CQP then h264SetQp e r.Qp
        elif r.BitrateKbps > 0 then
            esS s SS_KBPS r.BitrateKbps
            esS s SS_MAXK (if r.MaxKbps > r.BitrateKbps then r.MaxKbps else r.BitrateKbps * 2)
            if esG s SS_RC = ENC_RC_CQP then
                esS s SS_FULL 0
                h264SetQp e (encQpForRate r.BitrateKbps (esG s SS_W) (esG s SS_H) (esG s SS_FPSN) (esG s SS_FPSD))
        esS s SS_RC r.RcMode

// frame: validate, convert, encode, reply
let encFrame (s: int) (msg: int) =
    let mutable f = structAt<EncFrame> (msgPayload msg)
    let buf = (int f.Buf)
    let w = esG s SS_W
    let h = esG s SS_H
    let stride = f.Stride
    let fmt = f.Fmt
    let pts = (int f.PtsUs)
    let flags = f.Flags
    let need = if fmt = ENC_FMT_NV12 then stride * h * 3 / 2 else stride * h
    let minStride = if fmt = ENC_FMT_NV12 then w else w * 4
    let okFmt = if fmt = ENC_FMT_NV12 || fmt = ENC_FMT_BGRA then 1 else 0
    let mutable len = -1
    let mutable typ = 0
    let mutable ob = 0
    let e = bufAddr (esG s SS_CTXB)
    let qp = h264Qp e
    if f.Sid = 0 && f.W = w && f.H = h && okFmt = 1 && stride >= minStride && bufValid buf = 1 && bufCap buf >= need then
        let src = bufAddr buf
        let nv = bufAddr (esG s SS_NVB)
        let mutable iy = nv
        let mutable iuv = nv + w * h
        let mutable istr = w
        let tc = cpuRdtsc ()
        if fmt = ENC_FMT_BGRA then bgraToNv12 src stride nv (nv + w * h) w w h
        else
            iy <- src
            iuv <- src + stride * h
            istr <- stride
        esS s SS_CSC (esG s SS_CSC + cpuRdtsc () - tc)
        if (flags &&& ENC_FL_IDR) <> 0 then h264ForceIdr e
        typ <- (if eGet e ENC_SINCE = 0 then 1 else 2)
        ob <- bufAlloc (esG s SS_OUTCAP)
        if ob <> 0 then
            let tf = cpuRdtsc ()
            len <- h264EncodeFrame e iy iuv istr (bufAddr ob) (bufCap ob)
            h264ProfAdd e 7 (cpuRdtsc () - tf)
            if len >= 0 then
                bufSetLen ob len
                encRcUpdate s e (len * 8) pts
    if buf <> 0 && bufValid buf = 1 then bufRelease buf
    if len < 0 && ob <> 0 then
        bufRelease ob
        ob <- 0
    let m = encMsgNew ENC_EV_BITS_HDR
    if m > 0 then
        let mutable r = structAt<EncEvBits> (msgPayload m)
        r.Sid <- 0
        r.Seq <- esG s SS_FRAMES
        r.Buf <- int64 ((if len >= 0 then ob else 0))
        r.PtsUs <- int64 (pts)
        r.Len <- len
        r.Type <- typ
        r.Intra <- (if len >= 0 then h264LastIntraMbs e else 0)
        r.Inter <- (if len >= 0 then h264LastInterMbs e else 0)
        r.Skip <- (if len >= 0 then h264LastSkipMbs e else 0)
        r.Qp <- qp
        if ringTryWriteWake (esG s SS_EV) m = 0 then
            msgRelease m
            if ob <> 0 then bufRelease ob
    elif ob <> 0 then bufRelease ob
    esS s SS_FRAMES (esG s SS_FRAMES + 1)
    if len > 0 then esS s SS_BYTES (esG s SS_BYTES + len)

// "[ENC] prof" line: nanoseconds per MB of each phase (all MBs coded), the
// share of each, plus CSC per frame
let encProfPrint (s: int) =
    let e = bufAddr (esG s SS_CTXB)
    let n = h264Prof e 6
    if n > 0 then
        let tpu = tscPerUs
        putS "[ENC] prof mbs="
        putd n
        putS " ns/mb total="
        putd (h264Prof e 7 * 1000 / tpu / n)
        putS " static="
        putd (h264Prof e 0 * 1000 / tpu / n)
        putS " search="
        putd (h264Prof e 1 * 1000 / tpu / n)
        putS " intradec="
        putd (h264Prof e 2 * 1000 / tpu / n)
        putS " resid="
        putd (h264Prof e 3 * 1000 / tpu / n)
        putS " syntax="
        putd (h264Prof e 4 * 1000 / tpu / n)
        putS " intra="
        putd (h264Prof e 5 * 1000 / tpu / n)
        putS " csc_us/frame="
        putd (esG s SS_CSC / tpu / (if esG s SS_FRAMES > 0 then esG s SS_FRAMES else 1))
        nl ()

let encClose (s: int) (reason: int) =
    let m = encMsgNew ENC_EV_END_HDR
    if m > 0 then
        let mutable r = structAt<EncEvEnd> (msgPayload m)
        r.Sid <- 0
        r.Frames <- esG s SS_FRAMES
        r.Bytes <- int64 (esG s SS_BYTES)
        r.Reason <- reason
        r.Pad <- 0
    encSend (esG s SS_EV) m
    encProfPrint s
    putS "[ENC] close frames="
    putd (esG s SS_FRAMES)
    putS " bytes="
    putd (esG s SS_BYTES)
    nl ()
    encFreeSession s

let encHandle (s: int) (msg: int) =
    if encMsgOk msg ENC_FRAME_HDR = 1 then encFrame s msg
    elif encMsgOk msg ENC_SET_RATE_HDR = 1 then encSetRate s msg
    elif encMsgOk msg ENC_CLOSE_HDR = 1 then encClose s 0
    msgRelease msg

// The encoder proc.  conn: connect ring (EncCapsReq / EncOpen), given by
// the launcher (one per backend proc).
let encSwProc (conn: int) =
    let s = pageAlloc ()
    memzero s 4096
    putS "[ENC] sw encoder up\n"
    let mutable run = 1
    while run = 1 do
        let req = esG s SS_REQ
        let v =
            if esG s SS_USED = 1 then sync (Choose(Recv conn, Wrap(Recv req, fun m -> m ||| (1 <<< 40)))) 0
            else sync (Recv conn) 0
        if v <> NOT_READY then
            if (v >>> 40) = 1 then encHandle s (v &&& ((1 <<< 40) - 1))
            elif v > 0 then
                if encMsgOk v ENC_OPEN_HDR = 1 then encOpen s v
                elif encMsgOk v ENC_CAPS_REQ_HDR = 1 then encCaps v
                msgRelease v
