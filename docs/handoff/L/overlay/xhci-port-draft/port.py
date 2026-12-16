import sys
src, dst = sys.argv[1], sys.argv[2]
s = open(src).read()
R = []
def r(old, new, count=1):
    R.append((old, new, count))

# ---------------------------------------------------------------- header/helpers
r("""// ============================================================================
// xHCI USB 3.0 Host Controller + USB Keyboard / Mouse / Mass Storage
// ============================================================================

// --- Helpers ---
let memcpy (dst: int) (src: int) (len: int) =""",
"""// ============================================================================
// xHCI USB 3.0 Host Controller + USB Keyboard / Mouse / Mass Storage
// ============================================================================
// int32 port (os/addr.fs; RC.md 9.1 and 9.3): `int` is 32-bit. Register
// windows are MmioBase (mmioRd*/mmioWr*/mmioStruct), rings, contexts and
// scratch pages are KPtr (kRd*/kWr*/kStruct), addresses written into TRBs,
// contexts and the DCBAA are DmaAddr (dmaLo32/dmaHi32), TSC values int64.
// The per-ring / per-slot / per-port tables that boot code and the USB driver
// proc share live in one raw block (xhciTab, "Shared tables" below). Msg
// payloads and ring handles stay int until M6 (MsgH/RingH). Track W's usbCls*
// code still works in raw ints through the "W-compat" accessors until W ports it.

// --- Helpers ---
// Legacy raw-int copy (fat32.fs and blk.fs call it); ported code uses kCopy.
let memcpy (dst: int) (src: int) (len: int) =""")

r("""let pciReadBar64 (bus: int) (dev: int) (func: int) (barIdx: int) =
    let lo = pciRead32 bus dev func (0x10 + barIdx * 4)
    let hi = pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)
    (lo &&& ~~~0xF) ||| (hi <<< 32)
""",
"""let pciReadBar64 (bus: int) (dev: int) (func: int) (barIdx: int) : PAddr =
    let lo = pciRead32 bus dev func (0x10 + barIdx * 4)
    let hi = pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)
    paddrOf ((int64 lo &&& 0xFFFFFFF0L) ||| (int64 hi <<< 32))

// Register window + offset (addr.fs has no MmioBase arithmetic helper)
let xMmioAdd (m: MmioBase) (off: int) : MmioBase = mmioOf (int64 m + int64 off)
// A raw device address as DmaAddr (bulk TDs step through one in int64)
let xDmaOf (raw: int64) : DmaAddr = raw * 1L<dma>
// No data stage / no buffer
let xNoDma : DmaAddr = dmaOfKva kptrNull
""")

# ---------------------------------------------------------------- globals
r("""let mutable xhciBar = 0

let mutable xhciOpBase = 0
let mutable xhciRtBase = 0
let mutable xhciDbBase = 0
""",
"""let mutable xhciBar = 0          // compat: raw BAR for kernel.fs's boot print (putx), display only
let mutable xhciMmio : MmioBase = mmioOf 0L     // BAR 0: capability registers

let mutable xhciOpBase : MmioBase = mmioOf 0L
let mutable xhciRtBase : MmioBase = mmioOf 0L
let mutable xhciDbBase : MmioBase = mmioOf 0L
""")

r("""let mutable xhciCmdRing = 0
let mutable xhciCmdIdx = 0""", """let mutable xhciCmdRing = kptrNull
let mutable xhciCmdIdx = 0""")
r("""let mutable xhciEvtRing = 0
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
""",
"""let mutable xhciEvtRing = kptrNull
let mutable xhciEvtIdx = 0
let mutable xhciEvtCycle = 1
let mutable xhciEvtErst = kptrNull

// DCBAAP
let mutable xhciDcbaap = kptrNull

// Interrupt notification (MSI-X flag page, WaitFlag word)
let mutable xhciEvtFlag = kptrNull
""")

r("""let mutable usbKbdBuf = 0
let mutable usbMouseSlot = 0
let mutable usbMouseDci = 0
let mutable usbMouseBuf = 0
let mutable usbMscSlot = 0
let mutable usbMscDciIn = 0
let mutable usbMscDciOut = 0
let mutable usbMscBuf = 0
let mutable usbMscTag = 0
""",
"""let mutable usbKbdBuf = kptrNull
let mutable usbMouseSlot = 0
let mutable usbMouseDci = 0
let mutable usbMouseBuf = kptrNull
let mutable usbMscSlot = 0
let mutable usbMscDciIn = 0
let mutable usbMscDciOut = 0
let mutable usbMscBuf = kptrNull
let mutable usbMscTag = 0

// ----------------------------------------------------------------------------
// Shared tables (RC.md 9.3). Boot code (PID 0) fills them while it enumerates;
// the USB driver proc owns them afterwards (transfers, hot-plug), and bdev
// client procs take a disk's producer lock. So they are raw memory, not F#
// arrays: one zeroed block from the page allocator, allocated when the
// controller is found (xhciTabInit, from xhciPciScan).
//   ring entries [0, 64 KiB): 4096 x 16 B, index slot*32 + dci
//     +0 ring base (KPtr)  +8 enqueue index  +12 cycle bit
//     (the ring size stays in track W's xhciTrSz, which xhciTrPut reads)
//   slot entries [64 KiB, 80 KiB): 128 x 128 B
//     +0 output ctx (KPtr)  +8 input ctx (KPtr)  +16 HID report page (KPtr)
//     +24 MSC CBW/CSW page (KPtr)  +32 MSC request ring (bdev clients)
//     +40 MSC request ring (in-kernel clients)  +48 producer lock word
//     +56 root port  +60 speed  +64 HID interrupt-IN dci  +68 HID armed
//     +72 HID interface  +76 MSC bulk-in dci  +80 MSC bulk-out dci
//   port entries [80 KiB, 82 KiB): 256 x 8 B, +0 slot  +4 change pending
// ----------------------------------------------------------------------------
let XT_RINGS = 0
let XT_SLOTS = 65536
let XT_PORTS = 81920
let XT_PAGES = 21
let mutable xhciTab = kptrNull

let xhciTabInit () =
    if int64 xhciTab = 0L then
        let t = pageAllocContiguousK XT_PAGES
        if int64 t <> 0L then kZero t (XT_PAGES * 4096)
        xhciTab <- t

let xTr (idx: int) : KPtr = kAdd xhciTab (XT_RINGS + idx * 16)
let xSl (slot: int) : KPtr = kAdd xhciTab (XT_SLOTS + slot * 128)
let xPt (port: int) : KPtr = kAdd xhciTab (XT_PORTS + port * 8)

// transfer rings, by slot*32 + dci
let xhciTrRing (idx: int) : KPtr = kRdPtr (xTr idx) 0
let xhciTrRingSet (idx: int) (r: KPtr) = kWrPtr (xTr idx) 0 r
let xhciTrIdxAt (idx: int) = kRd32 (xTr idx) 8
let xhciTrIdxSet (idx: int) (v: int) = kWr32 (xTr idx) 8 v
let xhciTrCycleAt (idx: int) = kRd32 (xTr idx) 12
let xhciTrCycleSet (idx: int) (v: int) = kWr32 (xTr idx) 12 v
// per slot
let xhciOutCtxOf (slot: int) : KPtr = kRdPtr (xSl slot) 0
let xhciOutCtxSet (slot: int) (k: KPtr) = kWrPtr (xSl slot) 0 k
let xhciInCtxOf (slot: int) : KPtr = kRdPtr (xSl slot) 8
let xhciInCtxSet (slot: int) (k: KPtr) = kWrPtr (xSl slot) 8 k
let usbHidBufOf (slot: int) : KPtr = kRdPtr (xSl slot) 16
let usbHidBufSet (slot: int) (k: KPtr) = kWrPtr (xSl slot) 16 k
let usbMscPageOf (slot: int) : KPtr = kRdPtr (xSl slot) 24
let usbMscPageSet (slot: int) (k: KPtr) = kWrPtr (xSl slot) 24 k
let usbMscReqOf (slot: int) = int (kRd64 (xSl slot) 32)
let usbMscReqSet (slot: int) (r: int) = kWr64 (xSl slot) 32 (int64 r)
let usbMscReq2Of (slot: int) = int (kRd64 (xSl slot) 40)
let usbMscReq2Set (slot: int) (r: int) = kWr64 (xSl slot) 40 (int64 r)
let usbMscLockAt (slot: int) : KPtr = kAdd (xSl slot) 48
let xhciSlotPortOf (slot: int) = kRd32 (xSl slot) 56
let xhciSlotPortSet (slot: int) (v: int) = kWr32 (xSl slot) 56 v
let xhciSlotSpeedOf (slot: int) = kRd32 (xSl slot) 60
let xhciSlotSpeedSet (slot: int) (v: int) = kWr32 (xSl slot) 60 v
let usbIntDciOf (slot: int) = kRd32 (xSl slot) 64
let usbIntDciSet (slot: int) (v: int) = kWr32 (xSl slot) 64 v
let usbHidArmedOf (slot: int) = kRd32 (xSl slot) 68
let usbHidArmedSet (slot: int) (v: int) = kWr32 (xSl slot) 68 v
let usbHidIfSet (slot: int) (v: int) = kWr32 (xSl slot) 72 v
let usbMscInOf (slot: int) = kRd32 (xSl slot) 76
let usbMscInSet (slot: int) (v: int) = kWr32 (xSl slot) 76 v
let usbMscOutOf (slot: int) = kRd32 (xSl slot) 80
let usbMscOutSet (slot: int) (v: int) = kWr32 (xSl slot) 80 v
// per root port
let usbPortSlotOf (port: int) = kRd32 (xPt port) 0
let usbPortSlotSet (port: int) (v: int) = kWr32 (xPt port) 0 v
let usbPortPendingOf (port: int) = kRd32 (xPt port) 4
let usbPortPendingSet (port: int) (v: int) = kWr32 (xPt port) 4 v

// W-compat: raw-int views for track W's usbCls* code (until W ports it)
let xhciTrBaseRaw (idx: int) = kRaw (xhciTrRing idx)
let xhciTrBaseSetRaw (idx: int) (a: int) = xhciTrRingSet idx (kptrOf (int64 a))
let xhciInCtxRaw (slot: int) = kRaw (xhciInCtxOf slot)
""")

