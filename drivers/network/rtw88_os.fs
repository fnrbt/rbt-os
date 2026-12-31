[<AutoOpen>]
module Rtw88Os

// ============================================================================
// RBT-OS Wi-Fi driver proc for Realtek RTL8822BE (10ec:b822).
//
// Wraps the pure-F# hardware driver core (drivers/network/rtw88.fs) with
// RBT-OS BAR2 MMIO, contiguous DMA pages, fwclient ("rtw88/rtw8822b_fw.bin"),
// netdev (ndKindWifi) 802.3 data path, and wlan.fs (wifi.fs) management /
// scan / WPA2-PSK CCMP control path.
// ============================================================================

let private rtw88Tag () = putS "[RTW88] "

// Contiguous DMA layout (total 128 pages = 512 KiB):
//   Pages   0..15 ( 64 KiB): TX/RX BD descriptor rings
//   Pages  16..17 (  8 KiB): BCNQ reserved-page upload buffer (4224 B)
//   Pages  18..49 (128 KiB): TX data/mgmt/H2C buffers (8 queues x 8 slots x 2 KiB)
//   Pages  50..81 (128 KiB): RX MPDUQ buffers (64 slots x 2 KiB)
let private rtw88DmaPages = 96
let private rtw88RxSlots = 64
let private rtw88TxSlots = 8
let private rtw88SlotSize = 2048
let private rtw88BcnSlotSize = 4224

// Standard 2.4 GHz + 5 GHz scan channel list
let private scanChannels2G : int[] = [| 1; 6; 11; 2; 3; 4; 5; 7; 8; 9; 10; 12; 13 |]
let private scanChannels5G : int[] = [| 36; 40; 44; 48; 149; 153; 157; 161; 165 |]

type private Rtw88OsState = {
    Ports: WfDriverPorts
    Notices: WfNotices
    Core: Rtw88.Rtw88State
    PoolBase: KPtr
    PoolBusBase: uint64
    PoolBytes: int
    mutable StationAttached: bool
    mutable Serving: bool
    mutable MacLo: int
    mutable MacHi: int
    mutable BssidLo: int
    mutable BssidHi: int
    mutable Chan: int
    mutable Band: int
    mutable Assoc: bool
    mutable Port: int
    mutable Ptk: int
    mutable TxSeq: int
    mutable Scanning: bool
    mutable ScanCookie: int
    mutable ScanIdx: int
    mutable ScanBands: int
    mutable ScanPassive: bool
    mutable ScanSsidLen: int
    ScanSsid: byte[]
    mutable NdTx: int
    mutable NdRx: int
    mutable NdCtl: int
    mutable NdEvt: int
    mutable PendH: int
    mutable RxData: int
    mutable RxDrop: int
    mutable TxDrop: int
    // Pre-allocated zero-allocation hot-path frame conversion buffers
    RxFrameBuf: byte[]
    TxFrameBuf: byte[]
    EthBuf: byte[]
    ProbeBuf: byte[]
    PeerMacBuf: byte[]
    KeyBuf: byte[]
}

let private makeBus (bar: MmioBase) : Rtw88.Rtw88Bus = {
    Read8  = fun off -> byte (regRd8 bar (int off * 1<regoff>))
    Read16 = fun off -> uint16 (regRd16 bar (int off * 1<regoff>))
    Read32 = fun off -> uint32 (regRd32 bar (int off * 1<regoff>))
    Write8  = fun off v -> regWr8 bar (int off * 1<regoff>) (int v)
    Write16 = fun off v -> regWr16 bar (int off * 1<regoff>) (int v)
    Write32 = fun off v -> regWr32 bar (int off * 1<regoff>) (int v)
}

