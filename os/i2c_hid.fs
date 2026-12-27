[<AutoOpen>]
module I2cHid

// ============================================================================
// HID over I2C touchpad (Precision Touchpad) on the LPSS I2C controller.
//
// Discovery (tpdDiscover): no AML interpreter yet, so scan the DSDT and the
// SSDTs for a device whose _HID/_CID is PNP0C50 (string or EISAID) and read
// its resources from the static ResourceTemplate buffer in the device body:
// I2cSerialBus (address, speed, controller path), Interrupt (GSI, level /
// polarity) or GpioInt (pin), and the HID descriptor register from the
// _DSM's first integer Return. Fallback: probe common addresses/registers
// (a HID descriptor is accepted only with length 30 and bcdVersion 1.00).
//
// Protocol (HID over I2C 1.00): HID descriptor, SET_POWER ON, RESET and its
// reset-complete interrupt (an empty input report), report descriptor,
// SET_REPORT(feature Input Mode = 3: PTP), then input reports on interrupt.
//
// Interrupt: level / active low (from _CRS) on the IOAPIC. The ISR masks the
// redirection entry, sets a flag and EOIs; the driver process services
// the device in bounded slices and rearms the line (touchpad.fs).
// Reports become input events (input.fs inputPost, evdev-style
// multitouch protocol B like Linux hid-multitouch: contact id -> MT slot,
// MT_TRACKING_ID -1 on lift, MT_TOOL_TYPE palm for confidence 0, BTN,
// MSC_TIMESTAMP, SYN); a monitor proc subscribed to them logs [INPUT] lines.
//
// ACPI bytes and transfer buffers are KPtr; the runtime owns IRQ delivery.
// ============================================================================

// --- discovery results ----------------------------------------------------
type TouchpadDiscovery =
    { mutable Address: int
      mutable Speed: int<hz>
      mutable DescriptorReg: int
      mutable IrqKind: int
      mutable Gsi: int
      mutable IrqLevel: int
      mutable IrqLow: int
      mutable GpioPin: int
      mutable ControllerDevfn: int
      mutable ControllerSourceEnd: KPtr
      mutable DiscoveryKind: int
      mutable AcpiTable: KPtr
      mutable ElanHid: KPtr }

let private touchpadDiscovery () : TouchpadDiscovery =
    { Address = 0
      Speed = 0<hz>
      DescriptorReg = -1
      IrqKind = 0
      Gsi = -1
      IrqLevel = 1
      IrqLow = 1
      GpioPin = -1
      ControllerDevfn = -1
      ControllerSourceEnd = kptrNull
      DiscoveryKind = 0
      AcpiTable = kptrNull
      ElanHid = kptrNull }

type TouchpadDevice =
    { Controller: I2cController
      Config: TouchpadDiscovery
      mutable Irq: IrqWait
      mutable AwaitIrq: Event
      mutable RouteReg: int<regoff>
      mutable Route: int
      mutable IrqCount: int
      mutable InputErrors: int
      mutable BurstLimits: int }

// I2cSerialBus (large item 0x0E -> 0x8E, serial bus type 1)
let tpdParseI2c (s: TouchpadDiscovery) (r: KPtr) =
    s.Speed <- kRd32 r 12<bytes> * 1<hz>
    s.Address <- kRd16 r 16<bytes> &&& 0x3FF
    // resource source after the type-specific data: QEMU names the PCI
    // function \_SB.PCI0.Sxx with xx = devfn in hex
    let src = kAdd r ((12 + kRd16 r 10<bytes>) * 1<bytes>)
    let mutable n = 0<bytes>
    while n < 64<bytes> && kRd8 src n <> 0 do
        n <- n + 1<bytes>
    let e = kAdd src n
    if n >= 4<bytes> && kRd8 e 0<bytes> = 0 then s.ControllerSourceEnd <- e
    if n >= 4<bytes> && kRd8 e (-3<bytes>) = 0x53 && kRd8 e (-4<bytes>) = 0x2E then
        let hexv (c: int) = if c >= 0x41 then c - 0x41 + 10 else c - 0x30
        s.ControllerDevfn <- (hexv (kRd8 e ((-2) * 1<bytes>)) <<< 4) ||| hexv (kRd8 e ((-1) * 1<bytes>))

// Extended Interrupt (0x89)
let tpdParseIrq (s: TouchpadDiscovery) (r: KPtr) =
    let fl = kRd8 r 3<bytes>
    s.IrqKind <- 1
    s.IrqLevel <- if (fl &&& 2) <> 0 then 0 else 1
    s.IrqLow <- if (fl &&& 4) <> 0 then 1 else 0
    s.Gsi <- kRd32 r 5<bytes>

// GpioInt (0x8C, connection type 0)
let tpdParseGpioInt (s: TouchpadDiscovery) (r: KPtr) =
    let fl = kRd16 r 7<bytes>
    s.IrqKind <- 2
    s.IrqLevel <- if (fl &&& 1) <> 0 then 0 else 1
    s.IrqLow <- if ((fl >>> 1) &&& 3) = 1 then 1 else 0
    s.GpioPin <- kRd16 r ((kRd16 r 14<bytes>) * 1<bytes>)

let tpdScanResource (s: TouchpadDiscovery) (p: KPtr) =
    let b = kRd8 p 0<bytes>
    let len = kRd16 p 1<bytes>
    if b = 0x8E && s.Address = 0 && kRd8 p 5<bytes> = 1 && len >= 15 && len < 256 then tpdParseI2c s p
    if b = 0x89 && s.IrqKind = 0 && len >= 6 && len < 64 then tpdParseIrq s p
    if b = 0x8C && s.IrqKind = 0 && kRd8 p 4<bytes> = 0 && len >= 22 && len < 256 then tpdParseGpioInt s p

// _DSM: first "Return (integer)" (A4 0A b / A4 0B w) = HID descriptor register
let tpdScanDsm (s: TouchpadDiscovery) (p: KPtr) =
    if s.DescriptorReg < 0 && kRd8 p 0<bytes> = 0xA4 then
        let op = kRd8 p 1<bytes>
        if op = 0x0A then s.DescriptorReg <- kRd8 p 2<bytes>
        if op = 0x0B then s.DescriptorReg <- kRd16 p 2<bytes>

