module Actor

open Rtw88Wire

// On-demand Pure-PIC v4 driver actor for Realtek RTL8822BE Wi-Fi (10ec:b822).
// Compiles alongside drivers/network/rtw88.fs with zero kernel prelude and
// zero ambient hardware access; validates chip identity, DMA ring budgets,
// channel/bandwidth transitions, firmware headers/checksums, MAC addresses,
// security CAM slots, and TX/RX descriptor metadata over Rtw88Wire.
let create () =
    let mutable identified = false
    let mutable csumAcc = 0
    let mutable csumWords = 0
    let rxScratch = Array.zeroCreate<byte> 24
    fun word ->
        let op = operation word
        let v = body word
        let mutable reply = 0L
        if op = opIdentify then
            let vid = int (v &&& 0xFFFFL)
            let did = int ((v >>> 16) &&& 0xFFFFL)
            if vid = vendorRealtek && did = deviceRtl8822be then
                identified <- true
                reply <- int64 Rtw88.TXQ_COUNT ||| (1L <<< 8)
        elif op = opPlanRings && identified then
            let pages = int (v &&& 0xFFFFL)
            let txQueues = int ((v >>> 16) &&& 0xFFL)
            let txSlots = int ((v >>> 24) &&& 0xFFL)
            let rxSlots = int ((v >>> 32) &&& 0xFFFFL)
            if pages >= 96 && txQueues = Rtw88.TXQ_COUNT && txSlots >= 1 && txSlots <= 32 && rxSlots >= 16 && rxSlots <= 128 then
                reply <- 1L
        elif op = opCheckChannel && identified then
            let ch = int (v &&& 0xFFL)
            let bw = int ((v >>> 8) &&& 0xFFL)
            let sc = int ((v >>> 16) &&& 0xFFL)
            let bwOk = bw = Rtw88.BW_20M || bw = Rtw88.BW_40M || bw = Rtw88.BW_80M
            let scOk = sc >= 0 && sc <= Rtw88.SC_40_LOWER
            if Rtw88.isValidChannel ch && bwOk && scOk then
                let band = if ch <= 14 then 0L else 1L
                reply <- 1L ||| (band <<< 8) ||| (int64 ch <<< 16)
        elif op = opCheckFwHeader && identified then
            let sig16 = int (v &&& 0xFFFFL)
            let fwLen = int ((v >>> 32) &&& 0xFFFFFFL)
            // RTL8822B firmware signature 0x8822 (or 0x8821/0x8820 family), 64..512 KiB
            if (sig16 &&& 0xFFF0) = 0x8820 && fwLen >= 64 && fwLen <= 524288 && (fwLen &&& 3) = 0 then
                reply <- 1L
        elif op = opFwChecksumBegin && identified then
            csumAcc <- 0
            csumWords <- 0
            reply <- 1L
        elif op = opFwChecksumWord && identified then
            let w0 = int (v &&& 0xFFFFL)
            let w1 = int ((v >>> 16) &&& 0xFFFFL)
            let count = int ((v >>> 32) &&& 0xFFL)
            if count = 1 then
                csumAcc <- csumAcc ^^^ w0
                csumWords <- csumWords + 1
                reply <- 1L
            elif count = 2 then
                csumAcc <- csumAcc ^^^ w0 ^^^ w1
                csumWords <- csumWords + 2
                reply <- 1L
        elif op = opFwChecksumFinish && identified then
            if csumWords > 0 && (csumAcc &&& 0xFFFF) = 0 then
                reply <- 1L
        elif op = opCheckMac && identified then
            let b0 = int (v &&& 0xFFL)
            let allZero = (v &&& 0xFFFFFFFFFFFFL) = 0L
            let allOnes = (v &&& 0xFFFFFFFFFFFFL) = 0xFFFFFFFFFFFFL
            let multicast = (b0 &&& 1) <> 0
            if not allZero && not allOnes && not multicast then
                reply <- 1L
        elif op = opCheckSecKey && identified then
            let camIdx = int (v &&& 0xFFL)
            let keyIdx = int ((v >>> 8) &&& 0xFFL)
            let keyLen = int ((v >>> 16) &&& 0xFFL)
            let isDel = ((v >>> 24) &&& 1L) <> 0L
            if camIdx >= 0 && camIdx < 32 && keyIdx >= 0 && keyIdx < 4 && (isDel || keyLen = 16) then
                reply <- 1L
        elif op = opCheckTxFrame && identified then
            let q = int (v &&& 0xFFL)
            let flen = int ((v >>> 16) &&& 0xFFFFL)
            let secType = int ((v >>> 32) &&& 0xFFL)
            if q >= 0 && q < Rtw88.TXQ_COUNT && flen >= 24 && flen <= 2000 && (secType = 0 || secType = 3) then
                reply <- 1L
        elif op = opCheckRxDesc && identified then
            let dw0 = uint32 (v &&& 0xFFFFFFFFL)
            let isC2h = ((v >>> 32) &&& 1L) <> 0L
            rxScratch.[0] <- byte (dw0 &&& 0xFFu)
            rxScratch.[1] <- byte ((dw0 >>> 8) &&& 0xFFu)
            rxScratch.[2] <- byte ((dw0 >>> 16) &&& 0xFFu)
            rxScratch.[3] <- byte ((dw0 >>> 24) &&& 0xFFu)
            rxScratch.[11] <- if isC2h then 0x10uy else 0uy
            let meta = Rtw88.parseRxDesc rxScratch None
            let hdrOff = 24 + meta.DrvInfoLen + meta.ShiftBytes
            reply <- rxReply meta.PayloadLen hdrOff meta.CrcErr meta.IcvErr meta.IsC2h
        message op reply
