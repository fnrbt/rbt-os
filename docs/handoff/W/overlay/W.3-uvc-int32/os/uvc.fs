[<AutoOpen>]
module Uvc

// ============================================================================
// USB Video Class driver (track W)
// ============================================================================
// One UVC process for every camera. It never touches the xHCI controller:
//   * xHCI driver -> uvcClassRing: ATTACH (slot, speed, config descriptor
//     buf, request ring) / DETACH msgs for devices with a video interface
//     (class 0x0E, registered with usbClassRegister before enumeration);
//   * uvc -> the slot's request ring: CTRL / SET_INTERFACE / ISO_IN /
//     BULK_IN / EP_STOP requests (72-byte msgs, see xhci.fs "Class
//     requests"); data goes straight into M's bufs, completions come back
//     on uvcReply.
//   * uvc -> uvcFrameRing: every complete frame as a buf handle (the
//     receiver owns that reference) with w/h/fourcc/sequence.
// Frames: uncompressed formats (YUY2 -> YUYV, Y800 -> GREY), the smallest
// frame size; payloads (UVC 1.5 2.4.3.3: bHeaderLength, BFH FID/EOF/ERR) are
// reassembled into the frame buf.
// Self-test (on by default; fw_cfg opt/fsc/uvctest=0 turns it off): every
// streaming interface of every camera streams `uvcTestFrames` frames; the
// sink process checks each against the fakeusb test pattern (frame counter
// bands top/bottom, bit-exact pixels) and the camera reports
// "[UVC] TEST PASS" / "[UVC] TEST FAIL".
//
// int32 port (os/addr.fs): `int` is 32-bit; buf handles are BufH, buf bytes
// are reached as KPtr (bufAddrK/bufAtK + kRd*/kWr*), TSC values and the
// 64-bit USB setup packet are int64. Ring handles and msgs stay int until
// M6 (RingH/MsgH).
// ============================================================================

let UVC_OP_CTRL = 10
let UVC_OP_SETIF = 11
let UVC_OP_BULK = 12
let UVC_OP_ISO = 14
let UVC_OP_STOP = 15

let mutable uvcClassRing = 0      // ATTACH / DETACH from the xHCI driver
let mutable uvcReply = 0          // request completions (uvc process)
let mutable uvcFrameRing = 0      // complete frames -> sink
let mutable uvcVerdictRing = 0    // sink -> uvc: per-stream verdicts
let mutable uvcPid = 0
let mutable uvcSinkPid = 0
let mutable uvcTrace = 0
let mutable uvcSelfTest = 1
let mutable uvcTestFrames = 24
let mutable uvcCams = 0
let mutable uvcPassCams = 0

// --- current camera (the uvc process serves one camera at a time) ---
let mutable uvcSlot = 0
let mutable uvcReq = 0
let mutable uvcCfg : BufH = bufH 0
let mutable uvcCfgLen = 0
let mutable uvcBcd = 0
let mutable uvcIo : BufH = bufH 0 // 4 KiB buf for control data
let mutable uvcGone = 0

// streaming interfaces of the current camera (up to 4)
let uvcVsIf : int[] = Array.zeroCreate 4
let uvcVsFmt : int[] = Array.zeroCreate 4
let uvcVsFourcc : int[] = Array.zeroCreate 4
let uvcVsBpp : int[] = Array.zeroCreate 4
let uvcVsFrame : int[] = Array.zeroCreate 4
let uvcVsW : int[] = Array.zeroCreate 4
let uvcVsH : int[] = Array.zeroCreate 4
let uvcVsIval : int[] = Array.zeroCreate 4
let uvcVsEp : int[] = Array.zeroCreate 4
let uvcVsBulk : int[] = Array.zeroCreate 4
// bcdUVC of the video function the interface belongs to: a multi-function
// camera (IAD per function, e.g. B751 RGB + IR) has one VC header each, and
// the probe/commit length follows that function's version
let uvcVsBcd : int[] = Array.zeroCreate 4
let mutable uvcVsN = 0
// iso alt settings: interface, alt, bytes per (micro)frame
let uvcAltIf : int[] = Array.zeroCreate 32
let uvcAltNum : int[] = Array.zeroCreate 32
let uvcAltEsit : int[] = Array.zeroCreate 32
let mutable uvcAltN = 0

// Uncompressed format GUIDs (UVC 1.5 Payload_uncompressed 2.2: the first four
// bytes as a fourcc). 8-bit grey comes as Y800, Y8 or D3DFMT_L8 (IR cameras,
// e.g. the Chicony B751 IR function; Linux uvcvideo maps all three to GREY);
// the driver reports them all as Y800.
let UVC_YUY2 = 0x32595559
let UVC_Y800 = 0x30303859
let UVC_Y8 = 0x20203859
let UVC_L8 = 0x00000032
let uvcFourccOf (guid4: int) =
    if guid4 = UVC_Y8 || guid4 = UVC_L8 then UVC_Y800 else guid4