let tpdScanDevice (s: TouchpadDiscovery) =
    let e = devEnd
    let mutable p = devStart
    let mutable dsm = 0
    while kDiff e p > 0L<bytes> do
        tpdScanResource s p
        if kRd8 p 0<bytes> = 0x5F && kRd8 p 1<bytes> = 0x44 && kRd8 p 2<bytes> = 0x53 && kRd8 p 3<bytes> = 0x4D then dsm <- 1
        if dsm = 1 then tpdScanDsm s p
        p <- kAdd p 1<bytes>

// an ELAN native-protocol touchpad _HID: 0D "ELAN" 4 hex digits 00
// (ELAN0000..ELAN06xx, Linux elan-i2c-ids.h; never with a PNP0C50 _CID)
let elanHex (c: int) = if (c >= 0x30 && c <= 0x39) || (c >= 0x41 && c <= 0x46) then 1 else 0
let elanHidAt (p: KPtr) =
    if kRd8 p 0<bytes> = 0x0D && kRd32 p 1<bytes> = 0x4E414C45 && kRd8 p 9<bytes> = 0 then
        elanHex (kRd8 p 5<bytes>) * elanHex (kRd8 p 6<bytes>) * elanHex (kRd8 p 7<bytes>) * elanHex (kRd8 p 8<bytes>)
    else 0

// PNP0C50 as a string (0D "PNP0C50" 00) or EISAID (0C D0 41 0C 50): 1 / 2;
// an ELAN native-protocol touchpad: 3
let tpdHitAt (s: TouchpadDiscovery) (p: KPtr) =
    if kRd8 p 0<bytes> = 0x0D && amlMatch (kAdd p 1<bytes>) pnp0c50 = 1 then 1
    elif kRd8 p 0<bytes> = 0x0C && kRd32 p 1<bytes> = 0x500C41D0 then 2
    elif elanHidAt p = 1 then
        s.ElanHid <- kAdd p 1<bytes>
        3
    else 0

let tpdScanTable (s: TouchpadDiscovery) (t: KPtr) =
    let e = kAdd t ((kRd32 t 4<bytes> - 8) * 1<bytes>)
    let mutable p = kAdd t 36<bytes>
    while s.Address = 0 && kDiff e p > 0L<bytes> do
        let h = tpdHitAt s p
        if h <> 0 then
            amlEnclosingDevice t p
            if devStart <> kptrNull then
                tpdScanDevice s
                if s.Address <> 0 then
                    s.DiscoveryKind <- h
                    s.AcpiTable <- t
        p <- kAdd p 1<bytes>

// The one discovery entry point (to be replaced by the AML interpreter's
// "devices with _HID/_CID PNP0C50 + decoded _CRS" query).
let private tpdDiscover () =
    let s = touchpadDiscovery ()
    tpdCollectTables ()
    let mutable i = 0
    while s.Address = 0 && i < tpdTableCount do
        tpdScanTable s (tpdTables.[i])
        i <- i + 1
    putS "[TPD] ACPI: tables="
    putd tpdTableCount
    if s.Address <> 0 then
        if s.DiscoveryKind = 3 then
            putS " "
            let mutable k = 0
            while k < 8 do
                putc (kRd8 s.ElanHid (k * 1<bytes>))
                k <- k + 1
            putS " (ELAN protocol) via string"
        else
            putS " PNP0C50 via "
            if s.DiscoveryKind = 1 then putS "string" else putS "EISAID"
        putS " in "
        putc (kRd8 s.AcpiTable 0<bytes>); putc (kRd8 s.AcpiTable 1<bytes>); putc (kRd8 s.AcpiTable 2<bytes>); putc (kRd8 s.AcpiTable 3<bytes>)
        putS " i2c=0x"
        putx8 s.Address
        putS " speed="
        putd (int s.Speed)
        putS " ctrl-devfn="
        putd s.ControllerDevfn
        putS " desc-reg="
        putd s.DescriptorReg
        putS " irq-kind="
        putd s.IrqKind
        putS " gsi="
        putd s.Gsi
        putS " gpio-pin="
        putd s.GpioPin
        putS " level="
        putd s.IrqLevel
        putS " low="
        putd s.IrqLow
    else putS " no PNP0C50 or ELAN device (static scan)"
    nl ()
    s

// Keep raw MT frames and physical button samples on the monitor. The desktop
// takes only pointer events, including button *edges*, never BTN_LEFT=0 on
// every touch scan (which could release another device's grab).
let private tpdPointer tx (m: PadMotion) =
    let moved = m.X <> 0 || m.Y <> 0 || m.Wheel <> 0 || m.HWheel <> 0
    if not moved && m.ButtonEdge < 0 && m.TapButton < 0 then 0
    else
        // Single writer. Leave room for a release + SYN even during a long
        // drag. Never send half a tap or an unterminated motion report.
        let room = endpointSendRoom tx
        if room < 0 then 0
        elif room < 24 then
            if m.ButtonEdge = 0 then
                inputSend tx INPUT_BTN 5 0 0
                inputSend tx INPUT_SYN 5 0 0
            if moved || m.ButtonEdge = 1 || m.TapButton >= 0 then 1 else 0
        else
            if m.ButtonEdge = 1 then inputSend tx INPUT_BTN 5 0 1
            if m.X <> 0 then inputSend tx INPUT_REL 5 0 m.X
            if m.Y <> 0 then inputSend tx INPUT_REL 5 1 m.Y
            if m.HWheel <> 0 then inputSend tx INPUT_REL 5 6 m.HWheel
            if m.Wheel <> 0 then inputSend tx INPUT_REL 5 8 m.Wheel
            if m.ButtonEdge = 0 then inputSend tx INPUT_BTN 5 0 0
            if m.TapButton >= 0 then
                inputSend tx INPUT_BTN 5 m.TapButton 1
                inputSend tx INPUT_SYN 5 0 0
                inputSend tx INPUT_BTN 5 m.TapButton 0
            inputSend tx INPUT_SYN 5 0 0
            0

