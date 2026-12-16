#!/usr/bin/env python3
# uvc_xhci_patch.py OS_DIR : add the USB class-driver interface (track W, agreed
# with L) to the xHCI driver process in OS_DIR/xhci.fs.  Exact-string patcher:
# re-run it on L's landed xhci.fs; every anchor is asserted.
#
# What it adds (everything runs inside the xHCI driver process; clients only
# exchange msgs over rings and hold buf handles):
#   * usbClassRing.[cls]: a client ring per USB interface class (data only).
#     Boot code fills it before enumeration (usbClassRegister).
#   * enumeration of a device with a registered interface class: the whole
#     config descriptor (<= 4 KiB) is kept in a buf, SET_CONFIGURATION, and only
#     alt-setting-0 endpoints are configured (iso endpoints were mapped to
#     EP_CONTROL and configs over 512 bytes were cut before).
#   * ATTACH / DETACH msgs to the class ring; a request ring per slot.
#   * requests (72-byte msgs, i64 fields; +8 unit = slot<<8 | dci, +32 buf,
#     +40 reply ring, +48 status, +56 offset in buf):
#       10 CTRL       +16 setup (bmRequestType | bRequest<<8 | wValue<<16 | wIndex<<32), +24 wLength
#       11 SET_IF     +16 interface | alt<<8: Configure Endpoint (drop old alt,
#                     add new; bandwidth error -> -28), then SET_INTERFACE
#       12 BULK_IN / 13 INTR_IN  +16 length; +24 actual on completion
#       14 ISO_IN     +16 TD count (1..32), +24 TD stride in the buf, +64 results
#                     buf: one i64 per TD = actual | cc<<32
#       15 EP_STOP    Stop Endpoint + dequeue to the enqueue position; the
#                     endpoint's queued requests complete with -125
#     status: 0 ok, -32 stall, -28 no bandwidth, -19 device gone, -22 bad
#     request, -11 queue full, -71 protocol error, -110 timeout, -125 cancelled.
#   * isoch TRBs (type 5: SIA, TBC/TLBPC, IOC|ISP per TD) and an endpoint
#     context writer with Mult / Max ESIT Payload / HS-FS interval encoding.
import sys, pathlib

p = pathlib.Path(sys.argv[1]) / "xhci.fs"
s = p.read_text()


def sub(old, new, count=1):
    global s
    n = s.count(old)
    assert n == count, f"anchor found {n}x (want {count}): {old[:70]!r}"
    s = s.replace(old, new)


assert "usbClassRing" not in s, "already patched"


# ---------------------------------------------------------------------------
# 0. per-ring size: class endpoint rings use the whole page (256 TRBs) so a
#    camera can keep ~20 ms of iso TDs queued, as Linux does (5 URBs x 32)
# ---------------------------------------------------------------------------
sub("let xhciAllocTrRing (slot: int) (dci: int) =",
    "// TRBs per transfer ring (0 = TR_RING_SIZE); class endpoint rings use 256 (track W)\nlet xhciTrSz : int[] = Array.zeroCreate 4096\n\nlet xhciAllocTrRing (slot: int) (dci: int) =")
sub("""        xhciTrIdx.[idx] <- 0
        xhciTrCycle.[idx] <- 1
    page""", """        xhciTrIdx.[idx] <- 0
        xhciTrCycle.[idx] <- 1
        xhciTrSz.[idx] <- 0
    page""")
sub("""    let nextWi = wi + 1
    if nextWi >= TR_RING_SIZE - 1 then""", """    let nextWi = wi + 1
    let rsz = if xhciTrSz.[idx] > 0 then xhciTrSz.[idx] else TR_RING_SIZE
    if nextWi >= rsz - 1 then""")

