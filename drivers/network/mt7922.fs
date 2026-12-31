[<AutoOpen>]
module Mt7922

// ============================================================================
// MediaTek MT7922 (14c3:0616, AMD RZ616) Wi-Fi 6E driver proc (track WF).
// Programming follows Linux mt7921e / mt76 connac2 (mt7921/pci.c, mt792x_dma.c,
// mt76_connac_mcu.c, mt7921/mcu.c, mt7921/main.c).  One proc owns the device:
// driver-own handshake, WFDMA rings, ROM patch + RAM firmware download over
// the FWDL ring, WM MCU commands (legacy / EXT / CE / UNI), scan, station
// bring-up, 802.3 TX/RX (header translation in hardware) and keys.
// It serves the same wlan hw-ops (services/network/wifi.fs) and netdev rings as iwl.fs.
// int32-clean (os/addr.fs): BAR = MmioBase, DMA areas = KPtr (identity-mapped, programmed as
// DmaAddr), ring items / buf handles stay int until M6.
// ============================================================================


// registers (BAR0 offsets)
let private mtMcuCmd = 0xd41f0
let private mtMcuSwEna = 0xd41f4
let private mtMcuInterrupt = 1 <<< 29
let private mtIntMask = 1 ||| 4 ||| (1 <<< 22) ||| (1 <<< 4) ||| (1 <<< 26) ||| (1 <<< 27) ||| mtMcuInterrupt
let mtIntSta = 0xd4200
let mtIntEna = 0xd4204
let mtGloCfg = 0xd4208
let mtRstDtx = 0xd420c
let mtRstDrx = 0xd4280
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
type MtState = {
    Ports: WfDriverPorts
    Notices: WfNotices
    mutable StationAttached: bool
    mutable ScanToken: int
    mutable MacLo: int
    mutable MacHi: int
    mutable Errors: int
    mutable Irqs: int
    mutable Running: int
    mutable Activated: bool
    mutable Serving: bool
    mutable Resuming: bool
    mutable ResumeFailed: bool
    mutable McuQuarantined: bool
    mutable McuTimeouts: int
    mutable McuRecoveryAttempts: int
    mutable PatchBuf: int
    mutable RamBuf: int
    mutable Tx0: KPtr
    mutable Tx0Buf: KPtr
    mutable Tx0Idx: int
    mutable TxTok: KPtr
    mutable TxFree: int
    mutable Fwdl: KPtr
    mutable FwdlIdx: int
    mutable Mcu: KPtr
    mutable McuBuf: KPtr
    mutable McuIdx: int
    mutable Seq: int
    mutable Rx0: KPtr
    mutable Rx0Buf: KPtr
    mutable Rx0Idx: int
    mutable Rx4: KPtr
    mutable Rx4Buf: KPtr
    mutable Rx4Idx: int
    mutable Rx2: KPtr
    mutable Rx2Buf: KPtr
    mutable Rx2Idx: int
    mutable Evt: KPtr
    mutable EvtSeq: int
    mutable EvtEid: int
    mutable EvtLen: int
    mutable Scratch: KPtr
    mutable Scanning: int
    mutable ScanCookie: int
    mutable ScanComplete: bool
    mutable RocGranted: int
    mutable RocToken: int
    mutable RocRequested: bool
    mutable Rfkill: int
    mutable RefreshRadio: bool
    mutable Assoc: bool
    mutable PowerSave: bool
    mutable LinkUp: int
    mutable Port: int
    mutable Ptk: int
    mutable BssidLo: int
    mutable BssidHi: int
    mutable Chan: int
    mutable Band: int
    mutable Bi: int
    mutable Dtim: int
    mutable TxSeq: int
    mutable RxPkts: int
    mutable RxDrop: int
    mutable RxData: int
    mutable TxOk: int
    mutable TxFail: int
    mutable TxDrop: int
    mutable NdTx: int
    mutable NdRx: int
    mutable NdCtl: int
    mutable NdEvt: int
    mutable PendH: int
}

let private newMtState (ports: WfDriverPorts) =
    {
      Ports = ports
      Notices = wfNotices ()
      StationAttached = true
      ScanToken = 0
      MacLo = 0
      MacHi = 0
      Errors = 0
      Irqs = 0
      Running = 0
      Activated = false
      Serving = false
      Resuming = false
      ResumeFailed = false
      McuQuarantined = false
      McuTimeouts = 0
      McuRecoveryAttempts = 0
      PatchBuf = 0
      RamBuf = 0
      Tx0 = kptrNull
      Tx0Buf = kptrNull
      Tx0Idx = 0
      TxTok = kptrNull
      TxFree = 0
      Fwdl = kptrNull
      FwdlIdx = 0
      Mcu = kptrNull
      McuBuf = kptrNull
      McuIdx = 0
      Seq = 0
      Rx0 = kptrNull
      Rx0Buf = kptrNull
      Rx0Idx = 0
      Rx4 = kptrNull
      Rx4Buf = kptrNull
      Rx4Idx = 0
      Rx2 = kptrNull
      Rx2Buf = kptrNull
      Rx2Idx = 0
      Evt = kptrNull
      EvtSeq = -1
      EvtEid = 0
      EvtLen = 0
      Scratch = kptrNull
      Scanning = 0
      ScanCookie = 0
      ScanComplete = false
      RocGranted = 0
      RocToken = 0
      RocRequested = false
      Rfkill = 0
      RefreshRadio = false
      Assoc = false
      PowerSave = false
      LinkUp = 0
      Port = 0
      Ptk = 0
      BssidLo = 0
      BssidHi = 0
      Chan = 0
      Band = 0
      Bi = 100
      Dtim = 1
      TxSeq = 0
      RxPkts = 0
      RxDrop = 0
      RxData = 0
      TxOk = 0
      TxFail = 0
      TxDrop = 0
      NdTx = 0
      NdRx = 0
      NdCtl = 0
      NdEvt = 0
      PendH = 0
    }

// TX rings: desc base, slot buffers, cidx
// RX rings: desc base, buffers, next index to consume
// last event
// wifi state
// rings to wlan / netdev

let mtTag () = putS "[MT7922] "
let mtFail (state0: MtState) (what: string) =
    state0.Errors <- state0.Errors + 1
    mtTag ()
    putS "ERROR: "
    putS what
    nl ()

let mtApWcid = 1
let mtBcWcid = 19

// ---------------------------------------------------------------- MMIO
let mtR (state0: MtState) (off: int) = mmioRd32 state0.Ports.Radio.Bar off
let mtW (state0: MtState) (off: int) (v: int) = mmioWr32 state0.Ports.Radio.Bar off v
// chip address through the L1 remap window
let mtRChip (state0: MtState) (a: int) =
    mtW state0 mtRemapL1 ((a >>> 16) &&& 0xFFFF)
    mtR state0 (0x40000 + (a &&& 0xFFFF))
let mtWChip (state0: MtState) (a: int) (v: int) =
    mtW state0 mtRemapL1 ((a >>> 16) &&& 0xFFFF)
    mtW state0 (0x40000 + (a &&& 0xFFFF)) v

// Ownership, WFSYS reset and N9 start have no completion interrupt. Check
// once immediately and once at the hardware deadline, never on a timer tick.
let private mtSettle (state0: MtState) (off: int) (mask: int) (want: int) (ms: int) =
    if mtR state0 off &&& mask = want then 1
    else
        wfSleepMs ms
        if mtR state0 off &&& mask = want then 1 else 0

let private mtResetL0 (state0: MtState) =
    mtWChip state0 0x18060010 2
    if mtRChip state0 0x18060010 &&& 1 <> 0 then
        wfSleepMs 50
        if mtRChip state0 0x18060010 &&& 1 <> 0 then mtFail state0 "L0 reset timeout"


let mtRd32be (p: KPtr) =
    (rd8 p <<< 24) ||| (rd8 (kAdd p 1<bytes>) <<< 16) ||| (rd8 (kAdd p 2<bytes>) <<< 8) ||| rd8 (kAdd p 3<bytes>)

// ---------------------------------------------------------------- power / reset
let mtFwOwn (state0: MtState) =
    mtW state0 mtLpctl 1
    mtSettle state0 mtLpctl 4 4 50

let mtDrvOwn (state0: MtState) =
    mtW state0 mtLpctl 2
    mtSettle state0 mtLpctl 4 0 50

let mtWfsysReset (state0: MtState) =
    let v = mtR state0 mtWfsysRst
    mtW state0 mtWfsysRst (v &&& ~~~1)
    wfSleepMs 50
    mtW state0 mtWfsysRst (v ||| 1)
    mtSettle state0 mtWfsysRst 0x10 0x10 500

// ---------------------------------------------------------------- WFDMA
let mtDescSet (d: KPtr) (buf: DmaAddr) (ctrl: int) =
    let hi = dmaHi32 buf
    // WFDMA SDP0 high-address field is 4 bits (36-bit DMA address space).
    if hi < 0 || hi > 0xF then failwith "mt7922: DMA address exceeds 36-bit WFDMA range"
    kWr32 d 0<bytes> (dmaLo32 buf)
    kWr32 d 4<bytes> ctrl
    kWr32 d 8<bytes> 0
    kWr32 d 12<bytes> (hi &&& 0xF)

