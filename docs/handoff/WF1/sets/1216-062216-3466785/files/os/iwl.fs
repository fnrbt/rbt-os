[<AutoOpen>]
module Iwl

// ============================================================================
// Intel Wi-Fi 6E AX211 (CNVi 8086:51F0 ADL-P / 8086:7AF0 ADL-S, MAC SO + CRF
// GF) driver proc (track WF).  Programming follows Linux iwlwifi (pcie/
// ctxt-info-v2.c, pcie/gen1_2/*.c, mvm/*.c) for the firmware image
// iwlwifi-so-a0-gf-a0-89.ucode (its CMD_VERSIONS table fixes the command
// layouts used below).
//
// One proc owns the device: PCI/MMIO, DMA rings, firmware boot (context info
// v2: IML + DRAM sections + PNVM), the MVM host commands, the TX/RX data
// path and 802.3 <-> 802.11 conversion.  It talks to nobody except through
// rings: the wlan proc (os/wifi.fs hw-ops / events) and, once N2's netdev
// lands, the network stack.  Every DMA area is pageAlloc memory owned by this
// proc; frames in flight are bufs.
// ============================================================================

// ---------------------------------------------------------------- CSR
let csrHwIfConfig = 0x000
let csrInt = 0x008
let csrIntMask = 0x00c
let csrFhIntStatus = 0x010
let csrReset = 0x020
let csrGpCntrl = 0x024
let csrHwRev = 0x028
let csrUcodeGp1Clr = 0x05c
let csrMacShadowCtrl = 0x0a8
let csrCtxtInfoAddr = 0x118
let csrImlDataAddr = 0x120
let csrImlSize = 0x128
let csrMacOtp0 = 0x380
let csrMacOtp1 = 0x384
let csrPrphWaddr = 0x444
let csrPrphRaddr = 0x448
let csrPrphWdat = 0x44c
let csrPrphRdat = 0x450
let csrWrptr = 0x460
let csrRfhQ0Widx = 0x1C80
// GP_CNTRL bits
let gpMacClockReady = 1
let gpInitDone = 4
let gpMacAccessReq = 8
let gpRfKillSw = 1 <<< 27
// CSR_INT bits (MSI / INTx mode)
let intAlive = 1
let intWakeup = 2
let intSwRx = 8
let intCtKill = 0x40
let intRfKill = 0x80
let intSwErr = 1 <<< 25
let intFhTx = 1 <<< 27
let intHwErr = 1 <<< 29
let intFhRx = 1 <<< 31
let iwlIntMask = intAlive ||| intWakeup ||| intSwRx ||| intCtKill ||| intRfKill ||| intSwErr ||| intFhTx ||| intHwErr ||| intFhRx
// PRPH (UMAC, AX210 family: mask 0xFFFFFF)
let prphUmac = 0x300000
let prphCpuInitRun = 0xA05C44 + prphUmac
let prphDoorbellIsr6 = 0xA05C04 + prphUmac
let doorbellPnvm = 1 <<< 20

// ---------------------------------------------------------------- firmware ids
let grpLong = 1
let grpSystem = 2
let grpMacConf = 3
let grpPhyOps = 4
let grpDataPath = 5
let grpRegNvm = 0xc

// ---------------------------------------------------------------- sizes
let iwlRxN = 256                  // RX queue 0 entries (mcr_size = 8)
let iwlRxLog = 8
let iwlCmdN = 32                  // command queue TFDs (mtr_size = log2 - 3 = 2)
let iwlTxN = 256                  // data TX queue TFDs (cb_size = 5)
let iwlTfdBytes = 256
let iwlVector = 0x78
let iwlMask32 = (1 <<< 32) - 1

// ---------------------------------------------------------------- state (driver proc only)
let mutable iwlBus = 0
let mutable iwlDev = 0
let mutable iwlFn = 0
let mutable iwlDevId = 0
let mutable iwlBar = 0
let mutable iwlFlag = 0           // WaitFlag word (+0), ISR stub at +2048
let mutable iwlIrqMode = 0        // 1 MSI, 0 polling
let mutable iwlMacLo = 0
let mutable iwlMacHi = 0
let mutable iwlHwRev = 0
// firmware image
let mutable iwlFwBuf = 0          // buf handle of the .ucode file
let mutable iwlSecTab = 0         // page: (addr, len) per SEC_RT TLV, len -1 = separator
let mutable iwlSecCount = 0
let mutable iwlImlAddr = 0
let mutable iwlImlLen = 0
let mutable iwlPhySku = 0
let mutable iwlPnvmBuf = 0
let mutable iwlSkuA = 0
let mutable iwlSkuB = 0
let mutable iwlSkuC = 0
// DMA
let mutable iwlCtxt = 0           // page: context info (104 B) at +0, prph info page separate
let mutable iwlPrphInfo = 0
let mutable iwlScratch = 0        // prph scratch (1660 B)
let mutable iwlIml = 0
let mutable iwlPnvmDma = 0
let mutable iwlRxFree = 0         // free RBD table (16 B each)
let mutable iwlRxUsed = 0         // completion table (32 B each)
let mutable iwlRxStts = 0         // status word page
let mutable iwlRbTab = 0          // page: RB address per rbid-1 (8 B each)
let mutable iwlRxRead = 0         // next completion index (12-bit)
let mutable iwlRxWrite = 0        // free entries posted (counter)
let mutable iwlCmdTfd = 0
let mutable iwlCmdBufs = 0        // iwlCmdN pages
let mutable iwlCmdPtr = 0         // 16-bit write pointer
let mutable iwlCmdScratch = 0     // page to build command payloads
let mutable iwlResp = 0           // page: last command response payload
let mutable iwlRespLen = 0
let mutable iwlRespSeq = -1
// TX data queue
let mutable iwlTxQid = 0          // firmware queue id (0 = none)
let mutable iwlTxTfd = 0
let mutable iwlTxBc = 0
let mutable iwlTxHdr = 0          // 128 B per slot: cmd hdr + tx cmd + 802.11 hdr, SNAP at +96
let mutable iwlTxSlotBuf = 0      // page: buf handle per slot (8 B), cookie per slot at +2048
let mutable iwlTxPtr = 0          // 16-bit write pointer
let mutable iwlTxInFlight = 0
let mutable iwlTxSeqCtl = 0       // 802.11 sequence number
// firmware state
let mutable iwlAlive = 0
let mutable iwlPnvmDone = 0
let mutable iwlInitDone = 0
let mutable iwlScanning = 0
let mutable iwlScanUid = 0
let mutable iwlScanCookie = 0
let mutable iwlScanStatus = 0
let mutable iwlSessionStarted = 0
let mutable iwlErrors = 0
let mutable iwlIrqs = 0
let mutable iwlRxPkts = 0
let mutable iwlRfkill = 0
// connection
let mutable iwlLinkUp = 0         // link/phy/sta set up (joined)
let mutable iwlAssoc = 0
let mutable iwlBssidLo = 0
let mutable iwlBssidHi = 0
let mutable iwlChan = 0
let mutable iwlBand = 0
let mutable iwlPtk = 0            // pairwise key installed
let mutable iwlPort = 0           // port authorized
// rings
let mutable iwlCmdRing = 0        // wlan -> driver
let mutable iwlEvtRing = 0        // driver -> wlan
let mutable iwlNdTx = 0
let mutable iwlNdRx = 0
let mutable iwlNdCtl = 0
let mutable iwlNdEvt = 0

let iwlTag () = putS "[IWL] "

// ---------------------------------------------------------------- MMIO
let iwlR (off: int) = ptrRead32 (iwlBar + off) &&& iwlMask32
let iwlW (off: int) (v: int) = ptrWrite32 (iwlBar + off) (v &&& iwlMask32)
let iwlW64 (off: int) (v: int) =
    iwlW off (v &&& iwlMask32)
    iwlW (off + 4) ((v >>> 32) &&& iwlMask32)
let iwlSetBit (off: int) (m: int) = iwlW off (iwlR off ||| m)
let iwlClrBit (off: int) (m: int) = iwlW off (iwlR off &&& ~~~m)