let tpdFrameEnd (outputs: InputOutputs) gesture button count =
    let mutable drops = 0
    if outputs.Monitor <> inputNoSend then
        let raw = { Monitor = outputs.Monitor; Desktop = inputNoSend }
        drops <- inputPublish raw INPUT_BTN 5 0 button
        drops <- drops + inputPublish raw INPUT_SYN 5 0 count
    if outputs.Desktop <> inputNoSend then
        drops <- drops + tpdPointer outputs.Desktop (padFinish gesture (nowMs ()) button)
    drops

// --- HID over I2C ---------------------------------------------------------
let maxFingers = 10

[<Struct>]
type HidContact = { Tracking: int; Tip: int; Confidence: int; X: int; Y: int }

type HidState =
    { Device: TouchpadDevice
      mutable ReportLength: int<bytes>
      mutable ReportReg: int
      mutable InputLength: int<bytes>
      mutable CommandReg: int
      mutable DataReg: int
      mutable Vendor: int
      mutable Product: int
      mutable Version: int
      TipOff: int[]
      ConfidenceOff: int[]
      IdOff: int[]
      IdSize: int[]
      XOff: int[]
      XSize: int[]
      YOff: int[]
      YSize: int[]
      mutable Fingers: int
      mutable TouchId: int
      mutable CountOff: int
      mutable CountSize: int
      mutable ScanOff: int
      mutable ScanSize: int
      mutable ButtonOff: int
      mutable ButtonReport: int
      mutable InputModeId: int
      mutable InputModeOff: int
      mutable InputModeSize: int
      mutable ContactMaxId: int
      mutable ContactMaxOff: int
      mutable ContactMaxSize: int
      mutable MaxX: int
      mutable MaxY: int
      mutable PhysicalX: int
      mutable PhysicalY: int
      mutable Exponent: int
      mutable Unit: int
      mutable AxisUnit: int
      mutable UsagePage: int
      mutable LogicalMax: int
      mutable PhysicalMax: int
      mutable UnitExponent: int
      mutable ReportSize: int
      mutable ReportCount: int
      mutable ReportId: int
      Usages: int[]
      mutable UsageCount: int
      mutable UsageMin: int
      mutable UsageMax: int
      InputBits: int[]
      FeatureBits: int[]
      mutable CollectionDepth: int
      mutable FingerDepth: int
      mutable CurrentFinger: int
      Outputs: InputOutputs
      Gesture: PadGesture
      Contacts: HidContact[]
      mutable Expected: int
      mutable Received: int
      mutable Scan: int
      mutable Button: int
      mutable InputDrops: int
      mutable Frames: int
      mutable Empty: int
      mutable BadReports: int
      SlotKey: int[] }

let private hidState (device: TouchpadDevice) outputs : HidState =
    { Device = device
      ReportLength = 0<bytes>
      ReportReg = 0
      InputLength = 0<bytes>
      CommandReg = 0
      DataReg = 0
      Vendor = 0
      Product = 0
      Version = 0
      TipOff = Array.zeroCreate maxFingers
      ConfidenceOff = Array.init maxFingers (fun _ -> -1)
      IdOff = Array.zeroCreate maxFingers
      IdSize = Array.zeroCreate maxFingers
      XOff = Array.zeroCreate maxFingers
      XSize = Array.zeroCreate maxFingers
      YOff = Array.zeroCreate maxFingers
      YSize = Array.zeroCreate maxFingers
      Fingers = 0
      TouchId = -1
      CountOff = -1
      CountSize = 0
      ScanOff = -1
      ScanSize = 0
      ButtonOff = -1
      ButtonReport = -1
      InputModeId = -1
      InputModeOff = 0
      InputModeSize = 0
      ContactMaxId = -1
      ContactMaxOff = 0
      ContactMaxSize = 0
      MaxX = 0
      MaxY = 0
      PhysicalX = 0
      PhysicalY = 0
      Exponent = 0
      Unit = 0
      AxisUnit = 0
      UsagePage = 0
      LogicalMax = 0
      PhysicalMax = 0
      UnitExponent = 0
      ReportSize = 0
      ReportCount = 0
      ReportId = 0
      Usages = Array.zeroCreate 64
      UsageCount = 0
      UsageMin = -1
      UsageMax = -1
      InputBits = Array.zeroCreate 256
      FeatureBits = Array.zeroCreate 256
      CollectionDepth = 0
      FingerDepth = -1
      CurrentFinger = -1
      Outputs = outputs
      Gesture = padGesture ()
      Contacts = Array.zeroCreate maxFingers
      Expected = 0
      Received = 0
      Scan = 0
      Button = 0
      InputDrops = 0
      Frames = 0
      Empty = 0
      BadReports = 0
      SlotKey = Array.zeroCreate 16 }

let rd16 (p: KPtr) (off: int) = kRd8 p (off * 1<bytes>) ||| (kRd8 p ((off + 1) * 1<bytes>) <<< 8)

let private hidTryDesc (s: HidState) (reg: int) =
    let ctl = s.Device.Controller
    let r = i2cReadRegister ctl s.Device.Config.Address reg 30<bytes>
    if r = 0 && rd16 ctl.ReadBuffer 0 = 30 && rd16 ctl.ReadBuffer 2 = 0x0100 then 1 else 0

let hidLoadDesc (s: HidState) =
    let b = s.Device.Controller.ReadBuffer
    s.ReportLength <- rd16 b 4 * 1<bytes>
    s.ReportReg <- rd16 b 6
    s.InputLength <- rd16 b 10 * 1<bytes>
    s.CommandReg <- rd16 b 16
    s.DataReg <- rd16 b 18
    s.Vendor <- rd16 b 20
    s.Product <- rd16 b 22
    s.Version <- rd16 b 24

