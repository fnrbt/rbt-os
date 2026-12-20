[<AutoOpen>]
module Iwl

// ============================================================================
// Intel AX200 (discrete CC/HR), AX210 (TY) and AX211 (CNVi SO/SOF), non-CDB GF.
// AC 8260/8265 use the earlier dual-CPU FH loader for an INIT/NVM probe.
// Programming follows Linux iwlwifi (pcie/ctxt-info-v2.c, pcie/gen1_2/*.c,
// fw/pnvm.c, mvm/*.c). The two -89 images have identical CMD_VERSIONS.
//
// One proc owns the device: PCI/MMIO, DMA rings, firmware boot (context info
// v2: IML + DRAM sections + PNVM), the MVM host commands, the TX/RX data
// path and 802.3 <-> 802.11 conversion.  It talks to nobody except through
// rings: the wlan proc (os/wifi.fs hw-ops / events) and, once N2's netdev
// lands, the network stack.  Every DMA area is pageAlloc memory owned by this
// proc; frames in flight are bufs.
// int32-clean (os/addr.fs): BAR = MmioBase, DMA areas = KPtr (identity-mapped, programmed
// as DmaAddr), ring items / buf handles stay int until M6.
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
let private csrMboxSet = 0x088
let private csrHwRfId = 0x09c
let csrMacShadowCtrl = 0x0a8
let csrCtxtInfoAddr = 0x118
let csrImlDataAddr = 0x120
let csrImlSize = 0x128
let csrMacOtp0 = 0x380
let private csrMacStrap0 = 0x388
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

// ---------------------------------------------------------------- state (driver proc only)
type IwlState = {
    Ports: WfDriverPorts
    mutable StationAttached: bool
    mutable TxQuarantined: bool
    mutable MacLo: int
    mutable MacHi: int
    mutable HwRev: int
    mutable Activated: bool
    mutable FragmentedPnvm: bool
    mutable FwBuf: int
    mutable SecTab: KPtr
    mutable SecCount: int
    mutable ImlAddr: KPtr
    mutable ImlLen: int
    mutable PhySku: int
    mutable PhyCfgLen: int
    mutable PnvmBuf: int
    mutable SkuA: int
    mutable SkuB: int
    mutable SkuC: int
    mutable Ctxt: KPtr
    mutable PrphInfo: KPtr
    mutable Scratch: KPtr
    mutable Iml: KPtr
    mutable PnvmDma: KPtr
    mutable RxFree: KPtr
    mutable RxUsed: KPtr
    mutable RxStts: KPtr
    mutable RbTab: KPtr
    mutable RxRead: int
    mutable RxWrite: int
    mutable CmdTfd: KPtr
    mutable CmdBufs: KPtr
    mutable CmdPtr: int
    mutable CmdScratch: KPtr
    mutable Resp: KPtr
    mutable RespLen: int
    mutable RespSeq: int
    mutable TxQid: int
    mutable TxTfd: KPtr
    mutable TxBc: KPtr
    mutable TxHdr: KPtr
    mutable TxSlotBuf: KPtr
    mutable TxPtr: int
    mutable TxInFlight: int
    mutable TxSeqCtl: int
    mutable Alive: int
    mutable PnvmDone: int
    mutable InitDone: int
    mutable Scanning: int
    mutable ScanUid: int
    mutable ScanCookie: int
    mutable ScanStatus: int
    mutable SessionStarted: int
    mutable Errors: int
    mutable Irqs: int
    mutable RxPkts: int
    mutable Rfkill: int
    mutable ResumeFailed: bool
    mutable PowerSave: int
    mutable KeepAlive: int
    mutable LinkUp: int
    mutable Assoc: int
    mutable BssidLo: int
    mutable BssidHi: int
    mutable Chan: int
    mutable Band: int
    mutable Ptk: int
    mutable Port: int
    mutable NdTx: int
    mutable NdRx: int
    mutable NdCtl: int
    mutable NdEvt: int
    mutable CmdVerTab: KPtr
    mutable CmdVerLen: int
    mutable RxData: int
    mutable RxDrop: int
    mutable RxEapolN: int
    mutable TxOk: int
    mutable TxFail: int
    mutable TxDrop: int
    mutable PendH: int
}

let private newIwlState (ports: WfDriverPorts) =
    {
      Ports = ports
      StationAttached = true
      TxQuarantined = false
      MacLo = 0
      MacHi = 0
      HwRev = 0
      Activated = false
      FragmentedPnvm = false
      FwBuf = 0
      SecTab = kptrNull
      SecCount = 0
      ImlAddr = kptrNull
      ImlLen = 0
      PhySku = 0
      PhyCfgLen = 0
      PnvmBuf = 0
      SkuA = 0
      SkuB = 0
      SkuC = 0
      Ctxt = kptrNull
      PrphInfo = kptrNull
      Scratch = kptrNull
      Iml = kptrNull
      PnvmDma = kptrNull
      RxFree = kptrNull
      RxUsed = kptrNull
      RxStts = kptrNull
      RbTab = kptrNull
      RxRead = 0
      RxWrite = 0
      CmdTfd = kptrNull
      CmdBufs = kptrNull
      CmdPtr = 0
      CmdScratch = kptrNull
      Resp = kptrNull
      RespLen = 0
      RespSeq = -1
      TxQid = 0
      TxTfd = kptrNull
      TxBc = kptrNull
      TxHdr = kptrNull
      TxSlotBuf = kptrNull
      TxPtr = 0
      TxInFlight = 0
      TxSeqCtl = 0
      Alive = 0
      PnvmDone = 0
      InitDone = 0
      Scanning = 0
      ScanUid = 0
      ScanCookie = 0
      ScanStatus = 0
      SessionStarted = 0
      Errors = 0
      Irqs = 0
      RxPkts = 0
      Rfkill = 0
      ResumeFailed = false
      PowerSave = 0
      KeepAlive = 25
      LinkUp = 0
      Assoc = 0
      BssidLo = 0
      BssidHi = 0
      Chan = 0
      Band = 0
      Ptk = 0
      Port = 0
      NdTx = 0
      NdRx = 0
      NdCtl = 0
      NdEvt = 0
      CmdVerTab = kptrNull
      CmdVerLen = 0
      RxData = 0
      RxDrop = 0
      RxEapolN = 0
      TxOk = 0
      TxFail = 0
      TxDrop = 0
      PendH = 0
    }

// firmware image
// DMA
// TX data queue
// firmware state
// connection
// rings

let iwlTag () = putS "[IWL] "

// ---------------------------------------------------------------- MMIO
let iwlR (state0: IwlState) (off: int) = mmioRd32 state0.Ports.Radio.Bar off
let iwlW (state0: IwlState) (off: int) (v: int) = mmioWr32 state0.Ports.Radio.Bar off v
let iwlW64 (state0: IwlState) (off: int) (d: DmaAddr) =
    iwlW state0 off (dmaLo32 d)
    iwlW state0 (off + 4) (dmaHi32 d)
/// a DMA address field (64-bit) in a host structure
let iwlDmaPut (k: KPtr) (o: int) (p: KPtr) = kWr64 k ((o) * 1<bytes>) (dmaRaw (dmaOfKva p))
let iwlSetBit (state0: IwlState) (off: int) (m: int) = iwlW state0 off (iwlR state0 off ||| m)
let iwlClrBit (state0: IwlState) (off: int) (m: int) = iwlW state0 off (iwlR state0 off &&& ~~~m)

// Poll (off & mask) = want for up to us microseconds; 1 = ok
let iwlPoll (state0: IwlState) (off: int) (mask: int) (want: int) (us: int) =
    let mutable ok = 0
    let mutable t = 0
    while ok = 0 && t < us do
        if (iwlR state0 off &&& mask) = want then ok <- 1
        else
            delayUs 10
            t <- t + 10
    ok

// Linux iwl_pcie_set_hw_ready: don't reset a function still owned by CSME.
let private iwlOwn (state0: IwlState) =
    let own = 0x00400000
    iwlSetBit state0 csrHwIfConfig own
    let ready = iwlPoll state0 csrHwIfConfig own own 50
    if ready = 1 then iwlSetBit state0 csrMboxSet (1 <<< 5)     // OS_ALIVE
    ready

let private iwlPrepare (state0: IwlState) =
    let mutable ready = iwlOwn state0
    if ready = 0 then
        iwlSetBit state0 0x250 (1 <<< 31)                       // disable link power management
        delayUs 1000
        iwlSetBit state0 csrHwIfConfig (1 <<< 27)              // WAKE_ME
        let mutable elapsed = 0
        while ready = 0 && elapsed < 150000 do
            ready <- iwlOwn state0
            if ready = 0 then delayUs 200
            elapsed <- elapsed + 200
    ready

let iwlRelease (state0: IwlState) = iwlClrBit state0 csrGpCntrl gpMacAccessReq

// MAC_CLOCK_READY must be set *and* GOING_TO_SLEEP clear before HBUS access.
let iwlGrab (state0: IwlState) =
    iwlSetBit state0 csrGpCntrl gpMacAccessReq
    delayUs 2
    let ready = iwlPoll state0 csrGpCntrl (gpMacClockReady ||| 0x10) gpMacClockReady 15000
    if ready = 0 then iwlRelease state0
    ready

let private iwlCc (state0: IwlState) = state0.Ports.Radio.DeviceId = 0x2723

let private iwlFhBoot (state0: IwlState) =
    let id = state0.Ports.Radio.DeviceId
    id = 0x24F3 || id = 0x24F4 || id = 0x24FD

let private iwlBands (state0: IwlState) =
    if iwlCc state0 then wfCapBand2 ||| wfCapBand5 else wfCapBand2 ||| wfCapBand5 ||| wfCapBand6

let private iwlPrphAddr (state0: IwlState) (addr: int) =
    let mask = if iwlCc state0 || iwlFhBoot state0 then 0xFFFFF else 0xFFFFFF
    (addr &&& mask) ||| (3 <<< 24)

let private iwlPrphWriteHeld (state0: IwlState) (addr: int) (v: int) =
    iwlW state0 csrPrphWaddr (iwlPrphAddr state0 addr)
    iwlW state0 csrPrphWdat v

let private iwlPrphReadHeld (state0: IwlState) (addr: int) =
    iwlW state0 csrPrphRaddr (iwlPrphAddr state0 addr)
    iwlR state0 csrPrphRdat

let private iwlPrphW (state0: IwlState) (addr: int) (v: int) =
    if iwlGrab state0 = 0 then 0
    else
        iwlPrphWriteHeld state0 addr v
        iwlRelease state0
        1

let private iwlMacType (state0: IwlState) = (state0.HwRev >>> 4) &&& 0xFFF
let private iwlGf = 0x10D
let private iwlImageRadio (state0: IwlState) = if iwlCc state0 then 0x10A else iwlGf

// iwlwifi map_crf_id: only blank RF OTP permits using the peripheral ID.
// A slave CRF or WFPM CDB bit needs a different image and two LMACs.
let private iwlRfId (state0: IwlState) =
    let rf = iwlR state0 csrHwRfId
    if iwlCc state0 || rf &&& 0xFFF000 <> 0 then rf
    elif iwlGrab state0 = 0 then 0
    else
        let ctrl = prphUmac + 0xA03030
        iwlPrphWriteHeld state0 ctrl (iwlPrphReadHeld state0 ctrl ||| (1 <<< 31))
        let crf = iwlPrphReadHeld state0 0xA2B800
        let otp = iwlPrphReadHeld state0 (prphUmac + 0xA03098)
        iwlRelease state0
        if crf &&& 0xFFF <> 0x410 then 0
        else
            let cdb = if crf &&& (1 <<< 19) <> 0 || otp &&& 0x10 <> 0 then 1 <<< 28 else 0
            (iwlGf <<< 12) ||| cdb ||| ((crf >>> 16) &&& 0xF00)