# ---------------------------------------------------------------- PCI scan
r("""                    if baseClass = 0x0C && subClass = 0x03 && progIf = 0x30 then
                        xhciBar <- pciReadBar64 0 dev func 0
                        xhciBus <- 0""",
"""                    if baseClass = 0x0C && subClass = 0x03 && progIf = 0x30 then
                        let bar = pciReadBar64 0 dev func 0
                        xhciMmio <- mmioOf (int64 bar)
                        xhciBar <- int (int64 bar)
                        xhciBus <- 0""")
r("""            func <- func + 1
        dev <- dev + 1

// --- TRB helpers ---""",
"""            func <- func + 1
        dev <- dev + 1
    if xhciFound = 1 then xhciTabInit ()

// --- TRB helpers ---""")

# ---------------------------------------------------------------- rings
r("""    let off = xhciCmdRing + xhciCmdIdx * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo""",
"""    let mutable t = kStruct<Trb> (kAdd xhciCmdRing (xhciCmdIdx * 16))
    t.paramLo <- plo""")
r("""        let loff = xhciCmdRing + xhciCmdIdx * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- xhciCmdRing &&& 0xFFFFFFFF
        lt.paramHi <- (xhciCmdRing >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        lt.control <- xhciCmdCycle ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciCmdCycle <- xhciCmdCycle ^^^ 1
        xhciCmdIdx <- 0
    ptrWrite32 (xhciDbBase + 0) 0
""",
"""        let mutable lt = kStruct<Trb> (kAdd xhciCmdRing (xhciCmdIdx * 16))
        let rd = dmaOfKva xhciCmdRing
        lt.paramLo <- dmaLo32 rd
        lt.paramHi <- dmaHi32 rd
        lt.status <- 0
        lt.control <- xhciCmdCycle ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciCmdCycle <- xhciCmdCycle ^^^ 1
        xhciCmdIdx <- 0
    mmioWr32 xhciDbBase 0 0
""")
r("""let xhciAllocTrRing (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    let page = pageAlloc ()
    if page <> 0 then
        memzero page 4096
        xhciTrBase.[idx] <- page
        xhciTrIdx.[idx] <- 0
        xhciTrCycle.[idx] <- 1
        xhciTrSz.[idx] <- 0
    page
""",
"""let xhciAllocTrRing (slot: int) (dci: int) : KPtr =
    let idx = slot * 32 + dci
    let page = pageAllocK ()
    if int64 page <> 0L then
        kZero page 4096
        xhciTrRingSet idx page
        xhciTrIdxSet idx 0
        xhciTrCycleSet idx 1
        xhciTrSz.[idx] <- 0
    page
""")
r("""    let ring = xhciTrBase.[idx]
    let wi = xhciTrIdx.[idx]
    let cyc = xhciTrCycle.[idx]
    let off = ring + wi * 16
    let mutable t = structAt<Trb> off
""",
"""    let ring = xhciTrRing idx
    let wi = xhciTrIdxAt idx
    let cyc = xhciTrCycleAt idx
    let mutable t = kStruct<Trb> (kAdd ring (wi * 16))
""")
r("""        let loff = ring + nextWi * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- ring &&& 0xFFFFFFFF
        lt.paramHi <- (ring >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        cpuMfence ()
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciTrCycle.[idx] <- cyc ^^^ 1
        xhciTrIdx.[idx] <- 0
    else
        xhciTrIdx.[idx] <- nextWi
""",
"""        let mutable lt = kStruct<Trb> (kAdd ring (nextWi * 16))
        let rd = dmaOfKva ring
        lt.paramLo <- dmaLo32 rd
        lt.paramHi <- dmaHi32 rd
        lt.status <- 0
        cpuMfence ()
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciTrCycleSet idx (cyc ^^^ 1)
        xhciTrIdxSet idx 0
    else
        xhciTrIdxSet idx nextWi
""")
r("""    ptrWrite32 (xhciDbBase + slot * 4) dci
""", """    mmioWr32 xhciDbBase (slot * 4) dci
""")
r("""    let off = xhciEvtRing + xhciEvtIdx * 16
    let ctrl = ptrRead32 (off + 12)
    if (ctrl &&& 1) = xhciEvtCycle then
        xEvtParamLo <- ptrRead32 off
        xEvtParamHi <- ptrRead32 (off + 4)
        xEvtStatus <- ptrRead32 (off + 8)""",
"""    let ev = kAdd xhciEvtRing (xhciEvtIdx * 16)
    let ctrl = kRd32 ev 12
    if (ctrl &&& 1) = xhciEvtCycle then
        xEvtParamLo <- kRd32 ev 0
        xEvtParamHi <- kRd32 ev 4
        xEvtStatus <- kRd32 ev 8""")
r("""    let erdp = xhciEvtRing + xhciEvtIdx * 16
    let mutable intr = structAt<XhciIntr> (xhciRtBase + 0x20)
    intr.erdpLo <- (erdp &&& 0xFFFFFFFF) ||| 0x8
    intr.erdpHi <- (erdp >>> 32) &&& 0xFFFFFFFF
""",
"""    let erdp = dmaOfKva (kAdd xhciEvtRing (xhciEvtIdx * 16))
    let mutable intr = mmioStruct<XhciIntr> (xMmioAdd xhciRtBase 0x20)
    intr.erdpLo <- dmaLo32 erdp ||| 0x8
    intr.erdpHi <- dmaHi32 erdp
""")

# ---------------------------------------------------------------- per-slot tables
r("""let usbKind : int[] = Array.zeroCreate 128       // per slot, 0 = free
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
""",
"""// HID dci/report page/armed/interface, MSC DCIs/page/request rings/lock and
// the root-port tables are in the raw shared block (xhciTab, see above).
// 9.3: shared-table, still an F# array: usbKind is read and written all
// through track W's usbCls* code and hook lines; it moves into xhciTab with W's port.
let usbKind : int[] = Array.zeroCreate 128       // per slot, 0 = free
// 9.3: shared-table, still F# arrays: blk.fs (usbBlkProc, another proc) reads
// them by index; they move into xhciTab together with blk.fs's port.
let usbMscBlocks : int[] = Array.zeroCreate 128
let usbMscBs : int[] = Array.zeroCreate 128
let usbMscReady : int[] = Array.zeroCreate 128
""")

r("""    let buf = usbHidBuf.[slot]
    let dci = usbIntDci.[slot]
    if buf <> 0 && dci <> 0 then
        memzero buf 8
        let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5) ||| (1 <<< 2)
        xhciTrPut slot dci (buf &&& 0xFFFFFFFF) ((buf >>> 32) &&& 0xFFFFFFFF) 8 ctrl
        xhciRingDoorbell slot dci
        usbHidArmed.[slot] <- 1
""",
"""    let buf = usbHidBufOf slot
    let dci = usbIntDciOf slot
    if int64 buf <> 0L && dci <> 0 then
        kZero buf 8
        let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5) ||| (1 <<< 2)
        let d = dmaOfKva buf
        xhciTrPut slot dci (dmaLo32 d) (dmaHi32 d) 8 ctrl
        xhciRingDoorbell slot dci
        usbHidArmedSet slot 1
""")
r("""    usbHidArmed.[slot] <- 0
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then""",
"""    usbHidArmedSet slot 0
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then""")
r("""            ptrWrite64 (p + 8) (ptrRead64 usbHidBuf.[slot])""",
"""            kWr64 (kptrOf (int64 p)) 8 (kRd64 (usbHidBufOf slot) 0)""")

r("""        if slot < 128 && usbIntDci.[slot] = ep && ep <> 0 && usbHidArmed.[slot] = 1 then""",
"""        if slot < 128 && usbIntDciOf slot = ep && ep <> 0 && usbHidArmedOf slot = 1 then""")
r("""        usbPortPending.[port] <- 1
        usbPortAny <- 1""", """        usbPortPendingSet port 1
        usbPortAny <- 1""")