let private makeDma (baseK: KPtr) (baseBus: uint64) (totalBytes: int) : Rtw88.Rtw88DmaOps =
    let inBounds (busOff: uint64) (len: int) =
        len >= 0 && busOff >= baseBus && (busOff - baseBus) + uint64 len <= uint64 totalBytes
    {
        ReadMem = fun busOff dst dstOff len ->
            if len = 0 then true
            elif dstOff < 0 || dstOff + len > dst.Length || not (inBounds busOff len) then false
            else
                let src = kAdd baseK (int (busOff - baseBus) * 1<bytes>)
                for i in 0 .. len - 1 do
                    dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
                true
        WriteMem = fun busOff src srcOff len ->
            if len = 0 then true
            elif srcOff < 0 || srcOff + len > src.Length || not (inBounds busOff len) then false
            else
                let dst = kAdd baseK (int (busOff - baseBus) * 1<bytes>)
                for i in 0 .. len - 1 do
                    kWr8 dst (i * 1<bytes>) (int src.[srcOff + i])
                true
        Wmb = fun () -> dmaWmb ()
        Rmb = fun () -> dmaRmb ()
    }

let private setupRings (os: Rtw88OsState) : bool =
    let mutable ok = true
    let mutable descOff = 0UL
    let mutable bufOff = 16UL * 4096UL
    // BCNQ uses slot 0 of pages 16..17 (4224 B); other TX queues use 8 x 2048 B
    for q in 0 .. Rtw88.TXQ_COUNT - 1 do
        if ok then
            let len = if q = Rtw88.TXQ_BCN then 1 else rtw88TxSlots
            let slotSz = if q = Rtw88.TXQ_BCN then rtw88BcnSlotSize else rtw88SlotSize
            match Rtw88.initTxRing os.Core q (os.PoolBusBase + descOff) (os.PoolBusBase + bufOff) slotSz len with
            | Rtw88.Rtw88Ok () ->
                descOff <- descOff + 0x400UL
                bufOff <- bufOff + (if q = Rtw88.TXQ_BCN then 8192UL else uint64 (len * slotSz))
            | Rtw88.Rtw88Err _ -> ok <- false
    if ok then
        let rxBufOff = 50UL * 4096UL
        match Rtw88.initRxRing os.Core (os.PoolBusBase + descOff) (os.PoolBusBase + rxBufOff) rtw88SlotSize rtw88RxSlots with
        | Rtw88.Rtw88Ok () ->
            Rtw88.setupPciDma os.Core
            true
        | Rtw88.Rtw88Err _ -> false
    else false

let private rtw88Boot (os: Rtw88OsState) : bool =
    if not (setupRings os) then
        rtw88Tag (); putS "ring init failed\n"
        false
    else
        match Rtw88.powerOn os.Core with
        | Rtw88.Rtw88Err _ ->
            rtw88Tag (); putS "MAC power-on failed\n"
            false
        | Rtw88.Rtw88Ok () ->
            // Read eFuse MAC & board calibration
            match Rtw88.readEfuseInfo os.Core with
            | Rtw88.Rtw88Ok info ->
                os.MacLo <- int (Rtw88.rdU32 info.MacAddr 0)
                os.MacHi <- int (Rtw88.rdU16 info.MacAddr 4)
            | Rtw88.Rtw88Err _ ->
                // Fallback deterministic locally-administered MAC if eFuse blank
                let fb = [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x22uy; 0xBEuy |]
                for i in 0 .. 5 do os.Core.MacAddr.[i] <- fb.[i]
                os.MacLo <- int (Rtw88.rdU32 fb 0)
                os.MacHi <- int (Rtw88.rdU16 fb 4)

            // Load rtw88/rtw8822b_fw.bin via fwclient
            let fwCli = fwClientOpen os.Ports.Firmware
            let fwh = fwLoad fwCli "rtw88/rtw8822b_fw.bin" 120000000
            if fwh <= 0 then
                rtw88Tag (); putS "firmware load failed err="; putd fwh; nl ()
                false
            else
                let fwLen = bufLen fwh
                let fwSrc = bufAddrPtr fwh
                let fwBytes = Array.zeroCreate<byte> fwLen
                for i in 0 .. fwLen - 1 do
                    fwBytes.[i] <- byte (kRd8 fwSrc (i * 1<bytes>))
                bufRelease fwh
                match Rtw88.downloadFirmware os.Core fwBytes with
                | Rtw88.Rtw88Err _ ->
                    rtw88Tag (); putS "firmware download/checksum failed\n"
                    false
                | Rtw88.Rtw88Ok hdr ->
                    rtw88Tag (); putS "FW v"; putd (int hdr.Version); putc 46; putd (int hdr.Subversion)
                    putS " H2C v"; putd (int hdr.H2cFmtVer); nl ()
                    match Rtw88.initMacAndLlt os.Core with
                    | Rtw88.Rtw88Err _ ->
                        rtw88Tag (); putS "MAC/LLT init failed\n"
                        false
                    | Rtw88.Rtw88Ok () ->
                        Rtw88.setMacAddress os.Core os.Core.MacAddr |> ignore
                        Rtw88.enableSecEngine os.Core true
                        Rtw88.setChannel os.Core 1 Rtw88.BW_20M Rtw88.SC_20_DONTCARE |> ignore
                        Rtw88.enableInterrupts os.Core Rtw88.IMR_DEFAULT_0 Rtw88.IMR_DEFAULT_1 Rtw88.IMR_DEFAULT_3
                        true