[<Immutable>]
let tpdProbeAddrs : int[] = [| 0x2C; 0x15; 0x2A; 0x20; 0x10; 0x38; 0x5D; 0x24 |]
[<Immutable>]
let tpdProbeRegs : int[] = [| 0x20; 0x01; 0x00 |]

// Find the HID descriptor: ACPI register first, then the common ones; with
// no ACPI device, probe the common addresses too. 1 = found.
let hidFindDesc (s: HidState) =
    let mutable ok = 0
    if s.Device.Config.Address <> 0 && s.Device.Config.DescriptorReg >= 0 then ok <- hidTryDesc s s.Device.Config.DescriptorReg
    let mutable i = 0
    while ok = 0 && s.Device.Config.Address <> 0 && i < Array.length tpdProbeRegs do
        s.Device.Config.DescriptorReg <- tpdProbeRegs.[i]
        ok <- hidTryDesc s s.Device.Config.DescriptorReg
        i <- i + 1
    let mutable a = 0
    while ok = 0 && s.Device.Config.DiscoveryKind = 0 && a < Array.length tpdProbeAddrs do
        s.Device.Config.Address <- tpdProbeAddrs.[a]
        let mutable j = 0
        while ok = 0 && j < Array.length tpdProbeRegs do
            s.Device.Config.DescriptorReg <- tpdProbeRegs.[j]
            ok <- hidTryDesc s s.Device.Config.DescriptorReg
            j <- j + 1
        a <- a + 1
    if ok = 1 then hidLoadDesc s
    ok

// command register write: [cmd lo, cmd hi, b0, b1] + extra bytes already in i2cWBuf[4..]
let hidCommand (s: HidState) (op: int) (arg: int) (extra: int<bytes>) =
    let ctl = s.Device.Controller
    let w = ctl.WriteBuffer
    w.[0] <- s.CommandReg &&& 0xFF
    w.[1] <- (s.CommandReg >>> 8) &&& 0xFF
    w.[2] <- arg &&& 0xFF
    w.[3] <- op &&& 0x0F
    i2cXfer ctl s.Device.Config.Address (4<bytes> + extra) 0<bytes>

let hidSetPower (s: HidState) (on: int) = hidCommand s 0x08 (if on = 1 then 0 else 1) 0<bytes>
let hidReset (s: HidState) = hidCommand s 0x01 0 0<bytes>

// HID-over-I2C §7.2. Extended report IDs use the escape nibble 15
// *and* a full ID byte before the data register. A numbered report also
// carries its own ID in the length-prefixed payload.
let hidFeatureHeader (w: int[]) command data id op =
    w.[0] <- command &&& 255
    w.[1] <- command >>> 8
    w.[2] <- 0x30 ||| min 15 id
    w.[3] <- op
    let pos = if id < 15 then 4 else 5
    if pos = 5 then w.[4] <- id
    w.[pos] <- data &&& 255
    w.[pos + 1] <- data >>> 8
    pos + 2

let private hidFeatureLength (s: HidState) id =
    (s.FeatureBits.[id] + 7) / 8 + (if id = 0 then 2 else 3)

let private hidGetFeature (s: HidState) id =
    let ctl = s.Device.Controller
    let header = hidFeatureHeader ctl.WriteBuffer s.CommandReg s.DataReg id 2
    let len = hidFeatureLength s id
    if i2cXfer ctl s.Device.Config.Address (header * 1<bytes>) (len * 1<bytes>) = 0 &&
       rd16 ctl.ReadBuffer 0 = len && (id = 0 || kRd8 ctl.ReadBuffer 2<bytes> = id) then
        kAdd ctl.ReadBuffer (if id = 0 then 2<bytes> else 3<bytes>)
    else kptrNull

let private hidSetMode (s: HidState) =
    let ctl = s.Device.Controller
    let id = s.InputModeId
    let len = hidFeatureLength s id
    let w = ctl.WriteBuffer
    let bits = s.FeatureBits.[id]
    let off = s.InputModeOff
    let size = s.InputModeSize
    // Read/modify/write when the mode shares a feature with other
    // controls. A standalone mode byte needs no GET_REPORT support.
    let shared = off <> 0 || bits <> size
    let old = if shared then hidGetFeature s id else kptrNull
    let header = hidFeatureHeader w s.CommandReg s.DataReg id 3
    if len + header > w.Length || size < 2 || size > 32 || (shared && kIsNull old) then -1
    else
        w.[header] <- len
        w.[header + 1] <- 0
        if id <> 0 then w.[header + 2] <- id
        let start = header + (if id = 0 then 2 else 3)
        for i = 0 to (bits + 7) / 8 - 1 do
            w.[start + i] <- if shared then kRd8 old (i * 1<bytes>) else 0
        for i = 0 to size - 1 do
            let index = start + (off + i) / 8
            let mask = 1 <<< ((off + i) &&& 7)
            w.[index] <- if i < 2 then w.[index] ||| mask else w.[index] &&& (~~~mask)
        i2cXfer ctl s.Device.Config.Address ((header + len) * 1<bytes>) 0<bytes>

// --- report descriptor parser (just the PTP fields) -----------------------
let pUsage (s: HidState) (i: int) =
    if i < s.UsageCount then s.Usages.[i]
    elif s.UsageMin >= 0 then s.UsageMin + i
    elif s.UsageCount > 0 then s.Usages.[s.UsageCount - 1]
    else 0

let pFull (s: HidState) (u: int) = if u > 0xFFFF then u else (s.UsagePage <<< 16) ||| u

