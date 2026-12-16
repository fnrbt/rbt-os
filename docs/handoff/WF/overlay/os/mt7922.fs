[<AutoOpen>]
module Mt7922

// ============================================================================
// MediaTek MT7922 (14c3:0616, AMD RZ616) Wi-Fi 6E driver proc (track WF).
// Programming follows Linux mt7921e / mt76 connac2 (mt7921/pci.c, mt792x_dma.c,
// mt76_connac_mcu.c, mt7921/mcu.c, mt7921/main.c).  One proc owns the device:
// driver-own handshake, WFDMA rings, ROM patch + RAM firmware download over
// the FWDL ring, WM MCU commands (legacy / EXT / CE / UNI), scan, station
// bring-up, 802.3 TX/RX (header translation in hardware) and keys.
// It serves the same wlan hw-ops (os/wifi.fs) and netdev rings as iwl.fs.
// int32-clean (os/addr.fs): BAR = MmioBase, DMA areas = KPtr (identity-mapped, programmed as
// DmaAddr), ring items / buf handles stay int until M6.
// ============================================================================

let mtVector = 0x79                 // TEMP: reserved in bdev pool; port -> hw.fs vectorAlloc (RB8 irqWaitAlloc chain)

// registers (BAR0 offsets)
let mtIntSta = 0xd4200
let mtIntEna = 0xd4204
let mtGloCfg = 0xd4208
let mtRstDtx = 0xd420c
let mtPcieIntEna = 0x10188
let mtLpctl = 0xe0010
let mtConnMisc = 0xe00f0
let mtWfsysRst = 0xf0140
let mtRemapL1 = 0xfe24c
let mtTxRing (n: int) = 0xd4300 + 0x10 * n
let mtRxRing (n: int) = 0xd4500 + 0x10 * n

// rings
let mtTxDataN = 256
let mtFwdlN = 128
let mtMcuN = 64
let mtRx0N = 8
let mtRx4N = 64
let mtRx2N = 256
let mtRxBuf = 2048

// MCU command classes
let mtRom = 0
let mtExt = 1
let mtCe = 2
let mtUni = 3

// ---------------------------------------------------------------- state
let mutable mtBus = 0
let mutable mtDev = 0
let mutable mtFn = 0
let mutable mtBar : MmioBase = mmioOf 0L
let mutable mtFlag : KPtr = kptrNull    // WaitFlag word (+0), ISR stub at +2048
let mutable mtMacLo = 0
let mutable mtMacHi = 0
let mutable mtErrors = 0
let mutable mtIrqs = 0
let mutable mtRunning = 0             // RAM firmware up (events on RX4)
// TX rings: desc base, slot buffers, cidx
let mutable mtTx0 : KPtr = kptrNull
let mutable mtTx0Buf : KPtr = kptrNull  // 128 B per slot (TXD + TXP)
let mutable mtTx0Idx = 0
let mutable mtTxTok : KPtr = kptrNull  // page: buf handle per token (8 B), cookie at +2048
let mutable mtTxFree = 0              // number of tokens in flight
let mutable mtFwdl : KPtr = kptrNull
let mutable mtFwdlIdx = 0
let mutable mtMcu : KPtr = kptrNull
let mutable mtMcuBuf : KPtr = kptrNull  // 4096 B per slot
let mutable mtMcuIdx = 0
let mutable mtSeq = 0
// RX rings: desc base, buffers, next index to consume
let mutable mtRx0 : KPtr = kptrNull
let mutable mtRx0Buf : KPtr = kptrNull
let mutable mtRx0Idx = 0
let mutable mtRx4 : KPtr = kptrNull
let mutable mtRx4Buf : KPtr = kptrNull
let mutable mtRx4Idx = 0
let mutable mtRx2 : KPtr = kptrNull
let mutable mtRx2Buf : KPtr = kptrNull
let mutable mtRx2Idx = 0
// last event
let mutable mtEvt : KPtr = kptrNull  // page: last response (eid, seq, payload)
let mutable mtEvtSeq = -1
let mutable mtEvtEid = 0
let mutable mtEvtLen = 0
let mutable mtScratch : KPtr = kptrNull  // command payload build area (4 KiB)
// wifi state
let mutable mtScanning = 0
let mutable mtScanCookie = 0
let mutable mtScanStatus = 0
let mutable mtRocGranted = 0
let mutable mtRocToken = 0
let mutable mtRfkill = 0
let mutable mtLinkUp = 0
let mutable mtPort = 0
let mutable mtPtk = 0
let mutable mtBssidLo = 0
let mutable mtBssidHi = 0
let mutable mtChan = 0
let mutable mtBand = 0
let mutable mtBi = 100
let mutable mtDtim = 1
let mutable mtTxSeq = 0
let mutable mtRxPkts = 0
let mutable mtRxDrop = 0
let mutable mtRxData = 0
let mutable mtTxOk = 0
let mutable mtTxFail = 0
let mutable mtTxDrop = 0
let mutable mtSeenTab : KPtr = kptrNull
let mutable mtSeenN = 0
// rings to wlan / netdev
let mutable mtCmdRing = 0
let mutable mtEvtRing = 0
let mutable mtNdTx = 0
let mutable mtNdRx = 0
let mutable mtNdCtl = 0
let mutable mtNdEvt = 0

let mtTag () = putS "[MT7922] "
let mtFail (what: string) =
    mtErrors <- mtErrors + 1
    mtTag ()
    putS "ERROR: "
    putS what
    nl ()

let mtApWcid = 1
let mtBcWcid = 19

// ---------------------------------------------------------------- MMIO
let mtR (off: int) = mmioRd32 mtBar off
let mtW (off: int) (v: int) = mmioWr32 mtBar off v
// chip address through the L1 remap window
let mtRChip (a: int) =
    mtW mtRemapL1 ((a >>> 16) &&& 0xFFFF)
    mtR (0x40000 + (a &&& 0xFFFF))
let mtWChip (a: int) (v: int) =
    mtW mtRemapL1 ((a >>> 16) &&& 0xFFFF)
    mtW (0x40000 + (a &&& 0xFFFF)) v

let mtPoll (off: int) (mask: int) (want: int) (us: int) =
    let mutable t = 0
    while (mtR off &&& mask) <> want && t < us do
        if us > 20000 then
            wfSleepMs 1
            t <- t + 1000
        else
            delayUs 50
            t <- t + 50
    if (mtR off &&& mask) = want then 1 else 0

