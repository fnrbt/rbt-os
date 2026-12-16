[<AutoOpen>]
module Recorder

// ============================================================================
// Screen recorder proc (track E).
//   compositor (capture grant) --CompEvCaptureFrame(buf)--> recorder
//   recorder --EncFrame(buf)--> encoder proc --EncEvBits(buf)--> recorder
//   recorder --VFS_WRITE--> VFS/JFS (file "screen.h264", Annex-B)
// The recorder holds no pixels: a frame buf's reference goes from the
// compositor straight to the encoder; bitstream bufs are written out and
// released.  At most RC_INFLIGHT frames wait in the encoder; beyond that a
// frame is dropped (counted) instead of queueing without bound.
// Everything it talks to comes by spawn argument from the launcher: the
// granted compositor rings, the connect rings of the encoder procs (one per
// backend: sw, vdenc, vcn, ...), and a ring on which storage hands over the
// VFS ring pair (storageInitOut).  The recorder knows only the encoder
// protocol: it asks every encoder for EncCaps and picks one by capability
// (size, input format, rate-control mode), preferring hardware unless the
// launcher names a backend.  Nothing vendor-specific lives here.
// ============================================================================

let RC_INFLIGHT = 3
let REC_FMT_NV12 = 3  // capture in NV12 (compositor converts, e.g. on the GPU): ENC_FMT_NV12
// state page
let RS_VREQ = 0
let RS_VRESP = 8
let RS_INO = 16
let RS_FOFF = 24      // file bytes written
let RS_FRAMES = 32    // bitstream frames written
let RS_SENT = 40      // frames sent to the encoder
let RS_DROP = 48      // dropped by the recorder
let RS_CDROP = 56     // dropped by the source (reported)
let RS_ENCREQ = 64
let RS_ENCRESP = 72
let RS_ENCEV = 80
let RS_ERR = 88
let RS_IDR = 96
let RS_ENDED = 104
let RS_W = 112
let RS_H = 120
let RS_INO2 = 128     // screen.mp4
let RS_FOFF2 = 136
let RS_MP4ST = 144    // buf: mp4 sample table
let RS_MP4TMP = 152   // buf: AVCC / moov scratch
let RS_MP4DATA = 160  // file offset of the first sample
let RS_BACKEND = 168  // EncCaps.Backend of the chosen encoder
let RS_ENCCONN = 176
let RS_SINK = 184     // 0: files via VFS; else an I/O port (16550 THR) taking a record stream
let RS_NEXTINO = 192

let rsG (s: int) (o: int) = ptrRead64 (s + o)
let rsS (s: int) (o: int) (v: int) = ptrWrite64 (s + o) v

// Record-stream sink (export path for machines without a writable disk, e.g.
// a QEMU desktop demo): each file op becomes a record on a byte port the
// host captures (chardev file):  "FSRC" op(1) ino(4) off(4) len(4) bytes,
// little-endian; op 1 = create (bytes = name), op 2 = write.  The host's
// harness/h264/sink_extract.py rebuilds the files.
let recSinkByte (s: int) (v: int) = portOut8 (rsG s RS_SINK) (v &&& 255)
let recSinkI32 (s: int) (v: int) =
    recSinkByte s v
    recSinkByte s (v >>> 8)
    recSinkByte s (v >>> 16)
    recSinkByte s (v >>> 24)
let recSinkRec (s: int) (op: int) (ino: int) (off: int) (addr: int) (n: int) =
    recSinkByte s 70
    recSinkByte s 83
    recSinkByte s 82
    recSinkByte s 67
    recSinkByte s op
    recSinkI32 s ino
    recSinkI32 s off
    recSinkI32 s n
    let mutable i = 0
    while i < n do
        recSinkByte s (ptrRead8 (addr + i))
        i <- i + 1

let recVfsCall (s: int) (m: int) =
    let _ = ringTryWriteWake (rsG s RS_VREQ) m
    sync (Recv (rsG s RS_VRESP)) 0

