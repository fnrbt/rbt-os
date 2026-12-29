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
// Explicit backend selection: CPU reference (Constrained Baseline CAVLC)
// or Intel VDEnc (Main CABAC). An unavailable backend is not substituted.
// Bulk data (frames, recon, bitstream) lives in bufs; the proc heap holds
// only a few words of session state.  Input bufs are validated against the
// session's own W / H / Stride and bufCap before any pixel is read.
// ============================================================================

// Single active session; client and service register the destination rings
// before sending any messages that carry a buffer grant.
let SS_USED = 0
let SS_REQ = 8
let SS_OWNER = 16
let SS_EV = 24
let SS_W = 32
let SS_H = 40
let SS_ROWB = 48      // buf: two packed BGRA rows for scatter input
let SS_CTXB = 56      // buf: encoder context + MB info
let SS_REC0B = 64     // buf: recon frame
let SS_NVB = 72       // buf: NV12 conversion scratch
let SS_FRAMES = 80
let SS_BYTES = 88
let SS_FMT = 96
let SS_OUTCAP = 104
let SS_REC1B = 112    // buf: other recon frame
let SS_BACKEND = 120
let private esVd (s: KPtr) = kAdd s 128<bytes>
let private esQe (s: KPtr) = kAdd s 128<bytes>

let esG (s: KPtr) (o: int) = int (kRd64 s (o * 1<bytes>))
let esS (s: KPtr) (o: int) (v: int) = kWr64 s (o * 1<bytes>) (int64 v)

let encSend (ring: int) (m: int) =
    if m > 0 then
        if ringTryWriteWake ring m = 0 then msgRelease m

// On failure the sender still owns both the message and the buffer.
let encQueueBuf (ring: int) (m: int) (b: int) =
    let dest = ringReaderSerial ring
    if dest <= 0 || bufGiveTo b dest <> 1 then 0
    elif ringTryWriteWake ring m = 1 then 1
    else
        bufReclaim b dest
        0

let private encOpenReply (resp: int) (sid: int) (backend: int) =
    let m = encMsgNew ENC_OPEN_REPLY_HDR
    if m <= 0 then false
    else
        let mutable r = kStruct<EncOpenReply> (msgPayloadK m)
        r.Sid <- sid
        r.Backend <- backend
        r.Depth <- (if sid < 0 then 0 else 2)
        r.Pad <- 0
        if ringTryWriteWake resp m = 1 then true
        else
            msgRelease m
            false

let encFreeSession (s: KPtr) =
    if esG s SS_BACKEND = ENC_BACKEND_QEMU then qeCloseFinish (esQe s)
    if esG s SS_BACKEND = ENC_BACKEND_VDENC then vdClose (esVd s)
    let b1 = esG s SS_CTXB
    let b2 = esG s SS_REC0B
    let b3 = esG s SS_NVB
    if b1 <> 0 then bufRelease b1
    if b2 <> 0 then bufRelease b2
    if b3 <> 0 then bufRelease b3
    let b4 = esG s SS_REC1B
    if b4 <> 0 then bufRelease b4
    let row = esG s SS_ROWB
    if row <> 0 then bufRelease row
    kZero s 4096<bytes>

// output buf size: a frame's worst case at our QP range, capped at the
// largest buf; overflow is reported per frame (Len -1)
let encOutCap (w: int) (h: int) =
    let n = h264OutBytes w h
    if n > 2097152 then 2097152 else n

let private encOpenSw (s: KPtr) (w: int) (h: int) (qp: int) (gop: int) (fpsN: int) (fpsD: int) =
    let ctxBytes = ENC_CTXBYTES + h264MbInfoBytes w h
    let frameBytes = h264FrameBytes w h
    let cb = bufAlloc ctxBytes
    let r0 = bufAlloc frameBytes
    let r1 = bufAlloc frameBytes
    let nb = bufAlloc (w * h * 3 / 2)
    esS s SS_CTXB cb
    esS s SS_REC0B r0
    esS s SS_REC1B r1
    esS s SS_NVB nb
    if bufIsContig cb <> 1 || bufIsContig r0 <> 1 || bufIsContig r1 <> 1 || bufIsContig nb <> 1 then -4
    else
        let e = bufAddrPtr cb
        kZero e (ctxBytes * 1<bytes>)
        h264Init e w h qp gop fpsN fpsD
        h264Bind e (kAdd e (ENC_CTXBYTES * 1<bytes>)) (bufAddrPtr r0) (bufAddrPtr r1)
        0

