[<AutoOpen>]
module Xhci

// ============================================================================
// xHCI USB 3.0 Host Controller + USB Keyboard / Mouse / Mass Storage
// ============================================================================

// --- Helpers ---
let memcpy (dst: int) (src: int) (len: int) =
    let mutable i = 0
    while i < len do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

let pciReadBar64 (bus: int) (dev: int) (func: int) (barIdx: int) =
    let lo = pciRead32 bus dev func (0x10 + barIdx * 4)
    let hi = pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)
    (lo &&& ~~~0xF) ||| (hi <<< 32)

// --- TRB type constants ---
let TRB_NORMAL = 1
let TRB_SETUP = 2
let TRB_DATA = 3
let TRB_STATUS = 4
let TRB_LINK = 6
let TRB_ENABLE_SLOT = 9
let TRB_ADDRESS_DEVICE = 11
let TRB_CONFIGURE_EP = 12
let TRB_NOOP_CMD = 23
let TRB_TRANSFER_EVENT = 32
let TRB_CMD_COMPLETION = 33
let TRB_PORT_STATUS_CHANGE = 34
let CC_SUCCESS = 1
let CC_SHORT_PACKET = 13
let XSPEED_FULL = 1
let XSPEED_LOW = 2
let XSPEED_HIGH = 3
let XSPEED_SUPER = 4
let EP_CONTROL = 4
let EP_BULK_OUT = 2
let EP_BULK_IN = 6
let EP_INTR_IN = 7
let USB_DESC_DEVICE = 1
let USB_DESC_CONFIG = 2
let USB_DESC_INTERFACE = 4
let USB_DESC_ENDPOINT = 5
let USB_CLASS_HID = 3
let USB_CLASS_MSC = 8
let HID_PROTO_KBD = 1
let HID_PROTO_MOUSE = 2
let CBW_SIG = 0x43425355
let CSW_SIG = 0x53425355
let CMD_RING_SIZE = 64
let EVT_RING_SIZE = 256
let TR_RING_SIZE = 64

// --- Struct types ---
[<Struct>]
type Trb = {
    mutable paramLo: int
    mutable paramHi: int
    mutable status: int
    mutable control: int
}

[<Struct>]
type ErstEntry = {
    mutable rsBaseLo: int
    mutable rsBaseHi: int
    mutable rsSize: int
    mutable rsvd: int
}