let uvcLe16 (a: KPtr) (off: int) = kRd8 a (off * 1<bytes>) ||| (kRd8 a ((off + 1) * 1<bytes>) <<< 8)
let uvcLe32 (a: KPtr) (off: int) = uvcLe16 a off ||| (uvcLe16 a (off + 2) <<< 16)

let uvcBufAlloc (n: int) : BufH = bufH (bufAlloc n)
let uvcBufFree (h: BufH) = if bufRaw h <> 0 then bufRelease (bufRaw h)

let uvcFourccStr (f: int) =
    putc (f &&& 0xFF)
    putc ((f >>> 8) &&& 0xFF)
    putc ((f >>> 16) &&& 0xFF)
    putc ((f >>> 24) &&& 0xFF)

// ---------------------------------------------------------------------------
// Requests to the xHCI driver
// ---------------------------------------------------------------------------
let uvcPost (m: int) =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 1000 do
        ok <- ringTryWriteWake uvcReq m
        if ok = 0 then
            yield_ ()
            tries <- tries + 1
    ok

let uvcNewReq (op: int) (dci: int) (a16: int64) (a24: int) (buf: BufH) (off: int) (a64: int) =
    let m = msgAlloc 72
    if m <> 0 then
        let p = msgPayload m
        ptrWrite64 p op
        ptrWrite64 (p + 8) ((uvcSlot <<< 8) ||| dci)
        kWr64 (kptrOf (int64 p)) 16<bytes> a16
        ptrWrite64 (p + 24) a24
        ptrWrite64 (p + 32) (bufRaw buf)
        ptrWrite64 (p + 40) uvcReply
        ptrWrite64 (p + 48) 0
        ptrWrite64 (p + 56) off
        ptrWrite64 (p + 64) a64
    m

// Wait for one completion (any request); 0 on timeout
let uvcWaitAny (ms: int) =
    let v = syncUs (Recv uvcReply) (ms * 1000)
    if v > 0 then v else 0

// A completion nobody waits for (a stream request back after a timeout:
// uvcStreamFree left that msg to this path)
let uvcStray (r: int) = msgRelease r

// Post a request and wait for it; returns its status (msg released)
let uvcCall (m: int) =
    if m = 0 then -12
    elif uvcPost m = 0 then
        msgRelease m
        -11
    else
        let mutable st = -110
        let mutable waiting = 1
        while waiting = 1 do
            let r = uvcWaitAny 5000
            if r = 0 then waiting <- 0
            elif r = m then
                st <- ptrRead64 (msgPayload m + 48)
                msgRelease m
                waiting <- 0
            else uvcStray r
        if st = -19 then uvcGone <- 1
        st

let uvcCtrl (bm: int) (rq: int) (wv: int) (wi: int) (wl: int) =
    let setup = int64 (bm &&& 0xFF) ||| (int64 (rq &&& 0xFF) <<< 8) ||| (int64 (wv &&& 0xFFFF) <<< 16) ||| (int64 (wi &&& 0xFFFF) <<< 32)
    uvcCall (uvcNewReq UVC_OP_CTRL 0 setup wl uvcIo 0 0)

// ---------------------------------------------------------------------------
// Descriptor parsing (UVC 1.5 sections 3.7 / 3.9)
// ---------------------------------------------------------------------------
let uvcVsOf (ifn: int) =
    let mutable r = -1
    let mutable i = 0
    while i < uvcVsN do
        if uvcVsIf.[i] = ifn then r <- i
        i <- i + 1
    r

let mutable uvcPCls = 0
let mutable uvcPSub = 0
let mutable uvcPIf = 0
let mutable uvcPAlt = 0
let mutable uvcPFmtSel = 0      // frames of the chosen format follow

let uvcParseIf (a: KPtr) =
    uvcPIf <- kRd8 a 2<bytes>
    uvcPAlt <- kRd8 a 3<bytes>
    uvcPCls <- kRd8 a 5<bytes>
    uvcPSub <- kRd8 a 6<bytes>
    uvcPFmtSel <- 0
    if uvcPCls = 0x0E && uvcPSub = 2 && uvcPAlt = 0 && uvcVsN < 4 && uvcVsOf uvcPIf < 0 then
        let v = uvcVsN
        uvcVsIf.[v] <- uvcPIf
        uvcVsFmt.[v] <- 0
        uvcVsFrame.[v] <- 0
        uvcVsW.[v] <- 0
        uvcVsH.[v] <- 0
        uvcVsBulk.[v] <- 0
        uvcVsEp.[v] <- 0
        uvcVsBcd.[v] <- uvcBcd
        uvcVsN <- v + 1