let mtRingProg (state0: MtState) (reg: int) (rb: KPtr) (n: int) (cidx: int) =
    let dma = dmaOfKva rb
    if dmaHi32 dma <> 0 then mtFail state0 "ring base above 32-bit DMA range"
    dmaWmb ()
    mtW state0 reg (dmaLo32 dma)
    mtW state0 (reg + 4) n
    mtW state0 (reg + 8) cidx

// RX ring: every slot armed with its own buffer; CIDX = n - 1
let mtRxRingReinit (state0: MtState) (ring: int) (d: KPtr) (n: int) (b: KPtr) =
    let mutable i = 0
    while i < n do
        mtDescSet (kAdd d ((i * 16) * 1<bytes>)) (dmaOfKva (kAdd b ((i * mtRxBuf) * 1<bytes>))) (mtRxBuf <<< 16)
        i <- i + 1
    mtRingProg state0 (mtRxRing ring) d n (n - 1)

let mtRxRingInit (state0: MtState) (ring: int) (n: int) (b: KPtr) : KPtr =
    let d = iwlDma (n * 16)
    mtRxRingReinit state0 ring d n b
    d

let mtDmaInit (state0: MtState) =
    mtW state0 mtGloCfg (mtR state0 mtGloCfg &&& ~~~5)
    mtW state0 mtRstDtx -1
    mtW state0 mtRstDrx -1
    if kIsNull state0.Tx0 then
        state0.Tx0 <- iwlDma (mtTxDataN * 16)
        state0.Tx0Buf <- iwlDma (mtTxDataN * 128)
        state0.TxTok <- iwlDma 4096
        state0.Fwdl <- iwlDma (mtFwdlN * 16)
        state0.Mcu <- iwlDma (mtMcuN * 16)
        state0.McuBuf <- iwlDma (mtMcuN * 4096)
        state0.Evt <- iwlDma 4096
        state0.Scratch <- iwlDma 4096
        state0.Rx0Buf <- iwlDma (mtRx0N * mtRxBuf)
        state0.Rx0 <- mtRxRingInit state0 0 mtRx0N state0.Rx0Buf
        state0.Rx4Buf <- iwlDma (mtRx4N * mtRxBuf)
        state0.Rx4 <- mtRxRingInit state0 4 mtRx4N state0.Rx4Buf
        state0.Rx2Buf <- iwlDma (mtRx2N * mtRxBuf)
        state0.Rx2 <- mtRxRingInit state0 2 mtRx2N state0.Rx2Buf
    else
        kZero state0.Tx0 ((mtTxDataN * 16) * 1<bytes>)
        kZero state0.Fwdl ((mtFwdlN * 16) * 1<bytes>)
        kZero state0.Mcu ((mtMcuN * 16) * 1<bytes>)
        mtRxRingReinit state0 0 state0.Rx0 mtRx0N state0.Rx0Buf
        mtRxRingReinit state0 4 state0.Rx4 mtRx4N state0.Rx4Buf
        mtRxRingReinit state0 2 state0.Rx2 mtRx2N state0.Rx2Buf
    state0.Tx0Idx <- 0
    state0.FwdlIdx <- 0
    state0.McuIdx <- 0
    state0.Rx0Idx <- 0
    state0.Rx4Idx <- 0
    state0.Rx2Idx <- 0
    state0.EvtSeq <- -1
    state0.EvtLen <- 0
    state0.EvtEid <- 0
    mtRingProg state0 (mtTxRing 0) state0.Tx0 mtTxDataN 0
    mtRingProg state0 (mtTxRing 17) state0.Mcu mtMcuN 0
    mtRingProg state0 (mtTxRing 16) state0.Fwdl mtFwdlN 0
    mtW state0 mtRstDtx -1
    // TX_WB_DDONE | OMIT_TX_INFO etc. as Linux, then TX/RX DMA enable
    let cfg = (1 <<< 6) ||| (3 <<< 4) ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 13) ||| (1 <<< 15) ||| (1 <<< 21) ||| (1 <<< 28) ||| (1 <<< 30)
    mtW state0 mtGloCfg cfg
    mtW state0 mtGloCfg (cfg ||| 5)
    mtW state0 mtIntSta -1
    mtW state0 mtMcuSwEna 1
    mtW state0 mtIntEna mtIntMask

// Queue one packet (single segment) on a TX ring; returns the slot used
let mtTxPut (state0: MtState) (ring: int) (rb: KPtr) (n: int) (idx: int) (buf: DmaAddr) (len: int) =
    mtDescSet (kAdd rb ((idx * 16) * 1<bytes>)) buf ((len <<< 16) ||| (1 <<< 30))
    dmaWmb ()
    let nx = (idx + 1) % n
    mtW state0 (mtTxRing ring + 8) nx
    nx

// ---------------------------------------------------------------- MCU commands
let mtNextSeq (state0: MtState) =
    state0.Seq <- (state0.Seq % 15) + 1
    state0.Seq

// Send a command whose payload (len bytes) is in mtScratch.  Returns the seq (0 on ring-full/bounds error).
let mtMcuSend (state0: MtState) (cls: int) (cid: int) (setq: int) (len: int) =
    let hl = if cls = mtUni then 48 else 64
    let total = hl + len
    let nextSlot = (state0.McuIdx + 1) % mtMcuN
    let didx = mtR state0 (mtTxRing 17 + 12) % mtMcuN
    if len < 0 || total > 4096 || nextSlot = didx then
        mtFail state0 "MCU ring full or oversized payload"
        0
    else
    let slot = state0.McuIdx
    let b = kAdd state0.McuBuf ((slot * 4096) * 1<bytes>)
    kZero b ((hl) * 1<bytes>)
    let seq = mtNextSeq state0
    kWr32 b 0<bytes> (total ||| (2 <<< 23) ||| (0x20 <<< 25))
    kWr32 b 4<bytes> ((1 <<< 16) ||| (1 <<< 31))
    kWr16 b 32<bytes> (total - 32)
    kWr8 b 37<bytes> 0xa0
    kWr8 b 39<bytes> seq
    if cls = mtUni then
        kWr16 b 34<bytes> cid
        kWr8 b 43<bytes> (if setq = 1 then 7 else 3)
    else
        kWr16 b 34<bytes> 0x8000
        if cls = mtExt then
            kWr8 b 36<bytes> 0xED
            kWr8 b 41<bytes> cid
            kWr8 b 38<bytes> setq
            kWr8 b 43<bytes> 1
        elif cls = mtCe then
            kWr8 b 36<bytes> cid
            kWr8 b 38<bytes> setq
        else
            kWr8 b 36<bytes> cid
            kWr8 b 38<bytes> 3
    kCopy (kAdd b ((hl) * 1<bytes>)) state0.Scratch ((len) * 1<bytes>)
    dmaWmb ()
    state0.EvtSeq <- -1
    state0.McuIdx <- mtTxPut state0 17 state0.Mcu mtMcuN slot (dmaOfKva b) total
    seq

let mtBegin (state0: MtState) = kZero state0.Scratch 2048<bytes>
let mtP8 (state0: MtState) (o: int) (v: int) = kWr8 state0.Scratch ((o) * 1<bytes>) v
let mtP16 (state0: MtState) (o: int) (v: int) = kWr16 state0.Scratch ((o) * 1<bytes>) v
let mtP32 (state0: MtState) (o: int) (v: int) = kWr32 state0.Scratch ((o) * 1<bytes>) v
let mtPMac (state0: MtState) (o: int) (lo: int) (hi: int) = macPut (kAdd state0.Scratch ((o) * 1<bytes>)) lo hi

// ---------------------------------------------------------------- events (RX0 / RX4)
let mtOnUnsolicited (state0: MtState) (eid: int) (p: KPtr) (len: int) =
    if eid = 0x0d && len >= 12 && state0.Scanning = 1 && kRd8 p 0<bytes> = state0.ScanToken then
        state0.ScanComplete <- true
        mtTag ()
        putS "scan done, beacons "
        putd (kRd32 p 8<bytes>)
        nl ()
    elif eid = 0x27 && state0.RocRequested && len >= 24 && kRd16 p 4<bytes> = 0 &&
         kRd16 p 6<bytes> = 20 && kRd8 p 8<bytes> = 0 && kRd8 p 9<bytes> = state0.RocToken then
        // A grant can outlive an aborted join. Match the BSS, token and channel.
        state0.RocGranted <-
            if kRd8 p 10<bytes> = 0 && kRd8 p 11<bytes> = state0.Chan &&
               kRd8 p 13<bytes> = state0.Band + 1 then 1 else -1
    elif eid = 0x13 && len >= 4 && kRd8 p 0<bytes> = 0 then
        state0.RefreshRadio <- true
        if state0.Port = 1 && state0.StationAttached then state0.Notices.Lost <- true

let mtOnEvent (state0: MtState) (b: KPtr) (len: int) =
    let eid = kRd8 b 28<bytes>
    let seq = kRd8 b 29<bytes>
    let opt = kRd8 b 30<bytes>
    if seq = 0 || (opt &&& 4) <> 0 then mtOnUnsolicited state0 eid (kAdd b 36<bytes>) (len - 36)
    else
        let n = if len > 4096 then 4096 else len
        kCopy state0.Evt b ((n) * 1<bytes>)
        state0.EvtLen <- n
        state0.EvtEid <- eid
        state0.EvtSeq <- seq