let mtPollChip (a: int) (mask: int) (want: int) (us: int) =
    let mutable t = 0
    while (mtRChip a &&& mask) <> want && t < us do
        delayUs 50
        t <- t + 50
    if (mtRChip a &&& mask) = want then 1 else 0


// ---------------------------------------------------------------- PCI
let mtFind () =
    let lastBus = if pciEcamBase <> 0 && pciEcamBusEnd > 0 then pciEcamBusEnd else 0
    let mutable found = 0
    let mutable bus = 0
    while bus <= lastBus && found = 0 do
        let mutable dev = 0
        while dev < 32 && found = 0 do
            let mutable fn = 0
            while fn < 8 && found = 0 do
                let vd = pciRead32 bus dev fn 0
                if (vd &&& 0xFFFF) = 0x14c3 && ((vd >>> 16) &&& 0xFFFF) = 0x0616 then
                    mtBus <- bus
                    mtDev <- dev
                    mtFn <- fn
                    found <- 1
                fn <- fn + 1
            dev <- dev + 1
        bus <- bus + 1
    found

let mtBarBase () : int64 = wfBar64 (pciRead32 mtBus mtDev mtFn 0x10) (pciRead32 mtBus mtDev mtFn 0x14)

let mtSetupIrq () =
    let page = wfDmaK 4096
    mtFlag <- page
    if page <> kptrNull then
        iwlWriteStub (kAdd page 2048) page
        idtSetEntry mtVector (kRaw (kAdd page 2048))
        let cap = pciFindCap mtBus mtDev mtFn 0x05
        if cap <> 0 then
            let ctl = pciRead16 mtBus mtDev mtFn (cap + 2)
            pciWrite32 mtBus mtDev mtFn (cap + 4) (0xFEE <<< 20)
            if ctl &&& 0x80 <> 0 then
                pciWrite32 mtBus mtDev mtFn (cap + 8) 0
                pciWrite16 mtBus mtDev mtFn (cap + 12) mtVector
            else pciWrite16 mtBus mtDev mtFn (cap + 8) mtVector
            pciWrite16 mtBus mtDev mtFn (cap + 2) ((ctl &&& ~~~0x70) ||| 1)
            pciWrite16 mtBus mtDev mtFn 0x04 (pciRead16 mtBus mtDev mtFn 0x04 ||| 0x400)

// ---------------------------------------------------------------- power / reset
let mtFwOwn () =
    mtW mtLpctl 1
    mtPoll mtLpctl 4 4 50000

let mtDrvOwn () =
    mtW mtLpctl 2
    mtPoll mtLpctl 4 0 50000

let mtWfsysReset () =
    let v = mtR mtWfsysRst
    mtW mtWfsysRst (v &&& ~~~1)
    wfSleepMs 50
    mtW mtWfsysRst (v ||| 1)
    mtPoll mtWfsysRst 0x10 0x10 500000

// ---------------------------------------------------------------- WFDMA
let mtDescSet (d: KPtr) (buf: DmaAddr) (ctrl: int) =
    kWr32 d 0 (dmaLo32 buf)
    kWr32 d 4 ctrl
    kWr32 d 8 0
    kWr32 d 12 (dmaHi32 buf &&& 0xF)

let mtRingProg (reg: int) (rb: KPtr) (n: int) (cidx: int) =
    mtW reg (dmaLo32 (dmaOfKva rb))
    mtW (reg + 4) n
    mtW (reg + 8) cidx

// RX ring: every slot armed with its own buffer; CIDX = n - 1
let mtRxRingInit (ring: int) (n: int) (b: KPtr) : KPtr =
    let d = wfDmaK (n * 16)
    let mutable i = 0
    while i < n do
        mtDescSet (kAdd d (i * 16)) (dmaOfKva (kAdd b (i * mtRxBuf))) (mtRxBuf <<< 16)
        i <- i + 1
    mtRingProg (mtRxRing ring) d n (n - 1)
    d

let mtDmaInit () =
    mtW mtGloCfg (mtR mtGloCfg &&& ~~~5)
    mtTx0 <- wfDmaK (mtTxDataN * 16)
    mtTx0Buf <- wfDmaK (mtTxDataN * 128)
    mtTxTok <- wfDmaK 4096
    mtFwdl <- wfDmaK (mtFwdlN * 16)
    mtMcu <- wfDmaK (mtMcuN * 16)
    mtMcuBuf <- wfDmaK (mtMcuN * 4096)
    mtEvt <- wfDmaK 4096
    mtScratch <- wfDmaK 4096
    mtRingProg (mtTxRing 0) mtTx0 mtTxDataN 0
    mtRingProg (mtTxRing 17) mtMcu mtMcuN 0
    mtRingProg (mtTxRing 16) mtFwdl mtFwdlN 0
    mtRx0Buf <- wfDmaK (mtRx0N * mtRxBuf)
    mtRx0 <- mtRxRingInit 0 mtRx0N mtRx0Buf
    mtRx4Buf <- wfDmaK (mtRx4N * mtRxBuf)
    mtRx4 <- mtRxRingInit 4 mtRx4N mtRx4Buf
    mtRx2Buf <- wfDmaK (mtRx2N * mtRxBuf)
    mtRx2 <- mtRxRingInit 2 mtRx2N mtRx2Buf
    mtW mtRstDtx -1
    // TX_WB_DDONE | OMIT_TX_INFO etc. as Linux, then TX/RX DMA enable
    let cfg = (1 <<< 6) ||| (3 <<< 4) ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 13) ||| (1 <<< 15) ||| (1 <<< 21) ||| (1 <<< 28) ||| (1 <<< 30)
    mtW mtGloCfg cfg
    mtW mtGloCfg (cfg ||| 5)
    mtW mtIntSta -1
    mtW mtIntEna (1 ||| 4 ||| (1 <<< 22) ||| (1 <<< 4) ||| (1 <<< 26) ||| (1 <<< 27))

// Queue one packet (single segment) on a TX ring; returns the slot used
let mtTxPut (ring: int) (rb: KPtr) (n: int) (idx: int) (buf: DmaAddr) (len: int) =
    mtDescSet (kAdd rb (idx * 16)) buf ((len <<< 16) ||| (1 <<< 30))
    let nx = (idx + 1) % n
    mtW (mtTxRing ring + 8) nx
    nx

// ---------------------------------------------------------------- MCU commands
let mtNextSeq () =
    mtSeq <- (mtSeq % 15) + 1
    mtSeq