// VFS_CREATE (op 4) of a file in the root (ino 1) of mount 0; returns ino or 0
let recCreate (s: int) (name: string) (n: int) =
    let m = if rsG s RS_SINK <> 0 then 0 else msgAlloc (20 + n)
    if rsG s RS_SINK <> 0 then
        let ino = rsG s RS_NEXTINO + 2
        rsS s RS_NEXTINO (ino - 1)
        recSinkRec s 1 ino 0 (objAddr name + 16) n
        ino
    elif m = 0 then 0
    else
        msgWriteI32 m 0 4
        msgWriteI32 m 4 0
        msgWriteI32 m 8 1
        msgWriteI32 m 12 n
        msgWriteI32 m 16 1
        memCopy (msgPayload m + 20) (objAddr name + 16) n
        let r = recVfsCall s m
        let ino = if r > 0 && msgReadI32 r 0 = 1 then msgReadI32 r 4 else 0
        if r > 0 then msgRelease r
        ino

// write n bytes at addr to file ino at offset off (VFS_WRITE op 3, 16 KiB per request)
let recWrite (s: int) (ino: int) (off0: int) (addr: int) (n: int) =
    let mutable off = if rsG s RS_SINK <> 0 then n else 0
    if rsG s RS_SINK <> 0 then recSinkRec s 2 ino off0 addr n
    while off < n && rsG s RS_ERR = 0 do
        let k = if n - off > 16384 then 16384 else n - off
        let m = msgAlloc (20 + k)
        if m = 0 then rsS s RS_ERR 1
        else
            msgWriteI32 m 0 3
            msgWriteI32 m 4 0
            msgWriteI32 m 8 ino
            msgWriteI32 m 12 (off0 + off)
            msgWriteI32 m 16 k
            memCopy (msgPayload m + 20) (addr + off) k
            let r = recVfsCall s m
            let wr = if r > 0 && msgReadI32 r 0 = 1 then msgReadI32 r 4 else -1
            if r > 0 then msgRelease r
            if wr <> k then rsS s RS_ERR 2
        off <- off + k

// append to screen.h264
let recAppend (s: int) (addr: int) (n: int) =
    recWrite s (rsG s RS_INO) (rsG s RS_FOFF) addr n
    if rsG s RS_ERR = 0 then rsS s RS_FOFF (rsG s RS_FOFF + n)

// MP4 side: sample (AVCC) appended to screen.mp4's mdat
let recMp4Sample (s: int) (addr: int) (n: int) (pts: int) (idr: int) =
    let st = bufAddr (rsG s RS_MP4ST)
    let tmp = rsG s RS_MP4TMP
    if st <> 0 && bufCap tmp >= n + 64 then
        let k = mp4FromAnnexB st addr n (bufAddr tmp)
        recWrite s (rsG s RS_INO2) (rsG s RS_FOFF2) (bufAddr tmp) k
        if rsG s RS_ERR = 0 then
            rsS s RS_FOFF2 (rsG s RS_FOFF2 + k)
            mp4AddSample st k pts idr

let recMp4Begin (s: int) (w: int) (h: int) (fps: int) =
    let sb = bufAlloc (mp4StateBytes 16384)
    let tb = bufAlloc 2097152
    rsS s RS_MP4ST sb
    rsS s RS_MP4TMP tb
    if sb <> 0 && tb <> 0 then
        mp4Init (bufAddr sb) w h fps 16384
        let n = mp4Head (bufAddr sb) (bufAddr tb)
        recWrite s (rsG s RS_INO2) 0 (bufAddr tb) n
        rsS s RS_FOFF2 n
        rsS s RS_MP4DATA n
    else rsS s RS_ERR 4

let recMp4End (s: int) =
    let sb = rsG s RS_MP4ST
    let tb = rsG s RS_MP4TMP
    if sb <> 0 && tb <> 0 && rsG s RS_ERR = 0 then
        let st = bufAddr sb
        let t = bufAddr tb
        if mp4MoovBytes st <= bufCap tb then
            let n = mp4Moov st t (rsG s RS_MP4DATA)
            recWrite s (rsG s RS_INO2) (rsG s RS_FOFF2) t n
            rsS s RS_FOFF2 (rsG s RS_FOFF2 + n)
            // patch the mdat size
            let ms = mp4MdatSize st
            ptrWrite8 t ((ms >>> 24) &&& 255)
            ptrWrite8 (t + 1) ((ms >>> 16) &&& 255)
            ptrWrite8 (t + 2) ((ms >>> 8) &&& 255)
            ptrWrite8 (t + 3) (ms &&& 255)
            recWrite s (rsG s RS_INO2) MP4_MDAT_OFF t 4
        else rsS s RS_ERR 5
    if sb <> 0 then bufRelease sb
    if tb <> 0 then bufRelease tb
    rsS s RS_MP4ST 0
    rsS s RS_MP4TMP 0