// ---------------------------------------------------------------- memory
let iwlDma (bytes: int) : KPtr =
    dmaBufK (dmaPages (((bytes + 4095) / 4096) * 1<pages>))

// ---------------------------------------------------------------- firmware image
let iwlSecAddr (state0: IwlState) (i: int) : KPtr = kRdPtr state0.SecTab ((i * 16) * 1<bytes>)
let iwlSecLen (state0: IwlState) (i: int) = int (kRd64 state0.SecTab ((i * 16 + 8) * 1<bytes>))
let iwlSepLmac = (0xFFFF <<< 16) ||| 0xCCCC
let iwlSepPaging = (0xAAAA <<< 16) ||| 0xBBBB

// Parse the TLV image: SEC_RT sections, IML, PHY SKU.  1 = ok.
// FW_CMD_VERSIONS (TLV 48): {cmd, group, cmd_ver, notif_ver} entries
let iwlCmdVer (state0: IwlState) (grp: int) (cmd: int) (dflt: int) =
    let mutable v = dflt
    let mutable i = 0
    while i + 4 <= state0.CmdVerLen do
        if kRd8 state0.CmdVerTab ((i) * 1<bytes>) = cmd && kRd8 state0.CmdVerTab ((i + 1) * 1<bytes>) = grp then v <- kRd8 state0.CmdVerTab ((i + 2) * 1<bytes>)
        i <- i + 4
    v

// Both ucode and PNVM use dword-padded TLVs. Check the length before
// rounding or advancing: these files arrive from a removable firmware disk.
let private iwlTlvLen (bp: KPtr) (off: int) (size: int) =
    let l = kRd32 bp ((off + 4) * 1<bytes>)
    if l < 0 || l > ((size - off - 8) &&& ~~~3) then -1 else l

let private iwlSecAppend (state0: IwlState) (d: KPtr) (len: int) =
    let off = state0.SecCount * 16
    kWrPtr state0.SecTab (off * 1<bytes>) (kAdd d 4<bytes>)
    kWr64 state0.SecTab ((off + 8) * 1<bytes>) (int64 len)
    state0.SecCount <- state0.SecCount + 1

let iwlParseUcode (state0: IwlState) (h: int) =
    let bp = bufAddrK (bufH h)
    let size = bufLen h
    if size < 88 || kRd32 bp 0<bytes> <> 0 || kRd32 bp 4<bytes> <> 0x0a4c5749 then 0
    else
        state0.SecTab <- iwlDma 4096
        // SOF uses the SO image; its PNVM HW_TYPE must still match SOF.
        let imageMac = if iwlMacType state0 = 0x43 then 0x37 else iwlMacType state0
        let fh = iwlFhBoot state0
        let secType = if fh then 20 else 19                 // SEC_INIT vs SEC_RT
        let major = if fh then 36 elif iwlCc state0 then 77 else 89
        let mutable hw = fh                                 // no HW_TYPE in API 36
        let mutable version = false
        let mutable valid = true
        let mutable bank = 0
        let mutable count = 0
        let mutable off = 88
        while valid && off <= size - 8 do
            let t = kRd32 bp (off * 1<bytes>)
            let l = iwlTlvLen bp off size
            let d = kAdd bp ((off + 8) * 1<bytes>)
            if l < 0 then valid <- false
            elif t = secType then
                if l < 4 then valid <- false
                else
                    let so = kRd32 d 0<bytes>
                    if so = iwlSepLmac || so = iwlSepPaging then
                        valid <- count > 0 && ((bank = 0 && so = iwlSepLmac) || (bank = 1 && so = iwlSepPaging))
                        if valid then
                            iwlSecAppend state0 d -1
                            bank <- bank + 1
                            count <- 0
                    elif count = 64 || l = 4 || (fh && bank < 2 && count >= 15) then valid <- false
                    else
                        iwlSecAppend state0 d (l - 4)
                        count <- count + 1
            elif t = 23 then
                if l <> 4 then valid <- false else state0.PhySku <- kRd32 d 0<bytes>
            elif t = 30 then
                if l <> 8 then valid <- false
                elif kRd32 d 0<bytes> = 1 then
                    // IWL_UCODE_TLV_CAPA_FRAGMENTED_PNVM_IMG = bit 32
                    state0.FragmentedPnvm <- kRd32 d 4<bytes> &&& 1 <> 0
            elif t = 36 then version <- l >= 12 && kRd32 d 0<bytes> = major
            elif t = 48 then
                valid <- l % 4 = 0
                state0.CmdVerTab <- d
                state0.CmdVerLen <- l
            elif t = 52 then
                state0.ImlAddr <- d
                state0.ImlLen <- l
            elif t = 58 then
                hw <- l >= 4 && kRd16 d 0<bytes> = imageMac && kRd16 d 2<bytes> = iwlImageRadio state0
            off <- off + 8 + ((l + 3) &&& ~~~3)
        let iml = if fh || iwlCc state0 then state0.ImlLen = 0 else state0.ImlLen > 0
        if valid && off = size && hw && version && bank = 2 && count > 0 && iml && state0.CmdVerLen > 0 then 1 else 0

// Copy sections [from, first separator) into their own DMA chunks; their
// addresses go to the dram array at scratch + arrOff.  Returns the index
// after the separator.
let iwlPlaceSections (state0: IwlState) (from: int) (arrOff: int) =
    let mutable i = from
    let mutable n = 0
    let mutable fin = 0
    while fin = 0 && i < state0.SecCount do
        let len = iwlSecLen state0 i
        if len < 0 then fin <- 1
        else
            let p = iwlDma len
            kCopy p (iwlSecAddr state0 i) ((len) * 1<bytes>)
            iwlDmaPut state0.Scratch (arrOff + 8 * n) p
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
let iwlRbAddr (state0: IwlState) (rbid: int) : KPtr = kRdPtr state0.RbTab ((((rbid - 1) * 8)) * 1<bytes>)

// Post free RBD for rbid at the next free slot
let iwlRxPost (state0: IwlState) (rbid: int) =
    let slot = state0.RxWrite &&& (iwlRxN - 1)
    let rb = iwlRbAddr state0 rbid
    if iwlCc state0 then
        kWr64 state0.RxFree ((slot * 8) * 1<bytes>) (dmaRaw (dmaOfKva rb) ||| int64 rbid)
    else
        let e = kAdd state0.RxFree ((slot * 16) * 1<bytes>)
        kWr64 e 0<bytes> (int64 rbid)
        iwlDmaPut e 8 rb
    state0.RxWrite <- state0.RxWrite + 1

let iwlRxKick (state0: IwlState) = iwlW state0 csrRfhQ0Widx ((state0.RxWrite &&& (iwlRxN - 1)) &&& ~~~7)

let private iwlRxRestock (state0: IwlState) =
    // Leave one write group free. Reset discards all previous completions.
    kZero state0.RxStts 4096<bytes>
    state0.RxWrite <- 0
    state0.RxRead <- 0
    for i in 1 .. iwlRxN - 8 do iwlRxPost state0 i

let iwlRxAlloc (state0: IwlState) =
    state0.RxFree <- iwlDma (iwlRxN * 16)
    state0.RxUsed <- iwlDma (iwlRxN * (if iwlCc state0 then 4 else 32))
    state0.RxStts <- iwlDma 4096
    state0.RbTab <- iwlDma 4096
    let mutable i = 0
    while i < iwlRxN do
        let rb = pageAllocK ()
        kWrPtr state0.RbTab ((i * 8) * 1<bytes>) rb
        i <- i + 1
    iwlRxRestock state0

// ---------------------------------------------------------------- command queue
let iwlCmdAlloc (state0: IwlState) =
    state0.CmdTfd <- iwlDma (iwlCmdN * iwlTfdBytes)
    state0.CmdBufs <- iwlDma (iwlCmdN * 4096)
    state0.CmdScratch <- iwlDma 4096
    state0.Resp <- iwlDma 4096
    state0.CmdPtr <- 0

// Write a TFD: tbs as (addr, len) pairs from a little table
let iwlTfdSet (tfd: KPtr) (n: int) =
    kZero tfd ((iwlTfdBytes) * 1<bytes>)
    kWr16 tfd 0<bytes> n

let iwlTfdTb (tfd: KPtr) (i: int) (buf: KPtr) (len: int) =
    let o = 2 + i * 10
    let a = dmaOfKva buf
    kWr16 tfd ((o) * 1<bytes>) len
    kWr32 tfd ((o + 2) * 1<bytes>) (dmaLo32 a)
    kWr32 tfd ((o + 6) * 1<bytes>) (dmaHi32 a)

// Enqueue a host command (wide header) from iwlCmdScratch; returns its seq
let iwlCmdSend (state0: IwlState) (grp: int) (cmd: int) (len: int) =
    let slot = state0.CmdPtr &&& (iwlCmdN - 1)
    let b = kAdd state0.CmdBufs ((slot * 4096) * 1<bytes>)
    kWr8 b 0<bytes> cmd
    kWr8 b 1<bytes> grp
    kWr16 b 2<bytes> slot
    kWr16 b 4<bytes> len
    kWr8 b 6<bytes> 0
    kWr8 b 7<bytes> 0
    kCopy (kAdd b 8<bytes>) state0.CmdScratch ((len) * 1<bytes>)
    let total = 8 + len
    let tfd = kAdd state0.CmdTfd ((slot * iwlTfdBytes) * 1<bytes>)
    if total > 20 then
        iwlTfdSet tfd 2
        iwlTfdTb tfd 0 b 20
        iwlTfdTb tfd 1 (kAdd b 20<bytes>) (total - 20)
    else
        iwlTfdSet tfd 1
        iwlTfdTb tfd 0 b total
    // Hardware cursor wraps at max_tfd_queue_size, not at the command window.
    state0.CmdPtr <- (state0.CmdPtr + 1) &&& (if iwlCc state0 then 255 else 0xFFFF)
    state0.RespSeq <- -1
    iwlW state0 csrWrptr state0.CmdPtr
    slot

// Clear the scratch payload area
let iwlCmdBegin (state0: IwlState) = kZero state0.CmdScratch 2048<bytes>
let iwlP32 (state0: IwlState) (o: int) (v: int) = kWr32 state0.CmdScratch ((o) * 1<bytes>) v
let iwlP16 (state0: IwlState) (o: int) (v: int) = kWr16 state0.CmdScratch ((o) * 1<bytes>) v
let iwlP8 (state0: IwlState) (o: int) (v: int) = kWr8 state0.CmdScratch ((o) * 1<bytes>) v
let iwlPMac (state0: IwlState) (o: int) (lo: int) (hi: int) = macPut (kAdd state0.CmdScratch ((o) * 1<bytes>)) lo hi
let iwlPMemcpy (state0: IwlState) (o: int) (src: KPtr) (n: int) = kCopy (kAdd state0.CmdScratch ((o) * 1<bytes>)) src ((n) * 1<bytes>)

// ---------------------------------------------------------------- error report
let iwlFail (state0: IwlState) (what: string) =
    state0.Errors <- state0.Errors + 1
    iwlTag ()
    putS "ERROR: "
    putS what
    nl ()

// ---------------------------------------------------------------- RX: frames to wlan / stack
let iwlBandOf (phyBand: int) = if phyBand = 1 then wfBand2 elif phyBand = 2 then wfBand6 else wfBand5

