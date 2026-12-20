[<AutoOpen>]
module ElanI2c

// ============================================================================
// ELAN touchpad on its native I2C protocol (Linux elan_i2c), the second
// touchpad class next to HID over I2C.  i2c_hid.fs's discovery finds the
// ACPI device (_HID ELANxxxx, no PNP0C50 _CID), its I2C address and
// interrupt, and brings up the LPSS controller; this file speaks the
// protocol and touchpad.fs runs the driver proc.
//
// Protocol (all registers 16-bit little-endian; read = write the register,
// repeated START, read 2 bytes):
//   STAND 0x0005 <- 0x0100 reset (then a 2-byte 00 00 ack with interrupt),
//                   0x0800 wake, 0x0801 sleep
//   0x0001 device descriptor (30 bytes), 0x0002 report descriptor (158)
//   0x0100 pattern (byte 1), 0x0101 product id, 0x0102 firmware (byte 0),
//   0x0103 IC type (big-endian), 0x0104 sample version (byte 1) + clickpad
//   (byte 0 bit 4), 0x0105 X/Y traces, 0x0106/0x0107 max X/Y,
//   0x0108 resolution (pattern <= 1: dpi = v * 10 + 790), 0x0110 IAP version
//   SET 0x0300 <- 1: absolute mode
// Reports: plain 34-byte reads, [len 0x22 0x00][0x5D][tp_info][5 bytes per
// valid finger], tp_info bit 0 = button, bit 3+i = finger i valid; finger
// data x = (b0 & 0xF0) << 4 | b1, y = max_y - ((b0 & 0x0F) << 8 | b2).
// Fingers map to MT slots 0..4 one to one (tracking id = finger index); a
// finger going invalid is posted as a lift at its last position.
// Reports are read from the shared DesignWare driver's KPtr transfer buffer.
// ============================================================================

type ElanState =
    { Device: TouchpadDevice
      mutable Product: int
      mutable Pattern: int
      mutable Firmware: int
      mutable Ic: int
      mutable Sample: int
      mutable Iap: int
      mutable Clickpad: int
      mutable MaxX: int
      mutable MaxY: int
      mutable Resolution: int
      mutable TracesX: int
      mutable TracesY: int
      mutable Vendor: int
      Outputs: InputOutputs
      Gesture: PadGesture
      mutable InputDrops: int
      mutable Frames: int
      mutable Empty: int
      mutable OtherReports: int
      mutable Errors: int
      Down: int[]
      LastX: int[]
      LastY: int[] }

let private elanState (d: TouchpadDevice) outputs : ElanState =
    { Device = d
      Product = 0
      Pattern = 0
      Firmware = 0
      Ic = 0
      Sample = 0
      Iap = 0
      Clickpad = 0
      MaxX = 0
      MaxY = 0
      Resolution = 0
      TracesX = 0
      TracesY = 0
      Vendor = 0
      Outputs = outputs
      Gesture = padGesture ()
      InputDrops = 0
      Frames = 0
      Empty = 0
      OtherReports = 0
      Errors = 0
      Down = Array.zeroCreate 5
      LastX = Array.zeroCreate 5
      LastY = Array.zeroCreate 5 }

// register write: [reg lo, reg hi, val lo, val hi]
let elanW (s: ElanState) (reg: int) (v: int) =
    let ctl = s.Device.Controller
    let w = ctl.WriteBuffer
    w.[0] <- reg &&& 0xFF
    w.[1] <- (reg >>> 8) &&& 0xFF
    w.[2] <- v &&& 0xFF
    w.[3] <- (v >>> 8) &&& 0xFF
    let r = i2cXfer ctl s.Device.Config.Address 4<bytes> 0<bytes>
    if r <> 0 then s.Errors <- s.Errors + 1
    r

// register read (2 bytes into s.Device.Controller.ReadBuffer); 0 = ok
let elanR (s: ElanState) (reg: int) =
    let r = i2cReadRegister s.Device.Controller s.Device.Config.Address reg 2<bytes>
    if r <> 0 then s.Errors <- s.Errors + 1
    r

let elanB0 (s: ElanState) = kRd8 s.Device.Controller.ReadBuffer 0<bytes>
let elanB1 (s: ElanState) = kRd8 s.Device.Controller.ReadBuffer 1<bytes>

// reset, the 00 00 acknowledgement (with its interrupt), the descriptors
let elanReset (s: ElanState) =
    tpdUnmask s.Device
    let r = elanW s 0x0005 0x0100
    let w = tpdWaitIrq s.Device 300L<ms>
    let a = i2cXfer s.Device.Controller s.Device.Config.Address 0<bytes> 2<bytes>
    let ack = if a = 0 && kRd16 s.Device.Controller.ReadBuffer 0<bytes> = 0 then 1 else 0
    tpdIrqDone s.Device
    putS "[ELAN] reset: cmd="
    putd r
    putS " irq="
    putd w
    putS " ack="
    if ack = 1 then putS "ok" else putS "MISSING"
    nl ()
    ack

