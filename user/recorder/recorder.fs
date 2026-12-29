[<AutoOpen>]
module Recorder

// ============================================================================
// Screen recorder proc (track E).
//   compositor --bounded read-only capture region--> recorder
//   recorder --EncFrame(buf)--> encoder service --EncEvBits(buf)--> recorder
//   recorder --VFS_WRITE--> VFS/JFS (file "screen.h264", Annex-B)
// The recorder copies only accepted frames into encoder-owned buffers; no
// compositor buffer handle or framebuffer address reaches the encoder.
// At most RC_INFLIGHT frames wait in the encoder; beyond that a
// frame is dropped (counted) instead of queueing without bound.
// Everything it talks to comes by spawn argument from the launcher: the
// granted capture endpoints, the encoder connect ring, and a ring on which
// storage hands over the VFS ring pair (storageInitOut).
// ============================================================================

let RC_INFLIGHT = 3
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
let RS_LIMIT = 168    // in-flight frame count accepted by the encoder

let rsG (s: KPtr) (o: int) = int (kRd64 s (o * 1<bytes>))
let rsS (s: KPtr) (o: int) (v: int) = kWr64 s (o * 1<bytes>) (int64 v)

// wait for one msg on ring; 0 on timeout
let recWait (ring: int) (us: int64<us>) =
    let v = syncUntil (Recv ring) (deadlineInUs us)
    if v = NOT_READY then 0 else v

let recVfsCall (s: KPtr) (m: int) =
    if ringTryWriteWake (rsG s RS_VREQ) m = 1 then recWait (rsG s RS_VRESP) 30000000L<us>
    else
        msgRelease m
        0

// VFS_CREATE (op 4) of a file in the root (ino 1) of mount 0; returns ino or 0
let recCreate (s: KPtr) (name: string) =
    let n = int (strByteLen name)
    let m = msgAlloc (20 + n)
    if m = 0 then 0
    else
        msgWriteI32 m 0 4
        msgWriteI32 m 4 0
        msgWriteI32 m 8 1
        msgWriteI32 m 12 n
        msgWriteI32 m 16 1
        strCopyBytes name (kAdd (msgPayloadK m) 20<bytes>) (n * 1<bytes>) |> ignore
        let r = recVfsCall s m
        let ino = if r > 0 && msgReadI32 r 0 = 1 then msgReadI32 r 4 else 0
        if r > 0 then msgRelease r
        ino

// write n bytes at addr to file ino at offset off (VFS_WRITE op 3, 16 KiB per request)
let recWrite (s: KPtr) (ino: int) (off0: int64) (addr: KPtr) (n: int) =
    let mutable off = 0
    while off < n && rsG s RS_ERR = 0 do
        let k = if n - off > 16384 then 16384 else n - off
        let m = msgAlloc (24 + k)
        if m = 0 then rsS s RS_ERR 1
        else
            vfsRangeHeader m 3 0 ino (off0 + int64 off) k
            kCopy (kAdd (msgPayloadK m) 24<bytes>) (kAdd addr (off * 1<bytes>)) (k * 1<bytes>)
            let r = recVfsCall s m
            let wr = if r > 0 && msgReadI32 r 0 = 1 then msgReadI32 r 4 else -1
            if r > 0 then msgRelease r
            if wr <> k then rsS s RS_ERR 2
        off <- off + k

// append to screen.h264
let recAppend (s: KPtr) (addr: KPtr) (n: int) =
    let off = kRd64 s (RS_FOFF * 1<bytes>)
    recWrite s (rsG s RS_INO) off addr n
    if rsG s RS_ERR = 0 then kWr64 s (RS_FOFF * 1<bytes>) (off + int64 n)

// MP4 side: sample (AVCC) appended to screen.mp4's mdat
let recMp4Sample (s: KPtr) (addr: KPtr) (n: int) (pts: int64<us>) (idr: int) =
    let st = bufAddrPtr (rsG s RS_MP4ST)
    let tmp = rsG s RS_MP4TMP
    if not (kIsNull st) && bufCap tmp >= n + 64 then
        let dst = bufAddrPtr tmp
        let k = mp4FromAnnexB st addr n dst
        let off = kRd64 s (RS_FOFF2 * 1<bytes>)
        recWrite s (rsG s RS_INO2) off dst k
        if rsG s RS_ERR = 0 then
            kWr64 s (RS_FOFF2 * 1<bytes>) (off + int64 k)
            mp4AddSample st k pts idr
    else rsS s RS_ERR 4