// Class-specific VS descriptors of alt 0
let uvcParseVs (a: KPtr) (v: int) =
    let st = kRd8 a 2<bytes>
    if st = 0x01 then uvcVsEp.[v] <- kRd8 a 6<bytes>
    elif st = 0x04 then
        // uncompressed format: take the first one
        if uvcVsFmt.[v] = 0 then
            uvcVsFmt.[v] <- kRd8 a 3<bytes>
            uvcVsFourcc.[v] <- uvcFourccOf (uvcLe32 a 5)
            uvcVsBpp.[v] <- kRd8 a 21<bytes>
            uvcPFmtSel <- 1
        else uvcPFmtSel <- 0
    elif st = 0x06 || st = 0x10 then uvcPFmtSel <- 0
    elif st = 0x05 && uvcPFmtSel = 1 then
        let w = uvcLe16 a 5
        let h = uvcLe16 a 7
        if uvcVsFrame.[v] = 0 || w * h < uvcVsW.[v] * uvcVsH.[v] then
            uvcVsFrame.[v] <- kRd8 a 3<bytes>
            uvcVsW.[v] <- w
            uvcVsH.[v] <- h
            uvcVsIval.[v] <- uvcLe32 a 21

let uvcParseEp (a: KPtr) =
    let v = uvcVsOf uvcPIf
    if uvcPCls = 0x0E && uvcPSub = 2 && v >= 0 then
        let addr = kRd8 a 2<bytes>
        let attr = kRd8 a 3<bytes> &&& 3
        let mp = uvcLe16 a 4
        if attr = 1 && uvcPAlt > 0 && uvcAltN < 32 then
            uvcAltIf.[uvcAltN] <- uvcPIf
            uvcAltNum.[uvcAltN] <- uvcPAlt
            uvcAltEsit.[uvcAltN] <- (mp &&& 0x7FF) * (((mp >>> 11) &&& 3) + 1)
            uvcAltN <- uvcAltN + 1
            uvcVsEp.[v] <- addr
        elif attr = 2 && uvcPAlt = 0 && (addr &&& 0x80) <> 0 then
            uvcVsBulk.[v] <- 1
            uvcVsEp.[v] <- addr

let uvcParse () =
    let b = bufAddrK uvcCfg
    uvcVsN <- 0
    uvcAltN <- 0
    uvcBcd <- 0x0100
    uvcPCls <- 0
    let mutable pos = 0
    while pos + 2 <= uvcCfgLen do
        let a = kAdd b (pos * 1<bytes>)
        let dl = kRd8 a 0<bytes>
        let dt = kRd8 a 1<bytes>
        if dl < 2 then pos <- uvcCfgLen
        else
            if dt = 4 && dl >= 9 then uvcParseIf a
            elif dt = 5 && dl >= 7 then uvcParseEp a
            elif dt = 0x24 && uvcPCls = 0x0E && uvcPSub = 1 && kRd8 a 2<bytes> = 1 then
                uvcBcd <- uvcLe16 a 3
            elif dt = 0x24 && uvcPCls = 0x0E && uvcPSub = 2 && uvcPAlt = 0 then
                let v = uvcVsOf uvcPIf
                if v >= 0 then uvcParseVs a v
            pos <- pos + dl

// ---------------------------------------------------------------------------
// Frame reassembly
// ---------------------------------------------------------------------------
let mutable uvcFb : BufH = bufH 0 // frame buf being filled
let mutable uvcFill = 0
let mutable uvcFSize = 0
let mutable uvcFW = 0
let mutable uvcFH = 0
let mutable uvcFFourcc = 0
let mutable uvcFStream = 0
let mutable uvcLastFid = -1
let mutable uvcFErr = 0
let mutable uvcFrames = 0       // delivered
let mutable uvcPartial = 0      // dropped as incomplete / errored
let mutable uvcBadHdr = 0
let mutable uvcSinkFull = 0
let mutable uvcPayloads = 0

let uvcFrameStart () =
    if bufRaw uvcFb = 0 then uvcFb <- uvcBufAlloc uvcFSize
    uvcFill <- 0
    uvcFErr <- 0

let uvcFrameEnd () =
    if uvcFill = uvcFSize && uvcFErr = 0 && bufRaw uvcFb <> 0 then
        let m = msgAlloc 64
        if m = 0 then uvcSinkFull <- uvcSinkFull + 1
        else
            let p = msgPayload m
            bufSetLen (bufRaw uvcFb) uvcFSize
            ptrWrite64 p (bufRaw uvcFb)
            ptrWrite64 (p + 8) uvcFW
            ptrWrite64 (p + 16) uvcFH
            ptrWrite64 (p + 24) uvcFFourcc
            ptrWrite64 (p + 32) uvcFrames
            ptrWrite64 (p + 40) uvcFSize
            ptrWrite64 (p + 48) uvcFStream
            ptrWrite64 (p + 56) 0
            if ringTryWriteWake uvcFrameRing m = 1 then
                uvcFb <- bufH 0        // the sink owns that reference now
                uvcFrames <- uvcFrames + 1
            else
                uvcSinkFull <- uvcSinkFull + 1
                msgRelease m
    elif uvcFill > 0 || uvcFErr <> 0 then uvcPartial <- uvcPartial + 1
    uvcFrameStart ()