let pInputField (s: HidState) (u: int) (off: int) =
    if u = 0x0D0054 then
        s.TouchId <- s.ReportId
        s.CountOff <- off
        s.CountSize <- s.ReportSize
    if u = 0x0D0056 then
        s.ScanOff <- off
        s.ScanSize <- s.ReportSize
    // Some pads put Button 1 before Contact Count, alongside a separate
    // mouse report. Do not pick up the mouse's button or relative axes.
    if u = 0x090001 && (s.TouchId < 0 || s.ReportId = s.TouchId) then
        s.ButtonOff <- off
        s.ButtonReport <- s.ReportId
    if s.FingerDepth >= 0 && s.CurrentFinger >= 0 && s.CurrentFinger < maxFingers then
        if u = 0x0D0042 then s.TipOff.[s.CurrentFinger] <- off
        if u = 0x0D0047 then s.ConfidenceOff.[s.CurrentFinger] <- off
        if u = 0x0D0051 then
            s.IdOff.[s.CurrentFinger] <- off
            s.IdSize.[s.CurrentFinger] <- s.ReportSize
        if u = 0x010030 then
            s.XOff.[s.CurrentFinger] <- off
            s.XSize.[s.CurrentFinger] <- s.ReportSize
            s.MaxX <- s.LogicalMax
            s.PhysicalX <- s.PhysicalMax
            s.Exponent <- s.UnitExponent
            s.AxisUnit <- s.Unit

        if u = 0x010031 then
            s.YOff.[s.CurrentFinger] <- off
            s.YSize.[s.CurrentFinger] <- s.ReportSize
            s.MaxY <- s.LogicalMax
            s.PhysicalY <- s.PhysicalMax

let pInput (s: HidState) (flags: int) =
    let mutable i = 0
    while i < s.ReportCount do
        let off = s.InputBits.[s.ReportId] + i * s.ReportSize
        if (flags &&& 1) = 0 then pInputField s (pFull s (pUsage s i)) off
        i <- i + 1
    s.InputBits.[s.ReportId] <- s.InputBits.[s.ReportId] + s.ReportCount * s.ReportSize

let pFeature (s: HidState) =
    let mutable i = 0
    while i < s.ReportCount do
        let u = pFull s (pUsage s i)
        if u = 0x0D0052 then
            s.InputModeId <- s.ReportId
            s.InputModeOff <- s.FeatureBits.[s.ReportId] + i * s.ReportSize
            s.InputModeSize <- s.ReportSize
        if u = 0x0D0055 then
            s.ContactMaxId <- s.ReportId
            s.ContactMaxOff <- s.FeatureBits.[s.ReportId] + i * s.ReportSize
            s.ContactMaxSize <- s.ReportSize
        i <- i + 1
    s.FeatureBits.[s.ReportId] <- s.FeatureBits.[s.ReportId] + s.ReportCount * s.ReportSize

let pCollection (s: HidState) (kind: int) =
    let u = pFull s (pUsage s 0)
    s.CollectionDepth <- s.CollectionDepth + 1
    if kind = 2 && u = 0x0D0022 then
        s.FingerDepth <- s.CollectionDepth
        s.CurrentFinger <- s.CurrentFinger + 1
        if s.CurrentFinger + 1 > s.Fingers then s.Fingers <- s.CurrentFinger + 1

let pEndCollection (s: HidState) =
    if s.CollectionDepth = s.FingerDepth then
        s.FingerDepth <- -1
    s.CollectionDepth <- s.CollectionDepth - 1

let pClearLocals (s: HidState) =
    s.UsageCount <- 0
    s.UsageMin <- -1
    s.UsageMax <- -1

let sext (v: int) (size: int) =
    if size = 1 && v >= 0x80 then v - 0x100
    elif size = 2 && v >= 0x8000 then v - 0x10000
    elif size = 4 then
        // Sign-extend the low 32 bits.
        let u = int64 v &&& 0xFFFFFFFFL
        int (if u >= 0x80000000L then u - 0x100000000L else u)
    else v

let pMain (s: HidState) (tag: int) (v: int) =
    if tag = 8 then pInput s v
    if tag = 0xB then
        if v &&& 1 = 0 then pFeature s
        else s.FeatureBits.[s.ReportId] <- s.FeatureBits.[s.ReportId] + s.ReportCount * s.ReportSize
    if tag = 0xA then pCollection s v
    if tag = 0xC then pEndCollection s

    pClearLocals s

let pGlobal (s: HidState) (tag: int) (v: int) (size: int) =
    if tag = 0 then s.UsagePage <- v
    if tag = 2 then s.LogicalMax <- sext v size
    if tag = 4 then s.PhysicalMax <- sext v size
    if tag = 5 then
        let e = v &&& 15
        s.UnitExponent <- (if e >= 8 then e - 16 else e)
    if tag = 6 then s.Unit <- v

    if tag = 7 then s.ReportSize <- v
    if tag = 8 then
        s.ReportId <- v &&& 0xFF
        // a new touch report starts the finger numbering again
        if s.CurrentFinger >= 0 && s.FingerDepth < 0 then s.CurrentFinger <- -1
    if tag = 9 then s.ReportCount <- v

let pLocal (s: HidState) (tag: int) (v: int) =
    if tag = 0 && s.UsageCount < 64 then
        s.Usages.[s.UsageCount] <- v
        s.UsageCount <- s.UsageCount + 1
    if tag = 1 then s.UsageMin <- v
    if tag = 2 then s.UsageMax <- v

let pItemValue (p: KPtr) (off: int) (size: int) =
    if size = 1 then kRd8 p (off * 1<bytes>)
    elif size = 2 then rd16 p off
    elif size = 4 then kRd32 p (off * 1<bytes>)
    else 0

let hidParse (s: HidState) (rd: KPtr) (len: int) =
    let mutable p = 0
    while p < len do
        let b = kRd8 rd (p * 1<bytes>)
        if b = 0xFE then p <- p + 3 + kRd8 rd ((p + 1) * 1<bytes>)
        else
            let size = if (b &&& 3) = 3 then 4 else b &&& 3
            let typ = (b >>> 2) &&& 3
            let tag = b >>> 4
            let v = pItemValue rd (p + 1) size
            if typ = 0 then pMain s tag v
            if typ = 1 then pGlobal s tag v size
            if typ = 2 then pLocal s tag v
            p <- p + 1 + size

// --- report field access ----------------------------------------------------
let getBits (buf: KPtr) (off: int) (size: int) =
    let mutable v = 0
    let mutable i = 0
    while i < size do
        let bit = off + i
        if ((kRd8 buf ((bit >>> 3) * 1<bytes>) >>> (bit &&& 7)) &&& 1) <> 0 then v <- v ||| (1 <<< i)
        i <- i + 1
    v

