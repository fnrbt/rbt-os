module UsbNicWire

// Wire contract between the kernel xHCI host (drivers/usb/xhci.fs) and the
// on-demand Pure-PIC v4 USB NIC driver module (drivers/network/UsbNicActor.fs
// + usb_r8152.fs + usb_cdc_ncm.fs).
// High byte carries the operation and is echoed in replies; zero never succeeds.
let message op (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00ffffffffffffffL)
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL

let opClassify = 1
let opIdentifyR8152 = 2
let opDecodePhy = 3
let opCheckMac = 4
let opNcmDescBegin = 5
let opNcmDescWord = 6
let opNcmDescFinish = 7

let kindNone = 0
let kindR8152 = 1
let kindCdcNcm = 2

let vendorRealtek = 0x0BDA
let pidRtl8152 = 0x8152
let pidRtl8153 = 0x8153
let pidRtl8156 = 0x8156

let cdcCommClass = 0x02
let cdcSubclassNcm = 0x0D
let cdcProtoNcm = 0x00

let classifyPayload (vid: int) (pid: int) (cls: int) (sub: int) (proto: int) =
    int64 (vid &&& 0xFFFF)
    ||| (int64 (pid &&& 0xFFFF) <<< 16)
    ||| (int64 (cls &&& 0xFF) <<< 32)
    ||| (int64 (sub &&& 0xFF) <<< 40)
    ||| (int64 (proto &&& 0xFF) <<< 48)

let macPayload (macLo: int) (macHi: int) =
    (int64 macLo &&& 0xFFFFFFFFL) ||| ((int64 macHi &&& 0xFFFFL) <<< 32)

// Identify R8152 reply: bits 0..7 family (1=8152B, 2=8153, 3=8156), bits 8..23 maxMtu, bits 24..31 maxRxAgg
let chipReply (family: int) (maxMtu: int) (maxRxAgg: int) =
    int64 (family &&& 0xFF)
    ||| (int64 (maxMtu &&& 0xFFFF) <<< 8)
    ||| (int64 (maxRxAgg &&& 0xFF) <<< 24)

let chipFamily (v: int64) = int (v &&& 0xFFL)
let chipMaxMtu (v: int64) = int ((v >>> 8) &&& 0xFFFFL)
let chipMaxRxAgg (v: int64) = int ((v >>> 24) &&& 0xFFL)

// PHY status reply: bit 0 linkUp, bit 1 fullDuplex, bits 8..23 speedMbps
let phyReply (linkUp: bool) (fullDuplex: bool) (speedMbps: int) =
    (if linkUp then 1L else 0L)
    ||| (if fullDuplex then 2L else 0L)
    ||| (int64 (speedMbps &&& 0xFFFF) <<< 8)

let phyLinkUp (v: int64) = (v &&& 1L) <> 0L
let phyFullDuplex (v: int64) = (v &&& 2L) <> 0L
let phySpeedMbps (v: int64) = int ((v >>> 8) &&& 0xFFFFL)

// CDC-NCM descriptor finish reply: bit 0 ok, bits 8..15 commIf, bits 16..23 dataIf,
// bits 24..31 bulkInEp, bits 32..39 bulkOutEp
let ncmReply (commIf: int) (dataIf: int) (bulkInEp: int) (bulkOutEp: int) =
    1L
    ||| (int64 (commIf &&& 0xFF) <<< 8)
    ||| (int64 (dataIf &&& 0xFF) <<< 16)
    ||| (int64 (bulkInEp &&& 0xFF) <<< 24)
    ||| (int64 (bulkOutEp &&& 0xFF) <<< 32)

let ncmOk (v: int64) = (v &&& 1L) <> 0L
let ncmCommIf (v: int64) = int ((v >>> 8) &&& 0xFFL)
let ncmDataIf (v: int64) = int ((v >>> 16) &&& 0xFFL)
let ncmBulkIn (v: int64) = int ((v >>> 24) &&& 0xFFL)
let ncmBulkOut (v: int64) = int ((v >>> 32) &&& 0xFFL)