// ---------------------------------------------------------------- RX path (zero-alloc)
let private deliverMgmt (os: Rtw88OsState) (len: int) (rssi: int) =
    if os.StationAttached && len >= 24 && len <= wfMaxTail then
        let h = wfMsgAlloc wfkRxMgmt len
        if h > 0 then
            let dst = wfTailAddr h
            for i in 0 .. len - 1 do
                kWr8 dst (i * 1<bytes>) (int os.RxFrameBuf.[i])
            let mutable m = kStruct<WfRxMgmt> (wfBody h)
            m.band <- os.Band
            m.chan <- os.Chan
            m.rssi <- rssi
            m.len <- len
            m.flags <- 0
            wfSend os.Ports.Events h |> ignore

let private deliverEth (os: Rtw88OsState) (elen: int) (decrypted: bool) =
    if elen >= 14 && elen <= 1518 then
        let et = (int os.EthBuf.[12] <<< 8) ||| int os.EthBuf.[13]
        if et = 0x888E && os.StationAttached then
            let h = wfMsgAlloc wfkRxEapol elen
            if h > 0 then
                let dst = wfTailAddr h
                for i in 0 .. elen - 1 do
                    kWr8 dst (i * 1<bytes>) (int os.EthBuf.[i])
                let mutable m = kStruct<WfEapol> (wfBody h)
                m.len <- elen
                wfSend os.Ports.Events h |> ignore
        elif os.Ptk = 1 && not decrypted then
            os.RxDrop <- os.RxDrop + 1
        elif os.Port = 1 && os.NdRx <> 0 then
            let h = ndBufAlloc ()
            if h > 0 then
                let dst = ndFrameK h
                for i in 0 .. elen - 1 do
                    kWr8 dst (i * 1<bytes>) (int os.EthBuf.[i])
                ndSetLen h elen
                os.RxData <- os.RxData + 1
                if ndDrvDeliver os.NdRx h = 0 then os.RxDrop <- os.RxDrop + 1
        else os.RxDrop <- os.RxDrop + 1
    else os.RxDrop <- os.RxDrop + 1