let recMp4Begin (s: KPtr) (w: int) (h: int) (fps: int) =
    let sb = bufAlloc (mp4StateBytes 16384)
    let tb = bufAlloc 2097152
    rsS s RS_MP4ST sb
    rsS s RS_MP4TMP tb
    if sb <> 0 && tb <> 0 then
        mp4Init (bufAddrPtr sb) w h fps 16384
        let n = mp4Head (bufAddrPtr sb) (bufAddrPtr tb)
        recWrite s (rsG s RS_INO2) 0L (bufAddrPtr tb) n
        rsS s RS_FOFF2 n
        rsS s RS_MP4DATA n
    else rsS s RS_ERR 4

let recMp4End (s: KPtr) =
    let sb = rsG s RS_MP4ST
    let tb = rsG s RS_MP4TMP
    if sb <> 0 && tb <> 0 && rsG s RS_ERR = 0 then
        let st = bufAddrPtr sb
        let t = bufAddrPtr tb
        if mp4MoovBytes st <= bufCap tb then
            let n = mp4Moov st t (rsG s RS_MP4DATA)
            let dst = bufAddrPtr tb
            let off = kRd64 s (RS_FOFF2 * 1<bytes>)
            recWrite s (rsG s RS_INO2) off dst n
            if rsG s RS_ERR = 0 then kWr64 s (RS_FOFF2 * 1<bytes>) (off + int64 n)
            // patch the mdat size
            let ms = mp4MdatSize st
            kWr8 dst 0<bytes> ((ms >>> 24) &&& 255)
            kWr8 dst 1<bytes> ((ms >>> 16) &&& 255)
            kWr8 dst 2<bytes> ((ms >>> 8) &&& 255)
            kWr8 dst 3<bytes> (ms &&& 255)
            recWrite s (rsG s RS_INO2) (int64 MP4_MDAT_OFF) dst 4
        else rsS s RS_ERR 5
    if sb <> 0 then bufRelease sb
    if tb <> 0 then bufRelease tb
    rsS s RS_MP4ST 0
    rsS s RS_MP4TMP 0

let recBits (s: KPtr) (m: int) =
    if encMsgOk m ENC_EV_BITS_HDR = 1 then
        let mutable b = kStruct<EncEvBits> (msgPayloadK m)
        let buf = (int b.Buf)
        let len = b.Len
        let held = bufValid buf = 1 && bufTake buf = 1
        if len > 0 && held && bufLen buf >= len then
            if b.Type = 1 then rsS s RS_IDR (rsG s RS_IDR + 1)
            let frame = bufAddrPtr buf
            recAppend s frame len
            recMp4Sample s frame len (b.PtsUs * 1L<us>) (if b.Type = 1 then 1 else 0)
            putS "[REC] F "
            putd (rsG s RS_FRAMES)
            putS " pts="
            if b.PtsUs < 0L then
                putc 45
                let q = -(b.PtsUs / 10L)
                if q > 0L then putdU q
                putc (48 + int (-(b.PtsUs % 10L)))
            else putdU b.PtsUs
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
            nl ()
            rsS s RS_FRAMES (rsG s RS_FRAMES + 1)
        else rsS s RS_ERR 3
        if held then bufRelease buf
    elif encMsgOk m ENC_EV_END_HDR = 1 then rsS s RS_ENDED 1
    msgRelease m