// One payload: header + image data (the header may be the whole payload)
let uvcPayload (buf: BufH) (off: int) (n: int) =
    let a = bufAtK buf off n
    if int64 a <> 0L && n >= 2 then
        uvcPayloads <- uvcPayloads + 1
        let hl = kRd8 a 0<bytes>
        let fl = kRd8 a 1<bytes>
        if uvcTrace = 1 && uvcPayloads < 40 then
            putS "[UVC] pl n="
            putd n
            putS " hl="
            putd hl
            putS " fl="
            putx8 fl
            putS " fill="
            putd uvcFill
            nl ()
        if hl < 2 || hl > n then uvcBadHdr <- uvcBadHdr + 1
        else
            let fid = fl &&& 1
            if uvcLastFid >= 0 && fid <> uvcLastFid && uvcFill > 0 then uvcFrameEnd ()
            uvcLastFid <- fid
            if (fl &&& 0x40) <> 0 then uvcFErr <- 1
            let dn = n - hl
            if dn > 0 && bufRaw uvcFb <> 0 then
                if uvcFill + dn > uvcFSize then uvcFErr <- 1
                else
                    let _ = bufCopy (bufRaw uvcFb) uvcFill (bufRaw buf) (off + hl) dn
                    uvcFill <- uvcFill + dn
            if (fl &&& 2) <> 0 then uvcFrameEnd ()

// ---------------------------------------------------------------------------
// Streaming
// ---------------------------------------------------------------------------
let UVC_K = 5                    // requests in flight (as Linux uvcvideo: 5 URBs
let UVC_TDS = 32                 // iso TDs per request         x 32 packets = 20 ms at HS)
let uvcDBuf : BufH[] = Array.zeroCreate 8
let uvcDOff : int[] = Array.zeroCreate 8
let uvcRBuf : BufH[] = Array.zeroCreate 8
let uvcMsg : int[] = Array.zeroCreate 8
let uvcBusy : int[] = Array.zeroCreate 8   // request k is with the driver

let uvcProbeLen (v: int) =
    let b = uvcVsBcd.[v]
    if b >= 0x0150 then 48 elif b >= 0x0110 then 34 else 26

// PROBE (SET_CUR, GET_CUR) then COMMIT; returns dwMaxPayloadTransferSize
// (0 on failure)
let uvcNegotiate (v: int) =
    let len = uvcProbeLen v
    let io = bufAddrK uvcIo
    let mutable z = 0
    while z < 64 do
        kWr64 io (z * 1<bytes>) 0L
        z <- z + 8
    kWr8 io 0<bytes> 1                                 // bmHint: dwFrameInterval fixed
    kWr8 io 2<bytes> uvcVsFmt.[v]
    kWr8 io 3<bytes> uvcVsFrame.[v]
    kWr32 io 4<bytes> uvcVsIval.[v]
    let s1 = uvcCtrl 0x21 0x01 0x0100 uvcVsIf.[v] len
    let s2 = if s1 = 0 then uvcCtrl 0xA1 0x81 0x0100 uvcVsIf.[v] len else s1
    let fmtOk = kRd8 io 2<bytes> = uvcVsFmt.[v] && kRd8 io 3<bytes> = uvcVsFrame.[v]
    let maxPay = uvcLe32 io 22
    let maxFrame = uvcLe32 io 18
    let s3 = if s2 = 0 && fmtOk then uvcCtrl 0x21 0x01 0x0200 uvcVsIf.[v] len else -1
    putS "[UVC] if="
    putd uvcVsIf.[v]
    putS " probe set="
    putd s1
    putS " get="
    putd s2
    putS " commit="
    putd s3
    putS " maxFrame="
    putd maxFrame
    putS " maxPayload="
    putd maxPay
    nl ()
    if s3 = 0 then maxPay else 0

// Smallest iso alt of interface `ifn` that carries `need` bytes per interval
let uvcPickAlt (ifn: int) (need: int) =
    let mutable best = -1
    let mutable bestEsit = 0
    let mutable big = -1
    let mutable bigEsit = 0
    let mutable i = 0
    while i < uvcAltN do
        if uvcAltIf.[i] = ifn then
            let e = uvcAltEsit.[i]
            if e >= need && (best < 0 || e < bestEsit) then
                best <- i
                bestEsit <- e
            if e > bigEsit then
                big <- i
                bigEsit <- e
        i <- i + 1
    if best >= 0 then best else big

// Payloads of a finished request
let uvcConsume (k: int) (st: int) (bulk: int) =
    let p = msgPayload uvcMsg.[k]
    if st = 0 && bulk = 1 then uvcPayload uvcDBuf.[k] uvcDOff.[k] (ptrRead64 (p + 24))
    elif st = 0 then
        let ra = bufAddrK uvcRBuf.[k]
        let mutable i = 0
        while i < UVC_TDS do
            let r = kRd64 ra ((i * 8) * 1<bytes>)              // actual | cc << 32
            let cc = int ((r >>> 32) &&& 0xFFL)
            let n = int (r &&& 0xFFFFFL)          // (0xFFFFFFFF would sign-extend in fsc)
            if (cc = 1 || cc = 13) && n > 0 then uvcPayload uvcDBuf.[k] (i * 4096) n
            i <- i + 1