let iwlRxMgmt (state0: IwlState) (f: KPtr) (len: int) (band: int) (chan: int) (rssi: int) (status: int) =
    let prot = kRd8 f 1<bytes> &&& 0x40 <> 0
    let group = kRd8 f 4<bytes> &&& 1 <> 0
    let dec = status &&& 0x800 <> 0
    if state0.StationAttached && (not prot || group || dec) then
        let skip = if prot && not group then 8 else 0
        let flen = len - skip
        if flen >= 24 then
            let h = wfMsgAlloc wfkRxMgmt flen
            if h > 0 then
                let t = wfTailAddr h
                kCopy t f 24<bytes>
                kCopy (kAdd t 24<bytes>) (kAdd f ((24 + skip) * 1<bytes>)) ((flen - 24) * 1<bytes>)
                if skip <> 0 then kWr8 t 1<bytes> (kRd8 t 1<bytes> &&& ~~~0x40)
                let mutable m = kStruct<WfRxMgmt> (wfBody h)
                m.band <- band
                m.chan <- chan
                m.rssi <- rssi
                m.len <- flen
                m.flags <- if dec then 1 else 0
                wfSend state0.Ports.Events h |> ignore

// Data frame from the AP (FromDS): to an 802.3 frame (DA = A1, SA = A3)
let iwlRxDataFrame (state0: IwlState) (f: KPtr) (len: int) (status: int) =
    let fc = kRd8 f 0<bytes>
    let fc1 = kRd8 f 1<bytes>
    let sub = (fc >>> 4) &&& 0xF
    let hl0 = if (fc1 &&& 3) = 3 then 30 else 24
    let hl = if sub &&& 8 <> 0 then hl0 + 2 else hl0
    let prot = fc1 &&& 0x40
    let dec = if status &&& 0x800 <> 0 then 1 else 0
    if sub &&& 4 <> 0 then ()
    elif (fc1 &&& 3) <> 2 || prot <> 0 && dec = 0 then state0.RxDrop <- state0.RxDrop + 1
    else
        let po = hl + (if prot <> 0 then 8 else 0)
        let p = kAdd f ((po) * 1<bytes>)
        let plen = len - po
        if plen < 8 || llcSnapOk p = 0 then state0.RxDrop <- state0.RxDrop + 1
        else
            let et = rd16be (kAdd p 6<bytes>)
            let elen = 14 + plen - 8
            if et = 0x888E && state0.StationAttached then
                state0.RxEapolN <- state0.RxEapolN + 1
                let h = wfMsgAlloc wfkRxEapol elen
                if h > 0 then
                    let t = wfTailAddr h
                    kCopy t (kAdd f 4<bytes>) 6<bytes>
                    kCopy (kAdd t 6<bytes>) (kAdd f 16<bytes>) 6<bytes>
                    kCopy (kAdd t 12<bytes>) (kAdd p 6<bytes>) ((plen - 6) * 1<bytes>)
                    let mutable m = kStruct<WfEapol> (wfBody h)
                    m.len <- elen
                    wfSend state0.Ports.Events h |> ignore
            elif state0.Port = 1 && state0.NdRx <> 0 && elen <= 1518 then
                let h = ndBufAlloc ()
                if h > 0 then
                    let t = ndFrameK h
                    kCopy t (kAdd f 4<bytes>) 6<bytes>
                    kCopy (kAdd t 6<bytes>) (kAdd f 16<bytes>) 6<bytes>
                    kCopy (kAdd t 12<bytes>) (kAdd p 6<bytes>) ((plen - 6) * 1<bytes>)
                    ndSetLen h elen
                    state0.RxData <- state0.RxData + 1
                    if ndDrvDeliver state0.NdRx h = 0 then state0.RxDrop <- state0.RxDrop + 1
            else state0.RxDrop <- state0.RxDrop + 1

// RX_MPDU: common status followed by the v1 (CC) or v3 (TY/SO) descriptor.
let iwlOnRxMpdu (state0: IwlState) (pl: KPtr) (plen: int) =
    let cc = iwlCc state0
    let desc = if cc then 48 else 64
    let mlen = if plen >= desc then kRd16 pl 0<bytes> else 0
    if mlen >= 24 && desc + mlen <= plen && kRd32 pl 12<bytes> &&& 1 <> 0 then
        let status = kRd32 pl 12<bytes>
        let chan = kRd8 pl (if cc then 34<bytes> else 42<bytes>)
        let band = if cc then (if chan <= 14 then wfBand2 else wfBand5) else iwlBandOf ((kRd8 pl 7<bytes> >>> 6) &&& 3)
        let rssi = 0 - kRd8 pl (if cc then 32<bytes> else 40<bytes>)
        let f = kAdd pl (desc * 1<bytes>)
        let ftype = (kRd8 f 0<bytes> >>> 2) &&& 3
        if ftype = 0 then iwlRxMgmt state0 f mlen band chan rssi status
        elif ftype = 2 then iwlRxDataFrame state0 f mlen status

// ---------------------------------------------------------------- TX completion
let iwlSlotBuf (state0: IwlState) (slot: int) = int (kRd64 state0.TxSlotBuf ((slot * 8) * 1<bytes>))
let iwlSlotCookie (state0: IwlState) (slot: int) = int (kRd64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>))

let iwlOnTxResp (state0: IwlState) (seq: int) (pl: KPtr) =
    let slot = seq &&& (iwlTxN - 1)
    let st = kRd16 pl 40<bytes> &&& 0xFF
    let ok = if st = 1 then 1 else 0
    if ok = 1 then state0.TxOk <- state0.TxOk + 1 else state0.TxFail <- state0.TxFail + 1
    let h = iwlSlotBuf state0 slot
    if h > 0 then bufRelease h
    kWr64 state0.TxSlotBuf ((slot * 8) * 1<bytes>) 0L
    let c = iwlSlotCookie state0 slot
    kWr64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>) 0L
    if state0.TxInFlight > 0 then state0.TxInFlight <- state0.TxInFlight - 1
    if c <> 0 then wfDrvEvent state0.Ports.Events wfkTxStatus c ok

// ---------------------------------------------------------------- notifications
let iwlOnAlive (state0: IwlState) (pl: KPtr) =
    let st = kRd16 pl 0<bytes>
    state0.SkuA <- kRd32 pl 116<bytes>
    state0.SkuB <- kRd32 pl 120<bytes>
    state0.SkuC <- kRd32 pl 124<bytes>
    iwlTag ()
    putS "ALIVE status="
    putx16 st
    putS " lmac "
    putd (kRd32 pl 4<bytes>)
    putc 46
    putx32 (kRd32 pl 8<bytes>)
    putS " sku "
    putx32 state0.SkuA
    nl ()
    state0.Alive <- if st = 0xCAFE then 1 else 2

let iwlOnNotif (state0: IwlState) (grp: int) (cmd: int) (pl: KPtr) (plen: int) =
    let legacy = grp = 0 || grp = 1
    if legacy && cmd = 0xc1 then iwlOnRxMpdu state0 pl plen
    elif legacy && cmd = 1 && plen >= 128 then iwlOnAlive state0 pl
    elif legacy && cmd = 4 then state0.InitDone <- 1
    elif grp = grpRegNvm && cmd = 0xfe then state0.PnvmDone <- 1
    elif legacy && cmd = 0x0f && plen >= 7 && state0.Scanning = 1 && kRd32 pl 0<bytes> = state0.ScanUid then
        state0.ScanStatus <- kRd8 pl 6<bytes>
        state0.Scanning <- 0
        if state0.StationAttached then wfDrvDone state0.Ports.Events state0.ScanCookie wfkScan (if state0.ScanStatus = 1 then 0 else state0.ScanStatus) 0
    elif grp = grpMacConf && cmd = 0xfb && plen >= 12 then
        state0.SessionStarted <- kRd32 pl 8<bytes>
    elif (grp = grpMacConf && cmd = 0xf6) || (legacy && cmd = 0xa2) then
        // Linux mvm/mac-ctxt.c: an early notification is not a lost link.
        if state0.Port = 1 && state0.StationAttached && state0.Scanning = 0 && plen >= 20 &&
           kRd32 pl 0<bytes> = 0 && kRd32 pl 4<bytes> >= 4 && kRd32 pl 8<bytes> >= 19 then
            wfDrvEvent state0.Ports.Events wfkBeaconLoss 0 0

// One RX packet at p (one per RB)
let iwlRxPacket (state0: IwlState) (p: KPtr) =
    let lnf = kRd32 p 0<bytes>
    let size = lnf &&& 0x3FFF
    if size >= 4 && size <= 4088 then
        state0.RxPkts <- state0.RxPkts + 1
        let cmd = kRd8 p 4<bytes>
        let grp = kRd8 p 5<bytes>
        let seq = kRd16 p 6<bytes>
        let pl = kAdd p 8<bytes>
        let plen = size - 4
        if seq &&& 0x8000 <> 0 then iwlOnNotif state0 grp cmd pl plen
        else
            let qid = (seq >>> 8) &&& 0x1F
            if qid = 0 then
                let n = if plen > 4096 then 4096 else plen
                kCopy state0.Resp pl ((n) * 1<bytes>)
                state0.RespLen <- n
                state0.RespSeq <- seq &&& 0xFF
            elif cmd = 0x1c then iwlOnTxResp state0 seq pl

// Pre-AX210 firmware can pack more than one response in a receive
// buffer. Frames begin at the next FH_RSCSR_FRAME_ALIGN boundary.
let private iwlRxBuffer (state0: IwlState) (rb: KPtr) =
    if not (iwlCc state0) then iwlRxPacket state0 rb
    else
        let mutable off = 0
        while off <= 4088 do
            let p = kAdd rb (off * 1<bytes>)
            let n = kRd32 p 0<bytes> &&& 0x3FFF
            if n < 4 || n > 4092 - off then off <- 4096
            else
                iwlRxPacket state0 p
                off <- off + ((n + 4 + 63) &&& ~~~63)

// Reap closed RBs of queue 0 and give them back
let iwlRxService (state0: IwlState) =
    let closed = kRd16 state0.RxStts 0<bytes> &&& 0xFFF
    let mutable n = 0
    while state0.RxRead <> closed do
        let slot = state0.RxRead &&& (iwlRxN - 1)
        let rbid =
            if iwlCc state0 then kRd32 state0.RxUsed ((slot * 4) * 1<bytes>) &&& 0xFFF
            else kRd16 state0.RxUsed ((slot * 32 + 4) * 1<bytes>)
        if rbid >= 1 && rbid <= iwlRxN then
            iwlRxBuffer state0 (iwlRbAddr state0 rbid)
            iwlRxPost state0 rbid
        state0.RxRead <- (state0.RxRead + 1) &&& 0xFFF
        n <- n + 1
    if n > 0 then iwlRxKick state0
    n

// Latch the assertion even in a synchronous host-command wait. Defer the
// reset until the command unwinds; never signal release before a fresh boot.
let private iwlBlocked (state0: IwlState) = iwlR state0 csrGpCntrl &&& gpRfKillSw = 0

let private iwlBlock (state0: IwlState) =
    if state0.Rfkill = 0 then
        state0.Rfkill <- 1
        state0.Port <- 0
        iwlTag ()
        putS "rfkill ON\n"
        if state0.NdEvt <> 0 then
            ndDrvLink state0.NdEvt 0 0 |> ignore
            if state0.StationAttached then wfDrvEvent state0.Ports.Events wfkRfkill 1 0