# ---------------------------------------------------------------------------
# A. class state + transfer-event handler (before xhciDispatchAsync)
# ---------------------------------------------------------------------------
A = r'''
// ----------------------------------------------------------------------------
// USB class drivers (track W): per-class client rings, per-slot request rings,
// in-flight transfer queues. All of it is touched only by the xHCI driver
// process (and by boot code before that process exists).
// ----------------------------------------------------------------------------
let USB_KIND_CLASS = 4
let USB_ESTALL = -32
let USB_ENOSPC = -28
let USB_EGONE = -19
let USB_EBADREQ = -22
let USB_EAGAIN = -11
let USB_EPROTO = -71
let USB_ETIMEDOUT = -110
let USB_ECANCELED = -125
let usbClassRing : int[] = Array.zeroCreate 256   // interface class -> client ring
let usbClsReq : int[] = Array.zeroCreate 128      // per slot: request ring
let usbClsCfg : int[] = Array.zeroCreate 128      // per slot: config descriptor buf
let usbClsCfgLen : int[] = Array.zeroCreate 128
let usbClsCls : int[] = Array.zeroCreate 128      // per slot: claimed interface class
let usbClsAlt : int[] = Array.zeroCreate 4096     // slot*32 + interface -> alt setting
let usbClsEpTy : int[] = Array.zeroCreate 4096    // slot*32 + dci -> xHCI EP type (0 = off)
let usbClsEpMp : int[] = Array.zeroCreate 4096    // slot*32 + dci -> wMaxPacketSize (raw)
let usbClsEpIf : int[] = Array.zeroCreate 4096    // slot*32 + dci -> interface
let usbClsEpHalt : int[] = Array.zeroCreate 4096  // slot*32 + dci -> halted, reset before next use
// In-flight queues: 32 endpoints x 16 requests
let usbCeKey : int[] = Array.zeroCreate 32        // slot*32 + dci, 0 = free
let usbCeQ : int[] = Array.zeroCreate 512
let usbCeHead : int[] = Array.zeroCreate 32
let usbCeCount : int[] = Array.zeroCreate 32
let usbCeTd : int[] = Array.zeroCreate 32         // TDs done of the head request
let usbCeTrbs : int[] = Array.zeroCreate 32       // TRBs on the ring
let mutable usbClsTrace = 0

let usbClassRegister (cls: int) (ring: int) =
    if cls > 0 && cls < 256 then usbClassRing.[cls] <- ring

let usbCeFind (key: int) =
    let mutable r = -1
    let mutable i = 0
    while i < 32 do
        if usbCeKey.[i] = key then
            r <- i
            i <- 32
        else i <- i + 1
    r

let usbCeGet (key: int) =
    let e = usbCeFind key
    if e >= 0 then e
    else
        let f = usbCeFind 0
        if f >= 0 then
            usbCeKey.[f] <- key
            usbCeHead.[f] <- 0
            usbCeCount.[f] <- 0
            usbCeTd.[f] <- 0
            usbCeTrbs.[f] <- 0
        f

// Finish a request: drop the driver's buf references, status, reply ring
let usbClsDone (m: int) (status: int) =
    let p = msgPayload m
    let b = ptrRead64 (p + 32)
    if b <> 0 then
        ptrWrite64 (p + 32) 0
        bufRelease b
    let r = ptrRead64 (p + 64)
    if ptrRead64 p = 14 && r <> 0 then
        ptrWrite64 (p + 64) 0
        bufRelease r
    ptrWrite64 (p + 48) status
    if usbClsTrace = 1 then
        putS "[USB-CLS] done op="
        putd (ptrRead64 p)
        putS " st="
        putd status
        nl ()
    if ringTryWriteWake (ptrRead64 (p + 40)) m = 0 then msgRelease m

// Fail a request the driver never took buf references for
let usbClsReject (m: int) (status: int) =
    let p = msgPayload m
    ptrWrite64 (p + 32) 0
    if ptrRead64 p = 14 then ptrWrite64 (p + 64) 0
    usbClsDone m status

let usbCcStatus (cc: int) =
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 0
    elif cc = 6 then USB_ESTALL
    elif cc = 0 then USB_ETIMEDOUT
    elif cc = 26 || cc = 27 then USB_ECANCELED
    else USB_EPROTO

// Pop the head request of endpoint entry e
let usbCePop (e: int) =
    let m = usbCeQ.[e * 16 + usbCeHead.[e]]
    usbCeHead.[e] <- (usbCeHead.[e] + 1) &&& 15
    usbCeCount.[e] <- usbCeCount.[e] - 1
    usbCeTd.[e] <- 0
    m

// ISO TD finished: record actual | cc<<32; the request completes after its last TD
let usbClsIsoTd (e: int) (m: int) (cc: int) (resid: int) =
    let p = msgPayload m
    let td = usbCeTd.[e]
    let len = ptrRead64 (p + 24)
    let actual = if resid > len then 0 else len - resid
    let ra = bufAt (ptrRead64 (p + 64)) (td * 8) 8
    if ra <> 0 then ptrWrite64 ra (actual ||| ((cc &&& 0xFF) <<< 32))
    usbCeTd.[e] <- td + 1
    usbCeTrbs.[e] <- usbCeTrbs.[e] - 1
    if td + 1 >= ptrRead64 (p + 16) then
        let _ = usbCePop e
        usbClsDone m 0

// A transfer event on a class endpoint (async dispatch). One event per TD:
// IOC and ISP sit on the TD's only TRB. Events without a TRB (ring
// under/overrun) carry no TD.
let usbClsXferEvent (slot: int) (ep: int) =
    let cc = trbCompCode xEvtStatus
    let resid = xEvtStatus &&& 0xFFFFFF
    let e = usbCeFind (slot * 32 + ep)
    let noTd = (xEvtParamLo = 0 && xEvtParamHi = 0) || cc = 14 || cc = 15
    if e >= 0 && noTd = false && usbCeCount.[e] > 0 then
        let m = usbCeQ.[e * 16 + usbCeHead.[e]]
        let p = msgPayload m
        if ptrRead64 p = 14 then usbClsIsoTd e m cc resid
        else
            let len = ptrRead64 (p + 16)
            ptrWrite64 (p + 24) (if resid > len then 0 else len - resid)
            usbCeTrbs.[e] <- usbCeTrbs.[e] - 1
            let _ = usbCePop e
            if cc = 6 then usbClsEpHalt.[slot * 32 + ep] <- 1
            usbClsDone m (usbCcStatus cc)
'''
sub("// An event nobody is synchronously waiting for\nlet xhciDispatchAsync () =",
    A + "\n// An event nobody is synchronously waiting for\nlet xhciDispatchAsync () =")