r("""    if xhciRtBase <> 0 then ptrWrite32 (xhciRtBase + 0x20) 3""",
"""    if int64 xhciRtBase <> 0L then mmioWr32 xhciRtBase 0x20 3""")
r("""    if usbDrvPid <> 0 && getMyPid () = usbDrvPid && xhciEvtFlag <> 0 && tscPerUs > 0 then
        let _ = sync (WaitFlag xhciEvtFlag) (tscPerUs * 1000)""",
"""    if usbDrvPid <> 0 && getMyPid () = usbDrvPid && int64 xhciEvtFlag <> 0L && tscPerUs > 0 then
        let _ = syncUs (WaitFlag (kRaw xhciEvtFlag)) 1000""")
r("""let xhciWaitMore (loops: int) (deadline: int) (limit: int) =
    if limit > 0 then
        if cpuRdtsc () < deadline then 1 else 0""",
"""let xhciWaitMore (loops: int) (deadline: int64) (limit: int64) =
    if limit > 0L then
        if int64 (cpuRdtsc ()) < deadline then 1 else 0""")
r("""    let limit = if tscPerUs > 0 then tscPerUs * 3000000 else 0
    let deadline = cpuRdtsc () + limit""",
"""    let limit = if tscPerUs > 0 then int64 tscPerUs * 3000000L else 0L
    let deadline = int64 (cpuRdtsc ()) + limit""")

# ---------------------------------------------------------------- contexts
r("""let xhciInputCtrlCtx (inCtx: int) (addFlags: int) (dropFlags: int) =
    let mutable ctx = structAt<XhciInputCtrlCtx> inCtx""",
"""let xhciInputCtrlCtxK (inCtx: KPtr) (addFlags: int) (dropFlags: int) =
    let mutable ctx = kStruct<XhciInputCtrlCtx> inCtx""")
r("""    ctx.dw7 <- 0

let xhciWriteSlotCtx (inCtx: int) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    let mutable sc = structAt<XhciSlotCtx> (inCtx + xhciCtxSize)""",
"""    ctx.dw7 <- 0

// W-compat (raw-int input context)
let xhciInputCtrlCtx (inCtx: int) (addFlags: int) (dropFlags: int) =
    xhciInputCtrlCtxK (kptrOf (int64 inCtx)) addFlags dropFlags

let xhciWriteSlotCtxK (inCtx: KPtr) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    let mutable sc = kStruct<XhciSlotCtx> (kAdd inCtx xhciCtxSize)""")
r("""    sc.dw7 <- 0

let xhciWriteEpCtx (inCtx: int) (dci: int) (epTy: int) (maxPacket: int) (maxBurst: int) (intv: int) (trDeqAddr: int) (dcs: int) =
    let mutable ep = structAt<XhciEpCtx> (inCtx + (dci + 1) * xhciCtxSize)""",
"""    sc.dw7 <- 0

// W-compat (raw-int input context)
let xhciWriteSlotCtx (inCtx: int) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    xhciWriteSlotCtxK (kptrOf (int64 inCtx)) spd routeStr ctxEntries port

let xhciWriteEpCtx (inCtx: KPtr) (dci: int) (epTy: int) (maxPacket: int) (maxBurst: int) (intv: int) (trDeqAddr: DmaAddr) (dcs: int) =
    let mutable ep = kStruct<XhciEpCtx> (kAdd inCtx ((dci + 1) * xhciCtxSize))""")
r("""    ep.trDeqLo <- (trDeqAddr &&& 0xFFFFFFFF) ||| dcs
    ep.trDeqHi <- (trDeqAddr >>> 32) &&& 0xFFFFFFFF
    let avgTrb""",
"""    ep.trDeqLo <- dmaLo32 trDeqAddr ||| dcs
    ep.trDeqHi <- dmaHi32 trDeqAddr
    let avgTrb""")

# ---------------------------------------------------------------- BIOS handoff
r("""let xhciFindExtCap (bar: int) (capId: int) =
    let hcc1 = ptrRead32 (bar + 0x10)
    let mutable off = ((hcc1 >>> 16) &&& 0xFFFF) * 4
    let mutable found = 0
    let mutable safety = 64
    while off <> 0 && found = 0 && safety > 0 do
        let v = ptrRead32 (bar + off)
        if v &&& 0xFF = capId then found <- bar + off""",
"""// Register offset of the capability in the BAR (0 = none)
let xhciFindExtCap (bar: MmioBase) (capId: int) =
    let hcc1 = mmioRd32 bar 0x10
    let mutable off = ((hcc1 >>> 16) &&& 0xFFFF) * 4
    let mutable found = 0
    let mutable safety = 64
    while off <> 0 && found = 0 && safety > 0 do
        let v = mmioRd32 bar off
        if v &&& 0xFF = capId then found <- off""")
r("""let xhciBiosHandoff (bar: int) =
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
        ptrWrite32 (cap + 4) (keep ||| (7 <<< 29))""",
"""let xhciBiosHandoff (bar: MmioBase) =
    let cap = xhciFindExtCap bar 1
    if cap <> 0 then
        mmioWr8 bar (cap + 3) 1                     // HC OS Owned Semaphore
        let mutable w = 0
        while w < 5000000 && (mmioRd8 bar (cap + 2) &&& 1) <> 0 do
            cpuPause ()
            w <- w + 1
        let biosStill = mmioRd8 bar (cap + 2) &&& 1
        if biosStill <> 0 then mmioWr8 bar (cap + 2) 0  // firmware never let go: take it
        // USBLEGCTLSTS: SMI enables off, write-1-to-clear the SMI events
        let ctl = mmioRd32 bar (cap + 4)
        let keep = ctl &&& ((7 <<< 1) ||| (0xFF <<< 5) ||| (7 <<< 17))
        mmioWr32 bar (cap + 4) (keep ||| (7 <<< 29))""")

# ---------------------------------------------------------------- init
r("""    let bar = xhciBar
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
    xhciRtBase <- bar + (rtsOff &&& ~~~0x1F)""",
"""    let bar = xhciMmio
    pciEnableMemoryBusMaster xhciBus xhciDev xhciFunc
    xhciBiosHandoff bar

    let capLen = mmioRd32 bar 0 &&& 0xFF
    let hcsParams1 = mmioRd32 bar 0x04
    let hcsParams2 = mmioRd32 bar 0x08
    let hccParams1 = mmioRd32 bar 0x10
    let dbOff = mmioRd32 bar 0x14
    let rtsOff = mmioRd32 bar 0x18

    xhciOpBase <- xMmioAdd bar capLen
    xhciDbBase <- xMmioAdd bar (dbOff &&& ~~~3)
    xhciRtBase <- xMmioAdd bar (rtsOff &&& ~~~0x1F)""")
r("""    let cmd = ptrRead32 op
    ptrWrite32 op (cmd &&& ~~~1)
    let mutable w = 0
    while w < 100000 && (ptrRead32 (op + 0x04) &&& 1) = 0 do""",
"""    let cmd = mmioRd32 op 0
    mmioWr32 op 0 (cmd &&& ~~~1)
    let mutable w = 0
    while w < 100000 && (mmioRd32 op 0x04 &&& 1) = 0 do""")
r("""    ptrWrite32 op 0x02
    w <- 0
    while w < 1000000 && (ptrRead32 op &&& 0x02) <> 0 do""",
"""    mmioWr32 op 0 0x02
    w <- 0
    while w < 1000000 && (mmioRd32 op 0 &&& 0x02) <> 0 do""")
r("""    while w < 1000000 && (ptrRead32 (op + 0x04) &&& 0x0800) <> 0 do""",
"""    while w < 1000000 && (mmioRd32 op 0x04 &&& 0x0800) <> 0 do""")
r("""    ptrWrite32 (op + 0x38) maxSlots

    // Allocate DCBAAP
    xhciDcbaap <- pageAlloc ()
    memzero xhciDcbaap 4096
    ptrWrite32 (op + 0x30) (xhciDcbaap &&& 0xFFFFFFFF)
    ptrWrite32 (op + 0x34) ((xhciDcbaap >>> 32) &&& 0xFFFFFFFF)
""",
"""    mmioWr32 op 0x38 maxSlots

    // Allocate DCBAAP
    xhciDcbaap <- pageAllocK ()
    kZero xhciDcbaap 4096
    let dcb = dmaOfKva xhciDcbaap
    mmioWr32 op 0x30 (dmaLo32 dcb)
    mmioWr32 op 0x34 (dmaHi32 dcb)
""")
r("""        let spArray = pageAlloc ()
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
""",
"""        let spArray = pageAllocK ()
        kZero spArray 4096
        let mutable si = 0
        while si < scratchCount && si < 256 do
            let spPage = pageAllocK ()
            if int64 spPage <> 0L then
                kZero spPage 4096
                kWr64 spArray (si * 8) (dmaRaw (dmaOfKva spPage))
            si <- si + 1
        kWr64 xhciDcbaap 0 (dmaRaw (dmaOfKva spArray))

    // Allocate command ring
    xhciCmdRing <- pageAllocK ()
    kZero xhciCmdRing 4096
    xhciCmdIdx <- 0
    xhciCmdCycle <- 1
    let crd = dmaOfKva xhciCmdRing
    mmioWr32 op 0x18 (dmaLo32 crd ||| 1)
    mmioWr32 op 0x1C (dmaHi32 crd)

    // Allocate event ring + ERST
    xhciEvtRing <- pageAllocContiguousK 2
    kZero xhciEvtRing 8192
    xhciEvtIdx <- 0
    xhciEvtCycle <- 1

    xhciEvtErst <- pageAllocK ()
    kZero xhciEvtErst 4096
    let evd = dmaOfKva xhciEvtRing
    let mutable erst = kStruct<ErstEntry> xhciEvtErst
    erst.rsBaseLo <- dmaLo32 evd
    erst.rsBaseHi <- dmaHi32 evd
    erst.rsSize <- EVT_RING_SIZE
    erst.rsvd <- 0

    // Configure interrupter 0
    let erd = dmaOfKva xhciEvtErst
    let mutable intr0 = mmioStruct<XhciIntr> (xMmioAdd xhciRtBase 0x20)
    intr0.erstsz <- 1
    intr0.erdpLo <- dmaLo32 evd
    intr0.erdpHi <- dmaHi32 evd
    intr0.erstbaLo <- dmaLo32 erd
    intr0.erstbaHi <- dmaHi32 erd
""")
r("""        let evtFlagPage = pageAlloc ()
        if evtFlagPage <> 0 then
            memzero evtFlagPage 4096
            xhciEvtFlag <- evtFlagPage""",
"""        let evtFlagPage = pageAllocK ()
        if int64 evtFlagPage <> 0L then
            kZero evtFlagPage 4096
            xhciEvtFlag <- evtFlagPage""")