// --- interrupt ----------------------------------------------------------------
// The EC diagnostics can read this hardware entry without access to the touchpad heap.
let mutable private tpdActiveReg = 0<regoff>
let tpdRedirection () =
    if tpdActiveReg = 0<regoff> then 0 else ioapicReadReg tpdActiveReg

let tpdUnmask (d: TouchpadDevice) =
    if d.Irq <> 0<irqwait> then ioapicWriteReg d.RouteReg d.Route

// Keep the IOAPIC entry masked from delivery until the driver drains reports.
let private tpdRouteGsi (d: TouchpadDevice) (gsi: int) (level: int) (low: int) =
    ioapicInit ()
    let idx = gsi - acpiIoapicGsiBase
    let baseM = ioapicBaseM ()
    if baseM <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let reg = 0x10<regoff> + idx * 2<regoff>
        let w = irqWaitAlloc ()
        let pol = if low = 1 then 1 <<< 13 else 0
        let trig = if level = 1 then 1 <<< 15 else 0
        let route = int (irqWaitVector w) ||| pol ||| trig
        let masked = route ||| (1 <<< 16)
        irqWaitMaskIoapic w baseM (ioapicLock ()) reg masked
        ioapicWriteReg reg (1 <<< 16)
        ioapicWriteReg (reg + 1<regoff>) (rtLapicId () <<< 24)
        ioapicWriteReg reg masked
        d.RouteReg <- reg
        d.Route <- route
        d.Irq <- w
        d.AwaitIrq <- WaitIrq w
        tpdActiveReg <- reg
    putS "[TPD] irq: gsi="
    putd gsi
    putS " ioapic-pin="
    putd idx
    putS " vector="
    putx8 (int (irqWaitVector d.Irq))
    if level = 1 then putS " level" else putS " edge"
    if low = 1 then putS " active-low" else putS " active-high"
    if d.Config.IrqKind = 2 && agOn = 1 then putS " (AMD GPIO controller, touchpad on its pin)"
    if d.Config.IrqKind = 2 && agOn = 0 then putS " (PCH GPIO controller, touchpad on its pad)"
    if d.Irq <> 0<irqwait> then putS " routed\n" else putS " NOT routed\n"

let tpdIrqSetup (d: TouchpadDevice) =
    if d.Config.IrqKind = 1 then tpdRouteGsi d d.Config.Gsi d.Config.IrqLevel d.Config.IrqLow
    if d.Config.IrqKind = 2 then
        if agSetup d.Config.GpioPin d.Config.IrqLevel d.Config.IrqLow = 1 then tpdRouteGsi d agGsi agLevel agLow
        elif gpioSetup d.Config.GpioPin d.Config.IrqLevel d.Config.IrqLow = 1 then tpdRouteGsi d gpioGsi gpioIrqLevel gpioIrqLow
        else putS "[TPD] irq: GpioInt pin unusable\n"

let tpdClose (d: TouchpadDevice) =
    if d.Irq <> 0<irqwait> then
        ioapicWriteReg d.RouteReg 0x10000
        if d.Config.IrqKind = 2 then
            if agOn = 1 then agMaskPin () else gpioMaskPad ()
        tpdActiveReg <- 0<regoff>
        irqWaitFree d.Irq true |> ignore
    i2cClose d.Controller

// Clear the GPIO latch and unmask. Levels re-latch if still asserted;
// edge sources must be armed before draining the last report.
let tpdIrqDone (d: TouchpadDevice) =
    if d.Irq <> 0<irqwait> && d.Config.IrqKind = 2 then
        if agOn = 1 then agAck () else gpioAck ()
        gpEvents <- gpEvents + 1
    tpdUnmask d

let tpdWaitUntil (d: TouchpadDevice) deadline =
    let r = syncUntil d.AwaitIrq deadline
    if r = NOT_READY then 0
    else
        d.IrqCount <- d.IrqCount + 1
        1

let tpdWaitIrq (d: TouchpadDevice) (timeout: int64<ms>) =
    tpdWaitUntil d (deadlineInMs timeout)

// --- input reports -> pointer queue -----------------------------------------
let tpdSlotFor (s: HidState) (cid: int) (alloc: int) =
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < s.SlotKey.Length do
        if s.SlotKey.[i] = cid + 1 then slot <- i
        i <- i + 1
    if slot < 0 && alloc = 1 then
        i <- 0
        while slot < 0 && i < s.SlotKey.Length do
            if s.SlotKey.[i] = 0 then slot <- i
            i <- i + 1
        if slot >= 0 then s.SlotKey.[slot] <- cid + 1
    slot

let private tpdContact (s: HidState) (c: HidContact) =
    let tip = c.Tip
    let cid = c.Tracking
    // a lifted contact that was never down has no slot: dropped, as Linux does
    let slot = tpdSlotFor s cid tip
    if slot >= 0 then
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_SLOT slot)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_TRACKING_ID (if tip = 1 then cid else -1))
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_X c.X)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_Y c.Y)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_TOOL_TYPE (if c.Confidence = 1 then MT_TOOL_FINGER else MT_TOOL_PALM))
        if tip = 0 then s.SlotKey.[slot] <- 0

let private tpdDiscardScan (s: HidState) =
    s.BadReports <- s.BadReports + 1
    s.Expected <- 0
    padDiscontinuity s.Gesture

