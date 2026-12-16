[<AutoOpen>]
module EncQemu

// ============================================================================
// "qemu" encoder backend (track E): a paravirtual H.264 encoder for stock
// QEMU.  Same encoder protocol as every backend (EncCapsReq / EncOpen /
// EncFrame / EncSetRate / EncClose in; EncCaps / EncOpenReply / EncEvBits /
// EncEvEnd out), so the recorder cannot tell it from sw, vdenc or vcn.
// The "device" is an ivshmem-plain BAR (a host memory-backend file) shared
// with a host daemon (harness/rec/qemuenc.py) that runs ffmpeg/libx264:
//   - frame ring: the proc copies each EncFrame buf into the next free slot
//     (seq, pts, flags, then pixels) and bumps F_HEAD; the daemon feeds the
//     pixels to ffmpeg and bumps F_TAIL;
//   - AU ring: the daemon writes each access unit (Annex-B) as a record
//     (len, type, seq, pts, qp, data) and bumps A_HEAD; the proc copies it
//     into a fresh buf, sends EncEvBits and bumps A_TAIL.
// Polling on both sides (no interrupts): the proc wakes every QE_POLL_US
// while frames are in flight.  Never blocks forever: a full frame ring or a
// silent daemon turns into dropped frames (Len -1) / an error close.
// Region layout (little-endian; the daemon creates it, magic + geometry):
//   0 magic "FSCQENC1"  8 version  12 header bytes  16 region bytes
//   24 frame slots  28 slot bytes  32 frames offset  40 AU offset  48 AU bytes
//   64 host state (1 up, 2 session ready, 3 session closed)  68 host error
//   72 host session  76 host profile/rc caps (bit masks)
//   128 os state (1 open, 2 closing)  132 session  136 w  140 h  144 stride
//   148 fmt (ENC_FMT_*)  152 fpsN  156 fpsD  160 rc  164 qp  168 kbps
//   172 max kbps  176 gop  180 profile
//   256 F_HEAD  264 F_TAIL  320 A_HEAD  328 A_TAIL   (u64 counters)
//   slot: seq u64, pts u64, flags u32, len u32 (64-byte header) + data
//   AU record: len u32 (0xFFFFFFFF = wrap to 0), type u32, seq u64, pts u64,
//   qp u32, pad u32 (32 bytes) + data padded to 8
// int32-clean (os/addr.fs): the region is shared RAM reached as a KPtr
// (identity-mapped BAR2), the state page a KPtr, counters / PTS int64.
// ============================================================================

let QE_POLL_US = 2000
let QE_OPEN_WAIT_US = 10000000
let QE_CLOSE_WAIT_US = 30000000

// state page
let QS_BAR = 0
let QS_USED = 8
let QS_REQ = 16
let QS_RESP = 24
let QS_EV = 32
let QS_W = 40
let QS_H = 48
let QS_FMT = 56
let QS_SEQ = 64       // frames queued to the host
let QS_DONE = 72      // AUs returned
let QS_BYTES = 80
let QS_SESSION = 88
let QS_CLOSING = 96
let QS_FBYTES = 104   // bytes per frame (stride * rows)
let QS_NAP = 112      // private ring nobody writes: sync on it = sleep

let qsG (s: KPtr) (o: int) : int = int (kRd64 s o)
let qsS (s: KPtr) (o: int) (v: int) = kWr64 s o (int64 v)
let qsGL (s: KPtr) (o: int) : int64 = kRd64 s o
let qsSL (s: KPtr) (o: int) (v: int64) = kWr64 s o v
let qeBar (s: KPtr) : KPtr = kRdPtr s QS_BAR
// region u32 words hold values < 2^31 (sizes, states, geometry)
let qeR32 (s: KPtr) (o: int) : int = kRd32 (qeBar s) o
let qeW32 (s: KPtr) (o: int) (v: int) = kWr32 (qeBar s) o v
let qeR64 (s: KPtr) (o: int) : int64 = kRd64 (qeBar s) o
let qeW64 (s: KPtr) (o: int) (v: int64) = kWr64 (qeBar s) o v
let qePay (m: int) : KPtr = encPay m
let qeTicks (us: int) : int = us * (if tscPerUs > 0 then tscPerUs else 3000)