// Send a command whose payload (len bytes) is in mtScratch.  Returns the seq.
let mtMcuSend (cls: int) (cid: int) (setq: int) (len: int) =
    let slot = mtMcuIdx
    let b = kAdd mtMcuBuf (slot * 4096)
    let hl = if cls = mtUni then 48 else 64
    let total = hl + len
    kZero b hl
    let seq = mtNextSeq ()
    kWr32 b 0 (total ||| (2 <<< 23) ||| (0x20 <<< 25))
    kWr32 b 4 ((1 <<< 16) ||| (1 <<< 31))
    kWr16le b 32 (total - 32)
    kWr8 b 37 0xa0
    kWr8 b 39 seq
    if cls = mtUni then
        kWr16le b 34 cid
        kWr8 b 43 (if setq = 1 then 7 else 3)
    else
        kWr16le b 34 0x8000
        if cls = mtExt then
            kWr8 b 36 0xED
            kWr8 b 41 cid
            kWr8 b 38 setq
            kWr8 b 43 1
        elif cls = mtCe then
            kWr8 b 36 cid
            kWr8 b 38 setq
        else
            kWr8 b 36 cid
            kWr8 b 38 3
    kCopy (kAdd b hl) mtScratch len
    mtEvtSeq <- -1
    mtMcuIdx <- mtTxPut 17 mtMcu mtMcuN slot (dmaOfKva b) total
    seq

let mtBegin () = kZero mtScratch 2048
let mtP8 (o: int) (v: int) = kWr8 mtScratch o v
let mtP16 (o: int) (v: int) = kWr16le mtScratch o v
let mtP32 (o: int) (v: int) = kWr32 mtScratch o v
let mtPMac (o: int) (lo: int) (hi: int) = kMacPut mtScratch o lo hi

// ---------------------------------------------------------------- events (RX0 / RX4)
let mtOnUnsolicited (eid: int) (p: KPtr) (len: int) =
    if eid = 0x0d then
        mtScanning <- 0
        mtTag ()
        putS "scan done, beacons "
        putd (kRd32 p 8)
        nl ()
        if mtEvtRing <> 0 then wfDrvDone mtEvtRing mtScanCookie wfkScan 0 0
    elif eid = 0x27 then
        // ROC grant: TLV at +4 {tag, len, bss, token, status ...}
        mtRocGranted <- 1
    elif eid = 0x13 then
        if mtLinkUp = 1 && mtEvtRing <> 0 then wfDrvEvent mtEvtRing wfkBeaconLoss 0 0

let mtOnEvent (b: KPtr) (len: int) =
    let eid = kRd8 b 28
    let seq = kRd8 b 29
    let opt = kRd8 b 30
    if seq = 0 || (opt &&& 4) <> 0 then mtOnUnsolicited eid (kAdd b 36) (len - 36)
    else
        let n = if len > 4096 then 4096 else len
        kCopy mtEvt b n
        mtEvtLen <- n
        mtEvtEid <- eid
        mtEvtSeq <- seq

// ---------------------------------------------------------------- RX2: frames + TX-free
let mtBandOfCh (v: int) = if v > 180 then wfBand6 elif v > 14 then wfBand5 else wfBand2
let mtChOf (v: int) = if v > 180 then (v - 181) * 4 + 1 else v

let mtPrintBss (f: KPtr) (len: int) (chan: int) (rssi: int) =
    let lo = kMacLo f 16
    let hi = kMacHi f 16
    let key = (int64 lo &&& 0xFFFFFFFFL) ||| (int64 hi <<< 32)
    let mutable seen = 0
    let mutable i = 0
    while i < mtSeenN do
        if kRd64 mtSeenTab (i * 8) = key then seen <- 1
        i <- i + 1
    if seen = 0 && mtSeenN < 500 then
        kWr64 mtSeenTab (mtSeenN * 8) key
        mtSeenN <- mtSeenN + 1
        mtTag ()
        putS "bss "
        putMac lo hi
        putS " ch "
        putd chan
        putS " rssi "
        putd rssi
        let ie = ieFindK (kAdd f 36) (len - 36) ieSsid
        if ie <> kptrNull then
            putS " ssid '"
            kPutBytesStr (kAdd ie 2) (kRd8 ie 1)
            putS "'"
        nl ()

let mtTokFree (tok: int) (ok: int) =
    if tok >= 1 && tok < 256 then
        let h = int (kRd64 mtTxTok (tok * 8))
        let c = int (kRd64 mtTxTok (2048 + tok * 8))
        if h <> 0 then
            if h > 0 then bufRelease h
            kWr64 mtTxTok (tok * 8) 0L
            if mtTxFree > 0 then mtTxFree <- mtTxFree - 1
            if ok = 1 then mtTxOk <- mtTxOk + 1 else mtTxFail <- mtTxFail + 1
        kWr64 mtTxTok (2048 + tok * 8) 0L
        if c <> 0 && mtEvtRing <> 0 then wfDrvEvent mtEvtRing wfkTxStatus c ok

let mtOnTxFree (b: KPtr) (len: int) =
    let mutable o = 8
    while o + 4 <= len do
        let d = kRd32 b o
        if d &&& (1 <<< 31) = 0 then
            mtTokFree ((d >>> 16) &&& 0x7FFF) (if d &&& (1 <<< 13) = 0 then 1 else 0)
        o <- o + 4

// 802.11 management frame up to wlan (or the bring-up print)
let mtRxMgmt (f: KPtr) (flen: int) (band: int) (chan: int) (rssi: int) (dec: int) =
    if mtEvtRing <> 0 then
        let h = wfMsgAlloc wfkRxMgmt flen
        if h > 0 then
            kCopy (wfTailK h) f flen
            if dec = 1 then kWr8 (wfTailK h) 1 (kRd8 f 1 &&& ~~~0x40)
            let mutable m = kStruct<WfRxMgmt> (wfBodyK h)
            m.band <- band
            m.chan <- chan
            m.rssi <- rssi
            m.len <- flen
            m.flags <- dec
            wfSend mtEvtRing h |> ignore
    else
        let st = kRd8 f 0
        if (st = fcBeacon || st = fcProbeResp) && mtSeenTab <> kptrNull then mtPrintBss f flen chan rssi