sub("""        if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] = 1 then
            xhciHidDone slot (trbCompCode xEvtStatus)
""", """        if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] = 1 then
            xhciHidDone slot (trbCompCode xEvtStatus)
        elif slot < 128 && usbKind.[slot] = USB_KIND_CLASS then
            usbClsXferEvent slot ep
""")

# ---------------------------------------------------------------------------
# C. class enumeration + endpoint configuration (before the config parser)
# ---------------------------------------------------------------------------
C = r'''
// --- Class devices: endpoint contexts from the kept config descriptor ---
let usbClsTmpDci : int[] = Array.zeroCreate 32
let usbClsTmpTy : int[] = Array.zeroCreate 32
let usbClsTmpMp : int[] = Array.zeroCreate 32
let usbClsTmpIv : int[] = Array.zeroCreate 32
let usbClsTmpIf : int[] = Array.zeroCreate 32

// xHCI endpoint type from bmAttributes + direction
let usbClsEpType (attr: int) (dirIn: int) =
    let t = attr &&& 3
    if t = 1 then (if dirIn = 1 then 5 else 1)
    elif t = 2 then (if dirIn = 1 then EP_BULK_IN else EP_BULK_OUT)
    elif t = 3 then (if dirIn = 1 then EP_INTR_IN else 3)
    else EP_CONTROL

// Endpoint context Interval: HS/SS periodic = bInterval - 1 (2^n microframes);
// FS iso = bInterval - 1 + 3; FS/LS interrupt = log2(bInterval ms * 8)
let usbClsInterval (spd: int) (attr: int) (bInterval: int) =
    let t = attr &&& 3
    let bi = if bInterval < 1 then 1 else bInterval
    if t = 0 || t = 2 then 0
    elif spd = XSPEED_HIGH || spd = XSPEED_SUPER then (if bi > 16 then 15 else bi - 1)
    elif t = 1 then (if bi > 16 then 18 else bi + 2)
    else
        let mutable n = 3
        let mutable v = 1
        while v * 2 <= bi && n < 10 do
            v <- v * 2
            n <- n + 1
        n

// Collect the endpoints of (ifNum, alt); ifNum = -1: alt `alt` of every
// interface. Returns the count (<= 32) in usbClsTmp*.
let usbClsCollect (slot: int) (ifNum: int) (alt: int) =
    let b = bufAddr usbClsCfg.[slot]
    let len = usbClsCfgLen.[slot]
    let spd = xhciSlotSpeed.[slot]
    let mutable n = 0
    let mutable curIf = -1
    let mutable curAlt = -1
    let mutable pos = 0
    while pos + 2 <= len do
        let dl = ptrRead8 (b + pos)
        let dt = ptrRead8 (b + pos + 1)
        if dl < 2 then pos <- len
        else
            if dt = USB_DESC_INTERFACE && dl >= 9 then
                curIf <- ptrRead8 (b + pos + 2)
                curAlt <- ptrRead8 (b + pos + 3)
            elif dt = USB_DESC_ENDPOINT && dl >= 7 && n < 32 && curAlt = alt && (ifNum < 0 || curIf = ifNum) then
                let a = ptrRead8 (b + pos + 2)
                let attr = ptrRead8 (b + pos + 3)
                let dirIn = (a >>> 7) &&& 1
                usbClsTmpDci.[n] <- (a &&& 15) * 2 + dirIn
                usbClsTmpTy.[n] <- usbClsEpType attr dirIn
                usbClsTmpMp.[n] <- ptrRead8 (b + pos + 4) ||| (ptrRead8 (b + pos + 5) <<< 8)
                usbClsTmpIv.[n] <- usbClsInterval spd attr (ptrRead8 (b + pos + 6))
                usbClsTmpIf.[n] <- curIf
                n <- n + 1
            pos <- pos + dl
    n

let usbClsWriteEp (inCtx: int) (dci: int) (ty: int) (mp: int) (intv: int) (ring: int) =
    let maxp = mp &&& 0x7FF
    let mult = if ty = 1 || ty = 5 || ty = 3 || ty = EP_INTR_IN then (mp >>> 11) &&& 3 else 0
    let periodic = ty = 1 || ty = 5 || ty = 3 || ty = EP_INTR_IN
    let mutable ep = structAt<XhciEpCtx> (inCtx + (dci + 1) * xhciCtxSize)
    ep.epState <- 0
    ep.rsvd0 <- 0
    ep.mult <- mult
    ep.maxPStreams <- 0
    ep.rsvd1 <- 0
    ep.interval <- intv
    ep.rsvd2 <- 0
    ep.rsvd3 <- 0
    ep.cErr <- (if ty = 1 || ty = 5 then 0 else 3)
    ep.epType <- ty
    ep.rsvd4 <- 0
    ep.maxBurstSize <- 0
    ep.maxPacketSize <- maxp
    ep.trDeqLo <- (ring &&& 0xFFFFFFFF) ||| 1
    ep.trDeqHi <- (ring >>> 32) &&& 0xFFFFFFFF
    ep.avgTrbLen <- (if periodic then maxp * (mult + 1) else 1024)
    ep.maxESITPayload <- (if periodic then maxp * (mult + 1) else 0)
    ep.dw5 <- 0
    ep.dw6 <- 0
    ep.dw7 <- 0

// Drop endpoint entry state (no transfers left on it)
let usbClsEpOff (idx: int) =
    usbClsEpTy.[idx] <- 0
    usbClsEpMp.[idx] <- 0
    usbClsEpHalt.[idx] <- 0
    if xhciTrBase.[idx] <> 0 then
        pageFree xhciTrBase.[idx]
        xhciTrBase.[idx] <- 0
    xhciTrSz.[idx] <- 0

// Highest configured DCI of a slot (EP0 = 1)
let usbClsMaxDci (slot: int) =
    let mutable m = 1
    let mutable d = 2
    while d < 32 do
        if usbClsEpTy.[slot * 32 + d] <> 0 then m <- d
        d <- d + 1
    m

// Configure Endpoint: drop the endpoints of `ifNum`'s current alt and add
// those of `alt` (ifNum = -1: add alt `alt` of every interface). An endpoint
// in both (same address in every alt) is dropped and added: reconfigured.
// Rings and bookkeeping change only when the command succeeds, so a
// bandwidth error leaves the old alt running. Returns the cc.
let usbClsNewRing : int[] = Array.zeroCreate 32

let usbClsConfigure (slot: int) (ifNum: int) (alt: int) =
    let inCtx = xhciInCtx.[slot]
    memzero inCtx 4096
    let mutable drop = 0
    if ifNum >= 0 then
        let mutable d = 2
        while d < 32 do
            let idx = slot * 32 + d
            if usbClsEpTy.[idx] <> 0 && usbClsEpIf.[idx] = ifNum then drop <- drop ||| (1 <<< d)
            d <- d + 1
    let n = usbClsCollect slot ifNum alt
    let mutable add = 1
    let mutable i = 0
    while i < n do
        let dci = usbClsTmpDci.[i]
        if dci >= 2 then
            let ring = pageAlloc ()
            memzero ring 4096
            usbClsNewRing.[dci] <- ring
            usbClsWriteEp inCtx dci usbClsTmpTy.[i] usbClsTmpMp.[i] usbClsTmpIv.[i] ring
            add <- add ||| (1 <<< dci)
        i <- i + 1
    let mutable maxDci = 1
    let mutable d2 = 2
    while d2 < 32 do
        let on = usbClsEpTy.[slot * 32 + d2] <> 0 && (drop &&& (1 <<< d2)) = 0
        if on || (add &&& (1 <<< d2)) <> 0 then maxDci <- d2
        d2 <- d2 + 1
    xhciInputCtrlCtx inCtx add drop
    xhciWriteSlotCtx inCtx xhciSlotSpeed.[slot] 0 maxDci xhciSlotPort.[slot]
    let cc = xhciCommand (inCtx &&& 0xFFFFFFFF) ((inCtx >>> 32) &&& 0xFFFFFFFF) 0 TRB_CONFIGURE_EP (slot <<< 24)
    if cc = CC_SUCCESS then
        let mutable d = 2
        while d < 32 do
            if (drop &&& (1 <<< d)) <> 0 then usbClsEpOff (slot * 32 + d)
            d <- d + 1
    let mutable j = 0
    while j < n do
        let dci = usbClsTmpDci.[j]
        if dci >= 2 then
            let idx = slot * 32 + dci
            if cc = CC_SUCCESS then
                if xhciTrBase.[idx] <> 0 then pageFree xhciTrBase.[idx]
                xhciTrBase.[idx] <- usbClsNewRing.[dci]
                xhciTrIdx.[idx] <- 0
                xhciTrCycle.[idx] <- 1
                xhciTrSz.[idx] <- 256
                usbClsEpTy.[idx] <- usbClsTmpTy.[j]
                usbClsEpMp.[idx] <- usbClsTmpMp.[j]
                usbClsEpIf.[idx] <- usbClsTmpIf.[j]
                usbClsEpHalt.[idx] <- 0
            else pageFree usbClsNewRing.[dci]
            usbClsNewRing.[dci] <- 0
        j <- j + 1
    cc

// A device with an interface of a registered class: keep the whole config
// descriptor, SET_CONFIGURATION, configure alt 0 of every interface.
let usbClsEnumerate (slot: int) (configVal: int) (totalLen: int) (cls: int) =
    let len = if totalLen > 4096 then 4096 else totalLen
    let cb = bufAlloc 4096
    if cb = 0 then 0
    else
    memzero (bufAddr cb) 4096
    let cc = usbGetDescriptor slot USB_DESC_CONFIG 0 (bufAddr cb) len
    if cc <> CC_SUCCESS && cc <> CC_SHORT_PACKET then
        putS "[USB] class cfg read fail cc="
        putd cc
        nl ()
        bufRelease cb
        0
    else
    bufSetLen cb len
    usbClsCfg.[slot] <- cb
    usbClsCfgLen.[slot] <- len
    usbClsCls.[slot] <- cls
    let mutable i = 0
    while i < 32 do
        usbClsAlt.[slot * 32 + i] <- 0
        usbClsEpTy.[slot * 32 + i] <- 0
        usbClsEpHalt.[slot * 32 + i] <- 0
        i <- i + 1
    let sc = usbSetConfig slot configVal
    let ec = usbClsConfigure slot (-1) 0
    if usbClsReq.[slot] = 0 then usbClsReq.[slot] <- ringCreate 64
    usbKind.[slot] <- USB_KIND_CLASS
    putS "[USB] class device slot="
    putd slot
    putS " cls="
    putx8 cls
    putS " cfg="
    putd len
    putS " setcfg="
    putd sc
    putS " eps="
    putd ec
    nl ()
    4
'''
sub("// --- Parse config descriptor and enumerate device ---\n",
    C + "\n// --- Parse config descriptor and enumerate device ---\n")