// Hybrid PTP devices may send only one finger per packet. Contact Count is
// the total in the first packet and zero in the continuations. Buffer the
// scan before publishing so a lost continuation cannot leak a partial tap.
let tpdTouchReport (s: HidState) (rep: KPtr) =
    let cc = getBits rep s.CountOff s.CountSize
    let scan = if s.ScanOff >= 0 then getBits rep s.ScanOff s.ScanSize else 0
    if cc < 0 || cc > maxFingers then tpdDiscardScan s
    else
        // A zero count on a new scan is a standalone button/lift frame,
        // not the missing tail of the previous hybrid report.
        if s.Expected > 0 && (cc > 0 || scan <> s.Scan) then tpdDiscardScan s
        if s.Expected = 0 then
            s.Scan <- scan
            s.Expected <- cc
            s.Received <- 0
            s.Button <- if s.ButtonReport = s.TouchId then getBits rep s.ButtonOff 1 else 0
        let n = min s.Fingers (s.Expected - s.Received)
        let mutable f = 0
        while f < n do
            s.Contacts.[s.Received] <-
                { Tip = getBits rep s.TipOff.[f] 1
                  Confidence = if s.ConfidenceOff.[f] < 0 then 1 else getBits rep s.ConfidenceOff.[f] 1
                  Tracking = getBits rep s.IdOff.[f] s.IdSize.[f]
                  X = getBits rep s.XOff.[f] s.XSize.[f]
                  Y = getBits rep s.YOff.[f] s.YSize.[f] }
            s.Received <- s.Received + 1
            f <- f + 1
        if s.Received = s.Expected then
            f <- 0
            while f < s.Received do
                let c = s.Contacts.[f]
                if s.Outputs.Monitor <> inputNoSend then tpdContact s c
                if s.Outputs.Desktop <> inputNoSend then
                    let confident = c.Confidence = 1 && c.X <= s.MaxX && c.Y <= s.MaxY
                    padHidContact s.Gesture c.Tracking c.X c.Y (c.Tip = 1) confident
                f <- f + 1
            s.InputDrops <- s.InputDrops + tpdFrameEnd s.Outputs s.Gesture s.Button s.Received
            s.Expected <- 0
            s.Frames <- s.Frames + 1

// 0 = idle, 1 = touch report (possibly one part of a hybrid frame),
// 2 = other or malformed report, -1 = transport error.
let private tpdConsumeInput (s: HidState) r =
    let ctl = s.Device.Controller
    if r <> 0 then
        s.Expected <- 0
        padDiscontinuity s.Gesture
        -1
    else
        let len = rd16 ctl.ReadBuffer 0
        if len = 0 || len = 0xFFFF then
            s.Empty <- s.Empty + 1
            0
        elif len < 3 || len > int s.InputLength then
            tpdDiscardScan s
            2
        else
            let id = kRd8 ctl.ReadBuffer 2<bytes>
            if id <> s.TouchId then
                s.BadReports <- s.BadReports + 1
                2
            elif len < 3 + (s.InputBits.[id] + 7) / 8 then
                tpdDiscardScan s
                2
            else
                tpdTouchReport s (kAdd ctl.ReadBuffer 3<bytes>)
                1

let tpdReadInput (s: HidState) =
    tpdConsumeInput s (i2cReadInput s.Device.Controller s.Device.Config.Address s.InputLength)

// --- bring-up -----------------------------------------------------------------
let private tpdAxisRes (s: HidState) logical physical =
    // HID SI linear uses centimetres, English linear inches. Work in tenths
    // of a millimetre and round rather than truncating the device resolution.
    if physical <= 0 || s.Exponent > 0 then 0
    else
        let mutable scale = 10L
        let mutable e = s.Exponent
        while e < 0 do
            scale <- scale * 10L
            e <- e + 1
        let extent = int64 physical * (if s.AxisUnit = 0x13 then 254L else 100L)
        int ((int64 logical * scale + extent / 2L) / extent)

let tpdReportLayout (s: HidState) =
    putS "[TPD] report: touch id="
    putd s.TouchId
    putS " s.Fingers="
    putd s.Fingers
    putS " x-max="
    putd s.MaxX
    putS " y-max="
    putd s.MaxY
    putS " res="
    putd s.Gesture.UnitsX
    putS " contact-count@"
    putd s.CountOff
    putS " button@"
    putd s.ButtonOff
    putS " input-mode-feature="
    putd s.InputModeId
    putS " contact-max-feature="
    putd s.ContactMaxId
    nl ()

let tpdHidReport (s: HidState) =
    putS "[TPD] HID descriptor @0x"
    putx16 s.Device.Config.DescriptorReg
    putS ": "
    putx16 s.Vendor
    putc 58
    putx16 s.Product
    putS " v"
    putx16 s.Version
    putS " rdesc="
    putd (int s.ReportLength)
    putS " max-input="
    putd (int s.InputLength)
    putS " cmd=0x"
    putx16 s.CommandReg
    putS " data=0x"
    putx16 s.DataReg
    nl ()

// RESET and its completion: an empty input report with the interrupt
let tpdResetHandshake (s: HidState) =
    let _ = hidSetPower s 1
    spinUs 1000L<us>
    // An edge signalling RESET completion can arrive during the write.
    tpdUnmask s.Device
    let r = hidReset s
    let w = tpdWaitIrq s.Device 1000L<ms>
    let e = tpdConsumeInput s (i2cXfer s.Device.Controller s.Device.Config.Address 0<bytes> s.InputLength)
    tpdIrqDone s.Device
    putS "[TPD] reset: cmd="
    putd r
    putS " irq="
    putd w
    putS " sentinel="
    if e = 0 then putS "ok" else putS "MISSING"
    nl ()
    w <> 0

let tpdLoadRdesc (s: HidState) =
    let ctl = s.Device.Controller
    let r = i2cReadRegister ctl s.Device.Config.Address s.ReportReg s.ReportLength
    if r = 0 then hidParse s ctl.ReadBuffer (int s.ReportLength)
    r = 0

let tpdContactMax (s: HidState) =
    if s.ContactMaxId >= 0 then
        let payload = hidGetFeature s s.ContactMaxId
        if kIsNull payload then 0 else getBits payload s.ContactMaxOff s.ContactMaxSize
    else 0

let tpdSetPtpMode (s: HidState) =
    if s.InputModeId >= 0 then
        let r = hidSetMode s
        putS "[TPD] input mode -> PTP (feature "
        putd s.InputModeId
        putS "): "
        putd r
        nl ()