r("""                let stub52 = isrStubPage + 512
                // flag + wake (a proc in sync (WaitFlag xhciEvtFlag) blocks
                // instead of polling) + EOI: the shared path, proc.fs isrWake
                let _ = isrEmitWakeStub stub52 xhciEvtFlag
                idtSetEntry 52 stub52""",
"""                let stub52 = kAdd (kptrOf (int64 isrStubPage)) 512
                // flag + wake (a proc in sync (WaitFlag xhciEvtFlag) blocks
                // instead of polling) + EOI: the shared path, proc.fs isrWake
                let _ = isrEmitWakeStub (kRaw stub52) (kRaw xhciEvtFlag)
                idtSetEntry 52 (kRaw stub52)""")
r("""    // Start controller
    ptrWrite32 op 0x05""", """    // Start controller
    mmioWr32 op 0 0x05""")

# ---------------------------------------------------------------- control transfer
r("""let xhciControlXfer (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: int) (dataDir: int) =""",
"""let xhciControlXferD (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: DmaAddr) (dataDir: int) =""")
r("""        let dataLo = dataBuf &&& 0xFFFFFFFF
        let dataHi = (dataBuf >>> 32) &&& 0xFFFFFFFF""",
"""        let dataLo = dmaLo32 dataBuf
        let dataHi = dmaHi32 dataBuf""")
r("""    xWaitEp <- dci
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
""",
"""    xWaitEp <- dci
    xhciWaitEvent TRB_TRANSFER_EVENT

// W-compat (raw-int data buffer address)
let xhciControlXfer (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: int) (dataDir: int) =
    xhciControlXferD slot bmReqType bRequest wValue wIndex wLength (dmaOfKva (kptrOf (int64 dataBuf))) dataDir

// --- USB standard requests ---
let usbGetDescriptorK (slot: int) (descType: int) (descIdx: int) (buf: KPtr) (len: int) =
    xhciControlXferD slot 0x80 6 ((descType <<< 8) ||| descIdx) 0 len (dmaOfKva buf) 1

// W-compat (raw-int buffer address)
let usbGetDescriptor (slot: int) (descType: int) (descIdx: int) (buf: int) (len: int) =
    usbGetDescriptorK slot descType descIdx (kptrOf (int64 buf)) len

let usbSetConfig (slot: int) (configVal: int) =
    xhciControlXferD slot 0x00 9 configVal 0 0 xNoDma 0

let usbSetProtocol (slot: int) (ifNum: int) (proto: int) =
    xhciControlXferD slot 0x21 0x0B proto ifNum 0 xNoDma 0

let usbSetIdle (slot: int) (ifNum: int) =
    xhciControlXferD slot 0x21 0x0A 0 ifNum 0 xNoDma 0
""")

# ---------------------------------------------------------------- address device
r("""    xhciSlotPort.[slot] <- port
    xhciSlotSpeed.[slot] <- spd

    let outCtx = pageAlloc ()
    memzero outCtx 4096
    xhciOutCtx.[slot] <- outCtx
    ptrWrite64 (xhciDcbaap + slot * 8) outCtx

    let inCtx = pageAlloc ()
    memzero inCtx 4096
    xhciInCtx.[slot] <- inCtx

    let ep0Ring = xhciAllocTrRing slot 1
    if ep0Ring = 0 then""",
"""    xhciSlotPortSet slot port
    xhciSlotSpeedSet slot spd

    let outCtx = pageAllocK ()
    kZero outCtx 4096
    xhciOutCtxSet slot outCtx
    kWr64 xhciDcbaap (slot * 8) (dmaRaw (dmaOfKva outCtx))

    let inCtx = pageAllocK ()
    kZero inCtx 4096
    xhciInCtxSet slot inCtx

    let ep0Ring = xhciAllocTrRing slot 1
    if int64 ep0Ring = 0L then""")
r("""    xhciInputCtrlCtx inCtx 0x03 0
    xhciWriteSlotCtx inCtx spd 0 1 port
    xhciWriteEpCtx inCtx 1 EP_CONTROL maxPkt 0 0 ep0Ring 1

    let inCtxLo = inCtx &&& 0xFFFFFFFF
    let inCtxHi = (inCtx >>> 32) &&& 0xFFFFFFFF
    let addrCc""",
"""    xhciInputCtrlCtxK inCtx 0x03 0
    xhciWriteSlotCtxK inCtx spd 0 1 port
    xhciWriteEpCtx inCtx 1 EP_CONTROL maxPkt 0 0 (dmaOfKva ep0Ring) 1

    let icd = dmaOfKva inCtx
    let inCtxLo = dmaLo32 icd
    let inCtxHi = dmaHi32 icd
    let addrCc""")
r("""let xhciConfigureEndpoints (slot: int) (numEps: int) (epDcis: int) (epTypes: int) (epMaxPkts: int) (epIntervals: int) =
    let inCtx = xhciInCtx.[slot]
    memzero inCtx 4096
    let spd = xhciSlotSpeed.[slot]
    let port = xhciSlotPort.[slot]
""",
"""let xhciConfigureEndpoints (slot: int) (numEps: int) (epDcis: KPtr) (epTypes: KPtr) (epMaxPkts: KPtr) (epIntervals: KPtr) =
    let inCtx = xhciInCtxOf slot
    kZero inCtx 4096
    let spd = xhciSlotSpeedOf slot
    let port = xhciSlotPortOf slot
""")
r("""        let dci = ptrRead32 (epDcis + ei * 8)
        addFlags <- addFlags ||| (1 <<< dci)""",
"""        let dci = kRd32 epDcis (ei * 8)
        addFlags <- addFlags ||| (1 <<< dci)""")
r("""    xhciInputCtrlCtx inCtx addFlags 0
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
    xhciCommand inCtxLo""",
"""    xhciInputCtrlCtxK inCtx addFlags 0
    xhciWriteSlotCtxK inCtx spd 0 maxDci port

    let ep0Ring = xhciTrRing (slot * 32 + 1)
    let ep0MaxPkt = xhciEp0MaxPacket spd
    xhciWriteEpCtx inCtx 1 EP_CONTROL ep0MaxPkt 0 0 (dmaOfKva ep0Ring) 1

    ei <- 0
    while ei < numEps do
        let dci = kRd32 epDcis (ei * 8)
        let epTy = kRd32 epTypes (ei * 8)
        let maxPkt = kRd32 epMaxPkts (ei * 8)
        let intv = kRd32 epIntervals (ei * 8)
        let trRing = xhciAllocTrRing slot dci
        xhciWriteEpCtx inCtx dci epTy maxPkt 0 intv (dmaOfKva trRing) 1
        ei <- ei + 1

    let icd = dmaOfKva inCtx
    let inCtxLo = dmaLo32 icd
    let inCtxHi = dmaHi32 icd
    xhciCommand inCtxLo""")
r("""let usbSlotHid (slot: int) (kind: int) (dci: int) (buf: int) (ifNum: int) =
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
""",
"""let usbSlotHid (slot: int) (kind: int) (dci: int) (buf: KPtr) (ifNum: int) =
    usbKind.[slot] <- kind
    usbIntDciSet slot dci
    usbHidBufSet slot buf
    usbHidIfSet slot ifNum
    usbHidArmedSet slot 0

let usbSlotMsc (slot: int) (dIn: int) (dOut: int) (page: KPtr) =
    usbKind.[slot] <- USB_KIND_MSC
    usbMscInSet slot dIn
    usbMscOutSet slot dOut
    usbMscPageSet slot page
    usbMscReady.[slot] <- 0
    if usbMscReqOf slot = 0 then usbMscReqSet slot (ringCreate 64)
    if usbMscReq2Of slot = 0 then usbMscReq2Set slot (ringCreate 64)
""")