// 802.3 frame (translated by hardware, or converted by us) to wlan (EAPOL) / the stack
let mtRxEth (e: KPtr) (elen: int) =
    let et = kRd16be e 12
    if et = 0x888E then
        let h = wfMsgAlloc wfkRxEapol elen
        if h > 0 then
            kCopy (wfTailK h) e elen
            let mutable m = kStruct<WfEapol> (wfBodyK h)
            m.len <- elen
            wfSend mtEvtRing h |> ignore
    elif mtPort = 1 && mtNdRx <> 0 && elen <= 1518 then
        let h = ndBufAlloc ()
        if h > 0 then
            kCopy (wfNdFrameK h) e elen
            ndSetLen h elen
            mtRxData <- mtRxData + 1
            if ndDrvDeliver mtNdRx h = 0 then mtRxDrop <- mtRxDrop + 1
    else mtRxDrop <- mtRxDrop + 1

// untranslated FromDS data (group frames): LLC/SNAP -> 802.3 in a scratch area
let mtRxData80211 (f: KPtr) (flen: int) (dec: int) =
    let fc1 = kRd8 f 1
    let sub = (kRd8 f 0 >>> 4) &&& 0xF
    let hl = if sub &&& 8 <> 0 then 26 else 24
    if (fc1 &&& 3) = 2 && (sub &&& 4) = 0 && (fc1 &&& 0x40 = 0 || dec = 1) then
        let p = kAdd f hl
        let plen = flen - hl
        if plen >= 8 && kLlcSnapOk p = 1 then
            let e = kAdd mtScratch 2048
            if plen - 8 + 14 <= 2048 then
                kCopy e (kAdd f 4) 6
                kCopy (kAdd e 6) (kAdd f 16) 6
                kCopy (kAdd e 12) (kAdd p 6) (plen - 6)
                mtRxEth e (14 + plen - 8)

let mtOnRxFrame (b: KPtr) (len: int) =
    let d1 = kRd32 b 4
    let d2 = kRd32 b 8
    let d3 = kRd32 b 12
    let mutable o = 24
    let g4 = (d1 >>> 14) &&& 1
    let g1 = (d1 >>> 11) &&& 1
    let g2 = (d1 >>> 12) &&& 1
    let g3 = (d1 >>> 13) &&& 1
    o <- o + 16 * g4 + 16 * g1 + 8 * g2
    let rcpi = if g3 = 1 then kRd8 b (o + 4) else 0
    o <- o + 8 * g3
    let rssi = if g3 = 1 then rcpi / 2 - 110 else -100
    let cv = (d3 >>> 8) &&& 0xFF
    let band = mtBandOfCh cv
    let chan = mtChOf cv
    let dec = if ((d1 >>> 16) &&& 0x1F) <> 0 && (d1 &&& (1 <<< 31)) <> 0 then 1 else 0
    let f = kAdd b o
    let flen = len - o
    mtRxPkts <- mtRxPkts + 1
    if flen > 0 then
        if (d2 &&& (1 <<< 13)) <> 0 then mtRxEth f flen
        elif flen >= 24 then
            let ftype = (kRd8 f 0 >>> 2) &&& 3
            if ftype = 0 then mtRxMgmt f flen band chan rssi dec
            elif ftype = 2 then mtRxData80211 f flen dec

let mtOnRx2 (b: KPtr) (len: int) =
    let t = (kRd32 b 0 >>> 27) &&& 0x1F
    if t = 2 then mtOnRxFrame b len
    elif t = 6 then mtOnTxFree b len

// Reap one RX ring (kind 0 events, 2 frames); returns packets handled
let mtRxReap (ring: int) (d: KPtr) (bufs: KPtr) (n: int) (idx: int) =
    let mutable i = idx
    let mutable go = 1
    let mutable k = 0
    while go = 1 && k < n do
        let dd = kAdd d (i * 16)
        let ctrl = kRd32 dd 4
        if ctrl &&& (1 <<< 31) = 0 then go <- 0
        else
            let len = (ctrl >>> 16) &&& 0x3FFF
            let b = kAdd bufs (i * mtRxBuf)
            if ring = 2 then mtOnRx2 b len else mtOnEvent b len
            mtDescSet dd (dmaOfKva b) (mtRxBuf <<< 16)
            mtW (mtRxRing ring + 8) i
            i <- (i + 1) % n
            k <- k + 1
    i

let mtService () =
    let st = mtR mtIntSta
    if st <> 0 && not (wfAllOnes32 st) then
        mtW mtIntSta st
        mtIrqs <- mtIrqs + 1
    mtRx0Idx <- mtRxReap 0 mtRx0 mtRx0Buf mtRx0N mtRx0Idx
    mtRx4Idx <- mtRxReap 4 mtRx4 mtRx4Buf mtRx4N mtRx4Idx
    mtRx2Idx <- mtRxReap 2 mtRx2 mtRx2Buf mtRx2N mtRx2Idx

let mtWaitUntil (ms: int) (cond: unit -> bool) =
    let deadline = int64 (cpuRdtsc ()) + wfMsL ms
    mtService ()
    while not (cond ()) && int64 (cpuRdtsc ()) < deadline do
        let _ = syncUs (WaitFlag (kRaw mtFlag)) 2000
        mtService ()
    if cond () then 1 else 0

// Command + wait for its response event; 1 = got it (payload at mtEvt + 36)
let mtCmd (cls: int) (cid: int) (setq: int) (len: int) =
    let seq = mtMcuSend cls cid setq len
    let ok = mtWaitUntil 1000 (fun () -> mtEvtSeq = seq)
    if ok = 0 then
        mtTag ()
        putS "ERROR: no response to MCU command "
        putd cls
        putc 47
        putx8 cid
        nl ()
        mtErrors <- mtErrors + 1
    ok

// Command without a response (CE SET)
let mtCmdNoWait (cls: int) (cid: int) (len: int) =
    mtMcuSend cls cid 1 len |> ignore
    mtService ()

// ---------------------------------------------------------------- firmware download
let mtEvtStatus () = kRd8 mtEvt 32

// FW_SCATTER: len bytes at src on the FWDL ring, 4 KiB packets
let mtScatter (src: KPtr) (len: int) =
    let mutable off = 0
    while off < len do
        let n = if len - off > 4096 then 4096 else len - off
        // wait for a free slot (the engine fetches synchronously; DIDX catches up)
        let mutable t = 0
        while ((mtFwdlIdx + 1) % mtFwdlN) = (mtR (mtTxRing 16 + 12)) && t < 100000 do
            delayUs 10
            t <- t + 10
        mtFwdlIdx <- mtTxPut 16 mtFwdl mtFwdlN mtFwdlIdx (dmaOfKva (kAdd src off)) n
        off <- off + n
    mtService ()