let tpdInit () =
    let config = tpdDiscover ()
    if config.IrqKind = 0 || (config.IrqKind = 1 && not (gpioRoutable config.Gsi)) then
        putS "[TPD] No usable interrupt resource; touchpad disabled\n"
        None
    else
        // An AMDI0010 controller named by the resource source, else PCI LPSS.
        let ctl =
            match amdI2cStart config.ControllerSourceEnd with
            | Some c -> Some c
            | None -> lpssI2cStart config.ControllerDevfn
        match ctl with
        | Some c ->
            let d = { Controller = c; Config = config; Irq = 0<irqwait>; AwaitIrq = Never
                      RouteReg = 0<regoff>; Route = 0; IrqCount = 0
                      InputErrors = 0; BurstLimits = 0 }
            tpdIrqSetup d
            if d.Irq <> 0<irqwait> then Some d
            else
                putS "[TPD] No IRQ route; touchpad disabled\n"
                tpdClose d
                None
        | None -> None

let tpdInitHid (d: TouchpadDevice) outputs =
    let s = hidState d outputs
    if hidFindDesc s = 0 then
        putS "[TPD] no HID-over-I2C descriptor found\n"
        None
    else
        tpdHidReport s
        if not (tpdResetHandshake s) then
            putS "[TPD] No RESET completion IRQ; touchpad disabled\n"
            None
        elif not (tpdLoadRdesc s) || s.TouchId < 0 || s.Fingers < 1 || s.Fingers > maxFingers ||
             s.MaxX <= 0 || s.MaxY <= 0 then
            putS "[TPD] report descriptor read failed\n"
            None
        else
            padConfigure s.Gesture s.MaxX s.MaxY (tpdAxisRes s s.MaxX s.PhysicalX) (tpdAxisRes s s.MaxY s.PhysicalY)
            tpdReportLayout s
            let cmax = tpdContactMax s
            putS "[TPD] touchpad registered as input device 5"
            putS " max-contacts="
            putd cmax
            nl ()
            tpdSetPtpMode s
            Some s

let tpdInputStats (d: TouchpadDevice) =
    putS " input-errors="; putd d.InputErrors
    putS " burst-limits="; putd d.BurstLimits
    nl ()

let tpdStatus (s: HidState) =
    putS "[TPD] status: frames="
    putd s.Frames
    putS " irqs="
    putd s.Device.IrqCount
    putS " empty="
    putd s.Empty
    putS " other-reports="
    putd s.BadReports
    putS " i2c xfers="
    putd s.Device.Controller.Transfers
    putS " aborts="
    putd s.Device.Controller.Aborts
    putS " timeouts="
    putd s.Device.Controller.Timeouts
    putS " dropped="
    putd s.InputDrops
    tpdInputStats s.Device
// --- input monitor: the pointer queue as [INPUT] log lines ---------------------
type InputMonitor =
    { X: int[]
      Y: int[]
      Tip: int[]
      ContactId: int[]
      mutable Count: int
      mutable Button: int
      mutable Frames: int
      mutable Slot: int
      SlotContactId: int[]
      mutable Current: int }

let private inputMonitor () : InputMonitor =
    { X = Array.zeroCreate 16
      Y = Array.zeroCreate 16
      Tip = Array.zeroCreate 16
      ContactId = Array.zeroCreate 16
      Count = 0
      Button = 0
      Frames = 0
      Slot = 0
      SlotContactId = Array.zeroCreate 16
      Current = -1 }

let monPrintFrame (s: InputMonitor) (dev: int) =
    putS "[INPUT] dev="
    putd dev
    putS " n="
    putd s.Frames
    putS " contacts="
    let mutable i = 0
    while i < s.Count do
        if i > 0 then putc 44
        putd s.ContactId.[i]
        putc 58
        putd s.Tip.[i]
        putc 58
        putd s.X.[i]
        putc 58
        putd s.Y.[i]
        i <- i + 1
    putS " btn="
    putd s.Button
    nl ()
    s.Frames <- s.Frames + 1
    s.Count <- 0

// evdev MT protocol B back to one entry per reported contact, in report order
let monAbs (s: InputMonitor) (code: int) (v: int) =
    if code = ABS_MT_SLOT then
        if s.Count < 16 && v >= 0 && v < 16 then
            s.Current <- s.Count
            s.ContactId.[s.Count] <- s.SlotContactId.[v]
            s.Tip.[s.Count] <- 0
            s.X.[s.Count] <- 0
            s.Y.[s.Count] <- 0
            s.Count <- s.Count + 1
            s.Slot <- v
        else s.Current <- -1
    elif s.Current >= 0 then
        if code = ABS_MT_TRACKING_ID then
            if v >= 0 then
                s.SlotContactId.[s.Slot] <- v
                s.ContactId.[s.Current] <- v
                s.Tip.[s.Current] <- 1
            else s.Tip.[s.Current] <- 0
        elif code = ABS_MT_POSITION_X then s.X.[s.Current] <- v
        elif code = ABS_MT_POSITION_Y then s.Y.[s.Current] <- v

let monEvent (s: InputMonitor) (ev: InputEvent) =
    let w0 = ev.Header
    let kind = inputKind w0
    if inputDev w0 = 7 then
        if kind = INPUT_BTN || kind = INPUT_REL then
            putS (if kind = INPUT_BTN then "[PTR] btn dev=7 code=" else "[PTR] rel dev=7 code=")
            putd (inputCode w0); putS " value="; putd ev.Value; nl ()
    elif kind = INPUT_ABS then monAbs s (inputCode w0) ev.Value
    elif kind = INPUT_BTN then
        if inputCode w0 = 0 then s.Button <- ev.Value
    elif kind = INPUT_SYN then
        monPrintFrame s (inputDev w0)
        s.Current <- -1

let inputMonProc (rx: RecvEndpoint) =
    let s = inputMonitor ()
    let ev = { Header = 0; Value = 0; Timestamp = 0L<tsc> }
    let mutable open_ = true
    while open_ do
        if inputRead rx ev deadlineNever = 1 then monEvent s ev
        else open_ <- false
    if s.Frames > 0 then
        putS "[INPUT] monitor done frames="; putd s.Frames; nl ()
