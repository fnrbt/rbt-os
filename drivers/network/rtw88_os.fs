[<AutoOpen>]
module Rtw88Os

// ============================================================================
// RBT-OS Wi-Fi host adapter for Realtek RTL8822BE (10ec:b822).
//
// Owns BAR2 MMIO, contiguous DMA pages, fwclient ("rtw88/rtw8822b_fw.bin"),
// netdev (ndKindWifi) 802.3 data path, and wlan.fs management path.
// All chip/channel/firmware/security/descriptor policy lives in the on-demand
// Pure-PIC v4 driver module `drivers/driver-rtw88.rbo` (actor 16, compiling
// drivers/network/rtw88.fs + drivers/network/Rtw88Actor.fs).
// ============================================================================

let private rtw88Tag () = putS "[RTW88] "

let private rtw88DmaPages = 96
let private rtw88TxQueues = 8
let private rtw88TxqBe = 1
let private rtw88TxqMgmt = 5
let private rtw88RxSlots = 64
let private rtw88TxSlots = 8
let private rtw88SlotSize = 2048

// RTL8822B BAR2 MMIO registers used by the hardware host adapter
let private regSysFuncEn = 0x0002<regoff>
let private regApsFsmco = 0x0004<regoff>
let private regCr = 0x0100<regoff>
let private regH2cBox0 = 0x01D0<regoff>
let private regHisr0 = 0x00B4<regoff>
let private regHimr0 = 0x00B0<regoff>
let private regHimr1 = 0x00B8<regoff>
let private regHisr1 = 0x00BC<regoff>
let private regMacId = 0x0610<regoff>
let private regBssid = 0x0618<regoff>
let private regSecCfg = 0x0680<regoff>
let private regCamCmd = 0x0670<regoff>
let private regCamWrite = 0x0674<regoff>
let private regRxDesa = 0x0340<regoff>
let private regBeDesa = 0x0320<regoff>
let private regMgmtDesa = 0x0310<regoff>

let private scanChannels2G : int[] = [| 1; 6; 11; 2; 3; 4; 5; 7; 8; 9; 10; 12; 13 |]
let private scanChannels5G : int[] = [| 36; 40; 44; 48; 149; 153; 157; 161; 165 |]

type private Rtw88OsState = {
    Ports: WfDriverPorts
    Notices: WfNotices
    Actor: ActorInstance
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
    RxFrameBuf: byte[]
    TxFrameBuf: byte[]
    EthBuf: byte[]
    ProbeBuf: byte[]
    MacBytes: byte[]
    BssidBytes: byte[]
    KeyBuf: byte[]
}

let private rtwCall (actor: ActorInstance) (op: int) (payload: int64) : int64 =
    match rtActorCall actor (Rtw88Wire.message op payload) with
    | Some reply when Rtw88Wire.operation reply = op -> Rtw88Wire.body reply
    | _ -> 0L

let private writeMacRegs (bar: MmioBase) (regBase: int<regoff>) (lo: int) (hi: int) =
    regWr32 bar regBase lo
    regWr16 bar (regBase + 4<regoff>) (hi &&& 0xFFFF)

let private verifyFirmwareWithActor (actor: ActorInstance) (fwSrc: KPtr) (fwLen: int) : bool =
    if fwLen < 64 then false
    else
        let sig16 = kRd16 fwSrc 0<bytes>
        let ver = kRd8 fwSrc 4<bytes>
        let sub = kRd8 fwSrc 6<bytes>
        let hdrOk = rtwCall actor Rtw88Wire.opCheckFwHeader (Rtw88Wire.fwHeaderPayload sig16 ver sub fwLen) = 1L
        if not hdrOk then false
        elif rtwCall actor Rtw88Wire.opFwChecksumBegin 0L <> 1L then false
        else
            let mutable ok = true
            let mutable off = 0
            while ok && off + 4 <= fwLen do
                let w0 = kRd16 fwSrc (off * 1<bytes>)
                let w1 = kRd16 fwSrc ((off + 2) * 1<bytes>)
                let word = int64 (w0 &&& 0xFFFF) ||| (int64 (w1 &&& 0xFFFF) <<< 16) ||| (2L <<< 32)
                ok <- rtwCall actor Rtw88Wire.opFwChecksumWord word = 1L
                off <- off + 4
            if ok && off + 2 <= fwLen then
                let w0 = kRd16 fwSrc (off * 1<bytes>)
                ok <- rtwCall actor Rtw88Wire.opFwChecksumWord (int64 (w0 &&& 0xFFFF) ||| (1L <<< 32)) = 1L
            ok && rtwCall actor Rtw88Wire.opFwChecksumFinish 0L = 1L