// Download request (PATCH_START 0x05 / TARGET_ADDRESS_LEN 0x01) + data
let mtDlRegion (cid: int) (addr: int) (len: int) (mode: int) (src: KPtr) =
    mtBegin ()
    mtP32 0 addr
    mtP32 4 len
    mtP32 8 mode
    if mtCmd mtRom cid 3 12 = 0 then 0
    else
        mtScatter src len
        1

let mtLoadPatch (h: int) =
    let p = bufAddrK (bufH h)
    mtBegin ()
    mtP32 0 1
    if mtCmd mtRom 0x10 3 4 = 0 then 0
    else
        let sem = mtEvtStatus ()
        if sem = 1 then
            mtTag ()
            putS "patch already applied\n"
            1
        elif sem <> 2 then
            mtFail "patch semaphore busy"
            0
        else
            let n = kRd32be p 0x2c
            let mutable ok = 1
            let mutable i = 0
            while i < n && ok = 1 do
                let s = kAdd p (0x60 + 64 * i)
                if (kRd32be s 0 &&& 0xFFFF) = 2 then
                    let offs = kRd32be s 4
                    let addr = kRd32be s 12
                    let len = kRd32be s 16
                    let key = kRd32be s 20
                    let enc = (key >>> 24) &&& 0xFF
                    let mode = (1 <<< 31) ||| (if enc = 1 then 1 ||| ((key &&& 3) <<< 1) ||| 8 elif enc = 2 then 0x40 ||| 9 else 0)
                    ok <- mtDlRegion 0x05 addr len mode (kAdd p offs)
                i <- i + 1
            mtBegin ()
            if ok = 1 && mtCmd mtRom 0x07 3 4 = 1 && mtEvtStatus () <> 0 then
                mtFail "PATCH_FINISH status"
                ok <- 0
            mtBegin ()
            mtP32 0 0
            mtCmd mtRom 0x10 3 4 |> ignore
            mtTag ()
            putS "patch: "
            putd n
            putS " section(s)\n"
            ok

let mtLoadRam (h: int) =
    let p = bufAddrK (bufH h)
    let size = bufLen h
    let tr = kAdd p (size - 36)
    let n = kRd8 tr 2
    let mutable ok = 1
    let mutable off = 0
    let mutable opt = 0
    let mutable startAddr = 0
    let mutable dl = 0
    let mutable i = 0
    while i < n && ok = 1 do
        let r = kAdd tr (-(n - i) * 40)
        let addr = kRd32 r 16
        let len = kRd32 r 20
        let fs = kRd8 r 24
        if fs &&& 0x40 = 0 then
            let mode = (1 <<< 31) ||| (if fs &&& 1 <> 0 then 9 else 0) ||| (if fs &&& 0x10 <> 0 then 0x40 else 0) ||| (((fs >>> 1) &&& 3) <<< 1)
            ok <- mtDlRegion 0x01 addr len mode (kAdd p off)
            dl <- dl + 1
            if fs &&& 0x20 <> 0 then
                opt <- 1
                startAddr <- addr
        off <- off + len
        i <- i + 1
    if ok = 1 then
        mtBegin ()
        mtP32 0 opt
        mtP32 4 startAddr
        ok <- mtCmd mtRom 0x02 3 8
    mtTag ()
    putS "ram: "
    putd dl
    putS " region(s) of "
    putd n
    nl ()
    ok

// ---------------------------------------------------------------- post-boot configuration
let mtNicCapab () =
    mtBegin ()
    if mtCmd mtCe 0x8a 1 0 = 1 then
        let p = kAdd mtEvt 36
        let cnt = kRd16le p 0
        let mutable o = 4
        let mutable i = 0
        while i < cnt && o + 8 <= mtEvtLen - 36 do
            let t = kRd32 p o
            let l = kRd32 p (o + 4)
            if t = 7 then
                mtMacLo <- kMacLo p (o + 8)
                mtMacHi <- kMacHi p (o + 8)
            o <- o + 8 + l
            i <- i + 1

let mtRfPin (action: int) =
    mtBegin ()
    mtP8 0 action
    if mtCmd mtExt 0xbd 1 8 = 1 then (if kRd8 mtEvt 36 = 1 then 0 else 1) else mtRfkill

let mtDevInfo (active: int) =
    mtBegin ()
    mtP16 4 0
    mtP16 6 12
    mtP8 8 active
    mtPMac 10 mtMacLo mtMacHi
    mtCmd mtUni 0x01 1 16

// BSS_INFO BASIC (+ RLM when chan > 0)
let mtBssInfo (connected: int) (withRlm: int) =
    mtBegin ()
    mtP8 0 0
    let b = 4
    mtP16 b 0
    mtP16 (b + 2) 32
    mtP8 (b + 4) 1
    mtP32 (b + 8) 0x10001
    mtP8 (b + 12) (if connected = 1 then 0 else 1)
    mtPMac (b + 14) mtBssidLo mtBssidHi
    mtP16 (b + 20) mtBcWcid
    mtP16 (b + 22) mtBi
    mtP8 (b + 24) mtDtim
    mtP16 (b + 26) (if mtLinkUp = 1 || connected = 1 then mtApWcid else mtBcWcid)
    let mutable len = 36
    if withRlm = 1 then
        let r = 36
        mtP16 r 2
        mtP16 (r + 2) 16
        mtP8 (r + 4) mtChan
        mtP8 (r + 5) mtChan
        mtP8 (r + 7) 0
        mtP8 (r + 8) 1
        mtP8 (r + 9) 1
        mtP8 (r + 13) mtBand
        len <- 52
    if connected = 1 then
        // BCNFT: beacon tracking (beacon loss, PS)
        mtP16 len 22
        mtP16 (len + 2) 8
        mtP16 (len + 4) mtBi
        mtP8 (len + 6) mtDtim
        len <- len + 8
    mtCmd mtUni 0x02 1 len