// ---------------------------------------------------------------- RX2: frames + TX-free
let mtBandOfCh (v: int) = if v > 180 then wfBand6 elif v > 14 then wfBand5 else wfBand2
let mtChOf (v: int) = if v > 180 then (v - 181) * 4 + 1 else v

let mtTokFree (state0: MtState) (tok: int) (ok: int) =
    if tok >= 1 && tok < 256 then
        let h = int (kRd64 state0.TxTok ((tok * 8) * 1<bytes>))
        let c = int (kRd64 state0.TxTok ((2048 + tok * 8) * 1<bytes>))
        if h <> 0 then
            if h > 0 then bufRelease h
            kWr64 state0.TxTok ((tok * 8) * 1<bytes>) 0L
            if state0.TxFree > 0 then state0.TxFree <- state0.TxFree - 1
            if ok = 1 then state0.TxOk <- state0.TxOk + 1 else state0.TxFail <- state0.TxFail + 1
        kWr64 state0.TxTok ((2048 + tok * 8) * 1<bytes>) 0L
        if c <> 0 && state0.StationAttached then wfDrvEvent state0.Ports.Events wfkTxStatus c ok

let mtOnTxFree (state0: MtState) (b: KPtr) (len: int) =
    let mutable o = 8
    while o + 4 <= len do
        let d = kRd32 b ((o) * 1<bytes>)
        if d &&& (1 <<< 31) = 0 then
            mtTokFree state0 ((d >>> 16) &&& 0x7FFF) (if d &&& (1 <<< 13) = 0 then 1 else 0)
        o <- o + 4

// 802.11 management frame up to wlan (or the bring-up print)
let mtRxMgmt (state0: MtState) (f: KPtr) (flen: int) (band: int) (chan: int) (rssi: int) (dec: int) =
    let prot = flen >= 24 && (kRd8 f 1<bytes> &&& 0x40) <> 0
    let group = flen >= 24 && (kRd8 f 4<bytes> &&& 1) <> 0
    if state0.StationAttached && (not prot || group || dec = 1) then
        let h = wfMsgAlloc wfkRxMgmt flen
        if h > 0 then
            kCopy (wfTailAddr h) f (flen * 1<bytes>)
            if dec = 1 then kWr8 (wfTailAddr h) 1<bytes> (kRd8 f 1<bytes> &&& ~~~0x40)
            let mutable m = kStruct<WfRxMgmt> (wfBody h)
            m.band <- band
            m.chan <- chan
            m.rssi <- rssi
            m.len <- flen
            m.flags <- dec
            wfSend state0.Ports.Events h |> ignore

// 802.3 frame (translated by hardware, or converted by us) to wlan (EAPOL) / the stack
let mtRxEth (state0: MtState) (e: KPtr) (elen: int) (dec: int) =
    let et = if elen >= 14 then rd16be (kAdd e 12<bytes>) else -1
    if et = 0x888E && state0.StationAttached then
        let h = wfMsgAlloc wfkRxEapol elen
        if h > 0 then
            kCopy (wfTailAddr h) e ((elen) * 1<bytes>)
            let mutable m = kStruct<WfEapol> (wfBody h)
            m.len <- elen
            wfSend state0.Ports.Events h |> ignore
    elif state0.Ptk = 1 && dec = 0 then state0.RxDrop <- state0.RxDrop + 1
    elif et >= 0 && state0.Port = 1 && state0.NdRx <> 0 && elen <= 1518 then
        let h = ndBufAlloc ()
        if h > 0 then
            kCopy (ndFrameK h) e ((elen) * 1<bytes>)
            ndSetLen h elen
            state0.RxData <- state0.RxData + 1
            if ndDrvDeliver state0.NdRx h = 0 then state0.RxDrop <- state0.RxDrop + 1
    else state0.RxDrop <- state0.RxDrop + 1

// untranslated FromDS data (group frames): LLC/SNAP -> 802.3 in a scratch area
let mtRxData80211 (state0: MtState) (f: KPtr) (flen: int) (dec: int) =
    let fc1 = kRd8 f 1<bytes>
    let sub = (kRd8 f 0<bytes> >>> 4) &&& 0xF
    let hl = if sub &&& 8 <> 0 then 26 else 24
    if (sub &&& 4) <> 0 then ()
    elif (fc1 &&& 3) <> 2 || (fc1 &&& 0x40) <> 0 && dec = 0 then
        state0.RxDrop <- state0.RxDrop + 1
    else
        let p = kAdd f ((hl) * 1<bytes>)
        let plen = flen - hl
        if plen < 8 || llcSnapOk p = 0 then
            state0.RxDrop <- state0.RxDrop + 1
        else
            let e = kAdd state0.Scratch 2048<bytes>
            if plen - 8 + 14 <= 2048 then
                kCopy e (kAdd f 4<bytes>) 6<bytes>
                kCopy (kAdd e 6<bytes>) (kAdd f 16<bytes>) 6<bytes>
                kCopy (kAdd e 12<bytes>) (kAdd p 6<bytes>) ((plen - 6) * 1<bytes>)
                mtRxEth state0 e (14 + plen - 8) dec
            else state0.RxDrop <- state0.RxDrop + 1

let mtOnRxFrame (state0: MtState) (b: KPtr) (len: int) =
    let d1 = kRd32 b 4<bytes>
    let d2 = kRd32 b 8<bytes>
    let d3 = kRd32 b 12<bytes>
    let mutable o = 24
    let g4 = (d1 >>> 14) &&& 1
    let g1 = (d1 >>> 11) &&& 1
    let g2 = (d1 >>> 12) &&& 1
    let g3 = (d1 >>> 13) &&& 1
    o <- o + 16 * g4 + 16 * g1 + 8 * g2
    let rcpi = if g3 = 1 && o + 8 <= len then kRd8 b ((o + 4) * 1<bytes>) else 0
    o <- o + 8 * g3
    let rssi = if g3 = 1 then rcpi / 2 - 110 else -100
    let cv = (d3 >>> 8) &&& 0xFF
    let band = mtBandOfCh cv
    let chan = mtChOf cv
    let dec = if ((d1 >>> 16) &&& 0x1F) <> 0 && (d1 &&& (1 <<< 31)) <> 0 then 1 else 0
    let f = kAdd b ((o) * 1<bytes>)
    let flen = len - o
    state0.RxPkts <- state0.RxPkts + 1
    if flen > 0 then
        if (d2 &&& (1 <<< 13)) <> 0 then mtRxEth state0 f flen dec
        elif flen >= 24 then
            let ftype = (kRd8 f 0<bytes> >>> 2) &&& 3
            if ftype = 0 then mtRxMgmt state0 f flen band chan rssi dec
            elif ftype = 2 then mtRxData80211 state0 f flen dec

let mtOnRx2 (state0: MtState) (b: KPtr) (len: int) =
    let t = (kRd32 b 0<bytes> >>> 27) &&& 0x1F
    if t = 2 && len >= 24 then mtOnRxFrame state0 b len
    elif t = 6 && len >= 8 then mtOnTxFree state0 b len

// Reap one RX ring (kind 0 events, 2 frames); returns packets handled
let mtRxReap (state0: MtState) (ring: int) (d: KPtr) (bufs: KPtr) (n: int) (idx: int) =
    let mutable i = idx
    let mutable go = 1
    let mutable k = 0
    while go = 1 && k < n do
        let dd = kAdd d ((i * 16) * 1<bytes>)
        let ctrl = kRd32 dd 4<bytes>
        if ctrl &&& (1 <<< 31) = 0 then go <- 0
        else
            dmaRmb ()
            let len = (ctrl >>> 16) &&& 0x3FFF
            let b = kAdd bufs ((i * mtRxBuf) * 1<bytes>)
            if len > mtRxBuf || len < (if ring = 2 then 4 else 36) then state0.RxDrop <- state0.RxDrop + 1
            elif ring = 2 then mtOnRx2 state0 b len
            else mtOnEvent state0 b len
            mtDescSet dd (dmaOfKva b) (mtRxBuf <<< 16)
            dmaWmb ()
            mtW state0 (mtRxRing ring + 8) i
            i <- (i + 1) % n
            k <- k + 1
    i

let mtService (state0: MtState) =
    if not (state0.Serving && not state0.Activated) then
        let st = mtR state0 mtIntSta
        if st <> 0 && not ((int64 st &&& 0xFFFFFFFFL) = 0xFFFFFFFFL) then
            // Clear the nested wake source before its parent W1C. A pin
            // query is a command, so defer it until any waiter has unwound.
            if st &&& mtMcuInterrupt <> 0 then
                let sw = mtR state0 mtMcuCmd
                mtW state0 mtMcuCmd sw
                if sw &&& 1 <> 0 then state0.RefreshRadio <- true
            mtW state0 mtIntSta st
            state0.Irqs <- state0.Irqs + 1
        state0.Rx0Idx <- mtRxReap state0 0 state0.Rx0 state0.Rx0Buf mtRx0N state0.Rx0Idx
        state0.Rx4Idx <- mtRxReap state0 4 state0.Rx4 state0.Rx4Buf mtRx4N state0.Rx4Idx
        state0.Rx2Idx <- mtRxReap state0 2 state0.Rx2 state0.Rx2Buf mtRx2N state0.Rx2Idx
        // Scan control events arrive on a different DMA ring from management
        // MPDUs. Report completion only after forwarding the scan's last frames.
        if state0.ScanComplete then
            state0.ScanComplete <- false
            state0.Scanning <- 0
            if state0.StationAttached then wfDrvDone state0.Ports.Events state0.ScanCookie wfkScan 0 0

