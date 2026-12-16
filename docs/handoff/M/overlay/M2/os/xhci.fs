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
// Transfer-ring state per (slot * 32 + dci): base, write index, cycle, in a
// pageAlloc table (24 B per entry). Kernel boot enumeration and usbBlkProc
// both use it, so it must not be a GC array (per-proc globals, moving heaps).
let mutable xhciTrTab = 0
let xhciTrTabInit () =
    if xhciTrTab = 0 then
        let t = pageAllocContiguous 24
        if t <> 0 then
            memzero t (24 * 4096)
            xhciTrTab <- t
let xhciTrGet (idx: int) (k: int) : int = ptrRead64 (xhciTrTab + idx * 24 + k * 8)
let xhciTrSet (idx: int) (k: int) (v: int) = ptrWrite64 (xhciTrTab + idx * 24 + k * 8) v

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

let xhciAllocTrRing (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    xhciTrTabInit ()
    let page = if xhciTrTab = 0 then 0 else pageAlloc ()
    if page <> 0 then
        memzero page 4096
        xhciTrSet idx 0 page
        xhciTrSet idx 1 0
        xhciTrSet idx 2 1
    page

let xhciTrPut (slot: int) (dci: int) (plo: int) (phi: int) (st: int) (ctrl: int) =
    let idx = slot * 32 + dci
    let ring = xhciTrGet idx 0
    let wi = xhciTrGet idx 1
    let cyc = xhciTrGet idx 2
    let off = ring + wi * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    // Write control last — cycle bit ownership transfer
    cpuMfence ()
    t.control <- (ctrl &&& ~~~1) ||| cyc
    let nextWi = wi + 1
    if nextWi >= TR_RING_SIZE - 1 then
        let loff = ring + nextWi * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- ring &&& 0xFFFFFFFF
        lt.paramHi <- (ring >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        cpuMfence ()
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciTrSet idx 2 (cyc ^^^ 1)
        xhciTrSet idx 1 0
    else
        xhciTrSet idx 1 nextWi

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

let xhciWaitEvent (evtType: int) =
    let mutable found = 0
    let mutable loops = 0
    let mutable acks = 0
    while found = 0 && loops < 2000000 do
        if xhciPollEvent () = 1 then
            let ty = trbType xEvtControl
            if ty = evtType then
                found <- 1
            else
                acks <- acks + 1
                xhciAckEvent ()
        else
            // I/O port access forces QEMU TCG to trap → process device events
            if loops &&& 15 = 0 then
                let _ = portIn8 0x80
                ()
            cpuPause ()
        loops <- loops + 1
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
                let eoiAddr = (0xFEE <<< 20) + 0xB0
                let fa0 = xhciEvtFlag &&& 0xFF
                let fa1 = (xhciEvtFlag >>> 8) &&& 0xFF
                let fa2 = (xhciEvtFlag >>> 16) &&& 0xFF
                let fa3 = (xhciEvtFlag >>> 24) &&& 0xFF
                let ea0 = eoiAddr &&& 0xFF
                let ea1 = (eoiAddr >>> 8) &&& 0xFF
                let ea2 = (eoiAddr >>> 16) &&& 0xFF
                let ea3 = (eoiAddr >>> 24) &&& 0xFF
                let isrBytes = [| 0x50; 0x51;
                                  0xB9; fa0; fa1; fa2; fa3;
                                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;
                                  0xB9; ea0; ea1; ea2; ea3;
                                  0x31; 0xC0;
                                  0x89; 0x01;
                                  0x59; 0x58;
                                  0x48; 0xCF |]
                let mutable ii = 0
                while ii < Array.length isrBytes do
                    ptrWrite8 (stub52 + ii) isrBytes.[ii]
                    ii <- ii + 1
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

    let ep0Ring = xhciTrGet (slot * 32 + 1) 0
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
        putS "[USB] Keyboard ready\n"
        1
    elif deviceKind = 2 then
        usbMouseSlot <- slot
        let _ = usbSetProtocol slot ifNum 0
        let _ = usbSetIdle slot ifNum
        usbMouseBuf <- pageAlloc ()
        if usbMouseBuf <> 0 then memzero usbMouseBuf 4096
        putS "[USB] Mouse ready\n"
        2
    elif deviceKind = 3 then
        usbMscSlot <- slot
        usbMscBuf <- pageAlloc ()
        if usbMscBuf <> 0 then memzero usbMscBuf 4096
        usbMscTag <- 1
        putS "[USB] Storage ready\n"
        3
    else
        putS "[USB] Unknown device\n"
        0

// --- Port scanning ---
let xhciEnumeratePorts () =
    if xhciFound = 0 then ()
    else
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096

    let mutable port = 1
    while port <= xhciMaxPorts do
        let portsc = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
        let ccs = portsc &&& 1
        let ped = (portsc >>> 1) &&& 1
        let spd = (portsc >>> 10) &&& 0xF
        if ccs = 1 then
            putS "[XHCI] Port "
            putd port
            putS " CCS spd="
            putd spd
            nl ()

            if ped = 0 then
                ptrWrite32 (xhciOpBase + 0x400 + (port - 1) * 16) (0x10 ||| (portsc &&& 0x0E000000))
                let mutable rw = 0
                while rw < 1000000 do
                    let ps2 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
                    if (ps2 >>> 21) &&& 1 = 1 then
                        rw <- 1000000
                    else
                        cpuPause ()
                    rw <- rw + 1
                let ps3 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
                ptrWrite32 (xhciOpBase + 0x400 + (port - 1) * 16) (ps3 ||| (1 <<< 21))

            let portsc2 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
            let ped2 = (portsc2 >>> 1) &&& 1
            let spd2 = (portsc2 >>> 10) &&& 0xF
            if ped2 = 1 && spd2 > 0 then
                let mutable drain = 1
                while drain = 1 do
                    if xhciPollEvent () = 1 then
                        xhciAckEvent ()
                    else drain <- 0

                let slot = xhciAddressDevice port spd2
                if slot > 0 then
                    let kind = xhciEnumerateDevice slot
                    if kind > 0 then ()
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

let usbMscCommand (cdb: int) (cdbLen: int) (dataDir: int) (dataBuf: int) (dataLen: int) =
    if usbMscSlot = 0 || usbMscBuf = 0 then -1
    else
    let slot = usbMscSlot
    let dciIn = usbMscDciIn
    let dciOut = usbMscDciOut
    let cbw = usbMscBuf
    let csw = usbMscBuf + 64

    memzero cbw 32
    ptrWrite32 cbw CBW_SIG
    ptrWrite32 (cbw + 4) usbMscTag
    usbMscTag <- usbMscTag + 1
    ptrWrite32 (cbw + 8) dataLen
    ptrWrite8 (cbw + 12) (if dataDir = 1 then 0x80 else 0x00)
    ptrWrite8 (cbw + 13) 0
    ptrWrite8 (cbw + 14) cdbLen
    let mutable ci = 0
    while ci < cdbLen && ci < 16 do
        ptrWrite8 (cbw + 15 + ci) (ptrRead8 (cdb + ci))
        ci <- ci + 1

    let cbwLo = cbw &&& 0xFFFFFFFF
    let cbwHi = (cbw >>> 32) &&& 0xFFFFFFFF
    let outCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dciOut cbwLo cbwHi 31 outCtrl
    xhciRingDoorbell slot dciOut
    let cbwCc = xhciWaitEvent TRB_TRANSFER_EVENT
    mscTrOpen cbwCc
    if cbwCc <> CC_SUCCESS then mscFail 0 cbwCc; -1
    else

    if dataLen > 0 then
        let dataLo = dataBuf &&& 0xFFFFFFFF
        let dataHi = (dataBuf >>> 32) &&& 0xFFFFFFFF
        let dataDci = if dataDir = 1 then dciIn else dciOut
        let dataCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
        xhciTrPut slot dataDci dataLo dataHi dataLen dataCtrl
        xhciRingDoorbell slot dataDci
        let dataCc = xhciWaitEvent TRB_TRANSFER_EVENT
        mscTr 100 dataCc  // 'd' + cc
        if dataCc <> CC_SUCCESS && dataCc <> CC_SHORT_PACKET then
            ()

    memzero csw 16
    let cswLo = csw &&& 0xFFFFFFFF
    let cswHi = (csw >>> 32) &&& 0xFFFFFFFF
    let inCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dciIn cswLo cswHi 13 inCtrl
    xhciRingDoorbell slot dciIn
    let cswCc = xhciWaitEvent TRB_TRANSFER_EVENT
    mscTr 115 cswCc  // 's' + cc
    if cswCc <> CC_SUCCESS && cswCc <> CC_SHORT_PACKET then
        mscFail 2 cswCc; -1
    else
    let cswSig = ptrRead32 csw
    let cswSt = ptrRead8 (csw + 12)
    mscTr 47 cswSt  // '/' + status
    mscTrClose ()
    if cswSig <> CSW_SIG then
        -1
    else
    cswSt

let usbMscTestUnitReady () =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x00
    usbMscCommand cdb 6 0 0 0

let usbMscReadCapacity (dataBuf: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x25
    usbMscCommand cdb 10 1 dataBuf 8

let usbMscRead10 (lba: int) (dataBuf: int) (blockSize: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x28
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0
    ptrWrite8 (cdb + 8) 1
    usbMscCommand cdb 10 1 dataBuf blockSize

let usbMscWrite10 (lba: int) (dataBuf: int) (blockSize: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x2A
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0
    ptrWrite8 (cdb + 8) 1
    usbMscCommand cdb 10 0 dataBuf blockSize

let usbMscInquiry (dataBuf: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x12
    ptrWrite8 (cdb + 4) 36
    usbMscCommand cdb 6 1 dataBuf 36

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
    if ps2Trace = 1 then
        putS "[KBD] usage="
        putx16 usage
        if pressed = 1 then putS " down\n"
        else putS " up\n"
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

let conExec () =
    putS "[CON] $ "
    let mutable i = 0
    while i < conLen do
        putc conLine.[i]
        i <- i + 1
    nl ()
    if conLineIs "help" = 1 then putS "[CON] commands: help, reboot, poweroff, keys (toggle key trace)\n"
    elif conLineIs "reboot" = 1 then acpiReboot ()
    elif conLineIs "poweroff" = 1 then acpiPoweroff ()
    elif conLineIs "keys" = 1 then ps2Trace <- 1 - ps2Trace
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

let conEvent (ev: int) =
    let u = ev &&& 0xFF
    let down = (ev >>> 8) &&& 1
    if u = 0xE1 || u = 0xE5 then conShift <- down
    elif u = 0xE0 || u = 0xE4 then conCtrl <- down
    elif down = 1 then conKeyDown u

let rec conProc () =
    ps2Service ()
    let mutable ev = inputKeyPop ()
    while ev >= 0 do
        conEvent ev
        ev <- inputKeyPop ()
    yield_ ()
    conProc ()