# ---------------------------------------------------------------- W's lines (index syntax -> accessors only)
r("""    let spd = xhciSlotSpeed.[slot]
    let mutable n = 0
    let mutable curIf = -1""",
"""    let spd = xhciSlotSpeedOf slot
    let mutable n = 0
    let mutable curIf = -1""")
r("""    if xhciTrBase.[idx] <> 0 then
        pageFree xhciTrBase.[idx]
        xhciTrBase.[idx] <- 0
    xhciTrSz.[idx] <- 0""",
"""    if xhciTrBaseRaw idx <> 0 then
        pageFree (xhciTrBaseRaw idx)
        xhciTrBaseSetRaw idx 0
    xhciTrSz.[idx] <- 0""")
r("""    let inCtx = xhciInCtx.[slot]
    memzero inCtx 4096
    let mutable drop = 0""",
"""    let inCtx = xhciInCtxRaw slot
    memzero inCtx 4096
    let mutable drop = 0""")
r("""    xhciWriteSlotCtx inCtx xhciSlotSpeed.[slot] 0 maxDci xhciSlotPort.[slot]""",
"""    xhciWriteSlotCtx inCtx (xhciSlotSpeedOf slot) 0 maxDci (xhciSlotPortOf slot)""")
r("""                if xhciTrBase.[idx] <> 0 then pageFree xhciTrBase.[idx]
                xhciTrBase.[idx] <- usbClsNewRing.[dci]
                xhciTrIdx.[idx] <- 0
                xhciTrCycle.[idx] <- 1""",
"""                if xhciTrBaseRaw idx <> 0 then pageFree (xhciTrBaseRaw idx)
                xhciTrBaseSetRaw idx usbClsNewRing.[dci]
                xhciTrIdxSet idx 0
                xhciTrCycleSet idx 1""")
# usbClsResetEp + usbClsStop (2 occurrences each)
r("""    let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
    let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    usbClsEpHalt.[idx] <- 0""",
"""    let deq = xhciTrBaseRaw idx + xhciTrIdxAt idx * 16
    let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycleAt idx) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    usbClsEpHalt.[idx] <- 0""")
r("""        let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
        let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
        let e = usbCeFind idx""",
"""        let deq = xhciTrBaseRaw idx + xhciTrIdxAt idx * 16
        let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycleAt idx) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
        let e = usbCeFind idx""")
r("""    if usbClsEpTy.[idx] = 0 || xhciTrBase.[idx] = 0 then 0""",
"""    if usbClsEpTy.[idx] = 0 || xhciTrBaseRaw idx = 0 then 0""")
r("""    if usbClsEpTy.[idx] = 0 || xhciTrBase.[idx] = 0 then usbClsDone m USB_EBADREQ""",
"""    if usbClsEpTy.[idx] = 0 || xhciTrBaseRaw idx = 0 then usbClsDone m USB_EBADREQ""")
r("""        ptrWrite64 (p + 16) xhciSlotSpeed.[slot]""", """        ptrWrite64 (p + 16) (xhciSlotSpeedOf slot)""")
r("""        ptrWrite64 (p + 48) xhciSlotPort.[slot]""", """        ptrWrite64 (p + 48) (xhciSlotPortOf slot)""")

# ---------------------------------------------------------------- enumerate device
r("""let mutable xhciDescBuf = 0

let xhciEnumerateDevice (slot: int) =
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096

    if xhciDescBuf = 0 then 0
    else

    let buf = xhciDescBuf
    memzero buf 4096

    let devCc = usbGetDescriptor slot USB_DESC_DEVICE 0 buf 18""",
"""let mutable xhciDescBuf = kptrNull

let xhciEnumerateDevice (slot: int) =
    if int64 xhciDescBuf = 0L then
        xhciDescBuf <- pageAllocK ()
        if int64 xhciDescBuf <> 0L then kZero xhciDescBuf 4096

    if int64 xhciDescBuf = 0L then 0
    else

    let buf = xhciDescBuf
    kZero buf 4096

    let devCc = usbGetDescriptorK slot USB_DESC_DEVICE 0 buf 18""")
r("""    let devClass = ptrRead8 (buf + 4)
    let numConfigs = ptrRead8 (buf + 17)""",
"""    let devClass = kRd8 buf 4
    let numConfigs = kRd8 buf 17""")
r("""    memzero buf 4096
    let cfgCc = usbGetDescriptor slot USB_DESC_CONFIG 0 buf 9
    if cfgCc <> CC_SUCCESS && cfgCc <> CC_SHORT_PACKET then 0
    else
    let totalLen = ptrRead8 (buf + 2) ||| (ptrRead8 (buf + 3) <<< 8)
    let configVal = ptrRead8 (buf + 5)
    let fetchLen = if totalLen > 512 then 512 else totalLen

    memzero buf 4096
    let cfgCc2 = usbGetDescriptor slot USB_DESC_CONFIG 0 buf fetchLen""",
"""    kZero buf 4096
    let cfgCc = usbGetDescriptorK slot USB_DESC_CONFIG 0 buf 9
    if cfgCc <> CC_SUCCESS && cfgCc <> CC_SHORT_PACKET then 0
    else
    let totalLen = kRd8 buf 2 ||| (kRd8 buf 3 <<< 8)
    let configVal = kRd8 buf 5
    let fetchLen = if totalLen > 512 then 512 else totalLen

    kZero buf 4096
    let cfgCc2 = usbGetDescriptorK slot USB_DESC_CONFIG 0 buf fetchLen""")
r("""    let epDcis = xhciDescBuf + 2048
    let epTypes = xhciDescBuf + 2048 + 128
    let epMaxPkts = xhciDescBuf + 2048 + 256
    let epIntervals = xhciDescBuf + 2048 + 384""",
"""    let epDcis = kAdd xhciDescBuf 2048
    let epTypes = kAdd xhciDescBuf (2048 + 128)
    let epMaxPkts = kAdd xhciDescBuf (2048 + 256)
    let epIntervals = kAdd xhciDescBuf (2048 + 384)""")
r("""        let dLen = ptrRead8 (buf + pos)
        let dType = ptrRead8 (buf + pos + 1)""",
"""        let dLen = kRd8 buf pos
        let dType = kRd8 buf (pos + 1)""")
r("""            ifNum <- ptrRead8 (buf + pos + 2)
            ifClass <- ptrRead8 (buf + pos + 5)
            ifSubClass <- ptrRead8 (buf + pos + 6)
            ifProtocol <- ptrRead8 (buf + pos + 7)""",
"""            ifNum <- kRd8 buf (pos + 2)
            ifClass <- kRd8 buf (pos + 5)
            ifSubClass <- kRd8 buf (pos + 6)
            ifProtocol <- kRd8 buf (pos + 7)""")
r("""            let epAddr = ptrRead8 (buf + pos + 2)
            let epAttr = ptrRead8 (buf + pos + 3)
            let epMaxPkt = ptrRead8 (buf + pos + 4) ||| (ptrRead8 (buf + pos + 5) <<< 8)
            let epInterval = ptrRead8 (buf + pos + 6)""",
"""            let epAddr = kRd8 buf (pos + 2)
            let epAttr = kRd8 buf (pos + 3)
            let epMaxPkt = kRd8 buf (pos + 4) ||| (kRd8 buf (pos + 5) <<< 8)
            let epInterval = kRd8 buf (pos + 6)""")
r("""                    let sp = xhciSlotSpeed.[slot]""", """                    let sp = xhciSlotSpeedOf slot""")
r("""            ptrWrite32 (epDcis + numEps * 8) dci
            ptrWrite32 (epTypes + numEps * 8) epTy
            ptrWrite32 (epMaxPkts + numEps * 8) epMaxPkt
            ptrWrite32 (epIntervals + numEps * 8) intv""",
"""            kWr32 epDcis (numEps * 8) dci
            kWr32 epTypes (numEps * 8) epTy
            kWr32 epMaxPkts (numEps * 8) epMaxPkt
            kWr32 epIntervals (numEps * 8) intv""")
r("""        usbKbdBuf <- pageAlloc ()
        if usbKbdBuf <> 0 then memzero usbKbdBuf 4096""",
"""        usbKbdBuf <- pageAllocK ()
        if int64 usbKbdBuf <> 0L then kZero usbKbdBuf 4096""")
r("""        usbMouseBuf <- pageAlloc ()
        if usbMouseBuf <> 0 then memzero usbMouseBuf 4096""",
"""        usbMouseBuf <- pageAllocK ()
        if int64 usbMouseBuf <> 0L then kZero usbMouseBuf 4096""")
r("""        usbMscBuf <- pageAlloc ()
        if usbMscBuf <> 0 then memzero usbMscBuf 4096""",
"""        usbMscBuf <- pageAllocK ()
        if int64 usbMscBuf <> 0L then kZero usbMscBuf 4096""")