let private mtRxReady (ring: KPtr) (index: int) =
    kRd32 ring ((index * 16 + 4) * 1<bytes>) &&& (1 <<< 31) <> 0

let private mtPending (s: MtState) =
    if s.Serving && not s.Activated then false
    else
        let st = mtR s mtIntSta
        ((int64 st &&& 0xFFFFFFFFL) <> 0xFFFFFFFFL && st &&& mtIntMask <> 0) || mtRxReady s.Rx0 s.Rx0Idx ||
        mtRxReady s.Rx4 s.Rx4Idx || mtRxReady s.Rx2 s.Rx2Idx

let private mtWaitFor (state0: MtState) (deadline: Deadline) (cond: unit -> bool) =
    let irq = WaitIrq state0.Ports.Radio.Irq
    mtService state0
    while not (cond ()) && not (deadlinePassed deadline) do
        let delivered = not (mtPending state0) && syncUntil irq deadline = 1
        mtService state0
        if delivered then wfRearm state0.Ports.Radio
    if cond () then 1 else 0

let mtWaitUntil (state0: MtState) (ms: int) (cond: unit -> bool) =
    mtWaitFor state0 (deadlineInMs (int64 ms * 1L<ms>)) cond

// Command + wait for its response event; 1 = got it (payload at mtEvt + 36)
let mtCmd (state0: MtState) (cls: int) (cid: int) (setq: int) (len: int) =
    if state0.McuQuarantined || (state0.Serving && not state0.Activated) then 0
    else
        let seq = mtMcuSend state0 cls cid setq len
        let reply = mtWaitUntil state0 1000 (fun () -> state0.EvtSeq = seq)
        // UNI_EVENT_RESULT carries a status separate from the sequence number.
        let ok = reply = 1 && (cls <> mtUni ||
                                (state0.EvtLen >= 44 && state0.EvtEid = 1 &&
                                 kRd8 state0.Evt 36<bytes> = cid && kRd32 state0.Evt 40<bytes> = 0))
        if not ok then
            mtTag ()
            putS (if reply = 0 then "ERROR: no response to MCU command " else "ERROR: bad result for MCU command ")
            putd cls
            putc 47
            putx8 cid
            nl ()
            state0.Errors <- state0.Errors + 1
            if reply = 0 && state0.Serving && not state0.Resuming then
                state0.McuTimeouts <- state0.McuTimeouts + 1
                state0.McuQuarantined <- true
                mtTag ()
                putS "MCU command timeout; queue quarantined\n"
        if ok then 1 else 0

// Command without a response (CE SET)
let mtCmdNoWait (state0: MtState) (cls: int) (cid: int) (len: int) =
    if not state0.McuQuarantined && not (state0.Serving && not state0.Activated) then
        mtMcuSend state0 cls cid 1 len |> ignore
        mtService state0

// ---------------------------------------------------------------- firmware download
let mtEvtStatus (state0: MtState) = kRd8 state0.Evt 32<bytes>

// FW_SCATTER: len bytes at src on the FWDL ring, 4 KiB packets
let mtScatter (state0: MtState) (src: KPtr) (len: int) =
    let consumer () = mtR state0 (mtTxRing 16 + 12)
    let mutable off = 0
    let mutable ok = 1
    while off < len && ok = 1 do
        let n = min 4096 (len - off)
        let next = (state0.FwdlIdx + 1) % mtFwdlN
        if next = consumer () then ok <- mtWaitUntil state0 1000 (fun () -> next <> consumer ())
        if ok = 1 then
            state0.FwdlIdx <- mtTxPut state0 16 state0.Fwdl mtFwdlN state0.FwdlIdx (dmaOfKva (kAdd src (off * 1<bytes>))) n
            off <- off + n
    if ok = 1 then mtWaitUntil state0 1000 (fun () -> state0.FwdlIdx = consumer ()) else 0

// Download request (PATCH_START 0x05 / TARGET_ADDRESS_LEN 0x01) + data
let mtDlRegion (state0: MtState) (cid: int) (addr: int) (len: int) (mode: int) (src: KPtr) =
    mtBegin state0
    mtP32 state0 0 addr
    mtP32 state0 4 len
    mtP32 state0 8 mode
    if mtCmd state0 mtRom cid 3 12 = 0 then 0 else mtScatter state0 src len

let mtLoadPatch (state0: MtState) (h: int) =
    let p = bufAddrK (bufH h)
    let size = bufLen h
    if size < 0x60 then
        mtFail state0 "patch firmware image too small"
        0
    else
    mtBegin state0
    mtP32 state0 0 1
    if mtCmd state0 mtRom 0x10 3 4 = 0 then 0
    else
        let sem = mtEvtStatus state0
        if sem = 1 then
            mtTag ()
            putS "patch already applied\n"
            1
        elif sem <> 2 then
            mtFail state0 "patch semaphore busy"
            0
        else
            let n = mtRd32be (kAdd p 0x2c<bytes>)
            let maxSections = (size - 0x60) / 64
            let mutable ok = if n >= 0 && n <= maxSections then 1 else 0
            if ok = 0 then mtFail state0 "patch section count out of bounds"
            let hdrEnd = 0x60 + 64 * (if ok = 1 then n else 0)
            let mutable i = 0
            while i < n && ok = 1 do
                let s = kAdd p ((0x60 + 64 * i) * 1<bytes>)
                if (mtRd32be s &&& 0xFFFF) = 2 then
                    let offs = mtRd32be (kAdd s 4<bytes>)
                    let addr = mtRd32be (kAdd s 12<bytes>)
                    let len = mtRd32be (kAdd s 16<bytes>)
                    let key = mtRd32be (kAdd s 20<bytes>)
                    if offs < hdrEnd || offs > size || len < 0 || len > size - offs then
                        mtFail state0 "patch section bounds invalid"
                        ok <- 0
                    else
                        let enc = (key >>> 24) &&& 0xFF
                        let mode = (1 <<< 31) ||| (if enc = 1 then 1 ||| ((key &&& 3) <<< 1) ||| 8 elif enc = 2 then 0x40 ||| 9 else 0)
                        ok <- mtDlRegion state0 0x05 addr len mode (kAdd p ((offs) * 1<bytes>))
                i <- i + 1
            mtBegin state0
            if ok = 1 && mtCmd state0 mtRom 0x07 3 4 = 1 && mtEvtStatus state0 <> 0 then
                mtFail state0 "PATCH_FINISH status"
                ok <- 0
            mtBegin state0
            mtP32 state0 0 0
            mtCmd state0 mtRom 0x10 3 4 |> ignore
            mtTag ()
            putS "patch: "
            putd n
            putS " section(s)\n"
            ok

let mtLoadRam (state0: MtState) (h: int) =
    let p = bufAddrK (bufH h)
    let size = bufLen h
    if size < 36 then
        mtFail state0 "ram firmware image too small"
        0
    else
    let tr = kAdd p ((size - 36) * 1<bytes>)
    let n = kRd8 tr 2<bytes>
    let maxRegions = (size - 36) / 40
    if n < 0 || n > maxRegions then
        mtFail state0 "ram firmware trailer region count out of bounds"
        0
    else
    let payloadEnd = size - 36 - n * 40
    let mutable ok = 1
    let mutable off = 0
    let mutable opt = 0
    let mutable startAddr = 0
    let mutable dl = 0
    let mutable i = 0
    while i < n && ok = 1 do
        let r = kAdd tr (((-(n - i) * 40)) * 1<bytes>)
        let addr = kRd32 r 16<bytes>
        let len = kRd32 r 20<bytes>
        let fs = kRd8 r 24<bytes>
        if len < 0 || off < 0 || off > payloadEnd || len > payloadEnd - off then
            mtFail state0 "ram firmware region bounds invalid"
            ok <- 0
        else
            if fs &&& 0x40 = 0 then
                let mode = (1 <<< 31) ||| (if fs &&& 1 <> 0 then 9 else 0) ||| (if fs &&& 0x10 <> 0 then 0x40 else 0) ||| (((fs >>> 1) &&& 3) <<< 1)
                ok <- mtDlRegion state0 0x01 addr len mode (kAdd p ((off) * 1<bytes>))
                dl <- dl + 1
                if fs &&& 0x20 <> 0 then
                    opt <- 1
                    startAddr <- addr
            off <- off + len
            i <- i + 1
    if ok = 1 then
        mtBegin state0
        mtP32 state0 0 opt
        mtP32 state0 4 startAddr
        ok <- mtCmd state0 mtRom 0x02 3 8
    mtTag ()
    putS "ram: "
    putd dl
    putS " region(s) of "
    putd n
    nl ()
    ok