// Poll (off & mask) = want for up to us microseconds; 1 = ok
let iwlPoll (off: int) (mask: int) (want: int) (us: int) =
    let mutable ok = 0
    let mutable t = 0
    while ok = 0 && t < us do
        if (iwlR off &&& mask) = want then ok <- 1
        else
            delayUs 10
            t <- t + 10
    if (iwlR off &&& mask) = want then 1 else ok

// NIC access (iwl_trans_grab_nic_access): MAC_ACCESS_REQ + clock ready
let iwlGrab () =
    iwlSetBit csrGpCntrl gpMacAccessReq
    iwlPoll csrGpCntrl gpMacClockReady gpMacClockReady 20000
let iwlRelease () = iwlClrBit csrGpCntrl gpMacAccessReq

let iwlPrphW (addr: int) (v: int) =
    let _ = iwlGrab ()
    iwlW csrPrphWaddr ((addr &&& 0xFFFFFF) ||| (3 <<< 24))
    iwlW csrPrphWdat v
    iwlRelease ()

let iwlPrphR (addr: int) =
    let _ = iwlGrab ()
    iwlW csrPrphRaddr ((addr &&& 0xFFFFFF) ||| (3 <<< 24))
    let v = iwlR csrPrphRdat
    iwlRelease ()
    v

// ---------------------------------------------------------------- memory
let iwlDma (bytes: int) =
    let pages = (bytes + 4095) / 4096
    let p = pageAllocContiguous pages
    if p <> 0 then memzero p (pages * 4096)
    p

// ---------------------------------------------------------------- PCI
let iwlIsOurs (vd: int) =
    let vid = vd &&& 0xFFFF
    let did = (vd >>> 16) &&& 0xFFFF
    if vid = 0x8086 && (did = 0x51F0 || did = 0x7AF0 || did = 0x51F1 || did = 0x7A70) then did else 0

let iwlFind () =
    let lastBus = if pciEcamBase <> 0 && pciEcamBusEnd > 0 then pciEcamBusEnd else 0
    let mutable found = 0
    let mutable bus = 0
    while bus <= lastBus && found = 0 do
        let mutable dev = 0
        while dev < 32 && found = 0 do
            let mutable fn = 0
            while fn < 8 && found = 0 do
                let vd = pciRead32 bus dev fn 0
                if vd &&& 0xFFFF <> 0xFFFF then
                    let did = iwlIsOurs vd
                    if did <> 0 then
                        iwlBus <- bus
                        iwlDev <- dev
                        iwlFn <- fn
                        iwlDevId <- did
                        found <- 1
                fn <- fn + 1
            dev <- dev + 1
        bus <- bus + 1
    found

let iwlBarBase () =
    let lo = pciRead32 iwlBus iwlDev iwlFn 0x10 &&& iwlMask32
    if (lo &&& 6) = 4 then
        let hi = pciRead32 iwlBus iwlDev iwlFn 0x14 &&& iwlMask32
        (hi <<< 32) ||| (lo &&& ~~~0xF)
    else lo &&& ~~~0xF