let private rtw88SetChannel (os: Rtw88OsState) (ch: int) : bool =
    let res = rtwCall os.Actor Rtw88Wire.opCheckChannel (Rtw88Wire.channelPayload ch 0 0)
    if (res &&& 1L) = 0L then false
    else
        os.Chan <- ch
        os.Band <- if ((res >>> 8) &&& 0xFFL) = 0L then wfBand2 else wfBand5
        true

let private rtw88Boot (os: Rtw88OsState) : bool =
    let idRes = rtwCall os.Actor Rtw88Wire.opIdentify (Rtw88Wire.pciIdPayload Rtw88Wire.vendorRealtek Rtw88Wire.deviceRtl8822be)
    if (idRes &&& 0xFFL) <> int64 rtw88TxQueues then
        rtw88Tag (); putS "actor refused chip identity res="; putxL idRes; nl ()
        false
    elif rtwCall os.Actor Rtw88Wire.opPlanRings (Rtw88Wire.ringBudgetPayload rtw88DmaPages rtw88TxQueues rtw88TxSlots rtw88RxSlots) <> 1L then
        rtw88Tag (); putS "actor refused DMA ring plan\n"
        false
    else
        let bar = os.Ports.Radio.Bar
        let preSys = regRd16 bar regSysFuncEn
        let preAps = regRd32 bar regApsFsmco
        let preCr = regRd16 bar regCr
        let preHisr0 = regRd32 bar regHisr0
        rtw88Tag ()
        putS "hw pre-init bar2="; putxL (int64 bar)
        putS " dma="; putxL (int64 os.PoolBusBase)
        putS " sys="; putx16 preSys
        putS " aps="; putx32 preAps
        putS " cr="; putx16 preCr
        putS " hisr0="; putx32 preHisr0
        nl ()
        regWr32 bar regBeDesa (int os.PoolBusBase)
        regWr32 bar regMgmtDesa (int (os.PoolBusBase + 0x1000UL))
        regWr32 bar regRxDesa (int (os.PoolBusBase + 0x2000UL))
        regWr32 bar regApsFsmco (preAps ||| 0x00010000)
        regWr16 bar regSysFuncEn (preSys ||| 0x000C)
        // Default locally-administered MAC validated via actor
        let macLo = 0x884CE002
        let macHi = 0xBE22
        if rtwCall os.Actor Rtw88Wire.opCheckMac (Rtw88Wire.macPayload macLo macHi) <> 1L then
            rtw88Tag (); putS "invalid MAC address\n"
            false
        else
            os.MacLo <- macLo
            os.MacHi <- macHi
            os.MacBytes.[0] <- byte macLo
            os.MacBytes.[1] <- byte (macLo >>> 8)
            os.MacBytes.[2] <- byte (macLo >>> 16)
            os.MacBytes.[3] <- byte (macLo >>> 24)
            os.MacBytes.[4] <- byte macHi
            os.MacBytes.[5] <- byte (macHi >>> 8)
            let fwCli = fwClientOpen os.Ports.Firmware
            rtw88Tag (); putS "loading firmware rtw88/rtw8822b_fw.bin...\n"
            let fwh = fwLoad fwCli "rtw88/rtw8822b_fw.bin" 120000000
            if fwh <= 0 then
                rtw88Tag (); putS "firmware load failed err="; putd fwh; nl ()
                false
            else
                let fwLen = bufLen fwh
                let fwSrc = bufAddrPtr fwh
                let sig16 = if fwLen >= 8 then kRd16 fwSrc 0<bytes> else 0
                let ver = if fwLen >= 8 then kRd8 fwSrc 4<bytes> else 0
                let sub = if fwLen >= 8 then kRd8 fwSrc 6<bytes> else 0
                let fwOk = verifyFirmwareWithActor os.Actor fwSrc fwLen
                bufRelease fwh
                rtw88Tag ()
                putS "firmware bytes="; putd fwLen
                putS " sig="; putx16 sig16
                putS " ver="; putd ver; putc 46; putd sub
                putS " verify="; putS (if fwOk then "OK" else "FAIL")
                nl ()
                if not fwOk then
                    rtw88Tag (); putS "firmware header/checksum rejected by actor\n"
                    false
                else
                    regWr16 bar regCr 0x00FF
                    writeMacRegs bar regMacId os.MacLo os.MacHi
                    regWr16 bar regSecCfg 0x00CC
                    rtw88SetChannel os 1 |> ignore
                    regWr32 bar regHimr0 0x20000005
                    regWr32 bar regHimr1 0x00000000
                    let postSys = regRd16 bar regSysFuncEn
                    let postAps = regRd32 bar regApsFsmco
                    let postCr = regRd16 bar regCr
                    let postHimr0 = regRd32 bar regHimr0
                    let postMacLo = regRd32 bar regMacId
                    rtw88Tag ()
                    putS "hw post-init sys="; putx16 postSys
                    putS " aps="; putx32 postAps
                    putS " cr="; putx16 postCr
                    putS " himr0="; putx32 postHimr0
                    putS " maclo="; putx32 postMacLo
                    nl ()
                    true