// ---------------------------------------------------------------- post-boot configuration
let mtNicCapab (state0: MtState) =
    mtBegin state0
    if mtCmd state0 mtCe 0x8a 1 0 = 1 && state0.EvtLen >= 40 then
        let p = kAdd state0.Evt 36<bytes>
        let cnt = kRd16 p 0<bytes>
        let mutable o = 4
        let mutable i = 0
        while i < cnt && o + 8 <= state0.EvtLen - 36 do
            let t = kRd32 p ((o) * 1<bytes>)
            let l = kRd32 p ((o + 4) * 1<bytes>)
            if l < 0 || l > state0.EvtLen - 44 - o then i <- cnt
            else
                if t = 7 && l >= 6 then
                    state0.MacLo <- macLoAt (kAdd p ((o + 8) * 1<bytes>))
                    state0.MacHi <- macHiAt (kAdd p ((o + 8) * 1<bytes>))
                o <- o + 8 + l
                i <- i + 1
    if (state0.MacLo = 0 && state0.MacHi = 0) || state0.MacLo &&& 1 <> 0 then mtFail state0 "no valid MAC in NIC capabilities"

let mtRfPin (state0: MtState) (action: int) =
    mtBegin state0
    mtP8 state0 0 action
    if mtCmd state0 mtExt 0xbd 1 8 = 1 && state0.EvtLen >= 37 then
        if kRd8 state0.Evt 36<bytes> = 1 then 0 else 1
    else state0.Rfkill

let mtDevInfo (state0: MtState) (active: int) =
    mtBegin state0
    mtP16 state0 4 0
    mtP16 state0 6 12
    mtP8 state0 8 active
    mtPMac state0 10 state0.MacLo state0.MacHi
    mtCmd state0 mtUni 0x01 1 16

// BSS_INFO BASIC (+ RLM when chan > 0)
let mtBssInfo (state0: MtState) (connected: int) (withRlm: int) =
    mtBegin state0
    mtP8 state0 0 0
    let b = 4
    mtP16 state0 b 0
    mtP16 state0 (b + 2) 32
    mtP8 state0 (b + 4) 1
    mtP32 state0 (b + 8) 0x10001
    mtP8 state0 (b + 12) (if connected = 1 then 0 else 1)
    mtPMac state0 (b + 14) state0.BssidLo state0.BssidHi
    mtP16 state0 (b + 20) mtBcWcid
    mtP16 state0 (b + 22) state0.Bi
    mtP8 state0 (b + 24) state0.Dtim
    mtP16 state0 (b + 26) (if state0.LinkUp = 1 || connected = 1 then mtApWcid else mtBcWcid)
    let mutable len = 36
    if withRlm = 1 then
        let r = 36
        mtP16 state0 r 2
        mtP16 state0 (r + 2) 16
        mtP8 state0 (r + 4) state0.Chan
        mtP8 state0 (r + 5) state0.Chan
        mtP8 state0 (r + 7) 0
        mtP8 state0 (r + 8) 1
        mtP8 state0 (r + 9) 1
        mtP8 state0 (r + 13) state0.Band
        len <- 52
    if connected = 1 then
        // BCNFT: beacon tracking (beacon loss, PS)
        mtP16 state0 len 22
        mtP16 state0 (len + 2) 8
        mtP16 state0 (len + 4) state0.Bi
        mtP8 state0 (len + 6) state0.Dtim
        len <- len + 8
    mtCmd state0 mtUni 0x02 1 len

let mtBoot (state0: MtState) =
    mtFwOwn state0 |> ignore
    if mtDrvOwn state0 = 0 then mtFail state0 "driver own"
    let chip = mtRChip state0 0x70010200
    let rev = mtRChip state0 0x70010204
    mtTag ()
    putS "chip "
    putx16 (chip &&& 0xFFFF)
    putS " rev "
    putx16 (rev &&& 0xFFFF)
    nl ()
    if mtWfsysReset state0 = 0 then mtFail state0 "WFSYS reset"
    mtW state0 mtIntEna 0
    mtW state0 mtPcieIntEna 0xff
    mtDmaInit state0
    mtResetL0 state0
    let firmware = fwClientOpen state0.Ports.Firmware
    let ph = fwLoad firmware "mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin" 120000000
    let rh = fwLoad firmware "mediatek/WIFI_RAM_CODE_MT7922_1.bin" 120000000
    fwClosePort state0.Ports.Firmware
    let ready =
        if ph <= 0 || rh <= 0 then
            mtFail state0 "firmware files missing on the ESP"
            false
        elif mtLoadPatch state0 ph = 0 then
            mtFail state0 "patch download"
            false
        elif mtLoadRam state0 rh = 0 then
            mtFail state0 "RAM download"
            false
        elif mtSettle state0 mtConnMisc 3 3 1500 = 0 then
            mtFail state0 "firmware not ready (CONN_ON_MISC)"
            false
        else true
    // A failed download can leave a descriptor referring to the firmware
    // buffer. Keep the process and those references alive until DMA retires.
    if not ready && mtR state0 (mtTxRing 16 + 12) <> state0.FwdlIdx then
        mtTag ()
        putS "waiting for firmware DMA retirement\n"
        mtWaitFor state0 deadlineNever (fun () -> mtR state0 (mtTxRing 16 + 12) = state0.FwdlIdx) |> ignore
    if not ready then
        if ph > 0 then bufRelease ph
        if rh > 0 then bufRelease rh
        mtW state0 mtIntEna 0
        mtW state0 mtPcieIntEna 0
        mtW state0 mtGloCfg (mtR state0 mtGloCfg &&& ~~~5)
        0
    else
        // Retain owned firmware image handles for bounded MCU-wedge recovery
        // (same pattern as iwl.fs retaining FwBuf after closing FwPort).
        state0.PatchBuf <- ph
        state0.RamBuf <- rh
        state0.Running <- 1
        state0.Activated <- true
        mtTag ()
        putS "firmware running\n"
        mtNicCapab state0
        // MAC init + radio
        mtBegin state0
        mtP8 state0 0 1
        mtCmd state0 mtExt 0x46 1 4 |> ignore
        // RADIO_ON_OFF_CTRL: the radio is off after the WFSYS reset until the host turns it on
        mtBegin state0
        mtP8 state0 0 2
        mtCmd state0 mtExt 0x05 1 4 |> ignore
        state0.Rfkill <- mtRfPin state0 0
        mtDevInfo state0 1 |> ignore
        mtBssInfo state0 0 0 |> ignore
        mtTag ()
        putS "mac "
        putMac state0.MacLo state0.MacHi
        putS (if state0.Rfkill = 1 then " rfkill ON\n" else " radio on\n")
        if state0.Errors = 0 then 1 else 0

// ---------------------------------------------------------------- scan (CE START_HW_SCAN, 1186 B)
let mtScanChan (state0: MtState) (n: int) (band: int) (ch: int) =
    // channels[32] @160, then ext_channels[32] @830; band 1 2.4 / 2 5 / 3 6 GHz
    let o = if n < 32 then 160 + 2 * n else 830 + 2 * (n - 32)
    mtP8 state0 o (if band = wfBand2 then 1 elif band = wfBand5 then 2 else 3)
    mtP8 state0 (o + 1) ch

let mtScanStart (state0: MtState) (bands: int) (ssid: KPtr) (ssidLen: int) =
    mtBegin state0
    kZero state0.Scratch 1200<bytes>
    state0.ScanToken <- (state0.ScanToken + 1) &&& 0x7F
    mtP8 state0 0 state0.ScanToken
    mtP8 state0 1 0
    mtP8 state0 2 1
    mtP8 state0 7 1
    if ssidLen > 0 then
        mtP8 state0 3 4
        mtP8 state0 4 1
        mtP32 state0 8 ssidLen
        kCopy (kAdd state0.Scratch 12<bytes>) ssid ((ssidLen) * 1<bytes>)
    else mtP8 state0 3 1
    let mutable n = 0
    if bands &&& wfCapBand2 <> 0 then
        let mutable c = 1
        while c <= 13 do
            mtScanChan state0 n wfBand2 c
            n <- n + 1
            c <- c + 1
    if bands &&& wfCapBand5 <> 0 then
        let mutable c = 36
        while c <= 165 do
            mtScanChan state0 n wfBand5 c
            n <- n + 1
            c <- c + 4
            if c = 68 then c <- 100
            if c = 148 then c <- 149
    if bands &&& wfCapBand6 <> 0 then
        let mutable c = 5
        while c <= 229 do
            mtScanChan state0 n wfBand6 c
            n <- n + 1
            c <- c + 16
    mtP8 state0 158 4
    mtP8 state0 159 (if n > 32 then 32 else n)
    mtP8 state0 826 (if n > 32 then n - 32 else 0)
    // probe request IEs: supported rates (2.4 GHz set; the firmware adapts per band)
    let r = [| 1; 8; 0x82; 0x84; 0x8b; 0x96; 0x0c; 0x12; 0x18; 0x24; 50; 4; 0x30; 0x48; 0x60; 0x6c |]
    let mutable i = 0
    while i < Array.length r do
        mtP8 state0 (226 + i) r.[i]
        i <- i + 1
    mtP16 state0 224 (Array.length r)
    let mutable k = 0
    while k < 6 do
        mtP8 state0 (1110 + k) 0xFF
        k <- k + 1
    state0.Scanning <- 1
    mtCmdNoWait state0 mtCe 0x03 1186
    1