let mtBoot () =
    mtFwOwn () |> ignore
    if mtDrvOwn () = 0 then mtFail "driver own"
    let chip = mtRChip 0x70010200
    let rev = mtRChip 0x70010204
    mtTag ()
    putS "chip "
    putx16 (chip &&& 0xFFFF)
    putS " rev "
    putx16 (rev &&& 0xFFFF)
    nl ()
    if mtWfsysReset () = 0 then mtFail "WFSYS reset"
    mtW mtIntEna 0
    mtW mtPcieIntEna 0xff
    mtDmaInit ()
    mtWChip 0x18060010 2
    mtPollChip 0x18060010 1 0 50000 |> ignore
    let fwr = fwClientOpen ()
    let ph = wfFwGet fwr "mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin"
    let rh = wfFwGet fwr "mediatek/WIFI_RAM_CODE_MT7922_1.bin"
    if ph <= 0 || rh <= 0 then
        mtFail "firmware files missing on the ESP"
        0
    elif mtLoadPatch ph = 0 then
        mtFail "patch download"
        0
    elif mtLoadRam rh = 0 then
        mtFail "RAM download"
        0
    elif mtPoll mtConnMisc 3 3 1500000 = 0 then
        mtFail "firmware not ready (CONN_ON_MISC)"
        0
    else
        bufRelease ph
        bufRelease rh
        mtRunning <- 1
        mtTag ()
        putS "firmware running\n"
        mtNicCapab ()
        // MAC init + radio
        mtBegin ()
        mtP8 0 1
        mtCmd mtExt 0x46 1 4 |> ignore
        // RADIO_ON_OFF_CTRL: the radio is off after the WFSYS reset until the host turns it on
        mtBegin ()
        mtP8 0 2
        mtCmd mtExt 0x05 1 4 |> ignore
        mtRfkill <- mtRfPin 0
        mtDevInfo 1 |> ignore
        mtBssInfo 0 0 |> ignore
        mtTag ()
        putS "mac "
        putMac mtMacLo mtMacHi
        putS (if mtRfkill = 1 then " rfkill ON\n" else " radio on\n")
        if mtErrors = 0 then 1 else 0

// ---------------------------------------------------------------- scan (CE START_HW_SCAN, 1186 B)
let mtScanChan (n: int) (band: int) (ch: int) =
    // channels[32] @160, then ext_channels[32] @830; band 1 2.4 / 2 5 / 3 6 GHz
    let o = if n < 32 then 160 + 2 * n else 830 + 2 * (n - 32)
    mtP8 o (if band = wfBand2 then 1 elif band = wfBand5 then 2 else 3)
    mtP8 (o + 1) ch

let mtScanStart (bands: int) (ssid: KPtr) (ssidLen: int) =
    mtBegin ()
    kZero mtScratch 1200
    mtP8 0 (mtNextSeq ())
    mtP8 1 0
    mtP8 2 1
    mtP8 7 1
    if ssidLen > 0 then
        mtP8 3 4
        mtP8 4 1
        mtP32 8 ssidLen
        kCopy (kAdd mtScratch 12) ssid ssidLen
    else mtP8 3 1
    let mutable n = 0
    if bands &&& wfCapBand2 <> 0 then
        let mutable c = 1
        while c <= 13 do
            mtScanChan n wfBand2 c
            n <- n + 1
            c <- c + 1
    if bands &&& wfCapBand5 <> 0 then
        let mutable c = 36
        while c <= 165 do
            mtScanChan n wfBand5 c
            n <- n + 1
            c <- c + 4
            if c = 68 then c <- 100
            if c = 148 then c <- 149
    if bands &&& wfCapBand6 <> 0 then
        let mutable c = 5
        while c <= 229 do
            mtScanChan n wfBand6 c
            n <- n + 1
            c <- c + 16
    mtP8 158 4
    mtP8 159 (if n > 32 then 32 else n)
    mtP8 826 (if n > 32 then n - 32 else 0)
    // probe request IEs: supported rates (2.4 GHz set; the firmware adapts per band)
    let r = [| 1; 8; 0x82; 0x84; 0x8b; 0x96; 0x0c; 0x12; 0x18; 0x24; 50; 4; 0x30; 0x48; 0x60; 0x6c |]
    let mutable i = 0
    while i < Array.length r do
        mtP8 (226 + i) r.[i]
        i <- i + 1
    mtP16 224 (Array.length r)
    let mutable k = 0
    while k < 6 do
        mtP8 (1110 + k) 0xFF
        k <- k + 1
    mtScanning <- 1
    mtCmdNoWait mtCe 0x03 1186
    1

// ---------------------------------------------------------------- station
// STA_REC for wcid: BASIC (+ WTBL generic/hdr_trans when full = 1)
let mtStaRec (wcid: int) (connType: int) (state: int) (aid: int) (lo: int) (hi: int) (full: int) =
    mtBegin ()
    mtP8 0 0
    mtP8 1 (wcid &&& 0xFF)
    mtP16 2 (if full = 1 then 2 else 1)
    mtP8 4 1
    mtP8 6 ((wcid >>> 8) &&& 0xFF)
    let b = 8
    mtP16 b 0
    mtP16 (b + 2) 20
    mtP32 (b + 4) connType
    mtP8 (b + 8) state
    mtP8 (b + 9) 0
    mtP16 (b + 10) aid
    mtPMac (b + 12) lo hi
    let mutable len = 28
    if full = 1 then
        let w = 28
        // WTBL {tag 13, len} + req hdr {wlan_lo, op 1, tlv_num 2, wlan_hi}
        mtP16 w 13
        mtP16 (w + 2) (4 + 8 + 20 + 8)
        mtP8 (w + 4) (wcid &&& 0xFF)
        mtP8 (w + 5) 1
        mtP16 (w + 6) 2
        mtP8 (w + 8) ((wcid >>> 8) &&& 0xFF)
        let g = w + 12
        mtP16 g 0
        mtP16 (g + 2) 20
        mtPMac (g + 4) lo hi
        let t = g + 20
        mtP16 t 6
        mtP16 (t + 2) 8
        mtP8 (t + 4) 1
        mtP8 (t + 5) 0
        mtP8 (t + 6) 0
        len <- t + 8
    mtCmd mtUni 0x03 1 len

let mtStaState (assocState: int) =
    // STATE tag 7 {flags, state @+8} on the AP wcid
    mtBegin ()
    mtP8 1 mtApWcid
    mtP16 2 1
    mtP8 4 1
    mtP16 8 7
    mtP16 10 16
    mtP8 16 assocState
    mtCmd mtUni 0x03 1 24

let mtRoc (acquire: int) =
    mtBegin ()
    if acquire = 1 then mtRocToken <- (mtRocToken + 1) &&& 0xFF
    if acquire = 1 then
        mtP16 4 0
        mtP16 6 24
        mtP8 8 0
        mtP8 9 mtRocToken
        mtP8 10 mtChan
        mtP8 12 (if mtBand = wfBand2 then 1 elif mtBand = wfBand5 then 2 else 3)
        mtP8 14 mtChan
        mtP8 19 0
        mtP32 20 1000
        mtP8 24 0xff
        mtRocGranted <- 0
        mtCmd mtUni 0x27 1 28 |> ignore
        mtWaitUntil 1000 (fun () -> mtRocGranted = 1)
    else
        mtP16 4 1
        mtP16 6 8
        mtP8 8 0
        mtP8 9 mtRocToken
        mtP8 10 0xff
        mtCmd mtUni 0x27 1 12