let uvcIndexOf (m: int) =
    let mutable r = -1
    let mutable k = 0
    while k < UVC_K do
        if uvcMsg.[k] = m then r <- k
        k <- k + 1
    r

// (Re)post request slot k
let uvcSubmit (k: int) (dci: int) (bulk: int) (payLen: int) =
    let p = msgPayload uvcMsg.[k]
    if bulk = 1 then
        ptrWrite64 p UVC_OP_BULK
        ptrWrite64 (p + 16) payLen
        ptrWrite64 (p + 24) 0
        ptrWrite64 (p + 64) 0
    else
        ptrWrite64 p UVC_OP_ISO
        ptrWrite64 (p + 16) UVC_TDS
        ptrWrite64 (p + 24) 4096
        ptrWrite64 (p + 64) (bufRaw uvcRBuf.[k])
    ptrWrite64 (p + 8) ((uvcSlot <<< 8) ||| dci)
    ptrWrite64 (p + 32) (bufRaw uvcDBuf.[k])
    ptrWrite64 (p + 40) uvcReply
    ptrWrite64 (p + 48) 0
    ptrWrite64 (p + 56) uvcDOff.[k]
    uvcPost uvcMsg.[k]

// Bulk: a payload must not cross a 64 KiB boundary (one TRB per request)
let uvcBulkBuf (k: int) (len: int) =
    let h = uvcBufAlloc (len * 2)
    uvcDBuf.[k] <- h
    let a = bufAddrK h
    let room = 0x10000 - int (int64 a &&& 0xFFFFL)
    uvcDOff.[k] <- if room >= len then 0 else room

let uvcStreamBufs (bulk: int) (payLen: int) =
    let mutable k = 0
    while k < UVC_K do
        if bulk = 1 then uvcBulkBuf k payLen
        else
            uvcDBuf.[k] <- uvcBufAlloc (UVC_TDS * 4096)
            uvcDOff.[k] <- 0
        uvcRBuf.[k] <- uvcBufAlloc 4096
        uvcMsg.[k] <- msgAlloc 72
        k <- k + 1

let uvcStreamFree () =
    let mutable k = 0
    while k < UVC_K do
        uvcBufFree uvcDBuf.[k]
        uvcBufFree uvcRBuf.[k]
        if uvcMsg.[k] <> 0 && uvcBusy.[k] = 0 then msgRelease uvcMsg.[k]
        uvcBusy.[k] <- 0
        uvcDBuf.[k] <- bufH 0
        uvcRBuf.[k] <- bufH 0
        uvcMsg.[k] <- 0
        k <- k + 1
    uvcBufFree uvcFb
    uvcFb <- bufH 0

let mutable uvcDone = 0
let uvcProgress () =
    uvcDone <- uvcDone + 1
    if uvcDone % 200 = 0 then
        putS "[UVC] progress reqs="
        putd uvcDone
        putS " payloads="
        putd uvcPayloads
        putS " frames="
        putd uvcFrames
        putS " partial="
        putd uvcPartial
        putS " badhdr="
        putd uvcBadHdr
        putS " fill="
        putd uvcFill
        putS " sinkfull="
        putd uvcSinkFull
        nl ()

// Run the transfer loop until `frames` frames were delivered (or error)
let uvcPump (dci: int) (bulk: int) (payLen: int) (frames: int) =
    let mutable out = 0
    let mutable k = 0
    while k < UVC_K do
        if uvcSubmit k dci bulk payLen = 1 then
            out <- out + 1
            uvcBusy.[k] <- 1
        k <- k + 1
    let mutable errs = 0
    let mutable idle = 0
    let mutable lastSt = 0
    while out > 0 do
        let r = uvcWaitAny 3000
        if r = 0 then
            idle <- idle + 1
            if idle >= 3 then out <- 0
        else
            let kk = uvcIndexOf r
            if kk < 0 then msgRelease r
            else
                out <- out - 1
                uvcBusy.[kk] <- 0
                let st = ptrRead64 (msgPayload r + 48)
                if st <> 0 then
                    errs <- errs + 1
                    lastSt <- st
                if st = -19 then uvcGone <- 1
                uvcConsume kk st bulk
                uvcProgress ()
                if uvcGone = 0 && uvcFrames < frames && errs < 16 then
                    if uvcSubmit kk dci bulk payLen = 1 then
                        out <- out + 1
                        uvcBusy.[kk] <- 1
    if errs > 0 then
        putS "[UVC] transfer errors="
        putd errs
        putS " last="
        putd lastSt
        nl ()
    if idle >= 3 then putS "[UVC] transfer timeout\n"