let private encForceIdr (s: KPtr) =
    if esG s SS_BACKEND = ENC_BACKEND_VDENC then vdForceIdr (esVd s)
    elif esG s SS_BACKEND <> ENC_BACKEND_QEMU then h264ForceIdr (bufAddrPtr (esG s SS_CTXB))

let private encEmitBits (s: KPtr) (seq: int) (ob: int) (pts: int64) (len: int) (typ: int) (intra: int) (inter: int) (skip: int) =
    let m = encMsgNew ENC_EV_BITS_HDR
    if m > 0 then
        let mutable r = kStruct<EncEvBits> (msgPayloadK m)
        r.Sid <- 0
        r.Seq <- seq
        r.Buf <- int64 (if len >= 0 then ob else 0)
        r.PtsUs <- pts
        r.Len <- len
        r.Type <- typ
        r.Intra <- intra
        r.Inter <- inter
        r.Skip <- skip
        r.Pad <- 0
        let ev = esG s SS_EV
        let sent = if ob = 0 then ringTryWriteWake ev m else encQueueBuf ev m ob
        if sent <> 1 then
            msgRelease m
            if ob <> 0 then
                bufRelease ob
                if esG s SS_BACKEND <> ENC_BACKEND_QEMU then encForceIdr s
    elif ob <> 0 then
        bufRelease ob
        if esG s SS_BACKEND <> ENC_BACKEND_QEMU then encForceIdr s
    esS s SS_FRAMES (esG s SS_FRAMES + 1)
    if len > 0 then esS s SS_BYTES (esG s SS_BYTES + len)

let private encDrainQemu (s: KPtr) =
    let mutable budget = 16
    while budget > 0 && qeOutputReady (esQe s) do
        let struct (ob, len, typ, pts, seq) = qeNextAu (esQe s)
        if ob <> 0 || len < 0 then encEmitBits s seq ob pts len typ 0 0 0
        budget <- budget - 1

let encOpen (s: KPtr) (qemuBar: KPtr) (msg: int) =
    let mutable o = kStruct<EncOpen> (msgPayloadK msg)
    let w = o.W
    let h = o.H
    let resp = (int o.Resp)
    let backend =
        if o.Backend = ENC_BACKEND_AUTO then
            if not (kIsNull qemuBar) && kRd32 qemuBar 64<bytes> <> 0 then ENC_BACKEND_QEMU
            else ENC_BACKEND_SW
        else o.Backend
    let req = int o.Req
    let ev = int o.Ev
    let fmt = o.InFmt
    let owner = procSerialOf o.Pid
    if backend <> ENC_BACKEND_SW && backend <> ENC_BACKEND_VDENC && backend <> ENC_BACKEND_QEMU then
        encOpenReply resp (-2) 0 |> ignore
    elif esG s SS_USED = 1 then encOpenReply resp (-3) 0 |> ignore
    elif w < 16 || h < 16 || w > 4096 || h > 2304 || (w &&& 1) <> 0 || (h &&& 1) <> 0 ||
         owner <= 0 || ringOwnerSerial req <> owner || ringOwnerSerial resp <> owner || ringReaderSerial ev <> owner ||
         (fmt <> ENC_FMT_NV12 && fmt <> ENC_FMT_BGRA) then encOpenReply resp (-1) 0 |> ignore
    else
        let cap = encOutCap w h
        let rc =
            if backend = ENC_BACKEND_VDENC then vdOpen (esVd s) w h o.Qp o.Gop o.FpsN o.FpsD cap
            elif backend = ENC_BACKEND_QEMU then qeOpen (esQe s) qemuBar w h fmt o.FpsN o.FpsD o.Qp o.Gop
            else encOpenSw s w h o.Qp o.Gop o.FpsN o.FpsD
        esS s SS_BACKEND backend
        let row = if rc = 0 && fmt = ENC_FMT_BGRA && backend <> ENC_BACKEND_QEMU then bufAlloc (w * 8) else 0
        esS s SS_ROWB row
        if rc <> 0 || (fmt = ENC_FMT_BGRA && backend <> ENC_BACKEND_QEMU && row = 0) then
            encFreeSession s
            encOpenReply resp (if rc <> 0 then rc else -4) 0 |> ignore
        else
            esS s SS_USED 1
            esS s SS_REQ req
            esS s SS_OWNER owner
            esS s SS_EV ev
            esS s SS_W w
            esS s SS_H h
            esS s SS_FMT fmt
            esS s SS_OUTCAP cap
            ringSetReader req
            if encOpenReply resp 0 backend then
                putS "[ENC] open "
                putd w
                putc 120
                putd h
                putS " qp="
                putd o.Qp
                if backend = ENC_BACKEND_VDENC then putS " backend=intel-vdenc\n"
                elif backend = ENC_BACKEND_QEMU then putS " backend=qemu-ffmpeg\n"
                else putS " backend=cpu-reference\n"
            else encFreeSession s

