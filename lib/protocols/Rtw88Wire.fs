module Rtw88Wire

// Wire contract between the kernel RTL8822BE host adapter (drivers/network/rtw88_os.fs)
// and the on-demand Pure-PIC v4 driver module (drivers/network/Rtw88Actor.fs + rtw88.fs).
// High byte carries the operation and is echoed in replies; zero never succeeds.
let message op (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00ffffffffffffffL)
let operation (word: int64) = int (word >>> 56) &&& 255
let body (word: int64) = word &&& 0x00ffffffffffffffL

let opIdentify = 1
let opPlanRings = 2
let opCheckChannel = 3
let opCheckFwHeader = 4
let opFwChecksumBegin = 5
let opFwChecksumWord = 6
let opFwChecksumFinish = 7
let opCheckMac = 8
let opCheckSecKey = 9
let opCheckTxFrame = 10
let opCheckRxDesc = 11

let vendorRealtek = 0x10EC
let deviceRtl8822be = 0xB822

let pciIdPayload (vid: int) (did: int) =
    (int64 (vid &&& 0xFFFF)) ||| (int64 (did &&& 0xFFFF) <<< 16)

let ringBudgetPayload (poolPages: int) (txQueues: int) (txSlots: int) (rxSlots: int) =
    int64 (poolPages &&& 0xFFFF)
    ||| (int64 (txQueues &&& 0xFF) <<< 16)
    ||| (int64 (txSlots &&& 0xFF) <<< 24)
    ||| (int64 (rxSlots &&& 0xFFFF) <<< 32)

let channelPayload (channel: int) (bw: int) (subChan: int) =
    int64 (channel &&& 0xFF)
    ||| (int64 (bw &&& 0xFF) <<< 8)
    ||| (int64 (subChan &&& 0xFF) <<< 16)

let fwHeaderPayload (sig16: int) (version: int) (subver: int) (totalBytes: int) =
    int64 (sig16 &&& 0xFFFF)
    ||| (int64 (version &&& 0xFF) <<< 16)
    ||| (int64 (subver &&& 0xFF) <<< 24)
    ||| (int64 (totalBytes &&& 0xFFFFFF) <<< 32)

let macPayload (macLo: int) (macHi: int) =
    (int64 macLo &&& 0xFFFFFFFFL) ||| ((int64 macHi &&& 0xFFFFL) <<< 32)

let secKeyPayload (camIdx: int) (keyIdx: int) (keyLen: int) (isDelete: bool) =
    int64 (camIdx &&& 0xFF)
    ||| (int64 (keyIdx &&& 0xFF) <<< 8)
    ||| (int64 (keyLen &&& 0xFF) <<< 16)
    ||| (if isDelete then 1L <<< 24 else 0L)

let txFramePayload (queue: int) (qsel: int) (frameLen: int) (secType: int) =
    int64 (queue &&& 0xFF)
    ||| (int64 (qsel &&& 0xFF) <<< 8)
    ||| (int64 (frameLen &&& 0xFFFF) <<< 16)
    ||| (int64 (secType &&& 0xFF) <<< 32)

let rxDescPayload (dw0: int) (isC2hBit: bool) =
    (int64 dw0 &&& 0xFFFFFFFFL) ||| (if isC2hBit then 1L <<< 32 else 0L)

// Decoded RX descriptor reply fields:
// bits 0..13: payloadLen, bit 16: crcErr, bit 17: icvErr, bit 18: isC2h, bits 24..31: hdrOffset
let rxReply (payloadLen: int) (hdrOff: int) (crcErr: bool) (icvErr: bool) (isC2h: bool) =
    int64 (payloadLen &&& 0x3FFF)
    ||| (if crcErr then 1L <<< 16 else 0L)
    ||| (if icvErr then 1L <<< 17 else 0L)
    ||| (if isC2h then 1L <<< 18 else 0L)
    ||| (int64 (hdrOff &&& 0xFF) <<< 24)

let rxReplyLen (v: int64) = int (v &&& 0x3FFFL)
let rxReplyHdrOff (v: int64) = int ((v >>> 24) &&& 0xFFL)
let rxReplyBad (v: int64) = ((v >>> 16) &&& 7L) <> 0L