// ---------------------------------------------------------------- station
// STA_REC for wcid: BASIC (+ WTBL generic/hdr_trans when full = 1)
let mtStaRec (state0: MtState) (wcid: int) (connType: int) (state: int) (aid: int) (lo: int) (hi: int) (full: int) =
    mtBegin state0
    mtP8 state0 0 0
    mtP8 state0 1 (wcid &&& 0xFF)
    mtP16 state0 2 (if full = 1 then 2 else 1)
    mtP8 state0 4 1
    mtP8 state0 6 ((wcid >>> 8) &&& 0xFF)
    let b = 8
    mtP16 state0 b 0
    mtP16 state0 (b + 2) 20
    mtP32 state0 (b + 4) connType
    mtP8 state0 (b + 8) state
    mtP8 state0 (b + 9) 0
    mtP16 state0 (b + 10) aid
    mtPMac state0 (b + 12) lo hi
    let mutable len = 28
    if full = 1 then
        let w = 28
        // WTBL {tag 13, len} + req hdr {wlan_lo, op 1, tlv_num 2, wlan_hi}
        mtP16 state0 w 13
        mtP16 state0 (w + 2) (4 + 8 + 20 + 8)
        mtP8 state0 (w + 4) (wcid &&& 0xFF)
        mtP8 state0 (w + 5) 1
        mtP16 state0 (w + 6) 2
        mtP8 state0 (w + 8) ((wcid >>> 8) &&& 0xFF)
        let g = w + 12
        mtP16 state0 g 0
        mtP16 state0 (g + 2) 20
        mtPMac state0 (g + 4) lo hi
        let t = g + 20
        mtP16 state0 t 6
        mtP16 state0 (t + 2) 8
        mtP8 state0 (t + 4) 1
        mtP8 state0 (t + 5) 0
        mtP8 state0 (t + 6) 0
        len <- t + 8
    mtCmd state0 mtUni 0x03 1 len

let mtStaState (state0: MtState) (assocState: int) =
    // STATE tag 7 {flags, state @+8} on the AP wcid
    mtBegin state0
    mtP8 state0 1 mtApWcid
    mtP16 state0 2 1
    mtP8 state0 4 1
    mtP16 state0 8 7
    mtP16 state0 10 16
    mtP8 state0 16 assocState
    mtCmd state0 mtUni 0x03 1 24

let mtRoc (state0: MtState) (acquire: int) =
    mtBegin state0
    if acquire = 1 then state0.RocToken <- (state0.RocToken + 1) &&& 0xFF
    if acquire = 1 then
        mtP16 state0 4 0
        mtP16 state0 6 24
        mtP8 state0 8 0
        mtP8 state0 9 state0.RocToken
        mtP8 state0 10 state0.Chan
        mtP8 state0 12 (if state0.Band = wfBand2 then 1 elif state0.Band = wfBand5 then 2 else 3)
        mtP8 state0 14 state0.Chan
        mtP8 state0 19 0
        mtP32 state0 20 1000
        mtP8 state0 24 0xff
        state0.RocGranted <- 0
        state0.RocRequested <- true
        if mtCmd state0 mtUni 0x27 1 28 = 0 then 0
        elif mtWaitUntil state0 1000 (fun () -> state0.RocGranted <> 0) = 1 && state0.RocGranted = 1 then 1
        else 0
    else
        mtP16 state0 4 1
        mtP16 state0 6 8
        mtP8 state0 8 0
        mtP8 state0 9 state0.RocToken
        mtP8 state0 10 0xff
        state0.RocRequested <- false
        mtCmd state0 mtUni 0x27 1 12

let private mtMacPower (state0: MtState) (enable: bool) =
    // BSS_INFO PS TLV 21: dynamic mode after authorization, awake during join.
    mtBegin state0
    mtP16 state0 4 21
    mtP16 state0 6 8
    mtP8 state0 8 (if enable then 2 else 0)
    mtCmd state0 mtUni 0x02 1 12

let private mtDropKeys (state0: MtState) (wcid: int) =
    // KEY_V2 DISABLE_KEY removes the previous BSS's slot before WCID reuse.
    mtBegin state0
    mtP8 state0 1 wcid
    mtP16 state0 2 1
    mtP8 state0 4 1
    mtP16 state0 8 17
    mtP16 state0 10 8
    mtP8 state0 12 1
    mtCmd state0 mtUni 0x03 1 16 |> ignore

let mtLeaveNow (state0: MtState) (keepLink: int) =
    if state0.LinkUp = 1 then
        state0.Port <- 0
        if state0.RocRequested then mtRoc state0 0 |> ignore
        if state0.Assoc || state0.Ptk <> 0 then
            if state0.PowerSave then mtMacPower state0 false |> ignore
            mtDropKeys state0 mtApWcid
            mtDropKeys state0 mtBcWcid
            mtStaRec state0 mtBcWcid 0x10020 0 0 state0.MacLo state0.MacHi 0 |> ignore
        state0.Assoc <- false
        state0.Ptk <- 0
        mtStaRec state0 mtApWcid 0x10002 0 0 state0.BssidLo state0.BssidHi 0 |> ignore
        state0.BssidLo <- 0
        state0.BssidHi <- 0
        state0.LinkUp <- 0
        mtBssInfo state0 0 0 |> ignore
    if state0.NdEvt <> 0 && keepLink = 0 then wfLinkChange state0.Notices 0

let mtJoin (state0: MtState) (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) =
    mtLeaveNow state0 1
    state0.Band <- band
    state0.Chan <- chan
    state0.Bi <- (if bi > 0 then bi else 100)
    state0.Dtim <- (if dtim > 0 then dtim else 1)
    state0.BssidLo <- lo
    state0.BssidHi <- hi
    state0.TxSeq <- 0
    if mtStaRec state0 mtApWcid 0x10002 1 0 lo hi 1 = 0 then 5
    else
        state0.LinkUp <- 1
        if mtBssInfo state0 0 1 = 1 && mtRoc state0 1 = 1 then 0
        else
            mtLeaveNow state0 0
            5

// ---------------------------------------------------------------- controller recovery (parity with iwl.fs)
let private mtMaxMcuRecovery = 2

let private mtTxRetire (state0: MtState) =
    if not (kIsNull state0.TxTok) then
        for tok in 1 .. 255 do
            let h = int (kRd64 state0.TxTok ((tok * 8) * 1<bytes>))
            if h > 0 then bufRelease h
        kZero state0.TxTok 4096<bytes>
    state0.TxFree <- 0

let private mtPowerDown (state0: MtState) =
    let mutable dmaIdle = true
    if state0.Activated then
        mtW state0 mtIntEna 0
        mtW state0 mtPcieIntEna 0
        mtW state0 mtGloCfg (mtR state0 mtGloCfg &&& ~~~5)
        // Poll TX_DMA_BUSY (bit 1) and RX_DMA_BUSY (bit 3) before retiring DMA buffers.
        if mtSettle state0 mtGloCfg 0xA 0 100 = 0 then
            dmaIdle <- mtWfsysReset state0 = 1
        mtW state0 mtIntSta -1
        state0.Activated <- false
    if dmaIdle then mtTxRetire state0
    else mtFail state0 "DMA remained busy during powerdown; retaining TX buffers"
    state0.Running <- 0
    state0.LinkUp <- 0
    state0.Assoc <- false
    state0.Port <- 0
    state0.Ptk <- 0
    state0.BssidLo <- 0
    state0.BssidHi <- 0
    state0.Scanning <- 0
    state0.ScanComplete <- false
    state0.RocRequested <- false
    state0.RocGranted <- 0
    state0.PowerSave <- false
    state0.Tx0Idx <- 0
    state0.FwdlIdx <- 0
    state0.McuIdx <- 0
    state0.Seq <- 0
    state0.EvtSeq <- -1
    state0.EvtLen <- 0
    state0.EvtEid <- 0
    state0.Rx0Idx <- 0
    state0.Rx4Idx <- 0
    state0.Rx2Idx <- 0
    state0.McuQuarantined <- false
    if not (kIsNull state0.McuBuf) then kZero state0.McuBuf ((mtMcuN * 4096) * 1<bytes>)
    if not (kIsNull state0.Scratch) then kZero state0.Scratch 4096<bytes>
    if not (kIsNull state0.Evt) then kZero state0.Evt 4096<bytes>
    mtTag ()
    putS "radio stopped\n"