// "FSCQENC1" as a little-endian u64
let qeMagic () : int64 =
    70L ||| (83L <<< 8) ||| (67L <<< 16) ||| (81L <<< 24) ||| (69L <<< 32) ||| (78L <<< 40) ||| (67L <<< 48) ||| (49L <<< 56)

// BAR2 of an ivshmem-plain device (64-bit prefetchable), 0 if none
let qeBar2 (dev: int) : int64 =
    let lo = pciRead32 0 dev 0 0x18
    let hi = pciRead32 0 dev 0 0x1C
    ((int64 lo &&& 0xFFFFFFF0L) ||| (int64 hi <<< 32))

// Launcher side (PID 0): find an ivshmem-plain device whose BAR2 carries the
// magic; returns the (identity-mapped) BAR2 address or 0.
let encQemuFind () : KPtr =
    let mutable found = kptrNull
    let mutable dev = 0
    while dev < 32 && found = kptrNull do
        let id = pciRead32 0 dev 0 0x00
        if (id &&& 0xFFFF) = 0x1AF4 && ((id >>> 16) &&& 0xFFFF) = 0x1110 then
            let bar = kptrOf (qeBar2 dev)
            let cmd = pciRead16 0 dev 0 0x04
            if (cmd &&& 2) = 0 then pciWrite16 0 dev 0 0x04 (cmd ||| 2)
            if bar <> kptrNull && pageMapIdentityRange (kRaw bar) 4096 <> 0 then
                if kRd64 bar 0 = qeMagic () then
                    let size = kRd64 bar 16
                    if size > 0L && size < 0x40000000L && pageMapIdentityRange (kRaw bar) (int size) <> 0 then found <- bar
        dev <- dev + 1
    found

let qeSend (ring: int) (m: int) =
    if m > 0 then
        if ringTryWriteWake ring m = 0 then msgRelease m

let qeOpenReply (resp: int) (sid: int) (rc: int) (kbps: int) (qp: int) (prof: int) =
    let m = encMsgNew ENC_OPEN_REPLY_HDR
    if m > 0 then
        let mutable r = kStruct<EncOpenReply> (qePay m)
        r.Sid <- sid
        r.Backend <- ENC_BACKEND_QEMU
        r.Depth <- 3
        r.Profile <- prof
        r.RcMode <- rc
        r.BitrateKbps <- kbps
        r.Qp <- qp
        r.Pad <- 0
    qeSend resp m

let qeCaps (s: KPtr) (msg: int) =
    let mutable q = kStruct<EncCapsReq> (qePay msg)
    let resp = q.Resp
    let m = encMsgNew ENC_CAPS_HDR
    if m > 0 then
        let slot = qeR32 s 28 - 64
        let mutable c = kStruct<EncCaps> (qePay m)
        c.Backend <- ENC_BACKEND_QEMU
        c.Hw <- 1
        c.Profiles <- ENC_PROF_CBASE ||| ENC_PROF_MAIN ||| ENC_PROF_HIGH
        c.InFmts <- ENC_INFMT_BGRA ||| ENC_INFMT_NV12
        c.RcModes <- (1 <<< ENC_RC_CQP) ||| (1 <<< ENC_RC_CBR) ||| (1 <<< ENC_RC_VBR)
        // the frame slot bounds the size (BGRA): a square-ish bound
        c.MaxW <- (if slot >= 3840 * 2160 * 4 then 3840 elif slot >= 1920 * 1080 * 4 then 1920 else 1280)
        c.MaxH <- (if slot >= 3840 * 2160 * 4 then 2160 elif slot >= 1920 * 1080 * 4 then 1080 else 800)
        c.MaxFps <- 60
        c.MinQp <- 0
        c.MaxQp <- 51
        c.Depth <- 3
        c.MaxSess <- 1
    if resp <> 0 then qeSend resp m elif m > 0 then msgRelease m

