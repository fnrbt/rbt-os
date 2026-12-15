[<AutoOpen>]
module EncSvc

// ============================================================================
// Video encoder service (track E): one proc owns the encode backends and
// serves sessions over rings (enc_proto.fs, kinds 0x0D..).
//   - Clients send EncOpen on the service's connect ring (their own Req /
//     Resp / Ev rings inside, the CompConnect convention), then EncFrame
//     messages carrying one buf reference each, and EncClose.
//   - The service answers each frame with EncEvBits: an Annex-B access unit
//     in a fresh buf (one reference handed over), and EncEvEnd on close.
// Backends: ENC_BACKEND_SW = os/h264enc.fs (Constrained Baseline CAVLC,
// every device; the correctness reference), ENC_BACKEND_VDENC = Intel
// media engine through the GT service (enc_vdenc.fs, once J3d + G7 land).
// AUTO picks VDEnc when the GT service offers vcs0, else SW.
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

let esG (s: int) (o: int) = ptrRead64 (s + o)
let esS (s: int) (o: int) (v: int) = ptrWrite64 (s + o) v

let encSend (ring: int) (m: int) =
    if m > 0 then
        if ringTryWriteWake ring m = 0 then msgRelease m

let encOpenReply (resp: int) (sid: int) (backend: int) =
    let m = encMsgNew ENC_OPEN_REPLY_HDR
    if m > 0 then
        let mutable r = structAt<EncOpenReply> (msgPayload m)
        r.Sid <- sid
        r.Backend <- backend
        r.Depth <- 2
        r.Pad <- 0
    encSend resp m

let encFreeSession (s: int) =
    let b1 = esG s SS_CTXB
    let b2 = esG s SS_RECB
    let b3 = esG s SS_NVB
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
    let backend = if o.Backend = ENC_BACKEND_AUTO then ENC_BACKEND_SW else o.Backend
    if esG s SS_USED = 1 then encOpenReply resp (-3) 0
    elif w < 16 || h < 16 || w > 4096 || h > 2304 || (w &&& 1) <> 0 || (h &&& 1) <> 0 || (int o.Req) = 0 || (int o.Ev) = 0 then
        encOpenReply resp (-1) 0
    elif backend <> ENC_BACKEND_SW then encOpenReply resp (-2) 0
    else
        let ctxBytes = ENC_CTXBYTES + h264MbInfoBytes w h
        let cb = bufAlloc ctxBytes
        let rb = bufAlloc (2 * h264FrameBytes w h)
        let nb = bufAlloc (w * h * 3 / 2)
        if cb = 0 || rb = 0 || nb = 0 then
            if cb <> 0 then bufRelease cb
            if rb <> 0 then bufRelease rb
            if nb <> 0 then bufRelease nb
            encOpenReply resp (-2) 0
        else
            bufFill cb 0 ctxBytes 0
            bufFill rb 0 (2 * h264FrameBytes w h) 0
            let e = bufAddr cb
            h264Init e w h o.Qp o.Gop o.FpsN o.FpsD
            h264Bind e (e + ENC_CTXBYTES) (bufAddr rb) (bufAddr rb + h264FrameBytes w h)
            esS s SS_USED 1
            esS s SS_REQ (int o.Req)
            esS s SS_RESP resp
            esS s SS_EV (int o.Ev)
            esS s SS_W w
            esS s SS_H h
            esS s SS_BACKEND backend
            esS s SS_CTXB cb
            esS s SS_RECB rb
            esS s SS_NVB nb
            esS s SS_FRAMES 0
            esS s SS_BYTES 0
            esS s SS_PID o.Pid
            esS s SS_OUTCAP (encOutCap w h)
            putS "[ENC] open "
            putd w
            putc 120
            putd h
            putS " qp="
            putd o.Qp
            putS " backend=sw\n"
            encOpenReply resp 0 backend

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
    if f.Sid = 0 && f.W = w && f.H = h && okFmt = 1 && stride >= minStride && bufValid buf = 1 && bufCap buf >= need then
        let src = bufAddr buf
        let nv = bufAddr (esG s SS_NVB)
        let mutable iy = nv
        let mutable iuv = nv + w * h
        let mutable istr = w
        if fmt = ENC_FMT_BGRA then bgraToNv12 src stride nv (nv + w * h) w w h
        else
            iy <- src
            iuv <- src + stride * h
            istr <- stride
        if (flags &&& ENC_FL_IDR) <> 0 then h264ForceIdr e
        typ <- (if eGet e ENC_SINCE = 0 then 1 else 2)
        ob <- bufAlloc (esG s SS_OUTCAP)
        if ob <> 0 then
            len <- h264EncodeFrame e iy iuv istr (bufAddr ob) (bufCap ob)
            if len >= 0 then bufSetLen ob len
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
        r.Pad <- 0
        if ringTryWriteWake (esG s SS_EV) m = 0 then
            msgRelease m
            if ob <> 0 then bufRelease ob
    elif ob <> 0 then bufRelease ob
    esS s SS_FRAMES (esG s SS_FRAMES + 1)
    if len > 0 then esS s SS_BYTES (esG s SS_BYTES + len)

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
    putS "[ENC] close frames="
    putd (esG s SS_FRAMES)
    putS " bytes="
    putd (esG s SS_BYTES)
    nl ()
    encFreeSession s

let encHandle (s: int) (msg: int) =
    if encMsgOk msg ENC_FRAME_HDR = 1 then encFrame s msg
    elif encMsgOk msg ENC_CLOSE_HDR = 1 then encClose s 0
    msgRelease msg

// The service proc.  conn: connect ring (EncOpen), given by the launcher.
let encSvcProc (conn: int) =
    let s = pageAlloc ()
    memzero s 4096
    putS "[ENC] service up (backends: sw)\n"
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
                msgRelease v