// MSI ISR stub: set the flag word, wake its waiter, EOI.
let iwlWriteStub (stub: int) (flagAddr: int) =
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let code = [| 0x50; 0x51; 0x52;
                  0xB9; flagAddr &&& 0xFF; (flagAddr >>> 8) &&& 0xFF; (flagAddr >>> 16) &&& 0xFF; (flagAddr >>> 24) &&& 0xFF;
                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;
                  0x8B; 0x41; 0x04;
                  0x85; 0xC0;
                  0x74; 0x11;
                  0x48; 0x89; 0xC2;
                  0xB8; 0x03; 0x00; 0x00; 0x00;
                  0xB9; 0x01; 0x00; 0x00; 0x00;
                  0xF0; 0x0F; 0xB1; 0x0A;
                  0xB9; eoiAddr &&& 0xFF; (eoiAddr >>> 8) &&& 0xFF; (eoiAddr >>> 16) &&& 0xFF; (eoiAddr >>> 24) &&& 0xFF;
                  0x31; 0xC0;
                  0x89; 0x01;
                  0x5A; 0x59; 0x58;
                  0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length code do
        ptrWrite8 (stub + i) code.[i]
        i <- i + 1

let iwlSetupIrq () =
    let page = pageAllocContiguous 1
    iwlFlag <- page
    if page <> 0 then
        memzero page 4096
        iwlWriteStub (page + 2048) page
        idtSetEntry iwlVector (page + 2048)
        let cap = pciFindCap iwlBus iwlDev iwlFn 0x05
        if cap <> 0 then
            let ctl = pciRead16 iwlBus iwlDev iwlFn (cap + 2)
            pciWrite32 iwlBus iwlDev iwlFn (cap + 4) (0xFEE <<< 20)
            if ctl &&& 0x80 <> 0 then
                pciWrite32 iwlBus iwlDev iwlFn (cap + 8) 0
                pciWrite16 iwlBus iwlDev iwlFn (cap + 12) iwlVector
            else pciWrite16 iwlBus iwlDev iwlFn (cap + 8) iwlVector
            pciWrite16 iwlBus iwlDev iwlFn (cap + 2) ((ctl &&& ~~~0x70) ||| 1)
            pciWrite16 iwlBus iwlDev iwlFn 0x04 (pciRead16 iwlBus iwlDev iwlFn 0x04 ||| 0x400)
            iwlIrqMode <- 1

// ---------------------------------------------------------------- firmware image
let iwlSecAddr (i: int) = ptrRead64 (iwlSecTab + i * 16)
let iwlSecLen (i: int) = ptrRead64 (iwlSecTab + i * 16 + 8)
let iwlSepLmac = (0xFFFF <<< 16) ||| 0xCCCC
let iwlSepPaging = (0xAAAA <<< 16) ||| 0xBBBB

// Parse the TLV image: SEC_RT sections, IML, PHY SKU.  1 = ok.
// FW_CMD_VERSIONS (TLV 48): {cmd, group, cmd_ver, notif_ver} entries
let mutable iwlCmdVerTab = 0
let mutable iwlCmdVerLen = 0
let iwlCmdVer (grp: int) (cmd: int) (dflt: int) =
    let mutable v = dflt
    let mutable i = 0
    while i + 4 <= iwlCmdVerLen do
        if rd8 (iwlCmdVerTab + i) = cmd && rd8 (iwlCmdVerTab + i + 1) = grp then v <- rd8 (iwlCmdVerTab + i + 2)
        i <- i + 4
    v

let iwlParseUcode (h: int) =
    let bp = bufAddr h
    let size = bufLen h
    if size < 88 || rd32le bp <> 0 || rd32le (bp + 4) <> 0x0a4c5749 then 0
    else
        iwlSecTab <- iwlDma 4096
        let mutable off = 88
        while off + 8 <= size do
            let t = rd32le (bp + off)
            let l = rd32le (bp + off + 4)
            let d = bp + off + 8
            if t = 19 && iwlSecCount < 250 then
                let so = rd32le d
                ptrWrite64 (iwlSecTab + iwlSecCount * 16) (d + 4)
                ptrWrite64 (iwlSecTab + iwlSecCount * 16 + 8) (if so = iwlSepLmac || so = iwlSepPaging then -1 else l - 4)
                iwlSecCount <- iwlSecCount + 1
            if t = 52 then
                iwlImlAddr <- d
                iwlImlLen <- l
            if t = 23 then iwlPhySku <- rd32le d
            if t = 48 then
                iwlCmdVerTab <- d
                iwlCmdVerLen <- l
            off <- off + 8 + ((l + 3) &&& ~~~3)
        if iwlSecCount > 0 && iwlImlLen > 0 then 1 else 0

// Copy sections [from, first separator) into their own DMA chunks; their
// addresses go to the dram array at scratch + arrOff.  Returns the index
// after the separator.
let iwlPlaceSections (from: int) (arrOff: int) =
    let mutable i = from
    let mutable n = 0
    let mutable fin = 0
    while fin = 0 && i < iwlSecCount do
        let len = iwlSecLen i
        if len < 0 then fin <- 1
        else
            let p = iwlDma len
            memCopy p (iwlSecAddr i) len
            ptrWrite64 (iwlScratch + arrOff + 8 * n) p
            n <- n + 1
        i <- i + 1
    iwlTag ()
    putS "dram "
    putd n
    putS " sections at scratch+"
    putd arrOff
    nl ()
    i

// ---------------------------------------------------------------- RX queue 0
let iwlRbAddr (rbid: int) = ptrRead64 (iwlRbTab + (rbid - 1) * 8)

// Post free RBD for rbid at the next free slot
let iwlRxPost (rbid: int) =
    let e = iwlRxFree + (iwlRxWrite &&& (iwlRxN - 1)) * 16
    ptrWrite64 e rbid
    ptrWrite64 (e + 8) (iwlRbAddr rbid)
    iwlRxWrite <- iwlRxWrite + 1

let iwlRxKick () = iwlW csrRfhQ0Widx ((iwlRxWrite &&& (iwlRxN - 1)) &&& ~~~7)

let iwlRxAlloc () =
    iwlRxFree <- iwlDma (iwlRxN * 16)
    iwlRxUsed <- iwlDma (iwlRxN * 32)
    iwlRxStts <- iwlDma 4096
    iwlRbTab <- iwlDma 4096
    let mutable i = 0
    while i < iwlRxN do
        let rb = pageAlloc ()
        ptrWrite64 (iwlRbTab + i * 8) rb
        i <- i + 1
    // stock all but 8 entries (the ring keeps one write group free)
    iwlRxWrite <- 0
    iwlRxRead <- 0
    i <- 1
    while i <= iwlRxN - 8 do
        iwlRxPost i
        i <- i + 1

// ---------------------------------------------------------------- command queue
let iwlCmdAlloc () =
    iwlCmdTfd <- iwlDma (iwlCmdN * iwlTfdBytes)
    iwlCmdBufs <- iwlDma (iwlCmdN * 4096)
    iwlCmdScratch <- iwlDma 4096
    iwlResp <- iwlDma 4096
    iwlCmdPtr <- 0

// Write a TFD: tbs as (addr, len) pairs from a little table
let iwlTfdSet (tfd: int) (n: int) =
    memzero tfd iwlTfdBytes
    wr16le tfd n

let iwlTfdTb (tfd: int) (i: int) (addr: int) (len: int) =
    let o = tfd + 2 + i * 10
    wr16le o len
    ptrWrite32 (o + 2) (addr &&& iwlMask32)
    ptrWrite32 (o + 6) ((addr >>> 32) &&& iwlMask32)

// Enqueue a host command (wide header) from iwlCmdScratch; returns its seq
let iwlCmdSend (grp: int) (cmd: int) (len: int) =
    let slot = iwlCmdPtr &&& (iwlCmdN - 1)
    let b = iwlCmdBufs + slot * 4096
    ptrWrite8 b cmd
    ptrWrite8 (b + 1) grp
    wr16le (b + 2) slot
    wr16le (b + 4) len
    ptrWrite8 (b + 6) 0
    ptrWrite8 (b + 7) 0
    memCopy (b + 8) iwlCmdScratch len
    let total = 8 + len
    let tfd = iwlCmdTfd + slot * iwlTfdBytes
    if total > 20 then
        iwlTfdSet tfd 2
        iwlTfdTb tfd 0 b 20
        iwlTfdTb tfd 1 (b + 20) (total - 20)
    else
        iwlTfdSet tfd 1
        iwlTfdTb tfd 0 b total
    iwlCmdPtr <- (iwlCmdPtr + 1) &&& (iwlCmdN - 1)
    iwlRespSeq <- -1
    iwlW csrWrptr iwlCmdPtr
    slot

// Clear the scratch payload area
let iwlCmdBegin () = memzero iwlCmdScratch 2048
let iwlP32 (o: int) (v: int) = wr32le (iwlCmdScratch + o) v
let iwlP16 (o: int) (v: int) = wr16le (iwlCmdScratch + o) v
let iwlP8 (o: int) (v: int) = ptrWrite8 (iwlCmdScratch + o) v
let iwlPMac (o: int) (lo: int) (hi: int) = macPut (iwlCmdScratch + o) lo hi
let iwlPMemcpy (o: int) (src: int) (n: int) = memCopy (iwlCmdScratch + o) src n

// ---------------------------------------------------------------- error report
let iwlFail (what: string) =
    iwlErrors <- iwlErrors + 1
    iwlTag ()
    putS "ERROR: "
    putS what
    nl ()

// ---------------------------------------------------------------- RX: frames to wlan / stack
let iwlBandOf (phyBand: int) = if phyBand = 1 then wfBand2 elif phyBand = 2 then wfBand6 else wfBand5

// Scan results without a wlan proc yet (bring-up print): one line per beacon BSSID seen
let mutable iwlSeenTab = 0
let mutable iwlSeenN = 0
let iwlPrintBss (f: int) (len: int) (chan: int) (rssi: int) =
    let lo = macLoAt (f + 16)
    let hi = macHiAt (f + 16)
    let mutable seen = 0
    let mutable i = 0
    while i < iwlSeenN do
        if ptrRead64 (iwlSeenTab + i * 8) = (lo ||| (hi <<< 32)) then seen <- 1
        i <- i + 1
    if seen = 0 && iwlSeenN < 500 then
        ptrWrite64 (iwlSeenTab + iwlSeenN * 8) (lo ||| (hi <<< 32))
        iwlSeenN <- iwlSeenN + 1
        iwlTag ()
        putS "bss "
        putMac lo hi
        putS " ch "
        putd chan
        putS " rssi "
        putd rssi
        let ie = ieFind (f + 36) (len - 36) ieSsid
        if ie <> 0 then
            putS " ssid '"
            putBytesStr (ie + 2) (rd8 (ie + 1))
            putS "'"
        nl ()

let iwlRxMgmt (f: int) (len: int) (band: int) (chan: int) (rssi: int) (status: int) =
    let prot = rd8 (f + 1) &&& 0x40
    let dec = if status &&& 0x800 <> 0 then 1 else 0
    if prot = 0 || dec = 1 then
        let skip = if prot <> 0 then 8 else 0
        let flen = len - skip
        if iwlEvtRing <> 0 then
            let h = wfMsgAlloc wfkRxMgmt flen
            if h > 0 then
                let t = wfTailAddr h
                memCopy t f 24
                memCopy (t + 24) (f + 24 + skip) (flen - 24)
                if prot <> 0 then ptrWrite8 (t + 1) (rd8 (t + 1) &&& ~~~0x40)
                let mutable m = structAt<WfRxMgmt> (wfBody h)
                m.band <- band
                m.chan <- chan
                m.rssi <- rssi
                m.len <- flen
                m.flags <- dec
                wfSend iwlEvtRing h |> ignore
        else
            let st = rd8 f
            if (st = fcBeacon || st = fcProbeResp) && iwlSeenTab <> 0 then iwlPrintBss f len chan rssi

let mutable iwlRxData = 0
let mutable iwlRxDrop = 0
let mutable iwlRxEapolN = 0

// Data frame from the AP (FromDS): to an 802.3 frame (DA = A1, SA = A3)
let iwlRxDataFrame (f: int) (len: int) (status: int) =
    let fc = rd8 f
    let fc1 = rd8 (f + 1)
    let sub = (fc >>> 4) &&& 0xF
    let hl0 = if (fc1 &&& 3) = 3 then 30 else 24
    let hl = if sub &&& 8 <> 0 then hl0 + 2 else hl0
    let prot = fc1 &&& 0x40
    let dec = if status &&& 0x800 <> 0 then 1 else 0
    if sub &&& 4 <> 0 then ()
    elif (fc1 &&& 3) <> 2 || prot <> 0 && dec = 0 then iwlRxDrop <- iwlRxDrop + 1
    else
        let p = f + hl + (if prot <> 0 then 8 else 0)
        let plen = len - (p - f)
        if plen < 8 || llcSnapOk p = 0 then iwlRxDrop <- iwlRxDrop + 1
        else
            let et = rd16be (p + 6)
            let elen = 14 + plen - 8
            if et = 0x888E then
                iwlRxEapolN <- iwlRxEapolN + 1
                let h = wfMsgAlloc wfkRxEapol elen
                if h > 0 then
                    let t = wfTailAddr h
                    memCopy t (f + 4) 6
                    memCopy (t + 6) (f + 16) 6
                    memCopy (t + 12) (p + 6) (plen - 6)
                    let mutable m = structAt<WfEapol> (wfBody h)
                    m.len <- elen
                    wfSend iwlEvtRing h |> ignore
            elif iwlPort = 1 && iwlNdRx <> 0 && elen <= 1518 then
                let h = ndBufAlloc ()
                if h > 0 then
                    let t = ndFrame h
                    memCopy t (f + 4) 6
                    memCopy (t + 6) (f + 16) 6
                    memCopy (t + 12) (p + 6) (plen - 6)
                    ndSetLen h elen
                    iwlRxData <- iwlRxData + 1
                    if ndDrvDeliver iwlNdRx h = 0 then iwlRxDrop <- iwlRxDrop + 1
            else iwlRxDrop <- iwlRxDrop + 1

// RX_MPDU notification: 64-byte descriptor then the MPDU
let iwlOnRxMpdu (pl: int) (plen: int) =
    let mlen = rd16le pl
    let status = rd32le (pl + 12)
    let band = iwlBandOf ((rd8 (pl + 7) >>> 6) &&& 3)
    let chan = rd8 (pl + 42)
    let rssi = 0 - rd8 (pl + 40)
    let f = pl + 64
    if mlen >= 24 && 64 + mlen <= plen && (status &&& 1) <> 0 then
        let ftype = (rd8 f >>> 2) &&& 3
        if ftype = 0 then iwlRxMgmt f mlen band chan rssi status
        elif ftype = 2 then iwlRxDataFrame f mlen status

// ---------------------------------------------------------------- TX completion
let iwlSlotBuf (slot: int) = ptrRead64 (iwlTxSlotBuf + slot * 8)
let iwlSlotCookie (slot: int) = ptrRead64 (iwlTxSlotBuf + 2048 + slot * 8)
let mutable iwlTxOk = 0
let mutable iwlTxFail = 0

let iwlOnTxResp (seq: int) (pl: int) =
    let slot = seq &&& (iwlTxN - 1)
    let st = rd16le (pl + 40) &&& 0xFF
    let ok = if st = 1 then 1 else 0
    if ok = 1 then iwlTxOk <- iwlTxOk + 1 else iwlTxFail <- iwlTxFail + 1
    let h = iwlSlotBuf slot
    if h > 0 then bufRelease h
    ptrWrite64 (iwlTxSlotBuf + slot * 8) 0
    let c = iwlSlotCookie slot
    ptrWrite64 (iwlTxSlotBuf + 2048 + slot * 8) 0
    if iwlTxInFlight > 0 then iwlTxInFlight <- iwlTxInFlight - 1
    if c <> 0 then wfDrvEvent iwlEvtRing wfkTxStatus c ok

// ---------------------------------------------------------------- notifications
let iwlOnAlive (pl: int) =
    let st = rd16le pl
    iwlSkuA <- rd32le (pl + 116)
    iwlSkuB <- rd32le (pl + 120)
    iwlSkuC <- rd32le (pl + 124)
    iwlTag ()
    putS "ALIVE status="
    putx16 st
    putS " lmac "
    putd (rd32le (pl + 4))
    putc 46
    putx32 (rd32le (pl + 8))
    putS " sku "
    putx32 iwlSkuA
    nl ()
    iwlAlive <- if st = 0xCAFE then 1 else 2

let iwlOnNotif (grp: int) (cmd: int) (pl: int) (plen: int) =
    let legacy = grp = 0 || grp = 1
    if legacy && cmd = 0xc1 then iwlOnRxMpdu pl plen
    elif legacy && cmd = 1 then iwlOnAlive pl
    elif legacy && cmd = 4 then iwlInitDone <- 1
    elif grp = grpRegNvm && cmd = 0xfe then iwlPnvmDone <- 1
    elif legacy && cmd = 0x0f then
        iwlScanStatus <- rd8 (pl + 6)
        iwlScanning <- 0
        if iwlEvtRing <> 0 then wfDrvDone iwlEvtRing iwlScanCookie wfkScan (if iwlScanStatus = 1 then 0 else iwlScanStatus) 0
    elif grp = grpMacConf && cmd = 0xfb then
        iwlSessionStarted <- rd32le (pl + 8)
    elif (grp = grpMacConf && cmd = 0xf6) || (legacy && cmd = 0xa2) then
        if iwlLinkUp = 1 then wfDrvEvent iwlEvtRing wfkBeaconLoss 0 0

// One RX packet at p (one per RB)
let iwlRxPacket (p: int) =
    let lnf = rd32le p
    let size = lnf &&& 0x3FFF
    if size >= 4 && size <= 4088 then
        iwlRxPkts <- iwlRxPkts + 1
        let cmd = rd8 (p + 4)
        let grp = rd8 (p + 5)
        let seq = rd16le (p + 6)
        let pl = p + 8
        let plen = size - 4
        if seq &&& 0x8000 <> 0 then iwlOnNotif grp cmd pl plen
        else
            let qid = (seq >>> 8) &&& 0x1F
            if qid = 0 then
                let n = if plen > 4096 then 4096 else plen
                memCopy iwlResp pl n
                iwlRespLen <- n
                iwlRespSeq <- seq &&& 0xFF
            elif cmd = 0x1c then iwlOnTxResp seq pl

// Reap closed RBs of queue 0 and give them back
let iwlRxService () =
    let closed = rd16le iwlRxStts &&& 0xFFF
    let mutable n = 0
    while iwlRxRead <> closed do
        let cd = iwlRxUsed + (iwlRxRead &&& (iwlRxN - 1)) * 32
        let rbid = rd16le (cd + 4)
        if rbid >= 1 && rbid <= iwlRxN then
            iwlRxPacket (iwlRbAddr rbid)
            iwlRxPost rbid
        iwlRxRead <- (iwlRxRead + 1) &&& 0xFFF
        n <- n + 1
    if n > 0 then iwlRxKick ()
    n

// Interrupt causes (MSI/legacy): ack, react, then reap RX
let iwlService () =
    let st = iwlR csrInt
    if st <> 0 && st <> iwlMask32 then
        iwlW csrInt st
        if st &&& intAlive <> 0 then iwlRxKick ()
        if st &&& intRfKill <> 0 then
            let rk = if iwlR csrGpCntrl &&& gpRfKillSw = 0 then 1 else 0
            if rk <> iwlRfkill then
                iwlRfkill <- rk
                iwlTag ()
                putS (if rk = 1 then "rfkill ON\n" else "rfkill off\n")
                if iwlEvtRing <> 0 then wfDrvEvent iwlEvtRing wfkRfkill rk 0
        if st &&& (intSwErr ||| intHwErr) <> 0 then iwlFail "firmware/hardware error interrupt"
    iwlRxService () |> ignore

// Wait up to ms for cond, servicing the device
let iwlWaitUntil (ms: int) (cond: unit -> bool) =
    let deadline = cpuRdtsc () + wfMs ms
    iwlService ()
    while not (cond ()) && cpuRdtsc () < deadline do
        let _ = sync (WaitFlag iwlFlag) (wfMs 2)
        iwlService ()
    if cond () then 1 else 0

// Send a command and wait for its response (1 = got it)
let iwlCmd (grp: int) (cmd: int) (len: int) =
    let seq = iwlCmdSend grp cmd len
    let ok = iwlWaitUntil 500 (fun () -> iwlRespSeq = seq)
    if ok = 0 then
        iwlTag ()
        putS "ERROR: no response to command "
        putx8 grp
        putc 46
        putx8 cmd
        nl ()
        iwlErrors <- iwlErrors + 1
    ok

// ---------------------------------------------------------------- boot
let iwlCtxtBuild () =
    iwlCtxt <- iwlDma 4096
    iwlPrphInfo <- iwlDma 4096
    iwlScratch <- iwlDma 4096
    let c = iwlCtxt
    ptrWrite64 (c + 8) iwlPrphInfo
    ptrWrite64 (c + 16) iwlRxStts
    ptrWrite64 (c + 24) (iwlPrphInfo + 2048)
    ptrWrite64 (c + 32) (iwlPrphInfo + 3072)
    ptrWrite64 (c + 52) iwlCmdTfd
    ptrWrite64 (c + 60) iwlRxUsed
    wr16le (c + 68) 2                 // TFD_QUEUE_CB_SIZE(32) = log2(32) - 3
    wr16le (c + 70) iwlRxLog          // RX_QUEUE_CB_SIZE(256)
    ptrWrite64 (c + 88) iwlScratch
    wr32le (c + 96) 1660              // offsetofend(prph_scratch, dram.common)
    let s = iwlScratch
    wr16le s (iwlHwRev &&& 0xFFFF)    // version.mac_id
    wr16le (s + 2) 0
    wr16le (s + 4) (1668 / 4)         // sizeof(prph_scratch) / 4
    // control: RB_SIZE_4K | MTR_MODE | MTR_FORMAT_256B
    wr32le (s + 8) ((1 <<< 16) ||| (1 <<< 17) ||| (3 <<< 18))
    ptrWrite64 (s + 48) iwlRxFree     // rbd_cfg.free_rbd_addr
    // firmware sections: lmac | CPU1_CPU2 separator | umac | PAGING separator | paging
    let a = iwlPlaceSections 0 636
    let b = iwlPlaceSections a 124
    iwlPlaceSections b 1148 |> ignore
    iwlIml <- iwlDma iwlImlLen
    memCopy iwlIml iwlImlAddr iwlImlLen

// apm init + context-info kick (iwl_trans_pcie_gen2_start_fw for AX210)
let iwlStartFw () =
    iwlW csrReset 0x80                                   // SW_RESET
    delayUs 2000
    iwlSetBit csrGpCntrl gpInitDone
    if iwlPoll csrGpCntrl gpMacClockReady gpMacClockReady 25000 = 0 then iwlFail "MAC clock not ready"
    iwlW csrInt iwlMask32
    iwlW csrUcodeGp1Clr (2 ||| 4)                        // SW_BIT_RFKILL | CMD_BLOCKED
    iwlW csrInt iwlMask32
    iwlRfkill <- if iwlR csrGpCntrl &&& gpRfKillSw = 0 then 1 else 0
    iwlW csrIntMask iwlIntMask
    iwlSetBit csrMacShadowCtrl ((0x800 <<< 20) ||| 0xFFFFF)
    iwlCtxtBuild ()
    iwlRxKick ()
    iwlW64 csrCtxtInfoAddr iwlCtxt
    iwlW64 csrImlDataAddr iwlIml
    iwlW csrImlSize iwlImlLen
    iwlSetBit csrHwIfConfig 2                            // CSR_AUTO_FUNC_BOOT_ENA
    iwlPrphW prphCpuInitRun 1
    iwlWaitUntil 3000 (fun () -> iwlAlive <> 0)

// PNVM: the payload chunks of the SKU section matching ALIVE's sku_id, contiguous
let iwlLoadPnvm () =
    if iwlPnvmBuf <= 0 then 0
    else
        let bp = bufAddr iwlPnvmBuf
        let size = bufLen iwlPnvmBuf
        iwlPnvmDma <- iwlDma (size + 4096)
        let mutable inSku = 0
        let mutable used = 0
        let mutable chunks = 0
        let mutable off = 0
        while off + 8 <= size do
            let t = rd32le (bp + off)
            let l = rd32le (bp + off + 4)
            let d = bp + off + 8
            if t = 64 then
                inSku <- if rd32le d = iwlSkuA && rd32le (d + 4) = iwlSkuB && rd32le (d + 8) = iwlSkuC then 1 else 0
            if t = 19 && inSku = 1 && l > 4 then
                memCopy (iwlPnvmDma + used) (d + 4) (l - 4)
                used <- used + l - 4
                chunks <- chunks + 1
            off <- off + 8 + ((l + 3) &&& ~~~3)
        iwlTag ()
        putS "PNVM "
        putd chunks
        putS " chunks "
        putd used
        putS " bytes for sku "
        putx32 iwlSkuA
        nl ()
        if used = 0 then 0
        else
            ptrWrite64 (iwlScratch + 16) iwlPnvmDma
            wr32le (iwlScratch + 24) used
            iwlPrphW prphDoorbellIsr6 doorbellPnvm
            iwlWaitUntil 1000 (fun () -> iwlPnvmDone = 1)

// ---------------------------------------------------------------- MVM init commands
let iwlInitCmds () =
    let mutable ok = 1
    iwlCmdBegin ()
    iwlP32 0 2                                           // INIT_EXTENDED_CFG: BIT(IWL_INIT_NVM)
    ok <- ok &&& iwlCmd grpSystem 0x03 4
    iwlCmdBegin ()
    ok <- ok &&& iwlCmd grpRegNvm 0x00 4                 // NVM_ACCESS_COMPLETE
    if iwlWaitUntil 1000 (fun () -> iwlInitDone = 1) = 0 then
        iwlFail "no INIT_COMPLETE"
        ok <- 0
    iwlCmdBegin ()
    ok <- ok &&& iwlCmd grpRegNvm 0x02 4                 // NVM_GET_INFO
    let macSku = rd32le (iwlResp + 8)
    let lar = rd32le (iwlResp + 20)
    iwlTag ()
    putS "NVM mac_sku="
    putx32 macSku
    putS " lar="
    putd lar
    putS " channels="
    putd (rd32le (iwlResp + 24))
    nl ()
    iwlCmdBegin ()
    iwlP32 0 3
    ok <- ok &&& iwlCmd grpLong 0x98 4                   // TX_ANT_CONFIGURATION: A+B
    iwlCmdBegin ()
    iwlP32 0 iwlPhySku
    // PHY_CONFIGURATION: v3 = 28 B (+ calib/filter chains), else 12 B
    ok <- ok &&& iwlCmd grpLong 0x6a (if iwlCmdVer 0 0x6a 1 = 3 then 28 else 12)
    iwlCmdBegin ()
    iwlP16 0 ((85 <<< 8) ||| 83)                         // MCC_UPDATE "US"
    ok <- ok &&& iwlCmd grpLong 0xc8 28
    // MAC context 0: BSS station, not associated
    iwlCmdBegin ()
    iwlP32 0 0
    iwlP32 4 1
    iwlP32 8 5
    iwlPMac 12 iwlMacLo iwlMacHi
    iwlP32 20 (4 ||| 8 ||| 16)                           // ACCEPT_GRP | BEACON | BCAST_PROBE_RESP
    ok <- ok &&& iwlCmd grpMacConf 0x08 52
    ok

// ---------------------------------------------------------------- scan (SCAN_REQ_UMAC v17)
let iwlPhyBand (band: int) = if band = wfBand2 then 1 elif band = wfBand6 then 2 else 0

let iwlScanChan (n: int) (band: int) (ch: int) (flags: int) =
    let o = 48 + 8 * n
    iwlP32 o (flags ||| (iwlPhyBand band <<< 30))
    iwlP8 (o + 4) ch
    iwlP8 (o + 5) 1                                      // iter_count

// Probe template: header + empty SSID | band IEs | common IEs (offsets in buf @616)
let iwlScanTemplate () =
    let b = iwlCmdScratch + 616
    ptrWrite8 b 0x40
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (b + 4 + i) 0xFF
        ptrWrite8 (b + 16 + i) 0xFF
        i <- i + 1
    macPut (b + 10) iwlMacLo iwlMacHi
    // empty SSID element at 24..25 (zeroed)
    iwlP16 596 0
    iwlP16 598 26
    // 2.4 GHz: rates 1/2/5.5/11 (basic), ext rates, DS parameter set
    let r2 = [| 1; 4; 0x82; 0x84; 0x8b; 0x96; 50; 8; 0x0c; 0x12; 0x18; 0x24; 0x30; 0x48; 0x60; 0x6c; 3; 1; 0 |]
    i <- 0
    while i < Array.length r2 do
        ptrWrite8 (b + 26 + i) r2.[i]
        i <- i + 1
    iwlP16 600 26
    iwlP16 602 (Array.length r2)
    // 5 / 6 GHz: OFDM rates
    let r5 = [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    let o5 = 26 + Array.length r2
    i <- 0
    while i < Array.length r5 do
        ptrWrite8 (b + o5 + i) r5.[i]
        i <- i + 1
    iwlP16 604 o5
    iwlP16 606 (Array.length r5)
    iwlP16 608 o5
    iwlP16 610 (Array.length r5)
    iwlP16 612 (o5 + Array.length r5)
    iwlP16 614 0

// One SCAN_REQ_UMAC for the bands in mask (wfCapBand*): 2.4 + 5 GHz active
// where the regulatory domain allows, 6 GHz PSC channels passive (53 <= 67)
let iwlScanStart (bands: int) (ssid: int) (ssidLen: int) =
    iwlCmdBegin ()
    iwlScanUid <- (iwlScanUid + 1) &&& 7
    iwlP32 0 iwlScanUid
    iwlP16 8 2                                           // PASS_ALL
    iwlP8 11 0                                           // MAC context 0
    let sb = if ssidLen > 0 then 1 else 0
    let mutable n = 0
    if bands &&& wfCapBand2 <> 0 then
        let mutable c = 1
        while c <= 13 do
            iwlScanChan n wfBand2 c sb
            n <- n + 1
            c <- c + 1
    if bands &&& wfCapBand5 <> 0 then
        let mutable c = 36
        while c <= 165 do
            iwlScanChan n wfBand5 c sb
            n <- n + 1
            c <- c + 4
            if c = 68 then c <- 100
            if c = 148 then c <- 149
    if bands &&& wfCapBand6 <> 0 then
        let mutable c = 5
        while c <= 229 do
            iwlScanChan n wfBand6 c (1 <<< 26)
            n <- n + 1
            c <- c + 16
    iwlP8 45 n
    iwlScanTemplate ()
    if ssidLen > 0 then
        iwlP8 1132 ieSsid
        iwlP8 1133 ssidLen
        iwlPMemcpy 1134 ssid ssidLen
    iwlScanning <- 1
    iwlScanStatus <- 0
    let ok = iwlCmd grpLong 0x0d 1940
    if ok = 0 then iwlScanning <- 0
    ok

// ---------------------------------------------------------------- TX data queue
let iwlCmdPeer () = 0                  // AP station id
let iwlLinkId = 0
let iwlPhyId = 0

let iwlTxAlloc () =
    if iwlTxTfd = 0 then
        iwlTxTfd <- iwlDma (iwlTxN * iwlTfdBytes)
        iwlTxBc <- iwlDma 4096
        iwlTxHdr <- iwlDma (iwlTxN * 128)
        iwlTxSlotBuf <- iwlDma 4096

// SCD_QUEUE_CONFIG ADD: tid 0 queue for the AP station (sta 0); 1 = ok
let iwlTxQueueAdd () =
    iwlTxAlloc ()
    memzero iwlTxTfd (iwlTxN * iwlTfdBytes)
    memzero iwlTxBc 4096
    iwlTxPtr <- 0
    iwlTxInFlight <- 0
    iwlCmdBegin ()
    iwlP32 0 0
    iwlP32 4 1
    iwlP8 8 0
    iwlP32 16 5                                         // TFD_QUEUE_CB_SIZE(256)
    ptrWrite64 (iwlCmdScratch + 20) iwlTxBc
    ptrWrite64 (iwlCmdScratch + 28) iwlTxTfd
    if iwlCmd grpDataPath 0x17 36 = 0 then 0
    else
        iwlTxQid <- rd16le iwlResp
        iwlTag ()
        putS "tx queue "
        putd iwlTxQid
        nl ()
        if iwlTxQid > 0 then 1 else 0

let iwlTxQueueRemove () =
    if iwlTxQid > 0 then
        iwlCmdBegin ()
        iwlP32 0 1
        iwlP32 4 1
        iwlP32 8 0
        iwlCmd grpDataPath 0x17 36 |> ignore
        // frames still owned by the queue are dropped with it
        let mutable i = 0
        while i < iwlTxN do
            let h = iwlSlotBuf i
            if h > 0 then bufRelease h
            ptrWrite64 (iwlTxSlotBuf + i * 8) 0
            ptrWrite64 (iwlTxSlotBuf + 2048 + i * 8) 0
            i <- i + 1
        iwlTxQid <- 0
        iwlTxInFlight <- 0

// Queue one frame.  hdr (24 B) is copied into the slot's header area; the
// body is (snap? 8-byte LLC/SNAP for ethertype et) + [bodyAddr, bodyLen) of
// buf h (released on TX status).  rate: 0 = firmware rate scaling.
let iwlTxQueue (hdr: int) (snapEt: int) (bodyAddr: int) (bodyLen: int) (h: int) (cookie: int) (rate: int) =
    if iwlTxQid = 0 || iwlTxInFlight >= iwlTxN - 8 then
        if h > 0 then bufRelease h
        0
    else
        let slot = iwlTxPtr &&& (iwlTxN - 1)
        let a = iwlTxHdr + slot * 128
        memzero a 128
        let snapLen = if snapEt <> 0 then 8 else 0
        let flen = 24 + snapLen + bodyLen
        ptrWrite8 a 0x1c
        ptrWrite8 (a + 1) 0
        wr16le (a + 2) ((iwlTxQid <<< 8) ||| slot)
        wr16le (a + 4) flen                              // tx_cmd_gen3.len
        wr16le (a + 6) (if rate <> 0 then 1 else 0)      // IWL_TX_FLAGS_CMD_RATE
        wr32le (a + 20) rate
        memCopy (a + 32) hdr 24
        // 802.11 sequence number (non-QoS: the driver assigns it)
        wr16le (a + 32 + 22) ((iwlTxSeqCtl &&& 0xFFF) <<< 4)
        iwlTxSeqCtl <- iwlTxSeqCtl + 1
        if snapEt <> 0 then
            ptrWrite8 (a + 96) 0xAA
            ptrWrite8 (a + 97) 0xAA
            ptrWrite8 (a + 98) 3
            wr16be (a + 102) snapEt
        let tfd = iwlTxTfd + slot * iwlTfdBytes
        let n = 2 + (if snapLen > 0 then 1 else 0) + (if bodyLen > 0 then 1 else 0)
        iwlTfdSet tfd n
        iwlTfdTb tfd 0 a 20
        iwlTfdTb tfd 1 (a + 20) (12 + 24)
        let mutable k = 2
        if snapLen > 0 then
            iwlTfdTb tfd k (a + 96) 8
            k <- k + 1
        if bodyLen > 0 then iwlTfdTb tfd k bodyAddr bodyLen
        // byte-count table (AX210: bytes | fetch chunks << 14)
        let filled = 2 + n * 10
        wr16le (iwlTxBc + slot * 2) (flen ||| (((filled + 63) / 64 - 1) <<< 14))
        ptrWrite64 (iwlTxSlotBuf + slot * 8) h
        ptrWrite64 (iwlTxSlotBuf + 2048 + slot * 8) cookie
        iwlTxInFlight <- iwlTxInFlight + 1
        iwlTxPtr <- (iwlTxPtr + 1) &&& (iwlTxN - 1)
        iwlW csrWrptr (iwlTxPtr ||| (iwlTxQid <<< 16))
        1

let iwlMgmtRate () = if iwlBand = wfBand2 then 0x4000 else 0x4100

// 802.3 frame (DA, SA, type, payload) -> ToDS data frame to the AP
let iwlTxEth (h: int) (f: int) (len: int) (et: int) (cookie: int) =
    let hd = iwlCmdScratch + 3072
    memzero hd 24
    ptrWrite8 hd 0x08
    ptrWrite8 (hd + 1) (if iwlPtk = 1 then 0x41 else 0x01)
    macPut (hd + 4) iwlBssidLo iwlBssidHi
    macPut (hd + 10) iwlMacLo iwlMacHi
    memCopy (hd + 16) f 6
    let rate = if et = 0x888E then iwlMgmtRate () else 0
    iwlTxQueue hd et (f + 14) (len - 14) h cookie rate

// ---------------------------------------------------------------- join / assoc / keys / leave
let iwlPhyCtx (action: int) =
    iwlCmdBegin ()
    iwlP32 0 iwlPhyId
    iwlP32 4 action
    iwlP32 8 iwlChan
    iwlP8 12 (iwlPhyBand iwlBand)
    iwlP8 13 0                                           // 20 MHz
    iwlP8 14 0
    iwlP32 16 0                                          // lmac 0
    iwlP32 20 ((1 <<< 1) ||| (1 <<< 10) ||| (1 <<< 12))  // rxchain_info: A valid, 1 / 1 MIMO
    iwlCmd grpLong 0x08 32

let iwlLinkCfg (action: int) (active: int) (bi: int) (dtim: int) =
    iwlCmdBegin ()
    iwlP32 0 action
    iwlP32 4 iwlLinkId
    iwlP32 8 0
    iwlP32 12 iwlPhyId
    iwlPMac 16 iwlMacLo iwlMacHi
    iwlP32 24 (if action = 2 then 1 else 0xFFFF)          // modify: ACTIVE
    iwlP32 28 active
    iwlP32 36 (if iwlBand = wfBand2 then 0xF else 0)       // CCK 1/2/5.5/11
    iwlP32 40 0x15                                       // OFDM 6/12/24 basic
    iwlP32 48 1
    iwlP32 136 bi
    iwlP32 140 dtim
    iwlPMac 168 iwlBssidLo iwlBssidHi
    iwlCmd grpMacConf 0x09 208

let iwlStaCfg (aid: int) (mfp: int) =
    iwlCmdBegin ()
    iwlP32 0 (iwlCmdPeer ())
    iwlP32 4 iwlLinkId
    iwlPMac 8 iwlBssidLo iwlBssidHi
    iwlPMac 16 iwlBssidLo iwlBssidHi
    iwlP32 24 0                                          // STATION_TYPE_PEER
    iwlP32 28 aid
    iwlP32 36 mfp
    iwlP32 52 1                                          // ack_enabled
    iwlCmd grpMacConf 0x0a 104

let iwlMacCfg (assoc: int) (aid: int) =
    iwlCmdBegin ()
    iwlP32 0 0
    iwlP32 4 2
    iwlP32 8 5
    iwlPMac 12 iwlMacLo iwlMacHi
    iwlP32 20 (if assoc = 1 then 4 else 4 ||| 8 ||| 16)
    iwlP8 36 assoc
    iwlP16 40 aid
    iwlCmd grpMacConf 0x08 52

let iwlSessionProt (action: int) (tu: int) =
    iwlCmdBegin ()
    iwlP32 0 iwlLinkId
    iwlP32 4 action
    iwlP32 8 0                                           // SESSION_PROTECT_CONF_ASSOC
    iwlP32 12 tu
    iwlP32 16 1
    iwlCmd grpMacConf 0x05 24

let iwlLeaveNow (keepLink: int) =
    if iwlLinkUp = 1 then
        iwlPort <- 0
        iwlPtk <- 0
        iwlTxQueueRemove ()
        iwlSessionProt 3 0 |> ignore
        iwlCmdBegin ()
        iwlP32 0 (iwlCmdPeer ())
        iwlCmd grpMacConf 0x0c 4 |> ignore               // STA_REMOVE
        iwlMacCfg 0 0 |> ignore
        iwlLinkCfg 2 0 0 0 |> ignore
        iwlLinkCfg 3 0 0 0 |> ignore
        iwlPhyCtx 3 |> ignore
        iwlLinkUp <- 0
        iwlAssoc <- 0
        if iwlNdEvt <> 0 && keepLink = 0 then ndDrvLink iwlNdEvt 0 0 |> ignore

// Tune to the BSS and set up the AP station + its queue; 0 = ok
let iwlJoin (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) (mfp: int) =
    iwlLeaveNow 1
    iwlBand <- band
    iwlChan <- chan
    iwlBssidLo <- lo
    iwlBssidHi <- hi
    iwlTxSeqCtl <- 0
    let mutable ok = iwlPhyCtx 1
    ok <- ok &&& iwlLinkCfg 1 0 bi dtim
    ok <- ok &&& iwlLinkCfg 2 1 bi dtim
    ok <- ok &&& iwlStaCfg 0 mfp
    ok <- ok &&& iwlTxQueueAdd ()
    iwlSessionStarted <- 0
    ok <- ok &&& iwlSessionProt 1 900
    if ok = 1 then
        iwlLinkUp <- 1
        ok <- iwlWaitUntil 200 (fun () -> iwlSessionStarted = 1)
    if ok = 1 then 0 else 1

let iwlSetAssoc (assoc: int) (aid: int) (mfp: int) =
    let mutable ok = iwlMacCfg assoc aid
    ok <- ok &&& iwlStaCfg aid mfp
    iwlAssoc <- assoc
    if assoc = 1 then iwlSessionProt 3 0 |> ignore
    if ok = 1 then 0 else 1

// SEC_KEY add / remove; 0 = ok
let iwlSecKey (cipher: int) (idx: int) (flags: int) (key: int) (klen: int) (rsc: int) =
    let c = if cipher = wfCipherGcmp then 5 else 2
    let f0 = c ||| (if klen = 32 then 0x10 else 0) ||| (if flags &&& wfKeyGroup <> 0 then 0x40 else 0)
    let kf = if flags &&& wfKeyIgtk <> 0 then 2 ||| 0x08 ||| 0x40 else f0
    iwlCmdBegin ()
    if flags &&& wfKeyDel <> 0 then
        iwlP32 0 3
        iwlP32 4 1
        iwlP32 8 idx
        iwlP32 12 kf
    else
        iwlP32 0 1
        iwlP32 4 1
        iwlP32 8 idx
        iwlP32 12 kf
        iwlPMemcpy 16 key klen
        ptrWrite64 (iwlCmdScratch + 64) rsc
    let ok = iwlCmd grpDataPath 0x18 80
    if flags &&& wfKeyPairwise <> 0 && flags &&& wfKeyDel = 0 && ok = 1 then iwlPtk <- 1
    if ok = 1 then 0 else 1

// ---------------------------------------------------------------- bring-up
let iwlReadMac () =
    let _ = iwlGrab ()
    let a = iwlR csrMacOtp0
    let b = iwlR csrMacOtp1
    iwlRelease ()
    iwlMacLo <- ((a >>> 24) &&& 0xFF) ||| (((a >>> 16) &&& 0xFF) <<< 8) ||| (((a >>> 8) &&& 0xFF) <<< 16) ||| ((a &&& 0xFF) <<< 24)
    iwlMacHi <- ((b >>> 8) &&& 0xFF) ||| ((b &&& 0xFF) <<< 8)

// Returns 1 when the firmware is up and configured
let iwlBringUp () =
    pciEnableMemoryBusMaster iwlBus iwlDev iwlFn
    let phys = iwlBarBase ()
    let mutable pg = 0
    while pg < 0x4000 do
        pageMapIdentity4k (phys + pg) |> ignore
        pg <- pg + 4096
    iwlBar <- phys
    iwlHwRev <- iwlR csrHwRev
    iwlTag ()
    putS "dev 8086:"
    putx16 iwlDevId
    putS " at "
    putd iwlBus
    putc 58
    putd iwlDev
    putc 46
    putd iwlFn
    putS " bar "
    putx32 phys
    putS " hw_rev "
    putx32 iwlHwRev
    nl ()
    iwlSetupIrq ()
    iwlReadMac ()
    iwlTag ()
    putS "mac "
    putMac iwlMacLo iwlMacHi
    putS (if iwlIrqMode = 1 then " MSI\n" else " polled\n")
    let fwr = fwClientOpen ()
    iwlFwBuf <- wfFwGet fwr "iwlwifi-so-a0-gf-a0-89.ucode"
    iwlPnvmBuf <- wfFwGet fwr "iwlwifi-so-a0-gf-a0.pnvm"
    if iwlFwBuf <= 0 then
        iwlFail "no firmware image (ESP:/firmware/iwlwifi-so-a0-gf-a0-89.ucode)"
        0
    elif iwlParseUcode iwlFwBuf = 0 then
        iwlFail "bad ucode image"
        0
    else
        iwlTag ()
        putS "ucode: "
        putd iwlSecCount
        putS " SEC_RT, IML "
        putd iwlImlLen
        putS " B, phy_sku "
        putx32 iwlPhySku
        nl ()
        iwlRxAlloc ()
        iwlCmdAlloc ()
        if iwlStartFw () = 0 || iwlAlive <> 1 then
            iwlFail "firmware did not report ALIVE"
            0
        elif iwlLoadPnvm () = 0 then
            iwlFail "PNVM not accepted"
            0
        elif iwlInitCmds () = 0 then
            iwlFail "init commands failed"
            0
        else
            iwlTag ()
            putS "firmware up\n"
            1

let iwlScanPrint () =
    iwlSeenTab <- iwlDma 4096
    iwlSeenN <- 0
    if iwlScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) 0 0 = 1 then
        let ok = iwlWaitUntil 20000 (fun () -> iwlScanning = 0)
        iwlTag ()
        putS (if ok = 1 then "scan complete, status " else "scan TIMEOUT, status ")
        putd iwlScanStatus
        nl ()
    iwlTag ()
    putS "scan: "
    putd iwlSeenN
    putS " BSS\n"

// ---------------------------------------------------------------- serving wlan + the stack


let iwlOnScan (h: int) =
    let m = structAt<WfScan> (wfBody h)
    let cookie = m.cookie
    if iwlScanning = 1 then wfDrvDone iwlEvtRing cookie wfkScan 16 0
    elif iwlRfkill = 1 then wfDrvDone iwlEvtRing cookie wfkScan 132 0
    else
        iwlScanCookie <- cookie
        let bands = if m.bands = 0 then wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 else m.bands
        if iwlScanStart bands (wfTailAddr h) m.ssidLen = 0 then
            wfDrvDone iwlEvtRing cookie wfkScan 5 0

let iwlOnCmd (h: int) =
    let k = wfKind h
    let b = wfBody h
    if k = wfkScan then
        iwlOnScan h
        bufRelease h
    elif k = wfkScanAbort then
        let c = structAt<WfCookie> b
        if iwlScanning = 1 then
            iwlCmdBegin ()
            iwlP32 0 iwlScanUid
            iwlCmd grpLong 0x0e 8 |> ignore
        wfDrvDone iwlEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = structAt<WfJoin> b
        let st = if iwlRfkill = 1 then 132 else iwlJoin j.band j.chan j.beaconInt j.dtim j.bssidLo j.bssidHi j.mfp
        wfDrvDone iwlEvtRing j.cookie k st 0
        bufRelease h
    elif k = wfkTxMgmt then
        let t = structAt<WfTxMgmt> b
        let cookie = t.cookie
        let len = t.len
        let a = wfTailAddr h
        if t.protect = 1 && iwlPtk = 1 then ptrWrite8 (a + 1) (rd8 (a + 1) ||| 0x40)
        // the buf stays with the TX slot until the TX response
        if len < 24 || iwlTxQueue a 0 (a + 24) (len - 24) h cookie (iwlMgmtRate ()) = 0 then
            wfDrvEvent iwlEvtRing wfkTxStatus cookie 0
    elif k = wfkTxEapol then
        let e = structAt<WfEapol> b
        let cookie = e.cookie
        let len = e.len
        let a = wfTailAddr h
        if len < 14 || iwlLinkUp = 0 || iwlTxEth h a len 0x888E cookie = 0 then
            wfDrvEvent iwlEvtRing wfkTxStatus cookie 0
    elif k = wfkAssoc then
        let m = structAt<WfAssoc> b
        let st = iwlSetAssoc m.assoc m.aid m.mfp
        wfDrvDone iwlEvtRing m.cookie k st 0
        bufRelease h
    elif k = wfkSetKey then
        let m = structAt<WfSetKey> b
        let st = iwlSecKey m.cipher m.keyIdx m.flags (wfTailAddr h) m.keyLen (int m.rsc)
        wfDrvDone iwlEvtRing m.cookie k st 0
        bufRelease h
    elif k = wfkPort then
        let c = structAt<WfCookie> b
        iwlPort <- c.arg
        if iwlNdEvt <> 0 then ndDrvLink iwlNdEvt c.arg 1200 |> ignore
        wfDrvDone iwlEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkLeave then
        let c = structAt<WfCookie> b
        iwlLeaveNow c.arg
        wfDrvDone iwlEvtRing c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = structAt<WfCookie> b
        wfDrvDone iwlEvtRing c.cookie k 0 0
        bufRelease h
    else bufRelease h

// 802.3 frame from the stack
let mutable iwlTxDrop = 0
let iwlOnNdTx (h: int) =
    let f = ndFrame h
    let len = bufLen h
    if iwlPort = 0 || len < 14 || len > 1514 then
        iwlTxDrop <- iwlTxDrop + 1
        bufRelease h
    else
        let et = rd16be (f + 12)
        if iwlTxEth h f len et 0 = 0 then iwlTxDrop <- iwlTxDrop + 1

// Wraps are pure (they only stash the handle): work that wakes other procs runs after sync
let mutable iwlPendH = 0
let iwlEvent () =
    Choose(Wrap(WaitFlag iwlFlag, fun _ -> 2),
           Choose(Wrap(Recv iwlCmdRing, fun h -> iwlPendH <- h; 3),
                  Choose(Wrap(Recv iwlNdTx, fun h -> iwlPendH <- h; 4),
                         Wrap(Recv iwlNdCtl, fun h -> iwlPendH <- h; 5))))

let iwlDispatch (r: int) =
    if r = 2 then iwlIrqs <- iwlIrqs + 1
    elif r = 3 then iwlOnCmd iwlPendH
    elif r = 4 then iwlOnNdTx iwlPendH
    elif r = 5 then bufRelease iwlPendH

let iwlServe () =
    iwlCmdRing <- ringCreate 64
    iwlEvtRing <- ringCreate 256
    iwlNdTx <- ringCreate 256
    iwlNdRx <- ringCreate 256
    iwlNdCtl <- ringCreate 16
    iwlNdEvt <- ringCreate 16
    let caps = wfCapBand2 ||| wfCapBand5 ||| wfCapBand6 ||| wfCapPmf ||| wfCapHwCrypto ||| wfCapFwBeaconLoss ||| wfCapPs
    let bdf = (iwlBus <<< 8) ||| (iwlDev <<< 3) ||| iwlFn
    wfDrvRegister wfChipIwl caps iwlMacLo iwlMacHi iwlCmdRing iwlEvtRing iwlRfkill bdf |> ignore
    ndDrvRegister ndKindWifi 0 1500 bdf iwlMacLo iwlMacHi iwlNdTx iwlNdRx iwlNdCtl iwlNdEvt |> ignore
    iwlTag ()
    putS "serving wlan + netdev\n"
    let evt = iwlEvent ()
    let period = wfMs 10
    let mutable running = 1
    while running = 1 do
        let r = sync evt period
        iwlDispatch r
        iwlService ()

let iwlMain () =
    if iwlFind () = 0 then
        iwlTag ()
        putS "no AX211\n"
    elif iwlBringUp () = 0 then
        iwlTag ()
        putS "bring-up FAILED\n"
    elif wfRegRing = 0 then
        // no wlan proc in this image: list the BSSs ourselves (bring-up test)
        iwlScanPrint ()
        iwlTag ()
        putS "done: errors="
        putd iwlErrors
        putS " rx="
        putd iwlRxPkts
        nl ()
    else iwlServe ()

let iwlBoot () =
    spawnWith 0 0 50 (fun () -> iwlMain ()) |> ignore