let recBits (s: int) (m: int) =
    if encMsgOk m ENC_EV_BITS_HDR = 1 then
        let mutable b = structAt<EncEvBits> (msgPayload m)
        let buf = (int b.Buf)
        let len = b.Len
        if b.Type = 1 then rsS s RS_IDR (rsG s RS_IDR + 1)
        if len > 0 && bufValid buf = 1 && bufLen buf >= len then
            recAppend s (bufAddr buf) len
            recMp4Sample s (bufAddr buf) len (int b.PtsUs) (if b.Type = 1 then 1 else 0)
            putS "[REC] F "
            putd (rsG s RS_FRAMES)
            putS " pts="
            putd (int b.PtsUs)
            putS " len="
            putd len
            putS " type="
            putd b.Type
            putS " mbs="
            putd b.Intra
            putc 47
            putd b.Inter
            putc 47
            putd b.Skip
            putS " qp="
            putd b.Qp
            nl ()
            rsS s RS_FRAMES (rsG s RS_FRAMES + 1)
        else rsS s RS_ERR 3
        if buf <> 0 && bufValid buf = 1 then bufRelease buf
    elif encMsgOk m ENC_EV_END_HDR = 1 then rsS s RS_ENDED 1
    msgRelease m

let recFrame (s: int) (m: int) =
    if compMsgOk (msgPayload m) COMP_EV_CAPTURE_FRAME_HDR = 1 then
        let mutable f = structAt<CompEvCaptureFrame> (msgPayload m)
        let buf = (int f.Buf)
        rsS s RS_CDROP (rsG s RS_CDROP + f.Dropped)
        if rsG s RS_SENT - rsG s RS_FRAMES >= RC_INFLIGHT || f.W <> rsG s RS_W || f.H <> rsG s RS_H then
            if bufValid buf = 1 then bufRelease buf
            rsS s RS_DROP (rsG s RS_DROP + 1)
        else
            let e = encMsgNew ENC_FRAME_HDR
            if e = 0 then
                if bufValid buf = 1 then bufRelease buf
                rsS s RS_DROP (rsG s RS_DROP + 1)
            else
                let mutable q = structAt<EncFrame> (msgPayload e)
                q.Sid <- 0
                q.Fmt <- (if f.Fmt = REC_FMT_NV12 then ENC_FMT_NV12 else ENC_FMT_BGRA)
                q.Buf <- int64 (buf)
                q.PtsUs <- int64 ((int f.PtsUs))
                q.W <- f.W
                q.H <- f.H
                q.Stride <- f.Stride
                q.Flags <- 0
                q.Dx <- f.Dx
                q.Dy <- f.Dy
                q.Dw <- f.Dw
                q.Dh <- f.Dh
                if ringTryWriteWake (rsG s RS_ENCREQ) e = 1 then rsS s RS_SENT (rsG s RS_SENT + 1)
                else
                    msgRelease e
                    if bufValid buf = 1 then bufRelease buf
                    rsS s RS_DROP (rsG s RS_DROP + 1)
    msgRelease m

// wait for one msg on ring (long timeout); 0 on timeout
let recWait (ring: int) (us: int) =
    let v = sync (Recv ring) (us * (if tscPerUs > 0 then tscPerUs else 3000))
    if v = NOT_READY then 0 else v

let recSay (what: string) (v: int) =
    putS "[REC] "
    putS what
    putd v
    nl ()