# ---------------------------------------------------------------- ports
r("""let xhciPortsc (port: int) = xhciOpBase + 0x400 + (port - 1) * 16
""",
"""// PORTSC register offset in the operational registers (xhciOpBase)
let xhciPortsc (port: int) = 0x400 + (port - 1) * 16
""")
r("""    let pa = xhciPortsc port
    let portsc = ptrRead32 pa
    if (portsc >>> 1) &&& 1 = 0 then
        ptrWrite32 pa ((xhciPortNeutral portsc) ||| 0x10)
        let mutable rw = 0
        while rw < 1000000 do
            if (ptrRead32 pa >>> 21) &&& 1 = 1 then rw <- 1000000
            else cpuPause ()
            rw <- rw + 1
        ptrWrite32 pa ((xhciPortNeutral (ptrRead32 pa)) ||| (1 <<< 21))""",
"""    let pa = xhciPortsc port
    let portsc = mmioRd32 xhciOpBase pa
    if (portsc >>> 1) &&& 1 = 0 then
        mmioWr32 xhciOpBase pa ((xhciPortNeutral portsc) ||| 0x10)
        let mutable rw = 0
        while rw < 1000000 do
            if (mmioRd32 xhciOpBase pa >>> 21) &&& 1 = 1 then rw <- 1000000
            else cpuPause ()
            rw <- rw + 1
        mmioWr32 xhciOpBase pa ((xhciPortNeutral (mmioRd32 xhciOpBase pa)) ||| (1 <<< 21))""")
r("""    let portsc = ptrRead32 (xhciPortsc port)
    if portsc &&& 1 = 0 then 0""",
"""    let portsc = mmioRd32 xhciOpBase (xhciPortsc port)
    if portsc &&& 1 = 0 then 0""")
r("""        let portsc2 = ptrRead32 (xhciPortsc port)""",
"""        let portsc2 = mmioRd32 xhciOpBase (xhciPortsc port)""")
r("""                usbPortSlot.[port] <- slot
                let _ = xhciEnumerateDevice slot""",
"""                usbPortSlotSet port slot
                let _ = xhciEnumerateDevice slot""")
r("""    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096
    let mutable port = 1""",
"""    if int64 xhciDescBuf = 0L then
        xhciDescBuf <- pageAllocK ()
        if int64 xhciDescBuf <> 0L then kZero xhciDescBuf 4096
    let mutable port = 1""")

# ---------------------------------------------------------------- HID poll/decode
r("""    if usbKbdSlot = 0 || usbKbdDci = 0 || usbKbdBuf = 0 then 0
    else
    let slot = usbKbdSlot
    let dci = usbKbdDci
    let bufLo = usbKbdBuf &&& 0xFFFFFFFF
    let bufHi = (usbKbdBuf >>> 32) &&& 0xFFFFFFFF""",
"""    if usbKbdSlot = 0 || usbKbdDci = 0 || int64 usbKbdBuf = 0L then 0
    else
    let slot = usbKbdSlot
    let dci = usbKbdDci
    let bd = dmaOfKva usbKbdBuf
    let bufLo = dmaLo32 bd
    let bufHi = dmaHi32 bd""")
r("""    if usbKbdBuf = 0 then 0
    else
    let mutable i = 2
    let mutable key = 0
    while i < 8 && key = 0 do
        let k = ptrRead8 (usbKbdBuf + i)""",
"""    if int64 usbKbdBuf = 0L then 0
    else
    let mutable i = 2
    let mutable key = 0
    while i < 8 && key = 0 do
        let k = kRd8 usbKbdBuf i""")
r("""    if usbMouseSlot = 0 || usbMouseDci = 0 || usbMouseBuf = 0 then 0
    else
    let slot = usbMouseSlot
    let dci = usbMouseDci
    let bufLo = usbMouseBuf &&& 0xFFFFFFFF
    let bufHi = (usbMouseBuf >>> 32) &&& 0xFFFFFFFF""",
"""    if usbMouseSlot = 0 || usbMouseDci = 0 || int64 usbMouseBuf = 0L then 0
    else
    let slot = usbMouseSlot
    let dci = usbMouseDci
    let bd = dmaOfKva usbMouseBuf
    let bufLo = dmaLo32 bd
    let bufHi = dmaHi32 bd""")
r("""    if usbMouseBuf = 0 then 0
    else
    let buttons = ptrRead8 usbMouseBuf
    let dx = ptrRead8 (usbMouseBuf + 1)
    let dy = ptrRead8 (usbMouseBuf + 2)""",
"""    if int64 usbMouseBuf = 0L then 0
    else
    let buttons = kRd8 usbMouseBuf 0
    let dx = kRd8 usbMouseBuf 1
    let dy = kRd8 usbMouseBuf 2""")

# ---------------------------------------------------------------- MSC
r("""let xhciQueueBulk (slot: int) (dci: int) (addr: int) (len: int) =
    let mutable a = addr
    let mutable left = len
    while left > 0 do
        let room = 0x10000 - (a &&& 0xFFFF)
        let n = if left < room then left else room
        let last = if n = left then 1 else 0
        let flags = if last = 1 then (1 <<< 5) ||| (1 <<< 2) else (1 <<< 4) ||| (1 <<< 2)
        xhciTrPut slot dci (a &&& 0xFFFFFFFF) ((a >>> 32) &&& 0xFFFFFFFF) n ((TRB_NORMAL <<< 10) ||| flags)
        a <- a + n""",
"""let xhciQueueBulk (slot: int) (dci: int) (addr: DmaAddr) (len: int) =
    let mutable a = dmaRaw addr
    let mutable left = len
    while left > 0 do
        let room = 0x10000 - int (a &&& 0xFFFFL)
        let n = if left < room then left else room
        let last = if n = left then 1 else 0
        let flags = if last = 1 then (1 <<< 5) ||| (1 <<< 2) else (1 <<< 4) ||| (1 <<< 2)
        let d = xDmaOf a
        xhciTrPut slot dci (dmaLo32 d) (dmaHi32 d) n ((TRB_NORMAL <<< 10) ||| flags)
        a <- a + int64 n""")
r("""    let deq = xhciTrBase.[idx] + xhciTrIdx.[idx] * 16
    let _ = xhciCommand ((deq &&& 0xFFFFFFFF) ||| xhciTrCycle.[idx]) ((deq >>> 32) &&& 0xFFFFFFFF) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    let epAddr = (dci / 2) ||| (if dci &&& 1 = 1 then 0x80 else 0)
    let _ = xhciControlXfer slot 0x02 1 0 epAddr 0 0 0""",
"""    let deq = dmaOfKva (kAdd (xhciTrRing idx) (xhciTrIdxAt idx * 16))
    let _ = xhciCommand (dmaLo32 deq ||| xhciTrCycleAt idx) (dmaHi32 deq) 0 TRB_SET_TR_DEQ ((slot <<< 24) ||| (dci <<< 16))
    let epAddr = (dci / 2) ||| (if dci &&& 1 = 1 then 0x80 else 0)
    let _ = xhciControlXferD slot 0x02 1 0 epAddr 0 xNoDma 0""")
r("""let usbMscCommand (slot: int) (lun: int) (cdb: int) (cdbLen: int) (dataDir: int) (dataBuf: int) (dataLen: int) =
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
    xhciQueueBulk slot dciOut cbw 31""",
"""let usbMscCommand (slot: int) (lun: int) (cdb: KPtr) (cdbLen: int) (dataDir: int) (dataBuf: DmaAddr) (dataLen: int) =
    let page = usbMscPageOf slot
    if usbKind.[slot] <> USB_KIND_MSC || int64 page = 0L then -1
    else
    let dciIn = usbMscInOf slot
    let dciOut = usbMscOutOf slot
    let cbw = page
    let csw = kAdd page 64
    kZero cbw 32
    kWr32 cbw 0 CBW_SIG
    kWr32 cbw 4 usbMscTag
    usbMscTag <- usbMscTag + 1
    kWr32 cbw 8 dataLen
    let cbwFlags = if dataDir = 1 then 0x80 else 0x00
    kWr8 cbw 12 cbwFlags
    kWr8 cbw 13 (lun &&& 0xF)
    kWr8 cbw 14 cdbLen
    let mutable ci = 0
    while ci < cdbLen && ci < 16 do
        kWr8 cbw (15 + ci) (kRd8 cdb ci)
        ci <- ci + 1
    xhciQueueBulk slot dciOut (dmaOfKva cbw) 31""")
r("""    memzero csw 16
    xhciQueueBulk slot dciIn csw 13
    let mutable cswCc = xhciBulkWait slot dciIn
    if cswCc = CC_STALL then
        // spec: on a CSW stall, clear it and read the CSW once more
        xhciRecoverEp slot dciIn
        xhciQueueBulk slot dciIn csw 13""",
"""    kZero csw 16
    xhciQueueBulk slot dciIn (dmaOfKva csw) 13
    let mutable cswCc = xhciBulkWait slot dciIn
    if cswCc = CC_STALL then
        // spec: on a CSW stall, clear it and read the CSW once more
        xhciRecoverEp slot dciIn
        xhciQueueBulk slot dciIn (dmaOfKva csw) 13""")
r("""    elif ptrRead32 csw <> CSW_SIG then -1
    else
        let st = ptrRead8 (csw + 12)""",
"""    elif kRd32 csw 0 <> CSW_SIG then -1
    else
        let st = kRd8 csw 12""")
r("""let usbMscSimple (slot: int) (op: int) (len: int) (dataBuf: int) =
    let cdb = usbMscPage.[slot] + 128
    memzero cdb 16
    ptrWrite8 cdb op
    if op = 0x12 || op = 0x03 then ptrWrite8 (cdb + 4) len""",
"""let usbMscSimple (slot: int) (op: int) (len: int) (dataBuf: DmaAddr) =
    let cdb = kAdd (usbMscPageOf slot) 128
    kZero cdb 16
    kWr8 cdb 0 op
    if op = 0x12 || op = 0x03 then kWr8 cdb 4 len""")