let private recFrame (s: KPtr) (capture: CaptureClientPorts) (header: int) (word: int) frames =
    let token = word * 1<bufregion>
    if not (bufRegionTake capture.RecorderFrames token) then rsS s RS_ERR 6
    else
        if rsG s RS_SENT < frames then
            let w = rsG s RS_W
            let h = rsG s RS_H
            let fits = rsG s RS_SENT - rsG s RS_FRAMES < rsG s RS_LIMIT
            if bufRegionCopyOut token 0<bytes> header 0<bytes> captureFrameHeader <> captureFrameHeader ||
               bufRd32 header 8 <> w || bufRd32 header 12 <> h then rsS s RS_ERR 6
            else
                rsS s RS_CDROP (rsG s RS_CDROP + bufRd32 header 16)
                let e = if fits then encMsgNew ENC_FRAME_HDR else 0
                let size = w * h * 4
                let b = if e > 0 then bufAlloc size else 0
                let copied = b > 0 && bufRegionCopyOut token captureFrameHeader b 0<bytes> (size * 1<bytes>) = size * 1<bytes>
                let sent =
                    if not copied then false
                    else
                        let mutable q = kStruct<EncFrame> (msgPayloadK e)
                        q.Sid <- 0
                        q.Fmt <- ENC_FMT_BGRA
                        q.Buf <- int64 b
                        q.PtsUs <- kRd64 (bufAddrPtr header) 0<bytes>
                        q.W <- w
                        q.H <- h
                        q.Stride <- w * 4
                        q.Flags <- 0
                        q.Dx <- 0
                        q.Dy <- 0
                        q.Dw <- w
                        q.Dh <- h
                        encQueueBuf (rsG s RS_ENCREQ) e b = 1
                if sent then rsS s RS_SENT (rsG s RS_SENT + 1)
                else
                    if e > 0 then msgRelease e
                    if b > 0 then bufRelease b
                    rsS s RS_DROP (rsG s RS_DROP + 1)
        bufRegionRelease token |> ignore

let recSay (what: string) (v: int) =
    putS "[REC] "
    putS what
    putd v
    nl ()

let private recRequest (req: int) (resp: int) (m: int) =
    if m <= 0 then 0
    elif ringTryWriteWake req m = 1 then recWait resp 30000000L<us>
    else
        msgRelease m
        0

let private recCaptureCall (p: CaptureClientPorts) word =
    if endpointTrySend p.RecorderCommand word <> 1 then ENDPOINT_CLOSED
    else syncUntil (endpointRecvEvent p.RecorderReply) (deadlineInUs 30000000L<us>)