// Interrupt causes (MSI/legacy): ack, react, then reap RX
let iwlService (state0: IwlState) =
    let st = iwlR state0 csrInt
    if st <> 0 && not ((int64 st &&& 0xFFFFFFFFL) = 0xFFFFFFFFL) then
        iwlW state0 csrInt st
        if st &&& intAlive <> 0 then iwlRxKick state0
        if st &&& intRfKill <> 0 && iwlBlocked state0 then iwlBlock state0
        if st &&& (intSwErr ||| intHwErr) <> 0 then iwlFail state0 "firmware/hardware error interrupt"
    iwlRxService state0 |> ignore

// Wait up to ms for cond, servicing the device
let iwlWaitUntil (state0: IwlState) (ms: int) (cond: unit -> bool) =
    let deadline = deadlineInMs (int64 ms * 1L<ms>)
    iwlService state0
    while not (cond ()) && not (deadlinePassed deadline) do
        let _ = syncUntil (WaitIrq state0.Ports.Radio.Irq) (deadlineEarliest deadline (deadlineInMs 2L<ms>))
        iwlService state0
    if cond () then 1 else 0

// Send a command and wait for its response (1 = got it)
let iwlCmd (state0: IwlState) (grp: int) (cmd: int) (len: int) =
    let seq = iwlCmdSend state0 grp cmd len
    let ok = iwlWaitUntil state0 500 (fun () -> state0.RespSeq = seq)
    if ok = 0 then
        iwlTag ()
        putS "ERROR: no response to command "
        putx8 grp
        putc 46
        putx8 cmd
        nl ()
        state0.Errors <- state0.Errors + 1
    ok

// ---------------------------------------------------------------- boot
// CC: Linux pcie/ctxt-info.c. No IML, PNVM or separate PRPH scratch.
let private iwlCtxtBuildCc (state0: IwlState) =
    let c = iwlDma 4096
    state0.Ctxt <- c
    state0.Scratch <- c
    kWr16 c 0<bytes> (state0.HwRev &&& 0xFFFF)
    kWr16 c 4<bytes> (1792 / 4)
    kWr32 c 8<bytes> (0x100 ||| (iwlRxLog <<< 4) ||| (4 <<< 9))
    iwlDmaPut c 24 state0.RxFree
    iwlDmaPut c 32 state0.RxUsed
    iwlDmaPut c 40 state0.RxStts
    iwlDmaPut c 48 state0.CmdTfd
    kWr8 c 56<bytes> 2
    let a = iwlPlaceSections state0 0 704
    let b = iwlPlaceSections state0 a 192
    iwlPlaceSections state0 b 1216 |> ignore

let iwlCtxtBuild (state0: IwlState) =
    state0.Ctxt <- iwlDma 4096
    state0.PrphInfo <- iwlDma 4096
    state0.Scratch <- iwlDma 4096
    let c = state0.Ctxt
    iwlDmaPut c 8 state0.PrphInfo
    iwlDmaPut c 16 state0.RxStts
    iwlDmaPut c 24 (kAdd state0.PrphInfo 2048<bytes>)
    iwlDmaPut c 32 (kAdd state0.PrphInfo 3072<bytes>)
    iwlDmaPut c 52 state0.CmdTfd
    iwlDmaPut c 60 state0.RxUsed
    kWr16 c 68<bytes> 2                    // TFD_QUEUE_CB_SIZE(32) = log2(32) - 3
    kWr16 c 70<bytes> iwlRxLog             // RX_QUEUE_CB_SIZE(256)
    iwlDmaPut c 88 state0.Scratch
    kWr32 c 96<bytes> 1660                   // offsetofend(prph_scratch, dram.common)
    let s = state0.Scratch
    kWr16 s 0<bytes> (state0.HwRev &&& 0xFFFF) // version.mac_id
    kWr16 s 2<bytes> 0
    kWr16 s 4<bytes> (1668 / 4)            // sizeof(prph_scratch) / 4
    // control: RB_SIZE_4K | MTR_MODE | MTR_FORMAT_256B
    kWr32 s 8<bytes> ((1 <<< 16) ||| (1 <<< 17) ||| (3 <<< 18))
    iwlDmaPut s 48 state0.RxFree          // rbd_cfg.free_rbd_addr
    // firmware sections: lmac | CPU1_CPU2 separator | umac | PAGING separator | paging
    let a = iwlPlaceSections state0 0 636
    let b = iwlPlaceSections state0 a 124
    iwlPlaceSections state0 b 1148 |> ignore
    state0.Iml <- iwlDma state0.ImlLen
    kCopy state0.Iml state0.ImlAddr ((state0.ImlLen) * 1<bytes>)

let private iwlReset (state0: IwlState) =
    iwlSetBit state0 csrReset 0x80                            // SW_RESET
    delayUs 5000

// A failed PNVM or registration can leave firmware running. Stop the
// bus master before the owning proc and its DMA buffers go away.
let private iwlDeactivate (state0: IwlState) =
    if state0.Activated then
        iwlW state0 csrIntMask 0
        iwlW state0 csrInt -1
        iwlW state0 csrFhIntStatus -1
        iwlSetBit state0 csrReset 0x200                      // STOP_MASTER
        if iwlPoll state0 csrReset 0x100 0x100 100 = 0 then iwlFail state0 "DMA stop timeout"
        iwlReset state0
        iwlClrBit state0 csrGpCntrl gpInitDone
        state0.Activated <- false

// iwl_pcie_gen2_apm_init: reset only after ownership, then re-acquire
// before activating the MAC. Never publish host DMA on a clock timeout.
let private iwlActivate (state0: IwlState) =
    if iwlPrepare state0 = 0 then 0
    else
        iwlReset state0
        if iwlPrepare state0 = 0 then 0
        else
            state0.Activated <- true
            iwlSetBit state0 0x100 0x00800000                  // L1A_NO_L0S_RX
            iwlSetBit state0 0x240 (0xFFFF <<< 16)             // FH wait threshold
            iwlSetBit state0 csrHwIfConfig 0x80000             // HAP_WAKE
            iwlSetBit state0 csrGpCntrl gpInitDone
            iwlPoll state0 csrGpCntrl gpMacClockReady gpMacClockReady 25000

let iwlStartFw (state0: IwlState) =
    iwlW state0 csrInt -1
    iwlW state0 csrUcodeGp1Clr (2 ||| 4)                        // SW_BIT_RFKILL | CMD_BLOCKED
    iwlW state0 csrInt -1
    if iwlBlocked state0 then iwlBlock state0
    iwlW state0 csrIntMask iwlIntMask
    iwlSetBit state0 csrMacShadowCtrl ((0x800 <<< 20) ||| 0xFFFFF)
    let cc = iwlCc state0
    if state0.Ctxt = kptrNull then
        if cc then iwlCtxtBuildCc state0 else iwlCtxtBuild state0
    iwlRxKick state0
    if cc then iwlW64 state0 0x40 (dmaOfKva state0.Ctxt)
    else
        iwlW64 state0 csrCtxtInfoAddr (dmaOfKva state0.Ctxt)
        iwlW64 state0 csrImlDataAddr (dmaOfKva state0.Iml)
        iwlW state0 csrImlSize state0.ImlLen
        iwlSetBit state0 csrHwIfConfig 2                        // CSR_AUTO_FUNC_BOOT_ENA
    if iwlPrphW state0 (if cc then 0xA05C44 else prphCpuInitRun) 1 = 0 then 0
    else iwlWaitUntil state0 3000 (fun () -> state0.Alive <> 0)

// Linux fw/pnvm.c: one SKU section, potentially several HW_TYPE records.
// Reuse the host-only ucode section table after ALIVE. The firmware is
// running from separate DMA copies, not this table.
let private iwlSelectPnvm (state0: IwlState) =
    let bp = bufAddrK (bufH state0.PnvmBuf)
    let size = bufLen state0.PnvmBuf
    let mutable inSku = false
    let mutable hw = false
    let mutable valid = true
    let mutable doneSku = false
    let mutable off = 0
    state0.SecCount <- 0
    while valid && not doneSku && off <= size - 8 do
        let t = kRd32 bp (off * 1<bytes>)
        let l = iwlTlvLen bp off size
        let d = kAdd bp ((off + 8) * 1<bytes>)
        if l < 0 then valid <- false
        elif t = 64 then
            if hw && state0.SecCount > 0 then doneSku <- true
            elif l < 12 then valid <- false
            else
                state0.SecCount <- 0
                hw <- false
                inSku <- kRd32 d 0<bytes> = state0.SkuA && kRd32 d 4<bytes> = state0.SkuB && kRd32 d 8<bytes> = state0.SkuC
        elif inSku && t = 58 then
            if l < 4 then valid <- false
            elif kRd16 d 0<bytes> = iwlMacType state0 && kRd16 d 2<bytes> = iwlGf then hw <- true
        elif inSku && t = 19 then
            if l < 4 then valid <- false
            elif kRd32 d 0<bytes> <> ((0xDDDD <<< 16) ||| 0xEEEE) then
                if l = 4 || state0.SecCount = 64 then valid <- false
                else iwlSecAppend state0 d (l - 4)
        off <- off + 8 + ((l + 3) &&& ~~~3)
    valid && (doneSku || off = size) && hw && state0.SecCount > 0

let private iwlPnvmKick (state0: IwlState) =
    if iwlPrphW state0 prphDoorbellIsr6 doorbellPnvm = 0 then 0
    else iwlWaitUntil state0 1000 (fun () -> state0.PnvmDone = 1)

let iwlLoadPnvm (state0: IwlState) =
    if state0.PnvmBuf <= 0 || not (iwlSelectPnvm state0) then 0
    elif not state0.FragmentedPnvm && state0.SecCount <> 2 then 0
    else
        let mutable used = 0
        let mutable i = 0
        while i < state0.SecCount do
            used <- used + iwlSecLen state0 i
            i <- i + 1
        // ctxt-info-v2.c: fragmented images point at an array of LE64 DMA
        // addresses, not at the first payload. Size is still the byte sum.
        state0.PnvmDma <- iwlDma (if state0.FragmentedPnvm then 512 else used)
        let mutable pos = 0
        i <- 0
        while i < state0.SecCount do
            let len = iwlSecLen state0 i
            let dest = if state0.FragmentedPnvm then iwlDma len else kAdd state0.PnvmDma (pos * 1<bytes>)
            kCopy dest (iwlSecAddr state0 i) (len * 1<bytes>)
            if state0.FragmentedPnvm then iwlDmaPut state0.PnvmDma (8 * i) dest
            pos <- pos + len
            i <- i + 1
        iwlTag ()
        putS "PNVM "
        putd state0.SecCount
        putS (if state0.FragmentedPnvm then " segments " else " chunks ")
        putd used
        putS " bytes for sku "
        putx32 state0.SkuA
        nl ()
        iwlDmaPut state0.Scratch 16 state0.PnvmDma
        kWr32 state0.Scratch 24<bytes> used
        iwlPnvmKick state0