r("""let usbMscRw (slot: int) (lun: int) (write: int) (lba: int) (cnt: int) (dataBuf: int) (bytes: int) =
    let cdb = usbMscPage.[slot] + 128
    memzero cdb 16
    let opc = if write = 1 then 0x2A else 0x28
    ptrWrite8 cdb opc
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) ((cnt >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 8) (cnt &&& 0xFF)""",
"""let usbMscRw (slot: int) (lun: int) (write: int) (lba: int) (cnt: int) (dataBuf: DmaAddr) (bytes: int) =
    let cdb = kAdd (usbMscPageOf slot) 128
    kZero cdb 16
    let opc = if write = 1 then 0x2A else 0x28
    kWr8 cdb 0 opc
    kWr8 cdb 2 ((lba >>> 24) &&& 0xFF)
    kWr8 cdb 3 ((lba >>> 16) &&& 0xFF)
    kWr8 cdb 4 ((lba >>> 8) &&& 0xFF)
    kWr8 cdb 5 (lba &&& 0xFF)
    kWr8 cdb 7 ((cnt >>> 8) &&& 0xFF)
    kWr8 cdb 8 (cnt &&& 0xFF)""")
r("""let usbBe32 (a: int) =
    (ptrRead8 a <<< 24) ||| (ptrRead8 (a + 1) <<< 16) ||| (ptrRead8 (a + 2) <<< 8) ||| ptrRead8 (a + 3)""",
"""let usbBe32 (a: KPtr) =
    (kRd8 a 0 <<< 24) ||| (kRd8 a 1 <<< 16) ||| (kRd8 a 2 <<< 8) ||| kRd8 a 3""")
r("""    let page = usbMscPage.[slot]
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
        usbMscBs.[slot] <- usbBe32 (page + 260)""",
"""    let page = usbMscPageOf slot
    let mutable tries = 0
    let mutable ok = 0
    while ok = 0 && tries < 5 do
        if usbMscSimple slot 0x00 0 xNoDma = 0 then ok <- 1
        else
            let _ = usbMscSimple slot 0x03 18 (dmaOfKva (kAdd page 512))   // REQUEST SENSE
            ()
        tries <- tries + 1
    if usbMscSimple slot 0x25 8 (dmaOfKva (kAdd page 256)) = 0 then
        usbMscBlocks.[slot] <- usbBe32 (kAdd page 256) + 1
        usbMscBs.[slot] <- usbBe32 (kAdd page 260)""")

# ---------------------------------------------------------------- 9.3 classifications of per-proc / immutable tables
r("""let usbKbdPrev : int[] = Array.zeroCreate 8
""", """// 9.3: per-proc (the input source proc, inputSrcProc; [<PerProc>] once addr.fs defines it)
let usbKbdPrev : int[] = Array.zeroCreate 8
""")
r("""// scancode set 1 make code -> HID usage
let ps2Set1Hid : int[] = [|""", """// scancode set 1 make code -> HID usage
// 9.3: [<Immutable>] lookup table (attribute not defined in addr.fs yet)
let ps2Set1Hid : int[] = [|""")
r("""// set 1 E0-prefixed make code -> HID usage
let ps2Set1E0Hid : int[] = [|""", """// set 1 E0-prefixed make code -> HID usage
// 9.3: [<Immutable>] lookup table (attribute not defined in addr.fs yet)
let ps2Set1E0Hid : int[] = [|""")
r("""// set 2 code -> set 1 code (the 8042 translation; 0x83 F7 handled apart)
let ps2Set2To1 : int[] = [|""", """// set 2 code -> set 1 code (the 8042 translation; 0x83 F7 handled apart)
// 9.3: [<Immutable>] lookup table (attribute not defined in addr.fs yet)
let ps2Set2To1 : int[] = [|""")
r("""// HID usage -> ASCII, unshifted
let hidAscii : int[] = [|""", """// HID usage -> ASCII, unshifted
// 9.3: [<Immutable>] lookup table (attribute not defined in addr.fs yet)
let hidAscii : int[] = [|""")
r("""// HID usage -> ASCII, shifted
let hidAsciiShift : int[] = [|""", """// HID usage -> ASCII, shifted
// 9.3: [<Immutable>] lookup table (attribute not defined in addr.fs yet)
let hidAsciiShift : int[] = [|""")

# ---------------------------------------------------------------- PS/2
r("""let mutable ps2Ring = 0        // ISR ring: [+0] u32 write count, [+16..+271] bytes""",
"""let mutable ps2Ring = kptrNull // ISR ring: [+0] u32 write count, [+16..+271] bytes""")
r("""let ps2BuildIsr (pg: int) =
    let ring = pg + 2048
    let eoi = lapicBase + 0xB0""",
"""let ps2BuildIsr (pg: KPtr) =
    let ring = kAdd pg 2048
    let eoi = kAdd (kptrOf (int64 lapicBase &&& 0xFFFFFFFFL)) 0xB0""")
r("""        ptrWrite8 (pg + i) code.[i]
        i <- i + 1
    ptrWrite64 (pg + 7) ring
    ptrWrite64 (pg + 31) eoi
    // RAM survives a warm reset: a stale count would replay the last boot's keys
    ptrWrite64 ring 0""",
"""        kWr8 pg i code.[i]
        i <- i + 1
    kWrPtr pg 7 ring
    kWrPtr pg 31 eoi
    // RAM survives a warm reset: a stale count would replay the last boot's keys
    kWr64 ring 0 0L""")
r("""        let pg = pageAllocContiguous 1
        ioapicInit ()
        if pg <> 0 && ioapicBase <> 0 && knob <> 0x70 then
            ps2BuildIsr pg
            idtSetEntry ps2Vector pg""",
"""        let pg = pageAllocContiguousK 1
        ioapicInit ()
        if int64 pg <> 0L && ioapicBase <> 0 && knob <> 0x70 then
            ps2BuildIsr pg
            idtSetEntry ps2Vector (kRaw pg)""")
r("""            let head = ptrRead32 ps2Ring
            while ps2RingTail <> head do
                ps2Byte (ptrRead8 (ps2Ring + 16 + (ps2RingTail &&& 255)))""",
"""            let head = kRd32 ps2Ring 0
            while ps2RingTail <> head do
                ps2Byte (kRd8 ps2Ring (16 + (ps2RingTail &&& 255)))""")

# ---------------------------------------------------------------- console
r("""let conLine : int[] = Array.zeroCreate 80""",
"""// 9.3: per-proc (the console proc, conProc; [<PerProc>] once addr.fs defines it)
let conLine : int[] = Array.zeroCreate 80""")
r("""    let a = objAddr s
    let len = (ptrRead64 a >>> 16) &&& 0xFFFF
    let mutable same = if len = conLen then 1 else 0
    let mutable i = 0
    while same = 1 && i < len do
        if ptrRead8 (a + 16 + i) <> conLine.[i] then same <- 0""",
"""    let a = kptrOfObj s
    let len = int ((kRd64 a 0 >>> 16) &&& 0xFFFFL)
    let mutable same = if len = conLen then 1 else 0
    let mutable i = 0
    while same = 1 && i < len do
        if kRd8 a (16 + i) <> conLine.[i] then same <- 0""")

# ---------------------------------------------------------------- driver process
r("""    let lk = objAddr usbMscLock + 16 + slot * 8
    let mutable ok = 0
    while ok = 0 do
        spinLock lk
        ok <- ringTryWriteWake usbMscReq2.[slot] m
        spinUnlock lk""",
"""    let lk = usbMscLockAt slot
    let mutable ok = 0
    while ok = 0 do
        spinLock (kRaw lk)
        ok <- ringTryWriteWake (usbMscReq2Of slot) m
        spinUnlock (kRaw lk)""")
r("""    let buf = ptrRead64 (p + 32)
    if buf <> 0 then
        ptrWrite64 (p + 32) 0
        bufRelease buf
    ptrWrite64 (p + 48) status
    let _ = ringTryWriteWake (ptrRead64 (p + 40)) m""",
"""    let buf = bufH (ptrRead64 (p + 32))
    if bufRaw buf <> 0 then
        ptrWrite64 (p + 32) 0
        bufRelease (bufRaw buf)
    ptrWrite64 (p + 48) status
    let _ = ringTryWriteWake (ptrRead64 (p + 40)) m""")
r("""    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let bytes = cnt * bs
    if cnt <= 0 || cnt > usbMscMaxBlk slot || bufValid buf = 0 || off < 0 || off + bytes > bufCap buf then
        usbReqReject m USB_EINVAL
    else
        bufRetain buf                       // the device holds a reference while the I/O runs
        let st = usbMscRw slot (ptrRead64 (p + 8) &&& 0xFF) write (ptrRead64 (p + 16)) cnt (bufAddr buf + off) bytes""",
"""    let buf = bufH (ptrRead64 (p + 32))
    let off = ptrRead64 (p + 56)
    let bytes = cnt * bs
    if cnt <= 0 || cnt > usbMscMaxBlk slot || bufValid (bufRaw buf) = 0 || off < 0 || off + bytes > bufCap (bufRaw buf) then
        usbReqReject m USB_EINVAL
    else
        bufRetain (bufRaw buf)              // the device holds a reference while the I/O runs
        let data = dmaOfKva (kAdd (bufAddrK buf) off)
        let st = usbMscRw slot (ptrRead64 (p + 8) &&& 0xFF) write (ptrRead64 (p + 16)) cnt data bytes""")