// Launch config (a page the launcher fills; read once at start):
// comp*: the granted compositor rings; encConn: encoder connect ring;
// vfsOut: storage hands vReq, vResp on it; done: RecEvDone goes here (0 none);
// record `frames` frames of w x h at fps.
let RC_COMPREQ = 0
let RC_COMPRESP = 8
let RC_COMPEV = 16
let RC_NENC = 24      // encoder procs: count, connect rings at RC_ENC0 + 8 i
let RC_VFSOUT = 32
let RC_DONE = 40
let RC_W = 48
let RC_H = 56
let RC_FPS = 64
let RC_FRAMES = 72
let RC_PREF = 80      // backend id to use if offered, 0 = best (hardware first)
let RC_RCMODE = 88    // ENC_RC_*
let RC_KBPS = 96      // CBR / VBR target
let RC_SINK = 104     // 0: write files via VFS (vfsOut); else a record-stream I/O port
let RC_COMPMODE = 112 // 0: rings come with a CompGrant (wait CompConnectReply); 1: already connected
let RC_INFMT = 120    // capture format asked for: 0 / COMP_FMT_ARGB8888PM, or REC_FMT_NV12
let RC_ENC0 = 128
let RC_MAXENC = 8

// Backend name for the log (ids are the protocol's ENC_BACKEND_*)
let recBackendName (b: int) =
    if b = ENC_BACKEND_SW then "sw" elif b = ENC_BACKEND_VDENC then "vdenc" elif b = ENC_BACKEND_VCN then "vcn" elif b = ENC_BACKEND_QEMU then "qemu" else "?"

// Ask encoder `conn` for its caps (reply on the recorder's encoder Resp
// ring); returns a score (< 0 = unusable): +100 the preferred backend,
// +10 hardware.
let recEncScore (s: int) (conn: int) (w: int) (h: int) (fps: int) (pref: int) (rcm: int) (fmtBit: int) =
    let m = encMsgNew ENC_CAPS_REQ_HDR
    if m = 0 then -1
    else
        let mutable q = structAt<EncCapsReq> (msgPayload m)
        q.Resp <- int64 (rsG s RS_ENCRESP)
        q.Pid <- getMyPid ()
        q.Pad <- 0
        if ringTryWriteWake conn m = 0 then
            msgRelease m
            -1
        else
            let r = recWait (rsG s RS_ENCRESP) 5000000
            let mutable sc = -1
            if r <> 0 && encMsgOk r ENC_CAPS_HDR = 1 then
                let mutable c = structAt<EncCaps> (msgPayload r)
                let fits = c.MaxW >= w && c.MaxH >= h && (c.InFmts &&& fmtBit) <> 0
                           && (c.RcModes &&& (1 <<< rcm)) <> 0 && (c.MaxFps = 0 || c.MaxFps >= fps)
                if fits then
                    sc <- (if c.Backend = pref then 100 else 0) + (if c.Hw = 1 then 10 else 0)
                    if sc >= 0 then rsS s RS_BACKEND c.Backend
                putS "[REC] encoder "
                putS (recBackendName c.Backend)
                putS " hw="
                putd c.Hw
                putS (if fits then " usable\n" else " unusable\n")
            if r <> 0 then msgRelease r
            sc

// Pick the encoder: highest score; sets RS_ENCCONN / RS_BACKEND, 0 = none
let recPickEncoder (s: int) (cfg: int) (w: int) (h: int) (fps: int) =
    let n = ptrRead64 (cfg + RC_NENC)
    let pref = ptrRead64 (cfg + RC_PREF)
    let rcm = ptrRead64 (cfg + RC_RCMODE)
    let mutable best = -1
    let mutable bestB = 0
    let mutable i = 0
    while i < n && i < RC_MAXENC do
        let conn = ptrRead64 (cfg + RC_ENC0 + 8 * i)
        let fb = if ptrRead64 (cfg + RC_INFMT) = REC_FMT_NV12 then ENC_INFMT_NV12 else ENC_INFMT_BGRA
        let sc = recEncScore s conn w h fps pref rcm fb
        if sc > best then
            best <- sc
            bestB <- rsG s RS_BACKEND
            rsS s RS_ENCCONN conn
        i <- i + 1
    rsS s RS_BACKEND bestB
    if best < 0 then 0 else rsG s RS_ENCCONN

