module UsbDescWire

// Scalar-word wire protocol for separately compiled UsbDescActor (#16).
// Untrusted USB configuration/interface/endpoint/HID/Gamepad/CDC-NCM/UAC/UVC
// descriptor bytes are streamed into the isolated actor heap 6 bytes per call.
// The actor validates descriptor lengths, nesting, and bounds, and returns a
// canonical classified function plan with zero ambient kernel access.

let opReset = 1L
let opPush6 = 2L
let opFinish = 3L
let opGetFunc = 4L
let opGetEp = 5L
let opResetHid = 6L
let opPushHid6 = 7L
let opFinishHid = 8L

// Canonical USB function classes returned by UsbDescActor.
let fnUnknown = 0
let fnHidKeyboard = 1
let fnHidMouse = 2
let fnHidTablet = 3
let fnHidTouch = 4
let fnGamepad = 5
let fnAudioUac = 6
let fnVideoUvc = 7
let fnNetCdcNcm = 8
let fnNetR8152 = 9
let fnMassStorage = 10
let fnBluetoothHci = 11
let fnHub = 12

// Reply status flags.
let statusOk = 1L
let statusMalformed = 2L

let packReset (totalLen: int) (vid: int) (pid: int) : int64 =
    opReset
    ||| ((int64 (totalLen &&& 0xFFFF)) <<< 8)
    ||| ((int64 (vid &&& 0xFFFF)) <<< 24)
    ||| ((int64 (pid &&& 0xFFFF)) <<< 40)

let packPush6 (count: int) (b0: int) (b1: int) (b2: int) (b3: int) (b4: int) (b5: int) : int64 =
    opPush6
    ||| ((int64 (count &&& 7)) <<< 8)
    ||| ((int64 (b0 &&& 0xFF)) <<< 16)
    ||| ((int64 (b1 &&& 0xFF)) <<< 24)
    ||| ((int64 (b2 &&& 0xFF)) <<< 32)
    ||| ((int64 (b3 &&& 0xFF)) <<< 40)
    ||| ((int64 (b4 &&& 0xFF)) <<< 48)
    ||| ((int64 (b5 &&& 0xFF)) <<< 56)

let packPushHid6 (count: int) (b0: int) (b1: int) (b2: int) (b3: int) (b4: int) (b5: int) : int64 =
    opPushHid6
    ||| ((int64 (count &&& 7)) <<< 8)
    ||| ((int64 (b0 &&& 0xFF)) <<< 16)
    ||| ((int64 (b1 &&& 0xFF)) <<< 24)
    ||| ((int64 (b2 &&& 0xFF)) <<< 32)
    ||| ((int64 (b3 &&& 0xFF)) <<< 40)
    ||| ((int64 (b4 &&& 0xFF)) <<< 48)
    ||| ((int64 (b5 &&& 0xFF)) <<< 56)

let packGetFunc (index: int) : int64 =
    opGetFunc ||| ((int64 (index &&& 0xFF)) <<< 8)

let packGetEp (funcIdx: int) (epIdx: int) : int64 =
    opGetEp
    ||| ((int64 (funcIdx &&& 0xFF)) <<< 8)
    ||| ((int64 (epIdx &&& 0xFF)) <<< 16)

// Finish reply: [0..1]=status, [8..15]=configValue, [16..23]=funcCount, [24..31]=totalEps
let finishStatus (w: int64) : int = int (w &&& 0xFFL)
let finishConfigValue (w: int64) : int = int ((w >>> 8) &&& 0xFFL)
let finishFuncCount (w: int64) : int = int ((w >>> 16) &&& 0xFFL)
let finishEpCount (w: int64) : int = int ((w >>> 24) &&& 0xFFL)

// Function word: [0..7]=kind, [8..15]=ifaceNum, [16..23]=altSetting,
//                [24..31]=usbClass, [32..39]=usbSubClass, [40..47]=usbProto, [48..55]=epCount
let packFuncWord kind ifaceNum alt usbClass usbSub usbProto epCount : int64 =
    int64 (kind &&& 0xFF)
    ||| ((int64 (ifaceNum &&& 0xFF)) <<< 8)
    ||| ((int64 (alt &&& 0xFF)) <<< 16)
    ||| ((int64 (usbClass &&& 0xFF)) <<< 24)
    ||| ((int64 (usbSub &&& 0xFF)) <<< 32)
    ||| ((int64 (usbProto &&& 0xFF)) <<< 40)
    ||| ((int64 (epCount &&& 0xFF)) <<< 48)

let funcKind (w: int64) : int = int (w &&& 0xFFL)
let funcIface (w: int64) : int = int ((w >>> 8) &&& 0xFFL)
let funcAlt (w: int64) : int = int ((w >>> 16) &&& 0xFFL)
let funcClass (w: int64) : int = int ((w >>> 24) &&& 0xFFL)
let funcSubClass (w: int64) : int = int ((w >>> 32) &&& 0xFFL)
let funcProto (w: int64) : int = int ((w >>> 40) &&& 0xFFL)
let funcEpCount (w: int64) : int = int ((w >>> 48) &&& 0xFFL)

// Endpoint word: [0..7]=epAddr, [8..15]=epAttr, [16..31]=maxPacket, [32..39]=interval, [40..47]=dci
let packEpWord epAddr epAttr maxPacket interval dci : int64 =
    int64 (epAddr &&& 0xFF)
    ||| ((int64 (epAttr &&& 0xFF)) <<< 8)
    ||| ((int64 (maxPacket &&& 0xFFFF)) <<< 16)
    ||| ((int64 (interval &&& 0xFF)) <<< 32)
    ||| ((int64 (dci &&& 0xFF)) <<< 40)

let epAddr (w: int64) : int = int (w &&& 0xFFL)
let epAttr (w: int64) : int = int ((w >>> 8) &&& 0xFFL)
let epMaxPacket (w: int64) : int = int ((w >>> 16) &&& 0xFFFFL)
let epInterval (w: int64) : int = int ((w >>> 32) &&& 0xFFL)
let epDci (w: int64) : int = int ((w >>> 40) &&& 0xFFL)

// HID report descriptor classification reply: [0..7]=status, [8..15]=kind (fnHidTablet/fnHidTouch/fnGamepad/fnHidMouse/fnHidKeyboard)
let hidKind (w: int64) : int = int ((w >>> 8) &&& 0xFFL)
