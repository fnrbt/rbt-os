[<AutoOpen>]
module Xhci

// ============================================================================
// xHCI USB 3.0 Host Controller + USB Keyboard / Mouse / Mass Storage
// ============================================================================

// --- TRB type constants ---
let TRB_NORMAL = 1
let TRB_SETUP = 2
let TRB_DATA = 3
let TRB_STATUS = 4
let private TRB_ISOCH = 5
let TRB_LINK = 6
let TRB_ENABLE_SLOT = 9
let private TRB_DISABLE_SLOT = 10
let TRB_ADDRESS_DEVICE = 11
let TRB_CONFIGURE_EP = 12
let private TRB_EVALUATE_CTX = 13
let private TRB_RESET_EP = 14
let private TRB_STOP_EP = 15
let private TRB_SET_TR_DEQUEUE = 16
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
let private USB_CLASS_HUB = 9
let USB_CLASS_COMM = int UsbCdcNcm.CDC_COMM_CLASS
let USB_SUBCLASS_NCM = int UsbCdcNcm.CDC_SUBCLASS_NCM
let USB_PROTO_NCM = 0
let USB_NET_NONE = 0
let USB_NET_CDC_NCM = 1
let USB_NET_R8152 = 2
let private USB_DESC_HID = 0x21
let private USB_DESC_HID_REPORT = 0x22
let private USB_DESC_HUB = 0x29
let HID_PROTO_KBD = 1
let HID_PROTO_MOUSE = 2
let CBW_SIG = 0x43425355
let CSW_SIG = 0x53425355
let CMD_RING_SIZE = 64
let EVT_RING_SIZE = 256
let TR_RING_SIZE = 64
let private xhciSlotLimit = 64

// --- Struct types ---
[<Struct; RawOverlay>]
type Trb = {
    mutable paramLo: int
    mutable paramHi: int
    mutable status: int
    mutable control: int
}

[<Struct; RawOverlay>]
type ErstEntry = {
    mutable rsBaseLo: int
    mutable rsBaseHi: int
    mutable rsSize: int
    mutable rsvd: int
}

// xHCI Slot Context (32 bytes)
[<Struct; RawOverlay>]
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
[<Struct; RawOverlay>]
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
[<Struct; RawOverlay>]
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
[<Struct; RawOverlay>]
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

// Topology records are private to the controller process.
[<Struct; RawOverlay>]
type private XhciDevice = {
    mutable rootPort: int
    mutable route: int
    mutable parent: int
    mutable port: int
    mutable depth: int
    mutable speed: int
    mutable input: int
    mutable output: int
    mutable hubPorts: int
    mutable hubDci: int
    mutable hubBuffer: int
    mutable hubEvent: int
    mutable failed: int
    mutable hubTrbLo: int
    mutable hubTrbHi: int
}

type UsbClassBinding = { Class: int; Subclass: int; Protocol: int; NoticePort: SendEndpoint }

type UsbClassNotice = {
    Kind: int
    Unit: int
    Speed: int
    Length: int
    Buffer: BufH
    Request: int
    Root: int
    Interface: int
    ClassKey: int
}

let private usbNoticeBytes = 32

let usbClassAlloc () = msgAllocScoped 72
let usbClassSend ring msg = ringTryWriteWake ring (~~~msg)
let usbClassDecode word =
    if word < RING_CLOSED then ~~~word
    elif word < 0 then word
    else 0

// An ATTACH returns a held reference to descriptor bytes at offset zero.
let usbClassNotice (port: RecvEndpoint) word =
    if word <= 0 || bufTakeFrom word (endpointSenderForRecv port) <> 1 then None
    else
        let length = bufLen word - usbNoticeBytes
        let handle = bufH word
        let p = if length >= 0 then bufAtK handle length usbNoticeBytes else kptrNull
        if kIsNull p then
            bufRelease word
            None
        else
            let kind = kRd32 p 0<bytes>
            let notice =
                { Kind = kind; Unit = kRd32 p 4<bytes>; Speed = kRd32 p 8<bytes>; Length = length
                  Buffer = (if kind = 1 then handle else 0<bufh>); Request = kRd32 p 12<bytes>
                  Root = kRd32 p 16<bytes>; Interface = kRd32 p 20<bytes>; ClassKey = kRd32 p 24<bytes> }
            if kind <> 1 then bufRelease word
            Some notice

type UsbMscPort = {
    Commands: SendEndpoint
    Results: RecvEndpoint
    Changes: RecvEndpoint
}

type UsbControlPort = { Commands: SendEndpoint; Results: RecvEndpoint }

// The storage function itself, not only its device: a composite device may bind
// another of its storage interfaces after a reset.
type private UsbMedia =
    { Root: int; Route: int; VidPid: int; ConfigValue: int; MscInterface: int; Serial: int[] }

[<Struct>]
type private UsbPointerField = { Bit: int; Width: int; Min: int; Max: int }

type private UsbTabletReport = { Bytes: int<bytes>; Id: int; Fields: UsbPointerField[] }

// What a report-protocol interface's descriptor describes. A touchscreen also
// carries the length of its transfers (see xhciTouchTransfer).
type private UsbReportLayout =
    | TabletLayout of UsbTabletReport
    | TouchLayout of Touchscreen.Layout * int<bytes>

// One interrupt-IN endpoint and one driver instance per bound interface. A
// touchscreen also has its input device. A gamepad is not HID, but polls the
// same way: its player and generation.
type private UsbHidKind =
    | HidKeyboard of UsbHidHost.Keyboard
    | HidMouse of ActorInstance
    | HidTablet of UsbTabletReport
    | HidTouch of Touchscreen.Device * int
    | HidGamepad of int * int

type private UsbHid = {
    Dci: int
    Kind: UsbHidKind
    Buffer: KPtr
    Bytes: int<bytes>
    // The TRB owned by hardware, or zero.
    mutable Trb: DmaAddr
    mutable Ready: int
    mutable Received: int64<tsc>
    mutable Buttons: int
    // Cleared once, by usbHidRelease, long before the slot is retired.
    mutable Live: bool
    // The endpoint stopped at an error, for usbHidRecover, and how often it has
    // done so since the last report.
    mutable Halted: bool
    mutable Faults: int
}

// An interface this driver can bind, as described by its alternate setting 0:
// 1 keyboard, 2 mouse, 3 mass storage, 4 hub, 5 report-protocol HID.
type private UsbInterface = {
    Function: int
    Number: int
    ReportLength: int
    In: KPtr
    Out: KPtr
}

type private ControllerMode = Running | Suspended | Unavailable

type private Controller = {
    bdf: Bdf
    mutable inventory: KPtr
    bar: MmioBase
    classes: UsbClassBinding[]
    input: SendEndpoint
    gamepads: Gamepad.Lane
    keyboard: int
    mouse: int
    mutable mscRequests: RecvEndpoint
    mscResults: SendEndpoint
    mscChanges: SendEndpoint
    mutable controlRequests: RecvEndpoint
    controlResults: SendEndpoint
    qualifyStale: bool
    mscFrame: int[]
    mutable mscWords: int
    mutable publishedMedia: int
    mutable media: UsbMedia option
    mutable blocks: int64<blk>
    mutable blockSize: int<bytes/blk>
    mutable mode: ControllerMode
    mutable xhciOpBase: MmioBase
    mutable xhciRtBase: MmioBase
    mutable xhciDbBase: MmioBase
    mutable xhciMaxSlots: int
    mutable xhciMaxPorts: int
    mutable xhciCtxSize: int
    mutable xhciCmdRing: DmaBuf
    mutable xhciEvtRing: DmaBuf
    mutable xhciEvtIdx: int
    mutable xhciEvtCycle: int
    mutable xhciEvtErst: DmaBuf
    mutable xhciDcbaap: DmaBuf
    mutable xhciDevices: KPtr
    hubDebounce: KPtr[]
    hubInitPending: bool[]
    mutable xhciTrTab: KPtr
    mutable xEvtParamLo: int
    mutable xEvtParamHi: int
    mutable xEvtStatus: int
    mutable xEvtControl: int
    mutable cmdIndex: int
    mutable cmdPhase: int
    // Per slot: its bound interfaces, in descriptor order.
    hid: UsbHid[][]
    mutable hidPending: bool
    mutable hidQueue: struct (int * int * int64<tsc>)[]
    mutable hidHead: int
    mutable hidTail: int
    mutable hidStamp: int64<tsc>
    mutable hidPressure: int
    mutable hidPeakUs: int
    mutable hidLog: Deadline
    mutable interrupt: Event
    intxRoute: int
    mutable intxWait: IrqWait
    mutable rearm: bool
    mutable watchDirty: bool
    mutable noticeWait: Event
    mutable servicePending: bool
    mutable hidDescBuf: KPtr
    keyHolders: int[]
    buttonHolders: int[]
    mutable mscSlot: int
    mutable mscIn: int
    mutable mscOut: int
    mutable mscInterface: int
    mutable mscTag: int
    mutable mscEpoch: int
    mutable mscGeneration: int
    mutable mscScratch: KPtr
    mutable scratchArray: DmaBuf
    mutable usbCeTable: KPtr
    mutable usbClsState: KPtr
    mutable usbClsNewRing: DmaBuf[]
    mutable usbClsNewIf: int[]
    mutable usbClsIsoAddr: DmaAddr[]
    mutable usbClsIsoLen: int[]
    mutable xhciDescBuf: KPtr
    mutable xhciNextRootScan: Deadline
    mutable rootSettle: struct (Deadline * bool)[]
    mutable rootFailCount: int[]
    netKind: int[]
    netNcm: UsbCdcNcm.NcmState option[]
    netR8152: UsbR8152.R8152State option[]
}

let private controller bdf bar classes input gamepads keyboard mouse mscRequests mscResults mscChanges controlRequests controlResults qualifyStale intxRoute =
    { xhciNextRootScan = deadlineNever
      rootSettle = [||]
      rootFailCount = [||]
      bdf = bdf; bar = bar; classes = classes
      inventory = kptrNull
      input = input; gamepads = Gamepad.lane gamepads; keyboard = keyboard; mouse = mouse
      mscRequests = mscRequests; mscResults = mscResults; mscChanges = mscChanges
      controlRequests = controlRequests; controlResults = controlResults; qualifyStale = qualifyStale
      mscFrame = Array.zeroCreate 8; mscWords = 0; publishedMedia = -1
      media = None; blocks = 0L<blk>; blockSize = 0<bytes/blk>; mode = Running
      xhciOpBase = mmioOf 0L
      xhciRtBase = mmioOf 0L
      xhciDbBase = mmioOf 0L
      xhciMaxSlots = 0
      xhciMaxPorts = 0
      xhciCtxSize = 32
      xhciCmdRing = 0<dmabuf>
      xhciEvtRing = 0<dmabuf>
      xhciEvtIdx = 0
      xhciEvtCycle = 1
      xhciEvtErst = 0<dmabuf>
      xhciDcbaap = 0<dmabuf>
      xhciDevices = kptrNull
      hubDebounce = Array.zeroCreate (xhciSlotLimit + 1)
      hubInitPending = Array.zeroCreate (xhciSlotLimit + 1)
      xhciTrTab = kptrNull
      xEvtParamLo = 0
      xEvtParamHi = 0
      xEvtStatus = 0
      xEvtControl = 0
      cmdIndex = 0
      cmdPhase = 1
      hid = Array.create (xhciSlotLimit + 1) [||]
      hidPending = false
      hidQueue = [||]; hidHead = 0; hidTail = 0; hidStamp = 0L<tsc>
      hidPressure = 0; hidPeakUs = 0; hidLog = deadlineInMs 1000L<ms>
      interrupt = Never; watchDirty = true; servicePending = false
      noticeWait = Never
      intxRoute = intxRoute; intxWait = 0<irqwait>; rearm = false
      hidDescBuf = kptrNull
      keyHolders = Array.zeroCreate 256
      buttonHolders = Array.zeroCreate 5
      mscSlot = 0
      mscIn = 0
      mscOut = 0
      mscInterface = 0
      mscTag = 1
      mscEpoch = 0
      mscGeneration = 0
      mscScratch = kptrNull
      scratchArray = 0<dmabuf>
      usbCeTable = kptrNull
      usbClsState = kptrNull
      usbClsNewRing = Array.zeroCreate 32
      usbClsNewIf = Array.zeroCreate 32
      usbClsIsoAddr = Array.zeroCreate 32
      usbClsIsoLen = Array.zeroCreate 32
      xhciDescBuf = kptrNull
      netKind = Array.zeroCreate (xhciSlotLimit + 1)
      netNcm = Array.create (xhciSlotLimit + 1) None
      netR8152 = Array.create (xhciSlotLimit + 1) None }

// One permanent, non-DMA page per host. Readers only see complete packed
// rows, never descriptor buffers, device serial numbers or owner-heap data.
let mutable private usbHosts = kptrNull

let private publishHost (hc: Controller) =
    let p = pageAllocK ()
    if not (kIsNull p) then
        kZero p pageBytes
        kWr32 p 8<bytes> (int hc.bdf)
        kWr32 p 12<bytes> hc.xhciMaxSlots
        hc.inventory <- p
        let lock = rtAreaGet ()
        rtLock lock
        kWrPtr p 0<bytes> usbHosts
        usbHosts <- p
        rtUnlock lock

let private usbState (hc: Controller) status =
    if not (kIsNull hc.inventory) then kWr32 hc.inventory 16<bytes> status

let private usbRow slot = 24<bytes> + slot * 8<bytes>

let private usbDriver (hc: Controller) slot kind =
    if not (kIsNull hc.inventory) && slot > 0 && slot <= hc.xhciMaxSlots then
        let row = kRd64 hc.inventory (usbRow slot)
        if row <> 0L then
            kWr64 hc.inventory (usbRow slot) ((row &&& 0x00FFFFFFFFFFFFFFL) ||| (int64 kind <<< 56))

let usbInventory visit =
    let mutable host = usbHosts
    while not (kIsNull host) do
        let bdf = kRd32 host 8<bytes> * 1<bdf>
        let state = kRd32 host 16<bytes>
        visit bdf 0 state 0 0 0 0 0
        for slot = 1 to kRd32 host 12<bytes> do
            let row = kRd64 host (usbRow slot)
            if row <> 0L then
                visit bdf slot (int (row >>> 56)) (int row &&& 65535) (int (row >>> 16) &&& 65535)
                    (int (row >>> 32) &&& 255) (int (row >>> 40) &&& 255) (int (row >>> 48) &&& 255)
        host <- kRdPtr host 0<bytes>

let private xhciDevicePtr (hc: Controller) slot = kAdd hc.xhciDevices (slot * 64<bytes>)
let private xhciDevice (hc: Controller) slot = kStruct<XhciDevice> (xhciDevicePtr hc slot)
let private xhciInputBuf (hc: Controller) slot = (xhciDevice hc slot).input * 1<dmabuf>
let private xhciOutputBuf (hc: Controller) slot = (xhciDevice hc slot).output * 1<dmabuf>

// Transfer rings: indexed by slot*32+dci
// Transfer-ring state per (slot * 32 + dci): base, write index, cycle, in a
// controller-owned table (24 bytes per entry).
let private xhciTrTabInit (hc: Controller) () =
    let length = (hc.xhciMaxSlots + 1) * 32 * 24
    let table = pageAllocContiguousK ((length + 4095) / 4096)
    if kIsNull table then failwith "xhci: transfer table allocation failed"
    kZero table (length * 1<bytes>)
    hc.xhciTrTab <- table
let private xhciTrGet (hc: Controller) (idx: int) (k: int) : int = kRd32 hc.xhciTrTab ((idx * 24 + k * 8) * 1<bytes>)
let private xhciTrSet (hc: Controller) (idx: int) (k: int) (v: int) = kWr32 hc.xhciTrTab ((idx * 24 + k * 8) * 1<bytes>) v
let private xhciTrRingSize (hc: Controller) (idx: int) = kRd32 hc.xhciTrTab ((idx * 24 + 4) * 1<bytes>)
let private xhciTrSetRingSize (hc: Controller) (idx: int) (n: int) = kWr32 hc.xhciTrTab ((idx * 24 + 4) * 1<bytes>) n

let private usbCeEndpoints = 32
let private usbCeDepth = 16
let private usbCeStride = 16<bytes> + usbCeDepth * 12<bytes>
let private USB_CLS_RING_SIZE = 256
let private usbCeEventCapacity = 8192
let private usbCeEventStart = 8192<bytes>
let private usbCeIfStart = usbCeEventStart + usbCeEventCapacity * 8<bytes>
let private usbCeAltStart = usbCeIfStart + 128 * 32 * 4<bytes>

let private usbCeInit (hc: Controller) () =
    if kIsNull hc.usbCeTable then
        let t = pageAllocContiguousK 30
        if not (kIsNull t) then
            kZero t (usbCeAltStart + 128 * 256 * 1<bytes>)
            hc.usbCeTable <- t
    not (kIsNull hc.usbCeTable)

let private usbClsStateInit (hc: Controller) () =
    if kIsNull hc.usbClsState then
        let p = pageAllocContiguousK 3
        if kIsNull p then failwith "xhci: class state allocation failed"
        kZero p (3 * 4096 * 1<bytes>)
        hc.usbClsState <- p

let private usbClsGet (hc: Controller) (slot: int) (field: int) =
    kRd32 hc.usbClsState ((256 + slot * 64 + field * 4) * 1<bytes>)

let private usbClsSet (hc: Controller) (slot: int) (field: int) (value: int) =
    kWr32 hc.usbClsState ((256 + slot * 64 + field * 4) * 1<bytes>) value

let private usbClsCfgPtr (hc: Controller) (slot: int) =
    kptrOf (kRd64 hc.usbClsState ((256 + slot * 64 + 32) * 1<bytes>))

let private usbClsCfgPtrSet (hc: Controller) (slot: int) (p: KPtr) =
    kWr64 hc.usbClsState ((256 + slot * 64 + 32) * 1<bytes>) (int64 p)

// The request ring grants references to this process, which releases them
// before returning the original message. ISO requests carry two grants.
let private usbClsDone (m: int) (status: int) =
    let p = msgPayloadK m
    let op = int (kRd64 p 0<bytes>)
    let b = int (kRd64 p 32<bytes>)
    if b <> 0 then
        kWr64 p 32<bytes> 0L
        bufRelease b
    if op = 14 || op = 17 then
        let r = int (kRd64 p 64<bytes>)
        if r <> 0 then
            kWr64 p 64<bytes> 0L
            bufRelease r
    kWr64 p 48<bytes> (int64 status)
    let reply = int (kRd64 p 40<bytes>)
    if reply = 0 || usbClassSend reply m <> 1 then msgRelease m

let private usbClsTake serial (m: int) =
    let p = msgPayloadK m
    let op = int (kRd64 p 0<bytes>)
    let b = int (kRd64 p 32<bytes>)
    let mutable ok = true
    if b <> 0 && bufTakeFrom b serial <> 1 then
        kWr64 p 32<bytes> 0L
        ok <- false
    if op = 14 || op = 17 then
        let r = int (kRd64 p 64<bytes>)
        if r <> 0 && bufTakeFrom r serial <> 1 then
            kWr64 p 64<bytes> 0L
            ok <- false
    ok

let private usbClsMatch (hc: Controller) cls sub proto =
    let mutable best = 0
    let mutable score = -1
    for i = 0 to hc.classes.Length - 1 do
        let b = hc.classes.[i]
        if b.Class = cls && (b.Subclass = -1 || b.Subclass = sub) && (b.Protocol = -1 || b.Protocol = proto) then
            let n = (if b.Subclass >= 0 then 2 else 0) + (if b.Protocol >= 0 then 1 else 0)
            if n > score && endpointReceiverForSend b.NoticePort > 0 then
                best <- i + 1
                score <- n
    best

// --- TRB helpers ---
let trbType (ctrl: int) = (ctrl >>> 10) &&& 0x3F
let trbSlotId (ctrl: int) = (ctrl >>> 24) &&& 0xFF
let trbCompCode (st: int) = (st >>> 24) &&& 0xFF

// Next usable TRB slot before the Link TRB at (size - 1).
// Returns struct (nextIdx, wrapped) where wrapped = true means emit Link TRB at (size - 1) and flip cycle.
let xhciNextTrb (idx: int) (size: int) : struct (int * bool) =
    if size <= 1 || idx < 0 then struct (0, false)
    elif idx + 1 >= size - 1 then struct (0, true)
    else struct (idx + 1, false)

// Next event-ring dequeue slot and expected cycle bit.
let xhciNextEvt (idx: int) (cycle: int) (size: int) : struct (int * int) =
    if size <= 0 || idx < 0 then struct (0, cycle &&& 1)
    elif idx + 1 >= size then struct (0, (cycle &&& 1) ^^^ 1)
    else struct (idx + 1, cycle &&& 1)

// USBSTS fault/disconnect check: HSE (bit 2), HCE (bit 12), or all-ones disconnect.
let xhciStatusFault (status: int) : bool =
    isOnes32 status || (status &&& 0x1004) <> 0

// Root-port PORTSC transition helpers (usbPortConnected=1, usbPortEnabled=2,
// xhciRootConnectionChange=1<<17, xhciRootWarmResetChange=1<<19,
// xhciRootResetChange=1<<21, XSPEED_SUPER=4).
let xhciPortIsLost (status: int) (hasChild: bool) (failed: bool) : bool =
    hasChild && (isOnes32 status || (status &&& 1) = 0 || (status &&& (1 <<< 17)) <> 0 || (status &&& 2) = 0 || failed)

// Reset mode after settle: -1 = skip/disconnected, 0 = none, 1 = port reset (PR), 2 = warm reset (WPR).
let xhciPortResetAction (ps: int) (boot: bool) (forceReset: bool) : int =
    if isOnes32 ps || (ps &&& ((1 <<< 17) ||| 1)) <> 1 then -1
    elif boot || forceReset || (ps &&& 2) = 0 || ((ps >>> 10) &&& 0xF) < 4 then
        if ((ps >>> 10) &&& 0xF) >= 4 then 2 else 1
    else 0

let xhciPortResetPending (ps: int) (resetChange: int) : bool =
    not (isOnes32 ps) && (ps &&& (resetChange ||| 1 ||| (1 <<< 17))) = 1

let xhciPortReady (ps: int) (resetChange: int) : bool =
    if isOnes32 ps then false
    else
        let ready = 2 ||| 1 ||| resetChange
        (ps &&& ((1 <<< 17) ||| ready)) = ready

// Pure bulk/class transfer-splitting helpers (64 KiB boundary and TD Size).
let xhciBoundary64k (addr: int64) : int =
    65536 - int (addr &&& 0xFFFFL)

let xhciBulkTrbCount (addr: int64) (len: int) (zlp: bool) : int =
    if len <= 0 then (if zlp then 1 else 0)
    else
        let room = xhciBoundary64k addr
        let extra =
            if len <= room then 0
            else (len - room - 1) / 65536 + 1
        1 + extra + (if zlp then 1 else 0)

let xhciBulkChunkLen (addr: int64) (remaining: int) : int =
    if remaining <= 0 then 0
    else min remaining (xhciBoundary64k addr)

let xhciTdSize (totalLen: int) (posAfter: int) (maxPacket: int) (last: bool) : int =
    if last || maxPacket <= 0 || totalLen <= 0 then 0
    else
        let packets = (totalLen - 1) / maxPacket + 1
        let donePkts = if posAfter <= 0 then 0 else posAfter / maxPacket
        let rem = packets - donePkts
        if rem <= 0 then 0
        elif rem > 31 then 31
        else rem

// Pure endpoint-state and post-stop action helpers for class endpoint
// stop/reset/dequeue transitions.
// Returns: -1 = controller disconnected, -2 = context state error,
//           0 = ready/no-op, 1 = reset ep + set dequeue,
//           2 = set dequeue, 3 = stop ep.
let xhciEpReadyAction (epState: int) (needsDequeue: bool) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 && needsDequeue then 2
    elif epState = 1 || epState = 3 then 0
    else -2

let xhciEpStopAction (epState: int) (disconnected: bool) : int =
    if disconnected then -1
    elif epState = 2 then 1
    elif epState = 3 then 2
    elif epState = 1 then 3
    else -2

let xhciEpPostStopAction (stopCc: int) (epStateAfter: int) (disconnected: bool) : int =
    if disconnected then -1
    elif stopCc = CC_SUCCESS then 2
    elif epStateAfter = 2 then 1
    elif stopCc = 19 && epStateAfter = 3 then 2
    else 0