let recorderProc (cfg: int) =
    let compReq = ptrRead64 (cfg + RC_COMPREQ)
    let compResp = ptrRead64 (cfg + RC_COMPRESP)
    let compEv = ptrRead64 (cfg + RC_COMPEV)
    let vfsOut = ptrRead64 (cfg + RC_VFSOUT)
    let doneRing = ptrRead64 (cfg + RC_DONE)
    let w = ptrRead64 (cfg + RC_W)
    let h = ptrRead64 (cfg + RC_H)
    let fps = ptrRead64 (cfg + RC_FPS)
    let frames = ptrRead64 (cfg + RC_FRAMES)
    let s = pageAlloc ()
    memzero s 4096
    rsS s RS_W w
    rsS s RS_H h
    rsS s RS_SINK (ptrRead64 (cfg + RC_SINK))
    let mutable rc = 0
    // 1. storage (may take long: the storage self-test runs first)
    if rsG s RS_SINK = 0 then
        let vq = recWait vfsOut 600000000
        let vr = if vq <> 0 then recWait vfsOut 1000000 else 0
        rsS s RS_VREQ vq
        rsS s RS_VRESP vr
        if vq = 0 || vr = 0 then rc <- -1
    if rc = 0 then
        rsS s RS_INO (recCreate s "screen.h264" 11)
        rsS s RS_INO2 (recCreate s "screen.mp4" 10)
        if rsG s RS_INO = 0 || rsG s RS_INO2 = 0 then rc <- -2
        else recMp4Begin s w h fps
    recSay "file ino=" (rsG s RS_INO)
    // 2. compositor connection (CompGrant reply) and encoder session
    if rc = 0 && ptrRead64 (cfg + RC_COMPMODE) = 0 then
        let cr = recWait compResp 30000000
        if cr = 0 || compMsgOk (msgPayload cr) COMP_CONNECT_REPLY_HDR = 0 then rc <- -3
        if cr <> 0 then msgRelease cr
    if rc = 0 then
        rsS s RS_ENCREQ (ringCreate 16)
        rsS s RS_ENCRESP (ringCreate 16)
        rsS s RS_ENCEV (ringCreate 16)
        let encConn = recPickEncoder s cfg w h fps
        let m = if encConn = 0 then 0 else encMsgNew ENC_OPEN_HDR
        if m = 0 then rc <- -4
        else
            let mutable o = structAt<EncOpen> (msgPayload m)
            o.Pid <- getMyPid ()
            o.Flags <- 0
            o.Req <- int64 (rsG s RS_ENCREQ)
            o.Resp <- int64 (rsG s RS_ENCRESP)
            o.Ev <- int64 (rsG s RS_ENCEV)
            o.W <- w
            o.H <- h
            o.FpsN <- fps
            o.FpsD <- 1
            o.Qp <- 26
            o.Gop <- fps * 2
            o.Profile <- 0
            o.InFmt <- (if ptrRead64 (cfg + RC_INFMT) = REC_FMT_NV12 then ENC_FMT_NV12 else ENC_FMT_BGRA)
            o.RcMode <- ptrRead64 (cfg + RC_RCMODE)
            o.BitrateKbps <- ptrRead64 (cfg + RC_KBPS)
            o.MaxKbps <- 0
            o.Pad <- 0
            let _ = ringTryWriteWake encConn m
            let r = recWait (rsG s RS_ENCRESP) 30000000
            if r = 0 || encMsgOk r ENC_OPEN_REPLY_HDR = 0 then rc <- -4
            else
                let mutable q = structAt<EncOpenReply> (msgPayload r)
                if q.Sid < 0 then rc <- -5
                else
                    putS "[REC] encoder "
                    putS (recBackendName q.Backend)
                    putS " rc="
                    putd q.RcMode
                    putS " kbps="
                    putd q.BitrateKbps
                    putS " qp="
                    putd q.Qp
                    nl ()
            if r <> 0 then msgRelease r
    // 3. start capture
    if rc = 0 then
        let m = msgAlloc COMP_CAPTURE_START_SIZE
        let p = compMsgInit (msgPayload m) COMP_CAPTURE_START_HDR
        let mutable q = structAt<CompCaptureStart> p
        q.Out <- 0
        q.FpsCap <- fps
        q.X <- 0
        q.Y <- 0
        q.W <- w
        q.H <- h
        q.Fmt <- (if ptrRead64 (cfg + RC_INFMT) = REC_FMT_NV12 then REC_FMT_NV12 else COMP_FMT_ARGB8888PM)
        q.Depth <- 3
        let _ = ringTryWriteWake compReq m
        let r = recWait compResp 30000000
        if r = 0 then rc <- -6
        else
            let mutable a = structAt<CompReply> (msgPayload r)
            if a.Rc < 0 then rc <- -7
            msgRelease r
    recSay "started rc=" rc
    // 4. record
    // Target = frames encoded.  Frames that arrive while the encoder is
    // behind are dropped (real-time capture), so a slow backend (SW under
    // TCG) records the same frame count over a longer wall time.
    let encEv = rsG s RS_ENCEV
    while rc = 0 && rsG s RS_FRAMES < frames && rsG s RS_ERR = 0 do
        let v = sync (Choose(Recv compEv, Wrap(Recv encEv, fun m -> m ||| (1 <<< 40)))) 0
        if v <> NOT_READY then
            if (v >>> 40) = 1 then recBits s (v &&& ((1 <<< 40) - 1))
            elif v > 0 then
                if rsG s RS_SENT < frames then recFrame s v
                else
                    // past the target: release the frame
                    if compMsgOk (msgPayload v) COMP_EV_CAPTURE_FRAME_HDR = 1 then
                        let mutable f = structAt<CompEvCaptureFrame> (msgPayload v)
                        let b = (int f.Buf)
                        if bufValid b = 1 then bufRelease b
                    msgRelease v
    // 5. stop capture, drain the encoder
    if rc = 0 then
        let m = msgAlloc COMP_CAPTURE_STOP_SIZE
        let p = compMsgInit (msgPayload m) COMP_CAPTURE_STOP_HDR
        let mutable q = structAt<CompCaptureStop> p
        q.Cap <- 0
        let _ = ringTryWriteWake compReq m
        let c = encMsgNew ENC_CLOSE_HDR
        let _ = ringTryWriteWake (rsG s RS_ENCREQ) c
        while rsG s RS_ENDED = 0 do
            let v = recWait encEv 60000000
            if v = 0 then rsS s RS_ENDED 1
            else recBits s v
        recMp4End s
        if rsG s RS_ERR <> 0 then rc <- -10 - rsG s RS_ERR
    // drain anything the compositor still sent (releases buf refs)
    let mutable dm = ringTryRead compEv
    while dm <> NOT_READY do
        if dm > 0 then
            if compMsgOk (msgPayload dm) COMP_EV_CAPTURE_FRAME_HDR = 1 then
                let mutable f = structAt<CompEvCaptureFrame> (msgPayload dm)
                let b = (int f.Buf)
                if bufValid b = 1 then bufRelease b
            msgRelease dm
        dm <- ringTryRead compEv
    putS "[REC] DONE rc="
    putd rc
    putS " frames="
    putd (rsG s RS_FRAMES)
    putS " idr="
    putd (rsG s RS_IDR)
    putS " bytes="
    putd (rsG s RS_FOFF)
    putS " dropped="
    putd (rsG s RS_DROP + rsG s RS_CDROP)
    putS " backend="
    putS (recBackendName (rsG s RS_BACKEND))
    putS " mp4="
    putd (rsG s RS_FOFF2)
    putS " file=screen.h264\n"
    let d = encMsgNew REC_EV_DONE_HDR
    if d > 0 then
        let mutable r = structAt<RecEvDone> (msgPayload d)
        r.Rc <- rc
        r.Frames <- rsG s RS_FRAMES
        r.Bytes <- int64 (rsG s RS_FOFF)
        r.Dropped <- rsG s RS_DROP + rsG s RS_CDROP
        r.Backend <- rsG s RS_BACKEND
        if doneRing = 0 || ringTryWriteWake doneRing d = 0 then msgRelease d