// Read one packed row without staging the full scatter frame. The frame's
// bounds and grant were checked before this helper is called.
let private encCopyRow (b: int) (off: int) (dst: KPtr) (n: int) =
    let mutable copied = 0
    while copied < n do
        let at = off + copied
        let count = min (n - copied) (bufSpan b at)
        kCopy (kAdd dst (copied * 1<bytes>)) (bufAtPtr b at count) (count * 1<bytes>)
        copied <- copied + count

let private encReadBgra (s: KPtr) (b: int) (stride: int) (w: int) (h: int) (y: KPtr) (uv: KPtr) (pitch: int) =
    if bufIsContig b = 1 then bgraToNv12 (bufAddrPtr b) stride y uv pitch w h
    else
        let row = bufAddrPtr (esG s SS_ROWB)
        let rowBytes = w * 4
        for pair = 0 to h / 2 - 1 do
            let top = pair * 2
            encCopyRow b (top * stride) row rowBytes
            encCopyRow b ((top + 1) * stride) (kAdd row (rowBytes * 1<bytes>)) rowBytes
            bgraToNv12 row rowBytes (kAdd y ((top * pitch) * 1<bytes>)) (kAdd uv ((pair * pitch) * 1<bytes>)) pitch w 2

let private encReadNv12 (b: int) (stride: int) (w: int) (h: int) (y: KPtr) (uv: KPtr) (pitch: int) =
    for row = 0 to h - 1 do
        encCopyRow b (row * stride) (kAdd y ((row * pitch) * 1<bytes>)) w
    for row = 0 to h / 2 - 1 do
        encCopyRow b ((h + row) * stride) (kAdd uv ((row * pitch) * 1<bytes>)) w

// frame: validate, convert, encode, reply
let encFrame (s: KPtr) (msg: int) =
    let mutable f = kStruct<EncFrame> (msgPayloadK msg)
    let buf = (int f.Buf)
    let w = esG s SS_W
    let h = esG s SS_H
    let stride = f.Stride
    let fmt = f.Fmt
    let pts = f.PtsUs
    let flags = f.Flags
    let need = if fmt = ENC_FMT_NV12 then int64 stride * int64 h * 3L / 2L else int64 stride * int64 h
    let minStride = if fmt = ENC_FMT_NV12 then w else w * 4
    let mutable len = -1
    let mutable typ = 0
    let mutable ob = 0
    let hw = esG s SS_BACKEND = ENC_BACKEND_VDENC
    let qemu = esG s SS_BACKEND = ENC_BACKEND_QEMU
    let e = if hw || qemu then kptrNull else bufAddrPtr (esG s SS_CTXB)
    let held = bufValid buf = 1 && bufTake buf = 1
    if qemu then
        let submitted =
            held && f.Sid = 0 && f.W = w && f.H = h && fmt = esG s SS_FMT &&
            stride >= minStride && int64 (bufLen buf) >= need &&
            qeSubmit (esQe s) buf stride pts flags
        if held then bufRelease buf
        if not submitted then
            encEmitBits s (esG s SS_FRAMES) 0 pts (-1) 0 0 0 0
        encDrainQemu s
    else
        if held && f.Sid = 0 && f.W = w && f.H = h && fmt = esG s SS_FMT &&
           stride >= minStride && int64 (bufLen buf) >= need then
            if (flags &&& ENC_FL_IDR) <> 0 then encForceIdr s
            if hw then
                let v = esVd s
                let y = vdSource v
                let uv = kAdd y (vdUvOffset v)
                let pitch = vdPitch v
                if fmt = ENC_FMT_BGRA then encReadBgra s buf stride w h y uv pitch
                else encReadNv12 buf stride w h y uv pitch
                let idr = if vdNextIsIdr v then 1 else 0
                typ <- 2 - idr
                ob <- vdEncode v idr
                if ob > 0 then len <- bufLen ob
                else vdForceIdr v
            else
                let nv = bufAddrPtr (esG s SS_NVB)
                let mutable iy = nv
                let mutable iuv = kAdd nv ((w * h) * 1<bytes>)
                let mutable istr = w
                if fmt = ENC_FMT_BGRA then encReadBgra s buf stride w h iy iuv w
                elif bufIsContig buf = 1 then
                    iy <- bufAddrPtr buf
                    iuv <- kAdd iy ((stride * h) * 1<bytes>)
                    istr <- stride
                else encReadNv12 buf stride w h iy iuv w
                typ <- (if h264NextIsIdr e then 1 else 2)
                ob <- bufAlloc (esG s SS_OUTCAP)
                if ob <> 0 then
                    len <- h264EncodeFrame e iy iuv istr (bufAddrPtr ob) (bufCap ob)
                    if len >= 0 then bufSetLen ob len
        if held then bufRelease buf
        if len < 0 && ob <> 0 then
            bufRelease ob
            ob <- 0
        let intra = if len >= 0 && not hw then h264LastIntraMbs e else 0
        let inter = if len >= 0 && not hw then h264LastInterMbs e else 0
        let skip = if len >= 0 && not hw then h264LastSkipMbs e else 0
        encEmitBits s (esG s SS_FRAMES) ob pts len typ intra inter skip