// wait (polling, us) until the host state is `want`; 1 = reached
let qeWaitHost (s: KPtr) (want: int) (us: int) =
    let t0 = int64 (cpuRdtsc ())
    let lim = int64 us * int64 tscPerUs
    while qeR32 s 64 <> want && qeR32 s 64 <> 0 && int64 (cpuRdtsc ()) - t0 < lim do
        let _ = sync (Recv (qsG s QS_NAP)) (qeTicks QE_POLL_US)
        ()
    if qeR32 s 64 = want then 1 else 0

let qeOpen (s: KPtr) (msg: int) =
    let mutable o = kStruct<EncOpen> (qePay msg)
    let w = o.W
    let h = o.H
    let resp = o.Resp
    let fmt = o.InFmt
    let fbytes = if fmt = ENC_FMT_NV12 then w * h * 3 / 2 else w * h * 4
    let prof = if o.Profile = 0 then ENC_PROF_CBASE else o.Profile
    if qsG s QS_USED = 1 then qeOpenReply resp (-3) 0 0 0 0
    elif w < 16 || h < 16 || (w &&& 1) <> 0 || (h &&& 1) <> 0 || o.Req = 0 || o.Ev = 0 then
        qeOpenReply resp (-1) 0 0 0 0
    elif (fmt <> ENC_FMT_BGRA && fmt <> ENC_FMT_NV12) || fbytes > qeR32 s 28 - 64 || qeR32 s 64 = 0
         || o.RcMode < 0 || o.RcMode > ENC_RC_VBR || (o.RcMode <> ENC_RC_CQP && o.BitrateKbps <= 0) then
        qeOpenReply resp (-2) 0 0 0 0
    else
        let sess = qeR32 s 132 + 1
        qeW32 s 136 w
        qeW32 s 140 h
        qeW32 s 144 (if fmt = ENC_FMT_NV12 then w else w * 4)
        qeW32 s 148 fmt
        qeW32 s 152 (if o.FpsN > 0 then o.FpsN else 30)
        qeW32 s 156 (if o.FpsD > 0 then o.FpsD else 1)
        qeW32 s 160 o.RcMode
        qeW32 s 164 o.Qp
        qeW32 s 168 o.BitrateKbps
        qeW32 s 172 o.MaxKbps
        qeW32 s 176 o.Gop
        qeW32 s 180 prof
        qeW64 s 256 0L
        qeW64 s 328 (qeR64 s 320)       // AU ring: start empty
        qeW32 s 132 sess
        cpuMfence ()
        qeW32 s 128 1                   // open: the daemon starts ffmpeg
        qsS s QS_REQ o.Req
        if qeWaitHost s 2 QE_OPEN_WAIT_US = 0 || qeR32 s 72 <> sess then
            qeW32 s 128 0
            qsS s QS_REQ 0
            putS "[ENC] qemu: host daemon did not open the session\n"
            qeOpenReply resp (-2) 0 0 0 0
        else
            qsS s QS_USED 1
            qsS s QS_RESP resp
            qsS s QS_EV o.Ev
            qsS s QS_W w
            qsS s QS_H h
            qsS s QS_FMT fmt
            qsS s QS_SEQ 0
            qsS s QS_DONE 0
            qsS s QS_BYTES 0
            qsS s QS_SESSION sess
            qsS s QS_CLOSING 0
            qsS s QS_FBYTES fbytes
            putS "[ENC] qemu open "
            putd w
            putc 120
            putd h
            putS " rc="
            putd o.RcMode
            putS " kbps="
            putd o.BitrateKbps
            putS " qp="
            putd o.Qp
            nl ()
            qeOpenReply resp 0 o.RcMode o.BitrateKbps o.Qp prof