let private handleRxData80211 (os: Rtw88OsState) (flen: int) =
    let fc0 = int os.RxFrameBuf.[0]
    let fc1 = int os.RxFrameBuf.[1]
    let sub = (fc0 >>> 4) &&& 0xF
    let hl = if (sub &&& 8) <> 0 then 26 else 24
    let isProtected = (fc1 &&& 0x40) <> 0
    if (sub &&& 4) = 0 && (fc1 &&& 3) = 2 && flen >= hl + 8 then
        // Verify LLC/SNAP header (AA AA 03 00 00 00)
        if os.RxFrameBuf.[hl] = 0xAAuy && os.RxFrameBuf.[hl + 1] = 0xAAuy &&
           os.RxFrameBuf.[hl + 2] = 0x03uy && os.RxFrameBuf.[hl + 3] = 0uy &&
           os.RxFrameBuf.[hl + 4] = 0uy && os.RxFrameBuf.[hl + 5] = 0uy then
            let payLen = flen - hl - 8
            let elen = 14 + payLen
            if elen <= os.EthBuf.Length then
                // DA = Addr1 (offset 4), SA = Addr3 (offset 16), EtherType + payload at hl+6
                for i in 0 .. 5 do os.EthBuf.[i] <- os.RxFrameBuf.[4 + i]
                for i in 0 .. 5 do os.EthBuf.[6 + i] <- os.RxFrameBuf.[16 + i]
                for i in 0 .. payLen + 1 do os.EthBuf.[12 + i] <- os.RxFrameBuf.[hl + 6 + i]
                deliverEth os elen (isProtected || os.Ptk = 0)
            else os.RxDrop <- os.RxDrop + 1
        else os.RxDrop <- os.RxDrop + 1
    else os.RxDrop <- os.RxDrop + 1

let private rtw88Service (os: Rtw88OsState) =
    let struct (_, _, _) = Rtw88.readAndClearInterrupts os.Core
    let _ = Rtw88.reapTxCompletions os.Core Rtw88.TXQ_BE
    let _ = Rtw88.reapTxCompletions os.Core Rtw88.TXQ_MGMT
    let _ = Rtw88.reapTxCompletions os.Core Rtw88.TXQ_H2C
    let mutable more = true
    let mutable budget = 32
    while more && budget > 0 do
        match Rtw88.reapRxFrameInto os.Core os.RxFrameBuf 0 with
        | Rtw88.Rtw88Ok (Some meta) ->
            budget <- budget - 1
            if not meta.IsC2h && not meta.CrcErr && not meta.IcvErr && meta.PayloadLen >= 24 then
                let ftype = (int os.RxFrameBuf.[0] >>> 2) &&& 3
                if ftype = 0 then deliverMgmt os meta.PayloadLen meta.RssiDbm
                elif ftype = 2 then handleRxData80211 os meta.PayloadLen
        | Rtw88.Rtw88Ok None -> more <- false
        | Rtw88.Rtw88Err _ ->
            os.RxDrop <- os.RxDrop + 1
            budget <- budget - 1

// ---------------------------------------------------------------- TX path (zero-alloc)
let private txEthFrame (os: Rtw88OsState) (src: KPtr) (len: int) (protect: bool) : bool =
    if len < 14 || len > 1514 then false
    else
        let payLen = len - 14
        let flen = 24 + 8 + payLen
        if flen > os.TxFrameBuf.Length then false
        else
            // 802.11 Data frame (ToDS=1, Protected if PTK installed)
            os.TxFrameBuf.[0] <- 0x08uy
            os.TxFrameBuf.[1] <- if protect then 0x41uy else 0x01uy
            os.TxFrameBuf.[2] <- 0uy; os.TxFrameBuf.[3] <- 0uy
            // Addr1 = BSSID, Addr2 = SA (own MAC), Addr3 = DA (Eth[0..5])
            for i in 0 .. 5 do os.TxFrameBuf.[4 + i] <- os.Core.Bssid.[i]
            for i in 0 .. 5 do os.TxFrameBuf.[10 + i] <- os.Core.MacAddr.[i]
            for i in 0 .. 5 do os.TxFrameBuf.[16 + i] <- byte (kRd8 src (i * 1<bytes>))
            let seq = (os.TxSeq &&& 0xFFF) <<< 4
            os.TxSeq <- os.TxSeq + 1
            os.TxFrameBuf.[22] <- byte seq
            os.TxFrameBuf.[23] <- byte (seq >>> 8)
            // LLC/SNAP header + EtherType + payload
            os.TxFrameBuf.[24] <- 0xAAuy; os.TxFrameBuf.[25] <- 0xAAuy; os.TxFrameBuf.[26] <- 0x03uy
            os.TxFrameBuf.[27] <- 0uy; os.TxFrameBuf.[28] <- 0uy; os.TxFrameBuf.[29] <- 0uy
            for i in 0 .. payLen + 1 do
                os.TxFrameBuf.[30 + i] <- byte (kRd8 src ((12 + i) * 1<bytes>))
            let isBmc = (os.TxFrameBuf.[16] &&& 1uy) <> 0uy
            let secType = if protect then 3u else 0u // 3 = AES CCMP
            match Rtw88.submitTxPacket os.Core Rtw88.TXQ_BE Rtw88.QSEL_TID0 0u isBmc false 0u secType true os.TxFrameBuf 0 flen with
            | Rtw88.Rtw88Ok _ -> true
            | Rtw88.Rtw88Err _ -> false