let elanDescriptors (s: ElanState) =
    let d = i2cReadRegister s.Device.Controller s.Device.Config.Address 0x0001 30<bytes>
    let ok = if d = 0 && kRd16 s.Device.Controller.ReadBuffer 0<bytes> = 30 then 1 else 0
    if ok = 1 then s.Vendor <- kRd16 s.Device.Controller.ReadBuffer 20<bytes>
    let rdl = if ok = 1 then kRd16 s.Device.Controller.ReadBuffer 4<bytes> else 0
    let r = i2cReadRegister s.Device.Controller s.Device.Config.Address 0x0002 158<bytes>
    putS "[ELAN] descriptors: device="
    if ok = 1 then putS "ok" else putS "BAD"
    putS " vendor="
    putx16 s.Vendor
    putS " report-desc="
    putd rdl
    if r = 0 then putS " read" else putS " FAILED"
    nl ()
    if ok = 1 && r = 0 then 1 else 0

let elanQueryIds (s: ElanState) =
    if elanR s 0x0101 = 0 then s.Product <- kRd16 s.Device.Controller.ReadBuffer 0<bytes>
    if elanR s 0x0100 = 0 then s.Pattern <- (if kRd16 s.Device.Controller.ReadBuffer 0<bytes> = 0xFFFF then 0 else elanB1 s)
    if elanR s 0x0102 = 0 then s.Firmware <- elanB0 s
    if elanR s 0x0103 = 0 then s.Ic <- (elanB0 s <<< 8) ||| elanB1 s
    if elanR s 0x0104 = 0 then
        s.Sample <- elanB1 s
        s.Clickpad <- (elanB0 s >>> 4) &&& 1
    if elanR s 0x0110 = 0 then s.Iap <- elanB1 s

let elanQueryGeometry (s: ElanState) =
    if elanR s 0x0106 = 0 then s.MaxX <- kRd16 s.Device.Controller.ReadBuffer 0<bytes> &&& 0x0FFF
    if elanR s 0x0107 = 0 then s.MaxY <- kRd16 s.Device.Controller.ReadBuffer 0<bytes> &&& 0x0FFF
    if elanR s 0x0105 = 0 then
        s.TracesX <- elanB0 s
        s.TracesY <- elanB1 s
    if elanR s 0x0108 = 0 then
        let v = elanB0 s
        let sv = if v >= 128 then v - 256 else v
        let dpi = if s.Pattern <= 1 then sv * 10 + 790 else (sv + 3) * 100
        s.Resolution <- dpi * 10 / 254

let elanPrintIds (s: ElanState) =
    putS "[ELAN] Module ID: 0x"
    putx16 s.Product
    putS " Firmware: 0x"
    putx16 s.Firmware
    putS " Sample: 0x"
    putx16 s.Sample
    putS " IAP: 0x"
    putx16 s.Iap
    putS " ic-type=0x"
    putx16 s.Ic
    putS " pattern="
    putd s.Pattern
    putS " clickpad="
    putd s.Clickpad
    nl ()
    putS "[ELAN] geometry: x-max="
    putd s.MaxX
    putS " y-max="
    putd s.MaxY
    putS " traces="
    putd s.TracesX
    putc 120
    putd s.TracesY
    putS " res="
    putd s.Resolution
    nl ()

// Return the native protocol state once the pad is in absolute mode.
let elanInit (d: TouchpadDevice) outputs =
    let s = elanState d outputs
    tpdIrqSetup d
    if elanReset s = 0 then None
    elif elanDescriptors s = 0 then None
    else
        elanQueryIds s
        elanQueryGeometry s
        padConfigure s.Gesture s.MaxX s.MaxY s.Resolution s.Resolution
        elanPrintIds s
        let m = elanW s 0x0300 0x0001
        let w = elanW s 0x0005 0x0800
        putS "[ELAN] absolute mode="
        putd m
        putS " wake="
        putd w
        putS "; touchpad registered as input device 5 max-contacts=5"
        nl ()
        if m = 0 && w = 0 && s.MaxX > 0 && s.MaxY > 0 then Some s else None

let elanFinger (s: ElanState) (rep: KPtr) (i: int) (off: int<bytes>) =
    let b0 = kRd8 rep off
    let x = ((b0 &&& 0xF0) <<< 4) ||| kRd8 rep (off + 1<bytes>)
    let y = s.MaxY - (((b0 &&& 0x0F) <<< 8) ||| kRd8 rep (off + 2<bytes>))
    if s.Outputs.Desktop <> inputNoSend then
        if x > s.MaxX || y < 0 then s.Gesture.Palm <- true
        else padFinger s.Gesture i x y
    if s.Outputs.Monitor <> inputNoSend then
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_SLOT i)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_TRACKING_ID i)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_X x)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_Y y)
        s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_TOOL_TYPE MT_TOOL_FINGER)
        s.Down.[i] <- 1
        s.LastX.[i] <- x
        s.LastY.[i] <- y