let private mtRestartFw (state0: MtState) =
    if state0.PatchBuf <= 0 || state0.RamBuf <= 0 then
        state0.ResumeFailed <- true
        mtFail state0 "no retained firmware image for recovery"
        false
    else
        let macLo = state0.MacLo
        let macHi = state0.MacHi
        let errs = state0.Errors
        state0.Resuming <- true
        mtFwOwn state0 |> ignore
        let mutable ok = mtDrvOwn state0 = 1
        if ok then ok <- mtWfsysReset state0 = 1
        if ok then
            mtW state0 mtIntEna 0
            mtW state0 mtPcieIntEna 0xff
            mtDmaInit state0
            // Mark Activated as soon as WFDMA rings are re-armed so mtService
            // reaps ROM download replies (RX0) during mtLoadPatch/mtLoadRam and
            // mtPowerDown disables DMA/IRQs if reload fails.
            state0.Activated <- true
            mtResetL0 state0
            ok <- mtLoadPatch state0 state0.PatchBuf = 1 &&
                  mtLoadRam state0 state0.RamBuf = 1 &&
                  mtSettle state0 mtConnMisc 3 3 1500 = 1
        if ok then
            state0.Running <- 1
            mtNicCapab state0
            ok <- state0.MacLo = macLo && state0.MacHi = macHi && state0.Errors = errs
        if ok then
            mtBegin state0
            mtP8 state0 0 1
            ok <- mtCmd state0 mtExt 0x46 1 4 = 1
        if ok then
            mtBegin state0
            mtP8 state0 0 2
            ok <- mtCmd state0 mtExt 0x05 1 4 = 1
        let prevRf = state0.Rfkill
        if ok then
            state0.Rfkill <- mtRfPin state0 0
            ok <- mtDevInfo state0 1 = 1 && mtBssInfo state0 0 0 = 1 && state0.Errors = errs
        state0.Resuming <- false
        if ok && state0.Rfkill = 0 then
            state0.ResumeFailed <- false
            mtTag ()
            putS "controller recovered\n"
            if prevRf = 1 && state0.StationAttached then wfRadioChange state0.Notices 0
            true
        elif ok && state0.Rfkill = 1 then
            // Keep the MCU active to receive platform wake notifications.
            state0.ResumeFailed <- false
            if prevRf = 0 then
                state0.McuRecoveryAttempts <- 0
                mtTag ()
                putS "rfkill ON\n"
                if state0.StationAttached then wfRadioChange state0.Notices 1
            false
        else
            state0.MacLo <- macLo
            state0.MacHi <- macHi
            mtPowerDown state0
            state0.ResumeFailed <- true
            mtFail state0 "radio resume failed"
            false

let private mtRecoverMcu (state0: MtState) =
    if not state0.McuQuarantined then true
    elif state0.ResumeFailed || state0.McuRecoveryAttempts >= mtMaxMcuRecovery then false
    else
        state0.McuRecoveryAttempts <- state0.McuRecoveryAttempts + 1
        mtTag ()
        putS "MCU queue quarantined; recovering controller ("
        putd state0.McuRecoveryAttempts
        putS ")\n"
        mtPowerDown state0
        mtRestartFw state0

let private mtJoinWithRecovery (state0: MtState) (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) =
    if state0.McuQuarantined && not (mtRecoverMcu state0) then
        if state0.Rfkill = 1 then 132 else 5
    elif not state0.Activated then 5
    else
        let rc = mtJoin state0 band chan bi dtim lo hi
        if rc = 0 then
            state0.McuRecoveryAttempts <- 0
            0
        elif rc = 5 && state0.McuQuarantined then
            if mtRecoverMcu state0 then
                let rc2 = mtJoin state0 band chan bi dtim lo hi
                if rc2 = 0 then state0.McuRecoveryAttempts <- 0
                rc2
            elif state0.Rfkill = 1 then 132
            else 5
        else rc

let mtSetAssoc (state0: MtState) (assoc: int) (aid: int) =
    let next = if assoc = 1 then 2 else 1
    if state0.LinkUp = 0 then 107
    else
        if assoc = 0 then
            state0.Port <- 0
            state0.Assoc <- false
            mtMacPower state0 false |> ignore
        if mtStaRec state0 mtApWcid 0x10002 next aid state0.BssidLo state0.BssidHi 1 = 0 ||
           mtStaState state0 next = 0 || mtBssInfo state0 assoc 1 = 0 then 5
        elif mtStaRec state0 mtBcWcid 0x10020 assoc 0 state0.MacLo state0.MacHi 0 = 0 ||
             mtMacPower state0 false = 0 || (state0.RocRequested && mtRoc state0 0 = 0) then 5
        else
            state0.Assoc <- assoc = 1
            0

// KEY_V2 on wcid; CCMP 5 / GCMP 7
let mtKey (state0: MtState) (wcid: int) (cipher: int) (idx: int) (key: KPtr) (klen: int) (del: int) =
    if klen < 0 || klen > 32 then 0
    elif cipher <> wfCipherCcmp && cipher <> wfCipherGcmp then 0
    else
    mtBegin state0
    mtP8 state0 1 wcid
    mtP16 state0 2 1
    mtP8 state0 4 1
    mtP16 state0 8 17
    mtP16 state0 10 (8 + 36)
    mtP8 state0 12 (if del = 1 then 1 else 0)
    mtP8 state0 13 1
    mtP8 state0 16 (if cipher = wfCipherGcmp then 7 else 5)
    mtP8 state0 17 36
    mtP8 state0 18 idx
    mtP8 state0 19 klen
    kCopy (kAdd state0.Scratch 20<bytes>) key ((klen) * 1<bytes>)
    let slot = state0.McuIdx
    let ok = mtCmd state0 mtUni 0x03 1 52
    kZero state0.Scratch 52<bytes>
    if ok = 1 then kZero (kAdd state0.McuBuf ((slot * 4096 + 48) * 1<bytes>)) 52<bytes>
    ok

let mtSecKey (state0: MtState) (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) =
    if flags &&& wfKeyIgtk <> 0 then 95                   // BIP is verified by the station
    else
        let wcid = if flags &&& wfKeyGroup <> 0 then mtBcWcid else mtApWcid
        let del = flags &&& wfKeyDel <> 0
        let ok = mtKey state0 wcid cipher idx key klen (if del then 1 else 0)
        if ok = 1 && flags &&& wfKeyPairwise <> 0 then
            state0.Ptk <- if del then 0 else 1
        if ok = 1 then 0 else 1

// ---------------------------------------------------------------- TX (ring 0, TXD + TXP)
let mtTxFrame (state0: MtState) (fmt: int) (f: KPtr) (len: int) (h: int) (cookie: int) (mgmt: int) (protect: int) =
    let fDma = dmaOfKva f
    let fHi = dmaHi32 fDma
    let nextTx = (state0.Tx0Idx + 1) % mtTxDataN
    let txDidx = if state0.Activated then mtR state0 (mtTxRing 0 + 12) % mtTxDataN else nextTx
    if not state0.Activated || state0.McuQuarantined || len <= 0 || len > 0x7FFF ||
       fHi < 0 || fHi > 0xF || nextTx = txDidx then
        if h > 0 then bufRelease h
        0
    else
        let mutable tok = 0
        let mutable i = 1
        while tok = 0 && i < 256 do
            if kRd64 state0.TxTok ((i * 8) * 1<bytes>) = 0L then tok <- i
            i <- i + 1
        if tok = 0 then
            if h > 0 then bufRelease h
            0
        else
            let slot = state0.Tx0Idx
            let t = kAdd state0.Tx0Buf ((slot * 128) * 1<bytes>)
            kZero t 64<bytes>
            let q = if mgmt = 1 then 0x10 else 0
            kWr32 t 0<bytes> ((len + 32) ||| (q <<< 25))
            let hl = if fmt = 2 then 24 else 0
            kWr32 t 4<bytes> (mtApWcid ||| (fmt <<< 16) ||| ((hl / 2) <<< 11) ||| (if fmt = 0 then 1 <<< 15 else 0) ||| (1 <<< 31))
            if mgmt = 1 then
                let fc = kRd8 f 0<bytes>
                kWr32 t 8<bytes> ((1 <<< 31) ||| (((fc >>> 2) &&& 3) <<< 4) ||| ((fc >>> 4) &&& 0xF))
                kWr32 t 24<bytes> ((if state0.Band = wfBand2 then 0 else 0x4b) <<< 16)
            kWr32 t 12<bytes> ((if protect = 1 then 2 else 0) ||| (15 <<< 11))
            kWr16 t 32<bytes> (tok ||| 0x8000)
            kWr32 t 40<bytes> (dmaLo32 fDma)
            // TXP buf_len[11:0] + high address bits [15:12] in len word (36-bit DMA addr)
            kWr16 t 44<bytes> (len ||| 0x8000)
            kWr16 t 46<bytes> (fHi &&& 0xF)
            dmaWmb ()
            kWr64 state0.TxTok ((tok * 8) * 1<bytes>) (int64 (if h > 0 then h else -1))
            kWr64 state0.TxTok ((2048 + tok * 8) * 1<bytes>) (int64 cookie)
            state0.TxFree <- state0.TxFree + 1
            state0.Tx0Idx <- mtTxPut state0 0 state0.Tx0 mtTxDataN slot (dmaOfKva t) 64
            1

let mtTxMgmt (state0: MtState) (h: int) (f: KPtr) (len: int) (cookie: int) (protect: int) =
    if not state0.Activated || state0.McuQuarantined then
        if h > 0 then bufRelease h
        0
    else
        if protect = 1 then kWr8 f 1<bytes> (kRd8 f 1<bytes> ||| 0x40)
        // the model numbers only QoS data: give non-QoS frames a sequence number
        kWr16 f 22<bytes> ((state0.TxSeq &&& 0xFFF) <<< 4)
        state0.TxSeq <- state0.TxSeq + 1
        mtTxFrame state0 2 f len h cookie 1 protect