let private sendProbeRequest (os: Rtw88OsState) =
    let sl = os.ScanSsidLen
    let flen = 24 + 2 + sl + 10
    os.ProbeBuf.[0] <- 0x40uy; os.ProbeBuf.[1] <- 0uy
    os.ProbeBuf.[2] <- 0uy; os.ProbeBuf.[3] <- 0uy
    for i in 0 .. 5 do os.ProbeBuf.[4 + i] <- 0xFFuy
    for i in 0 .. 5 do os.ProbeBuf.[10 + i] <- os.Core.MacAddr.[i]
    for i in 0 .. 5 do os.ProbeBuf.[16 + i] <- 0xFFuy
    let seq = (os.TxSeq &&& 0xFFF) <<< 4
    os.TxSeq <- os.TxSeq + 1
    os.ProbeBuf.[22] <- byte seq; os.ProbeBuf.[23] <- byte (seq >>> 8)
    os.ProbeBuf.[24] <- 0uy; os.ProbeBuf.[25] <- byte sl
    for i in 0 .. sl - 1 do os.ProbeBuf.[26 + i] <- os.ScanSsid.[i]
    let rOff = 26 + sl
    os.ProbeBuf.[rOff] <- 1uy; os.ProbeBuf.[rOff + 1] <- 8uy
    os.ProbeBuf.[rOff + 2] <- 0x82uy; os.ProbeBuf.[rOff + 3] <- 0x84uy
    os.ProbeBuf.[rOff + 4] <- 0x8Buy; os.ProbeBuf.[rOff + 5] <- 0x96uy
    os.ProbeBuf.[rOff + 6] <- 0x0Cuy; os.ProbeBuf.[rOff + 7] <- 0x12uy
    os.ProbeBuf.[rOff + 8] <- 0x18uy; os.ProbeBuf.[rOff + 9] <- 0x24uy
    let rate = if os.Band = wfBand5 then 0x04u else 0x00u
    Rtw88.submitTxPacket os.Core Rtw88.TXQ_MGMT Rtw88.QSEL_MGMT 0u true true rate 0u false os.ProbeBuf 0 flen |> ignore

let private stepScan (os: Rtw88OsState) =
    if os.Scanning then
        let total2 = if (os.ScanBands &&& wfCapBand2) <> 0 then scanChannels2G.Length else 0
        let total5 = if (os.ScanBands &&& wfCapBand5) <> 0 then scanChannels5G.Length else 0
        let total = total2 + total5
        if os.ScanIdx >= total then
            os.Scanning <- false
            Rtw88.sendScanNotify os.Core false |> ignore
            wfDrvEvent os.Ports.Events wfkScanDone os.ScanCookie 0
        else
            let ch, band =
                if os.ScanIdx < total2 then scanChannels2G.[os.ScanIdx], wfBand2
                else scanChannels5G.[os.ScanIdx - total2], wfBand5
            os.ScanIdx <- os.ScanIdx + 1
            os.Chan <- ch
            os.Band <- band
            Rtw88.setChannel os.Core ch Rtw88.BW_20M Rtw88.SC_20_DONTCARE |> ignore
            if not os.ScanPassive then sendProbeRequest os