// Stream one VS interface; returns 1 when the stream ran
let uvcStream (v: int) =
    let pay = uvcNegotiate v
    let bulk = uvcVsBulk.[v]
    let dci = (uvcVsEp.[v] &&& 15) * 2 + 1
    let ai = if bulk = 1 then -1 else uvcPickAlt uvcVsIf.[v] pay
    if pay <= 0 || (bulk = 0 && ai < 0) || uvcVsEp.[v] = 0 then
        putS "[UVC] if="
        putd uvcVsIf.[v]
        putS " no usable stream\n"
        0
    else
    let payLen = if pay > 32768 then 32768 else pay
    let si = if bulk = 1 then 0 else uvcCall (uvcNewReq UVC_OP_SETIF 0 (int64 (uvcVsIf.[v] ||| (uvcAltNum.[ai] <<< 8))) 0 (bufH 0) 0 0)
    putS "[UVC] stream if="
    putd uvcVsIf.[v]
    putS " "
    uvcFourccStr uvcVsFourcc.[v]
    putS " "
    putd uvcVsW.[v]
    putc 120
    putd uvcVsH.[v]
    putS " ival="
    putd uvcVsIval.[v]
    if bulk = 1 then
        putS " bulk ep="
        putx8 uvcVsEp.[v]
    else
        putS " iso alt="
        putd uvcAltNum.[ai]
        putS " esit="
        putd uvcAltEsit.[ai]
    putS " setif="
    putd si
    nl ()
    if si <> 0 then 0
    else
    uvcFW <- uvcVsW.[v]
    uvcFH <- uvcVsH.[v]
    uvcFFourcc <- uvcVsFourcc.[v]
    uvcFSize <- uvcVsW.[v] * uvcVsH.[v] * uvcVsBpp.[v] / 8
    uvcFStream <- (uvcSlot <<< 8) ||| uvcVsIf.[v]
    uvcLastFid <- -1
    uvcFrames <- 0
    uvcPartial <- 0
    uvcBadHdr <- 0
    uvcSinkFull <- 0
    uvcPayloads <- 0
    uvcFrameStart ()
    uvcStreamBufs bulk payLen
    let t0 = nowUs ()
    uvcPump dci bulk payLen uvcTestFrames
    let us = int (int64 (nowUs ()) - int64 t0)
    if uvcGone = 0 then
        let _ = uvcCall (uvcNewReq UVC_OP_STOP dci 0L 0 (bufH 0) 0 0)
        if bulk = 0 then
            let _ = uvcCall (uvcNewReq UVC_OP_SETIF 0 (int64 uvcVsIf.[v]) 0 (bufH 0) 0 0)
            ()
    uvcStreamFree ()
    putS "[UVC] if="
    putd uvcVsIf.[v]
    putS " frames="
    putd uvcFrames
    putS " partial="
    putd uvcPartial
    putS " badhdr="
    putd uvcBadHdr
    putS " sinkfull="
    putd uvcSinkFull
    putS " payloads="
    putd uvcPayloads
    putS " ms="
    putd (us / 1000)
    nl ()
    1

// End-of-stream marker to the sink; returns its verdict (1 = pass)
let uvcStreamVerdict (v: int) =
    let m = msgAlloc 64
    if m = 0 then 0
    else
        let p = msgPayload m
        ptrWrite64 p 0
        ptrWrite64 (p + 48) ((uvcSlot <<< 8) ||| uvcVsIf.[v])
        ptrWrite64 (p + 32) uvcFrames
        ptrWrite64 (p + 56) 1
        if ringTryWriteWake uvcFrameRing m = 0 then
            msgRelease m
            0
        else
            // the sink checks every pixel of every frame (cooperatively): a
            // 640x360 stream can take well over 20 s to judge
            let r = syncUs (Recv uvcVerdictRing) (120000 * 1000)
            if r > 0 then
                let ok = ptrRead64 (msgPayload r)
                msgRelease r
                ok
            else 0

let uvcAttach (m: int) =
    let p = msgPayload m
    uvcSlot <- (ptrRead64 (p + 8) >>> 8) &&& 0x7F
    uvcCfg <- bufH (ptrRead64 (p + 32))   // our reference
    uvcCfgLen <- ptrRead64 (p + 24)
    uvcReq <- ptrRead64 (p + 40)
    uvcGone <- 0
    uvcCams <- uvcCams + 1
    if bufRaw uvcIo = 0 then uvcIo <- uvcBufAlloc 4096
    uvcParse ()
    putS "[UVC] camera slot="
    putd uvcSlot
    putS " port="
    putd (ptrRead64 (p + 48))
    putS " speed="
    putd (ptrRead64 (p + 16))
    putS " bcdUVC="
    putx32 uvcBcd
    putS " streams="
    putd uvcVsN
    putS " isoAlts="
    putd uvcAltN
    nl ()
    let mutable v = 0
    let mutable ran = 0
    let mutable pass = 0
    while v < uvcVsN do
        if uvcVsFmt.[v] <> 0 && uvcGone = 0 then
            putS "[UVC] if="
            putd uvcVsIf.[v]
            putS " format "
            uvcFourccStr uvcVsFourcc.[v]
            putS " bpp="
            putd uvcVsBpp.[v]
            putS " frame="
            putd uvcVsFrame.[v]
            putS " "
            putd uvcVsW.[v]
            putc 120
            putd uvcVsH.[v]
            nl ()
            if uvcSelfTest = 1 then
                if uvcStream v = 1 then
                    ran <- ran + 1
                    pass <- pass + uvcStreamVerdict v
        v <- v + 1
    if uvcSelfTest = 1 then
        if ran > 0 && pass = ran then
            uvcPassCams <- uvcPassCams + 1
            putS "[UVC] TEST PASS slot="
        else putS "[UVC] TEST FAIL slot="
        putd uvcSlot
        putS " streams="
        putd pass
        putc 47
        putd ran
        putS " cameras="
        putd uvcPassCams
        putc 47
        putd uvcCams
        nl ()
    uvcBufFree uvcCfg
    uvcCfg <- bufH 0