// ---------------------------------------------------------------- MVM init commands
let iwlInitCmds (state0: IwlState) =
    let mutable ok = 1
    iwlCmdBegin state0
    iwlP32 state0 0 2                                           // INIT_EXTENDED_CFG: BIT(IWL_INIT_NVM)
    ok <- ok &&& iwlCmd state0 grpSystem 0x03 4
    iwlCmdBegin state0
    ok <- ok &&& iwlCmd state0 grpRegNvm 0x00 4                 // NVM_ACCESS_COMPLETE
    if iwlWaitUntil state0 1000 (fun () -> state0.InitDone = 1) = 0 then
        iwlFail state0 "no INIT_COMPLETE"
        ok <- 0
    iwlCmdBegin state0
    ok <- ok &&& iwlCmd state0 grpRegNvm 0x02 4                 // NVM_GET_INFO
    let macSku = kRd32 state0.Resp 8<bytes>
    let lar = kRd32 state0.Resp 20<bytes>
    iwlTag ()
    putS "NVM mac_sku="
    putx32 macSku
    putS " lar="
    putd lar
    putS " channels="
    putd (kRd32 state0.Resp 24<bytes>)
    nl ()
    iwlCmdBegin state0
    iwlP32 state0 0 3
    ok <- ok &&& iwlCmd state0 grpLong 0x98 4                   // TX_ANT_CONFIGURATION: A+B
    iwlCmdBegin state0
    iwlP32 state0 0 state0.PhySku
    // PHY_CONFIGURATION: v3 = 28 B (+ calib/filter chains), else 12 B
    ok <- ok &&& iwlCmd state0 grpLong 0x6a state0.PhyCfgLen
    // DEVICE_POWER_CMD v7 permits PS. MAC PM still starts disabled.
    iwlCmdBegin state0
    iwlP16 state0 0 1
    ok <- ok &&& iwlCmd state0 grpLong 0x77 4
    iwlCmdBegin state0
    iwlP16 state0 0 ((85 <<< 8) ||| 83)                         // MCC_UPDATE "US"
    ok <- ok &&& iwlCmd state0 grpLong 0xc8 28
    // MAC context 0: BSS station, not associated
    iwlCmdBegin state0
    iwlP32 state0 0 0
    iwlP32 state0 4 1
    iwlP32 state0 8 5
    iwlPMac state0 12 state0.MacLo state0.MacHi
    iwlP32 state0 20 (4 ||| 8 ||| 16)                           // ACCEPT_GRP | BEACON | BCAST_PROBE_RESP
    ok <- ok &&& iwlCmd state0 grpMacConf 0x08 52
    ok

// ---------------------------------------------------------------- scan (SCAN_REQ_UMAC v17)
let iwlPhyBand (band: int) = if band = wfBand2 then 1 elif band = wfBand6 then 2 else 0

let iwlScanChan (state0: IwlState) (n: int) (band: int) (ch: int) (flags: int) =
    let o = 48 + 8 * n
    let cc = iwlCc state0
    iwlP32 state0 o (if cc then flags else flags ||| (iwlPhyBand band <<< 30))
    iwlP8 state0 (o + 4) ch
    if cc then iwlP8 state0 (o + 5) (iwlPhyBand band)            // v15: band, v17: PSD
    iwlP8 state0 (o + 6) 1                                      // iter_count

// Probe template: header + empty SSID | band IEs | common IEs (offsets in buf @616)
let iwlScanTemplate (state0: IwlState) =
    let b = kAdd state0.CmdScratch 616<bytes>
    kWr8 b 0<bytes> 0x40
    let mutable i = 0
    while i < 6 do
        kWr8 b ((4 + i) * 1<bytes>) 0xFF
        kWr8 b ((16 + i) * 1<bytes>) 0xFF
        i <- i + 1
    macPut (kAdd b 10<bytes>) state0.MacLo state0.MacHi
    // empty SSID element at 24..25 (zeroed)
    iwlP16 state0 596 0
    iwlP16 state0 598 26
    // 2.4 GHz: rates 1/2/5.5/11 (basic), ext rates, DS parameter set
    let r2 = [| 1; 4; 0x82; 0x84; 0x8b; 0x96; 50; 8; 0x0c; 0x12; 0x18; 0x24; 0x30; 0x48; 0x60; 0x6c; 3; 1; 0 |]
    i <- 0
    while i < Array.length r2 do
        kWr8 b ((26 + i) * 1<bytes>) r2.[i]
        i <- i + 1
    iwlP16 state0 600 26
    iwlP16 state0 602 (Array.length r2)
    // 5 / 6 GHz: OFDM rates
    let r5 = [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    let o5 = 26 + Array.length r2
    i <- 0
    while i < Array.length r5 do
        kWr8 b ((o5 + i) * 1<bytes>) r5.[i]
        i <- i + 1
    iwlP16 state0 604 o5
    iwlP16 state0 606 (Array.length r5)
    iwlP16 state0 608 o5
    iwlP16 state0 610 (Array.length r5)
    iwlP16 state0 612 (o5 + Array.length r5)
    iwlP16 state0 614 0

// One SCAN_REQ_UMAC for the bands in mask (wfCapBand*): 2.4 + 5 GHz active
// where the regulatory domain allows, 6 GHz PSC channels passive (53 <= 67)
let iwlScanStart (state0: IwlState) (bands: int) (ssid: KPtr) (ssidLen: int) =
    iwlCmdBegin state0
    state0.ScanUid <- (state0.ScanUid + 1) &&& 7
    iwlP32 state0 0 state0.ScanUid
    iwlP16 state0 8 2                                           // PASS_ALL
    iwlP8 state0 11 0                                           // MAC context 0
    let sb = if ssidLen > 0 then 1 else 0
    let mutable n = 0
    if bands &&& wfCapBand2 <> 0 then
        let mutable c = 1
        while c <= 13 do
            iwlScanChan state0 n wfBand2 c sb
            n <- n + 1
            c <- c + 1
    if bands &&& wfCapBand5 <> 0 then
        let mutable c = 36
        while c <= 165 do
            iwlScanChan state0 n wfBand5 c sb
            n <- n + 1
            c <- c + 4
            if c = 68 then c <- 100
            if c = 148 then c <- 149
    if bands &&& wfCapBand6 <> 0 then
        let mutable c = 5
        while c <= 229 do
            iwlScanChan state0 n wfBand6 c (1 <<< 26)
            n <- n + 1
            c <- c + 16
    iwlP8 state0 45 n
    iwlScanTemplate state0
    if ssidLen > 0 then
        iwlP8 state0 1132 ieSsid
        iwlP8 state0 1133 ssidLen
        iwlPMemcpy state0 1134 ssid ssidLen
    state0.Scanning <- 1
    state0.ScanStatus <- 0
    let ok = iwlCmd state0 grpLong 0x0d 1940
    if ok = 0 then state0.Scanning <- 0
    ok

// ---------------------------------------------------------------- TX data queue
let iwlCmdPeer () = 0                  // AP station id
let iwlLinkId = 0
let iwlPhyId = 0

let iwlTxAlloc (state0: IwlState) =
    if state0.TxTfd = kptrNull then
        state0.TxTfd <- iwlDma (iwlTxN * iwlTfdBytes)
        state0.TxBc <- iwlDma 4096
        state0.TxHdr <- iwlDma (iwlTxN * 128)
        state0.TxSlotBuf <- iwlDma 4096

// SCD_QUEUE_CONFIG ADD: tid 0 queue for the AP station (sta 0); 1 = ok
let iwlTxQueueAdd (state0: IwlState) =
    iwlTxAlloc state0
    kZero state0.TxTfd ((iwlTxN * iwlTfdBytes) * 1<bytes>)
    kZero state0.TxBc 4096<bytes>
    state0.TxPtr <- 0
    state0.TxInFlight <- 0
    iwlCmdBegin state0
    iwlP32 state0 0 0
    iwlP32 state0 4 1
    iwlP8 state0 8 0
    iwlP32 state0 16 5                                         // TFD_QUEUE_CB_SIZE(256)
    iwlDmaPut state0.CmdScratch 20 state0.TxBc
    iwlDmaPut state0.CmdScratch 28 state0.TxTfd
    if iwlCmd state0 grpDataPath 0x17 36 = 0 then 0
    else
        state0.TxQid <- kRd16 state0.Resp 0<bytes>
        iwlTag ()
        putS "tx queue "
        putd state0.TxQid
        nl ()
        if state0.TxQid > 0 then 1 else 0

// Only after queue removal acknowledgement or a stopped bus master.
let private iwlTxRetire (state0: IwlState) =
    if state0.TxQid > 0 then
        for i in 0 .. iwlTxN - 1 do
            let h = iwlSlotBuf state0 i
            if h > 0 then bufRelease h
        kZero state0.TxSlotBuf 4096<bytes>
        state0.TxQid <- 0
        state0.TxInFlight <- 0
        state0.TxQuarantined <- false

let iwlTxQueueRemove (state0: IwlState) =
    if state0.TxQid > 0 then
        iwlCmdBegin state0
        iwlP32 state0 0 1
        iwlP32 state0 4 1
        iwlP32 state0 8 0
        if iwlCmd state0 grpDataPath 0x17 36 = 0 then
            state0.TxQuarantined <- true
        else iwlTxRetire state0

// Queue one frame.  hdr (24 B) is copied into the slot's header area; the
// body is (snap? 8-byte LLC/SNAP for ethertype et) + [bodyAddr, bodyLen) of
// buf h (released on TX status).  rate: 0 = firmware rate scaling.
let iwlTxQueue (state0: IwlState) (hdr: KPtr) (snapEt: int) (bodyAddr: KPtr) (bodyLen: int) (h: int) (cookie: int) (rate: int) =
    if state0.TxQid = 0 || state0.TxInFlight >= iwlTxN - 8 then
        if h > 0 then bufRelease h
        0
    else
        let slot = state0.TxPtr &&& (iwlTxN - 1)
        let a = kAdd state0.TxHdr ((slot * 128) * 1<bytes>)
        kZero a 128<bytes>
        let snapLen = if snapEt <> 0 then 8 else 0
        let flen = 24 + snapLen + bodyLen
        kWr8 a 0<bytes> 0x1c
        kWr8 a 1<bytes> 0
        kWr16 a 2<bytes> ((state0.TxQid <<< 8) ||| slot)
        let cc = iwlCc state0
        let header = if cc then 24 else 32                      // TX_CMD v9/v10
        let flags = if rate <> 0 then 1 else 0                  // IWL_TX_FLAGS_CMD_RATE
        kWr16 a 4<bytes> flen
        if cc then kWr32 a 8<bytes> flags else kWr16 a 6<bytes> flags
        kWr32 a 20<bytes> rate
        kCopy (kAdd a (header * 1<bytes>)) hdr 24<bytes>
        // 802.11 sequence number (non-QoS: the driver assigns it)
        kWr16 a ((header + 22) * 1<bytes>) ((state0.TxSeqCtl &&& 0xFFF) <<< 4)
        state0.TxSeqCtl <- state0.TxSeqCtl + 1
        if snapEt <> 0 then
            kWr8 a 96<bytes> 0xAA
            kWr8 a 97<bytes> 0xAA
            kWr8 a 98<bytes> 3
            wr16be (kAdd a 102<bytes>) snapEt
        let tfd = kAdd state0.TxTfd ((slot * iwlTfdBytes) * 1<bytes>)
        let n = 2 + (if snapLen > 0 then 1 else 0) + (if bodyLen > 0 then 1 else 0)
        iwlTfdSet tfd n
        iwlTfdTb tfd 0 a 20
        iwlTfdTb tfd 1 (kAdd a 20<bytes>) (header - 20 + 24)
        let mutable k = 2
        if snapLen > 0 then
            iwlTfdTb tfd k (kAdd a 96<bytes>) 8
            k <- k + 1
        if bodyLen > 0 then iwlTfdTb tfd k bodyAddr bodyLen
        // At most four TBs, so the entire TFD fits in one 64-byte fetch.
        kWr16 state0.TxBc ((slot * 2) * 1<bytes>) (if cc then (flen + 3) / 4 else flen)
        kWr64 state0.TxSlotBuf ((slot * 8) * 1<bytes>) (int64 h)
        kWr64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>) (int64 cookie)
        state0.TxInFlight <- state0.TxInFlight + 1
        state0.TxPtr <- (state0.TxPtr + 1) &&& (if cc then 255 else 0xFFFF)
        iwlW state0 csrWrptr (state0.TxPtr ||| (state0.TxQid <<< 16))
        1