let encClose (s: KPtr) (reason: int) =
    if esG s SS_BACKEND = ENC_BACKEND_QEMU then
        qeCloseStart (esQe s)
        let until = deadlineInUs 30000000L<us>
        while not (qeCloseReady (esQe s)) && not (deadlinePassed until) do
            encDrainQemu s
            if not (qeOutputReady (esQe s)) && not (qeCloseReady (esQe s)) then
                syncUntil (qeWake ()) until |> ignore
        encDrainQemu s
    let m = encMsgNew ENC_EV_END_HDR
    if m > 0 then
        let mutable r = kStruct<EncEvEnd> (msgPayloadK m)
        r.Sid <- 0
        r.Frames <- esG s SS_FRAMES
        r.Bytes <- int64 (esG s SS_BYTES)
        r.Reason <- reason
        r.Pad <- 0
    let ev = esG s SS_EV
    putS "[ENC] close frames="
    putd (esG s SS_FRAMES)
    putS " bytes="
    putd (esG s SS_BYTES)
    nl ()
    encFreeSession s
    encSend ev m

let encHandle (s: KPtr) (msg: int) =
    if encMsgOk msg ENC_FRAME_HDR = 1 then encFrame s msg
    elif encMsgOk msg ENC_CLOSE_HDR = 1 then
        let mutable q = kStruct<EncClose> (msgPayloadK msg)
        if q.Sid = 0 then encClose s 0
    msgRelease msg

// The service proc.  conn: connect ring (EncOpen), qemuBar: optional FSCQENC1 BAR2.
let encSvcProc (conn: int, qemuBar: KPtr) =
    let s = pageAllocK ()
    kZero s 4096<bytes>
    bufCapStrict ()
    putS "[ENC] service up"
    if not (kIsNull qemuBar) then putS " (qemu-ffmpeg ready)"
    nl ()
    while true do
        let req = esG s SS_REQ
        let v =
            if esG s SS_USED = 1 then
                let owner = procIdentityForSerial (esG s SS_OWNER)
                if int64 owner = 0L then 0
                else
                    let commands = Choose(Recv conn, Wrap(Recv req, fun m -> -m))
                    let work =
                        if esG s SS_BACKEND <> ENC_BACKEND_QEMU then commands
                        else
                            let completion = if qeOutputReady (esQe s) then Always 1 else qeWake ()
                            Choose(commands, Wrap(completion, fun _ -> 0))
                    syncUntil (Choose(Wrap(Retired owner, fun _ -> 0), work)) deadlineNever
            else sync (Recv conn) 0
        if v = 0 then
            if req <> 0 && procSerialAlive (esG s SS_OWNER) = 0 then encFreeSession s
        elif v < 0 then encHandle s (-v)
        else
            if encMsgOk v ENC_OPEN_HDR = 1 then encOpen s qemuBar v
            msgRelease v
        if esG s SS_USED = 1 && esG s SS_BACKEND = ENC_BACKEND_QEMU then encDrainQemu s