let rec uvcLoop () =
    let m = sync (Recv uvcClassRing) 0
    if m > 0 then
        let kind = ptrRead64 (msgPayload m)
        if kind = 1 then uvcAttach m
        elif kind = 2 then
            putS "[UVC] camera gone slot="
            putd ((ptrRead64 (msgPayload m + 8) >>> 8) &&& 0x7F)
            nl ()
        msgRelease m
    uvcLoop ()

// ---------------------------------------------------------------------------
// Sink: checks frames against the fakeusb test pattern (fakeusb/Core/Pattern.fs)
// ---------------------------------------------------------------------------
let uvcBarY : int[] = [| 180; 162; 131; 112; 84; 65; 35; 16 |]
let uvcBarCb : int[] = [| 128; 44; 156; 72; 184; 100; 212; 128 |]
let uvcBarCr : int[] = [| 128; 142; 44; 58; 198; 212; 114; 128 |]

// Pattern pixel: Y | Cb<<8 | Cr<<16
let uvcPat (w: int) (h: int) (seq: int) (x: int) (y: int) =
    if y < 16 || y >= h - 16 then
        let by = if y < 16 then y else y - (h - 16)
        let c0 = x * 16 / w
        let cell = if c0 > 15 then 15 else c0
        let b0 = (seq >>> (15 - cell)) &&& 1
        let b = if by >= 8 then 1 - b0 else b0
        (if b = 1 then 235 else 16) ||| (128 <<< 8) ||| (128 <<< 16)
    elif y < 32 then
        let wm = if w - 1 < 1 then 1 else w - 1
        let yy = 16 + x * 219 / wm
        let s = x * 64 / w
        yy ||| ((128 + s - 32) <<< 8) ||| ((128 - s + 32) <<< 16)
    else
        let midY = h / 2 - 8
        let cells = if w / 16 < 1 then 1 else w / 16
        let sx = (seq % cells) * 16
        if y >= midY && y < midY + 16 && x >= sx && x < sx + 16 then 128 ||| (128 <<< 8) ||| (128 <<< 16)
        else
            let b0 = x * 8 / w
            let bi = if b0 > 7 then 7 else b0
            uvcBarY.[bi] ||| (uvcBarCb.[bi] <<< 8) ||| (uvcBarCr.[bi] <<< 16)


let uvcLuma (a: KPtr) (w: int) (fourcc: int) (x: int) (y: int) =
    if fourcc = UVC_YUY2 then kRd8 a ((y * w * 2 + x * 2) * 1<bytes>) else kRd8 a ((y * w + x) * 1<bytes>)

// Counter band at y0: 16 cells (bits) + complement rows; -1 if inconsistent
let uvcCounter (a: KPtr) (w: int) (fourcc: int) (y0: int) =
    let mutable v = 0
    let mutable ok = 1
    let mutable cell = 0
    while cell < 16 do
        let cx = (cell * w + w / 2) / 16
        let b = if uvcLuma a w fourcc cx (y0 + 3) >= 128 then 1 else 0
        let nb = if uvcLuma a w fourcc cx (y0 + 11) >= 128 then 1 else 0
        if b = nb then ok <- 0
        v <- (v <<< 1) ||| b
        cell <- cell + 1
    if ok = 1 then v else -1

// Bytes that differ from the pattern of frame `seq`
let uvcCompareRow (a: KPtr) (w: int) (h: int) (fourcc: int) (seq: int) (y: int) =
    let mutable bad = 0
    if fourcc = UVC_YUY2 then
        let row = kAdd a ((y * w * 2) * 1<bytes>)
        let mutable x = 0
        while x + 1 < w do
            let p0 = uvcPat w h seq x y
            let p1 = uvcPat w h seq (x + 1) y
            if kRd8 row ((x * 2) * 1<bytes>) <> (p0 &&& 0xFF) then bad <- bad + 1
            if kRd8 row ((x * 2 + 1) * 1<bytes>) <> ((p0 >>> 8) &&& 0xFF) then bad <- bad + 1
            if kRd8 row ((x * 2 + 2) * 1<bytes>) <> (p1 &&& 0xFF) then bad <- bad + 1
            if kRd8 row ((x * 2 + 3) * 1<bytes>) <> ((p0 >>> 16) &&& 0xFF) then bad <- bad + 1
            x <- x + 2
    else
        let row = kAdd a ((y * w) * 1<bytes>)
        let mutable x = 0
        while x < w do
            if kRd8 row (x * 1<bytes>) <> (uvcPat w h seq x y &&& 0xFF) then bad <- bad + 1
            x <- x + 1
    bad