let elanLift (s: ElanState) (i: int) =
    s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_SLOT i)
    s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_TRACKING_ID (-1))
    s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_X s.LastX.[i])
    s.InputDrops <- s.InputDrops + (inputPublish s.Outputs INPUT_ABS 5 ABS_MT_POSITION_Y s.LastY.[i])
    s.Down.[i] <- 0

let elanReport (s: ElanState) (rep: KPtr) =
    let tp = kRd8 rep 3<bytes>
    let mutable off = 4<bytes>
    let mutable n = 0
    let mutable i = 0
    while i < 5 do
        if ((tp >>> (3 + i)) &&& 1) = 1 then
            elanFinger s rep i off
            off <- off + 5<bytes>
            n <- n + 1
        elif s.Down.[i] = 1 then elanLift s i
        i <- i + 1
    s.InputDrops <- s.InputDrops + tpdFrameEnd s.Outputs s.Gesture (tp &&& 1) n
    s.Frames <- s.Frames + 1

let private elanTrackPoint (s: ElanState) rep =
    let struct (buttons, dx, dy) =
        elanStickPacket (kRd8 rep 3<bytes>) (kRd8 rep 4<bytes>) (kRd8 rep 5<bytes>)
                        (kRd8 rep 6<bytes>) (kRd8 rep 7<bytes>) (kRd8 rep 8<bytes>)
    let changed = s.Gesture.StickButtons ^^^ buttons
    let struct (edges, x, y, h, v, click) = stickFrame s.Gesture buttons dx dy
    let raw = s.Outputs.Monitor
    if raw <> inputNoSend then
        for i = 0 to 2 do
            if changed &&& (1 <<< i) <> 0 then inputSend raw INPUT_BTN 7 i ((buttons >>> i) &&& 1)
        if dx <> 0 then inputSend raw INPUT_REL 7 0 dx
        if dy <> 0 then inputSend raw INPUT_REL 7 1 dy
        inputSend raw INPUT_SYN 7 0 0
    let tx = s.Outputs.Desktop
    if tx <> inputNoSend && (edges <> 0 || x <> 0 || y <> 0 || h <> 0 || v <> 0 || click) then
        // Reserve space for button releases even with a slow consumer.
        let room = endpointSendRoom tx
        let full = room < 40
        if full then s.InputDrops <- s.InputDrops + 1
        for i = 0 to 1 do
            let down = (buttons >>> i) &&& 1
            if edges &&& (1 <<< i) <> 0 && (not full || down = 0) then inputSend tx INPUT_BTN 7 i down
        if not full then
            if x <> 0 then inputSend tx INPUT_REL 7 0 x
            if y <> 0 then inputSend tx INPUT_REL 7 1 y
            if h <> 0 then inputSend tx INPUT_REL 7 6 h
            if v <> 0 then inputSend tx INPUT_REL 7 8 v
            if click then
                inputSend tx INPUT_BTN 7 2 1
                inputSend tx INPUT_SYN 7 0 0
                inputSend tx INPUT_BTN 7 2 0
        if not full || edges &&& (~~~buttons) <> 0 then inputSend tx INPUT_SYN 7 0 0

// one report: 1 = got one, 0 = nothing pending, -1 = I2C error
let elanReadReport (s: ElanState) =
    let ctl = s.Device.Controller
    if i2cXfer ctl s.Device.Config.Address 0<bytes> 34<bytes> <> 0 then
        s.Errors <- s.Errors + 1
        padDiscontinuity s.Gesture
        -1
    else
        let rep = ctl.ReadBuffer
        let len = kRd16 rep 0<bytes>
        let id = kRd8 rep 2<bytes>
        if id = 0x5D && len = 34 then
            elanReport s rep
            1
        elif (id = 0x5E || id = 0x5F) && len >= 9 && len <= 34 then
            elanTrackPoint s rep
            s.Frames <- s.Frames + 1
            1
        elif len = 0 && id = 0 then
            s.Empty <- s.Empty + 1
            0
        else
            s.OtherReports <- s.OtherReports + 1
            1

let elanDrain (s: ElanState) =
    let before = s.Frames
    let mutable more = 1
    let mutable g = 0
    while more = 1 && g < 16 do
        inputBackoff s.Outputs
        more <- elanReadReport s
        g <- g + 1
    tpdIrqDone s.Device
    s.Frames <> before

let elanStatus (s: ElanState) =
    putS "[ELAN] status: frames="
    putd s.Frames
    putS " irqs="
    putd s.Device.IrqCount
    putS " empty="
    putd s.Empty
    putS " other-reports="
    putd s.OtherReports
    putS " errors="
    putd s.Errors
    putS " i2c xfers="
    putd s.Device.Controller.Transfers
    putS " aborts="
    putd s.Device.Controller.Aborts
    putS " timeouts="
    putd s.Device.Controller.Timeouts
    putS " dropped="
    putd s.InputDrops
    nl ()