# D. hook the class check into xhciEnumerateDevice
sub("""    let mutable ifNum = 0
    let mutable pos = 0
    while pos < fetchLen - 1 do""", """    let mutable ifNum = 0
    let mutable clsHit = 0
    let mutable pos = 0
    while pos < fetchLen - 1 do""")
sub("""            ifProtocol <- ptrRead8 (buf + pos + 7)
""", """            ifProtocol <- ptrRead8 (buf + pos + 7)
            if clsHit = 0 && usbClassRing.[ifClass &&& 0xFF] <> 0 then clsHit <- ifClass
""")
sub("""    if numEps = 0 then 0
    else

    let setCfgCc = usbSetConfig slot configVal""", """    if clsHit <> 0 then usbClsEnumerate slot configVal totalLen clsHit
    else

    if numEps = 0 then 0
    else

    let setCfgCc = usbSetConfig slot configVal""")

# ---------------------------------------------------------------------------
# G. request service (before usbReqServe)
# ---------------------------------------------------------------------------
G = r'''
// --- Class requests (driver process) ---
let TRB_STOP_EP = 15

// Halted endpoint: Reset Endpoint + dequeue to our enqueue position
let usbClsResetEp (slot: int) (dci: int) =
    let _ = xhciCommand 0 0 0 TRB_RESET_EP ((slot <<< 24) ||| (dci <<< 16))
    let idx = slot * 32 + dci
    let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
    let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    usbClsEpHalt.[idx] <- 0

// Complete every queued request of an endpoint entry
let usbCeFlush (e: int) (status: int) =
    while usbCeCount.[e] > 0 do
        let m = usbCePop e
        usbClsDone m status
    usbCeTrbs.[e] <- 0

let usbClsFlushIf (slot: int) (ifNum: int) (status: int) =
    let mutable e = 0
    while e < 32 do
        let k = usbCeKey.[e]
        if k <> 0 && k / 32 = slot && (ifNum < 0 || usbClsEpIf.[k] = ifNum) then
            usbCeFlush e status
            usbCeKey.[e] <- 0
        e <- e + 1

let usbClsCtrl (m: int) (slot: int) =
    let p = msgPayload m
    let setup = ptrRead64 (p + 16)
    let bm = setup &&& 0xFF
    let rq = (setup >>> 8) &&& 0xFF
    let wl = ptrRead64 (p + 24) &&& 0xFFFF
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    // SET_ADDRESS / SET_CONFIGURATION / SET_INTERFACE belong to the driver
    let owned = (bm &&& 0x60) = 0 && (rq = 5 || rq = 9 || rq = 11)
    if owned || (wl > 0 && (bufValid buf = 0 || off < 0 || off + wl > bufCap buf)) then usbClsReject m USB_EBADREQ
    else
        if wl > 0 then bufRetain buf else ptrWrite64 (p + 32) 0
        let addr = if wl > 0 then bufAddr buf + off else 0
        let cc = xhciControlXfer slot bm rq ((setup >>> 16) &&& 0xFFFF) ((setup >>> 32) &&& 0xFFFF) wl addr ((bm >>> 7) &&& 1)
        if cc = 6 then usbClsResetEp slot 1
        ptrWrite64 (p + 24) wl
        usbClsDone m (usbCcStatus cc)

let usbClsSetIf (m: int) (slot: int) =
    let p = msgPayload m
    let ifNum = ptrRead64 (p + 16) &&& 0xFF
    let alt = (ptrRead64 (p + 16) >>> 8) &&& 0xFF
    ptrWrite64 (p + 32) 0
    usbClsFlushIf slot ifNum USB_ECANCELED
    let cc = usbClsConfigure slot ifNum alt
    if cc = 7 || cc = 8 then usbClsDone m USB_ENOSPC
    elif cc <> CC_SUCCESS then usbClsDone m USB_EPROTO
    else
        usbClsAlt.[slot * 32 + ifNum] <- alt
        let cc2 = xhciControlXfer slot 0x01 11 alt ifNum 0 0 0
        if cc2 = 6 then usbClsResetEp slot 1
        usbClsDone m (usbCcStatus cc2)

// Queue a request on an endpoint entry; -1 when the queue / ring is full
let usbCePush (slot: int) (dci: int) (m: int) (trbs: int) =
    let e = usbCeGet (slot * 32 + dci)
    if e < 0 || usbCeCount.[e] >= 16 || usbCeTrbs.[e] + trbs > 240 then -1
    else
        usbCeQ.[e * 16 + ((usbCeHead.[e] + usbCeCount.[e]) &&& 15)] <- m
        usbCeCount.[e] <- usbCeCount.[e] + 1
        usbCeTrbs.[e] <- usbCeTrbs.[e] + trbs
        e

let usbClsEpReady (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    if usbClsEpTy.[idx] = 0 || xhciTrBase.[idx] = 0 then 0
    else
        if usbClsEpHalt.[idx] = 1 then usbClsResetEp slot dci
        1

let usbClsBulk (m: int) (slot: int) (dci: int) =
    let p = msgPayload m
    let len = ptrRead64 (p + 16)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let a = if bufValid buf = 1 && off >= 0 && len > 0 && off + len <= bufCap buf then bufAddr buf + off else 0
    if a = 0 || (a &&& 0xFFFF) + len > 0x10000 || (dci &&& 1) = 0 || usbClsEpReady slot dci = 0 then usbClsReject m USB_EBADREQ
    elif usbCePush slot dci m 1 < 0 then usbClsReject m USB_EAGAIN
    else
        bufRetain buf
        ptrWrite64 (p + 24) 0
        xhciTrPut slot dci (a &&& 0xFFFFFFFF) ((a >>> 32) &&& 0xFFFFFFFF) len ((TRB_NORMAL <<< 10) ||| (1 <<< 5) ||| (1 <<< 2))
        xhciRingDoorbell slot dci

// One isoch TD (single TRB) of `len` bytes at `a`; HS: MaxBurst 0, so
// TBC = packets - 1 and TLBPC = 0
let usbClsIsoTrb (slot: int) (dci: int) (a: int) (len: int) (maxp: int) =
    let pk = if maxp > 0 then (len + maxp - 1) / maxp else 1
    let tbc = if pk < 1 then 0 elif pk > 4 then 3 else pk - 1
    let ctrl = (5 <<< 10) ||| (1 <<< 5) ||| (1 <<< 2) ||| (tbc <<< 7) ||| (1 <<< 31)
    xhciTrPut slot dci (a &&& 0xFFFFFFFF) ((a >>> 32) &&& 0xFFFFFFFF) len ctrl

let usbClsIso (m: int) (slot: int) (dci: int) =
    let p = msgPayload m
    let n = ptrRead64 (p + 16)
    let stride = ptrRead64 (p + 24)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let res = ptrRead64 (p + 64)
    let mp = usbClsEpMp.[slot * 32 + dci]
    let esit = (mp &&& 0x7FF) * (((mp >>> 11) &&& 3) + 1)
    let tdLen = if stride < esit then stride else esit
    let okBuf = bufValid buf = 1 && bufValid res = 1 && off >= 0 && off + n * stride <= bufCap buf && n * 8 <= bufCap res
    let a0 = if okBuf then bufAddr buf + off else 0
    // no TD may cross a 64 KiB boundary
    let cross = if stride <= 0 || 0x10000 % stride <> 0 || a0 % stride <> 0 then 1 else 0
    if n < 1 || n > 32 || a0 = 0 || tdLen <= 0 || cross = 1 || usbClsEpTy.[slot * 32 + dci] <> 5 || usbClsEpReady slot dci = 0 then usbClsReject m USB_EBADREQ
    elif usbCePush slot dci m n < 0 then usbClsReject m USB_EAGAIN
    else
        bufRetain buf
        bufRetain res
        ptrWrite64 (p + 24) tdLen
        let mutable i = 0
        while i < n do
            usbClsIsoTrb slot dci (a0 + i * stride) tdLen (mp &&& 0x7FF)
            i <- i + 1
        xhciRingDoorbell slot dci

let usbClsStop (m: int) (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    ptrWrite64 (msgPayload m + 32) 0
    if usbClsEpTy.[idx] = 0 || xhciTrBase.[idx] = 0 then usbClsDone m USB_EBADREQ
    else
        let cc = xhciCommand 0 0 0 TRB_STOP_EP ((slot <<< 24) ||| (dci <<< 16))
        let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
        let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
        let e = usbCeFind idx
        if e >= 0 then
            usbCeFlush e USB_ECANCELED
            usbCeKey.[e] <- 0
        usbClsDone m (if cc = CC_SUCCESS || cc = 19 then 0 else USB_EPROTO)

let usbClsServe (m: int) =
    let p = msgPayload m
    let op = ptrRead64 p
    let unit = ptrRead64 (p + 8)
    let slot = (unit >>> 8) &&& 0x7F
    let dci = unit &&& 0x1F
    if usbClsTrace = 1 then
        putS "[USB-CLS] op="
        putd op
        putS " slot="
        putd slot
        putS " dci="
        putd dci
        nl ()
    if usbKind.[slot] <> USB_KIND_CLASS then usbClsReject m USB_EGONE
    elif op = 10 then usbClsCtrl m slot
    elif op = 11 then usbClsSetIf m slot
    elif op = 12 || op = 13 then usbClsBulk m slot dci
    elif op = 14 then usbClsIso m slot dci
    elif op = 15 then usbClsStop m slot dci
    else usbClsReject m USB_EBADREQ

// Device gone: fail queued and waiting requests, tell the client
let usbClsGone (slot: int) =
    usbClsFlushIf slot (-1) USB_EGONE
    let r = usbClsReq.[slot]
    if r <> 0 then
        let mutable m = ringTryRead r
        while m > 0 do
            usbClsReject m USB_EGONE
            m <- ringTryRead r
    let mutable i = 0
    while i < 32 do
        usbClsEpTy.[slot * 32 + i] <- 0
        usbClsEpHalt.[slot * 32 + i] <- 0
        i <- i + 1
    let cr = usbClassRing.[usbClsCls.[slot] &&& 0xFF]
    let dm = if cr <> 0 then msgAlloc 72 else 0
    if dm <> 0 then
        let p = msgPayload dm
        ptrWrite64 p 2
        ptrWrite64 (p + 8) (slot <<< 8)
        ptrWrite64 (p + 32) 0
        if ringTryWriteWake cr dm = 0 then msgRelease dm
    if usbClsCfg.[slot] <> 0 then bufRelease usbClsCfg.[slot]
    usbClsCfg.[slot] <- 0
    usbClsCfgLen.[slot] <- 0

// Configured class device: ATTACH to the client with a reference to the
// config descriptor buf (the client releases it)
let usbClsAttach (slot: int) =
    let cr = usbClassRing.[usbClsCls.[slot] &&& 0xFF]
    let m = if cr <> 0 then msgAlloc 72 else 0
    if m <> 0 then
        let p = msgPayload m
        bufRetain usbClsCfg.[slot]
        ptrWrite64 p 1
        ptrWrite64 (p + 8) (slot <<< 8)
        ptrWrite64 (p + 16) xhciSlotSpeed.[slot]
        ptrWrite64 (p + 24) usbClsCfgLen.[slot]
        ptrWrite64 (p + 32) usbClsCfg.[slot]
        ptrWrite64 (p + 40) usbClsReq.[slot]
        ptrWrite64 (p + 48) xhciSlotPort.[slot]
        ptrWrite64 (p + 56) 0
        if ringTryWriteWake cr m = 0 then
            bufRelease usbClsCfg.[slot]
            msgRelease m
'''
sub("let usbReqServe (m: int) =\n", G + "\nlet usbReqServe (m: int) =\n")