// All capture ports are installed before either block processes requests.
let recorderProc ((capture: CaptureClientPorts, encConn, vfsOut),
                  (doneRing, fps, frames, requested, trigger, qp)) =
    bufCapStrict ()
    let s = pageAllocK ()
    if kIsNull s then kernelPanic "recorder state"
    kZero s 4096<bytes>
    let header = bufAlloc (int captureFrameHeader)
    let mutable rc = if header = 0 then -3 else 0
    let mutable backend = 0
    let mutable encoderDetached = false
    if rc = 0 && trigger <> 0 then
        putS "[REC] waiting for trigger\n"
        let start = Recv trigger
        while syncUntil start deadlineNever <> 1 do ()
    let dimensions = if rc = 0 then recCaptureCall capture captureInfo else 0
    let w = dimensions >>> 15
    let h = dimensions &&& 0x7FFF
    if dimensions <= 0 || w < 16 || w > 4096 || h < 16 || h > 2304 then rc <- -3
    rsS s RS_W w
    rsS s RS_H h
    if rc = 0 then
        rsS s RS_ENCREQ (ringCreate 16)
        rsS s RS_ENCRESP (ringCreate 16)
        rsS s RS_ENCEV (ringCreate 16)
        ringSetReader (rsG s RS_ENCEV)
        let m = encMsgNew ENC_OPEN_HDR
        if m <= 0 then rc <- -4
        else
            let mutable o = kStruct<EncOpen> (msgPayloadK m)
            o.Pid <- getMyPid ()
            o.Flags <- 0
            o.Req <- int64 (rsG s RS_ENCREQ)
            o.Resp <- int64 (rsG s RS_ENCRESP)
            o.Ev <- int64 (rsG s RS_ENCEV)
            o.W <- w
            o.H <- h
            o.FpsN <- fps
            o.FpsD <- 1
            o.Qp <- qp
            o.Gop <- fps * 2
            o.Backend <- requested
            o.InFmt <- ENC_FMT_BGRA
            let r = recRequest encConn (rsG s RS_ENCRESP) m
            if encMsgOk r ENC_OPEN_REPLY_HDR = 0 then rc <- -4
            else
                let mutable q = kStruct<EncOpenReply> (msgPayloadK r)
                recSay "encoder requested=" requested
                recSay "encoder open rc=" q.Sid
                recSay "encoder selected=" q.Backend
                if q.Sid = 0 && ((requested = ENC_BACKEND_AUTO && q.Backend > 0) || q.Backend = requested) && q.Depth > 0 then
                    backend <- q.Backend
                    rsS s RS_LIMIT (min RC_INFLIGHT q.Depth)
                else
                    encoderDetached <- q.Sid < 0
                    rc <- (if q.Sid = -2 && q.Backend = 0 then -2 else -5)
            if r > 0 then msgRelease r
    // Reject unsupported backends before waiting for storage or creating files.
    if rc = 0 then
        let vq = recWait vfsOut 600000000L<us>
        let vr = if vq <> 0 then recWait vfsOut 1000000L<us> else 0
        rsS s RS_VREQ vq
        rsS s RS_VRESP vr
        if vq = 0 || vr = 0 then rc <- -1
        else
            rsS s RS_INO (recCreate s "screen.h264")
            rsS s RS_INO2 (recCreate s "screen.mp4")
            if rsG s RS_INO = 0 || rsG s RS_INO2 = 0 then rc <- -8
            else recMp4Begin s w h fps
    let mutable started = false
    if rc = 0 && rsG s RS_ERR = 0 then
        started <- recCaptureCall capture (captureStartWord fps RC_INFLIGHT) = 1
        if not started then rc <- -7
        recSay "started rc=" rc
    let encEv = rsG s RS_ENCEV
    let output = Wrap(Recv encEv, fun m -> -m)
    let events = Choose(output, endpointRecvEvent capture.RecorderFrames)
    // Capture tokens are not evidence of encoder progress. Once the final
    // frame is submitted only its completion can advance the recording.
    let mutable progress = deadlineInUs 30000000L<us>
    while rc = 0 && rsG s RS_FRAMES < frames && rsG s RS_ERR = 0 do
        let next = if rsG s RS_SENT = frames then output else events
        let v = syncUntil next progress
        if v = NOT_READY then rc <- -9
        elif v = ENDPOINT_CLOSED || v = 0 then rc <- -16
        elif v < 0 then
            recBits s (-v)
            progress <- deadlineInUs 30000000L<us>
        else
            recFrame s capture header v frames
            if deadlinePassed progress then rc <- -9
    if started && recCaptureCall capture captureStop <> 1 && rc = 0 then rc <- -7
    endpointCloseRecv capture.RecorderFrames |> ignore
    endpointCloseRecv capture.RecorderReply |> ignore
    endpointCloseSend capture.RecorderCommand |> ignore
    if header > 0 then bufRelease header
    if backend <> 0 then
        let c = encMsgNew ENC_CLOSE_HDR
        if c > 0 then
            let mutable q = kStruct<EncClose> (msgPayloadK c)
            q.Sid <- 0
            q.Pad <- 0
        if c <= 0 || ringTryWriteWake (rsG s RS_ENCREQ) c <> 1 then
            if c > 0 then msgRelease c
            if rc = 0 then rc <- -9
        else
            let until = deadlineInUs 30000000L<us>
            let mutable waiting = true
            while waiting && rsG s RS_ENDED = 0 do
                let v = syncUntil (Recv encEv) until
                if v = NOT_READY then
                    waiting <- false
                    if rc = 0 then rc <- -9
                else recBits s v
            encoderDetached <- rsG s RS_ENDED = 1
    recMp4End s
    if rc = 0 && rsG s RS_ERR = 0 && not (vfsFlush (recVfsCall s)) then rsS s RS_ERR 6
    if rc = 0 && rsG s RS_ERR <> 0 then rc <- -10 - rsG s RS_ERR
    putS "[REC] DONE rc="
    putd rc
    putS " frames="
    putd (rsG s RS_FRAMES)
    putS " idr="
    putd (rsG s RS_IDR)
    putS " bytes="
    putdU (kRd64 s (RS_FOFF * 1<bytes>))
    putS " dropped="
    putd (rsG s RS_DROP + rsG s RS_CDROP)
    putS " backend="
    if backend = ENC_BACKEND_SW then putS "cpu-reference"
    elif backend = ENC_BACKEND_VDENC then putS "intel-vdenc"
    elif backend = ENC_BACKEND_QEMU then putS "qemu-ffmpeg"
    else putS "none"
    putS " mp4="
    putdU (kRd64 s (RS_FOFF2 * 1<bytes>))
    if rsG s RS_INO <> 0 then putS " file=screen.h264\n" else putS " file=none\n"
    let d = encMsgNew REC_EV_DONE_HDR
    if d > 0 then
        let mutable r = kStruct<RecEvDone> (msgPayloadK d)
        r.Rc <- rc
        r.Frames <- rsG s RS_FRAMES
        r.Bytes <- kRd64 s (RS_FOFF * 1<bytes>)
        r.Dropped <- rsG s RS_DROP + rsG s RS_CDROP
        r.Backend <- backend
        if doneRing = 0 || ringTryWriteWake doneRing d = 0 then msgRelease d
    // Only retire rings after their producer has acknowledged detachment.
    if encoderDetached then
        ringFree (rsG s RS_ENCREQ)
        ringFree (rsG s RS_ENCRESP)
        ringFree (rsG s RS_ENCEV)
    pageFreeK s

