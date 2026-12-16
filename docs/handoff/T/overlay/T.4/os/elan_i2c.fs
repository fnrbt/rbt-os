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
// int32-clean (os/addr.fs): reports are read from lpss_i2c.fs's i2cRBufK (KPtr).
// ============================================================================

let mutable elanProduct = 0
let mutable elanPattern = 0
let mutable elanFw = 0
let mutable elanIc = 0
let mutable elanSm = 0
let mutable elanIap = 0
let mutable elanClickpad = 0
let mutable elanMaxX = 0
let mutable elanMaxY = 0
let mutable elanRes = 0
let mutable elanXTr = 0
let mutable elanYTr = 0
let mutable elanVendor = 0
let mutable elanDev = 0
let mutable elanFrames = 0
let mutable elanEmpty = 0
let mutable elanOther = 0
let mutable elanErrors = 0
[<PerProc>]
let elanDown : int[] = Array.zeroCreate 5
[<PerProc>]
let elanLastX : int[] = Array.zeroCreate 5
[<PerProc>]
let elanLastY : int[] = Array.zeroCreate 5

// register write: [reg lo, reg hi, val lo, val hi]
let elanW (reg: int) (v: int) =
    i2cWBuf.[0] <- reg &&& 0xFF
    i2cWBuf.[1] <- (reg >>> 8) &&& 0xFF
    i2cWBuf.[2] <- v &&& 0xFF
    i2cWBuf.[3] <- (v >>> 8) &&& 0xFF
    let r = i2cXfer tpdAddr 4 0
    if r <> 0 then elanErrors <- elanErrors + 1
    r

// register read (2 bytes into i2cRBuf); 0 = ok
let elanR (reg: int) =
    let r = hidRegRead reg 2
    if r <> 0 then elanErrors <- elanErrors + 1
    r

let elanB0 () = kRd8 i2cRBufK 0
let elanB1 () = kRd8 i2cRBufK 1

// reset, the 00 00 acknowledgement (with its interrupt), the descriptors
let elanReset () =
    tpdUnmask ()
    let r = elanW 0x0005 0x0100
    let w = tpdWaitIrq 300
    let a = i2cXfer tpdAddr 0 2
    let ack = if a = 0 && kRd16 i2cRBufK 0 = 0 then 1 else 0
    tpdIrqDone ()
    putS "[ELAN] reset: cmd="
    putd r
    putS " irq="
    putd w
    putS " ack="
    if ack = 1 then putS "ok" else putS "MISSING"
    nl ()
    ack

let elanDescriptors () =
    let d = hidRegRead 0x0001 30
    let ok = if d = 0 && kRd16 i2cRBufK 0 = 30 then 1 else 0
    if ok = 1 then elanVendor <- kRd16 i2cRBufK 20
    let rdl = if ok = 1 then kRd16 i2cRBufK 4 else 0
    let r = hidRegRead 0x0002 158
    putS "[ELAN] descriptors: device="
    if ok = 1 then putS "ok" else putS "BAD"
    putS " vendor="
    putx16 elanVendor
    putS " report-desc="
    putd rdl
    if r = 0 then putS " read" else putS " FAILED"
    nl ()
    if ok = 1 && r = 0 then 1 else 0

let elanQueryIds () =
    if elanR 0x0101 = 0 then elanProduct <- kRd16 i2cRBufK 0
    if elanR 0x0100 = 0 then elanPattern <- (if kRd16 i2cRBufK 0 = 0xFFFF then 0 else elanB1 ())
    if elanR 0x0102 = 0 then elanFw <- elanB0 ()
    if elanR 0x0103 = 0 then elanIc <- (elanB0 () <<< 8) ||| elanB1 ()
    if elanR 0x0104 = 0 then
        elanSm <- elanB1 ()
        elanClickpad <- (elanB0 () >>> 4) &&& 1
    if elanR 0x0110 = 0 then elanIap <- elanB1 ()

let elanQueryGeometry () =
    if elanR 0x0106 = 0 then elanMaxX <- kRd16 i2cRBufK 0 &&& 0x0FFF
    if elanR 0x0107 = 0 then elanMaxY <- kRd16 i2cRBufK 0 &&& 0x0FFF
    if elanR 0x0105 = 0 then
        elanXTr <- elanB0 ()
        elanYTr <- elanB1 ()
    if elanR 0x0108 = 0 then
        let v = elanB0 ()
        let sv = if v >= 128 then v - 256 else v
        let dpi = if elanPattern <= 1 then sv * 10 + 790 else (sv + 3) * 100
        elanRes <- dpi * 10 / 254