// fw_cfg opt/fsc/record value: "1" (CQP 26), "c<kbps>" (CBR), "v<kbps>"
// (VBR); an optional trailing "@<backend id>" names the encoder to prefer.
// Writes RC_RCMODE / RC_KBPS / RC_PREF into cfg.
let recParseOpt (key: int) (cfg: int) =
    fwcfgSel key
    let c0 = fwcfgByte ()
    let mode = if c0 = 99 then ENC_RC_CBR elif c0 = 118 then ENC_RC_VBR else ENC_RC_CQP
    let mutable kbps = 0
    let mutable pref = 0
    let mutable inPref = 0
    let mutable i = 0
    let mutable go = 1
    while go = 1 && i < 24 do
        let c = fwcfgByte ()
        if c >= 48 && c <= 57 then
            if inPref = 1 then pref <- pref * 10 + c - 48 else kbps <- kbps * 10 + c - 48
        elif c = 64 then inPref <- 1
        else go <- 0
        i <- i + 1
    // "1" alone is CQP; the digit is not a bitrate
    ptrWrite64 (cfg + RC_RCMODE) mode
    ptrWrite64 (cfg + RC_KBPS) (if mode = ENC_RC_CQP then 0 else kbps)
    ptrWrite64 (cfg + RC_PREF) pref