// a dropped frame: EncEvBits with Len -1 (the recorder counts it)
let qeDropEv (s: KPtr) (pts: int64) =
    let m = encMsgNew ENC_EV_BITS_HDR
    if m > 0 then
        let mutable r = kStruct<EncEvBits> (qePay m)
        r.Sid <- 0
        r.Seq <- -1
        r.Buf <- 0
        r.PtsUs <- pts
        r.Len <- -1
        r.Type <- 0
        r.Intra <- 0
        r.Inter <- 0
        r.Skip <- 0
        r.Qp <- 0
    qeSend (qsG s QS_EV) m

let qeFrame (s: KPtr) (msg: int) =
    let mutable f = kStruct<EncFrame> (qePay msg)
    let buf = f.Buf
    let w = qsG s QS_W
    let h = qsG s QS_H
    let fmt = f.Fmt
    let rowBytes = if fmt = ENC_FMT_NV12 then w else w * 4
    let rows = if fmt = ENC_FMT_NV12 then h * 3 / 2 else h
    let stride = f.Stride
    let pts = f.PtsUs
    let slots = qeR32 s 24
    let ok = f.Sid = 0 && f.W = w && f.H = h && fmt = qsG s QS_FMT && stride >= rowBytes && bufValid buf = 1
             && bufCap buf >= stride * rows
    let head = qeR64 s 256
    let free = if head - qeR64 s 264 < int64 slots then 1 else 0
    if ok && free = 1 && bufAddrK (bufH buf) <> kptrNull then
        let slot = qeR64 s 32 + (head % int64 slots) * int64 (qeR32 s 28)
        let dst = kAddL (qeBar s) slot
        kWr64 dst 0 (int64 (qsG s QS_SEQ))
        kWr64 dst 8 pts
        kWr32 dst 16 f.Flags
        kWr32 dst 20 (rowBytes * rows)
        let src = bufAddrK (bufH buf)
        let mutable y = 0
        while y < rows do
            kCopy (kAdd dst (64 + y * rowBytes)) (kAdd src (y * stride)) rowBytes
            y <- y + 1
        cpuMfence ()
        qeW64 s 256 (head + 1L)
        qsS s QS_SEQ (qsG s QS_SEQ + 1)
    else qeDropEv s pts
    if buf <> 0 && bufValid buf = 1 then bufRelease buf

// Deliver every complete AU record; returns the number delivered
let qeDrainAus (s: KPtr) =
    let auOff = qeR64 s 40
    let auSize = qeR64 s 48
    let mask32 = 0xFFFFFFFFL
    let mutable n = 0
    let mutable go = 1
    while go = 1 && qeR64 s 328 < qeR64 s 320 do
        let tail = qeR64 s 328
        let p = kAddL (qeBar s) (auOff + (tail % auSize))
        let lenL = int64 (kRd32 p 0) &&& mask32
        if lenL = mask32 then
            // wrap: skip to the next ring start
            qeW64 s 328 (tail + (auSize - (tail % auSize)))
        else
            let len = int lenL
            let typ = kRd32 p 4
            let pts = kRd64 p 16
            let qp = kRd32 p 24
            let ob = bufAlloc (if len > 0 then len else 1)
            let m = encMsgNew ENC_EV_BITS_HDR
            if ob = 0 || m = 0 then
                if ob <> 0 then bufRelease ob
                if m > 0 then msgRelease m
                go <- 0
            else
                kCopy (bufAddrK (bufH ob)) (kAdd p 32) len
                bufSetLen ob len
                let mutable r = kStruct<EncEvBits> (qePay m)
                r.Sid <- 0
                r.Seq <- qsG s QS_DONE
                r.Buf <- ob
                r.PtsUs <- pts
                r.Len <- len
                r.Type <- typ
                r.Intra <- 0
                r.Inter <- 0
                r.Skip <- 0
                r.Qp <- qp
                if ringTryWriteWake (qsG s QS_EV) m = 0 then
                    msgRelease m
                    bufRelease ob
                    go <- 0
                else
                    qeW64 s 328 (tail + int64 (32 + ((len + 7) / 8) * 8))
                    qsS s QS_DONE (qsG s QS_DONE + 1)
                    qsS s QS_BYTES (qsG s QS_BYTES + len)
                    n <- n + 1
    n