let elanPrintIds () =
    putS "[ELAN] Module ID: 0x"
    putx16 elanProduct
    putS " Firmware: 0x"
    putx16 elanFw
    putS " Sample: 0x"
    putx16 elanSm
    putS " IAP: 0x"
    putx16 elanIap
    putS " ic-type=0x"
    putx16 elanIc
    putS " pattern="
    putd elanPattern
    putS " clickpad="
    putd elanClickpad
    nl ()
    putS "[ELAN] geometry: x-max="
    putd elanMaxX
    putS " y-max="
    putd elanMaxY
    putS " traces="
    putd elanXTr
    putc 120
    putd elanYTr
    putS " res="
    putd elanRes
    nl ()

// 1 = up and in absolute mode
let elanInit () =
    tpdIrqSetup ()
    if elanReset () = 0 then 0
    elif elanDescriptors () = 0 then 0
    else
        elanQueryIds ()
        elanQueryGeometry ()
        elanPrintIds ()
        let m = elanW 0x0300 0x0001
        let w = elanW 0x0005 0x0800
        elanDev <- inputDevRegister 1 elanMaxX elanMaxY elanRes elanRes 5
        putS "[ELAN] absolute mode="
        putd m
        putS " wake="
        putd w
        putS "; touchpad registered as input device "
        putd elanDev
        putS " max-contacts=5"
        nl ()
        if m = 0 && w = 0 && elanMaxX > 0 && elanMaxY > 0 then 1 else 0

let elanFinger (rep: KPtr) (i: int) (off: int) =
    let b0 = kRd8 rep off
    let x = ((b0 &&& 0xF0) <<< 4) ||| kRd8 rep (off + 1)
    let y = elanMaxY - (((b0 &&& 0x0F) <<< 8) ||| kRd8 rep (off + 2))
    inputPost INPUT_ABS elanDev ABS_MT_SLOT i
    inputPost INPUT_ABS elanDev ABS_MT_TRACKING_ID i
    inputPost INPUT_ABS elanDev ABS_MT_POSITION_X x
    inputPost INPUT_ABS elanDev ABS_MT_POSITION_Y y
    inputPost INPUT_ABS elanDev ABS_MT_TOOL_TYPE MT_TOOL_FINGER
    elanDown.[i] <- 1
    elanLastX.[i] <- x
    elanLastY.[i] <- y

let elanLift (i: int) =
    inputPost INPUT_ABS elanDev ABS_MT_SLOT i
    inputPost INPUT_ABS elanDev ABS_MT_TRACKING_ID (-1)
    inputPost INPUT_ABS elanDev ABS_MT_POSITION_X elanLastX.[i]
    inputPost INPUT_ABS elanDev ABS_MT_POSITION_Y elanLastY.[i]
    elanDown.[i] <- 0

let elanReport (rep: KPtr) =
    let tp = kRd8 rep 3
    let mutable off = 4
    let mutable n = 0
    let mutable i = 0
    while i < 5 do
        if ((tp >>> (3 + i)) &&& 1) = 1 then
            elanFinger rep i off
            off <- off + 5
            n <- n + 1
        elif elanDown.[i] = 1 then elanLift i
        i <- i + 1
    inputPost INPUT_BTN elanDev 0 (tp &&& 1)
    inputPost INPUT_SYN elanDev 0 n
    elanFrames <- elanFrames + 1

// one report: 1 = got one, 0 = nothing pending, -1 = I2C error
let elanReadReport () =
    let r = i2cXfer tpdAddr 0 34
    if r <> 0 then
        elanErrors <- elanErrors + 1
        -1
    elif kRd8 i2cRBufK 2 = 0x5D && kRd8 i2cRBufK 0 = 34 then
        elanReport i2cRBufK
        1
    elif kRd16 i2cRBufK 0 = 0 && kRd8 i2cRBufK 2 = 0 then
        elanEmpty <- elanEmpty + 1
        0
    else
        elanOther <- elanOther + 1
        1

let elanDrain () =
    let mutable more = 1
    let mutable g = 0
    while more = 1 && g < 16 do
        inputBackoff ()
        more <- elanReadReport ()
        g <- g + 1
    tpdIrqDone ()

let elanStatus () =
    putS "[ELAN] status: frames="
    putd elanFrames
    putS " irqs="
    putd tpdIrqCount
    putS " empty="
    putd elanEmpty
    putS " other-reports="
    putd elanOther
    putS " errors="
    putd elanErrors
    putS " i2c xfers="
    putd i2cXfers
    putS " aborts="
    putd i2cAborts
    putS " timeouts="
    putd i2cTimeouts
    putS " dropped="
    putd (inputDroppedAll ())
    nl ()