// --- Ring management ---
let private xhciCmdPut (hc: Controller) (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    let index = hc.cmdIndex
    let phase = hc.cmdPhase
    let mutable t = kStruct<Trb> (ringSlotK hc.xhciCmdRing 16<bytes> index)
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    dmaWmb ()
    t.control <- phase ||| (ty <<< 10) ||| flags
    let struct (next, wrapped) = xhciNextTrb index CMD_RING_SIZE
    if wrapped then
        let mutable lt = kStruct<Trb> (ringSlotK hc.xhciCmdRing 16<bytes> (CMD_RING_SIZE - 1))
        lt.paramLo <- dmaLo32 (dmaBufDma hc.xhciCmdRing)
        lt.paramHi <- dmaHi32 (dmaBufDma hc.xhciCmdRing)
        lt.status <- 0
        dmaWmb ()
        lt.control <- phase ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        hc.cmdPhase <- (phase ^^^ 1)
        hc.cmdIndex <- 0
    else hc.cmdIndex <- next
    dmaWmb ()
    regWr32 hc.xhciDbBase 0<regoff> 0
    ringSlotDma hc.xhciCmdRing 16<bytes> index

let private xhciAllocTrRing (hc: Controller) (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    let ring = dmaPagesTry 1<pages>
    if dmaBufValid ring then
        xhciTrSet hc idx 0 (int ring)
        xhciTrSetRingSize hc idx TR_RING_SIZE
        xhciTrSet hc idx 1 0
        xhciTrSet hc idx 2 1
        ring
    else 0<dmabuf>

let private xhciFreeTrRing (hc: Controller) (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    let ring = xhciTrGet hc idx 0 * 1<dmabuf>
    if dmaBufValid ring then dmaFree ring
    xhciTrSet hc idx 0 0
    xhciTrSetRingSize hc idx 0
    xhciTrSet hc idx 1 0
    xhciTrSet hc idx 2 0

let private xhciTrPutOwned (hc: Controller) (slot: int) (dci: int) (plo: int) (phi: int) (st: int) (ctrl: int) (owned: bool) =
    let idx = slot * 32 + dci
    let ring = xhciTrGet hc idx 0 * 1<dmabuf>
    let wi = xhciTrGet hc idx 1
    let cyc = xhciTrGet hc idx 2
    let mutable t = kStruct<Trb> (ringSlotK ring 16<bytes> wi)
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    // Write control last — cycle bit ownership transfer
    dmaWmb ()
    t.control <- (ctrl &&& ~~~1) ||| (if owned then cyc else cyc ^^^ 1)
    let ringSize = xhciTrRingSize hc idx
    let struct (nextWi, wrapped) = xhciNextTrb wi ringSize
    if wrapped then
        let mutable lt = kStruct<Trb> (ringSlotK ring 16<bytes> (ringSize - 1))
        lt.paramLo <- dmaLo32 (dmaBufDma ring)
        lt.paramHi <- dmaHi32 (dmaBufDma ring)
        lt.status <- 0
        dmaWmb ()
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1) ||| (ctrl &&& 0x10)
        xhciTrSet hc idx 2 (cyc ^^^ 1)
        xhciTrSet hc idx 1 0
    else
        xhciTrSet hc idx 1 nextWi

let private xhciTrPut (hc: Controller) (slot: int) (dci: int) (plo: int) (phi: int) (st: int) (ctrl: int) =
    xhciTrPutOwned hc slot dci plo phi st ctrl true

// xHCI 1.2 §5.6: Doorbell 0 targets 0 (command ring); slots 1..maxSlots target DCI 1..31.
let xhciDoorbellValid (slot: int) (dci: int) (maxSlots: int) : bool =
    if maxSlots <= 0 || maxSlots > 255 then false
    elif slot = 0 then dci = 0
    else slot > 0 && slot <= maxSlots && dci >= 1 && dci <= 31

let private xhciRingDoorbell (hc: Controller) (slot: int) (dci: int) =
    if xhciDoorbellValid slot dci hc.xhciMaxSlots then
        dmaWmb ()
        regWr32 hc.xhciDbBase ((slot * 4) * 1<regoff>) dci

let private xhciPollEvent (hc: Controller) () =
    let entry = ringSlotK hc.xhciEvtRing 16<bytes> hc.xhciEvtIdx
    let ctrl = kRd32 entry 12<bytes>
    if (ctrl &&& 1) = hc.xhciEvtCycle then
        dmaRmb ()
        hc.xEvtParamLo <- kRd32 entry 0<bytes>
        hc.xEvtParamHi <- kRd32 entry 4<bytes>
        hc.xEvtStatus <- kRd32 entry 8<bytes>
        hc.xEvtControl <- ctrl
        1
    else 0

let private xhciAckEvent (hc: Controller) () =
    let struct (nextIdx, nextCycle) = xhciNextEvt hc.xhciEvtIdx hc.xhciEvtCycle EVT_RING_SIZE
    hc.xhciEvtIdx <- nextIdx
    hc.xhciEvtCycle <- nextCycle
    let erdp = ringSlotDma hc.xhciEvtRing 16<bytes> hc.xhciEvtIdx
    // xHCI 1.2 §4.17.2 / §5.5.2.3.3: advance ERDP|EHB atomically (64-bit write so
    // >4 GiB addresses never tear) BEFORE clearing USBSTS.EINT and IMAN.IP.
    regWr64 hc.xhciRtBase 0x38<regoff> (dmaRaw erdp ||| 8L)
    regWr32 hc.xhciOpBase 4<regoff> 8
    if hc.intxWait <> 0<irqwait> then regWr32 hc.xhciRtBase 0x20<regoff> 3

// The owner never waits on its input consumer: it may itself be waiting on
// this controller's disk. On pressure, finish staging just this report and
// leave subsequent reports in their single DMA buffers until the FIFO drains.
// The only other possible output is teardown: one release and SYN per held
// usage/button, regardless of the number of keyboards or mice holding it,
// one relative-axes attachment record (see usbRelativePost), and one cancel per
// touchscreen contact. No report is delivered until the queue is empty, so a
// contact can't be cancelled, replaced and cancelled again behind it. At most
// xhciSlotLimit touchscreens are bound (see usbTouchDevice).
let private usbHidPost (hc: Controller) kind dev code value =
    if hc.input <> inputNoSend then
        let header = inputHeader kind dev code
        if hc.hidTail <> 0 || inputTrySendAt hc.input header value hc.hidStamp = 0 then
            if hc.hidTail = 0 then
                hc.hidPressure <- hc.hidPressure + 1
                if hc.hidQueue.Length = 0 then
                    // 8 modifiers, 6 old + 6 new keys, each followed by SYN;
                    // one more for the attachment record. Then one touch
                    // report, and every contact of every screen cancelled.
                    let touch = Touchscreen.maxContacts * (2 + xhciSlotLimit)
                    hc.hidQueue <- Array.zeroCreate (2 * (20 + hc.keyHolders.Length + hc.buttonHolders.Length) + 1 + touch)
            hc.hidQueue.[hc.hidTail] <- struct (header, value, hc.hidStamp)
            hc.hidTail <- hc.hidTail + 1

// The composition layer assigns one logical keyboard and pointer to this
// controller. Only the first press and last release change that logical state.
let private usbHidEdge (holders: int[]) code pressed =
    let before = holders.[code]
    let after = if pressed = 1 then before + 1 else before - 1
    holders.[code] <- after
    before = 0 || after = 0

let private usbKeyboardPost (hc: Controller) usage pressed =
    if usbHidEdge hc.keyHolders usage pressed then
        usbHidPost hc INPUT_KEY hc.keyboard usage pressed
        usbHidPost hc INPUT_SYN hc.keyboard 0 0

let private usbPointerFinish (hc: Controller) (hid: UsbHid) btn wheel moved =
    let mutable sync = moved || wheel <> 0
    if wheel <> 0 then usbHidPost hc INPUT_REL hc.mouse 8 wheel
    for b = 0 to 4 do
        let now = (btn >>> b) &&& 1
        if now <> ((hid.Buttons >>> b) &&& 1) && usbHidEdge hc.buttonHolders b now then
            usbHidPost hc INPUT_BTN hc.mouse b now
            sync <- true
    if sync then usbHidPost hc INPUT_SYN hc.mouse 0 0
    hid.Buttons <- btn

let private usbMouseReportToInput (hc: Controller) (hid: UsbHid) instance length =
    match UsbHidHost.reportMouse instance hid.Buffer length with
    | None -> ()
    | Some word ->
        let sx = UsbHidWire.delta word 8
        let sy = UsbHidWire.delta word 24
        if sx <> 0 then usbHidPost hc INPUT_REL hc.mouse 0 sx
        if sy <> 0 then usbHidPost hc INPUT_REL hc.mouse 1 sy
        usbPointerFinish hc hid (int word &&& 31) (UsbHidWire.delta word 40) (sx <> 0 || sy <> 0)

let private usbPointerValue rep (f: UsbPointerField) =
    if f.Width = 0 then 0
    else
        let off = (f.Bit / 8) * 1<bytes>
        let shift = f.Bit &&& 7
        let mutable raw = kRd8 rep off
        if shift + f.Width > 8 then raw <- raw ||| (kRd8 rep (off + 1<bytes>) <<< 8)
        if shift + f.Width > 16 then raw <- raw ||| (kRd8 rep (off + 2<bytes>) <<< 16)
        let value = (raw >>> shift) &&& ((1 <<< f.Width) - 1)
        if f.Min < 0 && value >= (1 <<< (f.Width - 1)) then value - (1 <<< f.Width) else value

let private usbTabletReportToInput (hc: Controller) hid (layout: UsbTabletReport) rep length =
    if length = int layout.Bytes && (layout.Id = 0 || kRd8 rep 0<bytes> = layout.Id) then
        for axis = ABS_X to ABS_Y do
            let f = layout.Fields.[axis]
            let value = max f.Min (min f.Max (usbPointerValue rep f))
            let scaled = int (32767L * int64 (value - f.Min) / int64 (f.Max - f.Min))
            usbHidPost hc INPUT_ABS hc.mouse axis scaled
        let mutable buttons = 0
        for i = 0 to 4 do
            if usbPointerValue rep layout.Fields.[i + 3] <> 0 then buttons <- buttons ||| (1 <<< i)
        usbPointerFinish hc hid buttons (usbPointerValue rep layout.Fields.[2]) true

// One report is owned by hardware until completion. Re-arm only once the
// old report is consumed (which may be after another waiter drains the event).
let private xhciHidArm (hc: Controller) slot (hid: UsbHid) =
    let key = slot * 32 + hid.Dci
    let ring = xhciTrGet hc key 0 * 1<dmabuf>
    if dmaBufValid ring then
        let address = dmaOfKva hid.Buffer
        let control = (TRB_NORMAL <<< 10) ||| (1 <<< 5) ||| (1 <<< 2)
        hid.Trb <- ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
        xhciTrPut hc slot hid.Dci (dmaLo32 address) (dmaHi32 address) (int hid.Bytes) control
        xhciRingDoorbell hc slot hid.Dci

let private xhciAtOrBelow (hc: Controller) slot candidate =
    let mutable ancestor = candidate
    while ancestor <> 0 && ancestor <> slot do
        ancestor <- (xhciDevice hc ancestor).parent
    ancestor = slot

// Let go of everything one interface holds, once. It delivers nothing more, not
// even a report already waiting here. The binding itself outlives this until the
// slot is retired: hardware may still own its buffer, and its input device must
// not be reused before the cancels posted here.
let private usbHidRelease (hc: Controller) (hid: UsbHid) =
    if hid.Live then
        hid.Live <- false
        hid.Ready <- 0
        hc.hidStamp <- cycles ()
        match hid.Kind with
        | HidKeyboard keyboard -> UsbHidHost.closeKeyboard keyboard
        | HidMouse instance ->
            usbPointerFinish hc hid 0 0 false
            rtActorClose instance
        | HidTablet _ -> usbPointerFinish hc hid 0 0 false
        | HidTouch (device, _) -> Touchscreen.reset device
        | HidGamepad (player, generation) -> Gamepad.detach hc.gamepads player generation

let private usbHidReleaseSlot (hc: Controller) slot =
    let hids = hc.hid.[slot]
    for i = 0 to hids.Length - 1 do usbHidRelease hc hids.[i]

// The consumer must not keep a key, button, pad or contact that stopped
// delivering, even while its slot is pinned: release all at or below this slot.
let private xhciDetachControls (hc: Controller) slot =
    for candidate = 1 to hc.xhciMaxSlots do
        if hc.hid.[candidate].Length > 0 && xhciAtOrBelow hc slot candidate then usbHidReleaseSlot hc candidate

// The same for an endpoint which stopped at an error but may yet recover: its
// driver stays open. Hardware does not own the buffer of a halted endpoint.
let private usbHidLetGo (hc: Controller) (hid: UsbHid) =
    match hid.Kind with
    | HidKeyboard keyboard ->
        kZero hid.Buffer 8<bytes>
        UsbHidHost.reportKeyboard keyboard hid.Buffer
    | HidMouse _ | HidTablet _ -> usbPointerFinish hc hid 0 0 false
    | HidTouch (device, _) -> Touchscreen.reset device
    | HidGamepad _ -> ()

// No nested event-ring reads, commands, class calls or topology changes here.
// The synchronous waiter still owns its matching event and the xEvt* snapshot.
let private xhciDeliver (hc: Controller) slot (hid: UsbHid) =
    let length = hid.Ready - 1
    hid.Ready <- 0
    let mutable ancestor = slot
    while ancestor <> 0 && (xhciDevice hc ancestor).failed = 0 do
        ancestor <- (xhciDevice hc ancestor).parent
    let root = (xhciDevice hc slot).rootPort
    let portReg = (0x400 + (root - 1) * 16) * 1<regoff>
    if ancestor = 0 && not (xhciStatusFault (regRd32 hc.xhciOpBase 4<regoff>)) &&
       not (xhciPortIsLost (regRd32 hc.xhciOpBase portReg) true false) then
        hc.hidStamp <- hid.Received
        if hid.Halted then
            // The owner loop restarts the endpoint.
            usbHidLetGo hc hid
            hc.servicePending <- true
        else
            hid.Faults <- 0
            match hid.Kind with
            | HidKeyboard keyboard ->
                if length = 8 then UsbHidHost.reportKeyboard keyboard hid.Buffer
            | HidMouse instance ->
                if length >= 3 then usbMouseReportToInput hc hid instance length
            | HidTablet report -> usbTabletReportToInput hc hid report hid.Buffer length
            | HidTouch (device, _) -> Touchscreen.report device length (int64 (nowMs ())) |> ignore
            | HidGamepad (player, generation) -> Gamepad.report hc.gamepads player generation hid.Buffer length
            xhciHidArm hc slot hid
        let elapsed = cyclesToNs (cycles () - hid.Received)
        hc.hidPeakUs <- max hc.hidPeakUs (int (elapsed / 1000L<ns>))
    else xhciDetachControls hc slot

let private xhciFlushInput (hc: Controller) =
    let struct (_, _, oldest) = hc.hidQueue.[hc.hidHead]
    let lag = cyclesToNs (cycles () - oldest)
    hc.hidPeakUs <- max hc.hidPeakUs (int (lag / 1000L<ns>))
    let mutable full = false
    while hc.hidHead < hc.hidTail && not full do
        let struct (header, value, stamp) = hc.hidQueue.[hc.hidHead]
        if inputTrySendAt hc.input header value stamp = 0 then full <- true
        else hc.hidHead <- hc.hidHead + 1
    if not full then
        hc.hidHead <- 0
        hc.hidTail <- 0

let private xhciRetryInput (hc: Controller) =
    Gamepad.flush hc.gamepads
    if hc.hidTail <> 0 then xhciFlushInput hc
    // Only on pressure. Preserve completion order across endpoints and
    // avoid starving higher slot numbers if we fill the channel again.
    while hc.hidPending && hc.hidTail = 0 do
        let mutable first = 0
        let mutable index = 0
        let mutable oldest = 0L<tsc>
        for slot = 1 to hc.xhciMaxSlots do
            let hids = hc.hid.[slot]
            for i = 0 to hids.Length - 1 do
                let hid = hids.[i]
                if hid.Ready > 0 && (first = 0 || hid.Received < oldest) then
                    first <- slot
                    index <- i
                    oldest <- hid.Received
        if first <> 0 then xhciDeliver hc first hc.hid.[first].[index]
        else hc.hidPending <- false

// A failed endpoint need not cause a port-change interrupt. Dispatch its
// parent once, even when the failure occurred during a nested command.
let private xhciFailSlot (hc: Controller) (slot: int) =
    if slot > 0 && slot < 128 && not (kIsNull hc.xhciDevices) then
        let mutable dev = xhciDevice hc slot
        if dev.failed = 0 then
            dev.failed <- 1
            xhciDetachControls hc slot
            usbDriver hc slot 10
            if not (kIsNull hc.inventory) then
                let failures = kRd32 hc.inventory 20<bytes> + 1
                kWr32 hc.inventory 20<bytes> failures
                if failures &&& (failures - 1) = 0 then
                    putS "[XHCI] slot failed slot="; putd slot
                    putS " port="; putd dev.rootPort
                    putS " failures="; putd failures; nl ()
            hc.watchDirty <- true
            if dev.parent = 0 then hc.xhciNextRootScan <- deadlineInUs 0L<us>
            else hc.servicePending <- true

// Index of the interface whose outstanding TRB just completed, or -1. An event
// for a TRB which is no longer outstanding belongs to nobody.
let private usbHidOwner (hc: Controller) (hids: UsbHid[]) dci =
    let mutable found = -1
    for i = 0 to hids.Length - 1 do
        let hid = hids.[i]
        if dci = hid.Dci && dmaRaw hid.Trb <> 0L &&
           hc.xEvtParamLo = dmaLo32 hid.Trb && hc.xEvtParamHi = dmaHi32 hid.Trb then found <- i
    found

// Babble, transaction error and stall halt the one endpoint, whose transfer is
// then over. Any other error is not known to leave the rest of a slot intact.
let private xhciEndpointFault cc = cc = 3 || cc = 4 || cc = 6

let private xhciInputComplete (hc: Controller) () =
    if trbType hc.xEvtControl = TRB_TRANSFER_EVENT then
        let slot = trbSlotId hc.xEvtControl
        let dci = (hc.xEvtControl >>> 16) &&& 0x1F
        let cc = trbCompCode hc.xEvtStatus
        if slot > 0 && slot <= hc.xhciMaxSlots && dci >= 2 && (cc < 26 || cc > 28) &&
           hc.xEvtControl &&& 4 = 0 then
            let mutable dev = xhciDevice hc slot
            let hids = hc.hid.[slot]
            let owner = usbHidOwner hc hids dci
            if owner >= 0 then
                let hid = hids.[owner]
                hid.Trb <- dmaOfDevice 0L
                let failed = cc <> CC_SUCCESS && cc <> CC_SHORT_PACKET
                // Storage of the same device outlives an error of this endpoint.
                if failed && not (slot = hc.mscSlot && xhciEndpointFault cc) then xhciFailSlot hc slot
                elif hid.Live then
                    // Length plus one: even a zero-length packet must be retired.
                    // An error waits its turn like a report, but carries none.
                    hid.Halted <- failed
                    hid.Ready <- if failed then 1 else max 0 (int hid.Bytes - (hc.xEvtStatus &&& 0xFFFFFF)) + 1
                    hid.Received <- cycles ()
                    // Gamepads have their own channel and coalesce there.
                    let direct = match hid.Kind with HidGamepad _ -> true | _ -> false
                    if direct || hc.hidTail = 0 then xhciDeliver hc slot hid
                    else hc.hidPending <- true
            elif dci = dev.hubDci && hc.xEvtParamLo = dev.hubTrbLo && hc.xEvtParamHi = dev.hubTrbHi then
                dev.hubEvent <- cc
                hc.servicePending <- true

let USB_ESTALL = -32
let USB_ENOSPC = -28
let USB_EGONE = -19
let USB_EBADREQ = -22
let USB_EAGAIN = -11
let USB_EPROTO = -71
let USB_ETIMEDOUT = -110
let USB_ECANCELED = -125

let usbCcStatus (cc: int) =
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 0
    elif cc = 6 then USB_ESTALL
    elif cc = 0 then USB_ETIMEDOUT
    elif cc = 7 || cc = 8 then USB_ENOSPC
    elif cc >= 26 && cc <= 28 then USB_ECANCELED
    else USB_EPROTO

let XHCI_CC_TIMEOUT = 0
let XHCI_CC_GONE = -1

let xhciWaitResult (found: bool) (cc: int) (gone: bool) : int =
    if found then cc
    elif gone then XHCI_CC_GONE
    else XHCI_CC_TIMEOUT

let xhciEpCmdStatus (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then USB_EGONE
    else usbCcStatus cc

let xhciEpCtxOffset (dci: int) (ctxSize: int) : int =
    if dci < 1 || dci > 31 || (ctxSize <> 32 && ctxSize <> 64) then -1
    else dci * ctxSize

let xhciHubControlResult (cc: int) (resetCc: int) : int =
    if cc = 6 && resetCc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc

let xhciHidCtrlAction (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || cc = CC_SHORT_PACKET then 1
    elif cc = 6 then 2
    else 0

let xhciHidBindAllowed (kind: int) (protoCc: int) (idleCc: int) (disconnected: bool) : bool =
    if disconnected || protoCc = XHCI_CC_GONE || idleCc = XHCI_CC_GONE then false
    elif kind = 5 then true
    elif kind = 1 || kind = 2 then protoCc = CC_SUCCESS
    else false

let xhciConfigureEpResult (cc: int) (disconnected: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    else cc

let xhciUsbClsProbeAction (cc: int) (disconnected: bool) (allowShort: bool) : int =
    if disconnected || cc = XHCI_CC_GONE then XHCI_CC_GONE
    elif cc = CC_SUCCESS || (allowShort && cc = CC_SHORT_PACKET) then 1
    else 0

let xhciHubDebounceAction (cutoffPassed: bool) (statusOk: bool) (statusGone: bool) (changed: bool) (level: int) (prevLevel: int) (clearOk: bool) (clearGone: bool) (stablePassed: bool) : int =
    if cutoffPassed then 3
    elif statusGone then XHCI_CC_GONE
    elif not statusOk then 4
    elif changed && clearGone then XHCI_CC_GONE
    elif changed && not clearOk then 4
    elif changed || level <> prevLevel then 1
    elif stablePassed then 2
    else 0

// Pure descriptor, endpoint, and MSC BOT validation helpers.
let xhciDciFromAddr (addr: int) : int =
    (addr &&& 15) * 2 + ((addr >>> 7) &&& 1)

let xhciDescStepValid (pos: int) (len: int) (cfgLen: int) : bool =
    pos >= 0 && len >= 2 && cfgLen >= 0 && pos <= cfgLen && len <= cfgLen - pos

let xhciEpDescValid (dci: int) (xferType: int) (packet: int) (addMask: int) (occupied: bool) (dropping: bool) : bool =
    if dci < 2 || dci > 31 || xferType <= 0 || xferType > 3 || (packet <= 0 && xferType <> 1) then false
    else
        let flag = 1 <<< dci
        (addMask &&& flag) = 0 && (not occupied || dropping)

let xhciSsEpCompValid (burst: int) (mult: int) (periodic: bool) (esit: int) (packet: int) : bool =
    burst >= 0 && burst <= 15 && mult >= 0 && mult <= 2 &&
    (not periodic || (packet > 0 && esit > 0 && esit <= packet * (burst + 1) * (mult + 1)))

let xhciFsEp0PacketValid (packet: int) : bool =
    packet = 8 || packet = 16 || packet = 32 || packet = 64

let xhciHubDescValid (descType: int) (ports: int) (packet: int) (maxPorts: int) : bool =
    descType = USB_DESC_HUB && ports > 0 && ports <= maxPorts && packet >= ports / 8 + 1

let xhciStringDescLenValid (len: int) (descType: int) (minLen: int) (maxLen: int) : bool =
    descType = 3 && len >= minLen && len <= maxLen && (len &&& 1) = 0

let usbMscCswValid (cswCc: int) (sigVal: int) (cswTag: int) (expectedTag: int) (status: int) (dataCc: int) (residue: int) : bool =
    cswCc = CC_SUCCESS && sigVal = CSW_SIG && cswTag = expectedTag && status >= 0 && status <= 1 &&
    (status <> 0 || (dataCc = CC_SUCCESS && residue = 0))

let xhciMscCapacityValid (lastLba: int64) (blockSize: int) : bool =
    lastLba >= 0L && lastLba < 4294967295L && blockSize >= 512 && blockSize <= 65536 && blockSize % 512 = 0

let xhciHidItemLen (prefix: int) (pos: int) (length: int) : int =
    let bytes = prefix &&& 3
    if prefix = 0xFE || bytes = 3 || pos < 0 || length < 0 || pos >= length || bytes > length - pos - 1 then -1
    else bytes

let xhciHidSignExtend (value: int) (bytes: int) : int =
    if bytes > 0 && bytes <= 2 && value >= (1 <<< (8 * bytes - 1)) then value - (1 <<< (8 * bytes))
    else value

let xhciHidInputValid (depth: int) (width: int) (count: int) (bits: int) (packet: int) : bool =
    depth > 0 && width > 0 && width <= 16 && count > 0 && packet > 0 && packet <= 0x0FFFFFFF &&
    bits >= 0 && bits <= 8 * packet && count <= (8 * packet - bits) / width

let xhciHidUsageAt (i: int) (locals: int) (usageAtI: int) (usageLast: int) (usageMin: int) (usageMax: int) : int =
    if i < locals then usageAtI
    elif i >= 0 && usageMin >= 0 && usageMax >= usageMin then
        if i >= usageMax - usageMin then usageMax else usageMin + i
    elif locals > 0 then usageLast
    else -1

let xhciHidFieldIndex (page: int) (inputFlags: int) (low: int) (high: int) (width: int) (usage: int) : int =
    if page = 1 && (inputFlags &&& 4) = 0 && high > low && (usage = 0x30 || usage = 0x31) then usage - 0x30
    elif page = 1 && (inputFlags &&& 4) <> 0 && usage = 0x38 && low < 0 then 2
    elif page = 9 && width = 1 && usage >= 1 && usage <= 5 then usage + 2
    else -1

let xhciHidReportIdValid (bits: int) (value: int) : bool =
    bits = 0 && value > 0 && value <= 255

// xHCI 1.2 §5.4.2: USBSTS.HSE (bit 2) or HCE (bit 12) or 0xFFFFFFFF indicates a faulted/dead host.
let xhciUsbstsFault (sts: int) : bool =
    isOnes32 sts || (sts &&& ((1 <<< 2) ||| (1 <<< 12))) <> 0

let private xhciDisconnected (hc: Controller) =
    xhciUsbstsFault (regRd32 hc.xhciOpBase 4<regoff>)

let private xhciStatusOrGone (hc: Controller) (slot: int) =
    if xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else CC_SUCCESS

let private usbCeFind (hc: Controller) (key: int) =
    let mutable e = kptrNull
    if not (kIsNull hc.usbCeTable) then
        let mutable i = 0
        while i < usbCeEndpoints && kIsNull e do
            let q = kAdd hc.usbCeTable (16<bytes> + i * usbCeStride)
            if kRd32 q 0<bytes> = key then e <- q
            i <- i + 1
    e

let private usbCeEventSlot (hc: Controller) (i: int) =
    kAdd hc.usbCeTable (usbCeEventStart + i * 8<bytes>)

let private usbCeRing (hc: Controller) (slot: int) (dci: int) =
    xhciTrGet hc (slot * 32 + dci) 0 * 1<dmabuf>

// Pure transfer-event TRB pointer offset check for a class endpoint ring.
// Returns the TRB index (0..ringSize-2), or -1 if invalid/unaligned/out-of-range.
let xhciClsEventTrbIdx (ringValid: bool) (ringBase: int64) (evtPtr: int64) (ringSize: int) : int =
    if not ringValid || ringBase <= 0L || ringSize <= 1 || evtPtr < ringBase then -1
    else
        let pos = evtPtr - ringBase
        if pos >= int64 ((ringSize - 1) * 16) || (pos &&& 15L) <> 0L then -1
        else int (pos >>> 4)

let private usbClsTransferEvent (hc: Controller) () =
    if trbType hc.xEvtControl <> TRB_TRANSFER_EVENT || kIsNull hc.usbCeTable then false
    else
        let slot = trbSlotId hc.xEvtControl
        let dci = (hc.xEvtControl >>> 16) &&& 31
        let key = slot * 32 + dci
        let e = if slot > 0 && slot < 128 && dci >= 2 then usbCeFind hc key else kptrNull
        if kIsNull e then false
        else
            let cc = trbCompCode hc.xEvtStatus
            // Underrun/overrun and stop events don't retire any TRBs.
            // This driver doesn't use Event Data TRBs.
            if cc <> 14 && cc <> 15 && (cc < 26 || cc > 28) && (hc.xEvtControl &&& 4) = 0 then
                let ring = usbCeRing hc slot dci
                let evtPtr = (int64 hc.xEvtParamHi <<< 32) ||| (int64 hc.xEvtParamLo &&& 0xFFFFFFFFL)
                let trbIdx = xhciClsEventTrbIdx (dmaBufValid ring) (if dmaBufValid ring then dmaRaw (dmaBufDma ring) else 0L) evtPtr USB_CLS_RING_SIZE
                if trbIdx >= 0 then
                    // At most one event per submitted TRB. The endpoint/ring
                    // limits (32 * 254 TRBs) are below this staging capacity.
                    let tail = kRd32 hc.usbCeTable 4<bytes>
                    let ev = usbCeEventSlot hc tail
                    kWr32 ev 0<bytes> ((key <<< 8) ||| trbIdx)
                    kWr32 ev 4<bytes> hc.xEvtStatus
                    kWr32 hc.usbCeTable 4<bytes> ((tail + 1) &&& (usbCeEventCapacity - 1))
                    hc.servicePending <- true
            true

let private xhciDispatchEvent (hc: Controller) () =
    if trbType hc.xEvtControl = TRB_PORT_STATUS_CHANGE then
        hc.xhciNextRootScan <- deadlineInUs 0L<us>
    elif not (usbClsTransferEvent hc ()) then xhciInputComplete hc ()

let private xhciDrainEvents (hc: Controller) () =
    let mutable n = 0
    while n < EVT_RING_SIZE && xhciPollEvent hc () = 1 do
        xhciDispatchEvent hc ()
        xhciAckEvent hc ()
        n <- n + 1
    n

let private xhciRearm (hc: Controller) =
    if hc.rearm then
        hc.rearm <- false
        ioapicRearmIntx hc.intxRoute hc.intxWait

let private xhciInputWait (hc: Controller) event =
    if hc.hidTail = 0 then event
    else Choose (EndpointWritable (hc.input, 4), event)

let private xhciWaitHardware (hc: Controller) deadline =
    xhciRearm hc
    syncUntil (xhciInputWait hc hc.interrupt) deadline |> ignore

// Only for delays with no synchronous TRB outstanding. Route unrelated
// completions, but don't enter the class, storage or topology state machines.
let private xhciSettleUntil (hc: Controller) deadline =
    while not (deadlinePassed deadline) && not (xhciDisconnected hc) do
        xhciRetryInput hc
        if xhciDrainEvents hc () = 0 then xhciWaitHardware hc deadline

// Pure xHCI command-abort event check: CC=24 (Command Ring Stopped) or CC=25 (Command Aborted).
let xhciCmdAbortCc (cc: int) : bool = cc = 24 || cc = 25

// Pure xHCI transfer-event match helper: verifies slot, dci, non-status CC, and TRB pointer on CC_SUCCESS.
let xhciTransferEventMatches (evtSlot: int) (evtDci: int) (evtCc: int) (evtLo: int) (evtHi: int)
                             (wantSlot: int) (wantDci: int) (wantLo: int) (wantHi: int) (checkPtr: bool) : bool =
    (evtCc < 26 || evtCc > 28) && evtSlot = wantSlot && evtDci = wantDci &&
    (not checkPtr || evtCc <> CC_SUCCESS || (evtLo = wantLo && evtHi = wantHi))

let private xhciWaitEvent (hc: Controller) evtType slot dci (expected: DmaAddr) =
    let mutable found = 0
    let mutable gone = false
    let mutable loops = 0
    let mutable acks = 0
    let checkPtr = dmaRaw expected <> 0L
    let expLo = dmaLo32 expected
    let expHi = dmaHi32 expected
    let deadline = deadlineInMs 2000L<ms>
    while found = 0 && not gone && not (deadlinePassed deadline) do
        if hc.hidTail <> 0 then xhciRetryInput hc
        if xhciPollEvent hc () = 1 then
            let ty = trbType hc.xEvtControl
            let matched =
                if ty <> evtType then false
                elif ty = TRB_CMD_COMPLETION then
                    hc.xEvtParamLo = expLo && hc.xEvtParamHi = expHi
                else
                    let cc = trbCompCode hc.xEvtStatus
                    xhciTransferEventMatches (trbSlotId hc.xEvtControl) ((hc.xEvtControl >>> 16) &&& 0x1F) cc
                        hc.xEvtParamLo hc.xEvtParamHi slot dci expLo expHi checkPtr
            if matched then
                found <- 1
            else
                acks <- acks + 1
                xhciDispatchEvent hc ()
                xhciAckEvent hc ()
        else
            if xhciDisconnected hc then gone <- true
            else xhciWaitHardware hc deadline
        loops <- loops + 1
    if found = 1 then
        let cc = trbCompCode hc.xEvtStatus
        xhciAckEvent hc ()
        xhciWaitResult true cc false
    else
        let finalGone = gone || xhciDisconnected hc
        putS (if finalGone then " GONE lp=" else " TO lp=")
        putd loops
        putS " ack="
        putd acks
        putS " idx="
        putd hc.xhciEvtIdx
        putS " cyc="
        putd hc.xhciEvtCycle
        putS "]\n"
        xhciWaitResult false 0 finalGone

// xHCI 1.2 §4.6.1.2: abort a timed-out command via CRCR.CA (bit 2), falling back to CRCR.CS (bit 1),
// draining command-completion events (CC=24/25) until CRCR.CRR (bit 3) clears.
let private xhciAbortCommand (hc: Controller) =
    if not (xhciDisconnected hc) then
        let op = hc.xhciOpBase
        regWr32 op 0x18<regoff> 4 // CRCR.CA
        let dl = deadlineInMs 500L<ms>
        let mutable stopped = false
        while not stopped && not (xhciDisconnected hc) && not (deadlinePassed dl) do
            if xhciPollEvent hc () = 1 then
                let ty = trbType hc.xEvtControl
                let cc = trbCompCode hc.xEvtStatus
                if ty = TRB_CMD_COMPLETION && xhciCmdAbortCc cc then
                    xhciAckEvent hc ()
                    if (regRd32 op 0x18<regoff> &&& 8) = 0 then stopped <- true
                else
                    xhciDispatchEvent hc ()
                    xhciAckEvent hc ()
            elif (regRd32 op 0x18<regoff> &&& 8) = 0 then stopped <- true
            else xhciWaitHardware hc dl
        if not stopped && not (xhciDisconnected hc) then
            regWr32 op 0x18<regoff> 2 // CRCR.CS fallback
            let dl2 = deadlineInMs 200L<ms>
            while not (xhciDisconnected hc) && (regRd32 op 0x18<regoff> &&& 8) <> 0 && not (deadlinePassed dl2) do
                if xhciDrainEvents hc () = 0 then cpuPause ()

let private xhciCommand (hc: Controller) (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    let command = xhciCmdPut hc plo phi st ty flags
    let cc = xhciWaitEvent hc TRB_CMD_COMPLETION 0 0 command
    if cc = XHCI_CC_TIMEOUT && not (xhciDisconnected hc) then
        xhciAbortCommand hc
    cc

// --- Context helpers using struct types ---
let xhciInputCtrlCtx (inCtx: KPtr) (addFlags: int) (dropFlags: int) =
    let mutable ctx = kStruct<XhciInputCtrlCtx> inCtx
    ctx.dropFlags <- dropFlags
    ctx.addFlags <- addFlags
    ctx.dw2 <- 0
    ctx.dw3 <- 0
    ctx.dw4 <- 0
    ctx.dw5 <- 0
    ctx.dw6 <- 0
    ctx.dw7 <- 0

let private xhciWriteSlotCtx (hc: Controller) (inCtx: KPtr) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    let mutable sc = kStruct<XhciSlotCtx> (kAdd inCtx (hc.xhciCtxSize * 1<bytes>))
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

let private xhciWriteEpCtx (hc: Controller) (inCtx: KPtr) (dci: int) (epTy: int) (maxPacket: int) (maxBurst: int) (intv: int) (trDeqAddr: DmaAddr) (dcs: int) =
    let mutable ep = kStruct<XhciEpCtx> (kAdd inCtx (((dci + 1) * hc.xhciCtxSize) * 1<bytes>))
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
    ep.trDeqLo <- dmaLo32 trDeqAddr ||| dcs
    ep.trDeqHi <- dmaHi32 trDeqAddr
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
let xhciBiosHandoff (bar: MmioBase) =
    let hcc = regRd32 bar 0x10<regoff>
    if not (isOnes32 hcc) then
        let first = (((hcc >>> 16) &&& 0xFFFF) * 4) * 1<regoff>
        let capOff = regFindExtCap bar first 1
        if capOff <> 0<regoff> then
            let cap = regSub bar capOff
            regWr8 cap 3<regoff> 1                       // HC OS Owned Semaphore
            let deadline = deadlineInMs 5000L<ms>
            let mutable owned = regRd8 cap 2<regoff>
            while not (deadlinePassed deadline) && owned <> 0xFF && (owned &&& 1) <> 0 do
                cpuRelax ()
                owned <- regRd8 cap 2<regoff>
            if owned <> 0xFF then
                let biosStill = owned &&& 1
                if biosStill <> 0 then regWr8 cap 2<regoff> 0  // firmware never let go: take it
                // USBLEGCTLSTS: SMI enables off, write-1-to-clear the SMI events
                let ctl = regRd32 cap 4<regoff>
                if not (isOnes32 ctl) then
                    let keep = ctl &&& ((7 <<< 1) ||| (0xFF <<< 5) ||| (7 <<< 17))
                    regWr32 cap 4<regoff> (keep ||| (7 <<< 29))
                putS "[XHCI] BIOS handoff"
                if biosStill <> 0 then putS " (forced)"
                nl ()

let private xhciStop (hc: Controller) =
    // Neither a reset nor a suspend may leave anything held, and a controller
    // that fails to stop keeps its slots pinned from here on.
    Gamepad.detachAll hc.gamepads
    for slot = 1 to hc.xhciMaxSlots do usbHidReleaseSlot hc slot
    let op = hc.xhciOpBase
    let cmd = regRd32 op 0<regoff>
    if not (isOnes32 cmd) then regWr32 op 0<regoff> (cmd &&& ~~~5)
    if hc.intxWait <> 0<irqwait> then
        pciIntxDisable hc.bdf
        ioapicUnbindIntx hc.intxRoute hc.intxWait
        hc.interrupt <- WaitIrq hc.intxWait
        hc.intxWait <- 0<irqwait>
        hc.rearm <- false
    if isOnes32 cmd then false
    else
        let deadline = deadlineInMs 100L<ms>
        let mutable sts = regRd32 op 0x04<regoff>
        while not (isOnes32 sts) && sts &&& 1 = 0 && not (deadlinePassed deadline) do
            cpuPause ()
            sts <- regRd32 op 0x04<regoff>
        not (isOnes32 sts) && sts &&& 1 <> 0

let private xhciReset (hc: Controller) =
    let op = hc.xhciOpBase
    if isOnes32 (regRd32 op 0<regoff>) then false
    else
        // HCRST is legal only after HCHalted. Don't retire DMA on a timeout.
        regWr32 op 0<regoff> 2
        let deadline = deadlineInMs 1000L<ms>
        let mutable cmd = regRd32 op 0<regoff>
        let mutable sts = regRd32 op 0x04<regoff>
        let mutable gone = isOnes32 cmd || isOnes32 sts
        while not gone && (cmd &&& 2 <> 0 || sts &&& 0x0800 <> 0) && not (deadlinePassed deadline) do
            cpuPause ()
            cmd <- regRd32 op 0<regoff>
            sts <- regRd32 op 0x04<regoff>
            gone <- isOnes32 cmd || isOnes32 sts
        not gone && cmd &&& 2 = 0 && sts &&& 0x0800 = 0

// One vector for interrupter zero. Reuse the same counted wake across
// HCRST/S3 but restore the PCI route before enabling device interrupts.
let private xhciWireInterrupt (hc: Controller) =
    let b = hc.bdf
    let extended = msixOn b
    let msi = not extended && pciCapFind b 0x05 <> 0<regoff>
    if not extended && not msi && hc.intxRoute < 0 then false
    else
        let irq =
            match hc.interrupt with
            | WaitIrq w -> w
            | _ -> irqWaitAlloc ()
        let routed =
            if extended then
                msixSetVector b 0 (irqWaitVector irq) bspLapicId
                true
            elif msi then msiProgram b (irqWaitVector irq) bspLapicId
            else false
        if routed then
            pciIntxDisable b
            hc.interrupt <- WaitIrq irq
            putS (if extended then "[XHCI] MSI-X\n" else "[XHCI] MSI\n")
        elif hc.intxRoute >= 0 && ioapicBindIntx hc.intxRoute irq then
            hc.intxWait <- irq
            hc.interrupt <- Wrap (WaitIrq irq, fun v -> hc.rearm <- true; v)
            pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
            putS "[XHCI] INTx\n"
        else
            match hc.interrupt with
            | WaitIrq _ -> ()
            | _ -> irqWaitFree irq true |> ignore
        routed || hc.intxWait <> 0<irqwait>

let private xhciRun (hc: Controller) =
    let op = hc.xhciOpBase
    if isOnes32 (regRd32 op 0<regoff>) then false
    else
    kZero (dmaBufK hc.xhciDcbaap) pageBytes
    kZero (dmaBufK hc.xhciCmdRing) pageBytes
    kZero (dmaBufK hc.xhciEvtRing) (EVT_RING_SIZE * 16<bytes>)
    hc.cmdIndex <- 0
    hc.cmdPhase <- 1
    hc.xhciEvtIdx <- 0
    hc.xhciEvtCycle <- 1
    hc.xEvtParamLo <- 0
    hc.xEvtParamHi <- 0
    hc.xEvtStatus <- 0
    hc.xEvtControl <- 0
    if hc.scratchArray <> 0<dmabuf> then dmaWrAddrAt hc.xhciDcbaap 0 (dmaBufDma hc.scratchArray)
    let evt = dmaBufDma hc.xhciEvtRing
    let mutable erst = kStruct<ErstEntry> (dmaBufK hc.xhciEvtErst)
    erst.rsBaseLo <- dmaLo32 evt
    erst.rsBaseHi <- dmaHi32 evt
    erst.rsSize <- EVT_RING_SIZE
    erst.rsvd <- 0
    dmaWmb ()
    regWr32 op 0x38<regoff> hc.xhciMaxSlots
    regWrDmaHalves op 0x30<regoff> (dmaBufDma hc.xhciDcbaap)
    regWrDmaFlagsHalves op 0x18<regoff> (dmaBufDma hc.xhciCmdRing) 1
    hc.watchDirty <- true
    let mutable intr0 = regStruct<XhciIntr> (regSub hc.xhciRtBase 0x20<regoff>)
    intr0.erstsz <- 1
    intr0.erdpLo <- dmaLo32 evt
    intr0.erdpHi <- dmaHi32 evt
    intr0.erstbaLo <- dmaLo32 (dmaBufDma hc.xhciEvtErst)
    intr0.erstbaHi <- dmaHi32 (dmaBufDma hc.xhciEvtErst)
    intr0.imod <- 0
    intr0.iman <- 3
    regWr32 op 0<regoff> 5
    let deadline = deadlineInMs 100L<ms>
    let mutable sts = regRd32 op 4<regoff>
    while not (isOnes32 sts) && sts &&& 1 <> 0 && not (deadlinePassed deadline) do
        cpuPause ()
        sts <- regRd32 op 4<regoff>
    let running = not (isOnes32 sts) && sts &&& 1 = 0
    if running then putS "[XHCI] Running\n"
    running

// xHCI 1.2 §5.3.1: capability registers end at 0x20, slots/ports must be non-zero,
// and doorbell/runtime offsets must not overlap capability registers.
let xhciCapHeaderValid (capLen: int) (hcsParams1: int) (dbOff: int) (rtsOff: int) : bool =
    let maxSlots = hcsParams1 &&& 0xFF
    let maxPorts = (hcsParams1 >>> 24) &&& 0xFF
    capLen >= 0x20 && maxSlots > 0 && maxPorts > 0 &&
    (dbOff &&& ~~~3) >= capLen && (rtsOff &&& ~~~0x1F) >= capLen

let private xhciPrepare (hc: Controller) =
    let bar = hc.bar
    pciEnable hc.bdf true false false
    xhciBiosHandoff bar

    let capLenWord = regRd32 bar 0<regoff>
    let capLen = capLenWord &&& 0xFF
    let hcsParams1 = regRd32 bar 0x04<regoff>
    let hcsParams2 = regRd32 bar 0x08<regoff>
    let hccParams1 = regRd32 bar 0x10<regoff>
    let dbOff = regRd32 bar 0x14<regoff>
    let rtsOff = regRd32 bar 0x18<regoff>
    if isOnes32 capLenWord || isOnes32 hcsParams1 || isOnes32 hcsParams2 || isOnes32 hccParams1 ||
       isOnes32 dbOff || isOnes32 rtsOff then
        failwith "xhci: controller disconnected"
    if not (xhciCapHeaderValid capLen hcsParams1 dbOff rtsOff) then
        failwith "xhci: invalid capability header"

    hc.xhciOpBase <- regSub bar (capLen * 1<regoff>)
    hc.xhciDbBase <- regSub bar ((dbOff &&& ~~~3) * 1<regoff>)
    hc.xhciRtBase <- regSub bar ((rtsOff &&& ~~~0x1F) * 1<regoff>)
    hc.xhciMaxSlots <- min xhciSlotLimit (hcsParams1 &&& 0xFF)
    hc.xhciMaxPorts <- (hcsParams1 >>> 24) &&& 0xFF
    hc.rootSettle <- Array.create (hc.xhciMaxPorts + 1) (struct (deadlineNever, false))
    hc.rootFailCount <- Array.zeroCreate (hc.xhciMaxPorts + 1)
    if hccParams1 &&& 0x04 <> 0 then hc.xhciCtxSize <- 64

    putS "[XHCI] slots="
    putd hc.xhciMaxSlots
    putS " ports="
    putd hc.xhciMaxPorts
    putS " ctx="
    putd hc.xhciCtxSize
    nl ()

    if not (xhciStop hc) || not (xhciReset hc) then failwith "xhci: initial reset failed"
    putS "[XHCI] Reset OK\n"
    if xhciWireInterrupt hc then
        let spHi = (hcsParams2 >>> 21) &&& 0x1F
        let spLo = (hcsParams2 >>> 27) &&& 0x1F
        Some ((spHi <<< 5) ||| spLo)
    else None

let private xhciInit (hc: Controller) scratchCount =
    hc.xhciDevices <- pageAllocContiguousK 2
    if kIsNull hc.xhciDevices then failwith "xhci: state allocation failed"
    hc.hidDescBuf <- pageAllocContiguousK 1
    hc.mscScratch <- pageAllocContiguousK 1
    hc.xhciDescBuf <- pageAllocContiguousK 1
    if kIsNull hc.hidDescBuf || kIsNull hc.mscScratch || kIsNull hc.xhciDescBuf then
        if not (kIsNull hc.hidDescBuf) then pageFreeK hc.hidDescBuf
        if not (kIsNull hc.mscScratch) then pageFreeK hc.mscScratch
        if not (kIsNull hc.xhciDescBuf) then pageFreeK hc.xhciDescBuf
        hc.hidDescBuf <- kptrNull
        hc.mscScratch <- kptrNull
        hc.xhciDescBuf <- kptrNull
        pageFreeContiguousK hc.xhciDevices 2<pages>
        hc.xhciDevices <- kptrNull
        failwith "xhci: transfer buffer allocation failed"
    kZero hc.xhciDevices 8192<bytes>
    usbClsStateInit hc ()
    pciEnable hc.bdf true false true
    xhciTrTabInit hc ()
    let dcbaap = dmaPagesTry 1<pages>
    let cmdRing = dmaPagesTry 1<pages>
    let evtRing = dmaPagesTry 1<pages>
    let evtErst = dmaPagesTry 1<pages>
    if not (dmaBufValid dcbaap && dmaBufValid cmdRing && dmaBufValid evtRing && dmaBufValid evtErst) then
        dmaFree dcbaap
        dmaFree cmdRing
        dmaFree evtRing
        dmaFree evtErst
        failwith "xhci: DMA ring allocation failed"
    hc.xhciDcbaap <- dcbaap
    hc.xhciCmdRing <- cmdRing
    hc.xhciEvtRing <- evtRing
    hc.xhciEvtErst <- evtErst

    // Handle scratchpad buffers
    if scratchCount > 0 then
        putS "[XHCI] SP="
        putd scratchCount
        nl ()
        let spArr = dmaPagesTry (((scratchCount + 511) / 512) * 1<pages>)
        if not (dmaBufValid spArr) then
            dmaFree hc.xhciDcbaap
            dmaFree hc.xhciCmdRing
            dmaFree hc.xhciEvtRing
            dmaFree hc.xhciEvtErst
            hc.xhciDcbaap <- 0<dmabuf>
            hc.xhciCmdRing <- 0<dmabuf>
            hc.xhciEvtRing <- 0<dmabuf>
            hc.xhciEvtErst <- 0<dmabuf>
            failwith "xhci: scratchpad array allocation failed"
        hc.scratchArray <- spArr
        let spPages = Array.create scratchCount (paddrOf 0L)
        let mutable si = 0
        while si < scratchCount do
            let page = pageAllocContiguousP 1
            if page = paddrOf 0L then
                let mutable j = 0
                while j < si do
                    pageFreeP spPages.[j]
                    j <- j + 1
                dmaFree hc.scratchArray
                dmaFree hc.xhciDcbaap
                dmaFree hc.xhciCmdRing
                dmaFree hc.xhciEvtRing
                dmaFree hc.xhciEvtErst
                hc.scratchArray <- 0<dmabuf>
                hc.xhciDcbaap <- 0<dmabuf>
                hc.xhciCmdRing <- 0<dmabuf>
                hc.xhciEvtRing <- 0<dmabuf>
                hc.xhciEvtErst <- 0<dmabuf>
                failwith "xhci: scratchpad allocation failed"
            spPages.[si] <- page
            kZero (kvaOfPaddr page) 4096<bytes>
            dmaWrAddrAt hc.scratchArray si (dmaOfPaddr page)
            si <- si + 1

    if not (xhciRun hc) then failwith "xhci: start failed"

// Control transfer length/buffer consistency (16-bit wLength, non-null buffer when wLength > 0).
let xhciCtrlLenValid (wLength: int) (hasBuf: bool) : bool =
    wLength >= 0 && wLength <= 65535 && (wLength = 0 || hasBuf)

// --- Control transfer ---
let private xhciControlXfer (hc: Controller) (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: KPtr) (dataDir: int) =
    let dci = 1
    let ring0 = usbCeRing hc slot dci
    if not (dmaBufValid ring0) then
        xhciFailSlot hc slot
        putS "[XHCI] controller disconnected during control submit\n"
        XHCI_CC_GONE
    elif not (xhciCtrlLenValid wLength (not (kIsNull dataBuf))) then
        17
    else
    let setupLo = (bmReqType &&& 0xFF) ||| ((bRequest &&& 0xFF) <<< 8) ||| ((wValue &&& 0xFFFF) <<< 16)
    let setupHi = (wIndex &&& 0xFFFF) ||| ((wLength &&& 0xFFFF) <<< 16)
    let trt = if wLength = 0 then 0 elif dataDir = 1 then 3 else 2
    let setupCtrl = (TRB_SETUP <<< 10) ||| (1 <<< 6) ||| (trt <<< 16)
    xhciTrPut hc slot dci setupLo setupHi 8 setupCtrl

    if wLength > 0 then
        let dma = dmaOfKva dataBuf
        let dataLo = dmaLo32 dma
        let dataHi = dmaHi32 dma
        let dir = if dataDir = 1 then (1 <<< 16) else 0
        let dataCtrl = (TRB_DATA <<< 10) ||| dir
        xhciTrPut hc slot dci dataLo dataHi (wLength &&& 0x1FFFF) dataCtrl

    let statusDir = if dataDir = 1 && wLength > 0 then 0 else (1 <<< 16)
    let statusCtrl = (TRB_STATUS <<< 10) ||| (1 <<< 5) ||| statusDir
    let statusTrb = ringSlotDma ring0 16<bytes> (xhciTrGet hc (slot * 32 + dci) 1)
    xhciTrPut hc slot dci 0 0 0 statusCtrl
    xhciRingDoorbell hc slot dci
    let cc = xhciWaitEvent hc TRB_TRANSFER_EVENT slot dci statusTrb
    if cc = XHCI_CC_GONE then
        xhciFailSlot hc slot
        putS "[XHCI] controller disconnected during control timeout cleanup\n"
        XHCI_CC_GONE
    elif cc = XHCI_CC_TIMEOUT then
        // A timeout does not return ownership of the data buffer. Stop EP0
        // (or reset if halted) and advance its dequeue past the abandoned TD.
        // Never kernelPanic on a flaky/stalled device: fail the slot cleanly.
        if xhciDisconnected hc then
            xhciFailSlot hc slot
            putS "[XHCI] controller disconnected during control timeout cleanup\n"
            XHCI_CC_GONE
        else
            let flags = (slot <<< 24) ||| (dci <<< 16)
            let mutable stopped = xhciCommand hc 0 0 0 TRB_STOP_EP flags
            if stopped <> CC_SUCCESS && stopped <> XHCI_CC_GONE && not (xhciDisconnected hc) then
                let epOff = xhciEpCtxOffset dci hc.xhciCtxSize
                let outBuf = xhciOutputBuf hc slot
                if epOff >= 0 && dmaBufValid outBuf && (kStruct<XhciEpCtx> (kAdd (dmaBufK outBuf) (epOff * 1<bytes>))).epState = 2 then
                    stopped <- xhciCommand hc 0 0 0 TRB_RESET_EP flags
            if stopped <> CC_SUCCESS then
                xhciFailSlot hc slot
                if stopped = XHCI_CC_GONE || xhciDisconnected hc then
                    putS "[XHCI] controller disconnected during control stop\n"
                    XHCI_CC_GONE
                else
                    putS "[XHCI] timed-out control endpoint recovery failed; slot marked failed\n"
                    cc
            else
                let idx = slot * 32 + dci
                let ring = xhciTrGet hc idx 0 * 1<dmabuf>
                if not (dmaBufValid ring) then
                    xhciFailSlot hc slot
                    if xhciDisconnected hc then
                        putS "[XHCI] controller disconnected during control dequeue update\n"
                        XHCI_CC_GONE
                    else cc
                else
                    let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc idx 1)
                    let reset = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc idx 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE flags
                    if reset <> CC_SUCCESS then
                        xhciFailSlot hc slot
                        if reset = XHCI_CC_GONE || xhciDisconnected hc then
                            putS "[XHCI] controller disconnected during control dequeue update\n"
                            XHCI_CC_GONE
                        else
                            putS "[XHCI] control dequeue update failed; slot marked failed\n"
                            cc
                    elif xhciDisconnected hc then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during control dequeue update\n"
                        XHCI_CC_GONE
                    else
                        putS "[XHCI] timed-out control endpoint stopped\n"
                        cc
    else cc

// --- USB standard requests ---
let private usbGetDescriptor (hc: Controller) (slot: int) (descType: int) (descIdx: int) (buf: KPtr) (len: int) =
    xhciControlXfer hc slot 0x80 6 ((descType <<< 8) ||| descIdx) 0 len buf 1

let private usbSetConfig (hc: Controller) (slot: int) (configVal: int) =
    xhciControlXfer hc slot 0x00 9 configVal 0 0 kptrNull 0

let private usbSetProtocol (hc: Controller) (slot: int) (ifNum: int) (proto: int) =
    xhciControlXfer hc slot 0x21 0x0B proto ifNum 0 kptrNull 0

let private usbSetIdle (hc: Controller) (slot: int) (ifNum: int) =
    xhciControlXfer hc slot 0x21 0x0A 0 ifNum 0 kptrNull 0

// --- Device enumeration ---
// USB 3.0 SuperSpeed (4) and USB 3.1/3.2 SuperSpeedPlus (>= 5) use 512-byte EP0 MPS.
let xhciEp0MaxPacket (spd: int) =
    if spd = XSPEED_LOW then 8
    elif spd = XSPEED_FULL then 8
    elif spd = XSPEED_HIGH then 64
    elif spd >= XSPEED_SUPER then 512
    else 64

let private xhciInputCommand (hc: Controller) slot ty =
    let dma = dmaBufDma (xhciInputBuf hc slot)
    xhciCommand hc (dmaLo32 dma) (dmaHi32 dma) 0 ty (slot <<< 24)

let private xhciDisableSlot (hc: Controller) slot =
    xhciCommand hc 0 0 0 TRB_DISABLE_SLOT (slot <<< 24) = CC_SUCCESS

// Call only after Disable Slot completed: no endpoint can DMA to these
// buffers after they are returned, including when an Address Device failed.
let private xhciFreeSlot (hc: Controller) slot =
    if not (kIsNull hc.inventory) then kWr64 hc.inventory (usbRow slot) 0L
    dmaWrAddrAt hc.xhciDcbaap slot (dmaOfDevice 0L)
    for dci = 1 to 31 do
        xhciFreeTrRing hc slot dci
    dmaFree (xhciInputBuf hc slot)
    dmaFree (xhciOutputBuf hc slot)
    dmaFree ((xhciDevice hc slot).hubBuffer * 1<dmabuf>)
    let debounce = hc.hubDebounce.[slot]
    if not (kIsNull debounce) then
        hc.hubDebounce.[slot] <- kptrNull
        pageFreeK debounce
    hc.hubInitPending.[slot] <- false
    hc.netKind.[slot] <- USB_NET_NONE
    hc.netNcm.[slot] <- None
    hc.netR8152.[slot] <- None
    kZero (xhciDevicePtr hc slot) 64<bytes>

// xHCI 1.2 §6.2.2: route string encodes up to 5 hub tiers (4 bits each), ports >= 1.
let xhciRouteString (parentRoute: int) (parentDepth: int) (port: int) : int =
    if parentDepth < 0 || parentDepth >= 5 || port <= 0 then -1
    else parentRoute ||| ((min port 15) <<< (parentDepth * 4))

let private xhciAddressDevice (hc: Controller) parent port spd =
    let cc = xhciCommand hc 0 0 0 TRB_ENABLE_SLOT 0
    if cc <> CC_SUCCESS then
        if cc = XHCI_CC_GONE || xhciDisconnected hc then
            putS "[XHCI] EnableSlot disconnected\n"
        else
            putS "[XHCI] EnableSlot fail\n"
        0
    else
        let slot = trbSlotId hc.xEvtControl
        if slot <= 0 || slot > hc.xhciMaxSlots then
            putS "[XHCI] EnableSlot invalid slot="
            putd slot
            nl ()
            0
        else
        let mutable dev = xhciDevice hc slot
        dev.parent <- parent
        dev.port <- port
        dev.speed <- spd
        dev.rootPort <- port
        let mutable routeOk = true
        if parent <> 0 then
            let hub = xhciDevice hc parent
            let route = xhciRouteString hub.route hub.depth port
            if route < 0 then
                putS "[XHCI] Hub tier overflow port="
                putd port
                nl ()
                if xhciDisableSlot hc slot then kZero (xhciDevicePtr hc slot) 64<bytes>
                routeOk <- false
            else
                dev.rootPort <- hub.rootPort
                dev.depth <- hub.depth + 1
                dev.route <- route

        if not routeOk then 0
        else
        let outCtx = dmaPagesTry 1<pages>
        let inCtxBuf = dmaPagesTry 1<pages>
        let ep0Ring = if dmaBufValid outCtx && dmaBufValid inCtxBuf then xhciAllocTrRing hc slot 1 else 0<dmabuf>
        if not (dmaBufValid outCtx && dmaBufValid inCtxBuf && dmaBufValid ep0Ring) then
            dmaFree outCtx
            dmaFree inCtxBuf
            xhciFreeTrRing hc slot 1
            if xhciDisableSlot hc slot then kZero (xhciDevicePtr hc slot) 64<bytes>
            0
        else
        dev.output <- int outCtx
        dev.input <- int inCtxBuf
        dmaWrAddrAt hc.xhciDcbaap slot (dmaBufDma outCtx)
        let inCtx = dmaBufK inCtxBuf
        xhciInputCtrlCtx inCtx 0x03 0
        xhciWriteSlotCtx hc inCtx spd dev.route 1 dev.rootPort
        if spd < XSPEED_HIGH then
            // The first HS ancestor owns the TT, on the branch toward this
            // device (which can include additional full-speed hubs).
            let mutable tt = parent
            let mutable ttPort = port
            while tt <> 0 && (xhciDevice hc tt).speed <> XSPEED_HIGH do
                let ancestor = xhciDevice hc tt
                ttPort <- ancestor.port
                tt <- ancestor.parent
            if tt <> 0 then
                let mutable sc = kStruct<XhciSlotCtx> (kAdd inCtx (hc.xhciCtxSize * 1<bytes>))
                sc.dw2 <- tt ||| (ttPort <<< 8)
        xhciWriteEpCtx hc inCtx 1 EP_CONTROL (xhciEp0MaxPacket spd) 0 0 (dmaBufDma ep0Ring) 1
        let addrCc = xhciInputCommand hc slot TRB_ADDRESS_DEVICE
        if addrCc <> CC_SUCCESS then
            if addrCc = XHCI_CC_GONE || xhciDisconnected hc then
                putS "[XHCI] Addr disconnected\n"
                xhciFailSlot hc slot
            else
                putS "[XHCI] Addr fail cc="
                putd addrCc
                nl ()
                if xhciDisableSlot hc slot then xhciFreeSlot hc slot
            0
        else
            putS "[XHCI] Addressed slot="
            putd slot
            putS " root="
            putd dev.rootPort
            putS " route="
            putxL (int64 dev.route)
            putS " parent="
            putd parent
            putS " port="
            putd port
            putS " speed="
            putd spd
            nl ()
            slot

// --- USB class endpoints (W.4 + UAC) ---
// Each queue entry owns its request and buffer grants until all TDs retire.
let private usbCeIf (key: int) = usbCeIfStart + key * 4<bytes>
let private usbCeNeedsDequeue = 512

let private usbCeHead (e: KPtr) =
    kAdd e (16<bytes> + kRd32 e 4<bytes> * 12<bytes>)

let private usbCePush (hc: Controller) (slot: int) (dci: int) (m: int) (trbs: int) =
    let key = slot * 32 + dci
    let old = usbCeFind hc key
    let e = if kIsNull old then usbCeFind hc 0 else old
    if kIsNull e || kRd32 e 8<bytes> = usbCeDepth || kRd32 e 12<bytes> + trbs > USB_CLS_RING_SIZE - 2 then false
    else
        let n = kRd32 e 8<bytes>
        let q = kAdd e (16<bytes> + ((kRd32 e 4<bytes> + n) &&& (usbCeDepth - 1)) * 12<bytes>)
        kWr32 q 0<bytes> m
        kWr32 q 4<bytes> (xhciTrGet hc key 1)
        kWr32 q 8<bytes> trbs
        kWr32 e 0<bytes> key
        kWr32 e 8<bytes> (n + 1)
        kWr32 e 12<bytes> (kRd32 e 12<bytes> + trbs)
        true

let private usbCePop (e: KPtr) =
    let q = usbCeHead e
    let m = kRd32 q 0<bytes>
    let n = kRd32 e 8<bytes> - 1
    kWr32 e 4<bytes> ((kRd32 e 4<bytes> + 1) &&& (usbCeDepth - 1))
    kWr32 e 8<bytes> n
    kWr32 e 12<bytes> (kRd32 e 12<bytes> - kRd32 q 8<bytes>)
    if n = 0 then kWr32 e 0<bytes> 0
    m

let private usbCeFlush (hc: Controller) (key: int) (status: int) =
    let e = usbCeFind hc key
    if not (kIsNull e) then
        while kRd32 e 8<bytes> > 0 do usbClsDone (usbCePop e) status

let private usbCeNext (i: int) =
    let struct (next, _) = xhciNextTrb i USB_CLS_RING_SIZE
    next

let private usbCeTrbLength (ring: DmaBuf) (i: int) =
    kRd32 (ringSlotK ring 16<bytes> i) 8<bytes> &&& 0x1FFFF

let private usbClsIsoTd (e: KPtr) (q: KPtr) (p: KPtr) (ring: DmaBuf) (cc: int) (resid: int) =
    let remaining = kRd32 q 8<bytes>
    let trb = kRd32 q 4<bytes>
    let td = int (kRd64 p 16<bytes>) - remaining
    let result = bufAtK (bufH (int (kRd64 p 64<bytes>))) (td * 8) 8
    // Use the length actually submitted, not the caller's ISO OUT input
    // slot (which is also where the result is written).
    let actual = max 0 (usbCeTrbLength ring trb - resid)
    kWr64 result 0<bytes> (int64 actual ||| (int64 cc <<< 32))
    if remaining = 1 then usbClsDone (usbCePop e) 0
    else
        kWr32 q 4<bytes> (usbCeNext trb)
        kWr32 q 8<bytes> (remaining - 1)
        kWr32 e 12<bytes> (kRd32 e 12<bytes> - 1)

let private usbClsCompleteEvent (hc: Controller) (key: int) (trb: int) (status: int) =
    let e = usbCeFind hc key
    if not (kIsNull e) && kRd32 e 8<bytes> > 0 then
        let q = usbCeHead e
        let p = msgPayloadK (kRd32 q 0<bytes>)
        let op = kRd64 p 0<bytes>
        let cc = trbCompCode status
        let resid = status &&& 0xFFFFFF
        let ring = usbCeRing hc (key / 32) (key &&& 31)
        let head = kRd32 q 4<bytes>
        if not (dmaBufValid ring) then ()
        elif op = 14L || op = 17L then
            if trb = head then usbClsIsoTd e q p ring cc resid
        else
            let mutable i = head
            let mutable prior = 0
            let mutable left = kRd32 q 8<bytes>
            while left > 0 && i <> trb do
                prior <- prior + usbCeTrbLength ring i
                i <- usbCeNext i
                left <- left - 1
            if left > 0 then
                let actual = prior + max 0 (usbCeTrbLength ring i - resid)
                kWr64 p 24<bytes> (int64 actual)
                usbClsDone (usbCePop e) (usbCcStatus cc)

let private usbClsDrainEvents (hc: Controller) () =
    if not (kIsNull hc.usbCeTable) then
        let mutable head = kRd32 hc.usbCeTable 0<bytes>
        let tail = kRd32 hc.usbCeTable 4<bytes>
        while head <> tail do
            let ev = usbCeEventSlot hc head
            let key = kRd32 ev 0<bytes>
            usbClsCompleteEvent hc (key >>> 8) (key &&& 255) (kRd32 ev 4<bytes>)
            head <- (head + 1) &&& (usbCeEventCapacity - 1)
        kWr32 hc.usbCeTable 0<bytes> head

let private usbClsEpOff (hc: Controller) (slot: int) (dci: int) (status: int) =
    let key = slot * 32 + dci
    usbCeFlush hc key status
    dmaFree (usbCeRing hc slot dci)
    xhciTrSet hc key 0 0
    kWr32 hc.usbCeTable (usbCeIf key) 0

let private usbClsFlushSlot (hc: Controller) (slot: int) =
    usbClsDrainEvents hc ()
    if not (kIsNull hc.usbCeTable) then
        for dci = 2 to 31 do
            if kRd32 hc.usbCeTable (usbCeIf (slot * 32 + dci)) <> 0 then
                usbClsEpOff hc slot dci USB_EGONE

let private usbClsEpContext (hc: Controller) (slot: int) (dci: int) =
    let off = xhciEpCtxOffset dci hc.xhciCtxSize
    let out = xhciOutputBuf hc slot
    if off < 0 || not (dmaBufValid out) then kptrNull
    else kAdd (dmaBufK out) (off * 1<bytes>)

let private usbClsInterval (speed: int) (kind: int) (interval: int) =
    let bi = max 1 interval
    if kind = 2 then 0
    elif speed >= XSPEED_HIGH then min 15 (bi - 1)
    elif kind = 1 then min 18 (bi + 2)
    else
        let mutable n = 0
        let mutable v = bi
        while v > 1 do
            v <- v >>> 1
            n <- n + 1
        min 10 (n + 3)


let private usbClsWriteEndpoint (hc: Controller) (ctx: KPtr) (cfg: KPtr) (next: int<bytes>) (cfgLen: int<bytes>) (speed: int) (dci: int) (kind: int) (ring: DmaBuf) =
    let ty = kind + (if dci &&& 1 <> 0 then 4 else 0)
    let iso = kind = 1
    let periodic = kind <> 2
    let rawPacket = kRd16 cfg 4<bytes>
    let packet = rawPacket &&& 0x7FF
    let mutable burst = if periodic && speed = XSPEED_HIGH then (rawPacket >>> 11) &&& 3 else 0
    let mutable mult = 0
    let mutable esit = if periodic then packet * (burst + 1) else 0
    let mutable valid = burst <= 2
    if speed >= XSPEED_SUPER then
        valid <- false
        if next + 6<bytes> <= cfgLen then
            let ss = kAdd cfg next
            let len = kRd8 ss 0<bytes> * 1<bytes>
            if len >= 6<bytes> && next + len <= cfgLen && kRd8 ss 1<bytes> = 48 then
                burst <- kRd8 ss 2<bytes>
                if iso then mult <- kRd8 ss 3<bytes> &&& 3
                if periodic then esit <- kRd16 ss 4<bytes>
                valid <- xhciSsEpCompValid burst mult periodic esit packet
    if valid then
        xhciWriteEpCtx hc ctx dci ty packet burst (usbClsInterval speed kind (kRd8 cfg 6<bytes>)) (dmaBufDma ring) 1
        let mutable ep = kStruct<XhciEpCtx> (kAdd ctx ((dci + 1) * hc.xhciCtxSize * 1<bytes>))
        ep.mult <- mult
        if iso then ep.cErr <- 0
        if periodic then ep.avgTrbLen <- esit
        ep.maxESITPayload <- esit
    valid

// Prepare replacement rings without publishing them. A failed Configure
// Endpoint command leaves the old rings and their grants intact.
let private usbClsConfigure (hc: Controller) (slot: int) (ifNum: int) (alt: int) =
    if not (usbCeInit hc ()) then 7
    else
        let inBuf = xhciInputBuf hc slot
        let inCtx = dmaBufK inBuf
        let cfg = usbClsCfgPtr hc slot
        let cfgLen = usbClsGet hc slot 4 * 1<bytes>
        let speed = usbClsGet hc slot 6
        let mutable drop = 0
        let mutable add = 1
        let mutable cc = CC_SUCCESS
        let mutable found = ifNum < 0
        let mutable selected = false
        let mutable curIf = 0
        let mutable pos = 0<bytes>
        for dci = 2 to 31 do
            if ifNum >= 0 && (kRd32 hc.usbCeTable (usbCeIf (slot * 32 + dci)) &&& 511) = ifNum + 1 then
                drop <- drop ||| (1 <<< dci)
        kZero inCtx 4096<bytes>
        while pos + 2<bytes> <= cfgLen && cc = CC_SUCCESS do
            let desc = kAdd cfg pos
            let len = kRd8 desc 0<bytes> * 1<bytes>
            let kind = kRd8 desc 1<bytes>
            if not (xhciDescStepValid (int pos) (int len) (int cfgLen)) then cc <- 17
            else
                if kind = USB_DESC_INTERFACE && len >= 9<bytes> then
                    curIf <- kRd8 desc 2<bytes>
                    selected <- (ifNum < 0 || curIf = ifNum) && kRd8 desc 3<bytes> = alt
                    found <- found || selected
                elif selected && kind = USB_DESC_ENDPOINT && len >= 7<bytes> then
                    let a = kRd8 desc 2<bytes>
                    let dci = xhciDciFromAddr a
                    let ty = kRd8 desc 3<bytes> &&& 3
                    let packet = kRd16 desc 4<bytes> &&& 0x7FF
                    let flag = 1 <<< dci
                    let occupied = dci >= 2 && dci <= 31 && kRd32 hc.usbCeTable (usbCeIf (slot * 32 + dci)) <> 0
                    if not (xhciEpDescValid dci ty packet add occupied ((drop &&& flag) <> 0)) then cc <- 17
                    elif packet <> 0 then
                        let ring = dmaPagesTry 1<pages>
                        if not (dmaBufValid ring) then cc <- 7
                        else
                            hc.usbClsNewRing.[dci] <- ring
                            hc.usbClsNewIf.[dci] <- curIf + 1
                            add <- add ||| flag
                            if not (usbClsWriteEndpoint hc inCtx desc len (cfgLen - pos) speed dci ty ring) then cc <- 17
                pos <- pos + len
        if not found && cc = CC_SUCCESS then cc <- 17
        if cc = CC_SUCCESS && (add <> 1 || drop <> 0) then
            let mutable highest = 1
            for dci = 2 to 31 do
                let flag = 1 <<< dci
                if (add &&& flag) <> 0 || ((drop &&& flag) = 0 && kRd32 hc.usbCeTable (usbCeIf (slot * 32 + dci)) <> 0) then highest <- dci
            xhciInputCtrlCtx inCtx add drop
            let slotCtx = kAdd inCtx (hc.xhciCtxSize * 1<bytes>)
            kCopy slotCtx (dmaBufK (xhciOutputBuf hc slot)) (hc.xhciCtxSize * 1<bytes>)
            let mutable sc = kStruct<XhciSlotCtx> slotCtx
            sc.ctxEntries <- highest
            let dma = dmaBufDma inBuf
            cc <- xhciCommand hc (dmaLo32 dma) (dmaHi32 dma) 0 TRB_CONFIGURE_EP (slot <<< 24)
            if cc = XHCI_CC_GONE then xhciFailSlot hc slot
            else usbClsDrainEvents hc ()
        for dci = 2 to 31 do
            let flag = 1 <<< dci
            let key = slot * 32 + dci
            if cc = CC_SUCCESS && (drop &&& flag) <> 0 then usbClsEpOff hc slot dci USB_ECANCELED
            if (add &&& flag) <> 0 then
                let ring = hc.usbClsNewRing.[dci]
                if cc <> CC_SUCCESS then dmaFree ring
                else
                    xhciTrSet hc key 0 (int ring)
                    xhciTrSetRingSize hc key USB_CLS_RING_SIZE
                    xhciTrSet hc key 1 0
                    xhciTrSet hc key 2 1
                    kWr32 hc.usbCeTable (usbCeIf key) hc.usbClsNewIf.[dci]
                hc.usbClsNewRing.[dci] <- 0<dmabuf>
        cc

let private usbClsMarkDequeue (hc: Controller) (key: int) =
    let at = usbCeIf key
    kWr32 hc.usbCeTable at (kRd32 hc.usbCeTable at ||| usbCeNeedsDequeue)

let private usbClsSetDequeue (hc: Controller) (slot: int) (dci: int) =
    let key = slot * 32 + dci
    // Do not restart a stopped endpoint on the failed TD's old dequeue
    // pointer, even if Reset Endpoint succeeded and Set Dequeue did not.
    if dci >= 2 then usbClsMarkDequeue hc key
    let ring = usbCeRing hc slot dci
    let disconnected = xhciDisconnected hc
    if disconnected || not (dmaBufValid ring) then
        xhciFailSlot hc slot
        if disconnected then XHCI_CC_GONE else 0
    else
        let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
        let cc = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc key 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE ((slot <<< 24) ||| (dci <<< 16))
        if cc = CC_SUCCESS && dci >= 2 then
            let at = usbCeIf key
            kWr32 hc.usbCeTable at (kRd32 hc.usbCeTable at &&& ~~~usbCeNeedsDequeue)
        if cc = XHCI_CC_GONE || xhciDisconnected hc then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else cc

let private usbClsResetEp (hc: Controller) (slot: int) (dci: int) =
    if dci >= 2 then usbClsMarkDequeue hc (slot * 32 + dci)
    if xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else
        let cc = xhciCommand hc 0 0 0 TRB_RESET_EP ((slot <<< 24) ||| (dci <<< 16))
        if cc <> CC_SUCCESS then
            if cc = XHCI_CC_GONE || xhciDisconnected hc then
                xhciFailSlot hc slot
                XHCI_CC_GONE
            else cc
        else usbClsSetDequeue hc slot dci

let private usbClsEpReady (hc: Controller) (slot: int) (dci: int) =
    let disconnected = xhciDisconnected hc
    if disconnected then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else
        let epCtx = usbClsEpContext hc slot dci
        if kIsNull epCtx then 19
        elif not (dmaBufValid (usbCeRing hc slot dci)) then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else
            let ep = kStruct<XhciEpCtx> epCtx
            let key = slot * 32 + dci
            let needsDequeue = (kRd32 hc.usbCeTable (usbCeIf key) &&& usbCeNeedsDequeue) <> 0
            let action = xhciEpReadyAction ep.epState needsDequeue disconnected
            if action = -1 then
                xhciFailSlot hc slot
                XHCI_CC_GONE
            elif action = 1 || action = 2 then
                let cc = if action = 1 then usbClsResetEp hc slot dci else usbClsSetDequeue hc slot dci
                let gone = cc = XHCI_CC_GONE || xhciDisconnected hc
                if gone then xhciFailSlot hc slot
                usbClsDrainEvents hc ()
                if gone then
                    usbCeFlush hc key USB_EGONE
                    XHCI_CC_GONE
                elif cc = CC_SUCCESS then
                    usbCeFlush hc key USB_ECANCELED
                    cc
                else cc
            elif action = 0 then CC_SUCCESS
            else 19

let private usbClsEpActive (hc: Controller) (slot: int) (dci: int) =
    slot > 0 && slot < 128 && dci >= 2 && dci <= 31 && not (kIsNull hc.usbCeTable) &&
        kRd32 hc.usbCeTable (usbCeIf (slot * 32 + dci)) <> 0

let private usbClsStop (hc: Controller) (m: int) (slot: int) (dci: int) =
    if not (usbClsEpActive hc slot dci) then usbClsDone m USB_EBADREQ
    else
        let disconnected = xhciDisconnected hc
        if disconnected then
            xhciFailSlot hc slot
            usbCeFlush hc (slot * 32 + dci) USB_EGONE
            usbClsDone m USB_EGONE
        else
            let epCtx = usbClsEpContext hc slot dci
            let cc =
                if kIsNull epCtx then 19
                else
                    let ep = kStruct<XhciEpCtx> epCtx
                    let action = xhciEpStopAction ep.epState disconnected
                    if action = -1 then XHCI_CC_GONE
                    elif action = 1 then usbClsResetEp hc slot dci
                    elif action = 2 then usbClsSetDequeue hc slot dci
                    elif action = 3 then
                        let stopped = xhciCommand hc 0 0 0 TRB_STOP_EP ((slot <<< 24) ||| (dci <<< 16))
                        let next = xhciEpPostStopAction stopped ep.epState (stopped = XHCI_CC_GONE || xhciDisconnected hc)
                        if next = -1 then XHCI_CC_GONE
                        elif next = 2 then usbClsSetDequeue hc slot dci
                        elif next = 1 then usbClsResetEp hc slot dci
                        else stopped
                    else 19
            let gone = cc = XHCI_CC_GONE || xhciDisconnected hc
            if gone then xhciFailSlot hc slot
            usbClsDrainEvents hc ()
            if gone then usbCeFlush hc (slot * 32 + dci) USB_EGONE
            elif cc = CC_SUCCESS then usbCeFlush hc (slot * 32 + dci) USB_ECANCELED
            usbClsDone m (xhciEpCmdStatus cc gone)

let private usbClsBoundary (a: DmaAddr) = xhciBoundary64k (dmaRaw a)

let private usbClsNormal (hc: Controller) (slot: int) (dci: int) (a: DmaAddr) (len: int) (tdSize: int) (flags: int) (owned: bool) =
    xhciTrPutOwned hc slot dci (dmaLo32 a) (dmaHi32 a) (len ||| (tdSize <<< 17)) ((TRB_NORMAL <<< 10) ||| flags) owned

let private usbClsBulk (hc: Controller) (m: int) (slot: int) (dci: int) (out: bool) (maxPacket: int) =
    let p = msgPayloadK m
    let len64 = kRd64 p 16<bytes>
    let off64 = kRd64 p 56<bytes>
    kWr64 p 24<bytes> 0L
    if len64 <= 0L || len64 > (if out then 262144L else 65536L) || off64 < 0L || off64 > 2147483647L - len64 then
        usbClsDone m USB_EBADREQ
    else
        let len = int len64
        let data = bufAtK (bufH (int (kRd64 p 32<bytes>))) (int off64) len
        if kIsNull data then usbClsDone m USB_EBADREQ
        else
            let a = dmaOfKva data
            let zlp = out && maxPacket > 0 && (kRd64 p 64<bytes> &&& 1L) <> 0L && len % maxPacket = 0
            let trbs = xhciBulkTrbCount (dmaRaw a) len zlp
            if not out && trbs <> 1 then usbClsDone m USB_EBADREQ
            else
                let cc = usbClsEpReady hc slot dci
                if cc <> CC_SUCCESS then usbClsDone m (xhciEpCmdStatus cc (xhciDisconnected hc))
                elif not (usbCePush hc slot dci m trbs) then usbClsDone m USB_EAGAIN
                else
                    let key = slot * 32 + dci
                    let start = xhciTrGet hc key 1
                    let cycle = xhciTrGet hc key 2
                    let mutable pos = 0
                    while pos < len do
                        let addr = dmaAdd a (int64 pos * 1L<bytes>)
                        let n = xhciBulkChunkLen (dmaRaw addr) (len - pos)
                        let owned = pos <> 0 || trbs = 1
                        pos <- pos + n
                        let last = pos = len && not zlp
                        let tds = xhciTdSize len pos maxPacket last
                        let flags = if last then 32 ||| (if out then 0 else 4) else 16
                        usbClsNormal hc slot dci addr n tds flags owned
                    if zlp then usbClsNormal hc slot dci (dmaOfDevice 0L) 0 0 32 true
                    // If the endpoint is already running it may fetch the
                    // first TRB before the doorbell. Publish the chain last.
                    if trbs > 1 then
                        let entry = ringSlotK (usbCeRing hc slot dci) 16<bytes> start
                        let ctrl = kRd32 entry 12<bytes>
                        dmaWmb ()
                        kWr32 entry 12<bytes> ((ctrl &&& ~~~1) ||| cycle)
                    xhciRingDoorbell hc slot dci


// Overflow-safe xHCI Isoch TRB TBC and TLBPC fields; returns (-1, -1) on invalid params.
let xhciIsoPacketMeta (len: int) (maxPacket: int) (burst: int) (super: bool) : struct (int * int) =
    if len < 0 || maxPacket <= 0 || burst < 0 || burst > 15 then struct (-1, -1)
    elif not super then struct (0, 0)
    else
        let packets = if len = 0 then 1 else int ((int64 len + int64 maxPacket - 1L) / int64 maxPacket)
        let perBurst = burst + 1
        struct ((packets - 1) / perBurst, (packets - 1) % perBurst)

let private usbClsIsoTrb (hc: Controller) (slot: int) (dci: int) (a: DmaAddr) (len: int) (maxPacket: int) (burst: int) (super: bool) =
    let struct (tbc, tlbpc) = xhciIsoPacketMeta len maxPacket burst super
    if tbc >= 0 then
        let ctrl = (TRB_ISOCH <<< 10) ||| 32 ||| 4 ||| (tbc <<< 7) ||| (tlbpc <<< 16) ||| (1 <<< 31)
        xhciTrPut hc slot dci (dmaLo32 a) (dmaHi32 a) len ctrl

let private usbClsIso (hc: Controller) (m: int) (slot: int) (dci: int) (out: bool) (maxPacket: int) (burst: int) (esit: int) =
    let p = msgPayloadK m
    let n64 = kRd64 p 16<bytes>
    let stride64 = kRd64 p 24<bytes>
    let off64 = kRd64 p 56<bytes>
    if n64 < 1L || n64 > 32L || stride64 <= 0L || stride64 > 2147483647L / n64 || off64 < 0L || off64 > 2147483647L - n64 * stride64 || esit <= 0 || maxPacket <= 0 || burst < 0 || burst > 15 then
        usbClsDone m USB_EBADREQ
    else
        let n = int n64
        let stride = int stride64
        let off = int off64
        let data = bufH (int (kRd64 p 32<bytes>))
        let results = bufAtK (bufH (int (kRd64 p 64<bytes>))) 0 (n * 8)
        let tdMax = min esit stride
        let mutable ok = not (kIsNull results) && off + n * stride <= bufCap (bufRaw data)
        let mutable i = 0
        // Validate and snapshot each TD before publishing any TRB. Buffers
        // can be scatter-gather as long as each individual TD is contiguous.
        while ok && i < n do
            let len64 = if out then kRd64 results (i * 8<bytes>) else int64 tdMax
            if len64 < 0L || len64 > int64 tdMax then ok <- false
            else
                let len = int len64
                let addr = bufAtK data (off + i * stride) len
                if kIsNull addr then ok <- false
                else
                    let dma = dmaOfKva addr
                    if len > usbClsBoundary dma then ok <- false
                    else
                        hc.usbClsIsoAddr.[i] <- dma
                        hc.usbClsIsoLen.[i] <- len
            i <- i + 1
        if not ok then usbClsDone m USB_EBADREQ
        else
            let cc = usbClsEpReady hc slot dci
            if cc <> CC_SUCCESS then usbClsDone m (xhciEpCmdStatus cc (xhciDisconnected hc))
            elif not (usbCePush hc slot dci m n) then usbClsDone m USB_EAGAIN
            else
                if not out then kWr64 p 24<bytes> (int64 tdMax)
                let super = usbClsGet hc slot 6 >= XSPEED_SUPER
                for td = 0 to n - 1 do
                    usbClsIsoTrb hc slot dci hc.usbClsIsoAddr.[td] hc.usbClsIsoLen.[td] maxPacket burst super
                xhciRingDoorbell hc slot dci

let private usbClsAsync (hc: Controller) (m: int) (slot: int) (dci: int) (op: int) =
    if not (usbClsEpActive hc slot dci) then usbClsDone m USB_EBADREQ
    else
        let epCtx = usbClsEpContext hc slot dci
        if kIsNull epCtx then usbClsDone m USB_EBADREQ
        else
            let ep = kStruct<XhciEpCtx> epCtx
            if (op = 12 && ep.epType = EP_BULK_IN) || (op = 13 && ep.epType = EP_INTR_IN) || (op = 16 && ep.epType = EP_BULK_OUT) then
                usbClsBulk hc m slot dci (op = 16) ep.maxPacketSize
            elif (op = 14 && ep.epType = 5) || (op = 17 && ep.epType = 1) then
                usbClsIso hc m slot dci (op = 17) ep.maxPacketSize ep.maxBurstSize ep.maxESITPayload
            else usbClsDone m USB_EBADREQ

// A control Data Stage TRB must not cross a 64 KiB boundary. Reserve enough
// contiguous pages to select such a span, returning the unused pages.
let usbClsCfgAlloc (len: int) =
    if len <= 0 || len > 65535 then kptrNull
    else
    let pages = (len + 4095) / 4096
    let extra = if pages > 1 then 15 else 0
    let raw = pageAllocContiguousK (pages + extra)
    if kIsNull raw then kptrNull
    else
        let mis = int (int64 (dmaOfKva raw) &&& 65535L)
        let skip = if pages = 1 || mis = 0 then 0 else (65536 - mis) / 4096
        let mutable i = 0
        while i < pages + extra do
            if i < skip || i >= skip + pages then pageFreeK (kAdd raw ((i * 4096) * 1<bytes>))
            i <- i + 1
        let out = kAdd raw ((skip * 4096) * 1<bytes>)
        kZero out ((pages * 4096) * 1<bytes>)
        out

let usbClsCfgFree (cfg: KPtr) (len: int) =
    if not (kIsNull cfg) && len > 0 then
        let mutable i = 0
        while i < (len + 4095) / 4096 do
            pageFreeK (kAdd cfg ((i * 4096) * 1<bytes>))
            i <- i + 1

// Probe registered interfaces before handing an unclaimed device to the
// built-in HID/MSC paths. Keep the complete descriptor in kernel memory until
// the class controller process has configured and announced the slot.
let private usbClsProbe (hc: Controller) (slot: int) =
    if hc.classes.Length = 0 then 0
    else
        let cfg = pageAllocContiguousK 1
        if kIsNull cfg then 0
        else
            kZero cfg 4096<bytes>
            let hcc = usbGetDescriptor hc slot USB_DESC_CONFIG 0 cfg 9
            let hAction = xhciUsbClsProbeAction hcc (xhciDisconnected hc) true
            let len = kRd8 cfg 2<bytes> ||| (kRd8 cfg 3<bytes> <<< 8)
            if hAction <> 1 || len < 9 then
                pageFreeK cfg
                if hAction = XHCI_CC_GONE then
                    xhciFailSlot hc slot
                    XHCI_CC_GONE
                else 0
            else
                let cfg2 =
                    if len <= 4096 then cfg
                    else
                        pageFreeK cfg
                        usbClsCfgAlloc len
                if kIsNull cfg2 then 0
                else
                let cfg = cfg2
                kZero cfg (len * 1<bytes>)
                let cc = usbGetDescriptor hc slot USB_DESC_CONFIG 0 cfg len
                let ccAction = xhciUsbClsProbeAction cc (xhciDisconnected hc) true
                if ccAction = XHCI_CC_GONE then
                    usbClsCfgFree cfg len
                    xhciFailSlot hc slot
                    XHCI_CC_GONE
                else
                let mutable pos = 0
                let mutable ring = 0
                let mutable ifnum = 0
                let mutable key = 0
                if ccAction = 1 then
                    while pos + 2 <= len && ring = 0 do
                        let n = kRd8 cfg (pos * 1<bytes>)
                        if n < 2 || pos + n > len then pos <- len
                        else
                            if kRd8 cfg ((pos + 1) * 1<bytes>) = USB_DESC_INTERFACE && n >= 9 then
                                let c = kRd8 cfg ((pos + 5) * 1<bytes>)
                                let s = kRd8 cfg ((pos + 6) * 1<bytes>)
                                let p = kRd8 cfg ((pos + 7) * 1<bytes>)
                                ring <- usbClsMatch hc c s p
                                if ring <> 0 then
                                    ifnum <- kRd8 cfg ((pos + 2) * 1<bytes>)
                                    key <- c ||| (s <<< 8) ||| (p <<< 16)
                            pos <- pos + n
                if ring = 0 then
                    usbClsCfgFree cfg len
                    0
                else
                    let dest = hc.classes.[ring - 1].NoticePort
                    let reader = procIdentityForSerial (endpointReceiverForSend dest)
                    let req = ringCreateBoundMessages 64 reader (currentProcIdentity ())
                    if req = 0 then
                        usbClsCfgFree cfg len
                        if xhciDisconnected hc then
                            xhciFailSlot hc slot
                            XHCI_CC_GONE
                        else 0
                    else
                        let setcc = usbSetConfig hc slot (kRd8 cfg 5<bytes>)
                        let setAction = xhciUsbClsProbeAction setcc (xhciDisconnected hc) false
                        if setAction <> 1 then
                            ringFree req
                            usbClsCfgFree cfg len
                            if setAction = XHCI_CC_GONE then
                                xhciFailSlot hc slot
                                XHCI_CC_GONE
                            else 0
                        else
                            usbClsSet hc slot 0 ring
                            usbClsSet hc slot 1 ifnum
                            usbClsSet hc slot 2 key
                            usbClsSet hc slot 3 req
                            usbClsSet hc slot 4 len
                            usbClsSet hc slot 5 (xhciDevice hc slot).rootPort
                            usbClsSet hc slot 6 (xhciDevice hc slot).speed
                            usbClsCfgPtrSet hc slot cfg
                            putS "[USB] class claimed slot="
                            putd slot
                            putS " if="
                            putd ifnum
                            nl ()
                            1

// Return the readiness condition for a deferred publication. A permanent
// failure (lost peer or invalid grant) has no condition to wait for.
let private usbClsNotice (hc: Controller) slot kind =
    let binding = usbClsGet hc slot 0
    let tx = hc.classes.[binding - 1].NoticePort
    let receiver = endpointReceiverForSend tx
    if receiver <= 0 then struct (false, Never)
    elif endpointSendRoom tx = 0 then struct (false, EndpointWritable (tx, 1))
    else
        let len = if kind = 1 then usbClsGet hc slot 4 else 0
        let n = len + usbNoticeBytes
        let epoch = bufGeneration ()
        let buf = bufAlloc n
        if buf = 0 then struct (false, BuffersChanged epoch)
        else
            let ptr = bufAtK (bufH buf) 0 n
            if kIsNull ptr then
                bufRelease buf
                struct (false, Never)
            else
            if kind = 1 then kCopy ptr (usbClsCfgPtr hc slot) (len * 1<bytes>)
            let p = kAdd ptr (len * 1<bytes>)
            kWr32 p 0<bytes> kind
            kWr32 p 4<bytes> (slot <<< 8)
            kWr32 p 8<bytes> (usbClsGet hc slot 6)
            kWr32 p 12<bytes> (usbClsGet hc slot 3)
            kWr32 p 16<bytes> (usbClsGet hc slot 5)
            kWr32 p 20<bytes> (usbClsGet hc slot 1)
            kWr32 p 24<bytes> (usbClsGet hc slot 2)
            bufSetLen buf n
            let mutable sent = false
            if bufShareTo buf receiver = 1 then
                sent <- endpointTrySendTo tx receiver buf = 1
                if not sent then bufCancelGrant buf receiver
            bufRelease buf
            struct (sent, Never)

let private usbClsPrepareReply req m =
    let p = msgPayloadK m
    let writer = ringBoundWriterIdentity req
    let reply = int (kRd64 p 40<bytes>)
    let valid = writer <> 0L<procidentity> && ringBoundReaderIdentity reply = writer &&
                ringBoundWriterIdentity reply = currentProcIdentity ()
    if not valid then kWr64 p 40<bytes> 0L
    let taken = usbClsTake (int (int64 writer >>> 32)) m
    valid && taken

let private usbEp0CtrlResult (hc: Controller) (slot: int) (cc: int) =
    let finalCc = if cc = 6 then xhciHubControlResult cc (usbClsResetEp hc slot 1) else cc
    if finalCc = XHCI_CC_GONE || xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else finalCc

// A request without data, unless an earlier error left endpoint 0 halted.
let private usbEp0Request (hc: Controller) slot bm request value index =
    let ctx = usbClsEpContext hc slot 1
    if kIsNull ctx then 19
    else
        let ep0 = kStruct<XhciEpCtx> ctx
        if ep0.epState = 2 then 19
        else usbEp0CtrlResult hc slot (xhciControlXfer hc slot bm request value index 0 kptrNull 0)

// CLEAR_FEATURE(ENDPOINT_HALT): also returns the device's data toggle to DATA0,
// whether or not the endpoint was halted (USB 2.0 9.4.5).
let private usbClearFeatureHalt (hc: Controller) slot dci =
    usbEp0Request hc slot 0x02 1 0 ((dci >>> 1) ||| ((dci &&& 1) <<< 7))

// Restart one halted endpoint of a built-in interface past its failed transfer,
// with the data toggles of both sides reset. Its siblings keep running. This does
// nothing for an endpoint which is not halted: see usbMscRecover for those.
let private xhciClearHalt (hc: Controller) slot dci =
    let ctx = usbClsEpContext hc slot dci
    let ring = usbCeRing hc slot dci
    if kIsNull ctx || not (dmaBufValid ring) then 19
    else
        let ep = kStruct<XhciEpCtx> ctx
        if ep.epState <> 2 then CC_SUCCESS
        else
            let key = slot * 32 + dci
            let flags = (slot <<< 24) ||| (dci <<< 16)
            let mutable cc = xhciCommand hc 0 0 0 TRB_RESET_EP flags
            if cc = CC_SUCCESS then
                let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                cc <- xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc key 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE flags
            if cc = CC_SUCCESS then cc <- usbClearFeatureHalt hc slot dci
            cc

// Pure control-transfer actual byte count: never leak stale bounce bytes on error or residue > len.
let xhciCtrlActualLen (cc: int) (len: int) (residue: int) : int =
    if len <= 0 then 0
    elif cc = CC_SUCCESS then len
    elif cc = CC_SHORT_PACKET && residue >= 0 && residue <= len then len - residue
    else 0
let private xhciRecovered (hc: Controller) slot cc =
    if cc = XHCI_CC_GONE || cc = XHCI_CC_TIMEOUT || xhciDisconnected hc then xhciFailSlot hc slot
    cc = CC_SUCCESS && (xhciDevice hc slot).failed = 0

let private usbClsCtrl (hc: Controller) (m: int) (slot: int) =
    let p = msgPayloadK m
    let setup = kRd64 p 16<bytes>
    let bm = int (setup &&& 255L)
    let rq = int ((setup >>> 8) &&& 255L)
    let value = int ((setup >>> 16) &&& 65535L)
    let index = int ((setup >>> 32) &&& 65535L)
    let len64 = kRd64 p 24<bytes>
    let off64 = kRd64 p 56<bytes>
    let b = int (kRd64 p 32<bytes>)
    let valid = len64 >= 0L && len64 <= 65535L && off64 >= 0L && off64 <= 2147483647L - len64
    let len = if valid then int len64 else 0
    let data = if valid && len > 0 then bufAtK (bufH b) (int off64) len else kptrNull
    let owned = (bm &&& 0x60) = 0 && (rq = 5 || rq = 9 || rq = 11)
    if owned || not valid || (len > 0 && kIsNull data) then
        usbClsDone m -22
    else
        let crosses = len > 0 && (int64 (dmaOfKva data) &&& 65535L) + int64 len > 65536L
        let bounce = if crosses then usbClsCfgAlloc len else kptrNull
        if crosses && kIsNull bounce then usbClsDone m -12
        else
            let dir = (bm >>> 7) &&& 1
            let dmaData = if crosses then bounce else data
            if crosses && dir = 0 then kCopy bounce data (len * 1<bytes>)
            let cc = usbEp0CtrlResult hc slot (xhciControlXfer hc slot bm rq value index len dmaData dir)
            let residue = hc.xEvtStatus &&& 0xFFFFFF
            let actual = xhciCtrlActualLen cc len residue
            if crosses then
                if dir = 1 && (cc = CC_SUCCESS || cc = CC_SHORT_PACKET) && actual > 0 then
                    kCopy data bounce (actual * 1<bytes>)
                usbClsCfgFree bounce len
            kWr64 p 24<bytes> (int64 actual)
            usbClsDone m (xhciEpCmdStatus cc (cc = XHCI_CC_GONE || xhciDisconnected hc))

let private usbClsServe (hc: Controller) (owner: int) (m: int) =
    let p = msgPayloadK m
    let op = int (kRd64 p 0<bytes>)
    let unit = int (kRd64 p 8<bytes>)
    let slot = unit >>> 8
    let dci = unit &&& 31
    if not (usbClsPrepareReply (usbClsGet hc owner 3) m) then usbClsDone m -22
    elif slot = 0 || slot <> owner || usbClsGet hc slot 0 = 0 then usbClsDone m -19
    elif op = 10 then usbClsCtrl hc m slot
    elif op = 11 then
        let arg = int (kRd64 p 16<bytes>)
        let ifnum = arg &&& 255
        let alt = (arg >>> 8) &&& 255
        let altOff = usbCeAltStart + (slot * 256 + ifnum) * 1<bytes>
        let previous = kRd8 hc.usbCeTable altOff
        let cc = usbClsConfigure hc slot ifnum alt
        if cc <> CC_SUCCESS then usbClsDone m (xhciEpCmdStatus cc (cc = XHCI_CC_GONE || xhciDisconnected hc))
        else
            let mutable cc2 = xhciControlXfer hc slot 1 11 alt ifnum 0 kptrNull 0
            if cc2 = CC_SUCCESS then
                if xhciDisconnected hc then
                    xhciFailSlot hc slot
                    cc2 <- XHCI_CC_GONE
                else kWr8 hc.usbCeTable altOff alt
            else
                cc2 <- usbEp0CtrlResult hc slot cc2
                if cc2 <> XHCI_CC_GONE && not (xhciDisconnected hc) then
                    let restored = usbClsConfigure hc slot ifnum previous
                    if restored = XHCI_CC_GONE then cc2 <- XHCI_CC_GONE
                    elif restored <> CC_SUCCESS then
                        putS "[USB] failed to restore interface after SET_INTERFACE error\n"
            usbClsDone m (xhciEpCmdStatus cc2 (cc2 = XHCI_CC_GONE || xhciDisconnected hc))
    elif op = 15 then usbClsStop hc m slot dci
    elif op = 12 || op = 13 || op = 14 || op = 16 || op = 17 then usbClsAsync hc m slot dci op
    else usbClsDone m -22

// Hardware is quiesced. Close request publication before settling every
// accepted message and dropping its grant, then tell the bound notice peer.
let private usbClsRetire (hc: Controller) slot =
    if usbClsGet hc slot 0 <> 0 then
        let req = usbClsGet hc slot 3
        hc.watchDirty <- true
        ringStopBoundWriter req |> ignore
        usbClsFlushSlot hc slot
        let mutable m = usbClassDecode (ringTryRead req)
        while m > 0 do
            if msgSize m = 72 then
                usbClsPrepareReply req m |> ignore
                usbClsDone m USB_EGONE
            else msgRelease m
            m <- usbClassDecode (ringTryRead req)
        if usbClsGet hc slot 7 = 2 then usbClsNotice hc slot 2 |> ignore
        usbDriver hc slot 10
        ringFree req
        usbClsCfgFree (usbClsCfgPtr hc slot) (usbClsGet hc slot 4)
        kZero (kAdd hc.usbClsState ((256 + slot * 64) * 1<bytes>)) 64<bytes>

// --- Device descriptors and built-in classes ---

let private usbTransferOk cc = cc = CC_SUCCESS || cc = CC_SHORT_PACKET

let private xhciDeviceDescriptor (hc: Controller) slot =
    let speed = (xhciDevice hc slot).speed
    let buf = hc.xhciDescBuf
    // A full-speed device can advertise a larger EP0 packet size than the
    // 8-byte default. Update the controller before fetching the full descriptor.
    let mutable ok = true
    if speed = XSPEED_FULL then
        let cc8 = usbGetDescriptor hc slot USB_DESC_DEVICE 0 buf 8
        ok <- usbTransferOk cc8
        if not ok && (cc8 = XHCI_CC_GONE || xhciDisconnected hc) then
            xhciFailSlot hc slot
        if ok then
            let packet = kRd8 buf 7<bytes>
            if not (xhciFsEp0PacketValid packet) then ok <- false
            elif packet <> 8 then
                let epCtx = usbClsEpContext hc slot 1
                if kIsNull epCtx then ok <- false
                else
                    let ctx = dmaBufK (xhciInputBuf hc slot)
                    let ep = kAdd ctx (2 * hc.xhciCtxSize * 1<bytes>)
                    kCopy ep epCtx (hc.xhciCtxSize * 1<bytes>)
                    let mutable ep0 = kStruct<XhciEpCtx> ep
                    ep0.maxPacketSize <- packet
                    xhciInputCtrlCtx ctx 2 0
                    let evalCc = xhciInputCommand hc slot TRB_EVALUATE_CTX
                    let evalRes = xhciConfigureEpResult evalCc (xhciDisconnected hc)
                    if evalRes = XHCI_CC_GONE then xhciFailSlot hc slot
                    ok <- evalRes = CC_SUCCESS
    if ok then
        let cc18 = usbGetDescriptor hc slot USB_DESC_DEVICE 0 buf 18
        if usbTransferOk cc18 then
            if xhciDisconnected hc then
                xhciFailSlot hc slot
                false
            else true
        else
            if cc18 = XHCI_CC_GONE || xhciDisconnected hc then xhciFailSlot hc slot
            false
    else false

let private xhciDci (desc: KPtr) =
    xhciDciFromAddr (kRd8 desc 2<bytes>)

// Built-in endpoint DCI validation: odd IN DCI in 3..31, optional even OUT DCI in 2..30 distinct from IN.
let xhciBuiltinDcisValid (inDci: int) (outDci: int) : bool =
    inDci >= 2 && inDci <= 31 && (inDci &&& 1) = 1 &&
    (outDci = 0 || (outDci >= 2 && outDci <= 31 && (outDci &&& 1) = 0 && outDci <> inDci))

let private xhciBuiltinEp (hc: Controller) slot ctx (cfg: KPtr) cfgLen (desc: KPtr) kind =
    let dci = xhciDci desc
    let remaining = cfgLen - int (kDiff desc cfg) * 1<bytes>
    // Never replace the ring of an endpoint that another interface owns.
    let ring = if dmaBufValid (usbCeRing hc slot dci) then 0<dmabuf> else xhciAllocTrRing hc slot dci
    if not (dmaBufValid ring) then false
    elif usbClsWriteEndpoint hc ctx desc (kRd8 desc 0<bytes> * 1<bytes>) remaining (xhciDevice hc slot).speed dci kind ring then true
    else
        xhciFreeTrRing hc slot dci
        false

// Adds the endpoints of one interface. Those of the interfaces configured before
// it are neither added nor dropped here, so they keep running, and stay within
// the context entries.
let private xhciConfigureBuiltin (hc: Controller) slot cfg cfgLen inDesc outDesc kind ports ttt =
    let inDci = xhciDci inDesc
    let outDci = if kIsNull outDesc then 0 else xhciDci outDesc
    if not (xhciBuiltinDcisValid inDci outDci) then 0
    else
    let ctx = dmaBufK (xhciInputBuf hc slot)
    kZero ctx 4096<bytes>
    let add = 1 ||| (1 <<< inDci) ||| (1 <<< outDci)
    xhciInputCtrlCtx ctx add 0
    let scPtr = kAdd ctx (hc.xhciCtxSize * 1<bytes>)
    kCopy scPtr (dmaBufK (xhciOutputBuf hc slot)) (hc.xhciCtxSize * 1<bytes>)
    let mutable sc = kStruct<XhciSlotCtx> scPtr
    sc.ctxEntries <- max sc.ctxEntries (max inDci outDci)
    sc.dw3 <- 0
    if ports <> 0 then
        sc.hub <- 1
        sc.numPorts <- ports
        // Use the default (single-TT) interface on high-speed USB2 hubs.
        sc.dw2 <- sc.dw2 ||| (ttt <<< 16)
    if not (xhciBuiltinEp hc slot ctx cfg cfgLen inDesc kind) then 0
    elif outDci <> 0 && not (xhciBuiltinEp hc slot ctx cfg cfgLen outDesc kind) then
        xhciFreeTrRing hc slot inDci
        0
    else
        let cc = xhciInputCommand hc slot TRB_CONFIGURE_EP
        let result = xhciConfigureEpResult cc (xhciDisconnected hc)
        if result = XHCI_CC_GONE then xhciFailSlot hc slot
        result

let private usbHubControl (hc: Controller) slot bm request value index len buf =
    usbEp0CtrlResult hc slot (xhciControlXfer hc slot bm request value index len buf (bm >>> 7))

let private usbHubPortFeatureCc (hc: Controller) slot request feature port =
    usbHubControl hc slot 0x23 request feature port 0 kptrNull

let private xhciWaitMs (hc: Controller) (duration: int64<ms>) =
    xhciSettleUntil hc (deadlineInMs duration)

// One private page per hub: the earliest pending sample at offset zero,
// then up to 127 port records (next sample, limit, stable-until, level).
let private usbHubMaxPorts = 127
let private usbHubPortState state port = kAdd state (port * 32<bytes>)

let private xhciConfigureHub (hc: Controller) slot cfg cfgLen ep =
    let desc = kAdd hc.xhciDescBuf 4080<bytes>
    kZero desc 7<bytes>
    let cc = usbHubControl hc slot 0xA0 6 (USB_DESC_HUB <<< 8) 0 7 desc
    if cc = XHCI_CC_GONE || xhciDisconnected hc then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    else
    let ports = kRd8 desc 2<bytes>
    let chars = kRd16 desc 3<bytes>
    let powerDelay = int64 (kRd8 desc 5<bytes>) * 2L<ms>
    let mutable dev = xhciDevice hc slot
    let packet = kRd16 ep 4<bytes> &&& 0x7FF
    if usbTransferOk cc && xhciHubDescValid (kRd8 desc 1<bytes>) ports packet usbHubMaxPorts then
        let ttt = if dev.speed = XSPEED_HIGH then (chars >>> 5) &&& 3 else 0
        let cfgCc = xhciConfigureBuiltin hc slot cfg cfgLen ep kptrNull 3 ports ttt
        if cfgCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif cfgCc <> CC_SUCCESS then 0
        else
            let debounce = pageAllocK ()
            if kIsNull debounce then 0
            else
                let bitmap = dmaPagesTry 1<pages>
                if not (dmaBufValid bitmap) then
                    pageFreeK debounce
                    0
                else
                    kWrDeadline debounce 0<bytes> deadlineNever
                    // All USB2 ports are powered before the initial scan; later
                    // scans are driven by the hub's status change endpoint.
                    // Publish hub state only after port power and power-on delay succeed.
                    let mutable portPowerGone = false
                    for port = 1 to ports do
                        kWrDeadline (usbHubPortState debounce port) 0<bytes> deadlineNever
                        if not portPowerGone then
                            let pwrCc = usbHubPortFeatureCc hc slot 3 8 port
                            if pwrCc = XHCI_CC_GONE || xhciDisconnected hc then portPowerGone <- true
                            elif pwrCc <> CC_SUCCESS then putS "[USB] Hub port power failed\n"
                    if portPowerGone || xhciDisconnected hc then
                        dmaFree bitmap
                        pageFreeK debounce
                        xhciFailSlot hc slot
                        XHCI_CC_GONE
                    else
                        xhciWaitMs hc (max powerDelay 100L<ms>)
                        if xhciDisconnected hc then
                            dmaFree bitmap
                            pageFreeK debounce
                            xhciFailSlot hc slot
                            XHCI_CC_GONE
                        else
                            hc.hubDebounce.[slot] <- debounce
                            dev.hubPorts <- ports
                            dev.hubDci <- xhciDci ep
                            dev.hubBuffer <- int bitmap
                            hc.hubInitPending.[slot] <- true
                            hc.servicePending <- true
                            putS "[USB] Hub ready slot="
                            putd slot
                            putS " ports="
                            putd ports
                            nl ()
                            CC_SUCCESS
    else 0

// Overwrites the descriptor buffer: no interface may still be described there.
// A stall costs only the serial number, and must not leave endpoint 0 halted.
let private xhciMedia (hc: Controller) slot config mscInterface =
    let buf = hc.xhciDescBuf
    let mutable id = 0
    let mutable serial = [||]
    if usbTransferOk (usbEp0CtrlResult hc slot (usbGetDescriptor hc slot USB_DESC_DEVICE 0 buf 18)) then
        id <- kRd32 buf 8<bytes>
        let index = kRd8 buf 16<bytes>
        if index <> 0 && usbTransferOk (usbEp0CtrlResult hc slot (usbGetDescriptor hc slot 3 0 buf 4)) &&
           xhciStringDescLenValid (kRd8 buf 0<bytes>) (kRd8 buf 1<bytes>) 4 254 then
            let lang = kRd16 buf 2<bytes>
            let setup = (3 <<< 8) ||| index
            if usbTransferOk (usbEp0CtrlResult hc slot (xhciControlXfer hc slot 0x80 6 setup lang 254 buf 1)) then
                let len = kRd8 buf 0<bytes>
                if xhciStringDescLenValid len (kRd8 buf 1<bytes>) 4 254 then
                    serial <- Array.zeroCreate ((len - 2) / 2)
                    for i = 0 to serial.Length - 1 do serial.[i] <- kRd16 buf ((2 + 2 * i) * 1<bytes>)
    let dev = xhciDevice hc slot
    { Root = dev.rootPort; Route = dev.route; VidPid = id
      ConfigValue = config; MscInterface = mscInterface; Serial = serial }

let private usbMscForget (hc: Controller) =
    hc.mscSlot <- 0
    hc.mscGeneration <- 0
    hc.media <- None
    hc.blocks <- 0L<blk>
    hc.blockSize <- 0<bytes/blk>

let private xhciSameMedia a b =
    match a, b with
    | Some x, Some y when x.Root = y.Root && x.Route = y.Route && x.VidPid = y.VidPid &&
                          x.ConfigValue = y.ConfigValue && x.MscInterface = y.MscInterface &&
                          x.Serial.Length > 0 && x.Serial.Length = y.Serial.Length ->
        let mutable i = 0
        while i < x.Serial.Length && x.Serial.[i] = y.Serial.[i] do i <- i + 1
        i = x.Serial.Length
    | _ -> false

// A report-protocol pointer supplies the bit layout, not a boot-mouse packet.
// This built-in path accepts one input report in a Generic Desktop Mouse
// application (optionally numbered), with absolute axes and optional wheel/buttons.
let private usbTabletLayout (desc: KPtr) length packet =
    let fields: UsbPointerField[] = Array.zeroCreate 8
    let usages = Array.zeroCreate 8
    let mutable valid = true
    let mutable pos = 0
    let mutable bits = 0
    let mutable page = 0
    let mutable low = 0
    let mutable high = 0
    let mutable width = 0
    let mutable count = 0
    let mutable id = 0
    let mutable depth = 0
    let mutable application = false
    let mutable locals = 0
    let mutable usageMin = -1
    let mutable usageMax = -1
    while valid && pos < length do
        let prefix = kRd8 desc (pos * 1<bytes>)
        let bytes = xhciHidItemLen prefix pos length
        if bytes < 0 then valid <- false
        else
            let payload = (pos + 1) * 1<bytes>
            let value = if bytes = 2 then kRd16 desc payload elif bytes = 1 then kRd8 desc payload else 0
            let signedValue = xhciHidSignExtend value bytes
            let tag = prefix >>> 4
            match (prefix >>> 2) &&& 3 with
            | 0 ->
                if tag = 10 then
                    if depth = 0 then
                        valid <- not application && value = 1 && page = 1 && locals = 1 && usages.[0] = 2
                        application <- valid
                    depth <- depth + 1
                elif tag = 12 then
                    depth <- depth - 1
                    valid <- depth >= 0
                elif tag = 8 then
                    valid <- xhciHidInputValid depth width count bits packet
                    if valid then
                        if value &&& 3 = 2 then
                            for i = 0 to count - 1 do
                                let usageAtI = if i < locals then usages.[i] else -1
                                let usageLast = if locals > 0 then usages.[locals - 1] else -1
                                let usage = xhciHidUsageAt i locals usageAtI usageLast usageMin usageMax
                                let field = xhciHidFieldIndex page value low high width usage
                                if field >= 0 then
                                    if fields.[field].Width <> 0 then valid <- false
                                    else fields.[field] <- { Bit = bits + i * width; Width = width; Min = low; Max = high }
                        bits <- bits + width * count
                locals <- 0
                usageMin <- -1
                usageMax <- -1
            | 1 ->
                match tag with
                | 0 -> page <- value
                | 1 -> low <- signedValue
                | 2 -> high <- if low < 0 then signedValue else value
                | 7 -> width <- value
                | 8 ->
                    valid <- xhciHidReportIdValid bits value
                    id <- value
                    bits <- 8
                | 9 -> count <- value
                | 10 | 11 -> valid <- false // No global state stack in a single-report pointer.
                | _ -> ()
            | 2 ->
                if tag = 0 then
                    if locals = usages.Length then valid <- false
                    else
                        usages.[locals] <- value
                        locals <- locals + 1
                elif tag = 1 then usageMin <- value
                elif tag = 2 then usageMax <- value
            | _ -> valid <- false
            pos <- pos + 1 + bytes
    if valid && application && depth = 0 && fields.[0].Width > 0 && fields.[1].Width > 0 then
        Some { Bytes = ((bits + 7) / 8) * 1<bytes>; Id = id; Fields = fields }
    else None

// Built-in TRs occupy the first 64 * 16 bytes of a private DMA page; the
// remainder holds one report.
let private usbReportSpace = 4096 - TR_RING_SIZE * 16

// bytes is the longest input report under any ID, so one transfer retires any
// report: HID ends every shorter multi-packet report with a short packet. Whole
// packets keep an oversized last packet from halting the endpoint.
let private xhciTouchTransfer bytes packet = (bytes + packet - 1) / packet * packet * 1<bytes>

// An invalid touchscreen stays unbound rather than becoming some other pointer.
let private usbReportLayout (desc: KPtr) length packet =
    match Touchscreen.probe (fun i -> kRd8 desc (i * 1<bytes>)) length (usbReportSpace / packet * packet) with
    | Touchscreen.Screen layout -> Some (TouchLayout (layout, xhciTouchTransfer layout.InputBytes packet))
    | Touchscreen.Invalid ->
        putS "[USB] HID report descriptor malformed or unsupported\n"
        None
    | Touchscreen.NotScreen ->
        match usbTabletLayout desc length packet with
        | Some report -> Some (TabletLayout report)
        | None -> None

let private xhciReportLayout (hc: Controller) slot intf length packet =
    let buf = hc.hidDescBuf
    if length <= 0 || length > 4096 then struct (None, false)
    else
        kZero buf (length * 1<bytes>)
        let cc = xhciControlXfer hc slot 0x81 6 (USB_DESC_HID_REPORT <<< 8) intf length buf 1
        let action = xhciHidCtrlAction cc (xhciDisconnected hc)
        if action = XHCI_CC_GONE then
            xhciFailSlot hc slot
            struct (None, true)
        elif action = 1 then
            struct (usbReportLayout buf length packet, false)
        elif action = 2 then
            struct (None, usbEp0CtrlResult hc slot cc = XHCI_CC_GONE)
        else
            struct (None, false)

let private usbMouseAmong (hids: UsbHid[]) =
    let mutable found = false
    for i = 0 to hids.Length - 1 do
        match hids.[i].Kind with
        | HidMouse _ -> found <- true
        | _ -> ()
    found

// Mice share one lane. A failed slot no longer delivers, even if its teardown
// is still pending, so it only counts when live is false.
let private usbHasMouse (hc: Controller) live =
    let mutable found = false
    for slot = 1 to hc.xhciMaxSlots do
        if usbMouseAmong hc.hid.[slot] && (not live || (xhciDevice hc slot).failed = 0) then found <- true
    found

// Hotplug can outpace a stalled consumer. Keep at most one queued record,
// holding the latest state: no mouse report is delivered behind it before the
// queue drains. Drop already sent entries before appending, so repeated
// changes never outgrow the queue.
let private usbRelativePost (hc: Controller) attached =
    let header = inputHeader INPUT_CAP hc.mouse INPUT_CAP_REL_XY
    let mutable queued = false
    for i = hc.hidHead to hc.hidTail - 1 do
        let struct (pending, _, stamp) = hc.hidQueue.[i]
        if pending = header then
            hc.hidQueue.[i] <- struct (header, attached, stamp)
            queued <- true
    if not queued then
        if hc.hidHead > 0 then
            let count = hc.hidTail - hc.hidHead
            for i = 0 to count - 1 do hc.hidQueue.[i] <- hc.hidQueue.[hc.hidHead + i]
            hc.hidHead <- 0
            hc.hidTail <- count
        hc.hidStamp <- cycles ()
        usbHidPost hc INPUT_CAP hc.mouse INPUT_CAP_REL_XY attached

let private usbMouseDetached (hc: Controller) slot =
    if usbMouseAmong hc.hid.[slot] && not (usbHasMouse hc true) then usbRelativePost hc 0

// A controller which could not be stopped or reset keeps its slots pinned.
let private usbRelativeStopped (hc: Controller) =
    if hc.mode = Unavailable && usbHasMouse hc false then usbRelativePost hc 0

// Input device of a new touchscreen on this slot, or 0 if there are too many.
// The consumer tells contacts apart by lane, device and touch slot, so no two
// bound screens of this controller's lane may share one. The first of a slot
// is 32 + slot and any others come from above all of those. A device is free
// again once its slot is retired, with every cancel already posted ahead of
// whatever the next owner sends.
let private usbTouchDevice (hc: Controller) slot =
    let taken = Array.zeroCreate 256
    let mutable screens = 0
    for other = 1 to hc.xhciMaxSlots do
        for hid in hc.hid.[other] do
            match hid.Kind with
            | HidTouch (_, device) ->
                taken.[device] <- true
                screens <- screens + 1
            | _ -> ()
    if screens >= xhciSlotLimit then 0
    elif not taken.[32 + slot] then 32 + slot
    else
        let mutable device = 32 + xhciSlotLimit + 1
        while taken.[device] do device <- device + 1
        device

let private xhciHidAdd (hc: Controller) slot hid =
    hc.hid.[slot] <- Array.append hc.hid.[slot] [| hid |]
    xhciHidArm hc slot hid

let private xhciBindHid (hc: Controller) slot dci keyboard layout =
    // The report follows the ring in its page (bounded by the 11-bit
    // wMaxPacketSize, or usbReportSpace for a touchscreen) and is reclaimed
    // with it, only after the slot has stopped.
    let ring = xhciTrGet hc (slot * 32 + dci) 0 * 1<dmabuf>
    let buf = kAdd (dmaBufK ring) (TR_RING_SIZE * 16<bytes>)
    let bind kind size =
        let hid = { Dci = dci; Kind = kind; Buffer = buf; Bytes = size
                    Trb = dmaOfDevice 0L; Ready = 0; Received = 0L<tsc>; Buttons = 0; Live = true
                    Halted = false; Faults = 0 }
        xhciHidAdd hc slot hid
    match layout with
    | Some (TabletLayout report) ->
        bind (HidTablet report) report.Bytes
        putS "[USB] Tablet ready\n"
    | Some (TouchLayout (screen, transfer)) ->
        let input = usbTouchDevice hc slot
        if input = 0 then putS "[USB] Touchscreen ignored; too many\n"
        else
            let device =
                Touchscreen.create screen (fun i -> kRd8 buf (i * 1<bytes>))
                    (fun code value -> usbHidPost hc INPUT_TOUCH input code value)
            bind (HidTouch (device, input)) transfer
            putS "[USB] Touchscreen ready\n"
    | None ->
        match rtActorOpen 6 with
        | None -> putS "[USB] Boot HID driver unavailable\n"
        | Some instance when keyboard ->
            bind (HidKeyboard (UsbHidHost.openKeyboard instance (usbKeyboardPost hc))) 8<bytes>
            putS "[USB] Keyboard ready\n"
        | Some instance ->
            if not (usbHasMouse hc true) then usbRelativePost hc 1
            bind (HidMouse instance) 8<bytes>
            putS "[USB] Mouse ready\n"

let private usbHidRetries = 3

// Restart the endpoints which stopped at an error beside working storage, once
// everything they held is released. One that keeps failing without a report in
// between is dropped, so it can take neither the storage nor its siblings along.
let private usbHidRecover (hc: Controller) slot =
    let hids = hc.hid.[slot]
    for i = 0 to hids.Length - 1 do
        let hid = hids.[i]
        if hid.Halted && hid.Live && hid.Ready = 0 then
            hid.Halted <- false
            hid.Faults <- hid.Faults + 1
            let ready = hid.Faults <= usbHidRetries && xhciRecovered hc slot (xhciClearHalt hc slot hid.Dci)
            if hid.Live then
                if ready then xhciHidArm hc slot hid
                else
                    putS "[USB] HID endpoint dropped dci="; putd hid.Dci; nl ()
                    usbHidRelease hc hid
                    hc.hid.[slot] <- Array.filter (fun (other: UsbHid) -> other.Dci <> hid.Dci) hc.hid.[slot]
                    if usbMouseAmong [| hid |] && not (usbHasMouse hc true) then usbRelativePost hc 0

// How the inventory lists a slot: a composite device as its first interface.
let private usbHidDriver (hc: Controller) slot =
    let hids = hc.hid.[slot]
    if hids.Length = 0 then 0
    else
        match hids.[0].Kind with
        | HidKeyboard _ -> 1
        | HidMouse _ -> 2
        | HidTablet _ -> 5
        | HidGamepad _ -> 11
        | HidTouch _ -> 12

// The device has already been identified by its exact IDs, so nothing else may
// claim it. Only the interrupt IN endpoint is configured, and the only request
// is the standard SET_CONFIGURATION.
let private xhciBindGamepad (hc: Controller) slot cfg (cfgLen: int<bytes>) config =
    let at = Gamepad.inputEndpoint (fun i -> kRd8 cfg (i * 1<bytes>)) (int cfgLen)
    let player = Gamepad.freePlayer hc.gamepads
    if at < 0 then
        putS "[USB] Gamepad descriptors not supported\n"
        0
    elif player < 0 then
        putS "[USB] Gamepad ignored; no free player\n"
        0
    else
        let cfgCc = usbSetConfig hc slot config
        if cfgCc = XHCI_CC_GONE || xhciDisconnected hc then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        elif cfgCc <> CC_SUCCESS then 0
        else
            let desc = kAdd cfg (at * 1<bytes>)
            let epCc = xhciConfigureBuiltin hc slot cfg cfgLen desc kptrNull 3 0 0
            if epCc = XHCI_CC_GONE then XHCI_CC_GONE
            elif epCc <> CC_SUCCESS then 0
            else
                let dci = xhciDci desc
                // The report buffer shares the ring's page, as in xhciBindHid.
                let ring = xhciTrGet hc (slot * 32 + dci) 0 * 1<dmabuf>
                let generation = Gamepad.attach hc.gamepads player
                let hid = { Dci = dci; Kind = HidGamepad (player, generation)
                            Buffer = kAdd (dmaBufK ring) (TR_RING_SIZE * 16<bytes>); Bytes = Gamepad.packetSize
                            Trb = dmaOfDevice 0L; Ready = 0; Received = 0L<tsc>; Buttons = 0; Live = true
                            Halted = false; Faults = 0 }
                xhciHidAdd hc slot hid
                putS "[USB] Gamepad ready player="; putd player; nl ()
                CC_SUCCESS

let xhciClassifyNetDevice (vid: int) (pid: int) (ifCls: int) (ifSub: int) (ifProto: int) : int =
    if vid = int UsbR8152.VENDOR_REALTEK &&
       (pid = int UsbR8152.PID_RTL8152 || pid = int UsbR8152.PID_RTL8153 || pid = int UsbR8152.PID_RTL8156) then
        USB_NET_R8152
    elif ifCls = USB_CLASS_COMM && ifSub = USB_SUBCLASS_NCM && ifProto = USB_PROTO_NCM then
        USB_NET_CDC_NCM
    else USB_NET_NONE

let private xhciCopyCfgBytes (cfg: KPtr) (len: int) : byte[] =
    let n = max 0 (min 4080 len)
    let out = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        out.[i] <- byte (kRd8 cfg (i * 1<bytes>) &&& 0xFF)
        i <- i + 1
    out

let private xhciInitCdcNcmSlot (hc: Controller) (slot: int) (desc: UsbCdcNcm.NcmDescriptors) (mac: byte[]) (ntbParams: UsbCdcNcm.NtbParameters) =
    match UsbCdcNcm.createState desc mac ntbParams with
    | UsbCdcNcm.NcmOk st ->
        hc.netKind.[slot] <- USB_NET_CDC_NCM
        hc.netNcm.[slot] <- Some st
        true
    | UsbCdcNcm.NcmErr _ -> false

let private xhciInitR8152Slot (hc: Controller) (slot: int) (tcr0: uint32) (mac: byte[]) =
    match UsbR8152.identifyChip tcr0 with
    | UsbR8152.R8152Ok chip ->
        match UsbR8152.createState chip mac with
        | UsbR8152.R8152Ok st ->
            hc.netKind.[slot] <- USB_NET_R8152
            hc.netR8152.[slot] <- Some st
            true
        | UsbR8152.R8152Err _ -> false
    | UsbR8152.R8152Err _ -> false

let private xhciProbeNetDevice (hc: Controller) (slot: int) (vid: int) (pid: int) (cfg: KPtr) (cfgLen: int<bytes>) : int =
    if slot <= 0 || slot > xhciSlotLimit then USB_NET_NONE
    elif xhciClassifyNetDevice vid pid 0 0 0 = USB_NET_R8152 then
        hc.netKind.[slot] <- USB_NET_R8152
        putS "[USB] RTL8152/8153/8156 Ethernet detected slot="
        putd slot
        putS " pid=0x"
        outHex (int64 pid)
        nl ()
        USB_NET_R8152
    else
        match UsbCdcNcm.parseConfigurationDescriptor (xhciCopyCfgBytes cfg (int cfgLen)) with
        | UsbCdcNcm.NcmOk desc ->
            hc.netKind.[slot] <- USB_NET_CDC_NCM
            putS "[USB] CDC-NCM Ethernet detected slot="
            putd slot
            putS " comm="
            putd (int desc.ControlInterface.Number)
            putS " data="
            putd (int desc.DataInterface.Number)
            nl ()
            USB_NET_CDC_NCM
        | UsbCdcNcm.NcmErr _ -> USB_NET_NONE

// The built-in interfaces of a configuration, in descriptor order. One without
// the endpoints it needs is left out, as is one that claims an interface number
// or needs any endpoint of an earlier one: requests and completions name only those.
let private usbBuiltinInterfaces (hc: Controller) slot devClass (cfg: KPtr) (cfgLen: int<bytes>) =
    let mutable found = []
    let mutable claimed = 0
    let mutable declared = 0
    let mutable pos = 0<bytes>
    let mutable kind = 0
    let mutable number = 0
    let mutable reportLength = 0
    let mutable inDesc = kptrNull
    let mutable outDesc = kptrNull
    let mutable ended = false
    while not ended do
        let desc = kAdd cfg pos
        let len = if pos + 2<bytes> <= cfgLen then kRd8 desc 0<bytes> * 1<bytes> else 0<bytes>
        ended <- not (xhciDescStepValid (int pos) (int len) (int cfgLen))
        let ty = if ended then 0 else kRd8 desc 1<bytes>
        let next = ty = USB_DESC_INTERFACE && len >= 9<bytes>
        if (ended || next) && kind <> 0 then
            let complete =
                not (kIsNull inDesc) && (kind <> 3 || not (kIsNull outDesc)) && (kind <> 5 || reportLength > 0)
            if complete then
                let dcis = (1 <<< xhciDci inDesc) ||| (if kind = 3 then 1 <<< xhciDci outDesc else 0)
                let mutable distinct = claimed &&& dcis = 0
                for other in found do
                    if other.Number = number then distinct <- false
                if distinct then
                    claimed <- claimed ||| declared
                    found <- { Function = kind; Number = number; ReportLength = reportLength; In = inDesc; Out = outDesc } :: found
        if next then
            kind <- 0
            number <- kRd8 desc 2<bytes>
            reportLength <- 0
            declared <- 0
            inDesc <- kptrNull
            outDesc <- kptrNull
            if kRd8 desc 3<bytes> = 0 then
                let cls = kRd8 desc 5<bytes>
                let sub = kRd8 desc 6<bytes>
                let proto = kRd8 desc 7<bytes>
                if cls = USB_CLASS_HID then
                    if sub = 1 && proto = HID_PROTO_KBD then kind <- 1
                    elif sub = 1 && proto = HID_PROTO_MOUSE then kind <- 2
                    elif sub = 0 && proto = 0 then kind <- 5
                elif cls = USB_CLASS_MSC && sub = 6 && proto = 0x50 &&
                     hc.mscSlot = 0 then kind <- 3
                elif devClass = USB_CLASS_HUB && cls = USB_CLASS_HUB &&
                     (xhciDevice hc slot).speed < XSPEED_SUPER then kind <- 4
        elif kind = 5 && ty = USB_DESC_HID && len >= 9<bytes> then
            let mutable entry = 6<bytes>
            let mutable count = kRd8 desc 5<bytes>
            while count > 0 && entry + 3<bytes> <= len && reportLength = 0 do
                if kRd8 desc entry = USB_DESC_HID_REPORT then reportLength <- kRd16 desc (entry + 1<bytes>)
                entry <- entry + 3<bytes>
                count <- count - 1
        elif kind <> 0 && ty = USB_DESC_ENDPOINT && len >= 7<bytes> then
            let dci = xhciDci desc
            let trType = kRd8 desc 3<bytes> &&& 3
            let packet = kRd16 desc 4<bytes> &&& 0x7FF
            declared <- declared ||| (1 <<< dci)
            if dci >= 2 && packet > 0 && trType = (if kind = 3 then 2 else 3) then
                if dci &&& 1 <> 0 then
                    if kIsNull inDesc then inDesc <- desc
                elif kind = 3 && kIsNull outDesc then outDesc <- desc
        pos <- pos + len
    List.toArray (List.rev found)

// A hub has its device alone. Otherwise one storage interface and all the HID
// ones share it, and one that cannot be set up is left out.
let private xhciBuiltinDevice (hc: Controller) slot devClass vid pid =
    let cfg = hc.xhciDescBuf
    let hAction = xhciUsbClsProbeAction (usbGetDescriptor hc slot USB_DESC_CONFIG 0 cfg 9) (xhciDisconnected hc) true
    if hAction = XHCI_CC_GONE then
        xhciFailSlot hc slot
        XHCI_CC_GONE
    elif hAction = 1 then
        let cfgLen = min 4080 (kRd16 cfg 2<bytes>) * 1<bytes>
        let config = kRd8 cfg 5<bytes>
        if cfgLen >= 9<bytes> && config <> 0 then
            // A device may send less: parse nothing of the previous contents.
            kZero cfg cfgLen
            let cfgAction = xhciUsbClsProbeAction (usbGetDescriptor hc slot USB_DESC_CONFIG 0 cfg (int cfgLen)) (xhciDisconnected hc) true
            if cfgAction = XHCI_CC_GONE then
                xhciFailSlot hc slot
                XHCI_CC_GONE
            elif cfgAction = 1 && Gamepad.enabled hc.gamepads && Gamepad.isWired360 vid pid then
                xhciBindGamepad hc slot cfg cfgLen config
            elif cfgAction = 1 then
                let candidates = usbBuiltinInterfaces hc slot devClass cfg cfgLen
                let mutable next = 0
                let mutable accepted = []
                let mutable configured = false
                let mutable selected = 0
                let mutable result = 0
                let mutable mscIn = 0
                let mutable mscOut = 0
                let mutable mscInterface = 0
                while next < candidates.Length do
                    let candidate = candidates.[next]
                    next <- next + 1
                    let kind = candidate.Function
                    let ifNum = candidate.Number
                    let inDesc = candidate.In
                    let outDesc = candidate.Out
                    let mutable usable = if kind = 4 then selected = 0 else kind <> 3 || mscIn = 0
                    let mutable reportLayout = None
                    if usable && not configured then
                        let cfgCc = usbSetConfig hc slot config
                        if cfgCc = XHCI_CC_GONE || xhciDisconnected hc then
                            xhciFailSlot hc slot
                            result <- XHCI_CC_GONE
                        configured <- result = 0 && cfgCc = CC_SUCCESS
                        if not configured then
                            selected <- kind
                            usable <- false
                    if usable && kind = 5 then
                        let packet = kRd16 inDesc 4<bytes> &&& 0x7FF
                        let struct (rep, repGone) = xhciReportLayout hc slot ifNum candidate.ReportLength packet
                        reportLayout <- rep
                        if repGone then result <- XHCI_CC_GONE
                        usable <- not repGone && Option.isSome rep
                    if not usable then ()
                    elif kind = 4 then
                        selected <- kind
                        result <- xhciConfigureHub hc slot cfg cfgLen inDesc
                    else
                        selected <- kind
                        let cfgEpCc = xhciConfigureBuiltin hc slot cfg cfgLen inDesc outDesc (if kind = 3 then 2 else 3) 0 0
                        if cfgEpCc = XHCI_CC_GONE then result <- XHCI_CC_GONE
                        elif cfgEpCc <> CC_SUCCESS then ()
                        elif kind = 3 then
                            mscIn <- xhciDci inDesc
                            mscOut <- xhciDci outDesc
                            mscInterface <- ifNum
                        else
                            let protoCc =
                                if kind = 5 then CC_SUCCESS
                                else
                                    let rawProto = usbSetProtocol hc slot ifNum 0
                                    let protoAction = xhciHidCtrlAction rawProto (xhciDisconnected hc)
                                    if protoAction = XHCI_CC_GONE then XHCI_CC_GONE
                                    elif protoAction = 2 then usbEp0CtrlResult hc slot rawProto
                                    else rawProto
                            let idleCc =
                                if kind = 1 && protoCc = CC_SUCCESS && not (xhciDisconnected hc) then
                                    let rawIdle = usbSetIdle hc slot ifNum
                                    let idleAction = xhciHidCtrlAction rawIdle (xhciDisconnected hc)
                                    if idleAction = XHCI_CC_GONE then XHCI_CC_GONE
                                    elif idleAction = 2 then usbEp0CtrlResult hc slot rawIdle
                                    else rawIdle
                                else CC_SUCCESS
                            let disconnected = xhciDisconnected hc
                            if disconnected || protoCc = XHCI_CC_GONE || idleCc = XHCI_CC_GONE then
                                xhciFailSlot hc slot
                                result <- XHCI_CC_GONE
                            elif xhciHidBindAllowed kind protoCc idleCc disconnected then
                                accepted <- struct (xhciDci inDesc, kind = 1, reportLayout) :: accepted
                    if result <> 0 || (selected <> 0 && not configured) || selected = 4 then
                        next <- candidates.Length
                // Every endpoint is configured: the descriptors may go.
                if result = 0 && mscIn <> 0 then
                    let media = xhciMedia hc slot config mscInterface
                    if xhciDisconnected hc || (xhciDevice hc slot).failed <> 0 then
                        xhciFailSlot hc slot
                        result <- XHCI_CC_GONE
                    else
                        hc.mscSlot <- slot
                        hc.mscIn <- mscIn
                        hc.mscOut <- mscOut
                        hc.mscInterface <- mscInterface
                        hc.mscTag <- 1
                        hc.mscEpoch <- hc.mscEpoch + 1
                        hc.mscGeneration <- hc.mscEpoch
                        hc.media <- Some media
                        putS "[USB] Storage ready\n"
                        result <- CC_SUCCESS
                // Bind only after the last request to the device: until then no
                // interface polls, so none can fail the slot under its siblings.
                if result <> XHCI_CC_GONE then
                    for struct (dci, keyboard, layout) in List.rev accepted do
                        xhciBindHid hc slot dci keyboard layout
                        result <- CC_SUCCESS
                if selected = 0 && result = 0 then xhciProbeNetDevice hc slot vid pid cfg cfgLen |> ignore
                result
            else 0
        else 0
    else 0

let private xhciProbePort (hc: Controller) parent port speed =
    let slot = xhciAddressDevice hc parent port speed
    if slot = 0 then
        if xhciDisconnected hc then XHCI_CC_GONE else 0
    elif not (xhciDeviceDescriptor hc slot) then
        if (xhciDevice hc slot).failed <> 0 then XHCI_CC_GONE
        elif xhciDisconnected hc then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else 0
    else
        let cls = kRd8 hc.xhciDescBuf 4<bytes>
        let vid = kRd16 hc.xhciDescBuf 8<bytes>
        let pid = kRd16 hc.xhciDescBuf 10<bytes>
        let probe = if cls = USB_CLASS_HUB then 0 else usbClsProbe hc slot
        let result =
            if probe = XHCI_CC_GONE then XHCI_CC_GONE
            elif probe = 0 then xhciBuiltinDevice hc slot cls vid pid
            else xhciStatusOrGone hc slot
        let dev = xhciDevice hc slot
        let kind =
            if result = XHCI_CC_GONE || dev.failed <> 0 then 10
            elif probe <> 0 then 6
            elif hc.mscSlot = slot then 3
            elif dev.hubPorts > 0 then 4
            elif hc.netKind.[slot] = USB_NET_CDC_NCM then 8
            elif hc.netKind.[slot] = USB_NET_R8152 then 9
            else usbHidDriver hc slot
        let deviceClass = if kind = 6 then usbClsGet hc slot 2 &&& 255 else cls
        if not (kIsNull hc.inventory) then
            let row = int64 vid ||| (int64 pid <<< 16) ||| (int64 dev.rootPort <<< 32) |||
                      (int64 speed <<< 40) ||| (int64 deviceClass <<< 48) ||| (int64 kind <<< 56)
            kWr64 hc.inventory (usbRow slot) row
        putS "[USB] slot="; putd slot; putS " id="; putx vid; putc 58; putx pid
        putS " class="; putx deviceClass; putS " speed="; putd speed
        putS " probe="; putd result; nl ()
        result

// --- USB2 hub and root port topology ---
let private xhciChild (hc: Controller) parent port =
    let mutable result = 0
    let mutable slot = 1
    while slot <= hc.xhciMaxSlots && result = 0 do
        let dev = xhciDevice hc slot
        if dev.port = port && dev.parent = parent then result <- slot
        slot <- slot + 1
    result

// A slot may be retired after Disable Slot, or once HCRST has destroyed
// the entire controller routing table. A failed stop alone is not proof.
let private xhciRetireSlot (hc: Controller) slot =
    usbClsRetire hc slot
    let hids = hc.hid.[slot]
    if hids.Length > 0 then
        usbHidReleaseSlot hc slot
        hc.hid.[slot] <- [||]
        if usbMouseAmong hids && not (usbHasMouse hc true) then usbRelativePost hc 0
    if slot = hc.mscSlot then usbMscForget hc
    putS "[XHCI] Detached slot="
    putd slot
    putS " parent="
    putd (xhciDevice hc slot).parent
    putS " port="
    putd (xhciDevice hc slot).port
    nl ()
    xhciFreeSlot hc slot

let rec private xhciRemoveTree (hc: Controller) slot =
    // A lost port stops accepting I/O even if Disable Slot takes another
    // attempt. Only successful teardown lets us free or reuse the slot.
    let mutable dev = xhciDevice hc slot
    dev.failed <- 1
    xhciDetachControls hc slot
    hc.watchDirty <- true
    let mutable ok = true
    let mutable child = 1
    while child <= hc.xhciMaxSlots && ok do
        if (xhciDevice hc child).parent = slot then ok <- xhciRemoveTree hc child
        child <- child + 1
    if ok && xhciDisableSlot hc slot then
        xhciRetireSlot hc slot
        true
    else
        // No change IRQ is guaranteed after a failed Disable Slot. Keep
        // the DMA pinned and schedule a bounded teardown retry. The mouse
        // itself is gone now, whether or not that retry succeeds.
        usbMouseDetached hc slot
        if dev.parent = 0 && hc.rootFailCount.[dev.port] < 2 then
            hc.rootFailCount.[dev.port] <- hc.rootFailCount.[dev.port] + 1
            hc.xhciNextRootScan <- deadlineEarliest hc.xhciNextRootScan (deadlineInMs 100L<ms>)
        false

let private usbHubPortStatusCc (hc: Controller) slot port : struct (int * int) =
    let buf = hc.xhciDescBuf
    let cc = usbHubControl hc slot 0xA3 0 0 port 4 buf
    if cc = CC_SUCCESS then struct (cc, kRd32 buf 0<bytes>)
    else struct (cc, -1)

let private usbPortConnected = 1
let private usbPortEnabled = 2
let private usbCHubConnection = 1 <<< 16
let private usbCHubReset = 1 <<< 20

let private usbHubClearPortChanges (hc: Controller) slot port status =
    let mutable gone = false
    for feature = 17 to 20 do
        if not gone && status &&& (1 <<< feature) <> 0 then
            if usbHubPortFeatureCc hc slot 1 feature port = XHCI_CC_GONE then gone <- true
    if gone then XHCI_CC_GONE else xhciStatusOrGone hc slot

let private usbHubFinishPort (hc: Controller) slot port status vacant =
    if usbHubClearPortChanges hc slot port status = XHCI_CC_GONE then XHCI_CC_GONE
    elif status &&& usbPortConnected <> 0 && vacant && (xhciDevice hc slot).depth < 5 then
        let resetReqCc = usbHubPortFeatureCc hc slot 3 4 port
        if resetReqCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif resetReqCc <> CC_SUCCESS then xhciStatusOrGone hc slot
        else
            let deadline = deadlineInMs 250L<ms>
            let flags = usbCHubReset ||| usbCHubConnection ||| usbPortConnected
            let mutable struct (resetCc, reset) = usbHubPortStatusCc hc slot port
            while resetCc = CC_SUCCESS && reset >= 0 && reset &&& flags = usbPortConnected &&
                not (deadlinePassed deadline) do
                xhciWaitMs hc 1L<ms>
                let struct (nextCc, nextReset) = usbHubPortStatusCc hc slot port
                resetCc <- nextCc
                reset <- nextReset
            if resetCc = XHCI_CC_GONE then XHCI_CC_GONE
            else
                let enabled = usbPortEnabled ||| usbPortConnected
                let ready = usbCHubReset ||| enabled
                if resetCc = CC_SUCCESS && reset >= 0 && reset &&& (ready ||| usbCHubConnection) = ready then
                    if usbHubClearPortChanges hc slot port reset = XHCI_CC_GONE then XHCI_CC_GONE
                    else
                        xhciWaitMs hc 10L<ms>
                        let struct (recCc, recovered) = usbHubPortStatusCc hc slot port
                        if recCc = XHCI_CC_GONE then XHCI_CC_GONE
                        else
                            if recCc = CC_SUCCESS && recovered >= 0 && recovered &&& (usbCHubConnection ||| enabled) = enabled then
                                let speed =
                                    if recovered &&& (1 <<< 9) <> 0 then XSPEED_LOW
                                    elif recovered &&& (1 <<< 10) <> 0 then XSPEED_HIGH
                                    else XSPEED_FULL
                                let probeCc = xhciProbePort hc slot port speed
                                if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc slot
                            else xhciStatusOrGone hc slot
                else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot

// Like Linux hub_port_debounce, sample every 25 ms and require 100 ms
// without an edge, with a separate time limit that no edge may extend.
// Check the level as well as the change latch: an edge between GET_STATUS
// and CLEAR_FEATURE may share the latch we just acknowledged.
let private usbHubDebounce (hc: Controller) slot port state =
    let debounceCutoff = kRdDeadline state 8<bytes>
    let cutoffPassed = deadlinePassed debounceCutoff
    let struct (statusCc, status) =
        if cutoffPassed then struct (0, -1)
        else usbHubPortStatusCc hc slot port
    let statusOk = statusCc = CC_SUCCESS && status >= 0
    let statusGone = statusCc = XHCI_CC_GONE
    let changed = statusOk && status &&& usbCHubConnection <> 0
    let level = if statusOk then status &&& usbPortConnected else 0
    let clearCc =
        if not cutoffPassed && changed then usbHubPortFeatureCc hc slot 1 16 port
        else CC_SUCCESS
    let action =
        xhciHubDebounceAction
            cutoffPassed statusOk statusGone changed level (kRd32 state 24<bytes>)
            (clearCc = CC_SUCCESS) (clearCc = XHCI_CC_GONE)
            (deadlinePassed (kRdDeadline state 16<bytes>))
    if action = 3 then
        // Don't consume any late change; a new indication can start a fresh
        // debounce window, but this one cannot authorize a reset.
        kWrDeadline state 0<bytes> deadlineNever
        putS "[USB] Hub debounce timeout slot="
        putd slot
        putS " port="
        putd port
        nl ()
        xhciStatusOrGone hc slot
    elif action = XHCI_CC_GONE then
        kWrDeadline state 0<bytes> deadlineNever
        XHCI_CC_GONE
    elif action = 4 then
        kWrDeadline state 0<bytes> deadlineNever
        xhciStatusOrGone hc slot
    elif action = 1 then
        kWr32 state 24<bytes> level
        kWrDeadline state 16<bytes> (deadlineInMs 100L<ms>)
        kWrDeadline state 0<bytes> (deadlineEarliest debounceCutoff (deadlineInMs 25L<ms>))
        xhciStatusOrGone hc slot
    elif action = 2 then
        kWrDeadline state 0<bytes> deadlineNever
        usbHubFinishPort hc slot port status true
    else
        kWrDeadline state 0<bytes> (deadlineEarliest debounceCutoff (deadlineInMs 25L<ms>))
        xhciStatusOrGone hc slot

let private usbHubScanPort (hc: Controller) boot slot port =
    let debounce = hc.hubDebounce.[slot]
    let state = usbHubPortState debounce port
    if deadlineIsNever (kRdDeadline state 0<bytes>) then
        let struct (statusCc, status) = usbHubPortStatusCc hc slot port
        if statusCc = XHCI_CC_GONE then XHCI_CC_GONE
        elif statusCc = CC_SUCCESS && status >= 0 then
            let child = xhciChild hc slot port
            let connected = status &&& usbPortConnected <> 0
            let changed = status &&& usbCHubConnection <> 0
            let lost = child <> 0 && (not connected || changed || status &&& usbPortEnabled = 0 ||
                                      (xhciDevice hc child).failed <> 0)
            if not lost || xhciRemoveTree hc child then
                let vacant = child = 0 || lost
                if changed || (vacant && connected && not boot) then
                    let portDebounceCutoff = deadlineInMs 2000L<ms>
                    if usbHubClearPortChanges hc slot port status = XHCI_CC_GONE then XHCI_CC_GONE
                    else
                        let clearConnCc = if changed then usbHubPortFeatureCc hc slot 1 16 port else CC_SUCCESS
                        if clearConnCc = XHCI_CC_GONE then XHCI_CC_GONE
                        elif clearConnCc = CC_SUCCESS then
                            let cutoffOffset = 8<bytes>
                            let sampleOffset = 0<bytes>
                            let firstPortSample = deadlineEarliest portDebounceCutoff (deadlineInMs 25L<ms>)
                            kWrDeadline state cutoffOffset portDebounceCutoff
                            kWrDeadline state 16<bytes> (deadlineInMs 100L<ms>)
                            kWr32 state 24<bytes> (status &&& usbPortConnected)
                            kWrDeadline state sampleOffset firstPortSample
                            kWrDeadline debounce sampleOffset (deadlineEarliest (kRdDeadline debounce sampleOffset) firstPortSample)
                            xhciStatusOrGone hc slot
                        else xhciStatusOrGone hc slot
                else usbHubFinishPort hc slot port status vacant
            else xhciStatusOrGone hc slot
        else xhciStatusOrGone hc slot
    else xhciStatusOrGone hc slot

let private usbHubArm (hc: Controller) slot dci (buf: DmaBuf) len =
    let ring = usbCeRing hc slot dci
    if dmaBufValid ring && dmaBufValid buf then
        let addr = dmaBufDma buf
        let trb = ringSlotDma ring 16<bytes> (xhciTrGet hc (slot * 32 + dci) 1)
        let mutable dev = xhciDevice hc slot
        dev.hubTrbLo <- dmaLo32 trb
        dev.hubTrbHi <- dmaHi32 trb
        kZero (dmaBufK buf) (len * 1<bytes>)
        xhciTrPut hc slot dci (dmaLo32 addr) (dmaHi32 addr) len ((TRB_NORMAL <<< 10) ||| 32 ||| 4)
        xhciRingDoorbell hc slot dci

let private usbHubService (hc: Controller) boot slot =
    let state = hc.hubDebounce.[slot]
    if not (kIsNull state) then
      let mutable dev = xhciDevice hc slot
      if dev.failed = 0 then
        let initPending = hc.hubInitPending.[slot]
        // Boot settles the initial scan only. Keep later change completions
        // for the normal owner loop so churn can't extend boot discovery.
        let event = if boot && not initPending && dev.hubEvent <> XHCI_CC_GONE then 0 else dev.hubEvent
        if initPending || event <> 0 || deadlinePassed (kRdDeadline state 0<bytes>) then
            if initPending then hc.hubInitPending.[slot] <- false
            if event <> 0 then dev.hubEvent <- 0
            let dci = dev.hubDci
            let bitmap = dev.hubBuffer * 1<dmabuf>
            let buf = dmaBufK bitmap
            let changed = usbTransferOk event
            let mutable gone = event = XHCI_CC_GONE
            if not gone && changed && kRd8 buf 0<bytes> &&& 1 <> 0 then
                let hubCc = usbHubControl hc slot 0xA0 0 0 0 4 hc.xhciDescBuf
                if hubCc = XHCI_CC_GONE then gone <- true
                elif hubCc = CC_SUCCESS then
                    let changes = kRd16 hc.xhciDescBuf 2<bytes>
                    for feature = 0 to 1 do
                        if not gone && changes &&& (1 <<< feature) <> 0 then
                            if usbHubControl hc slot 0x20 1 feature 0 0 kptrNull = XHCI_CC_GONE then gone <- true
            if gone then
                kWrDeadline state 0<bytes> deadlineNever
                xhciFailSlot hc slot
            else
                let sampleOffset = 0<bytes>
                let mutable earliestHubSample = deadlineNever
                for port = 1 to dev.hubPorts do
                    if not gone then
                        let p = usbHubPortState state port
                        if deadlinePassed (kRdDeadline p sampleOffset) then
                            if usbHubDebounce hc slot port p = XHCI_CC_GONE then gone <- true
                        elif initPending || (changed && kRd8 buf ((port / 8) * 1<bytes>) &&& (1 <<< (port &&& 7)) <> 0) then
                            if usbHubScanPort hc boot slot port = XHCI_CC_GONE then gone <- true
                        earliestHubSample <- if gone then deadlineNever else deadlineEarliest earliestHubSample (kRdDeadline p sampleOffset)
                if xhciDisconnected hc then gone <- true
                kWrDeadline state sampleOffset (if gone then deadlineNever else earliestHubSample)
                if gone then xhciFailSlot hc slot
                elif initPending || changed then usbHubArm hc slot dci bitmap (dev.hubPorts / 8 + 1)
                elif event <> 0 then
                    if xhciDisconnected hc then
                        kWrDeadline state sampleOffset deadlineNever
                        xhciFailSlot hc slot
                    else
                        let epCtx = usbClsEpContext hc slot dci
                        if kIsNull epCtx then
                            kWrDeadline state sampleOffset deadlineNever
                            xhciFailSlot hc slot
                        else
                            let ep = kStruct<XhciEpCtx> epCtx
                            let flags = (slot <<< 24) ||| (dci <<< 16)
                            let key = slot * 32 + dci
                            let ring = usbCeRing hc slot dci
                            let mutable ready = ep.epState = 1 && dmaBufValid ring
                            if ep.epState = 2 && dmaBufValid ring then
                                let resetCc = xhciCommand hc 0 0 0 TRB_RESET_EP flags
                                if resetCc = XHCI_CC_GONE then gone <- true
                                elif resetCc = CC_SUCCESS then
                                    let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                                    let deqCc = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc key 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE flags
                                    if deqCc = XHCI_CC_GONE then gone <- true
                                    else ready <- deqCc = CC_SUCCESS && not (xhciDisconnected hc)
                            if ready && not gone then usbHubArm hc slot dci bitmap (dev.hubPorts / 8 + 1)
                            else
                                kWrDeadline state sampleOffset deadlineNever
                                xhciFailSlot hc slot

let private xhciRootChanges = 0x00FE0000
let private xhciRootConnectionChange = 1 <<< 17
let private xhciRootResetChange = 1 <<< 21
let private xhciRootWarmResetChange = 1 <<< 19
// Preserve ordinary R/W fields only. Writing a read-back PED would disable
// an enabled port; writing back a change bit would acknowledge it.
let private xhciRootNeutral status = status &&& 0x0E00C200

let private xhciScanRoot (hc: Controller) boot port =
    let reg = (0x400 + (port - 1) * 16) * 1<regoff>
    let status = regRd32 hc.xhciOpBase reg
    if isOnes32 status then XHCI_CC_GONE
    else
    let child = xhciChild hc 0 port
    let connected = status &&& usbPortConnected <> 0
    let changed = status &&& xhciRootConnectionChange <> 0
    let failed = child <> 0 && (xhciDevice hc child).failed <> 0
    let lost = xhciPortIsLost status (child <> 0) failed
    if not lost || xhciRemoveTree hc child then
        if status &&& xhciRootChanges <> 0 then
            regWr32 hc.xhciOpBase reg (xhciRootNeutral status ||| (status &&& xhciRootChanges))
        // A cable change on a root connector must not stall the entire
        // controller for 100 ms. Keep serving downstream hubs, keyboards
        // and in-flight camera transfers while the new connection settles.
        // Boot has no owner loop yet and must finish discovery synchronously.
        // A failed SuperSpeed device can still show PED. Remember that
        // it needs a warm reset even after its slot has been retired.
        if changed then hc.rootFailCount.[port] <- 0
        let struct (settle, forceReset) = hc.rootSettle.[port]
        if not connected then
            hc.rootSettle.[port] <- struct (deadlineNever, false)
            hc.rootFailCount.[port] <- 0
            xhciStatusOrGone hc child
        elif not boot && (changed || lost || (child = 0 && deadlineIsNever settle && hc.rootFailCount.[port] < 2)) then
            hc.rootSettle.[port] <- struct (deadlineInMs 100L<ms>, failed || (forceReset && not changed))
            xhciStatusOrGone hc child
        elif child = 0 && (boot || (not (deadlineIsNever settle) && deadlinePassed settle)) then
            hc.rootSettle.[port] <- struct (deadlineNever, false)
            if boot then xhciWaitMs hc 100L<ms>
            let mutable ps = regRd32 hc.xhciOpBase reg
            let action = xhciPortResetAction ps boot forceReset
            let res =
                if action >= 0 then
                    let mutable resetChange = 0
                    if action > 0 then
                        let warm = action = 2
                        let reset = if warm then 1 <<< 31 else 0x10
                        resetChange <- if warm then xhciRootWarmResetChange else xhciRootResetChange
                        regWr32 hc.xhciOpBase reg (xhciRootNeutral ps ||| reset)
                        let deadline = deadlineInMs 250L<ms>
                        ps <- regRd32 hc.xhciOpBase reg
                        while xhciPortResetPending ps resetChange && not (deadlinePassed deadline) do
                            xhciRetryInput hc
                            if xhciDrainEvents hc () = 0 then xhciWaitHardware hc deadline
                            ps <- regRd32 hc.xhciOpBase reg
                    if xhciPortReady ps resetChange then
                        regWr32 hc.xhciOpBase reg (xhciRootNeutral ps ||| (ps &&& xhciRootChanges))
                        xhciWaitMs hc 10L<ms>
                        let recovered = regRd32 hc.xhciOpBase reg
                        let speed = (recovered >>> 10) &&& 0xF
                        if speed > 0 && xhciPortReady recovered 0 then
                            let probeCc = xhciProbePort hc 0 port speed
                            if probeCc = XHCI_CC_GONE then XHCI_CC_GONE else xhciStatusOrGone hc child
                        elif isOnes32 recovered then XHCI_CC_GONE
                        else xhciStatusOrGone hc child
                    elif isOnes32 ps then XHCI_CC_GONE
                    else xhciStatusOrGone hc child
                elif isOnes32 ps then XHCI_CC_GONE
                else xhciStatusOrGone hc child
            if res <> XHCI_CC_GONE then
                if xhciChild hc 0 port <> 0 then
                    hc.rootFailCount.[port] <- 0
                else
                    let fc = hc.rootFailCount.[port] + 1
                    hc.rootFailCount.[port] <- fc
                    if fc < 2 then hc.rootSettle.[port] <- struct (deadlineInMs 100L<ms>, forceReset)
                    putS "[XHCI] port "
                    putd port
                    putS " probe failed ("
                    putd fc
                    putS ")\n"
            res
        else xhciStatusOrGone hc child
    else xhciStatusOrGone hc child

let private xhciEnumeratePorts (hc: Controller) () =
    let mutable gone = false
    for port = 1 to hc.xhciMaxPorts do
        if not gone && xhciScanRoot hc true port = XHCI_CC_GONE then gone <- true
    // Discover settled boot media before the first storage publication.
    // A newly configured hub can be assigned a slot we already visited.
    let mutable pending = not gone
    while pending do
        for slot = 1 to hc.xhciMaxSlots do
            if not gone then
                usbHubService hc true slot
                if xhciDisconnected hc then gone <- true
        let mutable next = deadlineNever
        if not gone then
            for slot = 1 to hc.xhciMaxSlots do
                let state = hc.hubDebounce.[slot]
                if not (kIsNull state) && (xhciDevice hc slot).failed = 0 then
                    if hc.hubInitPending.[slot] then next <- deadlineInUs 0L<us>
                    else next <- deadlineEarliest next (kRdDeadline state 0<bytes>)
        pending <- not (deadlineIsNever next)
        if pending then xhciSettleUntil hc next

// --- USB Mass Storage Bulk-Only Transport ---
// At most 33 Normal TRBs, including an unaligned first segment; even
// a TD spanning the Link TRB fits in the 63 usable transfer ring entries.
let usbMscMaxTransfer = 2097152<bytes>

let private usbMscActive (hc: Controller) () =
    let slot = hc.mscSlot
    if slot = 0 || (xhciDevice hc slot).failed <> 0 then 0
    else hc.mscGeneration

let private usbMscBulk (hc: Controller) (slot: int) (dci: int) (buf: KPtr) (len: int<bytes>) =
    let addr = dmaOfKva buf
    let epCtx = usbClsEpContext hc slot dci
    let cc =
        if kIsNull epCtx then
            xhciFailSlot hc slot
            XHCI_CC_GONE
        else
            let key = slot * 32 + dci
            let ring = usbCeRing hc slot dci
            if not (dmaBufValid ring) then
                xhciFailSlot hc slot
                XHCI_CC_GONE
            else
                let mutable lastTrb = dmaOfDevice 0L
                if len <= usbClsBoundary addr * 1<bytes> then
                    lastTrb <- ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                    usbClsNormal hc slot dci addr (int len) 0 32 true
                else
                    let start = ringSlotK ring 16<bytes> (xhciTrGet hc key 1)
                    let phase = xhciTrGet hc key 2
                    let ep = kStruct<XhciEpCtx> epCtx
                    let mutable offset = 0<bytes>
                    while offset < len do
                        let next = dmaAdd addr (int64 offset * 1L<bytes>)
                        let size = xhciBulkChunkLen (dmaRaw next) (int (len - offset)) * 1<bytes>
                        let owned = offset <> 0<bytes>
                        offset <- offset + size
                        let last = offset = len
                        if last then lastTrb <- ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                        let tdSize = xhciTdSize (int len) (int offset) ep.maxPacketSize last
                        usbClsNormal hc slot dci next (int size) tdSize (if last then 32 else 16) owned
                    // Publish the complete chain before the controller can fetch its head.
                    let ctrl = kRd32 start 12<bytes>
                    dmaWmb ()
                    kWr32 start 12<bytes> ((ctrl &&& ~~~1) ||| phase)
                xhciRingDoorbell hc slot dci
                xhciWaitEvent hc TRB_TRANSFER_EVENT slot dci lastTrb
    if cc = XHCI_CC_GONE then
        xhciFailSlot hc slot
        putS "[XHCI] controller disconnected during storage timeout cleanup\n"
        XHCI_CC_GONE
    elif cc = XHCI_CC_TIMEOUT then
        // The client may release its buffer as soon as we reply. Until the
        // timed-out endpoint is halted or stopped, the controller owns it.
        // If the controller vanished (all-ones USBSTS), commands cannot
        // complete; mark the device failed instead.
        if xhciDisconnected hc then
            xhciFailSlot hc slot
            putS "[XHCI] controller disconnected during storage timeout cleanup\n"
            XHCI_CC_GONE
        else
            let epCtx = usbClsEpContext hc slot dci
            if kIsNull epCtx then
                xhciFailSlot hc slot
                if xhciDisconnected hc then
                    putS "[XHCI] controller disconnected during storage timeout cleanup\n"
                    XHCI_CC_GONE
                else cc
            else
                let ep = kStruct<XhciEpCtx> epCtx
                let flags = (slot <<< 24) ||| (dci <<< 16)
                if ep.epState = 1 then
                    let mutable stopped = xhciCommand hc 0 0 0 TRB_STOP_EP flags
                    if stopped <> CC_SUCCESS && stopped <> XHCI_CC_GONE && not (xhciDisconnected hc) && ep.epState = 2 then
                        stopped <- xhciCommand hc 0 0 0 TRB_RESET_EP flags
                    if stopped = XHCI_CC_GONE then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during storage stop\n"
                        XHCI_CC_GONE
                    elif stopped <> CC_SUCCESS && ep.epState = 1 then
                        xhciFailSlot hc slot
                        if xhciDisconnected hc then
                            putS "[XHCI] controller disconnected during storage stop\n"
                            XHCI_CC_GONE
                        else
                            putS "[XHCI] timed-out storage endpoint stop failed; slot marked failed\n"
                            cc
                    elif xhciDisconnected hc then
                        xhciFailSlot hc slot
                        putS "[XHCI] controller disconnected during storage stop\n"
                        XHCI_CC_GONE
                    else
                        let key = slot * 32 + dci
                        let ring = xhciTrGet hc key 0 * 1<dmabuf>
                        if dmaBufValid ring then
                            let deq = ringSlotDma ring 16<bytes> (xhciTrGet hc key 1)
                            let reset = xhciCommand hc (dmaLo32 deq ||| xhciTrGet hc key 2) (dmaHi32 deq) 0 TRB_SET_TR_DEQUEUE flags
                            if reset <> CC_SUCCESS then
                                xhciFailSlot hc slot
                                if reset = XHCI_CC_GONE || xhciDisconnected hc then XHCI_CC_GONE else cc
                            else cc
                        else
                            xhciFailSlot hc slot
                            cc
                elif ep.epState = 2 then
                    let reset = xhciCommand hc 0 0 0 TRB_RESET_EP flags
                    if reset <> CC_SUCCESS then
                        xhciFailSlot hc slot
                        if reset = XHCI_CC_GONE || xhciDisconnected hc then XHCI_CC_GONE else cc
                    else cc
                elif xhciDisconnected hc then
                    xhciFailSlot hc slot
                    putS "[XHCI] controller disconnected during storage timeout cleanup\n"
                    XHCI_CC_GONE
                else cc
    else cc

// Leave a bulk endpoint stopped. Reset Endpoint is only valid for a halted one
// and Stop Endpoint for a running one; either is a context state error otherwise.
let private usbMscQuiesce (hc: Controller) slot dci =
    let ctx = usbClsEpContext hc slot dci
    if kIsNull ctx || not (dmaBufValid (usbCeRing hc slot dci)) then 19
    else
        let ep = kStruct<XhciEpCtx> ctx
        let flags = (slot <<< 24) ||| (dci <<< 16)
        let action = xhciEpStopAction ep.epState (xhciDisconnected hc)
        if action = -1 then XHCI_CC_GONE
        elif action = 1 then xhciCommand hc 0 0 0 TRB_RESET_EP flags
        elif action = 2 then CC_SUCCESS
        elif action = 3 then
            let stopped = xhciCommand hc 0 0 0 TRB_STOP_EP flags
            if stopped = XHCI_CC_TIMEOUT then stopped
            else
                // It may have halted before the command reached it.
                let next = xhciEpPostStopAction stopped ep.epState (stopped = XHCI_CC_GONE || xhciDisconnected hc)
                if next = -1 then XHCI_CC_GONE
                elif next = 1 then xhciCommand hc 0 0 0 TRB_RESET_EP flags
                elif next = 2 then CC_SUCCESS
                else stopped
        else 19

// Describe a configured endpoint again as it is, but starting where the driver
// will enqueue next. No transfer before that point can be fetched again.
let private usbMscRestartContext (hc: Controller) slot ctx dci =
    let key = slot * 32 + dci
    let target = kAdd ctx ((dci + 1) * hc.xhciCtxSize * 1<bytes>)
    kCopy target (usbClsEpContext hc slot dci) 32<bytes>
    let deq = ringSlotDma (usbCeRing hc slot dci) 16<bytes> (xhciTrGet hc key 1)
    let mutable ep = kStruct<XhciEpCtx> target
    ep.epState <- 0
    ep.trDeqLo <- dmaLo32 deq ||| xhciTrGet hc key 2
    ep.trDeqHi <- dmaHi32 deq
    ep.dw5 <- 0
    ep.dw6 <- 0
    ep.dw7 <- 0

// Stop Endpoint and Set TR Dequeue Pointer keep the host's data toggle, and Reset
// Endpoint is refused unless halted. Dropping and adding both stopped endpoints in
// one command resets their toggles; no other endpoint of the slot is mentioned.
let private usbMscRestart (hc: Controller) slot =
    let ctx = dmaBufK (xhciInputBuf hc slot)
    let bulk = (1 <<< hc.mscIn) ||| (1 <<< hc.mscOut)
    kZero ctx 4096<bytes>
    xhciInputCtrlCtx ctx (1 ||| bulk) bulk
    let scPtr = kAdd ctx (hc.xhciCtxSize * 1<bytes>)
    kCopy scPtr (dmaBufK (xhciOutputBuf hc slot)) (hc.xhciCtxSize * 1<bytes>)
    let mutable sc = kStruct<XhciSlotCtx> scPtr
    sc.dw3 <- 0
    usbMscRestartContext hc slot ctx hc.mscIn
    usbMscRestartContext hc slot ctx hc.mscOut
    let cc = xhciInputCommand hc slot TRB_CONFIGURE_EP
    xhciConfigureEpResult cc (xhciDisconnected hc)

// Reset recovery (Bulk-Only Transport 5.3.4): the class reset, then the halt
// feature of bulk IN, then that of bulk OUT, even if neither had halted: a bad
// status wrapper needs it too. The host side is stopped first and restarted last,
// so nothing moves on either pipe until both ends expect DATA0. After a failure
// the endpoints stay as they are, and no doorbell is rung for them again.
let private usbMscRecover (hc: Controller) slot =
    let mutable cc = usbMscQuiesce hc slot hc.mscIn
    if cc = CC_SUCCESS then cc <- usbMscQuiesce hc slot hc.mscOut
    if cc = CC_SUCCESS then cc <- usbEp0Request hc slot 0x21 0xFF 0 hc.mscInterface
    if cc = CC_SUCCESS then cc <- usbClearFeatureHalt hc slot hc.mscIn
    if cc = CC_SUCCESS then cc <- usbClearFeatureHalt hc slot hc.mscOut
    if cc = CC_SUCCESS then cc <- usbMscRestart hc slot
    xhciRecovered hc slot cc

// Storage alone has its port reset. Beside HID interfaces, an error that stopped
// at the bulk endpoints fails this command, or at worst the storage: hardware is
// done with the buffers either way. A timeout or a lost controller fails the slot.
let private usbMscFault (hc: Controller) slot stage cc =
    if hc.hid.[slot].Length > 0 && (xhciDevice hc slot).failed = 0 && (usbTransferOk cc || xhciEndpointFault cc) then
        if not (usbMscRecover hc slot) && (xhciDevice hc slot).failed = 0 then
            usbMscForget hc
            usbDriver hc slot (usbHidDriver hc slot)
            putS "[MSC] storage dropped\n"
    else xhciFailSlot hc slot
    putS (if (xhciDevice hc slot).failed = 0 then "[MSC] transport error, stage=" else "[MSC] transport error; resetting port, stage=")
    putd stage
    putS " cc="
    putd cc
    nl ()
    if cc = XHCI_CC_GONE then USB_EGONE else -1

// MSC BOT transfer bounds: non-negative up to maxLen, and non-null buffer when len > 0.
let xhciMscTransferValid (len: int) (hasBuf: bool) (maxLen: int) : bool =
    maxLen > 0 && len >= 0 && len <= maxLen && (len = 0 || hasBuf)

let private usbMscBot (hc: Controller) opcode (block: int64<blk>) (count: int<blk>) cdbLen input (dataBuf: KPtr) (len: int<bytes>) =
    let slot = hc.mscSlot
    if not (xhciMscTransferValid (int len) (not (kIsNull dataBuf)) (int usbMscMaxTransfer)) then
        usbMscFault hc slot 1 17
    else
    let dciIn = hc.mscIn
    let dciOut = hc.mscOut
    let cbw = hc.mscScratch
    let csw = kAdd cbw 64<bytes>
    let tag = hc.mscTag
    hc.mscTag <- (tag + 1)

    kZero cbw 32<bytes>
    kWr32 cbw 0<bytes> CBW_SIG
    kWr32 cbw 4<bytes> tag
    kWr32 cbw 8<bytes> (int len)
    kWr8 cbw 12<bytes> (if input then 0x80 else 0)
    kWr8 cbw 14<bytes> cdbLen
    kWr8 cbw 15<bytes> opcode
    if opcode = 0x28 || opcode = 0x2A then
        let lba = int (int64 block)
        kWr8 cbw 17<bytes> ((lba >>> 24) &&& 255)
        kWr8 cbw 18<bytes> ((lba >>> 16) &&& 255)
        kWr8 cbw 19<bytes> ((lba >>> 8) &&& 255)
        kWr8 cbw 20<bytes> (lba &&& 255)
        kWr8 cbw 22<bytes> (int count >>> 8)
        kWr8 cbw 23<bytes> (int count &&& 255)

    let cbwCc = usbMscBulk hc slot dciOut cbw 31<bytes>
    if cbwCc <> CC_SUCCESS then usbMscFault hc slot 0 cbwCc
    else
        let dataCc = if len = 0<bytes> then CC_SUCCESS else usbMscBulk hc slot (if input then dciIn else dciOut) dataBuf len
        if not (usbTransferOk dataCc) then usbMscFault hc slot 1 dataCc
        else
            kZero csw 16<bytes>
            let cswCc = usbMscBulk hc slot dciIn csw 13<bytes>
            let status = kRd8 csw 12<bytes>
            if not (usbMscCswValid cswCc (kRd32 csw 0<bytes>) (kRd32 csw 4<bytes>) tag status dataCc (kRd32 csw 8<bytes>)) then
                usbMscFault hc slot 2 cswCc
            else status

let private usbMscRefresh (hc: Controller) =
    hc.blocks <- 0L<blk>
    hc.blockSize <- 0<bytes/blk>
    if usbMscActive hc () <> 0 then
        // TUR clears re-enumeration Unit Attention before READ CAPACITY.
        let tur = usbMscBot hc 0x00 0L<blk> 0<blk> 6 false kptrNull 0<bytes>
        if tur >= 0 && usbMscBot hc 0x00 0L<blk> 0<blk> 6 false kptrNull 0<bytes> >= 0 then
            let cap = kAdd hc.mscScratch 128<bytes>
            if usbMscBot hc 0x25 0L<blk> 0<blk> 10 true cap 8<bytes> = 0 then
                let last = u32ToI64 (be32 cap 0<bytes>)
                let size = be32 cap 4<bytes>
                if xhciMscCapacityValid last size then
                    hc.blocks <- (last + 1L) * 1L<blk>
                    hc.blockSize <- size * 1<bytes/blk>

let private usbMscMedia (hc: Controller) =
    if hc.blocks > 0L<blk> && hc.mode = Running then usbMscActive hc () else 0

let private usbMscPublish (hc: Controller) =
    let current = usbMscMedia hc
    if current <> hc.publishedMedia then
        // Don't lose the removal if the replacement was discovered in the
        // same scan or while the change queue was full.
        if hc.publishedMedia > 0 && endpointTrySend hc.mscChanges 0 = 1 then
            hc.publishedMedia <- 0
        if hc.publishedMedia <= 0 && current <> hc.publishedMedia &&
           endpointTrySend hc.mscChanges current = 1 then
            hc.publishedMedia <- current

// An authenticated single writer can have one frame in flight. A frame
// contains no addresses: the owner maps only a received buffer reference.
let private usbMscCall (port: UsbMscPort) generation op (lba: int64<blk>) buf (off: int<bytes>) (len: int<bytes>) =
    if generation <= 0 || lba < 0L<blk> || lba > 4294967295L<blk> || off < 0<bytes> || len < 0<bytes> ||
       endpointSendRoom port.Commands < 8 then USB_EBADREQ
    else
        let serial = endpointReceiverForSend port.Commands
        if serial <= 0 || (buf <> 0 && bufShareTo buf serial <> 1) then USB_EGONE
        else
            let low = int (int64 lba &&& 2147483647L)
            let high = int (int64 lba >>> 31)
            if endpointTrySend4 port.Commands op generation low high = 1 &&
               endpointTrySend4 port.Commands buf (int off) (int len) 0 = 1 then
                let result = sync (endpointRecvEvent port.Results) 0
                if result = 0 then 0 else USB_EGONE
            else
                if buf <> 0 then bufCancelGrant buf serial
                USB_EGONE

let usbMscReadCapacity port generation buf =
    usbMscCall port generation 1 0L<blk> buf 0<bytes> 8<bytes>

let usbMscRead10 port generation lba buf off len =
    usbMscCall port generation 2 lba buf off len

let usbMscWrite10 port generation lba buf off len =
    usbMscCall port generation 3 lba buf off len

let usbMscSyncCache port generation =
    usbMscCall port generation 4 0L<blk> 0 0<bytes> 0<bytes>

let private usbMscRequest (hc: Controller) =
    let f = hc.mscFrame
    let op = f.[0]
    let lba = ((int64 f.[3] <<< 31) ||| int64 f.[2]) * 1L<blk>
    let handle = f.[4]
    let off = f.[5]
    let length = f.[6]
    let held = handle <> 0 && bufTakeFrom handle (endpointSenderForRecv hc.mscRequests) = 1
    let mutable status = 1
    if f.[1] > 0 && f.[1] = usbMscMedia hc && f.[2] >= 0 && f.[3] >= 0 && f.[3] <= 1 && f.[7] = 0 then
        if op = 4 && handle = 0 && off = 0 && length = 0 then
            status <- usbMscBot hc 0x35 0L<blk> 0<blk> 10 false kptrNull 0<bytes>
        elif held && bufIsContig handle = 1 then
            if op = 1 && length = 8 && off = 0 then
                let data = bufAtK (bufH handle) 0 8
                if not (kIsNull data) then
                    kCopy data (kAdd hc.mscScratch 128<bytes>) 8<bytes>
                    status <- 0
            elif (op = 2 || op = 3) && length > 0 && length <= int usbMscMaxTransfer && lba < hc.blocks && hc.blockSize > 0<bytes/blk> then
                let size = hc.blockSize
                let bytes = length * 1<bytes>
                let count = bytes / size
                if bytes = count * size && int64 count * 1L<blk> <= hc.blocks - lba then
                    let data = bufAtK (bufH handle) off length
                    if not (kIsNull data) then
                        let read = op = 2
                        status <- usbMscBot hc (if read then 0x28 else 0x2A) lba count 10 read data bytes
    if held then bufRelease handle
    endpointTrySend hc.mscResults (if status = 0 then 0 else 1) |> ignore

let private usbMscService (hc: Controller) =
    let mutable word = endpointTryRecv hc.mscRequests
    while word >= 0 && hc.mscWords < hc.mscFrame.Length do
        hc.mscFrame.[hc.mscWords] <- word
        hc.mscWords <- hc.mscWords + 1
        if hc.mscWords < hc.mscFrame.Length then word <- endpointTryRecv hc.mscRequests
    if hc.mscWords = hc.mscFrame.Length then
        hc.mscWords <- 0
        usbMscRequest hc
    elif word = ENDPOINT_CLOSED then
        hc.mscWords <- 0
        hc.mscRequests <- 0L<recvendpoint>
        hc.watchDirty <- true

let private usbClsBindSlot (hc: Controller) slot =
    let req = usbClsGet hc slot 3
    if req <> 0 then
        if usbClsGet hc slot 7 = 0 then
            let cc = usbClsConfigure hc slot (-1) 0
            if cc <> XHCI_CC_GONE then usbClsDrainEvents hc ()
            if cc = CC_SUCCESS && not (xhciDisconnected hc) then usbClsSet hc slot 7 1
            else
                if cc = CC_SUCCESS then xhciFailSlot hc slot
                putS "[USB] class endpoint configuration failed slot="
                putd slot
                putS " cc="
                putd (if cc = CC_SUCCESS then XHCI_CC_GONE else cc)
                nl ()
                usbClsRetire hc slot
        if usbClsGet hc slot 7 = 1 && not (xhciDisconnected hc) then
            let struct (sent, blocked) = usbClsNotice hc slot 1
            if sent then
                usbClsSet hc slot 7 2
                usbDriver hc slot 7
                hc.watchDirty <- true
            else
                match blocked with
                | Never -> usbClsRetire hc slot
                | _ -> hc.noticeWait <- Choose (blocked, hc.noticeWait)

let private xhciPendingCompletions (hc: Controller) =
    let first = xhciCmdPut hc 0 0 0 TRB_NOOP_CMD 0
    let second = xhciCmdPut hc 0 0 0 TRB_NOOP_CMD 0
    let deadline = deadlineInMs 1000L<ms>
    let mutable index = hc.xhciEvtIdx
    let mutable phase = hc.xhciEvtCycle
    let mutable count = 0
    let mutable scanned = 0
    // Inspect without advancing ERDP: leave both hardware-produced events
    // owned by software across HCRST, as if recovery interrupted dispatch.
    while count < 2 && scanned < EVT_RING_SIZE && not (deadlinePassed deadline) do
        let event = ringSlotK hc.xhciEvtRing 16<bytes> index
        let ctrl = kRd32 event 12<bytes>
        if ctrl &&& 1 = phase then
            dmaRmb ()
            if trbType ctrl = TRB_CMD_COMPLETION && trbCompCode (kRd32 event 8<bytes>) = CC_SUCCESS then
                let target = if count = 0 then first else second
                if kRd32 event 0<bytes> = dmaLo32 target && kRd32 event 4<bytes> = dmaHi32 target then
                    count <- count + 1
            scanned <- scanned + 1
            let struct (nextIdx, nextPhase) = xhciNextEvt index phase EVT_RING_SIZE
            index <- nextIdx
            phase <- nextPhase
        else ioWait ()
    count = 2

let private xhciRebuild (hc: Controller) =
    let oldMedia, oldGeneration = hc.media, usbMscActive hc ()
    let oldBlocks, oldSize = hc.blocks, hc.blockSize
    if not (xhciReset hc) then false
    else
        putS "[XHCI] Reset OK\n"
        // HCRST made old contexts and events unreachable by hardware. It
        // is now safe to settle queued class work and release its DMA.
        for slot = hc.xhciMaxSlots downto 1 do
            if (xhciDevice hc slot).port <> 0 then xhciRetireSlot hc slot
        if not (kIsNull hc.usbCeTable) then kZero hc.usbCeTable (usbCeAltStart + 128 * 256<bytes>)
        hc.hidPending <- false
        if not (xhciWireInterrupt hc) then
            putS "[XHCI] Interrupt route lost; controller stopped\n"
            false
        elif not (xhciRun hc) then false
        else
            xhciEnumeratePorts hc ()
            usbMscRefresh hc
            if oldGeneration > 0 && oldBlocks > 0L<blk> && oldBlocks = hc.blocks && oldSize = hc.blockSize &&
               xhciSameMedia oldMedia hc.media then
                hc.mscGeneration <- oldGeneration
            hc.xhciNextRootScan <- deadlineInUs 0L<us>
            true

[<Literal>]
let USB_CONTROLLER_RESET = 1
[<Literal>]
let USB_CONTROLLER_SUSPEND = 2
[<Literal>]
let USB_CONTROLLER_RESUME = 3

let private xhciTransition (hc: Controller) op =
    match hc.mode with
    | Running when op = USB_CONTROLLER_RESET ->
        // Qualification leaves real pre-reset completions owned by SW.
        let ready = not hc.qualifyStale || xhciPendingCompletions hc
        if not ready then false
        else
            hc.mode <- Unavailable
            if xhciStop hc && xhciRebuild hc then
                if hc.qualifyStale then putS "[XHCI] Retired two pending pre-reset command completions\n"
                hc.mode <- Running
                true
            else false
    | Running when op = USB_CONTROLLER_SUSPEND ->
        hc.mode <- Unavailable
        if xhciStop hc then
            hc.mode <- Suspended
            true
        else false
    | Suspended when op = USB_CONTROLLER_RESUME ->
        hc.mode <- Unavailable
        pciEnable hc.bdf true false true
        if xhciStop hc && xhciRebuild hc then
            hc.mode <- Running
            true
        else false
    | _ -> false

let usbControllerCall (port: UsbControlPort) op =
    op > 0 && endpointTrySend port.Commands op = 1 &&
    syncUntil (endpointRecvEvent port.Results) (deadlineInMs 8000L<ms>) = op

// Readiness, not Recv: the request decoder must still own every word,
// including the first word of a partially published storage frame.
let private xhciWatch (hc: Controller) =
    let mutable wait = Never
    if hc.mode = Running then
        wait <- hc.interrupt
        for slot = 1 to hc.xhciMaxSlots do
            if usbClsGet hc slot 7 = 2 && (xhciDevice hc slot).failed = 0 then
                wait <- Choose (RingReadable (usbClsGet hc slot 3), wait)
    if hc.mscRequests <> 0L<recvendpoint> then wait <- Choose (EndpointReadable hc.mscRequests, wait)
    if hc.controlRequests <> 0L<recvendpoint> then wait <- Choose (EndpointReadable hc.controlRequests, wait)
    hc.watchDirty <- false
    wait

let private xhciInputStats (hc: Controller) =
    if (hc.hidPressure <> 0 || hc.hidPeakUs >= 2000) && deadlinePassed hc.hidLog then
        putS "[XHCI] HID completion-to-rearm/queue peakUs="
        putd hc.hidPeakUs
        putS " backpressure="
        putd hc.hidPressure
        putS " queued="
        putd (hc.hidTail - hc.hidHead)
        nl ()
        hc.hidPressure <- 0
        hc.hidPeakUs <- 0
        hc.hidLog <- deadlineInMs 1000L<ms>

let private xhciServe (hc: Controller) scratchCount =
    xhciInit hc scratchCount
    usbState hc 1
    xhciEnumeratePorts hc ()
    hc.xhciNextRootScan <- deadlineInUs 0L<us>
    usbMscRefresh hc
    putS "[USB] xHCI owner started\n"
    let mutable wait = Never
    while true do
        let mutable didWork = false
        let mutable next = deadlineNever
        hc.noticeWait <- Never
        if hc.controlRequests <> 0L<recvendpoint> then
            let cmd = endpointTryRecv hc.controlRequests
            if cmd >= 0 then
                didWork <- true
                let result = if xhciTransition hc cmd then cmd else 0
                usbRelativeStopped hc
                usbState hc (match hc.mode with Running -> 1 | Suspended -> 2 | Unavailable -> 3)
                endpointTrySend hc.controlResults result |> ignore
                hc.watchDirty <- true
            elif cmd = ENDPOINT_CLOSED then
                hc.controlRequests <- 0L<recvendpoint>
                hc.watchDirty <- true
        if hc.mode = Running then
            let status = regRd32 hc.xhciOpBase 4<regoff>
            if xhciStatusFault status then
                didWork <- true
                hc.watchDirty <- true
                hc.mode <- Unavailable
                if xhciStop hc && xhciRebuild hc then hc.mode <- Running
                usbRelativeStopped hc
            else
                xhciRetryInput hc
                if hc.intxWait <> 0<irqwait> && not hc.rearm then trySync hc.interrupt |> ignore
                if xhciDrainEvents hc () > 0 then didWork <- true
                // A shared pin must not stay masked while another client
                // keeps our request port continuously readable.
                xhciRearm hc
                // A nested hardware wait later in this pass can stage work
                // for a class or hub we already visited, consuming its IRQ.
                hc.servicePending <- false
                usbClsDrainEvents hc ()
                let epoch = hc.mscEpoch
                let mutable rootGone = false
                if deadlinePassed hc.xhciNextRootScan then
                    // Clear before dispatch: a nested reset can consume a new
                    // port-change event for a connector already visited.
                    hc.xhciNextRootScan <- deadlineNever
                    for port = 1 to hc.xhciMaxPorts do
                        if not rootGone && xhciScanRoot hc false port = XHCI_CC_GONE then rootGone <- true
                        let struct (settle, _) = hc.rootSettle.[port]
                        hc.xhciNextRootScan <- deadlineEarliest hc.xhciNextRootScan settle
                for slot = 1 to hc.xhciMaxSlots do
                    let dev = xhciDevice hc slot
                    if not rootGone then
                        if dev.failed <> 0 && dev.parent <> 0 then
                            if usbHubScanPort hc false dev.parent dev.port = XHCI_CC_GONE then
                                xhciFailSlot hc dev.parent
                                rootGone <- true
                        let state = hc.hubDebounce.[slot]
                        if not rootGone && not (kIsNull state) then
                            usbHubService hc false slot
                            if xhciDisconnected hc then rootGone <- true
                            elif dev.failed = 0 then next <- deadlineEarliest next (kRdDeadline state 0<bytes>)
                    if not rootGone && dev.failed = 0 then usbClsBindSlot hc slot
                    if not rootGone && dev.failed = 0 then usbHidRecover hc slot
                    let req = usbClsGet hc slot 3
                    if req <> 0 && not rootGone && dev.failed = 0 && usbClsGet hc slot 7 = 2 then
                        let m = usbClassDecode (ringTryRead req)
                        if m > 0 then
                            didWork <- true
                            if msgSize m = 72 then usbClsServe hc slot m else msgRelease m
                        elif m = RING_CLOSED then
                            xhciFailSlot hc slot
                if rootGone then didWork <- true
                if epoch <> hc.mscEpoch then
                    didWork <- true
                    usbMscRefresh hc
        // A suspend is not a detach. New requests during it fail without
        // touching hardware; a resumed client keeps its media generation.
        if hc.mode <> Suspended then usbMscPublish hc
        if hc.mscRequests <> 0L<recvendpoint> then usbMscService hc
        if hc.mode <> Running && hc.hidTail <> 0 then xhciFlushInput hc
        Gamepad.flush hc.gamepads
        xhciInputStats hc
        if didWork || (hc.mode = Running && hc.servicePending) then yield_ ()
        else
            if hc.watchDirty then wait <- xhciWatch hc
            if hc.mode = Running then
                // A nested synchronous wait may have consumed another INTx.
                xhciRearm hc
                next <- deadlineEarliest next hc.xhciNextRootScan
            let mutable ready = xhciInputWait hc wait
            match hc.noticeWait with
            | Never -> ()
            | blocked -> ready <- Choose (blocked, ready)
            if Gamepad.pending hc.gamepads then ready <- Choose (Gamepad.writable hc.gamepads, ready)
            if hc.mode <> Suspended && usbMscMedia hc <> hc.publishedMedia && endpointSendRoom hc.mscChanges >= 0 then
                ready <- Choose (EndpointWritable (hc.mscChanges, 1), ready)
            syncUntil ready next |> ignore

let private xhciOwner (bdf, bar, classes, input, gamepads, keyboard, mouse, requests, results, changes, control, reported, qualify, intxRoute) =
    let hc = controller bdf (barMap bar) classes input gamepads keyboard mouse requests results changes control reported qualify intxRoute
    match xhciPrepare hc with
    | Some scratchCount ->
        publishHost hc
        xhciServe hc scratchCount
    | None ->
        publishHost hc
        usbState hc 3
        // No rings or DMA were installed. Retirement closes input, storage,
        // class and control ends together, including the boot-media watch.
        pciIntxDisable bdf
        putS "[XHCI] No MSI-X, MSI or usable INTx route; controller stopped\n"

let private usbOpen cap =
    let struct (ctl, tx, rx) = endpointCreate cap
    if ctl = 0L<endpointctl> then kernelPanic "xhci: endpoint allocation"
    struct (tx, rx)

let usbClassOpen () = usbOpen 256

let private usbMoveSend tx owner =
    let moved = endpointMoveSend tx owner false
    if moved = 0L<sendendpoint> then kernelPanic "xhci: send endpoint wiring"
    moved

let private usbMoveRecv rx owner =
    let moved = endpointMoveRecv rx owner false
    if moved = 0L<recvendpoint> then kernelPanic "xhci: receive endpoint wiring"
    moved

let usbMoveMsc (port: UsbMscPort) owner : UsbMscPort =
    { Commands = usbMoveSend port.Commands owner; Results = usbMoveRecv port.Results owner
      Changes = usbMoveRecv port.Changes owner }

let usbMoveControl (port: UsbControlPort) owner : UsbControlPort =
    { Commands = usbMoveSend port.Commands owner; Results = usbMoveRecv port.Results owner }

let xhciStartWithPad bdf bar (classes: UsbClassBinding[]) input gamepads keyboard mouse qualifyStale intxRoute =
    let struct (mscTx, mscRx) = usbOpen 16
    let struct (resultTx, resultRx) = usbOpen 2
    let struct (changesTx, changesRx) = usbOpen 8
    let struct (ctlTx, ctlRx) = if qualifyStale then usbOpen 4 else struct (0L<sendendpoint>, 0L<recvendpoint>)
    let struct (ackTx, ackRx) = if qualifyStale then usbOpen 4 else struct (0L<sendendpoint>, 0L<recvendpoint>)
    let owner = spawnWithEndpointWiring "usb-xhci" 0 (heapSize 1048576L<bytes>) 65536L<bytes>
                    (fun id ->
                        let inputTx = if input = inputNoSend then input else usbMoveSend input id
                        let padTx = if gamepads = Gamepad.noSend then gamepads else usbMoveSend gamepads id
                        let control = if qualifyStale then usbMoveRecv ctlRx id else ctlRx
                        let reported = if qualifyStale then usbMoveSend ackTx id else ackTx
                        let notices = Array.map (fun b -> { b with NoticePort = usbMoveSend b.NoticePort id }) classes
                        Some (bdf, bar, notices, inputTx, padTx, keyboard, mouse, usbMoveRecv mscRx id,
                              usbMoveSend resultTx id, usbMoveSend changesTx id, control, reported, qualifyStale, intxRoute))
                    xhciOwner
    if procIdentityPid owner = 0<pid> then kernelPanic "xhci: owner spawn"
    let msc: UsbMscPort = { Commands = mscTx; Results = resultRx; Changes = changesRx }
    let control: UsbControlPort = { Commands = ctlTx; Results = ackRx }
    struct (msc, control)

let xhciStart bdf bar classes input keyboard mouse qualifyStale intxRoute =
    xhciStartWithPad bdf bar classes input Gamepad.noSend keyboard mouse qualifyStale intxRoute

// IOAPIC helpers (ioapicInit, ioapicRouteIsa, ioapicRouteGsi): os/ioapic.fs

// ============================================================================
// Console translation: HID usage -> ASCII, unshifted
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

// ============================================================================
// Console: a line editor on the input queue; commands help/reboot/poweroff
// ============================================================================
type private ConsoleState =
    { Line: int[]; mutable Len: int; mutable Shift: int; mutable Trace: bool; Graphics: GpuClient }

let private conLineIs (con: ConsoleState) (s: string) =
    let mutable same = if s.Length = con.Len then 1 else 0
    let mutable i = 0
    while same = 1 && i < s.Length do
        if int s.[i] <> con.Line.[i] then same <- 0
        i <- i + 1
    same

// heap: per-proc GC heap stats + buf counters (track M)
let conHeap () =
    procHeapDump ()
    bufStatsPrint ()

type private ConPower =
    { Client: AcpiClient option
      Ready: AcpiReady option
      Hardware: AcpiPowerHardware option
      mutable Started: bool
      mutable Pending: bool }

let private conPowerStarted (p: ConPower) =
    if not p.Started then
        match p.Ready with
        | Some rx -> p.Started <- endpointTryRecv rx = 1
        | None -> ()
    p.Started

// typec: the ACPI service's cached UCSI state, one request per connector
let private conTypec (p: ConPower) =
    if not (conPowerStarted p) || Option.isNone p.Client then putS "[CON] typec: ACPI service not available\n"
    elif p.Pending then putS "[CON] typec: ACPI service still busy with an earlier request\n"
    else
        let mutable con = 1
        let mutable count = 1
        while con <= count do
            let h = bufAlloc 256
            if h = 0 then
                putS "[CON] typec: out of buffers\n"
                count <- 0
            else
                acpiWrite32 (acpiPacket h) 0 17
                acpiWrite32 (acpiPacket h) 16 con
                let r = acpiRequest p.Client h (deadlineInMs 1000L<ms>)
                if r <= 0 then
                    // The console loop drains the late reply before the next request.
                    p.Pending <- true
                    putS "[CON] typec: timed out waiting for the ACPI service\n"
                    count <- 0
                else
                    let m = acpiPacket r
                    let status = acpiRead32 m 4
                    if status = 0 then
                        count <- acpiRead32 m 16
                        let flags = acpiRead32 m 20
                        putS "[CON] typec "
                        putd con
                        if (flags &&& 1) = 0 then putS ": not connected"
                        else
                            putS (if (flags &&& 2) <> 0 then ": source " else ": sink ")
                            putd (acpiRead32 m 24)
                            putS " mV "
                            putd (acpiRead32 m 28)
                            putS " mA"
                            if (flags &&& 4) <> 0 then putS ", sink path on"
                        nl ()
                        con <- con + 1
                    else
                        putS (if status = -1 then "[CON] typec: no Type-C controller available\n" else "[CON] typec: no such connector\n")
                        count <- 0
                    bufRelease r

let private conPowerCommand (p: ConPower) (kind: int) =
    conPowerStarted p |> ignore
    if p.Started && not p.Pending then p.Pending <- acpiSvcPower p.Client kind
    match p.Hardware with
    | Some hw when kind = 11 -> acpiPoweroffWith hw hw.SleepA hw.SleepB
    | Some hw -> acpiRebootWith hw
    | None -> ()

let private conExec (con: ConsoleState) (power: ConPower) =
    putS "[CON] $ "
    let mutable i = 0
    while i < con.Len do
        putc con.Line.[i]
        i <- i + 1
    nl ()
    if conLineIs con "help" = 1 then putS "[CON] commands: help, pci, reboot, poweroff, keys (toggle key trace), heap, typec, brightness [0-100]\n"
    elif conLineIs con "pci" = 1 then pciTablePrint ()
    elif conLineIs con "reboot" = 1 then conPowerCommand power 12
    elif conLineIs con "poweroff" = 1 then conPowerCommand power 11
    elif conLineIs con "keys" = 1 then con.Trace <- not con.Trace
    elif conLineIs con "heap" = 1 then conHeap ()
    elif conLineIs con "typec" = 1 then conTypec power
    elif gpuConBrightness con.Graphics con.Line con.Len = 1 then ()   // gpu_drv.fs (J)
    elif con.Len > 0 then putS "[CON] unknown command (try help)\n"
    con.Len <- 0

let private conKeyDown (con: ConsoleState) power (u: int) =
    if u = 0x28 || u = 0x58 then conExec con power
    elif u = 0x2A then
        if con.Len > 0 then con.Len <- con.Len - 1
    elif u < 64 then
        let c = if con.Shift <> 0 then hidAsciiShift.[u] else hidAscii.[u]
        if c <> 0 && con.Len < 80 then
            con.Line.[con.Len] <- c
            con.Len <- con.Len + 1

let private conEvent (con: ConsoleState) power header value =
    let kind = inputKind header
    let code = inputCode header
    if kind = INPUT_KEY then
        if con.Trace then
            putS "[KBD] usage="; putx16 code
            if value <> 0 then putS " down\n" else putS " up\n"
        if code = 0xE1 || code = 0xE5 then
            let bit = if code = 0xE1 then 1 else 2
            con.Shift <- if value = 0 then con.Shift &&& (~~~bit) else con.Shift ||| bit
        elif value <> 0 then conKeyDown con power code
    elif con.Trace && (kind = INPUT_REL || kind = INPUT_BTN || kind = INPUT_ABS) then
        if kind = INPUT_REL then putS "[PTR] rel dev="
        elif kind = INPUT_ABS then putS "[PTR] abs dev="
        else putS "[PTR] btn dev="
        putd (inputDev header); putS " code="; putd code; putS " value="; putd value; nl ()
    elif con.Trace && kind = INPUT_TOUCH then
        putS "[TOUCH] dev="; putd (inputDev header); putS " slot="; putd (inputTouchSlot code)
        putS " phase="; putd (inputTouchPhase code)
        putS " x="; putd (inputTouchX value); putS " y="; putd (inputTouchY value); nl ()

let private conProc (wiring, ps2Output, inputs, graphics, client, ready, hw) =
    bufCapStrict ()
    let ps2 = ps2Init wiring
    if not (ps2Ready ps2) && ps2Output <> inputNoSend then endpointCloseSend ps2Output |> ignore
    // First record on a fresh lane, so it always fits.
    if ps2MouseReady ps2 then inputSend ps2Output INPUT_CAP 2 INPUT_CAP_REL_XY 1
    let con = { Line = Array.zeroCreate 80; Len = 0; Shift = 0; Trace = false; Graphics = gpuOpen graphics }
    let power = { Client = client; Ready = ready; Hardware = hw; Started = false; Pending = false }
    let interrupts = ps2Interrupts ps2
    let mutable selected = inputNoRecv
    let watch (sources: RecvEndpoint list) =
        let mutable evt = interrupts
        for rx in sources do
            evt <- Choose (Wrap (endpointRecvEvent rx, fun h -> selected <- rx; h), evt)
        evt
    let mutable live: RecvEndpoint list = inputs
    let mutable wait = watch live
    while true do
        if power.Pending && acpiDrainPowerReply power.Client then power.Pending <- false
        ps2Service ps2 ps2Output
        let mutable backlog = false
        for rx in live do
            let mutable remaining = 64
            while remaining > 0 do
                let struct (header, value, _, _) = endpointTryRecv4 rx
                if header < 0 then remaining <- 0
                else
                    conEvent con power header value
                    remaining <- remaining - 1
                    if remaining = 0 then backlog <- true
        if backlog then yield_ ()
        else
            let ready =
                match power.Client with
                | Some port when power.Pending -> Choose (EndpointReadable port.Reply, wait)
                | _ -> wait
            selected <- inputNoRecv
            let header = syncUntil ready deadlineNever
            if selected <> inputNoRecv then
                if header = ENDPOINT_CLOSED then
                    live <- List.filter (fun rx -> rx <> selected) live
                    wait <- watch live
                else
                    let struct (status, value, _, _) = endpointTryRead3 selected
                    if status = 1 then conEvent con power header value

let conStart wiring ps2Output inputs graphics client ready hardware =
    let wire owner =
        let brightness = gpuBindPort graphics owner
        match acpiBindClient client owner, acpiBindReady ready owner with
        | Some power, Some startup when not (gpuPortAvailable graphics) || gpuPortAvailable brightness ->
            Some (wiring, inputMoveSend ps2Output owner, List.map (fun rx -> inputMoveRecv rx owner) inputs, brightness, power, startup, hardware)
        | _ -> None
    let identity = spawnWithEndpointWiring "console" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire conProc
    if identity = 0L<procidentity> then kernelPanic "console input owner spawn"
    procIdentityPid identity