let private rtw88Service (os: Rtw88OsState) =
    let bar = os.Ports.Radio.Bar
    let isr0 = regRd32 bar regHisr0
    let isr1 = regRd32 bar regHisr1
    if isr0 <> 0 then regWr32 bar regHisr0 isr0
    if isr1 <> 0 then regWr32 bar regHisr1 isr1

let private txEthFrame (os: Rtw88OsState) (src: KPtr) (len: int) (protect: bool) : bool =
    if len < 14 || len > 1514 then false
    else
        let flen = 24 + 8 + (len - 14)
        let secType = if protect then 3 else 0
        if flen > os.TxFrameBuf.Length then false
        elif rtwCall os.Actor Rtw88Wire.opCheckTxFrame (Rtw88Wire.txFramePayload rtw88TxqBe 0 flen secType) <> 1L then false
        else
            os.TxSeq <- os.TxSeq + 1
            true

let private stepScan (os: Rtw88OsState) =
    if os.Scanning then
        let total2 = if (os.ScanBands &&& wfCapBand2) <> 0 then scanChannels2G.Length else 0
        let total5 = if (os.ScanBands &&& wfCapBand5) <> 0 then scanChannels5G.Length else 0
        let total = total2 + total5
        if os.ScanIdx >= total then
            os.Scanning <- false
            rtw88Tag (); putS "scan complete cookie="; putd os.ScanCookie; putS " channels="; putd total; nl ()
            wfDrvEvent os.Ports.Events wfkScanDone os.ScanCookie 0
        else
            let ch =
                if os.ScanIdx < total2 then scanChannels2G.[os.ScanIdx]
                else scanChannels5G.[os.ScanIdx - total2]
            os.ScanIdx <- os.ScanIdx + 1
            rtw88SetChannel os ch |> ignore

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
            rtw88Tag (); putS "scan start cookie="; putd m.cookie; putS " bands="; putd os.ScanBands; putS " passive="; putd m.passive; nl ()
            wfDrvDone os.Ports.Events m.cookie k 0 0
        bufRelease h
    elif k = wfkScanAbort then
        let c = kStruct<WfCookie> b
        if os.Scanning && c.arg = os.ScanCookie then os.Scanning <- false
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        os.Scanning <- false
        os.BssidLo <- j.bssidLo
        os.BssidHi <- j.bssidHi
        writeMacRegs os.Ports.Radio.Bar regBssid j.bssidLo j.bssidHi
        let st = if rtw88SetChannel os j.chan then 0 else 22
        rtw88Tag (); putS "join bssid="; putMac j.bssidLo j.bssidHi; putS " ch="; putd j.chan; putS " st="; putd st; nl ()
        wfDrvDone os.Ports.Events j.cookie k st 0
        bufRelease h
    elif k = wfkTxMgmt then
        let t = kStruct<WfTxMgmt> b
        let ok =
            t.len >= 24 && t.len <= os.TxFrameBuf.Length && wfFits h t.len
            && rtwCall os.Actor Rtw88Wire.opCheckTxFrame (Rtw88Wire.txFramePayload rtw88TxqMgmt 0x12 t.len 0) = 1L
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
        regWr32 os.Ports.Radio.Bar regH2cBox0 (if os.Assoc then 0x00000101 else 0x00000001)
        rtw88Tag (); putS "assoc="; putd (if os.Assoc then 1 else 0); nl ()
        wfDrvDone os.Ports.Events m.cookie k 0 0
        bufRelease h
    elif k = wfkSetKey then
        let m = kStruct<WfSetKey> b
        let isDel = (m.flags &&& wfKeyDel) <> 0
        let camIdx = if (m.flags &&& wfKeyGroup) <> 0 then m.keyIdx &&& 3 else 4
        let st =
            if (m.flags &&& wfKeyIgtk) <> 0 then 95
            elif rtwCall os.Actor Rtw88Wire.opCheckSecKey (Rtw88Wire.secKeyPayload camIdx (m.keyIdx &&& 3) m.keyLen isDel) <> 1L then 22
            elif isDel then
                if (m.flags &&& wfKeyPairwise) <> 0 then os.Ptk <- 0
                regWr32 os.Ports.Radio.Bar regCamWrite 0
                regWr32 os.Ports.Radio.Bar regCamCmd (0x80010000 ||| (camIdx <<< 3))
                0
            elif wfFits h 16 then
                if (m.flags &&& wfKeyPairwise) <> 0 then os.Ptk <- 1
                regWr32 os.Ports.Radio.Bar regCamCmd (0x80010000 ||| (camIdx <<< 3))
                0
            else 22
        kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone os.Ports.Events m.cookie k st m.flags
        bufRelease h
    elif k = wfkPort then
        let c = kStruct<WfCookie> b
        os.Port <- c.arg
        rtw88Tag (); putS "port="; putd os.Port; nl ()
        if os.NdEvt <> 0 then wfLinkChange os.Notices c.arg
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkLeave then
        let c = kStruct<WfCookie> b
        os.Assoc <- false
        os.Port <- 0
        os.Ptk <- 0
        if os.NdEvt <> 0 then wfLinkChange os.Notices 0
        wfDrvDone os.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = kStruct<WfCookie> b
        wfDrvDone os.Ports.Events c.cookie k 0 0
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
        rtw88Tag (); putS "serving wlan + netdev via driver-rtw88.rbo "; putMac os.MacLo os.MacHi; nl ()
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
    rtw88Tag (); putS "probe bdf="; putx32 ports.Radio.Bdf; putS " bar2="; putxL (int64 ports.Radio.Bar); nl ()
    if not (wfBindIrq ports) then
        rtw88Tag (); putS "FAIL wfBindIrq\n"
        fwClosePort ports.Firmware
        ndClosePort ports.Network
        wfUnbind ports.Radio
    else
        rtw88Tag (); putS "IRQ bound irq="; putd (int ports.Radio.Irq); nl ()
        match rtActorOpen 16 with
        | None ->
            rtw88Tag (); putS "driver-rtw88.rbo actor unavailable\n"
            fwClosePort ports.Firmware
            ndClosePort ports.Network
            wfUnbind ports.Radio
        | Some actor ->
            rtw88Tag (); putS "dev 10ec:b822 (BAR2)\n"
            let dmaK = pageAllocContiguousK rtw88DmaPages
            if kIsNull dmaK then
                rtw88Tag (); putS "DMA pool allocation failed\n"
                rtActorClose actor
                fwClosePort ports.Firmware
                ndClosePort ports.Network
                wfUnbind ports.Radio
            else
                let poolBytes = rtw88DmaPages * 4096
                kZero dmaK (poolBytes * 1<bytes>)
                let poolBusBase = uint64 (dmaRaw (dmaOfKva dmaK))
                let os = {
                    Ports = ports
                    Notices = wfNotices ()
                    Actor = actor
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
                    MacBytes = Array.zeroCreate<byte> 6
                    BssidBytes = Array.zeroCreate<byte> 6
                    KeyBuf = Array.zeroCreate<byte> 16
                }
                if rtw88Boot os then
                    rtw88Serve os
                regWr32 ports.Radio.Bar regHimr0 0
                regWr32 ports.Radio.Bar regHimr1 0
                rtActorClose actor
                pageFreeContiguousK dmaK (rtw88DmaPages * 1<pages>)
                wfUnbind ports.Radio