// ---------------------------------------------------------------- wlan.fs hw-ops
let private onWlanCmd (os: Rtw88OsState) (h: int) =
    let k = wfKind h
    let b = wfBody h
    if k = wfkScan then
        let m = kStruct<WfScan> b
        if not (wfFits h m.ssidLen) || m.ssidLen > 32 then
            wfDrvDone os.Ports.Events m.cookie k 22 0
        elif os.Scanning then
            wfDrvDone os.Ports.Events m.cookie k 16 0
        else
            os.Scanning <- true
            os.ScanCookie <- m.cookie
            os.ScanIdx <- 0
            os.ScanBands <- if m.bands = 0 then wfCapBand2 ||| wfCapBand5 else m.bands
            os.ScanPassive <- m.passive <> 0
            os.ScanSsidLen <- m.ssidLen
            let t = wfTailAddr h
            for i in 0 .. m.ssidLen - 1 do
                os.ScanSsid.[i] <- byte (kRd8 t (i * 1<bytes>))
            Rtw88.sendScanNotify os.Core true |> ignore
            wfDrvDone os.Ports.Events m.cookie k 0 0
        bufRelease h
    elif k = wfkScanAbort then
        let c = kStruct<WfCookie> b
        if os.Scanning && c.arg = os.ScanCookie then
            os.Scanning <- false
            Rtw88.sendScanNotify os.Core false |> ignore
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        os.Scanning <- false
        os.Band <- j.band
        os.Chan <- j.chan
        os.BssidLo <- j.bssidLo
        os.BssidHi <- j.bssidHi
        os.PeerMacBuf.[0] <- byte j.bssidLo
        os.PeerMacBuf.[1] <- byte (j.bssidLo >>> 8)
        os.PeerMacBuf.[2] <- byte (j.bssidLo >>> 16)
        os.PeerMacBuf.[3] <- byte (j.bssidLo >>> 24)
        os.PeerMacBuf.[4] <- byte j.bssidHi
        os.PeerMacBuf.[5] <- byte (j.bssidHi >>> 8)
        Rtw88.setBssid os.Core os.PeerMacBuf |> ignore
        let st =
            match Rtw88.setChannel os.Core j.chan Rtw88.BW_20M Rtw88.SC_20_DONTCARE with
            | Rtw88.Rtw88Ok () -> 0
            | Rtw88.Rtw88Err _ -> 22
        wfDrvDone os.Ports.Events j.cookie k st 0
        bufRelease h
    elif k = wfkTxMgmt then
        let t = kStruct<WfTxMgmt> b
        let len = t.len
        let ok =
            if len >= 24 && len <= os.TxFrameBuf.Length && wfFits h len then
                let src = wfTailAddr h
                for i in 0 .. len - 1 do
                    os.TxFrameBuf.[i] <- byte (kRd8 src (i * 1<bytes>))
                let seq = (os.TxSeq &&& 0xFFF) <<< 4
                os.TxSeq <- os.TxSeq + 1
                os.TxFrameBuf.[22] <- byte seq
                os.TxFrameBuf.[23] <- byte (seq >>> 8)
                let rate = if os.Band = wfBand5 then 0x04u else 0x00u
                match Rtw88.submitTxPacket os.Core Rtw88.TXQ_MGMT Rtw88.QSEL_MGMT 0u false true rate 0u false os.TxFrameBuf 0 len with
                | Rtw88.Rtw88Ok _ -> true
                | Rtw88.Rtw88Err _ -> false
            else false
        bufRelease h
        wfDrvEvent os.Ports.Events wfkTxStatus t.cookie (if ok then 1 else 0)
    elif k = wfkTxEapol then
        let e = kStruct<WfEapol> b
        let ok = e.len >= 14 && wfFits h e.len && txEthFrame os (wfTailAddr h) e.len (os.Ptk = 1)
        bufRelease h
        wfDrvEvent os.Ports.Events wfkTxStatus e.cookie (if ok then 1 else 0)
    elif k = wfkAssoc then
        let m = kStruct<WfAssoc> b
        os.Assoc <- m.assoc <> 0
        Rtw88.sendMediaStatusRpt os.Core os.Assoc 0uy |> ignore
        wfDrvDone os.Ports.Events m.cookie k 0 0
        bufRelease h
    elif k = wfkSetKey then
        let m = kStruct<WfSetKey> b
        let st =
            if (m.flags &&& wfKeyIgtk) <> 0 then 95
            elif (m.flags &&& wfKeyDel) <> 0 then
                let camIdx = if (m.flags &&& wfKeyGroup) <> 0 then m.keyIdx &&& 3 else 4
                if (m.flags &&& wfKeyPairwise) <> 0 then os.Ptk <- 0
                match Rtw88.clearSecCamEntry os.Core camIdx with
                | Rtw88.Rtw88Ok () -> 0
                | Rtw88.Rtw88Err _ -> 5
            elif m.keyLen = 16 && wfFits h 16 then
                let src = wfTailAddr h
                for i in 0 .. 15 do os.KeyBuf.[i] <- byte (kRd8 src (i * 1<bytes>))
                let camIdx = if (m.flags &&& wfKeyGroup) <> 0 then m.keyIdx &&& 3 else 4
                match Rtw88.writeSecCamAesKey os.Core camIdx (m.keyIdx &&& 3) os.Core.Bssid os.KeyBuf with
                | Rtw88.Rtw88Ok () ->
                    if (m.flags &&& wfKeyPairwise) <> 0 then os.Ptk <- 1
                    0
                | Rtw88.Rtw88Err _ -> 5
            else 22
        for i in 0 .. 15 do os.KeyBuf.[i] <- 0uy
        kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone os.Ports.Events m.cookie k st m.flags
        bufRelease h
    elif k = wfkPort then
        let c = kStruct<WfCookie> b
        os.Port <- c.arg
        if os.NdEvt <> 0 then wfLinkChange os.Notices c.arg
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkLeave then
        let c = kStruct<WfCookie> b
        os.Assoc <- false
        os.Port <- 0
        os.Ptk <- 0
        Rtw88.sendMediaStatusRpt os.Core false 0uy |> ignore
        if os.NdEvt <> 0 then wfLinkChange os.Notices 0
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = kStruct<WfCookie> b
        let st =
            match Rtw88.sendPowerMode os.Core (c.arg <> 0) with
            | Rtw88.Rtw88Ok _ -> 0
            | Rtw88.Rtw88Err _ -> 5
        wfDrvDone os.Ports.Events c.cookie k st 0
        bufRelease h
    else bufRelease h