sub("""    if usbKind.[slot] <> USB_KIND_MSC || usbMscReady.[slot] = 0 then usbReqReject m USB_ENODEV""",
    """    if usbKind.[slot] = USB_KIND_CLASS then usbClsServe m
    elif usbKind.[slot] <> USB_KIND_MSC || usbMscReady.[slot] = 0 then usbReqReject m USB_ENODEV""")

sub("""        if usbKind.[slot] = USB_KIND_MSC then
            usbServeRing usbMscReq.[slot]
            usbServeRing usbMscReq2.[slot]
        slot <- slot + 1""", """        if usbKind.[slot] = USB_KIND_MSC then
            usbServeRing usbMscReq.[slot]
            usbServeRing usbMscReq2.[slot]
        if usbKind.[slot] = USB_KIND_CLASS then usbServeRing usbClsReq.[slot]
        slot <- slot + 1""")

sub("""    if k = USB_KIND_MSC then
        let _ = usbMscAnnounce slot
        ()
""", """    if k = USB_KIND_MSC then
        let _ = usbMscAnnounce slot
        ()
    if k = USB_KIND_CLASS then usbClsAttach slot
""")

sub("""    if k = USB_KIND_MSC then
        usbDrainGone slot""", """    if k = USB_KIND_CLASS then usbClsGone slot
    if k = USB_KIND_MSC then
        usbDrainGone slot""")

sub("""        if usbKind.[slot] = USB_KIND_MSC && usbMscReq.[slot] <> 0 then
            e <- Choose(Recv usbMscReq.[slot], e)
            e <- Choose(Recv usbMscReq2.[slot], e)""", """        if usbKind.[slot] = USB_KIND_MSC && usbMscReq.[slot] <> 0 then
            e <- Choose(Recv usbMscReq.[slot], e)
            e <- Choose(Recv usbMscReq2.[slot], e)
        if usbKind.[slot] = USB_KIND_CLASS && usbClsReq.[slot] <> 0 then
            e <- Choose(Recv usbClsReq.[slot], e)""")

# usbcls trace knob next to usbtrace
sub("""        if tk <> 0 then
            usbReqTrace <- 1
            usbMscTrace <- 1""", """        if tk <> 0 then
            usbReqTrace <- 1
            usbMscTrace <- 1
            usbClsTrace <- 1""")

p.write_text(s)
print("patched", p)