// Launcher (kernel.fs, PID 0): fw_cfg opt/fsc/record = record test.
// vfsOut is the ring given to storageInitOut.  Starts one encoder proc per
// backend this machine has (sw everywhere; qemu when the qemuenc ivshmem
// region is present; vdenc / vcn once their GT
// services offer an encode engine) and gives the recorder their connect
// rings; the recorder chooses by EncCaps.
let recBoot (vfsOut: int) =
    let key = fwcfgFind "opt/fsc/record"
    if key <> 0 then
        let capCtl = ringCreate 16
        let cReq = ringCreate 16
        let cResp = ringCreate 16
        let cEv = ringCreate 64
        let encConn = ringCreate 16
        let capPid = spawn (fun () -> capStubProc capCtl)
        let encPid = spawn (fun () -> encSwProc encConn)
        let cfg = pageAlloc ()
        memzero cfg 4096
        ptrWrite64 (cfg + RC_NENC) 1
        ptrWrite64 (cfg + RC_ENC0) encConn
        // stock QEMU with the qemuenc ivshmem region: the paravirtual encoder
        let qbar = encQemuFind ()
        if qbar <> 0 then
            let qConn = ringCreate 16
            let qNap = ringCreate 2
            let qPid = spawn (fun () -> encQemuProc qConn qbar qNap)
            ptrWrite64 (cfg + RC_NENC) 2
            ptrWrite64 (cfg + RC_ENC0 + 8) qConn
            putS "[REC] qemu encoder pid="
            putd qPid
            nl ()
        recParseOpt key cfg
        ptrWrite64 (cfg + RC_COMPREQ) cReq
        ptrWrite64 (cfg + RC_COMPRESP) cResp
        ptrWrite64 (cfg + RC_COMPEV) cEv
        ptrWrite64 (cfg + RC_VFSOUT) vfsOut
        ptrWrite64 (cfg + RC_DONE) 0
        ptrWrite64 (cfg + RC_W) 320
        ptrWrite64 (cfg + RC_H) 240
        ptrWrite64 (cfg + RC_FPS) 10
        ptrWrite64 (cfg + RC_FRAMES) 30
        let recPid = spawn (fun () -> recorderProc cfg)
        // grant capture to the recorder (control ring: only we hold it)
        let g = msgAlloc COMP_GRANT_SIZE
        let p = compMsgInit (msgPayload g) COMP_GRANT_HDR
        let mutable q = structAt<CompGrant> p
        q.Pid <- recPid
        q.Caps <- COMP_CAP_CAPTURE
        q.Req <- int64 (cReq)
        q.Resp <- int64 (cResp)
        q.Ev <- int64 (cEv)
        let _ = ringTryWriteWake capCtl g
        putS "[REC] boot cap="
        putd capPid
        putS " enc="
        putd encPid
        putS " rec="
        putd recPid
        nl ()