// xHCI Slot Context (32 bytes)
[<Struct>]
type XhciSlotCtx = {
    [<Bits 20>] mutable routeString: int
    [<Bits 4>]  mutable speed: int
    [<Bits 1>]  mutable rsvd0: int
    [<Bits 1>]  mutable mtt: int
    [<Bits 1>]  mutable hub: int
    [<Bits 5>]  mutable ctxEntries: int
    [<Bits 16>] mutable maxExitLatency: int
    [<Bits 8>]  mutable rootHubPort: int
    [<Bits 8>]  mutable numPorts: int
    mutable dw2: int
    mutable dw3: int
    mutable dw4: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Endpoint Context (32 bytes)
[<Struct>]
type XhciEpCtx = {
    [<Bits 3>]  mutable epState: int
    [<Bits 5>]  mutable rsvd0: int
    [<Bits 2>]  mutable mult: int
    [<Bits 5>]  mutable maxPStreams: int
    [<Bits 1>]  mutable rsvd1: int
    [<Bits 8>]  mutable interval: int
    [<Bits 8>]  mutable rsvd2: int
    [<Bits 1>]  mutable rsvd3: int
    [<Bits 2>]  mutable cErr: int
    [<Bits 3>]  mutable epType: int
    [<Bits 2>]  mutable rsvd4: int
    [<Bits 8>]  mutable maxBurstSize: int
    [<Bits 16>] mutable maxPacketSize: int
    mutable trDeqLo: int
    mutable trDeqHi: int
    [<Bits 16>] mutable avgTrbLen: int
    [<Bits 16>] mutable maxESITPayload: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Input Control Context (32 bytes)
[<Struct>]
type XhciInputCtrlCtx = {
    mutable dropFlags: int
    mutable addFlags: int
    mutable dw2: int
    mutable dw3: int
    mutable dw4: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Interrupter Register Set (32 bytes)
[<Struct>]
type XhciIntr = {
    mutable iman: int
    mutable imod: int
    mutable erstsz: int
    mutable rsvd: int
    mutable erstbaLo: int
    mutable erstbaHi: int
    mutable erdpLo: int
    mutable erdpHi: int
}

// --- xHCI global state ---
let mutable xhciFound = 0
let mutable xhciBus = 0
let mutable xhciDev = 0
let mutable xhciFunc = 0
let mutable xhciBar = 0

let mutable xhciOpBase = 0
let mutable xhciRtBase = 0
let mutable xhciDbBase = 0
let mutable xhciMaxSlots = 0
let mutable xhciMaxPorts = 0
let mutable xhciCtxSize = 32

// Command ring
let mutable xhciCmdRing = 0
let mutable xhciCmdIdx = 0
let mutable xhciCmdCycle = 1

// Event ring
let mutable xhciEvtRing = 0
let mutable xhciEvtIdx = 0
let mutable xhciEvtCycle = 1
let mutable xhciEvtErst = 0

// DCBAAP
let mutable xhciDcbaap = 0

// Per-slot context pages
let mutable xhciOutCtx = Array.zeroCreate<int> 128
let mutable xhciInCtx = Array.zeroCreate<int> 128

// Transfer rings: indexed by slot*32+dci
let mutable xhciTrBase = Array.zeroCreate<int> 4096
let mutable xhciTrIdx = Array.zeroCreate<int> 4096
let mutable xhciTrCycle = Array.zeroCreate<int> 4096

// Device info per slot
let mutable xhciSlotPort = Array.zeroCreate<int> 128
let mutable xhciSlotSpeed = Array.zeroCreate<int> 128

// Interrupt notification
let mutable xhciEvtFlag = 0

// Current event TRB (set by xhciPollEvent)
let mutable xEvtParamLo = 0
let mutable xEvtParamHi = 0
let mutable xEvtStatus = 0
let mutable xEvtControl = 0

// USB device tracking
let mutable usbKbdSlot = 0
let mutable usbKbdDci = 0
let mutable usbKbdBuf = 0
let mutable usbMouseSlot = 0
let mutable usbMouseDci = 0
let mutable usbMouseBuf = 0
let mutable usbMscSlot = 0
let mutable usbMscDciIn = 0
let mutable usbMscDciOut = 0
let mutable usbMscBuf = 0
let mutable usbMscTag = 0

// --- PCI discovery ---
let xhciPciScan () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if xhciFound = 0 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                if vid <> 0xFFFF then
                    let classCode = pciRead32 0 dev func 0x08
                    let baseClass = (classCode >>> 24) &&& 0xFF
                    let subClass = (classCode >>> 16) &&& 0xFF
                    let progIf = (classCode >>> 8) &&& 0xFF
                    if baseClass = 0x0C && subClass = 0x03 && progIf = 0x30 then
                        xhciBar <- pciReadBar64 0 dev func 0
                        xhciBus <- 0
                        xhciDev <- dev
                        xhciFunc <- func
                        xhciFound <- 1
            func <- func + 1
        dev <- dev + 1

// --- TRB helpers ---
let trbType (ctrl: int) = (ctrl >>> 10) &&& 0x3F
let trbSlotId (ctrl: int) = (ctrl >>> 24) &&& 0xFF
let trbCompCode (st: int) = (st >>> 24) &&& 0xFF

// --- Ring management ---
let xhciCmdPut (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    let off = xhciCmdRing + xhciCmdIdx * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    t.control <- xhciCmdCycle ||| (ty <<< 10) ||| flags
    xhciCmdIdx <- xhciCmdIdx + 1
    if xhciCmdIdx >= CMD_RING_SIZE - 1 then
        let loff = xhciCmdRing + xhciCmdIdx * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- xhciCmdRing &&& 0xFFFFFFFF
        lt.paramHi <- (xhciCmdRing >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        lt.control <- xhciCmdCycle ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciCmdCycle <- xhciCmdCycle ^^^ 1
        xhciCmdIdx <- 0
    ptrWrite32 (xhciDbBase + 0) 0

// TRBs per transfer ring (0 = TR_RING_SIZE); class endpoint rings use 256 (track W)
let xhciTrSz : int[] = Array.zeroCreate 4096

let xhciAllocTrRing (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    let page = pageAlloc ()
    if page <> 0 then
        memzero page 4096
        xhciTrBase.[idx] <- page
        xhciTrIdx.[idx] <- 0
        xhciTrCycle.[idx] <- 1
        xhciTrSz.[idx] <- 0
    page

let xhciTrPut (slot: int) (dci: int) (plo: int) (phi: int) (st: int) (ctrl: int) =
    let idx = slot * 32 + dci
    let ring = xhciTrBase.[idx]
    let wi = xhciTrIdx.[idx]
    let cyc = xhciTrCycle.[idx]
    let off = ring + wi * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    // Write control last — cycle bit ownership transfer
    cpuMfence ()
    t.control <- (ctrl &&& ~~~1) ||| cyc
    let nextWi = wi + 1
    let rsz = if xhciTrSz.[idx] > 0 then xhciTrSz.[idx] else TR_RING_SIZE
    if nextWi >= rsz - 1 then
        let loff = ring + nextWi * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- ring &&& 0xFFFFFFFF
        lt.paramHi <- (ring >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        cpuMfence ()
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1) ||| (ctrl &&& 0x10)
        xhciTrCycle.[idx] <- cyc ^^^ 1
        xhciTrIdx.[idx] <- 0
    else
        xhciTrIdx.[idx] <- nextWi

let xhciRingDoorbell (slot: int) (dci: int) =
    cpuMfence ()
    ptrWrite32 (xhciDbBase + slot * 4) dci

let xhciPollEvent () =
    let off = xhciEvtRing + xhciEvtIdx * 16
    let ctrl = ptrRead32 (off + 12)
    if (ctrl &&& 1) = xhciEvtCycle then
        xEvtParamLo <- ptrRead32 off
        xEvtParamHi <- ptrRead32 (off + 4)
        xEvtStatus <- ptrRead32 (off + 8)
        xEvtControl <- ctrl
        1
    else 0

let xhciAckEvent () =
    xhciEvtIdx <- xhciEvtIdx + 1
    if xhciEvtIdx >= EVT_RING_SIZE then
        xhciEvtIdx <- 0
        xhciEvtCycle <- xhciEvtCycle ^^^ 1
    let erdp = xhciEvtRing + xhciEvtIdx * 16
    let mutable intr = structAt<XhciIntr> (xhciRtBase + 0x20)
    intr.erdpLo <- (erdp &&& 0xFFFFFFFF) ||| 0x8
    intr.erdpHi <- (erdp >>> 32) &&& 0xFFFFFFFF

// ----------------------------------------------------------------------------
// Per-slot device state (owned by the xHCI driver process once it runs)
// ----------------------------------------------------------------------------
let USB_KIND_KBD = 1
let USB_KIND_MOUSE = 2
let USB_KIND_MSC = 3
let usbKind : int[] = Array.zeroCreate 128       // per slot, 0 = free
let usbIntDci : int[] = Array.zeroCreate 128     // HID interrupt-IN endpoint
let usbHidBuf : int[] = Array.zeroCreate 128     // HID report page
let usbHidArmed : int[] = Array.zeroCreate 128
let usbHidIf : int[] = Array.zeroCreate 128
let usbMscIn : int[] = Array.zeroCreate 128      // MSC bulk-in / bulk-out DCIs
let usbMscOut : int[] = Array.zeroCreate 128
let usbMscPage : int[] = Array.zeroCreate 128    // CBW/CSW page
let usbMscReq : int[] = Array.zeroCreate 128     // request ring (bdev format; bdevPost's lock)
let usbMscReq2 : int[] = Array.zeroCreate 128    // same format, in-kernel clients (usbMscPost's lock)
let usbMscLock : int[] = Array.zeroCreate 128    // producer lock word per slot
let usbMscBlocks : int[] = Array.zeroCreate 128
let usbMscBs : int[] = Array.zeroCreate 128
let usbMscReady : int[] = Array.zeroCreate 128
let usbPortSlot : int[] = Array.zeroCreate 256   // root port -> slot
let usbPortPending : int[] = Array.zeroCreate 256
let mutable usbPortAny = 0
let mutable usbHidRing = 0       // driver -> HID client (msg ptrs)
let mutable usbDrvPid = 0        // xHCI driver process (0 = boot-time, synchronous)
let mutable usbHidLost = 0

// Synchronous waits match transfer events by slot + endpoint (0 = any)
let mutable xWaitSlot = 0
let mutable xWaitEp = 0

let xhciIsMyEvent (evtType: int) =
    let ty = trbType xEvtControl
    if ty <> evtType then 0
    elif ty <> TRB_TRANSFER_EVENT || xWaitSlot = 0 then 1
    elif trbSlotId xEvtControl = xWaitSlot && ((xEvtControl >>> 16) &&& 0x1F) = xWaitEp then 1
    else 0

// HID report finished: hand a copy to the HID client, re-arm the endpoint
let xhciHidArm (slot: int) =
    let buf = usbHidBuf.[slot]
    let dci = usbIntDci.[slot]
    if buf <> 0 && dci <> 0 then
        memzero buf 8
        let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5) ||| (1 <<< 2)
        xhciTrPut slot dci (buf &&& 0xFFFFFFFF) ((buf >>> 32) &&& 0xFFFFFFFF) 8 ctrl
        xhciRingDoorbell slot dci
        usbHidArmed.[slot] <- 1

let xhciHidDone (slot: int) (cc: int) =
    usbHidArmed.[slot] <- 0
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then
        let m = if usbHidRing <> 0 then msgAlloc 16 else 0
        if m <> 0 then
            let p = msgPayload m
            ptrWrite32 p usbKind.[slot]
            ptrWrite32 (p + 4) slot
            ptrWrite64 (p + 8) (ptrRead64 usbHidBuf.[slot])
            if ringTryWriteWake usbHidRing m = 0 then
                msgRelease m
                usbHidLost <- usbHidLost + 1
        xhciHidArm slot
    else
        putS "[USB] HID slot="
        putd slot
        putS " transfer cc="
        putd cc
        nl ()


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
// Class clients: (class, subclass, protocol) -> ring; -1 = any (usbClassRegisterIf)
let usbClsMCls : int[] = Array.zeroCreate 16
let usbClsMSub : int[] = Array.zeroCreate 16
let usbClsMProto : int[] = Array.zeroCreate 16
let usbClsMRing : int[] = Array.zeroCreate 16
let mutable usbClsMN = 0
let usbClsRing : int[] = Array.zeroCreate 128     // per slot: client ring (0 = not a class device)
let usbClsIf : int[] = Array.zeroCreate 128       // per slot: interface number that matched
let usbClsReq : int[] = Array.zeroCreate 128      // per slot: request ring
let usbClsCfg : int[] = Array.zeroCreate 128      // per slot: config descriptor buf
let usbClsCfgLen : int[] = Array.zeroCreate 128
let usbClsCls : int[] = Array.zeroCreate 128      // per slot: cls | sub<<8 | proto<<16 that matched
let usbClsAlt : int[] = Array.zeroCreate 4096     // slot*32 + interface -> alt setting
let usbClsEpTy : int[] = Array.zeroCreate 4096    // slot*32 + dci -> xHCI EP type (0 = off)
let usbClsEpMp : int[] = Array.zeroCreate 4096    // slot*32 + dci -> wMaxPacketSize (raw)
let usbClsEpIf : int[] = Array.zeroCreate 4096    // slot*32 + dci -> interface
let usbClsEpHalt : int[] = Array.zeroCreate 4096  // slot*32 + dci -> halted, reset before next use
// In-flight queues: 32 endpoints x 16 requests
let usbCeKey : int[] = Array.zeroCreate 32        // slot*32 + dci, 0 = free
let usbCeQ : int[] = Array.zeroCreate 512
let usbCeQn : int[] = Array.zeroCreate 512        // TRBs of each queued request
let usbCeHead : int[] = Array.zeroCreate 32
let usbCeCount : int[] = Array.zeroCreate 32
let usbCeTd : int[] = Array.zeroCreate 32         // TDs done of the head request
let usbCeTrbs : int[] = Array.zeroCreate 32       // TRBs on the ring
let mutable usbClsTrace = 0

// Claim devices whose interface matches (cls, sub, proto); sub/proto -1 = any.
// The most specific registration wins (exact > subclass only > class only);
// a device goes whole to the client of its first matching interface.
let usbClassRegisterIf (cls: int) (sub: int) (proto: int) (ring: int) =
    if cls > 0 && cls < 256 && ring <> 0 && usbClsMN < 16 then
        let i = usbClsMN
        usbClsMCls.[i] <- cls
        usbClsMSub.[i] <- sub
        usbClsMProto.[i] <- proto
        usbClsMRing.[i] <- ring
        usbClsMN <- i + 1

let usbClassRegister (cls: int) (ring: int) = usbClassRegisterIf cls (-1) (-1) ring

let usbClsMatchScore (i: int) (cls: int) (sub: int) (proto: int) =
    let okC = usbClsMCls.[i] = cls
    let okS = usbClsMSub.[i] < 0 || usbClsMSub.[i] = sub
    let okP = usbClsMProto.[i] < 0 || usbClsMProto.[i] = proto
    if okC && okS && okP then
        (if usbClsMSub.[i] >= 0 then 2 else 0) + (if usbClsMProto.[i] >= 0 then 1 else 0)
    else -1

// Client ring for an interface (0 = none)
let usbClsMatch (cls: int) (sub: int) (proto: int) =
    let mutable best = 0
    let mutable bestScore = -1
    let mutable i = 0
    while i < usbClsMN do
        let sc = usbClsMatchScore i cls sub proto
        if sc > bestScore then
            best <- usbClsMRing.[i]
            bestScore <- sc
        i <- i + 1
    best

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
            // chained OUT TD: the event is for the TRB with IOC (or the one
            // that failed); a successful TD moved all of its bytes
            let actual = if cc = 1 && ptrRead64 p = 16 then len elif resid > len then 0 else len - resid
            ptrWrite64 (p + 24) actual
            usbCeTrbs.[e] <- usbCeTrbs.[e] - usbCeQn.[e * 16 + usbCeHead.[e]]
            let _ = usbCePop e
            if cc = 6 then usbClsEpHalt.[slot * 32 + ep] <- 1
            usbClsDone m (usbCcStatus cc)

// An event nobody is synchronously waiting for
let xhciDispatchAsync () =
    let ty = trbType xEvtControl
    if ty = TRB_TRANSFER_EVENT then
        let slot = trbSlotId xEvtControl
        let ep = (xEvtControl >>> 16) &&& 0x1F
        if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] = 1 then
            xhciHidDone slot (trbCompCode xEvtStatus)
        elif slot < 128 && usbKind.[slot] = USB_KIND_CLASS then
            usbClsXferEvent slot ep
    elif ty = TRB_PORT_STATUS_CHANGE then
        let port = (xEvtParamLo >>> 24) &&& 0xFF
        usbPortPending.[port] <- 1
        usbPortAny <- 1

// Ack the interrupter (IMAN.IP is RW1C; keep IE) and drain pending events
let xhciIntrAck () =
    if xhciRtBase <> 0 then ptrWrite32 (xhciRtBase + 0x20) 3

let xhciDrainAsync () =
    let mutable n = 0
    while n < 256 && xhciPollEvent () = 1 do
        xhciDispatchAsync ()
        xhciAckEvent ()
        n <- n + 1
    n

// Wait inside the driver process: sleep until the MSI-X flag (or ~1 ms)
let xhciNap () =
    if usbDrvPid <> 0 && getMyPid () = usbDrvPid && xhciEvtFlag <> 0 && tscPerUs > 0 then
        let _ = sync (WaitFlag xhciEvtFlag) (tscPerUs * 1000)
        xhciIntrAck ()
    else
        let _ = portIn8 0x80     // also makes QEMU TCG run device events
        cpuPause ()

let xhciWaitMore (loops: int) (deadline: int) (limit: int) =
    if limit > 0 then
        if cpuRdtsc () < deadline then 1 else 0
    elif loops < 2000000 then 1
    else 0

let xhciWaitEvent (evtType: int) =
    let mutable found = 0
    let mutable loops = 0
    let mutable acks = 0
    let limit = if tscPerUs > 0 then tscPerUs * 3000000 else 0
    let deadline = cpuRdtsc () + limit
    while found = 0 && xhciWaitMore loops deadline limit = 1 do
        if xhciPollEvent () = 1 then
            if xhciIsMyEvent evtType = 1 then
                found <- 1
            else
                acks <- acks + 1
                xhciDispatchAsync ()
                xhciAckEvent ()
        else
            if loops &&& 15 = 0 then xhciNap ()
            else cpuPause ()
        loops <- loops + 1
    xWaitSlot <- 0
    if found = 1 then
        let cc = trbCompCode xEvtStatus
        xhciAckEvent ()
        cc
    else
        putS " TO lp="
        putd loops
        putS " ack="
        putd acks
        putS " idx="
        putd xhciEvtIdx
        putS " cyc="
        putd xhciEvtCycle
        putS "]\n"
        0

let xhciCommand (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    xhciCmdPut plo phi st ty flags
    xhciWaitEvent TRB_CMD_COMPLETION

// --- Context helpers using struct types ---
let xhciInputCtrlCtx (inCtx: int) (addFlags: int) (dropFlags: int) =
    let mutable ctx = structAt<XhciInputCtrlCtx> inCtx
    ctx.dropFlags <- dropFlags
    ctx.addFlags <- addFlags
    ctx.dw2 <- 0
    ctx.dw3 <- 0
    ctx.dw4 <- 0
    ctx.dw5 <- 0
    ctx.dw6 <- 0
    ctx.dw7 <- 0

let xhciWriteSlotCtx (inCtx: int) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    let mutable sc = structAt<XhciSlotCtx> (inCtx + xhciCtxSize)
    sc.routeString <- routeStr
    sc.speed <- spd
    sc.rsvd0 <- 0
    sc.mtt <- 0
    sc.hub <- 0
    sc.ctxEntries <- ctxEntries
    sc.maxExitLatency <- 0
    sc.rootHubPort <- port
    sc.numPorts <- 0
    sc.dw2 <- 0
    sc.dw3 <- 0
    sc.dw4 <- 0
    sc.dw5 <- 0
    sc.dw6 <- 0
    sc.dw7 <- 0

let xhciWriteEpCtx (inCtx: int) (dci: int) (epTy: int) (maxPacket: int) (maxBurst: int) (intv: int) (trDeqAddr: int) (dcs: int) =
    let mutable ep = structAt<XhciEpCtx> (inCtx + (dci + 1) * xhciCtxSize)
    ep.epState <- 0
    ep.rsvd0 <- 0
    ep.mult <- 0
    ep.maxPStreams <- 0
    ep.rsvd1 <- 0
    ep.interval <- intv
    ep.rsvd2 <- 0
    ep.rsvd3 <- 0
    ep.cErr <- 3
    ep.epType <- epTy
    ep.rsvd4 <- 0
    ep.maxBurstSize <- maxBurst
    ep.maxPacketSize <- maxPacket
    ep.trDeqLo <- (trDeqAddr &&& 0xFFFFFFFF) ||| dcs
    ep.trDeqHi <- (trDeqAddr >>> 32) &&& 0xFFFFFFFF
    let avgTrb = if epTy = EP_CONTROL then 8 elif epTy = EP_INTR_IN then maxPacket else 1024
    ep.avgTrbLen <- avgTrb
    ep.maxESITPayload <- 0
    ep.dw5 <- 0
    ep.dw6 <- 0
    ep.dw7 <- 0

// --- Controller initialization ---
// --- BIOS -> OS handoff (xHCI extended capability 1, USB Legacy Support) ---
// Real PCs may still drive the controller from SMM (legacy keyboard
// emulation). Take ownership and switch its SMIs off before resetting it;
// QEMU's xHCI has no such capability, so this is a no-op there.
let xhciFindExtCap (bar: int) (capId: int) =
    let hcc1 = ptrRead32 (bar + 0x10)
    let mutable off = ((hcc1 >>> 16) &&& 0xFFFF) * 4
    let mutable found = 0
    let mutable safety = 64
    while off <> 0 && found = 0 && safety > 0 do
        let v = ptrRead32 (bar + off)
        if v &&& 0xFF = capId then found <- bar + off
        else
            let next = ((v >>> 8) &&& 0xFF) * 4
            let nextOff = if next = 0 then 0 else off + next
            off <- nextOff
        safety <- safety - 1
    found

let xhciBiosHandoff (bar: int) =
    let cap = xhciFindExtCap bar 1
    if cap <> 0 then
        ptrWrite8 (cap + 3) 1                       // HC OS Owned Semaphore
        let mutable w = 0
        while w < 5000000 && (ptrRead8 (cap + 2) &&& 1) <> 0 do
            cpuPause ()
            w <- w + 1
        let biosStill = ptrRead8 (cap + 2) &&& 1
        if biosStill <> 0 then ptrWrite8 (cap + 2) 0  // firmware never let go: take it
        // USBLEGCTLSTS: SMI enables off, write-1-to-clear the SMI events
        let ctl = ptrRead32 (cap + 4)
        let keep = ctl &&& ((7 <<< 1) ||| (0xFF <<< 5) ||| (7 <<< 17))
        ptrWrite32 (cap + 4) (keep ||| (7 <<< 29))
        putS "[XHCI] BIOS handoff"
        if biosStill <> 0 then putS " (forced)"
        nl ()

let xhciInit () =
    if xhciFound = 0 then ()
    else

    let bar = xhciBar
    pciEnableMemoryBusMaster xhciBus xhciDev xhciFunc
    xhciBiosHandoff bar

    let capLen = ptrRead32 bar &&& 0xFF
    let hcsParams1 = ptrRead32 (bar + 0x04)
    let hcsParams2 = ptrRead32 (bar + 0x08)
    let hccParams1 = ptrRead32 (bar + 0x10)
    let dbOff = ptrRead32 (bar + 0x14)
    let rtsOff = ptrRead32 (bar + 0x18)

    xhciOpBase <- bar + capLen
    xhciDbBase <- bar + (dbOff &&& ~~~3)
    xhciRtBase <- bar + (rtsOff &&& ~~~0x1F)
    xhciMaxSlots <- hcsParams1 &&& 0xFF
    xhciMaxPorts <- (hcsParams1 >>> 24) &&& 0xFF
    if hccParams1 &&& 0x04 <> 0 then xhciCtxSize <- 64

    putS "[XHCI] slots="
    putd xhciMaxSlots
    putS " ports="
    putd xhciMaxPorts
    putS " ctx="
    putd xhciCtxSize
    nl ()

    let op = xhciOpBase

    // Stop controller
    let cmd = ptrRead32 op
    ptrWrite32 op (cmd &&& ~~~1)
    let mutable w = 0
    while w < 100000 && (ptrRead32 (op + 0x04) &&& 1) = 0 do
        cpuPause ()
        w <- w + 1

    // Reset controller
    ptrWrite32 op 0x02
    w <- 0
    while w < 1000000 && (ptrRead32 op &&& 0x02) <> 0 do
        cpuPause ()
        w <- w + 1
    w <- 0
    while w < 1000000 && (ptrRead32 (op + 0x04) &&& 0x0800) <> 0 do
        cpuPause ()
        w <- w + 1

    putS "[XHCI] Reset OK\n"

    // Configure max device slots
    let maxSlots = if xhciMaxSlots > 64 then 64 else xhciMaxSlots
    ptrWrite32 (op + 0x38) maxSlots

    // Allocate DCBAAP
    xhciDcbaap <- pageAlloc ()
    memzero xhciDcbaap 4096
    ptrWrite32 (op + 0x30) (xhciDcbaap &&& 0xFFFFFFFF)
    ptrWrite32 (op + 0x34) ((xhciDcbaap >>> 32) &&& 0xFFFFFFFF)

    // Handle scratchpad buffers
    let spHi = (hcsParams2 >>> 21) &&& 0x1F
    let spLo = (hcsParams2 >>> 27) &&& 0x1F
    let scratchCount = (spHi <<< 5) ||| spLo
    if scratchCount > 0 then
        putS "[XHCI] SP="
        putd scratchCount
        nl ()
        let spArray = pageAlloc ()
        memzero spArray 4096
        let mutable si = 0
        while si < scratchCount && si < 256 do
            let spPage = pageAlloc ()
            if spPage <> 0 then
                memzero spPage 4096
                ptrWrite64 (spArray + si * 8) spPage
            si <- si + 1
        ptrWrite64 xhciDcbaap spArray

    // Allocate command ring
    xhciCmdRing <- pageAlloc ()
    memzero xhciCmdRing 4096
    xhciCmdIdx <- 0
    xhciCmdCycle <- 1
    ptrWrite32 (op + 0x18) ((xhciCmdRing &&& 0xFFFFFFFF) ||| 1)
    ptrWrite32 (op + 0x1C) ((xhciCmdRing >>> 32) &&& 0xFFFFFFFF)

    // Allocate event ring + ERST
    xhciEvtRing <- pageAllocContiguous 2
    memzero xhciEvtRing 8192
    xhciEvtIdx <- 0
    xhciEvtCycle <- 1

    xhciEvtErst <- pageAlloc ()
    memzero xhciEvtErst 4096
    let mutable erst = structAt<ErstEntry> xhciEvtErst
    erst.rsBaseLo <- xhciEvtRing &&& 0xFFFFFFFF
    erst.rsBaseHi <- (xhciEvtRing >>> 32) &&& 0xFFFFFFFF
    erst.rsSize <- EVT_RING_SIZE
    erst.rsvd <- 0

    // Configure interrupter 0
    let mutable intr0 = structAt<XhciIntr> (xhciRtBase + 0x20)
    intr0.erstsz <- 1
    intr0.erdpLo <- xhciEvtRing &&& 0xFFFFFFFF
    intr0.erdpHi <- (xhciEvtRing >>> 32) &&& 0xFFFFFFFF
    intr0.erstbaLo <- xhciEvtErst &&& 0xFFFFFFFF
    intr0.erstbaHi <- (xhciEvtErst >>> 32) &&& 0xFFFFFFFF
    intr0.imod <- 0
    intr0.iman <- 0x02

    // Enable MSI-X if available
    let msixCap = pciFindCap xhciBus xhciDev xhciFunc 0x11
    if msixCap > 0 then
        let evtFlagPage = pageAlloc ()
        if evtFlagPage <> 0 then
            memzero evtFlagPage 4096
            xhciEvtFlag <- evtFlagPage
            msixEnable xhciBus xhciDev xhciFunc msixCap
            msixSetEntry msixLastTableBase 0 52
            msixUnmask xhciBus xhciDev xhciFunc msixCap
            // Build ISR stub for vector 52
            if isrStubPage <> 0 then
                // isrStubPage layout: +0 timer, +64 net RX, +128 net TX,
                // +256 IDTR (APs load it from there, see ap.fs), +512 xHCI.
                // This stub used to sit at +256 and overwrite the IDTR.
                let stub52 = isrStubPage + 512
                // flag + wake (a proc in sync (WaitFlag xhciEvtFlag) blocks
                // instead of polling) + EOI: the shared path, proc.fs isrWake
                let _ = isrEmitWakeStub stub52 xhciEvtFlag
                idtSetEntry 52 stub52
            putS "[XHCI] MSI-X OK\n"

    // Start controller
    ptrWrite32 op 0x05
    w <- 0
    while w < 10000 do
        cpuPause ()
        w <- w + 1

    putS "[XHCI] Running\n"

// --- Control transfer ---
let xhciControlXfer (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: int) (dataDir: int) =
    let dci = 1
    let setupLo = (bmReqType &&& 0xFF) ||| ((bRequest &&& 0xFF) <<< 8) ||| ((wValue &&& 0xFFFF) <<< 16)
    let setupHi = (wIndex &&& 0xFFFF) ||| ((wLength &&& 0xFFFF) <<< 16)
    let trt = if wLength = 0 then 0 elif dataDir = 1 then 3 else 2
    let setupCtrl = (TRB_SETUP <<< 10) ||| (1 <<< 6) ||| (trt <<< 16)
    xhciTrPut slot dci setupLo setupHi 8 setupCtrl

    if wLength > 0 then
        let dataLo = dataBuf &&& 0xFFFFFFFF
        let dataHi = (dataBuf >>> 32) &&& 0xFFFFFFFF
        let dir = if dataDir = 1 then (1 <<< 16) else 0
        let dataCtrl = (TRB_DATA <<< 10) ||| dir
        xhciTrPut slot dci dataLo dataHi (wLength &&& 0x1FFFF) dataCtrl

    let statusDir = if dataDir = 1 && wLength > 0 then 0 else (1 <<< 16)
    let statusCtrl = (TRB_STATUS <<< 10) ||| (1 <<< 5) ||| statusDir
    xhciTrPut slot dci 0 0 0 statusCtrl
    xhciRingDoorbell slot dci
    xWaitSlot <- slot
    xWaitEp <- dci
    xhciWaitEvent TRB_TRANSFER_EVENT

// --- USB standard requests ---
let usbGetDescriptor (slot: int) (descType: int) (descIdx: int) (buf: int) (len: int) =
    xhciControlXfer slot 0x80 6 ((descType <<< 8) ||| descIdx) 0 len buf 1

let usbSetConfig (slot: int) (configVal: int) =
    xhciControlXfer slot 0x00 9 configVal 0 0 0 0

let usbSetProtocol (slot: int) (ifNum: int) (proto: int) =
    xhciControlXfer slot 0x21 0x0B proto ifNum 0 0 0

let usbSetIdle (slot: int) (ifNum: int) =
    xhciControlXfer slot 0x21 0x0A 0 ifNum 0 0 0

// --- Device enumeration ---
let xhciEp0MaxPacket (spd: int) =
    if spd = XSPEED_LOW then 8
    elif spd = XSPEED_FULL then 8
    elif spd = XSPEED_HIGH then 64
    elif spd = XSPEED_SUPER then 512
    else 64

let xhciAddressDevice (port: int) (spd: int) =
    let cc = xhciCommand 0 0 0 TRB_ENABLE_SLOT 0
    if cc <> CC_SUCCESS then
        putS "[XHCI] EnableSlot fail\n"
        0
    else
    let slot = trbSlotId xEvtControl
    putS "[XHCI] slot="
    putd slot
    putS " port="
    putd port
    putS " spd="
    putd spd
    nl ()

    xhciSlotPort.[slot] <- port
    xhciSlotSpeed.[slot] <- spd

    let outCtx = pageAlloc ()
    memzero outCtx 4096
    xhciOutCtx.[slot] <- outCtx
    ptrWrite64 (xhciDcbaap + slot * 8) outCtx

    let inCtx = pageAlloc ()
    memzero inCtx 4096
    xhciInCtx.[slot] <- inCtx

    let ep0Ring = xhciAllocTrRing slot 1
    if ep0Ring = 0 then
        putS "[XHCI] EP0 alloc fail\n"
        0
    else

    let maxPkt = xhciEp0MaxPacket spd
    xhciInputCtrlCtx inCtx 0x03 0
    xhciWriteSlotCtx inCtx spd 0 1 port
    xhciWriteEpCtx inCtx 1 EP_CONTROL maxPkt 0 0 ep0Ring 1

    let inCtxLo = inCtx &&& 0xFFFFFFFF
    let inCtxHi = (inCtx >>> 32) &&& 0xFFFFFFFF
    let addrCc = xhciCommand inCtxLo inCtxHi 0 TRB_ADDRESS_DEVICE (slot <<< 24)
    if addrCc <> CC_SUCCESS then
        putS "[XHCI] Addr fail cc="
        putd addrCc
        nl ()
        0
    else
        putS "[XHCI] Addressed\n"
        slot

let xhciConfigureEndpoints (slot: int) (numEps: int) (epDcis: int) (epTypes: int) (epMaxPkts: int) (epIntervals: int) =
    let inCtx = xhciInCtx.[slot]
    memzero inCtx 4096
    let spd = xhciSlotSpeed.[slot]
    let port = xhciSlotPort.[slot]

    let mutable addFlags = 1
    let mutable maxDci = 1
    let mutable ei = 0
    while ei < numEps do
        let dci = ptrRead32 (epDcis + ei * 8)
        addFlags <- addFlags ||| (1 <<< dci)
        if dci > maxDci then maxDci <- dci
        ei <- ei + 1

    xhciInputCtrlCtx inCtx addFlags 0
    xhciWriteSlotCtx inCtx spd 0 maxDci port

    let ep0Ring = xhciTrBase.[slot * 32 + 1]
    let ep0MaxPkt = xhciEp0MaxPacket spd
    xhciWriteEpCtx inCtx 1 EP_CONTROL ep0MaxPkt 0 0 ep0Ring 1

    ei <- 0
    while ei < numEps do
        let dci = ptrRead32 (epDcis + ei * 8)
        let epTy = ptrRead32 (epTypes + ei * 8)
        let maxPkt = ptrRead32 (epMaxPkts + ei * 8)
        let intv = ptrRead32 (epIntervals + ei * 8)
        let trRing = xhciAllocTrRing slot dci
        xhciWriteEpCtx inCtx dci epTy maxPkt 0 intv trRing 1
        ei <- ei + 1

    let inCtxLo = inCtx &&& 0xFFFFFFFF
    let inCtxHi = (inCtx >>> 32) &&& 0xFFFFFFFF
    xhciCommand inCtxLo inCtxHi 0 TRB_CONFIGURE_EP (slot <<< 24)

// Record a configured device in the per-slot tables
let usbSlotHid (slot: int) (kind: int) (dci: int) (buf: int) (ifNum: int) =
    usbKind.[slot] <- kind
    usbIntDci.[slot] <- dci
    usbHidBuf.[slot] <- buf
    usbHidIf.[slot] <- ifNum
    usbHidArmed.[slot] <- 0

let usbSlotMsc (slot: int) (dIn: int) (dOut: int) (page: int) =
    usbKind.[slot] <- USB_KIND_MSC
    usbMscIn.[slot] <- dIn
    usbMscOut.[slot] <- dOut
    usbMscPage.[slot] <- page
    usbMscReady.[slot] <- 0
    if usbMscReq.[slot] = 0 then usbMscReq.[slot] <- ringCreate 64
    if usbMscReq2.[slot] = 0 then usbMscReq2.[slot] <- ringCreate 64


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

// --- Parse config descriptor and enumerate device ---
let mutable xhciDescBuf = 0

let xhciEnumerateDevice (slot: int) =
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096

    if xhciDescBuf = 0 then 0
    else

    let buf = xhciDescBuf
    memzero buf 4096

    let devCc = usbGetDescriptor slot USB_DESC_DEVICE 0 buf 18
    if devCc <> CC_SUCCESS && devCc <> CC_SHORT_PACKET then
        putS "[XHCI] DevDesc fail\n"
        0
    else

    let devClass = ptrRead8 (buf + 4)
    let numConfigs = ptrRead8 (buf + 17)
    putS "[XHCI] devCls="
    putx8 devClass
    putS " cfgs="
    putd numConfigs
    nl ()

    if numConfigs = 0 then 0
    else

    memzero buf 4096
    let cfgCc = usbGetDescriptor slot USB_DESC_CONFIG 0 buf 9
    if cfgCc <> CC_SUCCESS && cfgCc <> CC_SHORT_PACKET then 0
    else
    let totalLen = ptrRead8 (buf + 2) ||| (ptrRead8 (buf + 3) <<< 8)
    let configVal = ptrRead8 (buf + 5)
    let fetchLen = if totalLen > 512 then 512 else totalLen

    memzero buf 4096
    let cfgCc2 = usbGetDescriptor slot USB_DESC_CONFIG 0 buf fetchLen
    if cfgCc2 <> CC_SUCCESS && cfgCc2 <> CC_SHORT_PACKET then 0
    else

    putS "[XHCI] cfgLen="
    putd totalLen
    nl ()

    let epDcis = xhciDescBuf + 2048
    let epTypes = xhciDescBuf + 2048 + 128
    let epMaxPkts = xhciDescBuf + 2048 + 256
    let epIntervals = xhciDescBuf + 2048 + 384
    let mutable numEps = 0
    let mutable deviceKind = 0
    let mutable ifClass = 0
    let mutable ifSubClass = 0
    let mutable ifProtocol = 0
    let mutable ifNum = 0
    let mutable clsHit = 0
    usbClsRing.[slot] <- 0
    let mutable pos = 0
    while pos < fetchLen - 1 do
        let dLen = ptrRead8 (buf + pos)
        let dType = ptrRead8 (buf + pos + 1)
        if dLen < 2 then pos <- fetchLen
        else
        if dType = USB_DESC_INTERFACE then
            ifNum <- ptrRead8 (buf + pos + 2)
            ifClass <- ptrRead8 (buf + pos + 5)
            ifSubClass <- ptrRead8 (buf + pos + 6)
            ifProtocol <- ptrRead8 (buf + pos + 7)
            if clsHit = 0 then
                let cr = usbClsMatch ifClass ifSubClass ifProtocol
                if cr <> 0 then
                    clsHit <- (ifClass &&& 0xFF) ||| ((ifSubClass &&& 0xFF) <<< 8) ||| ((ifProtocol &&& 0xFF) <<< 16)
                    usbClsRing.[slot] <- cr
                    usbClsIf.[slot] <- ifNum
            putS "[XHCI] if="
            putd ifNum
            putS " cls="
            putx8 ifClass
            putc 46; putx8 ifSubClass
            putc 46; putx8 ifProtocol
            nl ()
            if ifClass = USB_CLASS_HID && ifProtocol = HID_PROTO_KBD then
                deviceKind <- 1
            elif ifClass = USB_CLASS_HID && ifProtocol = HID_PROTO_MOUSE then
                deviceKind <- 2
            elif ifClass = USB_CLASS_MSC then
                deviceKind <- 3
        elif dType = USB_DESC_ENDPOINT && numEps < 16 then
            let epAddr = ptrRead8 (buf + pos + 2)
            let epAttr = ptrRead8 (buf + pos + 3)
            let epMaxPkt = ptrRead8 (buf + pos + 4) ||| (ptrRead8 (buf + pos + 5) <<< 8)
            let epInterval = ptrRead8 (buf + pos + 6)
            let epNum = epAddr &&& 0x0F
            let epDirIn = (epAddr >>> 7) &&& 1
            let dci = epNum * 2 + epDirIn
            let xferType = epAttr &&& 0x03
            let epTy =
                if xferType = 2 then
                    if epDirIn = 1 then EP_BULK_IN else EP_BULK_OUT
                elif xferType = 3 then
                    if epDirIn = 1 then EP_INTR_IN else EP_INTR_IN // both IN for boot protocol
                else EP_CONTROL
            let intv =
                if xferType = 3 then
                    let sp = xhciSlotSpeed.[slot]
                    if sp = XSPEED_HIGH || sp = XSPEED_SUPER then
                        if epInterval > 0 then epInterval else 1
                    else
                        if epInterval <= 1 then 3
                        elif epInterval <= 2 then 4
                        elif epInterval <= 4 then 5
                        elif epInterval <= 8 then 6
                        elif epInterval <= 16 then 7
                        else 8
                else 0
            ptrWrite32 (epDcis + numEps * 8) dci
            ptrWrite32 (epTypes + numEps * 8) epTy
            ptrWrite32 (epMaxPkts + numEps * 8) epMaxPkt
            ptrWrite32 (epIntervals + numEps * 8) intv

            putS "[XHCI] ep"
            putd epNum
            if epDirIn = 1 then putS "IN" else putS "OUT"
            putS " dci="
            putd dci
            putS " mp="
            putd epMaxPkt
            nl ()

            if deviceKind = 1 && epTy = EP_INTR_IN then
                usbKbdDci <- dci
            elif deviceKind = 2 && epTy = EP_INTR_IN then
                usbMouseDci <- dci
            elif deviceKind = 3 then
                if epTy = EP_BULK_IN then usbMscDciIn <- dci
                elif epTy = EP_BULK_OUT then usbMscDciOut <- dci

            numEps <- numEps + 1
        pos <- pos + dLen

    if clsHit <> 0 then usbClsEnumerate slot configVal totalLen clsHit
    else

    if numEps = 0 then 0
    else

    let setCfgCc = usbSetConfig slot configVal
    if setCfgCc <> CC_SUCCESS then
        putS "[XHCI] SetCfg fail\n"

    let cfgCc3 = xhciConfigureEndpoints slot numEps epDcis epTypes epMaxPkts epIntervals
    if cfgCc3 <> CC_SUCCESS then
        putS "[XHCI] CfgEP fail cc="
        putd cfgCc3
        nl ()
        0
    else

    if deviceKind = 1 then
        usbKbdSlot <- slot
        let _ = usbSetProtocol slot ifNum 0
        let _ = usbSetIdle slot ifNum
        usbKbdBuf <- pageAlloc ()
        if usbKbdBuf <> 0 then memzero usbKbdBuf 4096
        usbSlotHid slot USB_KIND_KBD usbKbdDci usbKbdBuf ifNum
        putS "[USB] Keyboard ready\n"
        1
    elif deviceKind = 2 then
        usbMouseSlot <- slot
        let _ = usbSetProtocol slot ifNum 0
        let _ = usbSetIdle slot ifNum
        usbMouseBuf <- pageAlloc ()
        if usbMouseBuf <> 0 then memzero usbMouseBuf 4096
        usbSlotHid slot USB_KIND_MOUSE usbMouseDci usbMouseBuf ifNum
        putS "[USB] Mouse ready\n"
        2
    elif deviceKind = 3 then
        if usbMscSlot = 0 then usbMscSlot <- slot
        usbMscBuf <- pageAlloc ()
        if usbMscBuf <> 0 then memzero usbMscBuf 4096
        usbMscTag <- 1
        usbSlotMsc slot usbMscDciIn usbMscDciOut usbMscBuf
        putS "[USB] Storage ready\n"
        3
    else
        putS "[USB] Unknown device\n"
        0

// --- Port scanning ---
let xhciPortsc (port: int) = xhciOpBase + 0x400 + (port - 1) * 16

// PORTSC value that changes nothing when written back (RO + RWS bits only;
// PED is write-1-to-disable and the change bits are write-1-to-clear)
let xhciPortNeutral (v: int) =
    v &&& (1 ||| 8 ||| (0xF <<< 10) ||| (1 <<< 30) ||| (0xF <<< 5) ||| (1 <<< 9) ||| (3 <<< 14) ||| (7 <<< 25))

// Reset a connected port until enabled (USB2 needs it; USB3 trains itself)
let xhciPortReset (port: int) =
    let pa = xhciPortsc port
    let portsc = ptrRead32 pa
    if (portsc >>> 1) &&& 1 = 0 then
        ptrWrite32 pa ((xhciPortNeutral portsc) ||| 0x10)
        let mutable rw = 0
        while rw < 1000000 do
            if (ptrRead32 pa >>> 21) &&& 1 = 1 then rw <- 1000000
            else cpuPause ()
            rw <- rw + 1
        ptrWrite32 pa ((xhciPortNeutral (ptrRead32 pa)) ||| (1 <<< 21))

// Enumerate the device on a root port; returns its slot (0 = none)
let xhciAttachPort (port: int) =
    let portsc = ptrRead32 (xhciPortsc port)
    if portsc &&& 1 = 0 then 0
    else
        putS "[XHCI] Port "
        putd port
        putS " CCS spd="
        putd ((portsc >>> 10) &&& 0xF)
        nl ()
        xhciPortReset port
        let portsc2 = ptrRead32 (xhciPortsc port)
        let spd2 = (portsc2 >>> 10) &&& 0xF
        if (portsc2 >>> 1) &&& 1 = 1 && spd2 > 0 then
            let _ = xhciDrainAsync ()
            let slot = xhciAddressDevice port spd2
            if slot > 0 then
                usbPortSlot.[port] <- slot
                let _ = xhciEnumerateDevice slot
                ()
            slot
        else 0

let xhciEnumeratePorts () =
    if xhciFound = 0 then ()
    else
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096
    let mutable port = 1
    while port <= xhciMaxPorts do
        let _ = xhciAttachPort port
        port <- port + 1

// --- HID Keyboard ---
let usbKbdPoll () =
    if usbKbdSlot = 0 || usbKbdDci = 0 || usbKbdBuf = 0 then 0
    else
    let slot = usbKbdSlot
    let dci = usbKbdDci
    let bufLo = usbKbdBuf &&& 0xFFFFFFFF
    let bufHi = (usbKbdBuf >>> 32) &&& 0xFFFFFFFF
    let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dci bufLo bufHi 8 ctrl
    xhciRingDoorbell slot dci
    let cc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then
        let residue = xEvtStatus &&& 0xFFFFFF
        8 - residue
    else 0

let usbKbdDecode () =
    if usbKbdBuf = 0 then 0
    else
    let mutable i = 2
    let mutable key = 0
    while i < 8 && key = 0 do
        let k = ptrRead8 (usbKbdBuf + i)
        if k <> 0 then key <- k
        i <- i + 1
    key

// --- HID Mouse ---
let usbMousePoll () =
    if usbMouseSlot = 0 || usbMouseDci = 0 || usbMouseBuf = 0 then 0
    else
    let slot = usbMouseSlot
    let dci = usbMouseDci
    let bufLo = usbMouseBuf &&& 0xFFFFFFFF
    let bufHi = (usbMouseBuf >>> 32) &&& 0xFFFFFFFF
    let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dci bufLo bufHi 8 ctrl
    xhciRingDoorbell slot dci
    let cc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then
        let residue = xEvtStatus &&& 0xFFFFFF
        8 - residue
    else 0

let usbMouseDecode () =
    if usbMouseBuf = 0 then 0
    else
    let buttons = ptrRead8 usbMouseBuf
    let dx = ptrRead8 (usbMouseBuf + 1)
    let dy = ptrRead8 (usbMouseBuf + 2)
    let sdx = if dx > 127 then dx - 256 else dx
    let sdy = if dy > 127 then dy - 256 else dy
    buttons ||| ((sdx &&& 0xFF) <<< 8) ||| ((sdy &&& 0xFF) <<< 16)

// --- USB Mass Storage Bulk-Only Transport ---
// Per-command trace "[MC cbw d<data> s<csw>/<status>]" (1 = on). Off by
// default: with the log mirrored on screen it buries everything else when
// booting from USB storage. Failures are always reported.
let mutable usbMscTrace = 0
let mscTr (c: int) (v: int) =
    if usbMscTrace = 1 then
        putc c
        putd v
let mscTrOpen (v: int) =
    if usbMscTrace = 1 then
        putS "[MC "
        putd v
let mscTrClose () =
    if usbMscTrace = 1 then putS "]\n"
let mscFail (stage: int) (cc: int) =
    putS "[MSC] transfer failed stage="
    putd stage
    putS " cc="
    putd cc
    nl ()

// Queue a bulk transfer as one TD: split at 64 KiB boundaries (a TRB may
// not cross one), chain bit on all but the last; ISP on all so a short
// packet ends the TD with one event, IOC on the last.
let xhciQueueBulk (slot: int) (dci: int) (addr: int) (len: int) =
    let mutable a = addr
    let mutable left = len
    while left > 0 do
        let room = 0x10000 - (a &&& 0xFFFF)
        let n = if left < room then left else room
        let last = if n = left then 1 else 0
        let flags = if last = 1 then (1 <<< 5) ||| (1 <<< 2) else (1 <<< 4) ||| (1 <<< 2)
        xhciTrPut slot dci (a &&& 0xFFFFFFFF) ((a >>> 32) &&& 0xFFFFFFFF) n ((TRB_NORMAL <<< 10) ||| flags)
        a <- a + n
        left <- left - n
    xhciRingDoorbell slot dci

let xhciBulkWait (slot: int) (dci: int) =
    xWaitSlot <- slot
    xWaitEp <- dci
    xhciWaitEvent TRB_TRANSFER_EVENT

let TRB_DISABLE_SLOT = 10
let TRB_RESET_EP = 14
let TRB_SET_TR_DEQ = 16
let CC_STALL = 6

// Halted bulk endpoint: Reset Endpoint, move the dequeue pointer to our
// enqueue position, CLEAR_FEATURE(ENDPOINT_HALT) on the device
let xhciRecoverEp (slot: int) (dci: int) =
    let _ = xhciCommand 0 0 0 TRB_RESET_EP ((slot <<< 24) ||| (dci <<< 16))
    let idx = slot * 32 + dci
    let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
    let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    let epAddr = (dci / 2) ||| (if dci &&& 1 = 1 then 0x80 else 0)
    let _ = xhciControlXfer slot 0x02 1 0 epAddr 0 0 0
    ()

// One Bulk-Only Transport command. Returns the CSW status (0 = good),
// -1 = transport error. dataDir 1 = device to host.
let usbMscCommand (slot: int) (lun: int) (cdb: int) (cdbLen: int) (dataDir: int) (dataBuf: int) (dataLen: int) =
    let page = usbMscPage.[slot]
    if usbKind.[slot] <> USB_KIND_MSC || page = 0 then -1
    else
    let dciIn = usbMscIn.[slot]
    let dciOut = usbMscOut.[slot]
    let cbw = page
    let csw = page + 64
    memzero cbw 32
    ptrWrite32 cbw CBW_SIG
    ptrWrite32 (cbw + 4) usbMscTag
    usbMscTag <- usbMscTag + 1
    ptrWrite32 (cbw + 8) dataLen
    let cbwFlags = if dataDir = 1 then 0x80 else 0x00
    ptrWrite8 (cbw + 12) cbwFlags
    ptrWrite8 (cbw + 13) (lun &&& 0xF)
    ptrWrite8 (cbw + 14) cdbLen
    let mutable ci = 0
    while ci < cdbLen && ci < 16 do
        ptrWrite8 (cbw + 15 + ci) (ptrRead8 (cdb + ci))
        ci <- ci + 1
    xhciQueueBulk slot dciOut cbw 31
    let cbwCc = xhciBulkWait slot dciOut
    mscTrOpen cbwCc
    if cbwCc <> CC_SUCCESS then
        mscFail 0 cbwCc
        if cbwCc = CC_STALL then xhciRecoverEp slot dciOut
        -1
    else
    if dataLen > 0 then
        let dataDci = if dataDir = 1 then dciIn else dciOut
        xhciQueueBulk slot dataDci dataBuf dataLen
        let dataCc = xhciBulkWait slot dataDci
        mscTr 100 dataCc
        if dataCc = CC_STALL then xhciRecoverEp slot dataDci
    memzero csw 16
    xhciQueueBulk slot dciIn csw 13
    let mutable cswCc = xhciBulkWait slot dciIn
    if cswCc = CC_STALL then
        // spec: on a CSW stall, clear it and read the CSW once more
        xhciRecoverEp slot dciIn
        xhciQueueBulk slot dciIn csw 13
        cswCc <- xhciBulkWait slot dciIn
    mscTr 115 cswCc
    if cswCc <> CC_SUCCESS && cswCc <> CC_SHORT_PACKET then
        mscFail 2 cswCc
        -1
    elif ptrRead32 csw <> CSW_SIG then -1
    else
        let st = ptrRead8 (csw + 12)
        mscTr 47 st
        mscTrClose ()
        st

let usbMscSimple (slot: int) (op: int) (len: int) (dataBuf: int) =
    let cdb = usbMscPage.[slot] + 128
    memzero cdb 16
    ptrWrite8 cdb op
    if op = 0x12 || op = 0x03 then ptrWrite8 (cdb + 4) len
    let cdbLen = if op = 0x25 then 10 else 6
    usbMscCommand slot 0 cdb cdbLen 1 dataBuf len

// READ(10)/WRITE(10) of cnt blocks
let usbMscRw (slot: int) (lun: int) (write: int) (lba: int) (cnt: int) (dataBuf: int) (bytes: int) =
    let cdb = usbMscPage.[slot] + 128
    memzero cdb 16
    let opc = if write = 1 then 0x2A else 0x28
    ptrWrite8 cdb opc
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) ((cnt >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 8) (cnt &&& 0xFF)
    usbMscCommand slot lun cdb 10 (1 - write) dataBuf bytes

let usbBe32 (a: int) =
    (ptrRead8 a <<< 24) ||| (ptrRead8 (a + 1) <<< 16) ||| (ptrRead8 (a + 2) <<< 8) ||| ptrRead8 (a + 3)

// TEST UNIT READY (a few tries: the first clears the unit attention), then
// READ CAPACITY(10). 1 = ready.
let usbMscBringUp (slot: int) =
    let page = usbMscPage.[slot]
    let mutable tries = 0
    let mutable ok = 0
    while ok = 0 && tries < 5 do
        if usbMscSimple slot 0x00 0 0 = 0 then ok <- 1
        else
            let _ = usbMscSimple slot 0x03 18 (page + 512)   // REQUEST SENSE
            ()
        tries <- tries + 1
    if usbMscSimple slot 0x25 8 (page + 256) = 0 then
        usbMscBlocks.[slot] <- usbBe32 (page + 256) + 1
        usbMscBs.[slot] <- usbBe32 (page + 260)
        usbMscReady.[slot] <- 1
        1
    else 0

// ============================================================================
// USB HID keyboard report -> input queue (press/release by diffing reports)
// ============================================================================
let usbKbdPrev : int[] = Array.zeroCreate 8

let usbKbdInReport (rep: int) (k: int) =
    let mutable f = 0
    let mutable i = 2
    while i < 8 do
        if ptrRead8 (rep + i) = k then f <- 1
        i <- i + 1
    f

let usbKbdInPrev (k: int) =
    let mutable f = 0
    let mutable i = 2
    while i < 8 do
        if usbKbdPrev.[i] = k then f <- 1
        i <- i + 1
    f

// Keyboard events go to the input rings (os/input.fs, track T): KEY with
// the HID usage (modifiers 0xE0..0xE7), then SYN. One device id for all
// keyboards for now, registered on first use.
let mutable kbdInputDev = 0
let inputKeyPush (usage: int) (pressed: int) =
    if kbdInputDev = 0 then kbdInputDev <- inputDevRegister 4 0 0 0 0 0
    inputPost INPUT_KEY kbdInputDev usage pressed
    inputPost INPUT_SYN kbdInputDev 0 0

let usbKbdReportToInput (rep: int) =
    let mods = ptrRead8 rep
    let changed = mods ^^^ usbKbdPrev.[0]
    let mutable b = 0
    while b < 8 do
        if (changed >>> b) &&& 1 = 1 then inputKeyPush (0xE0 + b) ((mods >>> b) &&& 1)
        b <- b + 1
    let mutable i = 2
    while i < 8 do
        let k = usbKbdPrev.[i]
        if k > 3 && usbKbdInReport rep k = 0 then inputKeyPush k 0
        i <- i + 1
    i <- 2
    while i < 8 do
        let k = ptrRead8 (rep + i)
        if k > 3 && usbKbdInPrev k = 0 then inputKeyPush k 1
        i <- i + 1
    i <- 0
    while i < 8 do
        usbKbdPrev.[i] <- ptrRead8 (rep + i)
        i <- i + 1

// IOAPIC helpers (ioapicInit, ioapicRouteIsa, ioapicRouteGsi): os/ioapic.fs

// ============================================================================
// i8042 PS/2 keyboard
// ============================================================================
// scancode set 1 make code -> HID usage
let ps2Set1Hid : int[] = [|
    0x00; 0x29; 0x1E; 0x1F; 0x20; 0x21; 0x22; 0x23; 0x24; 0x25; 0x26; 0x27; 0x2D; 0x2E; 0x2A; 0x2B
    0x14; 0x1A; 0x08; 0x15; 0x17; 0x1C; 0x18; 0x0C; 0x12; 0x13; 0x2F; 0x30; 0x28; 0xE0; 0x04; 0x16
    0x07; 0x09; 0x0A; 0x0B; 0x0D; 0x0E; 0x0F; 0x33; 0x34; 0x35; 0xE1; 0x31; 0x1D; 0x1B; 0x06; 0x19
    0x05; 0x11; 0x10; 0x36; 0x37; 0x38; 0xE5; 0x55; 0xE2; 0x2C; 0x39; 0x3A; 0x3B; 0x3C; 0x3D; 0x3E
    0x3F; 0x40; 0x41; 0x42; 0x43; 0x53; 0x47; 0x5F; 0x60; 0x61; 0x56; 0x5C; 0x5D; 0x5E; 0x57; 0x59
    0x5A; 0x5B; 0x62; 0x63; 0x00; 0x00; 0x00; 0x44; 0x45; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

// set 1 E0-prefixed make code -> HID usage
let ps2Set1E0Hid : int[] = [|
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x58; 0xE4; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x54; 0x00; 0x00; 0xE6; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x4A; 0x52; 0x4B; 0x00; 0x50; 0x00; 0x4F; 0x00; 0x4D
    0x51; 0x4E; 0x49; 0x4C; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xE3; 0xE7; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

// set 2 code -> set 1 code (the 8042 translation; 0x83 F7 handled apart)
let ps2Set2To1 : int[] = [|
    0x00; 0x43; 0x00; 0x3F; 0x3D; 0x3B; 0x3C; 0x58; 0x00; 0x44; 0x42; 0x40; 0x3E; 0x0F; 0x29; 0x00
    0x00; 0x38; 0x2A; 0x00; 0x1D; 0x10; 0x02; 0x00; 0x00; 0x00; 0x2C; 0x1F; 0x1E; 0x11; 0x03; 0x5B
    0x00; 0x2E; 0x2D; 0x20; 0x12; 0x05; 0x04; 0x5C; 0x00; 0x39; 0x2F; 0x21; 0x14; 0x13; 0x06; 0x00
    0x00; 0x31; 0x30; 0x23; 0x22; 0x15; 0x07; 0x00; 0x00; 0x00; 0x32; 0x24; 0x16; 0x08; 0x09; 0x00
    0x00; 0x33; 0x25; 0x17; 0x18; 0x0B; 0x0A; 0x00; 0x00; 0x34; 0x35; 0x26; 0x27; 0x19; 0x0C; 0x00
    0x00; 0x00; 0x28; 0x00; 0x1A; 0x0D; 0x00; 0x00; 0x3A; 0x36; 0x1C; 0x1B; 0x00; 0x2B; 0x00; 0x00
    0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x0E; 0x00; 0x00; 0x4F; 0x00; 0x4B; 0x47; 0x00; 0x00; 0x00
    0x52; 0x53; 0x50; 0x4C; 0x4D; 0x48; 0x01; 0x45; 0x57; 0x4E; 0x51; 0x4A; 0x37; 0x49; 0x46; 0x00 |]

// HID usage -> ASCII, unshifted
let hidAscii : int[] = [|
    0x00; 0x00; 0x00; 0x00; 0x61; 0x62; 0x63; 0x64; 0x65; 0x66; 0x67; 0x68; 0x69; 0x6A; 0x6B; 0x6C
    0x6D; 0x6E; 0x6F; 0x70; 0x71; 0x72; 0x73; 0x74; 0x75; 0x76; 0x77; 0x78; 0x79; 0x7A; 0x31; 0x32
    0x33; 0x34; 0x35; 0x36; 0x37; 0x38; 0x39; 0x30; 0x00; 0x00; 0x00; 0x00; 0x20; 0x2D; 0x3D; 0x5B
    0x5D; 0x5C; 0x00; 0x3B; 0x27; 0x60; 0x2C; 0x2E; 0x2F; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

// HID usage -> ASCII, shifted
let hidAsciiShift : int[] = [|
    0x00; 0x00; 0x00; 0x00; 0x41; 0x42; 0x43; 0x44; 0x45; 0x46; 0x47; 0x48; 0x49; 0x4A; 0x4B; 0x4C
    0x4D; 0x4E; 0x4F; 0x50; 0x51; 0x52; 0x53; 0x54; 0x55; 0x56; 0x57; 0x58; 0x59; 0x5A; 0x21; 0x40
    0x23; 0x24; 0x25; 0x5E; 0x26; 0x2A; 0x28; 0x29; 0x00; 0x00; 0x00; 0x00; 0x20; 0x5F; 0x2B; 0x7B
    0x7D; 0x7C; 0x00; 0x3A; 0x22; 0x7E; 0x3C; 0x3E; 0x3F; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

let ps2Vector = 0x41
let mutable ps2Present = 0
let mutable ps2Xlat = 0        // 1 = controller translates to set 1
let mutable ps2Irq = 0         // 1 = IRQ1 routed through the IOAPIC
let mutable ps2Ring = 0        // ISR ring: [+0] u32 write count, [+16..+271] bytes
let mutable ps2RingTail = 0
let mutable ps2E0 = 0
let mutable ps2F0 = 0
let mutable ps2Skip = 0        // bytes left of a Pause (E1) sequence
let mutable ps2Trace = 0       // 1 = log each key event

let ps2WaitIn () =
    let mutable g = 0
    while (portIn8 0x64 &&& 2) <> 0 && g < 200000 do
        let _ = portIn8 0x80
        g <- g + 1

// next byte from the controller, -1 after ~50 ms
let ps2ReadTimeout () =
    let mutable g = 0
    while (portIn8 0x64 &&& 1) = 0 && g < 50000 do
        let _ = portIn8 0x80
        g <- g + 1
    if (portIn8 0x64 &&& 1) = 0 then -1 else portIn8 0x60

let ps2Cmd (c: int) =
    ps2WaitIn ()
    portOut8 0x64 c

let ps2CmdData (c: int) (d: int) =
    ps2Cmd c
    ps2WaitIn ()
    portOut8 0x60 d

let ps2Flush () =
    let mutable g = 0
    while (portIn8 0x64 &&& 1) <> 0 && g < 64 do
        let _ = portIn8 0x60
        g <- g + 1

// keyboard command; returns the first reply byte (0xFA = ACK), -1 = none
let ps2KbdCmd (c: int) =
    ps2WaitIn ()
    portOut8 0x60 c
    ps2ReadTimeout ()

// ISR: in al,0x60; ring[count & 255] = al; count++; LAPIC EOI; iretq
let ps2BuildIsr (pg: int) =
    let ring = pg + 2048
    let eoi = lapicBase + 0xB0
    let code = [| 0x50; 0x51; 0x52; 0xE4; 0x60; 0x48; 0xB9; 0; 0; 0; 0; 0; 0; 0; 0;
                  0x8B; 0x11; 0x81; 0xE2; 0xFF; 0x00; 0x00; 0x00; 0x88; 0x44; 0x11; 0x10;
                  0xFF; 0x01; 0x48; 0xB9; 0; 0; 0; 0; 0; 0; 0; 0; 0x31; 0xC0; 0x89; 0x01;
                  0x5A; 0x59; 0x58; 0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length code do
        ptrWrite8 (pg + i) code.[i]
        i <- i + 1
    ptrWrite64 (pg + 7) ring
    ptrWrite64 (pg + 31) eoi
    // RAM survives a warm reset: a stale count would replay the last boot's keys
    ptrWrite64 ring 0
    ps2RingTail <- 0
    ps2Ring <- ring

// Self-test and set up the controller and keyboard. 1 = keyboard usable.
let ps2Probe () =
    if portIn8 0x64 = 0xFF then 0          // nothing decodes the ports
    else
        ps2Cmd 0xAD                          // disable keyboard port
        ps2Cmd 0xA7                          // disable mouse port
        ps2Flush ()
        ps2Cmd 0x20
        let cfg0 = ps2ReadTimeout ()
        let cfg = if cfg0 < 0 then 0 else cfg0
        ps2CmdData 0x60 (cfg &&& ~~~0x43)      // IRQs and translation off for the tests
        ps2Cmd 0xAA
        let st = ps2ReadTimeout ()
        ps2CmdData 0x60 (cfg &&& ~~~0x43)      // some controllers reset the config
        ps2Cmd 0xAB
        let port1 = ps2ReadTimeout ()
        putS "[PS2] self-test="
        putx16 st
        putS " port1-test="
        putx16 port1
        putS " cfg="
        putx16 cfg
        nl ()
        if st <> 0x55 || port1 <> 0 then 0
        else
            ps2Cmd 0xAE                      // enable keyboard port
            let ack = ps2KbdCmd 0xFF         // reset keyboard
            let bat = ps2ReadTimeout ()
            ps2Flush ()
            let _ = ps2KbdCmd 0xF4           // enable scanning
            putS "[PS2] kbd reset ack="
            putx16 ack
            putS " bat="
            putx16 bat
            nl ()
            if ack = 0xFA then 1 else 0

// QEMU test knob opt/fsc/ps2: 'r' = keep the controller in raw set 2
// (software translation), 'p' = no IRQ (polling fallback)
let ps2TestKnob () =
    let key = fwcfgFind "opt/fsc/ps2"
    if key = 0 then 0
    else
        fwcfgSel key
        fwcfgByte ()

let ps2Init () =
    ps2Present <- ps2Probe ()
    let knob = ps2TestKnob ()
    if ps2Present = 1 then
        // IRQ1 + translation (set 2 -> set 1) on, mouse IRQ off
        ps2Cmd 0x20
        let c = ps2ReadTimeout ()
        let cfg = if c < 0 then 0 else c
        let xl = if knob = 0x72 then 0 else 0x40
        ps2CmdData 0x60 ((cfg &&& ~~~0x52) ||| 0x01 ||| xl)
        ps2Cmd 0x20
        let c2 = ps2ReadTimeout ()
        let xl = if c2 >= 0 && (c2 &&& 0x40) <> 0 then 1 else 0
        ps2Xlat <- xl
        let pg = pageAllocContiguous 1
        ioapicInit ()
        if pg <> 0 && ioapicBase <> 0 && knob <> 0x70 then
            ps2BuildIsr pg
            idtSetEntry ps2Vector pg
            ps2Irq <- ioapicRouteIsa 1 ps2Vector (getLapicId ())
        putS "[PS2] keyboard ready xlat="
        putd ps2Xlat
        putS " irq="
        putd ps2Irq
        putS " ioapic="
        putx32 ioapicBase
        putS " gsi="
        putd acpiIsoGsi.[1]
        nl ()
    else putS "[PS2] no i8042 keyboard\n"

let ps2Set1Code (code: int) =
    let pressed = if code &&& 0x80 = 0 then 1 else 0
    let k = code &&& 0x7F
    let usage = if ps2E0 = 1 then ps2Set1E0Hid.[k] else ps2Set1Hid.[k]
    ps2E0 <- 0
    if usage <> 0 then inputKeyPush usage pressed

// raw set 2 (controller not translating)
let ps2Set2Byte (b: int) =
    if b = 0xE0 then ps2E0 <- 1
    elif b = 0xF0 then ps2F0 <- 1
    else
        let s1 = if b = 0x83 then 0x41 elif b < 0x80 then ps2Set2To1.[b] else 0
        let brk = if ps2F0 = 1 then 0x80 else 0
        ps2F0 <- 0
        if s1 <> 0 then ps2Set1Code (s1 ||| brk) else ps2E0 <- 0

let ps2Byte (b: int) =
    if ps2Skip > 0 then ps2Skip <- ps2Skip - 1
    elif ps2Xlat = 0 then
        if b = 0xE1 then ps2Skip <- 7 else ps2Set2Byte b
    elif b = 0xE1 then ps2Skip <- 5
    elif b = 0xE0 then ps2E0 <- 1
    elif b = 0xFA || b = 0xFE || b = 0x00 || b = 0xFF then ()
    else ps2Set1Code b

// Drain the ISR ring, or poll the controller when IRQ1 isn't routed
let ps2Service () =
    if ps2Present = 1 then
        if ps2Irq = 1 then
            let head = ptrRead32 ps2Ring
            while ps2RingTail <> head do
                ps2Byte (ptrRead8 (ps2Ring + 16 + (ps2RingTail &&& 255)))
                ps2RingTail <- (ps2RingTail + 1) &&& 0xFFFFFFFF
        else
            let mutable g = 0
            while (portIn8 0x64 &&& 0x21) = 1 && g < 64 do
                ps2Byte (portIn8 0x60)
                g <- g + 1

// ============================================================================
// Console: a line editor on the input queue; commands help/reboot/poweroff
// ============================================================================
let conLine : int[] = Array.zeroCreate 80
let mutable conLen = 0
let mutable conShift = 0
let mutable conCtrl = 0

let conLineIs (s: string) =
    let a = objAddr s
    let len = (ptrRead64 a >>> 16) &&& 0xFFFF
    let mutable same = if len = conLen then 1 else 0
    let mutable i = 0
    while same = 1 && i < len do
        if ptrRead8 (a + 16 + i) <> conLine.[i] then same <- 0
        i <- i + 1
    same

// heap: per-proc GC heap stats + buf counters (track M)
let conHeap () =
    procHeapDump ()
    bufStatsPrint ()

let conExec () =
    putS "[CON] $ "
    let mutable i = 0
    while i < conLen do
        putc conLine.[i]
        i <- i + 1
    nl ()
    if conLineIs "help" = 1 then putS "[CON] commands: help, reboot, poweroff, keys (toggle key trace), heap, brightness [0-100]\n"
    elif conLineIs "reboot" = 1 then acpiReboot ()
    elif conLineIs "poweroff" = 1 then acpiPoweroff ()
    elif conLineIs "keys" = 1 then ps2Trace <- 1 - ps2Trace
    elif conLineIs "heap" = 1 then conHeap ()
    elif gpuConBrightness conLine conLen = 1 then ()   // gpu_drv.fs (J)
    elif conLen > 0 then putS "[CON] unknown command (try help)\n"
    conLen <- 0

let conKeyDown (u: int) =
    if u = 0x28 || u = 0x58 then conExec ()
    elif u = 0x2A then
        if conLen > 0 then conLen <- conLen - 1
    elif u < 64 then
        let c = if conShift = 1 then hidAsciiShift.[u] else hidAscii.[u]
        if c <> 0 && conLen < 80 then
            conLine.[conLen] <- c
            conLen <- conLen + 1

let conKeyEvent (ev: int) =
    let u = ev &&& 0xFF
    let down = (ev >>> 8) &&& 1
    if ps2Trace = 1 then
        putS "[KBD] usage="
        putx16 u
        if down = 1 then putS " down\n"
        else putS " up\n"
    if u = 0xE1 || u = 0xE5 then conShift <- down
    elif u = 0xE0 || u = 0xE4 then conCtrl <- down
    elif down = 1 then conKeyDown u

let conEvent (ev: int) = conKeyEvent ev

// ============================================================================
// USB stack as processes. The xHCI driver process owns the controller
// (command ring, event ring, every slot) after boot enumeration. Clients:
//  - HID client process: driver sends report msgs over usbHidRing; the client
//    turns them into input-queue events (keys, mouse buttons + motion).
//  - Mass storage: bdev-format request msgs (os/bdev.fs, track V) on a
//    per-device request ring: i64 fields +0 op (1 read, 2 write, 3 flush),
//    +8 unit = (slot <<< 8) ||| lun, +16 lba, +24 count, +32 buffer handle
//    (msgAlloc'd, out of heap; the driver holds a reference while the I/O
//    runs), +40 reply ring, +48 status (0 ok, <0 error, >0 SCSI status),
//    +56 byte offset in the buffer. Completed msgs go to the reply ring.
// Event-ring interrupts (MSI-X) wake the driver through a WaitFlag; without
// MSI-X it polls every 2 ms. Port status changes drive hot-plug.
// ============================================================================
let USB_EIO = -1
let USB_EINVAL = -7
let USB_ENODEV = -8
// Storage registration hooks (track V's bdev layer sets these):
//   register reqRing unit blockSize numBlocks maxBlocksPerIo -> dev index
let mutable usbMscRegisterHook : int -> int -> int -> int -> int -> int = fun _ _ _ _ _ -> -1
let mutable usbMscGoneHook : int -> int = fun _ -> 0
let mutable usbMscDefault = 0      // first ready disk (legacy blk.fs client)

let mutable usbReqTrace = 0

let usbMscMaxBlk (slot: int) =
    let bs = usbMscBs.[slot]
    if bs <= 0 then 1 else 65536 / bs

// Producer side: post a request to a disk's ring (multi-producer safe)
let usbMscPost (slot: int) (m: int) =
    let lk = objAddr usbMscLock + 16 + slot * 8
    let mutable ok = 0
    while ok = 0 do
        spinLock lk
        ok <- ringTryWriteWake usbMscReq2.[slot] m
        spinUnlock lk
        if ok = 0 then yield_ ()

let usbReqComplete (m: int) (status: int) =
    let p = msgPayload m
    if usbReqTrace = 1 then
        putS "[USB-REQ] done status="
        putd status
        nl ()
    let buf = ptrRead64 (p + 32)
    if buf <> 0 then
        ptrWrite64 (p + 32) 0
        bufRelease buf
    ptrWrite64 (p + 48) status
    let _ = ringTryWriteWake (ptrRead64 (p + 40)) m
    ()

// Fail without having taken a buffer reference
let usbReqReject (m: int) (status: int) =
    ptrWrite64 (msgPayload m + 32) 0
    usbReqComplete m status

let usbReqRw (m: int) (slot: int) (write: int) =
    let p = msgPayload m
    let bs = usbMscBs.[slot]
    let cnt = ptrRead64 (p + 24)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let bytes = cnt * bs
    if cnt <= 0 || cnt > usbMscMaxBlk slot || bufValid buf = 0 || off < 0 || off + bytes > bufCap buf then
        usbReqReject m USB_EINVAL
    else
        bufRetain buf                       // the device holds a reference while the I/O runs
        let st = usbMscRw slot (ptrRead64 (p + 8) &&& 0xFF) write (ptrRead64 (p + 16)) cnt (bufAddr buf + off) bytes
        let status = if st = 0 then 0 elif st < 0 then USB_EIO else st
        usbReqComplete m status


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
        usbCeQn.[e * 16 + ((usbCeHead.[e] + usbCeCount.[e]) &&& 15)] <- trbs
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

// Bulk OUT (op 16): one TD of up to 256 KiB, split into chained Normal TRBs
// at 64 KiB boundaries; TD Size = packets still to come after each TRB; +64
// bit0 = ZLP (a zero-length TRB ends the TD when len is a multiple of
// wMaxPacketSize). Completion: +48 status, +24 bytes moved.
let USB_BULK_OUT_MAX = 262144

let usbClsOutTrbs (a: int) (len: int) =
    let mutable n = 0
    let mutable pos = 0
    while pos < len do
        let room = 0x10000 - ((a + pos) &&& 0xFFFF)
        pos <- pos + (if room < len - pos then room else len - pos)
        n <- n + 1
    n

let usbClsBulkOutTrbs (slot: int) (dci: int) (a: int) (len: int) (maxp: int) (zlp: int) =
    let mutable pos = 0
    while pos < len do
        let room = 0x10000 - ((a + pos) &&& 0xFFFF)
        let n = if room < len - pos then room else len - pos
        let left = len - pos - n
        let pk = (left + maxp - 1) / maxp
        let tds = if pk > 31 then 31 else pk
        let last = left = 0 && zlp = 0
        let ctl = (TRB_NORMAL <<< 10) ||| (if last then (1 <<< 5) else (1 <<< 4))
        let x = a + pos
        xhciTrPut slot dci (x &&& 0xFFFFFFFF) ((x >>> 32) &&& 0xFFFFFFFF) (n ||| (tds <<< 17)) ctl
        pos <- pos + n
    if zlp = 1 then xhciTrPut slot dci 0 0 0 ((TRB_NORMAL <<< 10) ||| (1 <<< 5))

let usbClsBulkOut (m: int) (slot: int) (dci: int) =
    let p = msgPayload m
    let len = ptrRead64 (p + 16)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let a = if bufValid buf = 1 && off >= 0 && len > 0 && len <= USB_BULK_OUT_MAX && off + len <= bufCap buf then bufAddr buf + off else 0
    let mp = usbClsEpMp.[slot * 32 + dci] &&& 0x7FF
    let maxp = if mp > 0 then mp else 512
    let zlp = if (ptrRead64 (p + 64) &&& 1) <> 0 && len % maxp = 0 then 1 else 0
    if a = 0 || dci < 2 || (dci &&& 1) <> 0 || usbClsEpReady slot dci = 0 then usbClsReject m USB_EBADREQ
    elif usbCePush slot dci m (usbClsOutTrbs a len + zlp) < 0 then usbClsReject m USB_EAGAIN
    else
        bufRetain buf
        ptrWrite64 (p + 24) 0
        usbClsBulkOutTrbs slot dci a len maxp zlp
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
    elif op = 16 then usbClsBulkOut m slot dci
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
    let cr = usbClsRing.[slot]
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
    let cr = usbClsRing.[slot]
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
        ptrWrite64 (p + 56) usbClsIf.[slot]
        ptrWrite64 (p + 64) usbClsCls.[slot]
        if ringTryWriteWake cr m = 0 then
            bufRelease usbClsCfg.[slot]
            msgRelease m

let usbReqServe (m: int) =
    let p = msgPayload m
    let slot = (ptrRead64 (p + 8) >>> 8) &&& 0x7F
    let op = ptrRead64 p
    if usbReqTrace = 1 then
        putS "[USB-REQ] op="
        putd op
        putS " lba="
        putd (ptrRead64 (p + 16))
        putS " cnt="
        putd (ptrRead64 (p + 24))
        nl ()
    if usbKind.[slot] = USB_KIND_CLASS then usbClsServe m
    elif usbKind.[slot] <> USB_KIND_MSC || usbMscReady.[slot] = 0 then usbReqReject m USB_ENODEV
    elif op = 1 then usbReqRw m slot 0
    elif op = 2 then usbReqRw m slot 1
    elif op = 3 then usbReqReject m 0
    else usbReqReject m USB_EINVAL

// Serve what is queued on every disk ring (a few per disk per round)
let usbServeRing (r: int) =
    if r <> 0 then
        let mutable k = 0
        while k < 8 do
            let m = ringTryRead r
            if m > 0 then
                usbReqServe m
                k <- k + 1
            else k <- 8

let usbServeAll () =
    let mutable slot = 1
    while slot < 128 do
        if usbKind.[slot] = USB_KIND_MSC then
            usbServeRing usbMscReq.[slot]
            usbServeRing usbMscReq2.[slot]
        if usbKind.[slot] = USB_KIND_CLASS then usbServeRing usbClsReq.[slot]
        slot <- slot + 1

// --- attach / detach ---
let usbHidNotify (kind: int) (slot: int) =
    let m = if usbHidRing <> 0 then msgAlloc 16 else 0
    if m <> 0 then
        let p = msgPayload m
        ptrWrite32 p kind
        ptrWrite32 (p + 4) slot
        ptrWrite64 (p + 8) 0
        if ringTryWriteWake usbHidRing m = 0 then msgRelease m

let usbMscAnnounce (slot: int) =
    if usbMscBringUp slot = 1 then
        putS "[USB] disk slot="
        putd slot
        putS " blocks="
        putd usbMscBlocks.[slot]
        putS " x "
        putd usbMscBs.[slot]
        putS "B ring="
        putx32 usbMscReq.[slot]
        nl ()
        let d = usbMscRegisterHook usbMscReq.[slot] (slot <<< 8) usbMscBs.[slot] usbMscBlocks.[slot] (usbMscMaxBlk slot)
        if usbMscDefault = 0 then usbMscDefault <- slot
        d
    else
        putS "[USB] disk slot="
        putd slot
        putS " not ready\n"
        -1

// Start a configured device (driver process context)
let usbStartSlot (slot: int) =
    let k = usbKind.[slot]
    if k = USB_KIND_KBD || k = USB_KIND_MOUSE then xhciHidArm slot
    if k = USB_KIND_MSC then
        let _ = usbMscAnnounce slot
        ()
    if k = USB_KIND_CLASS then usbClsAttach slot

let usbFreePage (a: int) =
    if a <> 0 then pageFree a

let usbFreeRings (slot: int) =
    let mutable dci = 1
    while dci < 32 do
        let idx = slot * 32 + dci
        usbFreePage xhciTrBase.[idx]
        xhciTrBase.[idx] <- 0
        dci <- dci + 1

let usbDrainGoneRing (r: int) =
    if r <> 0 then
        let mutable m = ringTryRead r
        while m > 0 do
            usbReqReject m USB_ENODEV
            m <- ringTryRead r

let usbDrainGone (slot: int) =
    usbDrainGoneRing usbMscReq.[slot]
    usbDrainGoneRing usbMscReq2.[slot]

let usbDetachSlot (slot: int) =
    let k = usbKind.[slot]
    putS "[USB] detach slot="
    putd slot
    putS " kind="
    putd k
    nl ()
    usbKind.[slot] <- 0
    usbHidArmed.[slot] <- 0
    usbMscReady.[slot] <- 0
    let _ = xhciCommand 0 0 0 TRB_DISABLE_SLOT (slot <<< 24)
    ptrWrite64 (xhciDcbaap + slot * 8) 0
    usbFreeRings slot
    usbFreePage xhciOutCtx.[slot]
    usbFreePage xhciInCtx.[slot]
    xhciOutCtx.[slot] <- 0
    xhciInCtx.[slot] <- 0
    if k = USB_KIND_KBD || k = USB_KIND_MOUSE then
        usbHidNotify (10 + k) slot
        usbFreePage usbHidBuf.[slot]
        usbHidBuf.[slot] <- 0
        usbIntDci.[slot] <- 0
    if k = USB_KIND_CLASS then usbClsGone slot
    if k = USB_KIND_MSC then
        usbDrainGone slot
        let _ = usbMscGoneHook (slot <<< 8)
        if usbMscDefault = slot then usbMscDefault <- 0
        usbFreePage usbMscPage.[slot]
        usbMscPage.[slot] <- 0

// Port status change: clear the change bits, then attach/detach
let usbPortService (port: int) =
    let pa = xhciPortsc port
    let v = ptrRead32 pa
    ptrWrite32 pa ((xhciPortNeutral v) ||| (0x7F <<< 17))
    let slot = usbPortSlot.[port]
    let ccs = v &&& 1
    let csc = (v >>> 17) &&& 1
    if slot <> 0 && (ccs = 0 || csc = 1) then
        usbPortSlot.[port] <- 0
        usbDetachSlot slot
    if ccs = 1 && usbPortSlot.[port] = 0 then
        delayUs 100000                      // connect debounce (USB 2.0: 100 ms)
        let s = xhciAttachPort port
        if s > 0 then usbStartSlot s

let usbPortsService () =
    usbPortAny <- 0
    let mutable port = 1
    while port <= xhciMaxPorts && port < 256 do
        if usbPortPending.[port] = 1 then
            usbPortPending.[port] <- 0
            usbPortService port
        port <- port + 1

// --- driver process ---
let usbDrvEvent () =
    let mutable e = if xhciEvtFlag <> 0 then Wrap(WaitFlag xhciEvtFlag, fun _ -> 0) else Never
    let mutable slot = 1
    while slot < 128 do
        if usbKind.[slot] = USB_KIND_MSC && usbMscReq.[slot] <> 0 then
            e <- Choose(Recv usbMscReq.[slot], e)
            e <- Choose(Recv usbMscReq2.[slot], e)
        if usbKind.[slot] = USB_KIND_CLASS && usbClsReq.[slot] <> 0 then
            e <- Choose(Recv usbClsReq.[slot], e)
        slot <- slot + 1
    e

let rec usbDrvLoop () =
    xhciIntrAck ()
    let _ = xhciDrainAsync ()
    if usbPortAny = 1 then usbPortsService ()
    usbServeAll ()
    let ms = if xhciEvtFlag <> 0 then 20 else 2
    let v = sync (usbDrvEvent ()) (tscPerUs * 1000 * ms)
    if v > 0 then usbReqServe v
    usbDrvLoop ()

let usbDrvMain () =
    putS "[USB] driver process: msix="
    putd (if xhciEvtFlag <> 0 then 1 else 0)
    nl ()
    // boot enumeration left change bits set: clear them (devices stay)
    let mutable port = 1
    while port <= xhciMaxPorts && port < 256 do
        let pa = xhciPortsc port
        ptrWrite32 pa ((xhciPortNeutral (ptrRead32 pa)) ||| (0x7F <<< 17))
        usbPortPending.[port] <- 0
        port <- port + 1
    usbPortAny <- 0
    let mutable slot = 1
    while slot < 128 do
        if usbKind.[slot] <> 0 then usbStartSlot slot
        slot <- slot + 1
    usbDrvLoop ()

// --- HID client process ---
let usbHidPrev : int[] = Array.zeroCreate 1024     // 8 bytes of last report per slot
let usbMouseBtn : int[] = Array.zeroCreate 128
let mutable usbHidTrace = 0

let usbHidKbd (slot: int) (rep: int) =
    let mutable i = 0
    while i < 8 do
        usbKbdPrev.[i] <- usbHidPrev.[slot * 8 + i]
        i <- i + 1
    usbKbdReportToInput rep
    i <- 0
    while i < 8 do
        usbHidPrev.[slot * 8 + i] <- usbKbdPrev.[i]
        i <- i + 1

let usbSigned8 (b: int) = if b > 127 then b - 256 else b

// Boot-protocol mouse report -> one REL event on the pointer queue
let usbMouseDev : int[] = Array.zeroCreate 128     // input device id + 1

// BTN events for the buttons that changed (boot report bits 0-4)
let rec usbMouseButtons (dev: int) (btn: int) (prev: int) (b: int) =
    if b < 5 then
        let now = (btn >>> b) &&& 1
        if now <> ((prev >>> b) &&& 1) then inputPost INPUT_BTN dev b now
        usbMouseButtons dev btn prev (b + 1)

// Boot-protocol mouse report (buttons, dx, dy, wheel) -> REL/BTN + SYN
let usbHidMouse (slot: int) (rep: int) =
    if usbMouseDev.[slot] = 0 then usbMouseDev.[slot] <- 1 + inputDevRegister 3 0 0 0 0 0
    let dev = usbMouseDev.[slot] - 1
    let btn = ptrRead8 rep
    let dx = usbSigned8 (ptrRead8 (rep + 1))
    let dy = usbSigned8 (ptrRead8 (rep + 2))
    let wheel = usbSigned8 (ptrRead8 (rep + 3))
    if dx <> 0 || dy <> 0 || wheel <> 0 || btn <> usbMouseBtn.[slot] then
        if dx <> 0 then inputPost INPUT_REL dev 0 dx
        if dy <> 0 then inputPost INPUT_REL dev 1 dy
        if wheel <> 0 then inputPost INPUT_REL dev 8 wheel
        usbMouseButtons dev btn usbMouseBtn.[slot] 0
        inputPost INPUT_SYN dev 0 0
    usbMouseBtn.[slot] <- btn

let usbHidHandle (m: int) =
    let p = msgPayload m
    let kind = ptrRead32 p
    let slot = ptrRead32 (p + 4) &&& 0x7F
    let rep = p + 8
    if usbHidTrace = 1 then
        putS "[HID] kind="
        putd kind
        putS " slot="
        putd slot
        putS " rep="
        putx (ptrRead64 rep)
        nl ()
    if kind = USB_KIND_KBD then usbHidKbd slot rep
    if kind = USB_KIND_MOUSE then usbHidMouse slot rep
    if kind = 10 + USB_KIND_KBD then
        ptrWrite64 rep 0                    // device gone: release held keys
        usbHidKbd slot rep
    if kind = 10 + USB_KIND_MOUSE then
        ptrWrite64 rep 0
        usbHidMouse slot rep

// HID client, run inside the console/input process (conProc)
let usbHidService () =
    if usbHidRing <> 0 then
        let mutable m = ringTryRead usbHidRing
        while m > 0 do
            usbHidHandle m
            msgRelease m
            m <- ringTryRead usbHidRing

let rec usbHidProc (ring: int) =
    let m = sync (Recv ring) 0
    if m > 0 then
        usbHidHandle m
        msgRelease m
    usbHidProc ring

// --- storage stress client (QEMU knob opt/fsc/usbstress=<digit>: runs
// digit x 100 reads of 64 blocks from the first disk) ---
let usbStressKnob () =
    let key = fwcfgFind "opt/fsc/usbstress"
    if key = 0 then 0
    else
        fwcfgSel key
        fwcfgByte ()

let usbStressRead (reply: int) (buf: int) (lba: int) =
    let slot = usbMscDefault
    if slot = 0 then USB_ENODEV
    else
        let m = msgAlloc 72
        let p = msgPayload m
        ptrWrite64 p 1
        ptrWrite64 (p + 8) (slot <<< 8)
        ptrWrite64 (p + 16) lba
        ptrWrite64 (p + 24) 64
        ptrWrite64 (p + 32) buf
        ptrWrite64 (p + 40) reply
        ptrWrite64 (p + 48) USB_EIO
        ptrWrite64 (p + 56) 0
        usbMscPost slot m
        let r = sync (Recv reply) 0
        let st = ptrRead64 (msgPayload r + 48)
        msgRelease r
        st

let usbStressProc (rounds: int) =
    let reply = ringCreate 16
    let buf = bufAlloc 32768
    while usbMscDefault = 0 do
        yield_ ()
    let t0 = cpuRdtsc ()
    let mutable n = 0
    let mutable errs = 0
    while n < rounds do
        let blocks = usbMscBlocks.[usbMscDefault]
        let lba = (n * 64) % (if blocks > 128 then blocks - 64 else 1)
        if usbStressRead reply buf lba <> 0 then errs <- errs + 1
        n <- n + 1
        if n % 50 = 0 then
            putS "[USB-STRESS] reads="
            putd n
            putS " errors="
            putd errs
            nl ()
    let us = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0
    putS "[USB-STRESS] done reads="
    putd n
    putS " errors="
    putd errs
    putS " KiB/s="
    putd (if us > 0 then (n * 32 * 1000000) / us else 0)
    nl ()
    bufRelease buf

// Start the USB processes (after boot enumeration, before the scheduler)
let usbStackStart () =
    if xhciFound = 1 && xhciOpBase <> 0 then
        usbHidRing <- ringCreate 64
        usbDrvPid <- spawn (fun () -> usbDrvMain ())
        putS "[USB] driver pid="
        putd usbDrvPid
        putS " (HID reports go to the console/input process)\n"
        let tk = fwcfgFind "opt/fsc/usbtrace"
        if tk <> 0 then
            usbReqTrace <- 1
            usbMscTrace <- 1
            usbClsTrace <- 1
        let k = usbStressKnob ()
        if k >= 0x31 && k <= 0x39 then
            let rounds = (k - 0x30) * 100
            let _ = spawn (fun () -> usbStressProc rounds)
            ()

// Input sources: one proc drains the PS/2 ring and the HID reports the xHCI
// driver sends (usbHidRing) and posts them to the input rings. It blocks on
// usbHidRing; the PS/2 ISR doesn't wake anyone yet, so it also wakes every
// 10 ms for PS/2.
let inputSrcWait () =
    if usbHidRing <> 0 then sync (Recv usbHidRing) (tscPerUs * 10000)
    else sync Never (tscPerUs * 10000)

let rec inputSrcProc () =
    let m = inputSrcWait ()
    if m > 0 then
        usbHidHandle m
        msgRelease m
    usbHidService ()
    ps2Service ()
    inputSrcProc ()

// The console: blocks on its input ring (KEY events), edits lines.
// kernel.fs subscribes (conInputRing) before spawning it.
let mutable conInputRing = 0
let conEv : int[] = Array.zeroCreate 4

let conInputKey () =
    let w0 = conEv.[0]
    if inputKind w0 = INPUT_KEY && inputCode w0 < 0x100 then   // page-7 keys only (T: consumer keys are 0x0Cxx)
        let down = if conEv.[1] <> 0 then 1 else 0
        conEvent ((inputCode w0 &&& 0xFF) ||| (down <<< 8))
    elif ps2Trace = 1 && (inputKind w0 = INPUT_REL || inputKind w0 = INPUT_BTN) then
        // "keys" trace also echoes pointer events
        if inputKind w0 = INPUT_REL then putS "[PTR] rel dev=" else putS "[PTR] btn dev="
        putd (inputDev w0)
        putS " code="
        putd (inputCode w0)
        putS " value="
        putd conEv.[1]
        nl ()

let rec conProc () =
    if inputRead conInputRing conEv 0 = 1 then conInputKey ()
    conProc ()