r("""            usbServeRing usbMscReq.[slot]
            usbServeRing usbMscReq2.[slot]""",
"""            usbServeRing (usbMscReqOf slot)
            usbServeRing (usbMscReq2Of slot)""")
r("""        putx32 usbMscReq.[slot]
        nl ()
        let d = usbMscRegisterHook usbMscReq.[slot] (slot <<< 8)""",
"""        putx32 (usbMscReqOf slot)
        nl ()
        let d = usbMscRegisterHook (usbMscReqOf slot) (slot <<< 8)""")
r("""let usbFreePage (a: int) =
    if a <> 0 then pageFree a

let usbFreeRings (slot: int) =
    let mutable dci = 1
    while dci < 32 do
        let idx = slot * 32 + dci
        usbFreePage xhciTrBase.[idx]
        xhciTrBase.[idx] <- 0""",
"""let usbFreePage (a: KPtr) =
    if int64 a <> 0L then pageFree (kRaw a)

let usbFreeRings (slot: int) =
    let mutable dci = 1
    while dci < 32 do
        let idx = slot * 32 + dci
        usbFreePage (xhciTrRing idx)
        xhciTrRingSet idx kptrNull""")
r("""    usbDrainGoneRing usbMscReq.[slot]
    usbDrainGoneRing usbMscReq2.[slot]""",
"""    usbDrainGoneRing (usbMscReqOf slot)
    usbDrainGoneRing (usbMscReq2Of slot)""")
r("""    usbHidArmed.[slot] <- 0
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
        usbIntDci.[slot] <- 0""",
"""    usbHidArmedSet slot 0
    usbMscReady.[slot] <- 0
    let _ = xhciCommand 0 0 0 TRB_DISABLE_SLOT (slot <<< 24)
    kWr64 xhciDcbaap (slot * 8) 0L
    usbFreeRings slot
    usbFreePage (xhciOutCtxOf slot)
    usbFreePage (xhciInCtxOf slot)
    xhciOutCtxSet slot kptrNull
    xhciInCtxSet slot kptrNull
    if k = USB_KIND_KBD || k = USB_KIND_MOUSE then
        usbHidNotify (10 + k) slot
        usbFreePage (usbHidBufOf slot)
        usbHidBufSet slot kptrNull
        usbIntDciSet slot 0""")
r("""        usbFreePage usbMscPage.[slot]
        usbMscPage.[slot] <- 0""",
"""        usbFreePage (usbMscPageOf slot)
        usbMscPageSet slot kptrNull""")
r("""    let pa = xhciPortsc port
    let v = ptrRead32 pa
    ptrWrite32 pa ((xhciPortNeutral v) ||| (0x7F <<< 17))
    let slot = usbPortSlot.[port]""",
"""    let pa = xhciPortsc port
    let v = mmioRd32 xhciOpBase pa
    mmioWr32 xhciOpBase pa ((xhciPortNeutral v) ||| (0x7F <<< 17))
    let slot = usbPortSlotOf port""")
r("""        usbPortSlot.[port] <- 0
        usbDetachSlot slot
    if ccs = 1 && usbPortSlot.[port] = 0 then""",
"""        usbPortSlotSet port 0
        usbDetachSlot slot
    if ccs = 1 && usbPortSlotOf port = 0 then""")
r("""        if usbPortPending.[port] = 1 then
            usbPortPending.[port] <- 0""",
"""        if usbPortPendingOf port = 1 then
            usbPortPendingSet port 0""")
r("""    let mutable e = if xhciEvtFlag <> 0 then Wrap(WaitFlag xhciEvtFlag, fun _ -> 0) else Never
    let mutable slot = 1
    while slot < 128 do
        if usbKind.[slot] = USB_KIND_MSC && usbMscReq.[slot] <> 0 then
            e <- Choose(Recv usbMscReq.[slot], e)
            e <- Choose(Recv usbMscReq2.[slot], e)""",
"""    let mutable e = if int64 xhciEvtFlag <> 0L then Wrap(WaitFlag (kRaw xhciEvtFlag), fun _ -> 0) else Never
    let mutable slot = 1
    while slot < 128 do
        if usbKind.[slot] = USB_KIND_MSC && usbMscReqOf slot <> 0 then
            e <- Choose(Recv (usbMscReqOf slot), e)
            e <- Choose(Recv (usbMscReq2Of slot), e)""")
r("""    let ms = if xhciEvtFlag <> 0 then 20 else 2
    let v = sync (usbDrvEvent ()) (tscPerUs * 1000 * ms)""",
"""    let ms = if int64 xhciEvtFlag <> 0L then 20 else 2
    let v = syncUs (usbDrvEvent ()) (1000 * ms)""")
r("""    putS "[USB] driver process: msix="
    putd (if xhciEvtFlag <> 0 then 1 else 0)
    nl ()""",
"""    putS "[USB] driver process: msix="
    let msix = if int64 xhciEvtFlag <> 0L then 1 else 0
    putd msix
    nl ()""")
r("""        let pa = xhciPortsc port
        ptrWrite32 pa ((xhciPortNeutral (ptrRead32 pa)) ||| (0x7F <<< 17))
        usbPortPending.[port] <- 0""",
"""        let pa = xhciPortsc port
        mmioWr32 xhciOpBase pa ((xhciPortNeutral (mmioRd32 xhciOpBase pa)) ||| (0x7F <<< 17))
        usbPortPendingSet port 0""")

# ---------------------------------------------------------------- HID client
r("""let usbHidPrev : int[] = Array.zeroCreate 1024     // 8 bytes of last report per slot
let usbMouseBtn : int[] = Array.zeroCreate 128""",
"""// 9.3: per-proc (inputSrcProc; [<PerProc>] once addr.fs defines it)
let usbHidPrev : int[] = Array.zeroCreate 1024     // 8 bytes of last report per slot
let usbMouseBtn : int[] = Array.zeroCreate 128""")
r("""let usbMouseDev : int[] = Array.zeroCreate 128     // input device id + 1""",
"""// 9.3: per-proc (inputSrcProc)
let usbMouseDev : int[] = Array.zeroCreate 128     // input device id + 1""")

# ---------------------------------------------------------------- stress
r("""let usbStressRead (reply: int) (buf: int) (lba: int) =""",
"""let usbStressRead (reply: int) (buf: BufH) (lba: int) =""")
r("""        ptrWrite64 (p + 32) buf
        ptrWrite64 (p + 40) reply
        ptrWrite64 (p + 48) USB_EIO
        ptrWrite64 (p + 56) 0
        usbMscPost slot m""",
"""        ptrWrite64 (p + 32) (bufRaw buf)
        ptrWrite64 (p + 40) reply
        ptrWrite64 (p + 48) USB_EIO
        ptrWrite64 (p + 56) 0
        usbMscPost slot m""")
r("""    let buf = bufAlloc 32768
    while usbMscDefault = 0 do
        yield_ ()
    let t0 = cpuRdtsc ()""",
"""    let buf = bufH (bufAlloc 32768)
    while usbMscDefault = 0 do
        yield_ ()
    let t0 = int64 (cpuRdtsc ())""")
r("""    let us = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0
    putS "[USB-STRESS] done reads="
    putd n
    putS " errors="
    putd errs
    putS " KiB/s="
    putd (if us > 0 then (n * 32 * 1000000) / us else 0)
    nl ()
    bufRelease buf""",
"""    let us = if tscPerUs > 0 then (int64 (cpuRdtsc ()) - t0) / int64 tscPerUs else 0L
    putS "[USB-STRESS] done reads="
    putd n
    putS " errors="
    putd errs
    putS " KiB/s="
    let kibs = if us > 0L then int ((int64 n * 32000000L) / us) else 0
    putd kibs
    nl ()
    bufRelease (bufRaw buf)""")
r("""    if xhciFound = 1 && xhciOpBase <> 0 then""",
"""    if xhciFound = 1 && int64 xhciOpBase <> 0L then""")
r("""    if usbHidRing <> 0 then sync (Recv usbHidRing) (tscPerUs * 10000)
    else sync Never (tscPerUs * 10000)""",
"""    if usbHidRing <> 0 then syncUs (Recv usbHidRing) 10000
    else syncUs Never 10000""")
r("""let mutable conInputRing = 0
let conEv : int[] = Array.zeroCreate 4""",
"""let mutable conInputRing = 0
// 9.3: per-proc (conProc)
let conEv : int[] = Array.zeroCreate 4""")

bad = 0
for old, new, cnt in R:
    c = s.count(old)
    if c != cnt:
        print("COUNT", c, "for:", old[:120].replace("\n", "|"))
        bad += 1
        continue
    s = s.replace(old, new)
open(dst, "w").write(s)
print("replacements", len(R), "bad", bad)