let qeEnd (s: KPtr) (reason: int) =
    let m = encMsgNew ENC_EV_END_HDR
    if m > 0 then
        let mutable r = kStruct<EncEvEnd> (qePay m)
        r.Sid <- 0
        r.Frames <- qsG s QS_DONE
        r.Bytes <- int64 (qsG s QS_BYTES)
        r.Reason <- reason
        r.Pad <- 0
    qeSend (qsG s QS_EV) m
    putS "[ENC] qemu close frames="
    putd (qsG s QS_DONE)
    putS " bytes="
    putd (qsG s QS_BYTES)
    nl ()
    qeW32 s 128 0
    qsS s QS_USED 0
    qsS s QS_REQ 0

// EncClose: tell the daemon (it flushes ffmpeg and sets host state 3), then
// deliver the remaining AUs and end the session
let qeClose (s: KPtr) =
    qeW32 s 128 2
    let t0 = int64 (cpuRdtsc ())
    let lim = int64 QE_CLOSE_WAIT_US * int64 tscPerUs
    while qeR32 s 64 <> 3 && int64 (cpuRdtsc ()) - t0 < lim do
        let _ = qeDrainAus s
        let _ = sync (Recv (qsG s QS_NAP)) (qeTicks QE_POLL_US)
        ()
    let _ = qeDrainAus s
    qeEnd s (if qeR32 s 64 = 3 then 0 else -1)

let qeHandle (s: KPtr) (msg: int) =
    if encMsgOk msg ENC_FRAME_HDR = 1 then qeFrame s msg
    elif encMsgOk msg ENC_SET_RATE_HDR = 1 then
        let mutable r = kStruct<EncSetRate> (qePay msg)
        // the daemon re-reads rc / kbps / qp at its next frame
        qeW32 s 160 r.RcMode
        qeW32 s 164 r.Qp
        qeW32 s 168 r.BitrateKbps
        qeW32 s 172 r.MaxKbps
    elif encMsgOk msg ENC_CLOSE_HDR = 1 then qeClose s
    msgRelease msg

// The encoder proc.  conn: connect ring; bar: the shared region (encQemuFind).
let encQemuProc (conn: int) (bar: KPtr) (nap: int) =
    let s = pageAllocK ()
    kZero s 4096
    kWrPtr s QS_BAR bar
    qsS s QS_NAP nap
    putS "[ENC] qemu encoder up (host daemon state="
    putd (qeR32 s 64)
    putS ")\n"
    let mutable run = 1
    while run = 1 do
        let req = qsG s QS_REQ
        let busy = if qsG s QS_USED = 1 && qsG s QS_DONE < qsG s QS_SEQ then 1 else 0
        let tmo = if busy = 1 then qeTicks QE_POLL_US else 0
        let v =
            if qsG s QS_USED = 1 then sync (Choose(Recv conn, Wrap(Recv req, fun m -> -2 - m))) tmo
            else sync (Recv conn) 0
        if v <> NOT_READY then
            // second ring tagged -2 - m (msg handles >= 0, NOT_READY = -1)
            if v <= -2 then qeHandle s (-2 - v)
            elif v > 0 then
                if encMsgOk v ENC_OPEN_HDR = 1 then qeOpen s v
                elif encMsgOk v ENC_CAPS_REQ_HDR = 1 then qeCaps s v
                msgRelease v
        if qsG s QS_USED = 1 then
            let _ = qeDrainAus s
            ()