// ---------------------------------------------------------------- serving wlan + the stack
let private mtCancelScan (state0: MtState) =
    if state0.Scanning = 1 then
        state0.Scanning <- 0
        state0.ScanComplete <- false
        mtBegin state0
        mtP8 state0 0 state0.ScanToken
        mtCmdNoWait state0 mtCe 0x1b 4

let mtOnCmd (state0: MtState) (h: int) =
    let k = wfKind h
    let b = wfBody h
    if state0.Rfkill = 1 then
        let c = kStruct<WfCookie> b
        if k = wfkSetKey then kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone state0.Ports.Events c.cookie k 132 0
        bufRelease h
    elif k = wfkScan then
        let m = kStruct<WfScan> b
        let cookie = m.cookie
        if not (wfFits h m.ssidLen) || m.ssidLen > 32 then wfDrvDone state0.Ports.Events cookie k 22 0
        elif state0.McuQuarantined && not (mtRecoverMcu state0) then
            wfDrvDone state0.Ports.Events cookie k (if state0.Rfkill = 1 then 132 else 5) 0
        elif not state0.Activated then wfDrvDone state0.Ports.Events cookie k 5 0
        elif state0.Scanning = 1 then wfDrvDone state0.Ports.Events cookie k 16 0
        else
            state0.ScanCookie <- cookie
            let bands = if m.bands = 0 then wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 else m.bands
            mtScanStart state0 bands (wfTailAddr h) m.ssidLen |> ignore
        bufRelease h
    elif k = wfkScanAbort then
        let c = kStruct<WfCookie> b
        if c.arg = state0.ScanCookie then mtCancelScan state0
        wfDrvDone state0.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        let st = mtJoinWithRecovery state0 j.band j.chan j.beaconInt j.dtim j.bssidLo j.bssidHi
        wfDrvDone state0.Ports.Events j.cookie k st 0
        bufRelease h
    elif k = wfkTxMgmt then
        let t = kStruct<WfTxMgmt> b
        let cookie = t.cookie
        let len = t.len
        if len < 24 || not (wfFits h len) || (t.protect = 1 && state0.Ptk = 0) then
            bufRelease h
            wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
        else
            let f = wfTailAddr h
            let prot = if t.protect = 1 && state0.Ptk = 1 then 1 else 0
            if mtTxMgmt state0 h f len cookie prot = 0 then
                wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
    elif k = wfkTxEapol then
        let e = kStruct<WfEapol> b
        let cookie = e.cookie
        if e.len < 14 || not (wfFits h e.len) || state0.LinkUp = 0 then
            bufRelease h
            wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
        elif mtTxFrame state0 0 (wfTailAddr h) e.len h cookie 0 state0.Ptk = 0 then
            wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
    elif k = wfkAssoc then
        let m = kStruct<WfAssoc> b
        let st = mtSetAssoc state0 m.assoc m.aid
        wfDrvDone state0.Ports.Events m.cookie k st 0
        bufRelease h
    elif k = wfkSetKey then
        let m = kStruct<WfSetKey> b
        let st = if m.keyLen = 16 && wfFits h m.keyLen then mtSecKey state0 m.cipher m.keyIdx m.flags (wfTailAddr h) m.keyLen else 22
        kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone state0.Ports.Events m.cookie k st m.flags
        bufRelease h
    elif k = wfkPort then
        let c = kStruct<WfCookie> b
        let ready = c.arg = 0 || (not state0.McuQuarantined && state0.Assoc && (not state0.PowerSave || mtMacPower state0 true = 1))
        if ready then
            state0.Port <- c.arg
            if state0.NdEvt <> 0 then wfLinkChange state0.Notices c.arg
        wfDrvDone state0.Ports.Events c.cookie k (if ready then 0 else 5) 0
        bufRelease h
    elif k = wfkLeave then
        let c = kStruct<WfCookie> b
        mtLeaveNow state0 c.arg
        wfDrvDone state0.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = kStruct<WfCookie> b
        let st =
            if c.arg <> 0 && c.arg <> 1 then 22
            elif state0.Port <> 1 then 107
            elif mtMacPower state0 (c.arg = 1) = 0 then 5
            else 0
        if st = 0 then state0.PowerSave <- c.arg = 1
        wfDrvDone state0.Ports.Events c.cookie k st 0
        bufRelease h
    else bufRelease h

let mtOnNdTx (state0: MtState) (h: int) =
    let len = bufLen h
    if state0.Port = 0 || len < 14 || len > 1514 then
        state0.TxDrop <- state0.TxDrop + 1
        bufRelease h
    elif mtTxFrame state0 0 (ndFrameK h) len h 0 0 state0.Ptk = 0 then state0.TxDrop <- state0.TxDrop + 1

// Wraps are pure (they only stash the handle): work that wakes other procs runs after sync
let private mtEvent (state0: MtState) =
    let network = Choose(Wrap(Recv state0.NdTx, fun h -> state0.PendH <- h; 4),
                         Wrap(Recv state0.NdCtl, fun _ -> 0))
    if state0.StationAttached then
        Choose(Wrap(endpointRecvEvent state0.Ports.Commands, fun h -> state0.PendH <- h; 3), network)
    else network

// WF_RF_PIN_CTRL is request/reply only. Sample on a wake or a control
// transition, not on every packet (or on our own MCU reply interrupt).
let private mtRefreshRadio (state0: MtState) =
    state0.RefreshRadio <- false
    if state0.McuQuarantined && state0.Rfkill = 1 && state0.Activated && not state0.ResumeFailed then
        mtRecoverMcu state0 |> ignore
    elif not state0.McuQuarantined && state0.Activated then
        let rk = mtRfPin state0 1
        if state0.McuQuarantined then
            // The pin change may have been the last possible wake. Don't
            // strand a blocked station waiting for an unrelated request.
            if state0.Port = 1 then
                wfLinkChange state0.Notices 0
                state0.Notices.Lost <- true
            mtRecoverMcu state0 |> ignore
        elif rk <> state0.Rfkill then
            state0.Rfkill <- rk
            state0.McuRecoveryAttempts <- 0
            state0.ResumeFailed <- false
            mtTag ()
            putS (if rk = 1 then "rfkill ON\n" else "rfkill off\n")
            if rk = 1 then
                mtCancelScan state0
                mtLeaveNow state0 0
            if state0.StationAttached then wfRadioChange state0.Notices rk

let private mtDispatch (state0: MtState) (r: int) =
    if r = 3 then
        if state0.PendH = ENDPOINT_CLOSED then
            state0.StationAttached <- false
            mtLeaveNow state0 0
        elif wfTake state0.Ports.Commands state0.PendH then
            let h = state0.PendH
            if wfValid h then
                let k = wfKind h
                if k = wfkRefreshRadio || k = wfkScan || k = wfkJoin || k = wfkPs then mtRefreshRadio state0
                if k = wfkRefreshRadio then bufRelease h else mtOnCmd state0 h
            else bufRelease h
    elif r = 4 && state0.PendH > 0 && bufTake state0.PendH = 1 then mtOnNdTx state0 state0.PendH

let private mtServe (state0: MtState) =
    state0.NdTx <- ringCreate 256
    state0.NdRx <- ringCreate 256
    state0.NdCtl <- ringCreate 16
    state0.NdEvt <- ringCreate 16
    let caps = wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 ||| wfCapPmf ||| wfCapHwCrypto ||| wfCapFwBeaconLoss ||| wfCapPs
    let registered = ndDrvRegister state0.Ports.Network ndKindWifi 0 1500 state0.Ports.Radio.Bdf
                                  state0.MacLo state0.MacHi state0.NdTx state0.NdRx state0.NdCtl state0.NdEvt
    if registered = 1 then
        state0.Serving <- true
        state0.StationAttached <- wfDrvRegister state0.Ports.Events wfChipMt caps state0.MacLo state0.MacHi state0.Rfkill = 1
        mtTag ()
        putS "serving wlan + netdev\n"
        let irq = Wrap(WaitIrq state0.Ports.Radio.Irq, fun _ -> 2)
        let mutable requests = mtEvent state0
        let mutable evt = Choose(irq, requests)
        let mutable selected = NOT_READY
        while true do
            mtService state0
            if selected = 2 then wfRearm state0.Ports.Radio
            if state0.RefreshRadio then mtRefreshRadio state0
            let attached = state0.StationAttached
            let r = if selected = 2 || selected = NOT_READY then trySync requests else selected
            mtDispatch state0 r
            if attached && not state0.StationAttached then
                requests <- mtEvent state0
                evt <- Choose(irq, requests)
            let wait = wfNoticeEvent state0.Notices state0.NdEvt state0.Ports.Events state0.StationAttached evt
            selected <- if state0.RefreshRadio || mtPending state0 then NOT_READY else syncUntil wait deadlineNever
    else
        ringFree state0.NdTx
        ringFree state0.NdRx
        ringFree state0.NdCtl
        ringFree state0.NdEvt
        mtTag ()
        putS "netdev registration rejected\n"

let mtMain (ports: WfDriverPorts) =
    bufCapStrict ()
    if wfBindIrq ports then
        let state0 = newMtState ports
        mtTag ()
        putS "dev 14c3:0616\n"
        if mtBoot state0 = 0 then
            mtTag ()
            putS "bring-up FAILED\n"
        else mtServe state0
        mtPowerDown state0
        wfUnbind ports.Radio