type RecorderPlan =
    { Server: CaptureServerPorts
      Client: CaptureClientPorts
      Stub: bool
      Requested: int
      Frames: int
      Fps: int
      Qp: int
      Trigger: int }

let private recReadNum () =
    let mutable v = 0
    let mutable b = fwcfgByte ()
    let mutable any = false
    while b >= 48 && b <= 57 do
        if v < 100000 then v <- v * 10 + (b - 48)
        any <- true
        b <- fwcfgByte ()
    struct ((if any then v else -1), b)

// Parse configuration once, before spawning either end of capture.
// Format: <backend>[:<frames>[:<fps>[:<qp>]]]
let recPrepare () =
    let live = fwcfgFind "opt/fsc/record"
    let key = if live <> 0 then live else fwcfgFind "opt/fsc/record-stub"
    if key <> 0 then
        fwcfgSel key
        let requested = fwcfgByte () - 48
        let mutable n = -1
        let mutable f = -1
        let mutable q = -1
        let mutable sep = fwcfgByte ()
        if sep = 58 then
            let struct (v, next) = recReadNum ()
            n <- v
            sep <- next
        if sep = 58 then
            let struct (v, next) = recReadNum ()
            f <- v
            sep <- next
        if sep = 58 then
            let struct (v, _) = recReadNum ()
            q <- v
        let frames = if n >= 1 && n <= 1800 then n else 30
        let fps = if f >= 1 && f <= 60 then f else 10
        let qp = if q >= 12 && q <= 40 then q else 26
        let stub = live = 0
        let trigger =
            if not stub && fwcfgFind "opt/fsc/record-wait" <> 0 then
                let ring = ringCreate 2
                if ring = 0 then kernelPanic "recorder trigger ring"
                ring
            else 0
        let struct (server, client) = capturePorts ()
        Some { Server = server; Client = client; Stub = stub
               Requested = requested; Frames = frames; Fps = fps; Qp = qp; Trigger = trigger }
    else None

let recCaptureServer (plan: RecorderPlan option) =
    match plan with
    | Some p when not p.Stub -> Some p.Server
    | _ -> None

let recBoot (plan: RecorderPlan option) (vfsOut: int) =
    match plan with
    | None -> 0
    | Some p ->
        let hs = heapSize 1048576L<bytes>
        if p.Stub then
            let id = spawnWithEndpointWiring "capstub" 0 hs 0L<bytes> (fun id -> Some (captureMoveServer p.Server id)) capStubProc
            if int64 id = 0L then kernelPanic "capture stub spawn"
        let encConn = ringCreate 16
        let qemuBar = encQemuFind ()
        if encConn = 0 || int (Rt.spawnWith "encoder" 0 hs 0L<bytes> (encConn, qemuBar) encSvcProc) = 0 then kernelPanic "record encoder spawn"
        let id = spawnWithEndpointWiring "recorder" 0 hs 0L<bytes>
                    (fun id -> Some ((captureMoveClient p.Client id, encConn, vfsOut),
                                    (0, p.Fps, p.Frames, p.Requested, p.Trigger, p.Qp))) recorderProc
        if int64 id = 0L then kernelPanic "recorder spawn"
        p.Trigger