let iwlMgmtRate (state0: IwlState) = if state0.Band = wfBand2 then 0x4000 else 0x4100

// 802.3 frame (DA, SA, type, payload) -> ToDS data frame to the AP
let iwlTxEth (state0: IwlState) (h: int) (f: KPtr) (len: int) (et: int) (cookie: int) =
    let hd = kAdd state0.CmdScratch 3072<bytes>
    kZero hd 24<bytes>
    kWr8 hd 0<bytes> 0x08
    kWr8 hd 1<bytes> (if state0.Ptk = 1 then 0x41 else 0x01)
    macPut (kAdd hd 4<bytes>) state0.BssidLo state0.BssidHi
    macPut (kAdd hd 10<bytes>) state0.MacLo state0.MacHi
    kCopy (kAdd hd 16<bytes>) f 6<bytes>
    let rate = if et = 0x888E && state0.StationAttached then iwlMgmtRate state0 else 0
    iwlTxQueue state0 hd et (kAdd f 14<bytes>) (len - 14) h cookie rate

// ---------------------------------------------------------------- join / assoc / keys / leave
let iwlPhyCtx (state0: IwlState) (action: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 iwlPhyId
    iwlP32 state0 4 action
    iwlP32 state0 8 state0.Chan
    iwlP8 state0 12 (iwlPhyBand state0.Band)
    iwlP8 state0 13 0                                           // 20 MHz
    iwlP8 state0 14 0
    iwlP32 state0 16 0                                          // lmac 0
    iwlP32 state0 20 ((1 <<< 1) ||| (1 <<< 10) ||| (1 <<< 12))  // rxchain_info: A valid, 1 / 1 MIMO
    iwlCmd state0 grpLong 0x08 32

let iwlLinkCfg (state0: IwlState) (action: int) (active: int) (bi: int) (dtim: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 action
    iwlP32 state0 4 iwlLinkId
    iwlP32 state0 8 0
    iwlP32 state0 12 iwlPhyId
    iwlPMac state0 16 state0.MacLo state0.MacHi
    iwlP32 state0 24 (if action = 2 then 1 else 0xFFFF)          // modify: ACTIVE
    iwlP32 state0 28 active
    iwlP32 state0 36 (if state0.Band = wfBand2 then 0xF else 0)       // CCK 1/2/5.5/11
    iwlP32 state0 40 0x15                                       // OFDM 6/12/24 basic
    iwlP32 state0 48 1
    iwlP32 state0 136 bi
    iwlP32 state0 140 dtim
    iwlPMac state0 168 state0.BssidLo state0.BssidHi
    iwlCmd state0 grpMacConf 0x09 208

let iwlStaCfg (state0: IwlState) (aid: int) (mfp: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 (iwlCmdPeer ())
    iwlP32 state0 4 iwlLinkId
    iwlPMac state0 8 state0.BssidLo state0.BssidHi
    iwlPMac state0 16 state0.BssidLo state0.BssidHi
    iwlP32 state0 24 0                                          // STATION_TYPE_PEER
    iwlP32 state0 28 aid
    iwlP32 state0 36 mfp
    iwlP32 state0 52 1                                          // ack_enabled
    iwlCmd state0 grpMacConf 0x0a 104

let iwlMacCfg (state0: IwlState) (assoc: int) (aid: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 0
    iwlP32 state0 4 2
    iwlP32 state0 8 5
    iwlPMac state0 12 state0.MacLo state0.MacHi
    iwlP32 state0 20 (if assoc = 1 then 4 else 4 ||| 8 ||| 16)
    iwlP8 state0 36 assoc
    iwlP16 state0 40 aid
    iwlCmd state0 grpMacConf 0x08 52

let iwlSessionProt (state0: IwlState) (action: int) (tu: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 iwlLinkId
    iwlP32 state0 4 action
    iwlP32 state0 8 0                                           // SESSION_PROTECT_CONF_ASSOC
    iwlP32 state0 12 tu
    iwlP32 state0 16 1
    iwlCmd state0 grpMacConf 0x05 24

// iwl_mvm_power_build_cmd: client PM v1/v2, no DTIM skipping or U-APSD.
let private iwlMacPower (state0: IwlState) (enabled: int) =
    iwlCmdBegin state0
    iwlP16 state0 4 (if enabled = 1 then 3 else 1)
    iwlP16 state0 6 state0.KeepAlive
    if enabled = 1 then
        iwlP32 state0 8 100000
        iwlP32 state0 12 100000
    iwlCmd state0 grpLong 0xa9 40

let iwlLeaveNow (state0: IwlState) (keepLink: int) =
    if state0.LinkUp = 1 then
        state0.Port <- 0
        state0.Ptk <- 0
        if state0.Assoc = 1 && state0.PowerSave = 1 then iwlMacPower state0 0 |> ignore
        if not state0.TxQuarantined then iwlTxQueueRemove state0
        iwlSessionProt state0 3 0 |> ignore
        iwlCmdBegin state0
        iwlP32 state0 0 (iwlCmdPeer ())
        iwlCmd state0 grpMacConf 0x0c 4 |> ignore               // STA_REMOVE
        iwlMacCfg state0 0 0 |> ignore
        iwlLinkCfg state0 2 0 0 0 |> ignore
        iwlLinkCfg state0 3 0 0 0 |> ignore
        iwlPhyCtx state0 3 |> ignore
        state0.LinkUp <- 0
        state0.Assoc <- 0
    if state0.NdEvt <> 0 && keepLink = 0 then ndDrvLink state0.NdEvt 0 0 |> ignore

// Tune to the BSS and set up the AP station + its queue; 0 = ok
let iwlJoin (state0: IwlState) (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) (mfp: int) =
    iwlLeaveNow state0 1
    if state0.TxQuarantined then 5 else
        state0.Band <- band
        state0.Chan <- chan
        state0.BssidLo <- lo
        state0.BssidHi <- hi
        // At least three DTIM periods, rounded up from TU to seconds.
        let keep = int ((3L * int64 dtim * int64 bi * 1024L + 999999L) / 1000000L)
        state0.KeepAlive <- if keep > 25 then keep else 25
        state0.TxSeqCtl <- 0
        let mutable ok = iwlPhyCtx state0 1
        ok <- ok &&& iwlLinkCfg state0 1 0 bi dtim
        ok <- ok &&& iwlLinkCfg state0 2 1 bi dtim
        ok <- ok &&& iwlStaCfg state0 0 mfp
        ok <- ok &&& iwlTxQueueAdd state0
        state0.SessionStarted <- 0
        ok <- ok &&& iwlSessionProt state0 1 900
        if ok = 1 then
            state0.LinkUp <- 1
            ok <- iwlWaitUntil state0 200 (fun () -> state0.SessionStarted = 1)
        if ok = 1 then 0 else 1

let iwlSetAssoc (state0: IwlState) (assoc: int) (aid: int) (mfp: int) =
    let mutable ok = iwlMacCfg state0 assoc aid
    ok <- ok &&& iwlStaCfg state0 aid mfp
    if assoc = 1 then
        ok <- ok &&& iwlMacPower state0 0
        iwlSessionProt state0 3 0 |> ignore
    if ok = 1 then state0.Assoc <- assoc
    if ok = 1 then 0 else 1

// SEC_KEY add / remove; 0 = ok
let iwlSecKey (state0: IwlState) (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) (rsc: int64) =
    let c = if cipher = wfCipherGcmp then 5 else 2
    let f0 = c ||| (if klen = 32 then 0x10 else 0) ||| (if flags &&& wfKeyGroup <> 0 then 0x40 else 0)
    let kf = if flags &&& wfKeyIgtk <> 0 then 2 ||| 0x08 ||| 0x40 else f0
    iwlCmdBegin state0
    if flags &&& wfKeyDel <> 0 then
        iwlP32 state0 0 3
        iwlP32 state0 4 1
        iwlP32 state0 8 idx
        iwlP32 state0 12 kf
    else
        iwlP32 state0 0 1
        iwlP32 state0 4 1
        iwlP32 state0 8 idx
        iwlP32 state0 12 kf
        iwlPMemcpy state0 16 key klen
        kWr64 state0.CmdScratch 64<bytes> rsc
    let ok = iwlCmd state0 grpDataPath 0x18 80
    if flags &&& wfKeyPairwise <> 0 && flags &&& wfKeyDel = 0 && ok = 1 then state0.Ptk <- 1
    if ok = 1 then 0 else 1

// ---------------------------------------------------------------- bring-up
// iwl_set_hw_address_from_csr: an OEM strap overrides the factory OTP.
let private iwlDecodeMac (state0: IwlState) (a: int) (b: int) =
    state0.MacLo <- ((a >>> 24) &&& 0xFF) ||| (((a >>> 16) &&& 0xFF) <<< 8) ||| (((a >>> 8) &&& 0xFF) <<< 16) ||| ((a &&& 0xFF) <<< 24)
    state0.MacHi <- ((b >>> 8) &&& 0xFF) ||| ((b &&& 0xFF) <<< 8)
    state0.MacLo &&& 1 = 0 && (state0.MacLo <> 0 || state0.MacHi <> 0)

let private iwlReadMacAt (state0: IwlState) (reg: int) =
    iwlDecodeMac state0 (iwlR state0 reg) (iwlR state0 (reg + 4))

let private iwlIdentify (state0: IwlState) =
    state0.HwRev <- iwlR state0 csrHwRev
    let mac = iwlMacType state0
    let compatible =
        match state0.Ports.Radio.DeviceId with
        | 0x24F3 | 0x24F4 -> mac = 0x20
        | 0x24FD -> mac = 0x23
        | 0x2723 -> mac = 0x34
        | 0x2725 -> mac = 0x42
        | _ -> mac = 0x37 || mac = 0x43
    iwlTag ()
    putS "dev 8086:"
    putx16 state0.Ports.Radio.DeviceId
    putS " hw_rev "
    putx32 state0.HwRev
    nl ()
    if not compatible then
        iwlFail state0 "unsupported MAC for PCI function"
        false
    elif iwlActivate state0 = 0 then
        iwlFail state0 "NIC ownership or MAC clock timeout"
        false
    elif iwlFhBoot state0 then true
    else
        let rf = iwlRfId state0
        iwlTag ()
        putS "rf_id "
        putx32 rf
        nl ()
        if (rf >>> 12) &&& 0xFFF <> iwlImageRadio state0 || rf &&& (1 <<< 28) <> 0 then
            iwlFail state0 "incompatible radio or CDB"
            false
        elif not (iwlReadMacAt state0 csrMacStrap0 || iwlReadMacAt state0 csrMacOtp0) then
            iwlFail state0 "no valid strap or OTP MAC"
            false
        else true

// ---------------------------------------------------------------- AC 8260/8265 split INIT
// Linux pcie/gen1_2/trans.c: FH service channel 9, one 36-bit transfer
// at a time. The instruction SRAM extension window is only for 0x40000+.
let private iwlFhSection (s: IwlState) (bounce: KPtr) (idx: int) =
    let src = iwlSecAddr s idx
    let baseAddr = kRd32 src (-4<bytes>)
    let len = iwlSecLen s idx
    let dma = dmaOfKva bounce
    let mutable ok = dmaHi32 dma < 16
    let mutable pos = 0
    while ok && pos < len do
        let dst = baseAddr + pos
        let n = if len - pos > 131072 then 131072 else len - pos
        let ext = (int64 dst &&& 0xFFFFFFFFL) >= 0x40000L && (int64 dst &&& 0xFFFFFFFFL) <= 0x57FFFL
        kCopy bounce (kAdd src (pos * 1<bytes>)) (n * 1<bytes>)
        let window = if ext then iwlPrphReadHeld s 0x1FF8 else 0
        if ext then iwlPrphWriteHeld s 0x1FF8 (window ||| 1)
        iwlW s 0x1E20 0
        iwlW s 0x19C8 dst
        iwlW s 0x1948 (dmaLo32 dma)
        iwlW s 0x194C ((dmaHi32 dma <<< 28) ||| n)
        iwlW s 0x1E28 0x101003
        iwlW s 0x1E20 ((1 <<< 31) ||| 0x100000)
        ok <- iwlPoll s csrInt (intFhTx ||| intHwErr ||| intSwErr) intFhTx 1000000 = 1
        iwlW s csrFhIntStatus 3
        iwlW s csrInt intFhTx
        if ext then iwlPrphWriteHeld s 0x1FF8 window
        pos <- pos + n
    ok

let private iwlFhUpload (s: IwlState) =
    let bounce = iwlDma 131072
    iwlW s csrInt -1
    iwlW s csrFhIntStatus -1
    iwlW s csrIntMask intFhTx
    iwlPrphWriteHeld s 0x300C 0x01000000
    let mutable mask = 0
    let mutable cpu = 0
    let mutable i = 0
    let mutable ok = true
    while ok && i < s.SecCount && cpu < 2 do
        if iwlSecLen s i < 0 then
            cpu <- cpu + 1
            mask <- if cpu = 1 then 0xFFFF else -1
            iwlW s csrIntMask iwlIntMask
        else
            ok <- iwlFhSection s bounce i
            mask <- (mask <<< 1) ||| 1
        if ok then iwlW s 0x1AF0 mask
        i <- i + 1
    ok && cpu = 2

// INIT issues a bounded number of reads and never recycles descriptors.
let private iwlFhReceive (s: IwlState) (cmd: int) (seq: int) =
    let deadline = deadlineInMs 2000L<ms>
    let mutable found = kptrNull
    while found = kptrNull && s.RxRead < 24 && not (deadlinePassed deadline) do
        if s.RxRead = (kRd16 s.RxStts 0<bytes> &&& 0xFFF) then
            syncUntil (WaitIrq s.Ports.Radio.Irq) (deadlineEarliest deadline (deadlineInMs 2L<ms>)) |> ignore
        else
            let rb = iwlRbAddr s (s.RxRead + 1)
            s.RxRead <- s.RxRead + 1
            let mutable off = 0
            while found = kptrNull && off <= 4088 do
                let p = kAdd rb (off * 1<bytes>)
                let n = kRd32 p 0<bytes> &&& 0x3FFF
                if n < 4 || n > 4092 - off then off <- 4096
                elif kRd8 p 4<bytes> = cmd && kRd8 p 5<bytes> <= 1 && kRd16 p 6<bytes> = seq then
                    s.RespLen <- n - 4
                    found <- kAdd p 8<bytes>
                else off <- off + ((n + 67) &&& ~~~63)
            iwlW s csrFhIntStatus 0x30000
            iwlW s csrInt (intAlive ||| intFhRx ||| intSwRx)
    found

// Gen1 SCD command FIFO 7, queue 0. A wide NVM_ACCESS_CMD fits in TB0.
let private iwlFhNvmRead (s: IwlState) (section: int) (length: int) =
    let seq = s.CmdPtr
    let b = kAdd s.CmdBufs ((seq * 64) * 1<bytes>)
    let tfd = kAdd s.CmdTfd ((seq * 128) * 1<bytes>)
    kWr16 b 0<bytes> 0x188
    kWr16 b 2<bytes> seq
    kWr16 b 4<bytes> 8
    kWr16 b 10<bytes> section
    kWr16 b 14<bytes> length
    let dma = dmaOfKva b
    kWr8 tfd 3<bytes> 1
    kWr32 tfd 4<bytes> (dmaLo32 dma)
    kWr16 tfd 8<bytes> ((16 <<< 4) ||| dmaHi32 dma)
    s.CmdPtr <- seq + 1
    iwlW s csrWrptr s.CmdPtr
    let p = iwlFhReceive s 0x88 seq
    if p = kptrNull || s.RespLen <> 8 + length || kRd16 p 0<bytes> <> 0 ||
       kRd16 p 2<bytes> <> length || kRd16 p 4<bytes> <> section || kRd16 p 6<bytes> <> 0 then kptrNull
    else kAdd p 8<bytes>

let private iwlFhNvm (s: IwlState) (bc: KPtr) =
    let scd = iwlPrphReadHeld s 0x2C00
    iwlW s 0x410 (scd + 0x600)
    for i in 0 .. 131 do iwlW s 0x418 0
    iwlPrphWriteHeld s 0x2C08 (int (dmaRaw (dmaOfKva bc) >>> 10))
    iwlPrphWriteHeld s 0x2D0C 0x80000
    iwlW s csrWrptr 0
    iwlPrphWriteHeld s 0x2C68 0
    iwlW s 0x410 (scd + 0x604)
    iwlW s 0x418 0x00400040
    iwlPrphWriteHeld s 0x2D0C 0x017F001F
    iwlPrphWriteHeld s 0x2C10 0xFF
    for i in 0 .. 7 do iwlW s (0x1D00 + 32 * i) ((1 <<< 31) ||| 8)
    iwlSetBit s 0x1E98 2
    let sw = iwlFhNvmRead s 1 10
    if sw = kptrNull || kRd32 sw 0<bytes> < 0xA1D then false
    else
        let phy = iwlFhNvmRead s 12 8
        if phy = kptrNull || kRd32 phy 4<bytes> &&& 3 = 0 then false
        else
            let addr = iwlFhNvmRead s 11 8
            if addr <> kptrNull then
                s.MacLo <- kRd32 addr 2<bytes>
                s.MacHi <- kRd16 addr 6<bytes>
            if s.MacLo &&& 1 <> 0 || (s.MacLo = 0 && s.MacHi = 0) ||
               ((int64 s.MacLo &&& 0xFFFFFFFFL) = 0xFFAACC02L && s.MacHi = 0x00EE) then
                iwlDecodeMac s (iwlPrphReadHeld s 0x3080) (iwlPrphReadHeld s 0x3084)
            else true

let private iwlFhInit (s: IwlState) =
    s.RxFree <- iwlDma 4096
    s.RxStts <- iwlDma 4096
    s.RbTab <- iwlDma 4096
    s.CmdTfd <- iwlDma (256 * 128)
    s.CmdBufs <- iwlDma 4096
    let kw = iwlDma 4096
    let bc = iwlDma 32768
    let mutable ok = true
    for i in 0 .. 23 do
        let rb = iwlDma 4096
        let dma = dmaOfKva rb
        if dmaHi32 dma >= 16 then ok <- false
        kWrPtr s.RbTab ((i * 8) * 1<bytes>) rb
        kWr32 s.RxFree ((i * 4) * 1<bytes>) (int (dmaRaw dma >>> 8))
    if not ok || dmaHi32 (dmaOfKva s.RxFree) >= 16 || dmaHi32 (dmaOfKva s.RxStts) >= 16 ||
       dmaHi32 (dmaOfKva s.CmdTfd) >= 16 || dmaHi32 (dmaOfKva s.CmdBufs) >= 16 ||
       dmaHi32 (dmaOfKva kw) >= 16 || dmaHi32 (dmaOfKva bc) >= 16 || iwlGrab s = 0 then false
    else
        iwlW s csrUcodeGp1Clr 6
        iwlW s 0x1C00 0
        iwlW s 0x1BC8 0
        iwlW s 0x1BC4 (int (dmaRaw (dmaOfKva s.RxFree) >>> 8))
        iwlW s 0x1BC0 (int (dmaRaw (dmaOfKva s.RxStts) >>> 4))
        iwlW s 0x1C00 ((1 <<< 31) ||| 0x00501114)
        iwlW s 0x1BC8 24
        iwlPrphWriteHeld s 0x2C10 0
        iwlW s 0x197C (int (dmaRaw (dmaOfKva kw) >>> 4))
        iwlW s 0x19D0 (int (dmaRaw (dmaOfKva s.CmdTfd) >>> 8))
        iwlPrphWriteHeld s 0x2DA8 0x40001
        iwlSetBit s csrMacShadowCtrl ((0x800 <<< 20) ||| 0xFFFFF)
        let alive = if iwlFhUpload s then iwlFhReceive s 1 0x8000 else kptrNull
        ok <- alive <> kptrNull && s.RespLen = 68 && kRd16 alive 0<bytes> = 0xCAFE && kRd32 alive 4<bytes> = 36
        if ok then
            iwlTag ()
            putS "ALIVE split INIT v3\n"
            ok <- iwlFhNvm s bc
        iwlRelease s
        ok

let private iwlFhProbe (s: IwlState) =
    let image = if s.Ports.Radio.DeviceId = 0x24FD then "iwlwifi-8265-36.ucode" else "iwlwifi-8000C-36.ucode"
    if iwlIdentify s then
        iwlTag ()
        putS image
        nl ()
        let firmware = fwClientOpen s.Ports.Firmware
        s.FwBuf <- fwLoad firmware image 120000000
    fwClosePort s.Ports.Firmware
    let ok = s.FwBuf > 0 && iwlParseUcode s s.FwBuf = 1 && iwlFhInit s
    iwlDeactivate s
    if ok && s.Errors = 0 then
        iwlTag ()
        putS "split INIT probe complete, NVM MAC "
        putMac s.MacLo s.MacHi
        putS " (no runtime station)\n"
    else iwlFail s "split INIT probe failed"

// Returns 1 when the firmware is up and configured
let iwlBringUp (state0: IwlState) =
    let identified = iwlIdentify state0
    if identified then
        let ty = iwlMacType state0 = 0x42
        let image = if iwlCc state0 then "iwlwifi-cc-a0-77.ucode" elif ty then "iwlwifi-ty-a0-gf-a0-89.ucode" else "iwlwifi-so-a0-gf-a0-89.ucode"
        let pnvm = if ty then "iwlwifi-ty-a0-gf-a0.pnvm" else "iwlwifi-so-a0-gf-a0.pnvm"
        iwlTag ()
        putS (if iwlCc state0 then "AX200 mac " elif ty then "AX210 mac " else "AX211 mac ")
        putMac state0.MacLo state0.MacHi
        putS (if state0.Ports.Radio.Msi then " MSI " else " polled ")
        putS image
        nl ()
        let firmware = fwClientOpen state0.Ports.Firmware
        state0.FwBuf <- fwLoad firmware image 120000000
        if state0.FwBuf > 0 && not (iwlCc state0) then state0.PnvmBuf <- fwLoad firmware pnvm 120000000
        if state0.FwBuf <= 0 then iwlFail state0 image
        elif not (iwlCc state0) && state0.PnvmBuf <= 0 then iwlFail state0 pnvm
    fwClosePort state0.Ports.Firmware
    if not identified || state0.FwBuf <= 0 || (not (iwlCc state0) && state0.PnvmBuf <= 0) then 0
    elif iwlParseUcode state0 state0.FwBuf = 0 then
        iwlFail state0 "invalid or incompatible ucode image"
        0
    else
        iwlTag ()
        putS "ucode: "
        putd state0.SecCount
        putS " SEC_RT, IML "
        putd state0.ImlLen
        putS " B, phy_sku "
        putx32 state0.PhySku
        nl ()
        // The firmware file buffer is returned after this initial boot.
        state0.PhyCfgLen <- if iwlCmdVer state0 grpLong 0x6a 1 = 3 then 28 else 12
        iwlRxAlloc state0
        iwlCmdAlloc state0
        if iwlStartFw state0 = 0 || state0.Alive <> 1 then
            iwlFail state0 "firmware did not report ALIVE"
            0
        elif not (iwlCc state0) && iwlLoadPnvm state0 = 0 then
            iwlFail state0 "PNVM not accepted"
            0
        elif iwlInitCmds state0 = 0 then
            iwlFail state0 "init commands failed"
            0
        else
            iwlTag ()
            putS "firmware up\n"
            1

// After STOP_MASTER and reset the host still owns the image, PNVM and
// descriptor storage. Reuse those DMA allocations, never the old cursors,
// station keys or pending TX handles. No firmware-service endpoint is needed.
let private iwlPowerDown (state0: IwlState) =
    iwlDeactivate state0
    iwlTxRetire state0
    state0.LinkUp <- 0
    state0.Assoc <- 0
    state0.Port <- 0
    state0.Ptk <- 0
    state0.Scanning <- 0
    state0.SessionStarted <- 0
    state0.Alive <- 0
    state0.InitDone <- 0
    state0.PnvmDone <- 0
    state0.CmdPtr <- 0
    state0.RespSeq <- -1
    kZero state0.CmdBufs ((iwlCmdN * 4096) * 1<bytes>)
    kZero state0.CmdScratch 4096<bytes>
    if state0.PrphInfo <> kptrNull then kZero state0.PrphInfo 4096<bytes>
    iwlW state0 csrIntMask intRfKill
    iwlTag ()
    putS "radio stopped\n"

let private iwlResume (state0: IwlState) =
    let a = state0.SkuA
    let b = state0.SkuB
    let c = state0.SkuC
    iwlRxRestock state0
    let ok = iwlActivate state0 = 1 && iwlStartFw state0 = 1 && state0.Alive = 1 &&
             state0.SkuA = a && state0.SkuB = b && state0.SkuC = c &&
             (iwlCc state0 || iwlPnvmKick state0 = 1) && iwlInitCmds state0 = 1
    if ok && not (iwlBlocked state0) then
        state0.Rfkill <- 0
        iwlTag ()
        putS "rfkill off, firmware restored\n"
        if state0.StationAttached then wfDrvEvent state0.Ports.Events wfkRfkill 0 0
    else
        state0.SkuA <- a
        state0.SkuB <- b
        state0.SkuC <- c
        iwlPowerDown state0
        state0.ResumeFailed <- not ok
        if not ok then iwlFail state0 "radio resume failed"

let private iwlPowerStep (state0: IwlState) =
    if state0.Activated then
        iwlService state0
        if state0.Rfkill = 1 then iwlPowerDown state0
    elif iwlBlocked state0 then
        state0.ResumeFailed <- false
        iwlW state0 csrInt intRfKill
    elif not state0.ResumeFailed then iwlResume state0

// ---------------------------------------------------------------- serving wlan + the stack


let iwlOnScan (state0: IwlState) (h: int) =
    let m = kStruct<WfScan> (wfBody h)
    let cookie = m.cookie
    if not (wfFits h m.ssidLen) || m.ssidLen > 32 then wfDrvDone state0.Ports.Events cookie wfkScan 22 0
    elif state0.Scanning = 1 then wfDrvDone state0.Ports.Events cookie wfkScan 16 0
    elif state0.Rfkill = 1 then wfDrvDone state0.Ports.Events cookie wfkScan 132 0
    else
        state0.ScanCookie <- cookie
        let bands = if m.bands = 0 then iwlBands state0 else m.bands &&& iwlBands state0
        if bands = 0 then wfDrvDone state0.Ports.Events cookie wfkScan 22 0
        elif iwlScanStart state0 bands (wfTailAddr h) m.ssidLen = 0 then
            wfDrvDone state0.Ports.Events cookie wfkScan 5 0

let iwlOnCmd (state0: IwlState) (h: int) =
    let k = wfKind h
    let b = wfBody h
    if state0.Rfkill = 1 then
        // A request already in the command ring may race the kill event.
        let c = kStruct<WfCookie> b
        if k = wfkSetKey then kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone state0.Ports.Events c.cookie k 132 0
        bufRelease h
    elif k = wfkScan then
        iwlOnScan state0 h
        bufRelease h
    elif k = wfkScanAbort then
        let c = kStruct<WfCookie> b
        if state0.Scanning = 1 && c.arg = state0.ScanCookie then
            iwlCmdBegin state0
            iwlP32 state0 0 state0.ScanUid
            iwlCmd state0 grpLong 0x0e 8 |> ignore
        wfDrvDone state0.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        let st =
            if j.band < wfBand2 || j.band > wfBand6 || iwlBands state0 &&& (1 <<< j.band) = 0 then 22
            else iwlJoin state0 j.band j.chan j.beaconInt j.dtim j.bssidLo j.bssidHi j.mfp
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
            let a = wfTailAddr h
            if t.protect = 1 && state0.Ptk = 1 then kWr8 a 1<bytes> (kRd8 a 1<bytes> ||| 0x40)
            // The queue owns the buffer until TX completion, or releases it on failure.
            if iwlTxQueue state0 a 0 (kAdd a 24<bytes>) (len - 24) h cookie (iwlMgmtRate state0) = 0 then
                wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
    elif k = wfkTxEapol then
        let e = kStruct<WfEapol> b
        let cookie = e.cookie
        let len = e.len
        if len < 14 || not (wfFits h len) || state0.LinkUp = 0 then
            bufRelease h
            wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
        elif iwlTxEth state0 h (wfTailAddr h) len 0x888E cookie = 0 then
            wfDrvEvent state0.Ports.Events wfkTxStatus cookie 0
    elif k = wfkAssoc then
        let m = kStruct<WfAssoc> b
        let st = iwlSetAssoc state0 m.assoc m.aid m.mfp
        wfDrvDone state0.Ports.Events m.cookie k st 0
        bufRelease h
    elif k = wfkSetKey then
        let m = kStruct<WfSetKey> b
        let st = if m.keyLen = 16 && wfFits h m.keyLen then iwlSecKey state0 m.cipher m.keyIdx m.flags (wfTailAddr h) m.keyLen m.rsc else 22
        kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
        wfDrvDone state0.Ports.Events m.cookie k st m.flags
        bufRelease h
    elif k = wfkPort then
        let c = kStruct<WfCookie> b
        // Restore the requested policy only after association and key install.
        let ready = c.arg = 0 || (state0.Assoc = 1 && (state0.PowerSave = 0 || iwlMacPower state0 1 = 1))
        let st = if state0.Rfkill = 1 then 132 elif ready then 0 else 5
        if st = 0 then
            state0.Port <- c.arg
            if state0.NdEvt <> 0 then ndDrvLink state0.NdEvt c.arg 1200 |> ignore
        wfDrvDone state0.Ports.Events c.cookie k st 0
        bufRelease h
    elif k = wfkLeave then
        let c = kStruct<WfCookie> b
        iwlLeaveNow state0 c.arg
        wfDrvDone state0.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkPs then
        let c = kStruct<WfCookie> b
        let st =
            if c.arg <> 0 && c.arg <> 1 then 22
            elif state0.Port <> 1 then 107
            elif iwlMacPower state0 c.arg = 0 then 5
            elif state0.Rfkill = 1 then 132
            else 0
        if st = 0 then state0.PowerSave <- c.arg
        wfDrvDone state0.Ports.Events c.cookie k st 0
        bufRelease h
    else bufRelease h

// 802.3 frame from the stack
let iwlOnNdTx (state0: IwlState) (h: int) =
    let len = bufLen h
    if state0.Port = 0 || len < 14 || len > 1514 then
        state0.TxDrop <- state0.TxDrop + 1
        bufRelease h
    else
        let f = ndFrameK h
        let et = rd16be (kAdd f 12<bytes>)
        if iwlTxEth state0 h f len et 0 = 0 then state0.TxDrop <- state0.TxDrop + 1

// Wraps are pure (they only stash the handle): work that wakes other procs runs after sync
let private iwlEvent (state0: IwlState) =
    let network = Choose(Wrap(Recv state0.NdTx, fun h -> state0.PendH <- h; 4),
                         Wrap(Recv state0.NdCtl, fun _ -> 0))
    let requests = if state0.StationAttached then
                       Choose(Wrap(endpointRecvEvent state0.Ports.Commands, fun h -> state0.PendH <- h; 3), network)
                   else network
    if state0.Ports.Radio.Msi then Choose(Wrap(WaitIrq state0.Ports.Radio.Irq, fun _ -> 2), requests)
    else requests

let private iwlDispatch (state0: IwlState) (r: int) =
    if r = 2 then state0.Irqs <- state0.Irqs + 1
    elif r = 3 then
        if state0.PendH = -2 then
            state0.StationAttached <- false
            iwlLeaveNow state0 0
        elif wfTake state0.Ports.Commands state0.PendH then
            if wfValid state0.PendH then iwlOnCmd state0 state0.PendH
            else bufRelease state0.PendH
    elif r = 4 && state0.PendH > 0 && bufTake state0.PendH = 1 then iwlOnNdTx state0 state0.PendH

let private iwlServe (state0: IwlState) =
    state0.NdTx <- ringCreate 256
    state0.NdRx <- ringCreate 256
    state0.NdCtl <- ringCreate 16
    state0.NdEvt <- ringCreate 16
    let caps = iwlBands state0 ||| wfCapPmf ||| wfCapHwCrypto ||| wfCapFwBeaconLoss ||| wfCapPs
    let registered = ndDrvRegister state0.Ports.Network ndKindWifi 0 1500 state0.Ports.Radio.Bdf
                                  state0.MacLo state0.MacHi state0.NdTx state0.NdRx state0.NdCtl state0.NdEvt
    if registered = 1 then
        state0.StationAttached <- wfDrvRegister state0.Ports.Events wfChipIwl caps state0.MacLo state0.MacHi state0.Rfkill = 1
        iwlTag ()
        putS "serving wlan + netdev\n"
        let mutable evt = iwlEvent state0
        while true do
            let r = syncUntil evt (deadlineInMs 10L<ms>)
            let attached = state0.StationAttached
            iwlPowerStep state0
            iwlDispatch state0 r
            if attached && not state0.StationAttached then evt <- iwlEvent state0
    else
        ringFree state0.NdTx
        ringFree state0.NdRx
        ringFree state0.NdCtl
        ringFree state0.NdEvt
        iwlTag ()
        putS "netdev registration rejected\n"

let iwlMain (ports: WfDriverPorts) =
    bufCapStrict ()
    let state0 = newIwlState ports
    let split = iwlFhBoot state0
    if split then iwlFhProbe state0
    let ready = if split then 0 else iwlBringUp state0
    if state0.FwBuf > 0 then bufRelease state0.FwBuf
    if state0.PnvmBuf > 0 then bufRelease state0.PnvmBuf
    if not split then
        if ready = 0 then
            iwlTag ()
            putS "bring-up FAILED\n"
        else iwlServe state0
        iwlDeactivate state0