let private onNdTx (os: Rtw88OsState) (h: int) =
    let len = bufLen h
    if os.Port = 0 || len < 14 || len > 1514 then
        os.TxDrop <- os.TxDrop + 1
    elif not (txEthFrame os (ndFrameK h) len (os.Ptk = 1)) then
        os.TxDrop <- os.TxDrop + 1
    bufRelease h

let private rtw88Serve (os: Rtw88OsState) =
    os.NdTx <- ringCreate 256
    os.NdRx <- ringCreate 256
    os.NdCtl <- ringCreate 16
    os.NdEvt <- ringCreate 16
    let caps = wfCapBand2 ||| wfCapBand5 ||| wfCapHwCrypto ||| wfCapPs
    let registered = ndDrvRegister os.Ports.Network ndKindWifi 0 1500 os.Ports.Radio.Bdf
                                   os.MacLo os.MacHi os.NdTx os.NdRx os.NdCtl os.NdEvt
    if registered = 1 then
        os.Serving <- true
        os.StationAttached <- wfDrvRegister os.Ports.Events wfChipRtw88 caps os.MacLo os.MacHi 0 = 1
        rtw88Tag (); putS "serving wlan + netdev "; putMac os.MacLo os.MacHi; nl ()
        let irq = Wrap(WaitIrq os.Ports.Radio.Irq, fun _ -> 2)
        let makeReq () =
            let netEv = Choose(Wrap(Recv os.NdTx, fun h -> os.PendH <- h; 4),
                               Wrap(Recv os.NdCtl, fun _ -> 0))
            if os.StationAttached then
                Choose(Wrap(endpointRecvEvent os.Ports.Commands, fun h -> os.PendH <- h; 3), netEv)
            else netEv
        let mutable requests = makeReq ()
        let mutable evt = Choose(irq, requests)
        let mutable selected = NOT_READY
        while true do
            rtw88Service os
            if selected = 2 then wfRearm os.Ports.Radio
            let r = if selected = 2 || selected = NOT_READY then trySync requests else selected
            if r = 3 then
                if os.PendH = ENDPOINT_CLOSED then
                    os.StationAttached <- false
                    requests <- makeReq ()
                    evt <- Choose(irq, requests)
                elif wfTake os.Ports.Commands os.PendH then
                    let h = os.PendH
                    if wfValid h then
                        if wfKind h = wfkRefreshRadio then bufRelease h
                        else onWlanCmd os h
                    else bufRelease h
            elif r = 4 && os.PendH > 0 && bufTake os.PendH = 1 then
                onNdTx os os.PendH
            let wait = wfNoticeEvent os.Notices os.NdEvt os.Ports.Events os.StationAttached evt
            let dl = if os.Scanning then deadlineInMs 35L<ms> else deadlineNever
            selected <- syncUntil wait dl
            if selected = NOT_READY && os.Scanning then
                stepScan os
    else
        ringFree os.NdTx
        ringFree os.NdRx
        ringFree os.NdCtl
        ringFree os.NdEvt
        rtw88Tag (); putS "netdev registration rejected\n"