let mtLeaveNow (keepLink: int) =
    if mtLinkUp = 1 then
        mtPort <- 0
        mtPtk <- 0
        mtStaRec mtApWcid 0x10002 0 0 mtBssidLo mtBssidHi 0 |> ignore
        mtBssidLo <- 0
        mtBssidHi <- 0
        mtLinkUp <- 0
        mtBssInfo 0 0 |> ignore
        if mtNdEvt <> 0 && keepLink = 0 then ndDrvLink mtNdEvt 0 0 |> ignore

let mtJoin (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) =
    mtLeaveNow 1
    mtBand <- band
    mtChan <- chan
    mtBi <- (if bi > 0 then bi else 100)
    mtDtim <- (if dtim > 0 then dtim else 1)
    mtBssidLo <- lo
    mtBssidHi <- hi
    mtTxSeq <- 0
    let mutable ok = mtStaRec mtApWcid 0x10002 1 0 lo hi 1
    ok <- ok &&& mtBssInfo 0 1
    mtLinkUp <- 1
    ok <- ok &&& mtRoc 1
    if ok = 1 then 0 else 1

let mtSetAssoc (assoc: int) (aid: int) =
    let mutable ok = mtStaRec mtApWcid 0x10002 (if assoc = 1 then 2 else 1) aid mtBssidLo mtBssidHi 1
    ok <- ok &&& mtStaState (if assoc = 1 then 2 else 1)
    ok <- ok &&& mtBssInfo assoc 1
    // group frames: the BC wcid carries the GTK
    mtStaRec mtBcWcid 0x10020 1 0 mtMacLo mtMacHi 0 |> ignore
    mtRoc 0 |> ignore
    if ok = 1 then 0 else 1

// KEY_V2 on wcid; CCMP 5 / GCMP 7
let mtKey (wcid: int) (cipher: int) (idx: int) (key: KPtr) (klen: int) (del: int) =
    mtBegin ()
    mtP8 1 wcid
    mtP16 2 1
    mtP8 4 1
    mtP16 8 17
    mtP16 10 (8 + 36)
    mtP8 12 (if del = 1 then 1 else 0)
    mtP8 13 1
    mtP8 16 (if cipher = wfCipherGcmp then 7 else 5)
    mtP8 17 36
    mtP8 18 idx
    mtP8 19 klen
    kCopy (kAdd mtScratch 20) key klen
    mtCmd mtUni 0x03 1 52

let mtSecKey (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) =
    if flags &&& wfKeyIgtk <> 0 then 0                    // BIP: software (model has no BIP engine)
    else
        let wcid = if flags &&& wfKeyGroup <> 0 then mtBcWcid else mtApWcid
        let ok = mtKey wcid cipher idx key klen (if flags &&& wfKeyDel <> 0 then 1 else 0)
        if ok = 1 && flags &&& wfKeyPairwise <> 0 && flags &&& wfKeyDel = 0 then mtPtk <- 1
        if ok = 1 then 0 else 1

// ---------------------------------------------------------------- TX (ring 0, TXD + TXP)
let mtTxFrame (fmt: int) (f: KPtr) (len: int) (h: int) (cookie: int) (mgmt: int) (protect: int) =
    let mutable tok = 0
    let mutable i = 1
    while tok = 0 && i < 256 do
        if kRd64 mtTxTok (i * 8) = 0L then tok <- i
        i <- i + 1
    if tok = 0 then
        if h > 0 then bufRelease h
        0
    else
        let slot = mtTx0Idx
        let t = kAdd mtTx0Buf (slot * 128)
        kZero t 64
        let q = if mgmt = 1 then 0x10 else 0
        kWr32 t 0 ((len + 32) ||| (q <<< 25))
        let hl = if fmt = 2 then 24 else 0
        kWr32 t 4 (mtApWcid ||| (fmt <<< 16) ||| ((hl / 2) <<< 11) ||| (if fmt = 0 then 1 <<< 15 else 0) ||| (1 <<< 31))
        if mgmt = 1 then
            let fc = kRd8 f 0
            kWr32 t 8 ((1 <<< 31) ||| (((fc >>> 2) &&& 3) <<< 4) ||| ((fc >>> 4) &&& 0xF))
            kWr32 t 24 ((if mtBand = wfBand2 then 0 else 0x4b) <<< 16)
        kWr32 t 12 ((if protect = 1 then 2 else 0) ||| (15 <<< 11))
        kWr16le t 32 (tok ||| 0x8000)
        kWr32 t 40 (dmaLo32 (dmaOfKva f))
        kWr16le t 44 (len ||| 0x8000)
        kWr64 mtTxTok (tok * 8) (int64 (if h > 0 then h else -1))
        kWr64 mtTxTok (2048 + tok * 8) (int64 cookie)
        mtTxFree <- mtTxFree + 1
        mtTx0Idx <- mtTxPut 0 mtTx0 mtTxDataN slot (dmaOfKva t) 64
        1

let mtTxMgmt (h: int) (f: KPtr) (len: int) (cookie: int) (protect: int) =
    // the model numbers only QoS data: give non-QoS frames a sequence number
    kWr16le f 22 ((mtTxSeq &&& 0xFFF) <<< 4)
    mtTxSeq <- mtTxSeq + 1
    mtTxFrame 2 f len h cookie 1 protect