let uvcCompare (a: KPtr) (w: int) (h: int) (fourcc: int) (seq: int) =
    let mutable bad = 0
    let mutable y = 0
    while y < h do
        bad <- bad + uvcCompareRow a w h fourcc seq y
        // native procs are cooperative: let the stream keep its TDs queued
        if (y &&& 7) = 7 then yield_ ()
        y <- y + 1
    bad

let mutable uvkFrames = 0
let mutable uvkTorn = 0
let mutable uvkDup = 0
let mutable uvkDrop = 0
let mutable uvkBad = 0
let mutable uvkChecked = 0
let mutable uvkLast = -1
let mutable uvkFirst = -1
let mutable uvkFmtBad = 0

let uvcSinkFrame (p: int) =
    let h = bufH (ptrRead64 p)
    let w = ptrRead64 (p + 8)
    let ht = ptrRead64 (p + 16)
    let fc = ptrRead64 (p + 24)
    let a = bufAtK h 0 (ptrRead64 (p + 40))
    if int64 a = 0L || (fc <> UVC_YUY2 && fc <> UVC_Y800) || w < 64 || ht < 32 then uvkFmtBad <- uvkFmtBad + 1
    else
        uvkFrames <- uvkFrames + 1
        let top = uvcCounter a w fc 0
        let bot = uvcCounter a w fc (ht - 16)
        if top < 0 || top <> bot then uvkTorn <- uvkTorn + 1
        else
            if uvkLast >= 0 then
                let d = (top - uvkLast) &&& 0xFFFF
                if d = 0 then uvkDup <- uvkDup + 1
                elif d > 1 then uvkDrop <- uvkDrop + d - 1
            else uvkFirst <- top
            uvkLast <- top
            // bit-exact check of every pixel (seq < 65536 here, so the
            // counter is the whole sequence number)
            uvkBad <- uvkBad + uvcCompare a w ht fc top
            uvkChecked <- uvkChecked + 1
    uvcBufFree h

let uvcSinkEnd (p: int) =
    let st = ptrRead64 (p + 48)
    let sent = ptrRead64 (p + 32)
    let want = if uvcTestFrames > 4 then uvcTestFrames - 4 else 1
    let ok = uvkChecked >= want && uvkChecked = sent && uvkTorn = 0 && uvkDup = 0 && uvkBad = 0 && uvkFmtBad = 0
    putS "[UVC] verify slot="
    putd ((st >>> 8) &&& 0x7F)
    putS " if="
    putd (st &&& 0xFF)
    putS " frames="
    putd uvkFrames
    putS " checked="
    putd uvkChecked
    putS " seq="
    putd uvkFirst
    putS ".."
    putd uvkLast
    putS " torn="
    putd uvkTorn
    putS " dup="
    putd uvkDup
    putS " dropped="
    putd uvkDrop
    putS " badbytes="
    putd uvkBad
    putS (if ok then " PASS" else " FAIL")
    nl ()
    uvkFrames <- 0
    uvkTorn <- 0
    uvkDup <- 0
    uvkDrop <- 0
    uvkBad <- 0
    uvkChecked <- 0
    uvkLast <- -1
    uvkFirst <- -1
    uvkFmtBad <- 0
    let r = msgAlloc 16
    if r <> 0 then
        ptrWrite64 (msgPayload r) (if ok then 1 else 0)
        if ringTryWriteWake uvcVerdictRing r = 0 then msgRelease r

let rec uvcSinkLoop () =
    let m = sync (Recv uvcFrameRing) 0
    if m > 0 then
        let p = msgPayload m
        if ptrRead64 (p + 56) = 1 then uvcSinkEnd p else uvcSinkFrame p
        msgRelease m
    uvcSinkLoop ()

// ---------------------------------------------------------------------------
// Boot
// ---------------------------------------------------------------------------
// Before xHCI enumeration: claim the video class (devices found at boot are
// then configured as class devices and announced when the driver runs)
let uvcRegister () =
    uvcClassRing <- ringCreate 16
    uvcReply <- ringCreate 64
    uvcFrameRing <- ringCreate 64
    uvcVerdictRing <- ringCreate 16
    usbClassRegister 0x0E uvcClassRing
    if fwcfgFind "opt/fsc/uvctrace" <> 0 then uvcTrace <- 1

// After usbStackStart: the uvc and sink processes
let uvcStart () =
    if xhciFound = 1 then
        uvcPid <- spawnWith 65536 0 0 (fun () -> uvcLoop ())
        uvcSinkPid <- spawnWith 16384 0 0 (fun () -> uvcSinkLoop ())
        putS "[UVC] driver pid="
        putd uvcPid
        putS " sink pid="
        putd uvcSinkPid
        nl ()