/// Kernel driver proc entry point for Realtek RTL8822BE (10ec:b822).
let rtw88Main (ports: WfDriverPorts) =
    bufCapStrict ()
    if wfBindIrq ports then
        rtw88Tag (); putS "dev 10ec:b822 (BAR2)\n"
        let dmaK = pageAllocContiguousK rtw88DmaPages
        if kIsNull dmaK then
            rtw88Tag (); putS "DMA pool allocation failed\n"
            fwClosePort ports.Firmware
            ndClosePort ports.Network
            wfUnbind ports.Radio
        else
            let poolBytes = rtw88DmaPages * 4096
            kZero dmaK (poolBytes * 1<bytes>)
            let poolBusBase = uint64 (dmaRaw (dmaOfKva dmaK))
            let bus = makeBus ports.Radio.Bar
            let dma = makeDma dmaK poolBusBase poolBytes
            let os = {
                Ports = ports
                Notices = wfNotices ()
                Core = Rtw88.createState bus dma
                PoolBase = dmaK
                PoolBusBase = poolBusBase
                PoolBytes = poolBytes
                StationAttached = false
                Serving = false
                MacLo = 0
                MacHi = 0
                BssidLo = 0
                BssidHi = 0
                Chan = 1
                Band = wfBand2
                Assoc = false
                Port = 0
                Ptk = 0
                TxSeq = 0
                Scanning = false
                ScanCookie = 0
                ScanIdx = 0
                ScanBands = 0
                ScanPassive = false
                ScanSsidLen = 0
                ScanSsid = Array.zeroCreate<byte> 32
                NdTx = 0
                NdRx = 0
                NdCtl = 0
                NdEvt = 0
                PendH = 0
                RxData = 0
                RxDrop = 0
                TxDrop = 0
                RxFrameBuf = Array.zeroCreate<byte> rtw88SlotSize
                TxFrameBuf = Array.zeroCreate<byte> rtw88SlotSize
                EthBuf = Array.zeroCreate<byte> 1600
                ProbeBuf = Array.zeroCreate<byte> 128
                PeerMacBuf = Array.zeroCreate<byte> 6
                KeyBuf = Array.zeroCreate<byte> 16
            }
            if rtw88Boot os then
                rtw88Serve os
            Rtw88.disableInterrupts os.Core
            Rtw88.powerOff os.Core |> ignore
            pageFreeContiguousK dmaK (rtw88DmaPages * 1<pages>)
            wfUnbind ports.Radio