// ---------------------------------------------------------------- serving wlan + the stack
let mtOnCmd (h: int) =
    let k = wfKind h
    let b = wfBodyK h
    if k = wfkScan then
        let m = kStruct<WfScan> b
        let cookie = m.cookie
        if mtScanning = 1 then wfDrvDone mtEvtRing cookie k 16 0
        elif mtRfkill = 1 then wfDrvDone mtEvtRing cookie k 132 0
        else
            mtScanCookie <- cookie
            let bands = if m.bands = 0 then wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 else m.bands
            mtScanStart bands (wfTailK h) m.ssidLen |> ignore
        bufRelease h
    elif k = wfkScanAbort then
        let c = kStruct<WfCookie> b
        if mtScanning = 1 then
            mtBegin ()
            mtCmdNoWait mtCe 0x1b 4
            mtScanning <- 0
        wfDrvDone mtEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        let st = if mtRfkill = 1 then 132 else mtJoin j.band j.chan j.beaconInt j.dtim j.bssidLo j.bssidHi
        wfDrvDone mtEvtRing j.cookie k st 0
        bufRelease h
    elif k = wfkTxMgmt then
        let t = kStruct<WfTxMgmt> b
        let cookie = t.cookie
        let len = t.len
        let prot = if t.protect = 1 && mtPtk = 1 then 1 else 0
        if prot = 1 then kWr8 (wfTailK h) 1 (kRd8 (wfTailK h) 1 ||| 0x40)
        if len < 24 || mtTxMgmt h (wfTailK h) len cookie prot = 0 then
            wfDrvEvent mtEvtRing wfkTxStatus cookie 0
    elif k = wfkTxEapol then
        let e = kStruct<WfEapol> b
        let cookie = e.cookie
        if e.len < 14 || mtLinkUp = 0 || mtTxFrame 0 (wfTailK h) e.len h cookie 0 mtPtk = 0 then
            wfDrvEvent mtEvtRing wfkTxStatus cookie 0
    elif k = wfkAssoc then
        let m = kStruct<WfAssoc> b
        let st = mtSetAssoc m.assoc m.aid
        wfDrvDone mtEvtRing m.cookie k st 0
        bufRelease h
    elif k = wfkSetKey then
        let m = kStruct<WfSetKey> b
        let st = mtSecKey m.cipher m.keyIdx m.flags (wfTailK h) m.keyLen
        wfDrvDone mtEvtRing m.cookie k st 0
        bufRelease h
    elif k = wfkPort then
        let c = kStruct<WfCookie> b
        mtPort <- c.arg
        if mtNdEvt <> 0 then ndDrvLink mtNdEvt c.arg 1200 |> ignore
        wfDrvDone mtEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkLeave then
        let c = kStruct<WfCookie> b
        mtLeaveNow c.arg
        wfDrvDone mtEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = kStruct<WfCookie> b
        // BSS_INFO PS TLV 21: 2 = dynamic power save, 0 = awake
        mtBegin ()
        mtP16 4 21
        mtP16 6 8
        mtP8 8 (if c.arg = 1 then 2 else 0)
        let ok = mtCmd mtUni 0x02 1 12
        wfDrvDone mtEvtRing c.cookie k (if ok = 1 then 0 else 1) 0
        bufRelease h
    else bufRelease h

let mtOnNdTx (h: int) =
    let len = bufLen h
    if mtPort = 0 || len < 14 || len > 1514 then
        mtTxDrop <- mtTxDrop + 1
        bufRelease h
    elif mtTxFrame 0 (wfNdFrameK h) len h 0 0 mtPtk = 0 then mtTxDrop <- mtTxDrop + 1

// Wraps are pure (they only stash the handle): work that wakes other procs runs after sync
let mutable mtPendH = 0
let mtEvent () =
    Choose(Wrap(WaitFlag (kRaw mtFlag), fun _ -> 2),
           Choose(Wrap(Recv mtCmdRing, fun h -> mtPendH <- h; 3),
                  Choose(Wrap(Recv mtNdTx, fun h -> mtPendH <- h; 4),
                         Wrap(Recv mtNdCtl, fun h -> mtPendH <- h; 5))))

let mtDispatch (r: int) =
    if r = 2 then mtIrqs <- mtIrqs + 1
    elif r = 3 then mtOnCmd mtPendH
    elif r = 4 then mtOnNdTx mtPendH
    elif r = 5 then bufRelease mtPendH

// rfkill has no event on this chip: poll the RF pin once a second
let mtPollRfkill () =
    let rk = mtRfPin 1
    if rk <> mtRfkill then
        mtRfkill <- rk
        mtTag ()
        putS (if rk = 1 then "rfkill ON\n" else "rfkill off\n")
        if rk = 1 then mtLeaveNow 0
        if mtEvtRing <> 0 then wfDrvEvent mtEvtRing wfkRfkill rk 0

let mtServe () =
    mtCmdRing <- ringCreate 64
    mtEvtRing <- ringCreate 256
    mtNdTx <- ringCreate 256
    mtNdRx <- ringCreate 256
    mtNdCtl <- ringCreate 16
    mtNdEvt <- ringCreate 16
    let caps = wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 ||| wfCapPmf ||| wfCapHwCrypto ||| wfCapFwBeaconLoss ||| wfCapPs
    let bdf = (mtBus <<< 8) ||| (mtDev <<< 3) ||| mtFn
    wfDrvRegister wfChipMt caps mtMacLo mtMacHi mtCmdRing mtEvtRing mtRfkill bdf |> ignore
    ndDrvRegister ndKindWifi 0 1500 bdf mtMacLo mtMacHi mtNdTx mtNdRx mtNdCtl mtNdEvt |> ignore
    mtTag ()
    putS "serving wlan + netdev\n"
    let evt = mtEvent ()
    let mutable nextRf = wfNowMs () + 1000
    let mutable running = 1
    while running = 1 do
        let r = syncUs evt 10000
        mtDispatch r
        mtService ()
        if wfNowMs () >= nextRf then
            nextRf <- wfNowMs () + 1000
            mtPollRfkill ()

let mtScanPrint () =
    mtSeenTab <- wfDmaK 4096
    mtSeenN <- 0
    mtScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) kptrNull 0 |> ignore
    let ok = mtWaitUntil 30000 (fun () -> mtScanning = 0)
    mtTag ()
    putS (if ok = 1 then "scan complete: " else "scan TIMEOUT: ")
    putd mtSeenN
    putS " BSS\n"

let mtMain () =
    if mtFind () = 0 then
        mtTag ()
        putS "no MT7922\n"
    else
        pciEnableMemoryBusMaster mtBus mtDev mtFn
        let phys = mtBarBase ()
        let mutable pg = 0
        while pg < 0x100000 do
            pageMapIdentity4k (rawWord (phys + int64 pg)) |> ignore
            pg <- pg + 4096
        mtBar <- mmioOf phys
        mtTag ()
        putS "dev 14c3:0616 at "
        putd mtBus
        putc 58
        putd mtDev
        putc 46
        putd mtFn
        nl ()
        mtSetupIrq ()
        if mtBoot () = 0 then
            mtTag ()
            putS "bring-up FAILED\n"
        elif wfRegRing = 0 then mtScanPrint ()
        else mtServe ()

let mt7922Boot () =
    spawnWith 0 0 50 (fun () -> mtMain ()) |> ignore
