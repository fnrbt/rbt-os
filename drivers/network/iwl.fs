[<AutoOpen>]
module Iwl

// ============================================================================
// Intel AX200 (discrete CC/HR), AX210 (TY) and AX211 (CNVi SO/SOF), non-CDB GF.
// AC 8260/8265 use the dual-CPU FH loader and split API 36 INIT/RT images.
// Programming follows Linux iwlwifi (pcie/ctxt-info-v2.c, pcie/gen1_2/*.c,
// fw/pnvm.c, mvm/*.c). The two -89 images have identical CMD_VERSIONS.
//
// One proc owns the device: PCI/MMIO, DMA rings, firmware boot (context info
// v2: IML + DRAM sections + PNVM), the MVM host commands, the TX/RX data
// path and 802.3 <-> 802.11 conversion.  It talks to nobody except through
// rings: the wlan proc (services/network/wifi.fs hw-ops / events) and, once N2's netdev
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
let private intRxTail = 1 <<< 28
let intHwErr = 1 <<< 29
let intFhRx = 1 <<< 31
let iwlIntMask = intAlive ||| intWakeup ||| intSwRx ||| intCtKill ||| intRfKill ||| intSwErr ||| intFhTx ||| intHwErr ||| intFhRx
let private fhIntMask = iwlIntMask ||| intRxTail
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
    Notices: WfNotices
    mutable StationAttached: bool
    mutable TxQuarantined: bool
    mutable TxRecoveryAttempts: int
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
    mutable FhRuntime: bool
    mutable FhCalib: KPtr
    mutable FhDb: KPtr
    mutable FhDbLen: int
    mutable FhBounce: KPtr
    mutable FhPages: KPtr
    mutable FhKeepWarm: KPtr
    mutable FhAux: KPtr
    mutable FhPhyChan: int
    mutable FhPhyRssi: int
    mutable FhGp2: int
    mutable FhTsf: int64
    mutable FhBi: int
    mutable FhDtim: int
    mutable FhEvent: int
    mutable FhPn: int64
    mutable FhKeyMask: int
    mutable FhMfp: int
    mutable FhChains: int
    mutable FhChannels: int64
    mutable FhActive: int64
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
    mutable ScanNotifLogs: int
    mutable SessionStarted: int
    mutable Errors: int
    mutable Irqs: int
    mutable RxPkts: int
    mutable Rfkill: int
    mutable Resuming: bool
    mutable ResumeFailed: bool
    mutable PowerSave: int
    mutable KeepAlive: int
    mutable LinkUp: int
    mutable Assoc: int
    mutable HeCapable: bool
    mutable He: int
    mutable QosSeq: int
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
      Notices = wfNotices ()
      StationAttached = true
      TxQuarantined = false
      TxRecoveryAttempts = 0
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
      FhRuntime = false
      FhCalib = kptrNull
      FhDb = kptrNull
      FhDbLen = 0
      FhBounce = kptrNull
      FhPages = kptrNull
      FhKeepWarm = kptrNull
      FhAux = kptrNull
      FhPhyChan = 0
      FhPhyRssi = 0
      FhGp2 = 0
      FhTsf = 0L
      FhBi = 0
      FhDtim = 0
      FhEvent = 0
      FhPn = 0L
      FhKeyMask = 0
      FhMfp = 0
      FhChains = 0
      FhChannels = 0L
      FhActive = 0L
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
      ScanNotifLogs = 0
      SessionStarted = 0
      Errors = 0
      Irqs = 0
      RxPkts = 0
      Rfkill = 0
      Resuming = false
      ResumeFailed = false
      PowerSave = 0
      KeepAlive = 25
      LinkUp = 0
      Assoc = 0
      HeCapable = false
      He = 0
      QosSeq = 0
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

// These pre-firmware handshakes have no interrupt source. Allow the
// documented settling interval only when the immediate read misses.
let private iwlSettle (state0: IwlState) (off: int) (mask: int) (want: int) (us: int) =
    if iwlR state0 off &&& mask = want then 1
    else
        if us < 1000 then delayUs us else wfSleepMs (us / 1000)
        if iwlR state0 off &&& mask = want then 1 else 0

// Linux iwl_pcie_set_hw_ready: don't reset a function still owned by CSME.
let private iwlOwn (state0: IwlState) =
    let own = 0x00400000
    iwlSetBit state0 csrHwIfConfig own
    let ready = iwlSettle state0 csrHwIfConfig own own 50
    if ready = 1 then iwlSetBit state0 csrMboxSet (1 <<< 5)     // OS_ALIVE
    ready

let private iwlPrepare (state0: IwlState) =
    let mutable ready = iwlOwn state0
    if ready = 0 then
        iwlSetBit state0 0x250 (1 <<< 31)                       // disable link power management
        wfSleepMs 1
        iwlSetBit state0 csrHwIfConfig (1 <<< 27)              // WAKE_ME
        ready <- iwlOwn state0
        if ready = 0 then
            wfSleepMs 150
            ready <- iwlOwn state0
    ready

let iwlRelease (state0: IwlState) = iwlClrBit state0 csrGpCntrl gpMacAccessReq

// MAC_CLOCK_READY must be set *and* GOING_TO_SLEEP clear before HBUS access.
let iwlGrab (state0: IwlState) =
    iwlSetBit state0 csrGpCntrl gpMacAccessReq
    delayUs 2
    let ready = iwlSettle state0 csrGpCntrl (gpMacClockReady ||| 0x10) gpMacClockReady 15000
    if ready = 0 then iwlRelease state0
    ready

let private iwlCc (state0: IwlState) = state0.Ports.Radio.DeviceId = 0x2723

let private iwl7265 (state0: IwlState) = state0.Ports.Radio.DeviceId = 0x095A

let private iwlFhBoot (state0: IwlState) =
    let id = state0.Ports.Radio.DeviceId
    id = 0x095A || id = 0x24F3 || id = 0x24F4 || id = 0x24FD

let private iwlBands (state0: IwlState) =
    if iwlFhBoot state0 then
        (if state0.FhChannels &&& 0x3fffL <> 0L then wfCapBand2 else 0) |||
        (if state0.FhChannels >>> 14 <> 0L then wfCapBand5 else 0)
    elif iwlCc state0 || not state0.HeCapable then wfCapBand2 ||| wfCapBand5
    else wfCapBand2 ||| wfCapBand5 ||| wfCapBand6

// Extended NVM regulatory section: 14 2.4 GHz entries, then two 5 GHz ranges.
let private iwlFhChan (i: int) =
    if i < 14 then i + 1 elif i < 42 then 36 + 4 * (i - 14) else 149 + 4 * (i - 42)

let private iwlFhCanJoin (s: IwlState) (band: int) (chan: int) =
    let mutable valid = false
    for i in 0 .. 50 do
        if (s.FhChannels &&& (1L <<< i)) <> 0L && iwlFhChan i = chan && (band = wfBand2) = (i < 14) then
            valid <- true
    valid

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
        if state0.SecTab = kptrNull then state0.SecTab <- iwlDma 4096
        state0.SecCount <- 0
        state0.FhCalib <- kptrNull
        // SOF uses the SO image; its PNVM HW_TYPE must still match SOF.
        let imageMac = if iwlMacType state0 = 0x43 then 0x37 else iwlMacType state0
        let fh = iwlFhBoot state0
        let c7265 = iwl7265 state0
        let init = fh && not state0.FhRuntime
        let secType = if init then 20 else 19                 // SEC_INIT vs SEC_RT
        let mutable paging = 0
        let major = if c7265 then 29 elif fh then 36 elif iwlCc state0 then 77 else 89
        let mutable hw = fh                                 // no HW_TYPE in API 29/36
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
                        valid <- count > 0 && ((bank = 0 && so = iwlSepLmac) || (not c7265 && bank = 1 && so = iwlSepPaging))
                        if valid then
                            iwlSecAppend state0 d -1
                            bank <- bank + 1
                            count <- 0
                    elif count = 64 || l = 4 || (fh && bank < 2 && count >= 15) then valid <- false
                    else
                        iwlSecAppend state0 d (l - 4)
                        count <- count + 1
            elif fh && t = 22 then
                if l <> 12 then valid <- false
                elif kRd32 d 0<bytes> = (if init then 1 else 0) then state0.FhCalib <- kAdd d 4<bytes>
            elif fh && not c7265 && t = 32 then
                if l <> 4 then valid <- false else paging <- kRd32 d 0<bytes>
            elif fh && t = 31 then
                valid <- l = 4 && kRd32 d 0<bytes> = (if c7265 then 40 else 52)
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
        let splitOk =
            if c7265 then state0.FhCalib <> kptrNull && bank = 1 && count = 0 && state0.SecCount >= 2
            elif fh then state0.FhCalib <> kptrNull && count = 2 && bank = 2 && paging > 0 && paging <= 1048576 &&
                         paging % 4096 = 0 && iwlSecLen state0 (state0.SecCount - 1) = paging &&
                         iwlSecLen state0 (state0.SecCount - 2) <= 4096
            else bank = 2 && count > 0
        if valid && off = size && hw && version && iml && state0.CmdVerLen > 0 && splitOk then 1 else 0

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

let iwlRxKick (state0: IwlState) =
    dmaWmb ()
    iwlW state0 (if iwlFhBoot state0 then 0x1BC8 else csrRfhQ0Widx) ((state0.RxWrite &&& (iwlRxN - 1)) &&& ~~~7)

let private iwlRxRestock (state0: IwlState) =
    // Leave one write group free. Reset discards all previous completions.
    kZero state0.RxStts 4096<bytes>
    state0.RxWrite <- 0
    state0.RxRead <- 0
    // FH descriptors stay in slot order, no used ring or buffer IDs.
    if iwlFhBoot state0 then state0.RxWrite <- iwlRxN - 8
    else
        for i in 1 .. iwlRxN - 8 do iwlRxPost state0 i

let iwlRxAlloc (state0: IwlState) =
    state0.RxFree <- iwlDma (iwlRxN * 16)
    if not (iwlFhBoot state0) then state0.RxUsed <- iwlDma (iwlRxN * (if iwlCc state0 then 4 else 32))
    state0.RxStts <- iwlDma 4096
    state0.RbTab <- iwlDma 4096
    let mutable i = 0
    while i < iwlRxN do
        let rb = pageAllocK ()
        kWrPtr state0.RbTab ((i * 8) * 1<bytes>) rb
        if iwlFhBoot state0 then kWr32 state0.RxFree ((i * 4) * 1<bytes>) (int (dmaRaw (dmaOfKva rb) >>> 8))
        i <- i + 1
    iwlRxRestock state0

// ---------------------------------------------------------------- command queue
let iwlCmdAlloc (state0: IwlState) =
    state0.CmdTfd <- iwlDma (if iwlFhBoot state0 then 256 * 128 else iwlCmdN * iwlTfdBytes)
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

// 8000 FH TFD: 20 six-byte TBs with a 36-bit address and a 12-bit length.
let private iwlFhTb (tfd: KPtr) (i: int) (buf: KPtr) (len: int) =
    let o = (4 + i * 6) * 1<bytes>
    let dma = dmaOfKva buf
    kWr32 tfd o (dmaLo32 dma)
    kWr16 tfd (o + 4<bytes>) ((len <<< 4) ||| dmaHi32 dma)

// Enqueue a host command (wide header) from iwlCmdScratch; returns its seq (-1 on invalid length)
let iwlCmdSend (state0: IwlState) (grp: int) (cmd: int) (len: int) =
    let fh = iwlFhBoot state0
    let maxTotal = if fh then 4095 else 4096
    if len < 0 || 8 + len > maxTotal then -1
    else
    let slot = state0.CmdPtr &&& (iwlCmdN - 1)
    let b = kAdd state0.CmdBufs ((slot * 4096) * 1<bytes>)
    kWr8 b 0<bytes> cmd
    kWr8 b 1<bytes> grp
    let seq = if fh then state0.CmdPtr else slot
    kWr16 b 2<bytes> seq
    kWr16 b 4<bytes> len
    kWr8 b 6<bytes> 0
    kWr8 b 7<bytes> 0
    kCopy (kAdd b 8<bytes>) state0.CmdScratch ((len) * 1<bytes>)
    let total = 8 + len
    let tfd = kAdd state0.CmdTfd ((if fh then seq * 128 else slot * iwlTfdBytes) * 1<bytes>)
    if fh then
        kWr8 tfd 3<bytes> (if total > 20 then 2 else 1)
        iwlFhTb tfd 0 b (if total > 20 then 20 else total)
        if total > 20 then iwlFhTb tfd 1 (kAdd b 20<bytes>) (total - 20)
    elif total > 20 then
        iwlTfdSet tfd 2
        iwlTfdTb tfd 0 b 20
        iwlTfdTb tfd 1 (kAdd b 20<bytes>) (total - 20)
    else
        iwlTfdSet tfd 1
        iwlTfdTb tfd 0 b total
    dmaWmb ()
    // Hardware cursor wraps at max_tfd_queue_size, not at the command window.
    state0.CmdPtr <- (state0.CmdPtr + 1) &&& (if fh || iwlCc state0 then 255 else 0xFFFF)
    state0.RespSeq <- -1
    iwlW state0 csrWrptr state0.CmdPtr
    seq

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
    logEvent 4 501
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
let iwlRxDataFrame (state0: IwlState) (f: KPtr) (len: int) (status: int) (pad: int) =
    let fc = kRd8 f 0<bytes>
    let fc1 = kRd8 f 1<bytes>
    let sub = (fc >>> 4) &&& 0xF
    let hl0 = if (fc1 &&& 3) = 3 then 30 else 24
    let hl = if sub &&& 8 = 0 then hl0 elif fc1 &&& 0x80 <> 0 then hl0 + 6 else hl0 + 2
    let prot = fc1 &&& 0x40
    let dec = if status &&& 0x800 <> 0 then 1 else 0
    if sub &&& 4 <> 0 then ()
    elif (fc1 &&& 3) <> 2 || prot <> 0 && dec = 0 then state0.RxDrop <- state0.RxDrop + 1
    else
        let po = hl + pad + (if prot <> 0 then 8 else 0)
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
            elif state0.Ptk = 1 && prot = 0 then state0.RxDrop <- state0.RxDrop + 1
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

// API 36 verifies the CCMP MIC but leaves replay checks to the host. The
// first 2 KiB of CmdScratch are the live command payload, the TX header
// starts at 3072. Keep a PN per key and TID plus a separate management
// counter in between. Larger INIT PHY records precede all key installs.
let private iwlFhRxCounter (slot: int) (tid: int) = (2048 + 8 * (slot * 17 + tid)) * 1<bytes>

let private iwlFhRxFresh (s: IwlState) (f: KPtr) (len: int) (ftype: int) =
    let qos = ftype = 2 && kRd8 f 0<bytes> &&& 0x80 <> 0
    let hdr = if qos then 26 else 24
    if len < hdr + 8 || (ftype <> 0 && ftype <> 2) then false
    else
        let iv = kAdd f (hdr * 1<bytes>)
        let flags = kRd8 iv 3<bytes>
        let id = flags >>> 6
        let group = kRd8 f 4<bytes> &&& 1 <> 0
        let slot = if group then id + 1 else 0
        let tid = if ftype = 0 then 16 elif qos then kRd8 f 24<bytes> &&& 15 else 0
        let pn = ((int64 (kRd32 iv 4<bytes>) &&& 0xffffffffL) <<< 16) ||| int64 (kRd16 iv 0<bytes>)
        let off = iwlFhRxCounter slot tid
        if flags &&& 0x20 = 0 || (not group && id <> 0) || s.FhKeyMask &&& (1 <<< slot) = 0 ||
           pn <= kRd64 s.CmdScratch off then false
        else
            kWr64 s.CmdScratch off pn
            true

// RX_MPDU: FH trailer or the v1 (CC) or v3 (TY/SO) descriptor.
let iwlOnRxMpdu (state0: IwlState) (pl: KPtr) (plen: int) =
    let cc = iwlCc state0
    let fh = iwlFhBoot state0
    let desc = if fh then 4 elif cc then 48 else 64
    let mlen = if plen >= desc then kRd16 pl 0<bytes> else 0
    let endPos = desc + mlen
    let status =
        if fh && endPos + 4 <= plen then kRd32 pl (endPos * 1<bytes>)
        elif not fh && plen >= desc then kRd32 pl 12<bytes>
        else 0
    // Verify decryption status on both FH and AX2xx (non-FH) descriptors:
    // bit 11 (0x800) = DECRYPTED, bits 10:8 (0x700) = DECRYPT_STATUS (2 = OK), bit 6 (0x40) = ICV/MIC OK.
    let micOk =
        if status &&& 0x800 = 0 then true
        elif fh then status &&& 0x740 = 0x240
        else (status &&& 0x700 = 0x200) && (status &&& 0x80 = 0)
    if mlen >= 24 && endPos <= plen && status &&& 1 <> 0 && micOk && (not fh || (status &&& 2 <> 0 && state0.FhPhyChan > 0)) then
        let chan = if fh then state0.FhPhyChan else kRd8 pl (if cc then 34<bytes> else 42<bytes>)
        let band = if fh || cc then (if chan <= 14 then wfBand2 else wfBand5) else iwlBandOf ((kRd8 pl 7<bytes> >>> 6) &&& 3)
        let rssi = if fh then state0.FhPhyRssi else 0 - kRd8 pl (if cc then 32<bytes> else 40<bytes>)
        let f = kAdd pl (desc * 1<bytes>)
        let ftype = (kRd8 f 0<bytes> >>> 2) &&& 3
        let len = if fh && status &&& 0x800 <> 0 then mlen - 8 else mlen
        if fh && status &&& 0x800 <> 0 && not (iwlFhRxFresh state0 f len ftype) then
            state0.RxDrop <- state0.RxDrop + 1
        elif len >= 24 then
            if ftype = 0 then iwlRxMgmt state0 f len band chan rssi status
            elif ftype = 2 then
                let pad = if not fh && kRd8 pl 3<bytes> &&& 0x20 <> 0 then 2 else 0
                iwlRxDataFrame state0 f len status pad

// ---------------------------------------------------------------- TX completion
let iwlSlotBuf (state0: IwlState) (slot: int) = int (kRd64 state0.TxSlotBuf ((slot * 8) * 1<bytes>))
let iwlSlotCookie (state0: IwlState) (slot: int) = int (kRd64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>))

let iwlOnTxResp (state0: IwlState) (seq: int) (pl: KPtr) =
    let slot = seq &&& (iwlTxN - 1)
    let st = kRd16 pl (if iwlFhBoot state0 then 36<bytes> else 40<bytes>) &&& 0xFF
    let h = iwlSlotBuf state0 slot
    let ok = if h > 0 then st = 1 else false
    if h > 0 then
        if st = 1 then state0.TxOk <- state0.TxOk + 1 else state0.TxFail <- state0.TxFail + 1
        bufRelease h
        if iwlFhBoot state0 then kZero (kAdd state0.TxHdr ((slot * 128 + 24) * 1<bytes>)) 16<bytes>
        kWr64 state0.TxSlotBuf ((slot * 8) * 1<bytes>) 0L
        let c = iwlSlotCookie state0 slot
        kWr64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>) 0L
        if state0.TxInFlight > 0 then state0.TxInFlight <- state0.TxInFlight - 1
        if c <> 0 then wfDrvEvent state0.Ports.Events wfkTxStatus c (if ok then 1 else 0)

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
    elif legacy && iwlFhBoot state0 && cmd = 0xc0 && plen >= 68 then
        state0.FhPhyChan <- kRd16 pl 22<bytes>
        state0.FhPhyRssi <- 0 - kRd8 pl 28<bytes>
        state0.FhGp2 <- kRd32 pl 4<bytes>
        state0.FhTsf <- kRd64 pl 8<bytes>
    elif legacy && iwlFhBoot state0 && cmd = 1 && plen = 68 then
        let want = if iwl7265 state0 then 29 else 36
        state0.Alive <- if kRd16 pl 0<bytes> = 0xCAFE && kRd32 pl 4<bytes> = want then 1 else 2
    elif legacy && iwlFhBoot state0 && cmd = 0x6b && not state0.FhRuntime then
        let n = if plen >= 4 then kRd16 pl 2<bytes> + 4 else 0
        if n <= 4 || n > plen || n > 4087 || state0.FhDbLen + n > 65536 then iwlFail state0 "bad PHY DB record"
        else
            kCopy (kAdd state0.FhDb (state0.FhDbLen * 1<bytes>)) pl (n * 1<bytes>)
            state0.FhDbLen <- state0.FhDbLen + n
    elif legacy && iwlFhBoot state0 && cmd = 0x2a && plen >= 24 && kRd32 pl 12<bytes> = 0 then
        let uid = kRd32 pl 8<bytes>
        if state0.FhEvent = uid then
            state0.SessionStarted <- kRd32 pl 16<bytes> &&& kRd32 pl 20<bytes> &&& 1
            if state0.SessionStarted = 0 then state0.FhEvent <- 0
    elif legacy && cmd = 1 && plen >= 128 then iwlOnAlive state0 pl
    elif legacy && cmd = 4 then state0.InitDone <- 1
    elif grp = grpRegNvm && cmd = 0xfe then state0.PnvmDone <- 1
    elif legacy && not (iwl7265 state0) && cmd = 0x0f && plen >= 7 && state0.Scanning = 1 && kRd32 pl 0<bytes> = state0.ScanUid then
        state0.ScanStatus <- kRd8 pl 6<bytes>
        state0.Scanning <- 0
        if state0.StationAttached then wfDrvDone state0.Ports.Events state0.ScanCookie wfkScan (if state0.ScanStatus = 1 then 0 else state0.ScanStatus) 0
    elif legacy && iwl7265 state0 && cmd = 0x6d && plen >= 12 && state0.Scanning = 1 then
        state0.ScanStatus <- kRd8 pl 2<bytes>
        state0.Scanning <- 0
        iwlTag ()
        putS "scan7265 done st="
        putd state0.ScanStatus
        putS " rx="
        putd state0.RxPkts
        putS " irqs="
        putd state0.Irqs
        nl ()
        if state0.StationAttached then wfDrvDone state0.Ports.Events state0.ScanCookie wfkScan (if state0.ScanStatus = 1 then 0 else state0.ScanStatus) 0
    elif iwl7265 state0 && state0.Scanning = 1 && cmd <> 0xc0 && cmd <> 0xc1 && state0.ScanNotifLogs < 8 then
        state0.ScanNotifLogs <- state0.ScanNotifLogs + 1
        iwlTag ()
        putS "scan7265 notif grp="
        putd grp
        putS " cmd="
        putx8 cmd
        putS " plen="
        putd plen
        nl ()
    elif grp = grpMacConf && cmd = 0xfb && plen >= 12 then
        state0.SessionStarted <- kRd32 pl 8<bytes>
    elif (grp = grpMacConf && cmd = 0xf6) || (legacy && cmd = 0xa2) then
        // Linux mvm/mac-ctxt.c: an early notification is not a lost link.
        if state0.Port = 1 && state0.StationAttached && state0.Scanning = 0 && plen >= 20 &&
           kRd32 pl 0<bytes> = 0 && kRd32 pl 4<bytes> >= 4 && kRd32 pl 8<bytes> >= 19 then
            state0.Notices.Lost <- true

// One RX packet at p.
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
                // The TIME_EVENT start notification can be in this same
                // closed RB batch. Install the UID before dispatching it.
                if iwlFhBoot state0 && cmd = 0x29 && n >= 16 && kRd32 pl 0<bytes> <> 0 then
                    state0.FhEvent <- kRd32 pl 8<bytes>
            elif cmd = 0x1c && qid = state0.TxQid && plen >= (if iwlFhBoot state0 then 40 else 44) then iwlOnTxResp state0 seq pl

// Pre-AX210 firmware can pack more than one response in a receive
// buffer. Frames begin at the next FH_RSCSR_FRAME_ALIGN boundary.
let private iwlRxBuffer (state0: IwlState) (rb: KPtr) =
    if not (iwlCc state0 || iwlFhBoot state0) then iwlRxPacket state0 rb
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
    let fh = iwlFhBoot state0
    let mask = if fh then iwlRxN - 1 else 0xFFF
    let closed = kRd16 state0.RxStts 0<bytes> &&& mask
    if state0.RxRead <> closed then dmaRmb ()
    let mutable n = 0
    while state0.RxRead <> closed && n < iwlRxN do
        let slot = state0.RxRead &&& (iwlRxN - 1)
        let rbid =
            if fh then slot + 1
            elif iwlCc state0 then kRd32 state0.RxUsed ((slot * 4) * 1<bytes>) &&& 0xFFF
            else kRd16 state0.RxUsed ((slot * 32 + 4) * 1<bytes>)
        if rbid >= 1 && rbid <= iwlRxN then
            iwlRxBuffer state0 (iwlRbAddr state0 rbid)
            if fh then state0.RxWrite <- (state0.RxWrite + 1) &&& mask
            else iwlRxPost state0 rbid
        state0.RxRead <- (state0.RxRead + 1) &&& mask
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
            wfLinkChange state0.Notices 0
            if state0.StationAttached then wfRadioChange state0.Notices 1

// Interrupt causes (MSI/legacy): ack, react, then reap RX
let iwlService (state0: IwlState) =
    let st = iwlR state0 csrInt
    if st <> 0 && not ((int64 st &&& 0xFFFFFFFFL) = 0xFFFFFFFFL) then
        iwlW state0 csrInt st
        if iwlFhBoot state0 then
            // The IRQ can precede the final DMA write of the closed index.
            // Arm one hardware tail interrupt per RX burst, never on its own expiry.
            let rx = st &&& (intFhRx ||| intSwRx) <> 0
            if rx then iwlW state0 csrFhIntStatus 0x40030000
            if rx || st &&& intRxTail <> 0 then
                mmioWr8 state0.Ports.Radio.Bar 5 0
                if rx then mmioWr8 state0.Ports.Radio.Bar 5 0xff
            if st &&& intFhTx <> 0 then iwlW state0 csrFhIntStatus 3
        if st &&& intAlive <> 0 then iwlRxKick state0
        if st &&& intRfKill <> 0 && iwlBlocked state0 then iwlBlock state0
        if st &&& (intSwErr ||| intHwErr) <> 0 then iwlFail state0 "firmware/hardware error interrupt"
    iwlRxService state0 |> ignore

// The cause may coalesce while an earlier batch is being returned. Check
// the hardware producer as well as the unmasked causes after rearming.
let private iwlPending (s: IwlState) =
    let causes = iwlR s csrInt
    let present = (int64 causes &&& 0xFFFFFFFFL) <> 0xFFFFFFFFL
    if not s.Activated then
        present && (causes &&& intRfKill <> 0 || (not s.ResumeFailed && not (iwlBlocked s)))
    else
        let fh = iwlFhBoot s
        let mask = if fh then iwlRxN - 1 else 0xFFF
        let enabled = if fh then fhIntMask else iwlIntMask
        (present && causes &&& enabled <> 0) || (kRd16 s.RxStts 0<bytes> &&& mask) <> s.RxRead

// Count delivered waits during boot and synchronous commands as well as
// steady-state traffic. Draining an already-pending RX batch is not a wake.
let private iwlIrqDelivered (s: IwlState) =
    s.Irqs <- s.Irqs + 1
    wfRearm s.Ports.Radio

// Wait up to ms for cond, servicing the device
let iwlWaitUntil (state0: IwlState) (ms: int) (cond: unit -> bool) =
    let deadline = deadlineInMs (int64 ms * 1L<ms>)
    let irq = WaitIrq state0.Ports.Radio.Irq
    iwlService state0
    while not (cond ()) && not (deadlinePassed deadline) do
        let delivered = not (iwlPending state0) && syncUntil irq deadline = 1
        iwlService state0
        if delivered then iwlIrqDelivered state0
    if cond () then 1 else 0

// Send a command and wait for its response (1 = got it)
let iwlCmd (state0: IwlState) (grp: int) (cmd: int) (len: int) =
    // Linux mvm/nvm.c sends NVM_ACCESS_CMD with CMD_SEND_IN_RFKILL.
    // Split INIT needs the station MAC to register even with the radio off.
    let initNvm = cmd = 0x88 && grp = grpLong && iwlFhBoot state0 && not state0.FhRuntime
    if not state0.Activated || (not initNvm && ((state0.Rfkill = 1 && not state0.Resuming) || iwlBlocked state0)) then 0
    else
        let irqsBefore = state0.Irqs
        let seq = iwlCmdSend state0 grp cmd len
        let ok = iwlWaitUntil state0 500 (fun () -> state0.RespSeq = seq)
        if ok = 0 then
            logEvent 4 502
            iwlTag ()
            putS "ERROR: no response to command "
            putx8 grp
            putc 46
            putx8 cmd
            putS " seq="; putd seq; putS " last="; putd state0.RespSeq
            putS " irqs="; putd state0.Irqs
            putS " cmdirqs="; putd (state0.Irqs - irqsBefore)
            putS " rx="; putd state0.RxRead
            nl ()
            state0.Errors <- state0.Errors + 1
        ok

// Send a command whose firmware response carries a leading u32 status (0 = ok).
let private iwlCmdOk (state0: IwlState) (grp: int) (cmd: int) (len: int) =
    if iwlCmd state0 grp cmd len = 1 && state0.RespLen >= 4 && kRd32 state0.Resp 0<bytes> = 0 then 1 else 0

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
    wfSleepMs 5

// A failed PNVM or registration can leave firmware running. Stop the
// bus master before the owning proc and its DMA buffers go away.
let private iwlDeactivate (state0: IwlState) =
    if state0.Activated then
        iwlW state0 csrIntMask 0
        iwlW state0 csrInt -1
        iwlW state0 csrFhIntStatus -1
        iwlSetBit state0 csrReset 0x200                      // STOP_MASTER
        if iwlSettle state0 csrReset 0x100 0x100 100 = 0 then iwlFail state0 "DMA stop timeout"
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
            // L1A_NO_L0S_RX; 7000 also needs the L0s exit timer disabled.
            iwlSetBit state0 0x100 (if iwl7265 state0 then 0x20800000 else 0x00800000)
            iwlSetBit state0 0x240 (0xFFFF <<< 16)             // FH wait threshold
            iwlSetBit state0 csrHwIfConfig 0x80000             // HAP_WAKE
            iwlSetBit state0 csrGpCntrl gpInitDone
            iwlSettle state0 csrGpCntrl gpMacClockReady gpMacClockReady 25000

let iwlStartFw (state0: IwlState) =
    state0.Alive <- 0
    state0.InitDone <- 0
    state0.PnvmDone <- 0
    state0.CmdPtr <- 0
    state0.RespSeq <- -1
    state0.RespLen <- 0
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
    iwlCmdBegin state0
    iwlP32 state0 0 2                                           // INIT_EXTENDED_CFG: BIT(IWL_INIT_NVM)
    let mutable ok = iwlCmd state0 grpSystem 0x03 4
    if ok = 1 then
        iwlCmdBegin state0
        ok <- iwlCmd state0 grpRegNvm 0x00 4                    // NVM_ACCESS_COMPLETE
    if ok = 1 && iwlWaitUntil state0 1000 (fun () -> state0.InitDone = 1) = 0 then
        iwlFail state0 "no INIT_COMPLETE"
        ok <- 0
    if ok = 1 then
        iwlCmdBegin state0
        ok <- iwlCmd state0 grpRegNvm 0x02 4                    // NVM_GET_INFO
        if ok = 1 && state0.RespLen < 28 then ok <- 0
    if ok = 1 then
        let macSku = kRd32 state0.Resp 8<bytes>
        let chains = kRd32 state0.Resp 12<bytes> &&& kRd32 state0.Resp 16<bytes>
        let tlc = iwlCmdVer state0 grpDataPath 0x0f 0
        state0.HeCapable <- macSku &&& 0x10 <> 0 && chains &&& 1 <> 0 && (tlc = 3 || tlc = 4)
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
        ok <- iwlCmd state0 grpLong 0x98 4                      // TX_ANT_CONFIGURATION: A+B
    if ok = 1 then
        iwlCmdBegin state0
        iwlP32 state0 0 state0.PhySku
        // PHY_CONFIGURATION: v3 = 28 B (+ calib/filter chains), else 12 B
        ok <- iwlCmd state0 grpLong 0x6a state0.PhyCfgLen
    if ok = 1 then
        // DEVICE_POWER_CMD v7 permits PS. MAC PM still starts disabled.
        iwlCmdBegin state0
        iwlP16 state0 0 1
        ok <- iwlCmd state0 grpLong 0x77 4
    if ok = 1 then
        iwlCmdBegin state0
        iwlP16 state0 0 ((85 <<< 8) ||| 83)                     // MCC_UPDATE "US"
        ok <- iwlCmd state0 grpLong 0xc8 28
    if ok = 1 then
        // MAC context 0: BSS station, not associated
        iwlCmdBegin state0
        iwlP32 state0 0 0
        iwlP32 state0 4 1
        iwlP32 state0 8 5
        iwlPMac state0 12 state0.MacLo state0.MacHi
        iwlP32 state0 20 (4 ||| 8 ||| 16)                       // ACCEPT_GRP | BEACON | BCAST_PROBE_RESP
        ok <- iwlCmdOk state0 grpMacConf 0x08 52
    ok

// ---------------------------------------------------------------- scan (SCAN_REQ_UMAC v7/v15/v17)
let iwlPhyBand (band: int) = if band = wfBand2 then 1 elif band = wfBand6 then 2 else 0

let iwlScanChan (state0: IwlState) (n: int) (band: int) (ch: int) (flags: int) =
    let o = 48 + 8 * n
    let cc = iwlCc state0
    let fh = iwlFhBoot state0
    iwlP32 state0 o (if cc || fh then flags else flags ||| (iwlPhyBand band <<< 30))
    iwlP8 state0 (o + 4) ch
    if cc then iwlP8 state0 (o + 5) (iwlPhyBand band)            // v15: band, v17: PSD
    iwlP8 state0 (o + (if fh then 5 else 6)) 1                  // iter_count

// Probe template: header + empty SSID | band IEs | common IEs.
// API 36 has 52 channel slots, a 12-byte schedule and two band segments.
let iwlScanTemplate (state0: IwlState) =
    let fh = iwlFhBoot state0
    let pp = if fh then 48 + 52 * 8 + 12 else 596
    let common = pp + (if fh then 12 else 16)
    let b = kAdd state0.CmdScratch ((common + 4) * 1<bytes>)
    kWr8 b 0<bytes> 0x40
    let mutable i = 0
    while i < 6 do
        kWr8 b ((4 + i) * 1<bytes>) 0xFF
        kWr8 b ((16 + i) * 1<bytes>) 0xFF
        i <- i + 1
    macPut (kAdd b 10<bytes>) state0.MacLo state0.MacHi
    // empty SSID element at 24..25 (zeroed)
    iwlP16 state0 (pp + 2) 26
    // 2.4 GHz: rates 1/2/5.5/11 (basic), ext rates, DS parameter set
    let r2 = [| 1; 4; 0x82; 0x84; 0x8b; 0x96; 50; 8; 0x0c; 0x12; 0x18; 0x24; 0x30; 0x48; 0x60; 0x6c; 3; 1; 0 |]
    i <- 0
    while i < Array.length r2 do
        kWr8 b ((26 + i) * 1<bytes>) r2.[i]
        i <- i + 1
    iwlP16 state0 (pp + 4) 26
    iwlP16 state0 (pp + 6) (Array.length r2)
    // 5 / 6 GHz: OFDM rates
    let r5 = [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    let o5 = 26 + Array.length r2
    i <- 0
    while i < Array.length r5 do
        kWr8 b ((o5 + i) * 1<bytes>) r5.[i]
        i <- i + 1
    iwlP16 state0 (pp + 8) o5
    iwlP16 state0 (pp + 10) (Array.length r5)
    if not fh then
        iwlP16 state0 608 o5
        iwlP16 state0 610 (Array.length r5)
    iwlP16 state0 common (o5 + Array.length r5)

// LMAC scan offload request (7265D-29, 1772 B): header + direct_scan[20] +
// prio/iter/delay/chan_opt + channels[40]*12 + probe_req_v1.
let private iwlScanStart7265 (state0: IwlState) (bands: int) (ssid: KPtr) (ssidLen: int) =
    iwlCmdBegin state0
    state0.ScanUid <- 0
    let sb = if ssidLen > 0 then 1 else 0
    let mutable n = 0
    for i in 0 .. 50 do
        let band = if i < 14 then wfBand2 else wfBand5
        if n < 40 && bands &&& (1 <<< band) <> 0 && state0.FhChannels &&& (1L <<< i) <> 0L then
            let o = 764 + 12 * n
            let flags = 0x10000002 ||| (if state0.FhActive &&& (1L <<< i) <> 0L then sb else (1 <<< 26))
            iwlP32 state0 o flags
            iwlP16 state0 (o + 4) (iwlFhChan i)
            iwlP16 state0 (o + 6) 1
            n <- n + 1
    iwlP8 state0 4 n
    iwlP8 state0 5 20
    iwlP8 state0 6 110
    iwlP8 state0 7 44
    iwlP8 state0 8 90
    iwlP32 state0 12 0x81
    iwlP32 state0 24 1
    iwlP32 state0 28 0x44
    iwlP32 state0 32 0x3000
    iwlP32 state0 36 0x820a
    iwlP8 state0 40 1
    iwlP32 state0 44 0x3000
    iwlP32 state0 48 0x400d
    iwlP8 state0 52 1
    if ssidLen > 0 then
        iwlP8 state0 56 ieSsid
        iwlP8 state0 57 ssidLen
        iwlPMemcpy state0 58 ssid ssidLen
    iwlP32 state0 736 6
    iwlP32 state0 740 1
    // probe_req_v1 at 1244, buf at 1260
    let b = kAdd state0.CmdScratch 1260<bytes>
    kWr8 b 0<bytes> 0x40
    let mutable i = 0
    while i < 6 do
        kWr8 b ((4 + i) * 1<bytes>) 0xFF
        kWr8 b ((16 + i) * 1<bytes>) 0xFF
        i <- i + 1
    macPut (kAdd b 10<bytes>) state0.MacLo state0.MacHi
    iwlP16 state0 1246 26
    let r2 = [| 1; 4; 0x82; 0x84; 0x8b; 0x96; 50; 8; 0x0c; 0x12; 0x18; 0x24; 0x30; 0x48; 0x60; 0x6c; 3; 1; 0 |]
    i <- 0
    while i < Array.length r2 do
        kWr8 b ((26 + i) * 1<bytes>) r2.[i]
        i <- i + 1
    iwlP16 state0 1248 26
    iwlP16 state0 1250 (Array.length r2)
    let r5 = [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    let o5 = 26 + Array.length r2
    i <- 0
    while i < Array.length r5 do
        kWr8 b ((o5 + i) * 1<bytes>) r5.[i]
        i <- i + 1
    iwlP16 state0 1252 o5
    iwlP16 state0 1254 (Array.length r5)
    iwlP16 state0 1256 (o5 + Array.length r5)
    state0.Scanning <- 1
    state0.ScanStatus <- 0
    state0.ScanNotifLogs <- 0
    let ok = iwlCmdOk state0 grpLong 0x51 1772
    if ok = 0 then state0.Scanning <- 0
    iwlTag ()
    putS "scan7265 n="
    putd n
    putS " ok="
    putd ok
    putS " rlen="
    putd state0.RespLen
    putS " r0="
    putx32 (if state0.RespLen >= 4 then kRd32 state0.Resp 0<bytes> else -1)
    putS " ch="
    putd state0.FhChains
    putS " rx="
    putd state0.RxPkts
    nl ()
    ok

// One SCAN_REQ_UMAC for the bands in mask (wfCapBand*): 2.4 + 5 GHz active
// where the regulatory domain allows, 6 GHz PSC channels passive (53 <= 67)
let iwlScanStart (state0: IwlState) (bands: int) (ssid: KPtr) (ssidLen: int) =
    if iwl7265 state0 then iwlScanStart7265 state0 bands ssid ssidLen else
    iwlCmdBegin state0
    let fh = iwlFhBoot state0
    state0.ScanUid <- if fh then 0 else (state0.ScanUid + 1) &&& 7
    if fh then
        iwlP32 state0 8 6                                       // out-of-channel priority
        iwlP16 state0 12 (if ssidLen > 0 then 4 else 12)        // PASS_ALL, passive unless directed
        iwlP8 state0 16 20
        iwlP8 state0 17 110
        iwlP8 state0 18 44
        iwlP32 state0 40 6
        iwlP8 state0 466 1                                      // schedule[0].iter_count
    else
        iwlP32 state0 0 state0.ScanUid
        iwlP16 state0 8 2                                       // PASS_ALL
    let sb = if ssidLen > 0 then 1 else 0
    let mutable n = 0
    if fh then
        for i in 0 .. 50 do
            let band = if i < 14 then wfBand2 else wfBand5
            if bands &&& (1 <<< band) <> 0 && state0.FhChannels &&& (1L <<< i) <> 0L then
                let flags = if state0.FhActive &&& (1L <<< i) <> 0L then sb else 0
                iwlScanChan state0 n band (iwlFhChan i) flags
                n <- n + 1
    elif bands &&& wfCapBand2 <> 0 then
        let mutable c = 1
        while c <= 13 do
            iwlScanChan state0 n wfBand2 c sb
            n <- n + 1
            c <- c + 1
    if not fh && bands &&& wfCapBand5 <> 0 then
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
        let o = if fh then 1004 else 1132
        iwlP8 state0 o ieSsid
        iwlP8 state0 (o + 1) ssidLen
        iwlPMemcpy state0 (o + 2) ssid ssidLen
    state0.Scanning <- 1
    state0.ScanStatus <- 0
    let ok = iwlCmdOk state0 grpLong 0x0d (if fh then 1684 else 1940)
    if ok = 0 then state0.Scanning <- 0
    ok

// ---------------------------------------------------------------- TX data queue
let iwlCmdPeer () = 0                  // AP station id
let iwlLinkId = 0
let iwlPhyId = 0

let iwlTxAlloc (state0: IwlState) =
    if state0.TxTfd = kptrNull then
        state0.TxTfd <- iwlDma (iwlTxN * (if iwlFhBoot state0 then 128 else iwlTfdBytes))
        state0.TxBc <- iwlDma (if iwlFhBoot state0 then 32768 else 4096)
        state0.TxHdr <- iwlDma (iwlTxN * 128)
        state0.TxSlotBuf <- iwlDma 4096

// DQA reserves queue 1 for scan probes and 5..8 for management and
// non-QoS traffic. The AP uses queue 5, non-aggregating, FIFO BE.
let private iwlFhQueue (s: IwlState) (id: int) (enable: int) =
    if enable = 1 then iwlW s csrWrptr (id <<< 8)
    iwlCmdBegin s
    iwlP8 s 1 (if id = 1 then 1 else 0)
    iwlP8 s 2 8
    iwlP8 s 3 id
    iwlP8 s 4 enable
    iwlP8 s 6 (if id = 1 then 5 else 1)
    iwlP8 s 7 64
    if iwlCmd s grpLong 0x1d 12 = 1 && s.RespLen >= 4 && kRd8 s.Resp 3<bytes> = id then 1 else 0

// SCD_QUEUE_CONFIG ADD: tid 0 queue for the AP station (sta 0); 1 = ok
let iwlTxQueueAdd (state0: IwlState) =
    iwlTxAlloc state0
    state0.TxPtr <- 0
    state0.TxInFlight <- 0
    if iwlFhBoot state0 then
        kZero state0.TxTfd ((iwlTxN * 128) * 1<bytes>)
        kZero (kAdd state0.TxBc (5 * 640 * 1<bytes>)) 640<bytes>
        if iwlFhQueue state0 5 1 = 0 then 0
        else
            state0.TxQid <- 5
            1
    else
    kZero state0.TxTfd ((iwlTxN * iwlTfdBytes) * 1<bytes>)
    kZero state0.TxBc 4096<bytes>
    iwlCmdBegin state0
    iwlP32 state0 0 0
    iwlP32 state0 4 1
    iwlP8 state0 8 0
    iwlP32 state0 16 5                                         // TFD_QUEUE_CB_SIZE(256)
    iwlDmaPut state0.CmdScratch 20 state0.TxBc
    iwlDmaPut state0.CmdScratch 28 state0.TxTfd
    if iwlCmd state0 grpDataPath 0x17 36 = 0 || state0.RespLen < 2 then 0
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
        if iwlFhBoot state0 then kZero state0.TxHdr (iwlTxN * 128 * 1<bytes>)
        state0.TxQid <- 0
        state0.TxPtr <- 0
        state0.TxInFlight <- 0
        state0.TxQuarantined <- false

let iwlTxQueueRemove (state0: IwlState) =
    if state0.TxQid > 0 then
        let ok =
            if iwlFhBoot state0 then iwlFhQueue state0 state0.TxQid 0
            else
                iwlCmdBegin state0
                iwlP32 state0 0 1
                iwlP32 state0 4 1
                iwlCmdOk state0 grpDataPath 0x17 36
        if ok = 0 then
            state0.TxQuarantined <- true
        else iwlTxRetire state0

let private iwlFhTx (s: IwlState) (a: KPtr) (hdr: KPtr) (iv: int) =
    let mgmt = kRd8 hdr 0<bytes> &&& 12 = 0
    let ant = if s.FhChains &&& 1 = 1 then 0x4000 else 0x8000
    kWr16 a 6<bytes> (((24 + iv) / 2) <<< 8)                   // MAC header + IV in words
    kWr32 a 8<bytes> 8                                          // ACK, fixed PLCP
    kWr32 a 16<bytes> (ant ||| (if s.Band = wfBand2 then 0x20a else 0x0d))
    kWr32 a 44<bytes> -1                                        // infinite lifetime
    let scratch = dmaOfKva (kAdd a 12<bytes>)
    kWr32 a 48<bytes> (dmaLo32 scratch)
    kWr8 a 52<bytes> (dmaHi32 scratch)
    kWr8 a 53<bytes> 60
    kWr8 a 54<bytes> 15
    if mgmt then
        kWr8 a 55<bytes> 8
        kWr16 a 56<bytes> (if kRd8 hdr 0<bytes> = 0 then 3 else 2)
    if iv > 0 then
        // Gen1 TX_CMD embeds the CCMP key; the host supplies the packet
        // number and IV as the first payload TB. Firmware appends the MIC.
        s.FhPn <- s.FhPn + 1L
        kWr8 a 21<bytes> 2
        kCopy (kAdd a 24<bytes>) (kAdd s.CmdScratch 4080<bytes>) 16<bytes>
        kWr16 a 88<bytes> (int s.FhPn)
        kWr8 a 91<bytes> 0x20
        kWr32 a 92<bytes> (int (s.FhPn >>> 16))

// Queue one frame.  hdr (24 B) is copied into the slot's header area; the
// body is (snap? 8-byte LLC/SNAP for ethertype et) + [bodyAddr, bodyLen) of
// buf h (released on TX status).  rate: 0 = firmware rate scaling.
let iwlTxQueue (state0: IwlState) (hdr: KPtr) (snapEt: int) (bodyAddr: KPtr) (bodyLen: int) (h: int) (cookie: int) (rate: int) =
    let fh = iwlFhBoot state0
    let iv = if fh && kRd8 hdr 1<bytes> &&& 0x40 <> 0 then 8 else 0
    let slot = state0.TxPtr &&& (iwlTxN - 1)
    let slotBusy = not (kIsNull state0.TxSlotBuf) && kRd64 state0.TxSlotBuf ((slot * 8) * 1<bytes>) <> 0L
    if state0.TxQid = 0 || state0.TxQuarantined || state0.TxInFlight >= iwlTxN - 8 || slotBusy ||
       bodyLen < 0 || bodyLen > 4096 ||
       (fh && (bodyLen > 4095 || dmaHi32 (dmaOfKva bodyAddr) >= 16 || (iv > 0 && state0.FhPn >= 0xFFFFFFFFFFFFL))) then
        if h > 0 then bufRelease h
        0
    else
        let a = kAdd state0.TxHdr ((slot * 128) * 1<bytes>)
        kZero a 128<bytes>
        let snapLen = if snapEt <> 0 then 8 else 0
        let qos = snapEt <> 0 && state0.He <> 0
        let flen = (if qos then 26 else 24) + iv + snapLen + bodyLen
        kWr8 a 0<bytes> 0x1c
        kWr8 a 1<bytes> 0
        kWr16 a 2<bytes> ((state0.TxQid <<< 8) ||| slot)
        let cc = iwlCc state0
        let header = if fh then 60 elif cc then 24 else 32       // TX_CMD v6/v9/v10
        kWr16 a 4<bytes> flen
        if fh then iwlFhTx state0 a hdr iv
        else
            let flags = if rate <> 0 then 1 else 0
            if cc then kWr32 a 8<bytes> flags else kWr16 a 6<bytes> flags
            kWr32 a 20<bytes> rate
            if qos then
                // offload_assist: 13 header words, two DMA-only pad bytes.
                kWr16 a (if cc then 6<bytes> else 8<bytes>) 0x2d00
        kCopy (kAdd a (header * 1<bytes>)) hdr 24<bytes>
        if qos then
            // TID 0 (best effort) and padding are already zero.
            kWr8 a (header * 1<bytes>) 0x88
            kWr16 a ((header + 22) * 1<bytes>) (state0.QosSeq <<< 4)
            state0.QosSeq <- (state0.QosSeq + 1) &&& 0xfff
        else
            kWr16 a ((header + 22) * 1<bytes>) ((state0.TxSeqCtl &&& 0xFFF) <<< 4)
            state0.TxSeqCtl <- state0.TxSeqCtl + 1
        if snapEt <> 0 then
            kWr8 a 96<bytes> 0xAA
            kWr8 a 97<bytes> 0xAA
            kWr8 a 98<bytes> 3
            wr16be (kAdd a 102<bytes>) snapEt
        let tfd = kAdd state0.TxTfd ((slot * (if fh then 128 else iwlTfdBytes)) * 1<bytes>)
        let k = if snapLen + iv > 0 then 3 else 2
        let n = k + (if bodyLen > 0 then 1 else 0)
        if fh then
            kWr8 tfd 3<bytes> n
            iwlFhTb tfd 0 a 20
            iwlFhTb tfd 1 (kAdd a 20<bytes>) (header + 4)
            if k = 3 then iwlFhTb tfd 2 (kAdd a ((96 - iv) * 1<bytes>)) (snapLen + iv)
            if bodyLen > 0 then iwlFhTb tfd k bodyAddr bodyLen
            // Byte count in dwords includes delimiter, CRC and CCMP MIC.
            let bc = (flen + 8 + iv + 3) / 4
            let o = (state0.TxQid * 640 + slot * 2) * 1<bytes>
            kWr16 state0.TxBc o bc
            if slot < 64 then kWr16 state0.TxBc (o + 512<bytes>) bc
        else
            iwlTfdSet tfd n
            iwlTfdTb tfd 0 a 20
            iwlTfdTb tfd 1 (kAdd a 20<bytes>) (header + (if qos then 8 else 4))
            if k = 3 then iwlTfdTb tfd 2 (kAdd a 96<bytes>) 8
            if bodyLen > 0 then iwlTfdTb tfd k bodyAddr bodyLen
            kWr16 state0.TxBc ((slot * 2) * 1<bytes>) (if cc then (flen + 3) / 4 else flen)
        kWr64 state0.TxSlotBuf ((slot * 8) * 1<bytes>) (int64 h)
        kWr64 state0.TxSlotBuf ((2048 + slot * 8) * 1<bytes>) (int64 cookie)
        dmaWmb ()
        state0.TxInFlight <- state0.TxInFlight + 1
        state0.TxPtr <- (state0.TxPtr + 1) &&& (if fh || cc then 255 else 0xFFFF)
        iwlW state0 csrWrptr (state0.TxPtr ||| (state0.TxQid <<< (if fh then 8 else 16)))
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
// API 36 uses a MAC context (common + STA union), not MLO link commands.
let private iwlFhMac (s: IwlState) (action: int) (assoc: int) (aid: int) =
    iwlCmdBegin s
    iwlP32 s 4 action
    iwlP32 s 8 5
    iwlPMac s 16 s.MacLo s.MacHi
    if action = 1 then iwlPMac s 24 -1 0xffff
    else iwlPMac s 24 s.BssidLo s.BssidHi
    if s.Band = wfBand2 then iwlP32 s 32 15 else iwlP32 s 48 1
    iwlP32 s 36 0x15
    iwlP32 s 52 (if assoc = 1 then 4 else 0x44)
    for i in 0 .. 3 do
        let o = 60 + 8 * i
        iwlP16 s o 15
        iwlP16 s (o + 2) 1023
        iwlP8 s (o + 4) 3
        iwlP8 s (o + 5) (1 <<< i)
    if assoc = 1 then
        let dt = s.FhBi * s.FhDtim
        iwlP32 s 100 1
        iwlP32 s 104 (s.FhGp2 + dt * 1024)
        kWr64 s.CmdScratch 108<bytes> (s.FhTsf + int64 dt * 1024L)
        iwlP32 s 116 s.FhBi
        iwlP32 s 124 dt
        iwlP32 s 132 10
        iwlP32 s 136 aid
        iwlP32 s 140 s.FhGp2
    iwlCmdOk s grpLong 0x28 148

let private iwlFhBind (s: IwlState) (action: int) =
    iwlCmdBegin s
    iwlP32 s 4 action
    if action = 3 then iwlP32 s 8 -1
    iwlP32 s 12 -1
    iwlP32 s 16 -1
    iwlCmdOk s grpLong 0x2b 24

let private iwlFhQuota (s: IwlState) (active: int) =
    iwlCmdBegin s
    let stride = if iwl7265 s then 12 else 16
    if active = 1 then iwlP32 s 4 128 else iwlP32 s 0 -1
    for i in 1 .. 3 do iwlP32 s (stride * i) -1
    iwlCmdOk s grpLong 0x2c (if iwl7265 s then 48 else 64)

let private iwlFhStaStatus (s: IwlState) (cmd: int) (size: int) =
    if iwlCmd s grpLong cmd size = 1 && s.RespLen >= 4 && kRd8 s.Resp 0<bytes> = 1 then 1 else 0

let private iwlFhSta (s: IwlState) (aux: bool) (modify: int) (aid: int) =
    iwlCmdBegin s
    iwlP8 s 0 modify
    iwlP16 s 2 0xffff
    if aux then
        if iwl7265 s then iwlP32 s 4 4
        iwlP8 s 16 1
        if not (iwl7265 s) then iwlP8 s 35 4
        iwlP32 s 40 2
    else
        iwlPMac s 8 s.BssidLo s.BssidHi
        if modify = 1 then iwlP8 s 17 0x80
        iwlP32 s 20 (if aid <> 0 then 0xc000 else 0)
        iwlP32 s 24 0xc000
        iwlP16 s 36 aid
        if s.TxQid <> 0 then iwlP32 s 40 (1 <<< s.TxQid)
    iwlFhStaStatus s 0x18 (if iwl7265 s then 44 else 48)

let private iwlFhSession (s: IwlState) (action: int) (tu: int) =
    iwlCmdBegin s
    iwlP32 s 4 action
    if action = 1 then
        iwlP32 s 16 100
        iwlP32 s 24 1
        iwlP32 s 28 tu
        iwlP8 s 32 1
        iwlP16 s 34 0x803
    else iwlP32 s 8 s.FhEvent
    if action = 3 && s.FhEvent = 0 then 1
    elif iwlCmd s grpLong 0x29 36 = 0 || s.RespLen < 16 || kRd32 s.Resp 0<bytes> = 0 then 0
    else
        if action = 3 then s.FhEvent <- 0
        1

let iwlPhyCtx (state0: IwlState) (action: int) =
    iwlCmdBegin state0
    iwlP32 state0 0 iwlPhyId
    iwlP32 state0 4 action
    if iwlFhBoot state0 then
        iwlP8 state0 16 (iwlPhyBand state0.Band)
        iwlP8 state0 17 state0.Chan
        iwlP32 state0 20 state0.FhChains
        iwlP32 state0 24 ((state0.FhChains <<< 1) ||| (1 <<< 10) ||| (1 <<< 12))
        iwlCmdOk state0 grpLong 0x08 36
    else
    iwlP32 state0 8 state0.Chan
    iwlP8 state0 12 (iwlPhyBand state0.Band)
    iwlP8 state0 13 0                                           // 20 MHz
    iwlP8 state0 14 0
    iwlP32 state0 16 0                                          // lmac 0
    iwlP32 state0 20 ((1 <<< 1) ||| (1 <<< 10) ||| (1 <<< 12))  // rxchain_info: A valid, 1 / 1 MIMO
    iwlCmdOk state0 grpLong 0x08 32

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
    iwlP32 state0 140 (bi * dtim)                               // interval in TU
    iwlPMac state0 168 state0.BssidLo state0.BssidHi
    iwlCmdOk state0 grpMacConf 0x09 208

let iwlStaCfg (state0: IwlState) (aid: int) (mfp: int) =
    if iwlFhBoot state0 then
        state0.FhMfp <- mfp
        iwlFhSta state0 false state0.LinkUp aid
    else
    iwlCmdBegin state0
    iwlP32 state0 0 (iwlCmdPeer ())
    iwlP32 state0 4 iwlLinkId
    iwlPMac state0 8 state0.BssidLo state0.BssidHi
    iwlPMac state0 16 state0.BssidLo state0.BssidHi
    iwlP32 state0 24 0                                          // STATION_TYPE_PEER
    iwlP32 state0 28 aid
    iwlP32 state0 36 mfp
    iwlP32 state0 48 1                                          // ack_enabled, not trig_rnd_alloc
    iwlCmdOk state0 grpMacConf 0x0a 104

let iwlMacCfg (state0: IwlState) (assoc: int) (aid: int) =
    if iwlFhBoot state0 then iwlFhMac state0 2 assoc aid else
    iwlCmdBegin state0
    iwlP32 state0 0 0
    iwlP32 state0 4 2
    iwlP32 state0 8 5
    iwlPMac state0 12 state0.MacLo state0.MacHi
    iwlP32 state0 20 (if assoc = 1 then 4 else 4 ||| 8 ||| 16)
    if assoc = 1 && state0.He <> 0 then iwlP16 state0 24 1       // he_support
    iwlP8 state0 36 assoc
    iwlP16 state0 40 aid
    iwlCmdOk state0 grpMacConf 0x08 52

let iwlSessionProt (state0: IwlState) (action: int) (tu: int) =
    if iwlFhBoot state0 then iwlFhSession state0 action tu else
    iwlCmdBegin state0
    iwlP32 state0 0 iwlLinkId
    iwlP32 state0 4 action
    iwlP32 state0 8 0                                           // SESSION_PROTECT_CONF_ASSOC
    iwlP32 state0 12 tu
    iwlP32 state0 16 1
    iwlCmdOk state0 grpMacConf 0x05 24

// iwl_mvm_power_build_cmd: client PM v1/v2, no DTIM skipping or U-APSD.
let private iwlMacPower (state0: IwlState) (enabled: int) =
    iwlCmdBegin state0
    iwlP16 state0 4 (if enabled = 1 then 3 else 1)
    iwlP16 state0 6 state0.KeepAlive
    if enabled = 1 then
        iwlP32 state0 8 100000
        iwlP32 state0 12 100000
    iwlCmdOk state0 grpLong 0xa9 40

let iwlLeaveNow (state0: IwlState) (keepLink: int) =
    if state0.LinkUp = 1 then
        state0.Port <- 0
        state0.Ptk <- 0
        if state0.Assoc = 1 && state0.PowerSave = 1 then iwlMacPower state0 0 |> ignore
        if not state0.TxQuarantined then iwlTxQueueRemove state0
        iwlSessionProt state0 3 0 |> ignore
        iwlCmdBegin state0
        iwlP32 state0 0 (iwlCmdPeer ())
        if iwlFhBoot state0 then
            state0.FhKeyMask <- 0
            kZero (kAdd state0.CmdScratch 4080<bytes>) 16<bytes>
            iwlCmd state0 grpLong 0x19 4 |> ignore
            iwlMacCfg state0 0 0 |> ignore
            iwlFhQuota state0 0 |> ignore
            iwlFhBind state0 3 |> ignore
        else
            iwlCmd state0 grpMacConf 0x0c 4 |> ignore
            iwlMacCfg state0 0 0 |> ignore
            iwlLinkCfg state0 2 0 0 0 |> ignore
            iwlLinkCfg state0 3 0 0 0 |> ignore
        iwlPhyCtx state0 3 |> ignore
        state0.LinkUp <- 0
        state0.Assoc <- 0
        state0.He <- 0
    if state0.NdEvt <> 0 && keepLink = 0 then wfLinkChange state0.Notices 0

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
        state0.QosSeq <- 0
        let mutable ok = iwlPhyCtx state0 1
        let phyAdded = ok = 1
        let mutable linkAdded = false
        let mutable staAdded = false
        if iwlFhBoot state0 then
            state0.FhBi <- if bi > 0 then bi else 100
            state0.FhDtim <- if dtim > 0 then dtim else 1
            if ok = 1 then
                ok <- iwlFhBind state0 1
                if ok = 1 then
                    ok <- iwlMacCfg state0 0 0
                    if ok = 1 then ok <- iwlStaCfg state0 0 mfp
                    if ok = 1 then
                        // Allocate the AP first, then grant it the data FIFO.
                        state0.LinkUp <- 1
                        ok <- iwlTxQueueAdd state0
                        if ok = 1 then ok <- iwlStaCfg state0 0 mfp
                    else iwlFhBind state0 3 |> ignore
                if state0.LinkUp = 0 then iwlPhyCtx state0 3 |> ignore
        else
            if ok = 1 then
                ok <- iwlLinkCfg state0 1 0 bi dtim
                linkAdded <- ok = 1
            if ok = 1 then ok <- iwlLinkCfg state0 2 1 bi dtim
            if ok = 1 then
                ok <- iwlStaCfg state0 0 mfp
                staAdded <- ok = 1
            if ok = 1 then ok <- iwlTxQueueAdd state0
        state0.SessionStarted <- 0
        if ok = 1 then
            state0.LinkUp <- 1
            ok <- iwlSessionProt state0 1 900
        if ok = 1 then ok <- iwlWaitUntil state0 200 (fun () -> state0.SessionStarted = 1)
        if ok = 1 then
            state0.TxRecoveryAttempts <- 0
            0
        else
            if state0.LinkUp = 1 then iwlLeaveNow state0 0
            else
                if state0.TxQid > 0 then iwlTxQueueRemove state0
                if staAdded then
                    iwlCmdBegin state0
                    iwlP32 state0 0 (iwlCmdPeer ())
                    iwlCmd state0 grpMacConf 0x0c 4 |> ignore
                if linkAdded then
                    iwlLinkCfg state0 2 0 0 0 |> ignore
                    iwlLinkCfg state0 3 0 0 0 |> ignore
                if phyAdded then iwlPhyCtx state0 3 |> ignore
            1

// Apply HE operation only after the AP confirms it. LINK_CONFIG v2 modify
// does not retune the active PHY. The station uses SU only (no UL MU).
let private iwlHeConfig (s: IwlState) (edca: KPtr) =
    let color = (s.He >>> 8) &&& 0xff
    iwlCmdBegin s
    iwlP32 s 0 2
    iwlP32 s 4 iwlLinkId
    iwlP32 s 12 iwlPhyId
    iwlP32 s 24 0x68                         // QOS_PARAMS | HE_PARAMS | BSS_COLOR_DISABLE
    iwlP32 s 56 3                            // UPDATE_EDCA | TGN
    for i in 0 .. 3 do
        let ac = kAdd edca (i * 4 * 1<bytes>)
        let aifs = kRd8 ac 0<bytes>
        let aci = (aifs >>> 5) &&& 3
        let index = if aci < 2 then 1 - aci else aci  // Intel order BK, BE, VI, VO
        let cw = kRd8 ac 1<bytes>
        let o = 60 + 8 * index
        iwlP16 s o ((1 <<< (cw &&& 15)) - 1)
        iwlP16 s (o + 2) ((1 <<< (cw >>> 4)) - 1)
        iwlP8 s (o + 4) (aifs &&& 15)
        iwlP8 s (o + 5) (1 <<< (index + 1))           // Gen2 EDCA FIFOs 1-4
        iwlP16 s (o + 6) (kRd16 ac 2<bytes> * 32)
    iwlP8 s 100 ((s.He >>> 16) &&& 7)
    iwlP16 s 146 ((s.He >>> 20) &&& 0x3ff)
    iwlP32 s 148 (if color &&& 0x80 <> 0 || color &&& 63 = 0 then 1 else 0)
    iwlP32 s 152 1
    iwlP8 s 165 (color &&& 63)
    iwlP8 s 167 1
    if iwlCmdOk s grpMacConf 0x09 208 = 0 then 0
    else
        // TLC_MNG_CONFIG v3/v4 have the same 28-byte layout through the
        // first MCS map. No A-MSDU, second stream or wider channel maps.
        let mcs = s.He &&& 15
        iwlCmdBegin s
        iwlP8 s 0 (iwlCmdPeer ())
        iwlP8 s 5 3
        iwlP8 s 6 1
        if s.He &&& 0x20 <> 0 then iwlP16 s 8 2
        iwlP16 s 10 (if s.Band = wfBand2 then 0xfff else 0xff0)
        iwlP16 s 12 ((1 <<< (mcs + 1)) - 1)
        let ok = iwlCmd s grpDataPath 0x0f 28
        if ok = 1 && (s.RespLen = 0 || (s.RespLen >= 4 && kRd32 s.Resp 0<bytes> = 0)) then
            iwlTag ()
            putS "HE 20 MHz 1SS MCS 0-"; putd mcs; nl ()
            1
        else 0

let iwlSetAssoc (state0: IwlState) (assoc: int) (aid: int) (mfp: int) (he: int) (edca: KPtr) =
    state0.He <- if assoc = 1 && state0.HeCapable then he else 0
    if assoc = 0 then
        state0.Port <- 0
        iwlMacPower state0 0 |> ignore
        if iwlFhBoot state0 then iwlFhQuota state0 0 |> ignore
    let mutable ok = iwlMacCfg state0 assoc aid
    if ok = 1 then ok <- iwlStaCfg state0 aid mfp
    if ok = 1 && assoc = 1 then
        if iwlFhBoot state0 then ok <- iwlFhQuota state0 1
        elif state0.He <> 0 then ok <- iwlHeConfig state0 edca
        if ok = 1 then ok <- iwlMacPower state0 0
        if ok = 1 then iwlSessionProt state0 3 0 |> ignore
    if ok = 1 then state0.Assoc <- assoc
    else
        state0.He <- 0
        if assoc = 0 then state0.Assoc <- 0
    if ok = 1 then 0 else 1

// ADD_STA_KEY v1 stores the RX PN with a two-byte hole, unlike SEC_KEY.
// Group management integrity is handled by wlan, not a data key slot.
let private iwlFhKey (s: IwlState) (cipher: int) (idx: int) (flags: int) (key: KPtr) (rsc: int64) =
    let group = flags &&& wfKeyGroup <> 0
    let remove = flags &&& wfKeyDel <> 0
    if cipher <> wfCipherCcmp || idx < 0 || idx > 3 || (not group && idx <> 0) then 22
    else
        iwlCmdBegin s
        let keySlot = if group then idx + 1 else 0
        iwlP8 s 1 keySlot
        let kind = (if remove then 0x808 else 10) ||| (idx <<< 8)
        iwlP16 s 2 (kind ||| (if group then 0x4000 else 0) ||| (if s.FhMfp > 0 then 0x8000 else 0))
        if not remove then
            iwlPMemcpy s 4 key 16
            for i in 0 .. 5 do
                iwlP8 s (if i < 2 then 36 + i else 38 + i) (int (rsc >>> (8 * (5 - i))) &&& 255)
        let slot = s.CmdPtr &&& (iwlCmdN - 1)
        let ok = iwlFhStaStatus s 0x17 64
        kZero s.CmdScratch 64<bytes>
        kZero (kAdd s.CmdBufs ((slot * 4096 + 8) * 1<bytes>)) 64<bytes>
        if ok = 0 then 5
        else
            if remove then s.FhKeyMask <- s.FhKeyMask &&& ~~~(1 <<< keySlot)
            else
                for tid in 0 .. 16 do kWr64 s.CmdScratch (iwlFhRxCounter keySlot tid) rsc
                s.FhKeyMask <- s.FhKeyMask ||| (1 <<< keySlot)
            if not group then
                let p = kAdd s.CmdScratch 4080<bytes>
                if remove then kZero p 16<bytes> else kCopy p key 16<bytes>
                s.FhPn <- 0L
                s.Ptk <- if remove then 0 else 1
            0

// SEC_KEY add / remove; 0 = ok
let iwlSecKey (state0: IwlState) (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) (rsc: int64) =
    if iwlFhBoot state0 then iwlFhKey state0 cipher idx flags key rsc else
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
    let slot = state0.CmdPtr &&& (iwlCmdN - 1)
    let ok = iwlCmdOk state0 grpDataPath 0x18 80
    kZero state0.CmdScratch 80<bytes>
    kZero (kAdd state0.CmdBufs ((slot * 4096 + 8) * 1<bytes>)) 80<bytes>
    if flags &&& wfKeyPairwise <> 0 && ok = 1 then
        state0.Ptk <- if flags &&& wfKeyDel <> 0 then 0 else 1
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
        | 0x095A -> mac = 0x21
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

// ---------------------------------------------------------------- AC 8260/8265 split firmware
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
        let deadline = deadlineInMs 1000L<ms>
        let irq = WaitIrq s.Ports.Radio.Irq
        let mask = intFhTx ||| intHwErr ||| intSwErr
        let mutable st = iwlR s csrInt &&& mask
        let mutable delivered = false
        while st = 0 && not (deadlinePassed deadline) do
            delivered <- syncUntil irq deadline = 1
            st <- iwlR s csrInt &&& mask
            if delivered && st = 0 then
                iwlIrqDelivered s
                delivered <- false
        ok <- st = intFhTx
        iwlW s csrFhIntStatus 3
        iwlW s csrInt st
        if delivered then iwlIrqDelivered s
        if ext then iwlPrphWriteHeld s 0x1FF8 window
        pos <- pos + n
    ok

let private iwlFhUpload (s: IwlState) =
    let bounce = s.FhBounce
    let c7265 = iwl7265 s
    iwlW s csrInt -1
    iwlW s csrFhIntStatus -1
    iwlW s csrIntMask (intFhTx ||| intHwErr ||| intSwErr)
    iwlPrphWriteHeld s 0x300C (if c7265 then 0x00400000 else 0x01000000)
    if c7265 then
        let mutable i = 0
        let mutable ok = true
        while ok && i < s.SecCount && iwlSecLen s i >= 0 do
            ok <- iwlFhSection s bounce i
            i <- i + 1
        if ok && i < s.SecCount && iwlSecLen s i < 0 then
            iwlPrphWriteHeld s 0x3C3C 0x00400000
            iwlPrphWriteHeld s 0x3C40 0x00440000
            iwlW s csrIntMask fhIntMask
            iwlW s csrReset 0
            true
        else false
    else
        let mutable mask = 0
        let mutable cpu = 0
        let mutable i = 0
        let mutable ok = true
        while ok && i < s.SecCount && cpu < 2 do
            if iwlSecLen s i < 0 then
                cpu <- cpu + 1
                mask <- if cpu = 1 then 0xFFFF else -1
                if cpu = 2 then iwlW s csrIntMask fhIntMask
            else
                ok <- iwlFhSection s bounce i
                mask <- (mask <<< 1) ||| 1
            if ok then iwlW s 0x1AF0 mask
            i <- i + 1
        ok && cpu = 2

// Start the SCD command FIFO after each ALIVE. Data queues use DQA
// commands, not the scheduler MMIO programming of the command queue.
let private iwlFhScheduler (s: IwlState) =
    let scd = iwlPrphReadHeld s 0x2C00
    iwlW s 0x410 (scd + 0x600)
    // Clear through the last full translation dword (31 queues, 2 bytes each).
    for i in 0 .. 134 do iwlW s 0x418 0
    iwlPrphWriteHeld s 0x2C08 (int (dmaRaw (dmaOfKva s.TxBc) >>> 10))
    // Queue status and FIFO activation do not enable scheduler fetches.
    // Keep SCD_EN_CTRL off until q0's pointers and context are committed.
    iwlPrphWriteHeld s 0x2E54 0
    iwlPrphWriteHeld s 0x2D0C 0x80000
    iwlPrphWriteHeld s 0x2E48 (iwlPrphReadHeld s 0x2E48 &&& ~~~1)
    iwlW s csrWrptr 0
    iwlPrphWriteHeld s 0x2C68 0
    iwlW s 0x410 (scd + 0x600)
    iwlW s 0x418 0
    iwlW s 0x418 0x00400040
    iwlPrphWriteHeld s 0x2D0C 0x017F001F
    iwlPrphWriteHeld s 0x2E54 1
    iwlPrphWriteHeld s 0x2C10 0xFF
    for i in 0 .. 7 do iwlW s (0x1D00 + 32 * i) ((1 <<< 31) ||| 8)
    iwlSetBit s 0x1E98 2
    if iwl7265 s then
        // Restore L1-Active after the FH DMA channels are running.
        iwlPrphWriteHeld s 0x3010 (iwlPrphReadHeld s 0x3010 &&& ~~~0x800)

let private iwlFhNvmRead (s: IwlState) (section: int) (length: int) =
    iwlCmdBegin s
    iwlP16 s 2 section
    iwlP16 s 6 length
    let p = s.Resp
    let replied = iwlCmd s grpLong 0x88 8 = 1
    if not replied || s.RespLen < 8 + length || kRd16 p 0<bytes> <> 0 ||
       kRd16 p 2<bytes> <> length || kRd16 p 4<bytes> <> section || kRd16 p 6<bytes> <> 0 then
        logEvent 4 503
        iwlTag (); putS "NVM read failed section="; putd section; putS " requested="; putd length
        if not replied then putS " no response"
        else
            putS " payload="; putd s.RespLen
            if s.RespLen >= 8 then
                putS " received="; putd (kRd16 p 2<bytes>); putS " status="; putd (kRd16 p 6<bytes>)
                putS " section="; putd (kRd16 p 4<bytes>); putS " offset="; putd (kRd16 p 0<bytes>)
        nl ()
        kptrNull
    else kAdd p 8<bytes>

let private iwlFhNvm (s: IwlState) =
    let c7265 = iwl7265 s
    if c7265 then
        let hw = iwlFhNvmRead s 0 48
        if hw = kptrNull then false
        else
            // 7000-family HW_ADDR at word 0x15 (byte 0x2a), byte-swapped per 16-bit word
            // Copy before the next iwlFhNvmRead reuses s.Resp.
            s.MacLo <- kRd8 hw 0x2b<bytes> ||| (kRd8 hw 0x2a<bytes> <<< 8) ||| (kRd8 hw 0x2d<bytes> <<< 16) ||| (kRd8 hw 0x2c<bytes> <<< 24)
            s.MacHi <- kRd8 hw 0x2f<bytes> ||| (kRd8 hw 0x2e<bytes> <<< 8)
            // Regular 7265D NVM: SKU plus 39 channel words at byte 64.
            // Section 3 is for SDP/extended layouts, not this device.
            let sw = iwlFhNvmRead s 1 142
            if sw = kptrNull || kRd16 sw 0<bytes> < 0xC11 then false
            else
                let bands = kRd16 sw 4<bytes> &&& 3
                // Legacy RADIO_CFG is not an antenna bitmap. Use the
                // firmware's TX/RX masks, as on other non-extended NVM.
                s.FhChains <- (s.PhySku >>> 16) &&& (s.PhySku >>> 20) &&& 0xf
                s.FhChannels <- 0L
                s.FhActive <- 0L
                for i in 0 .. 38 do
                    let flags = kRd16 sw ((64 + 2 * i) * 1<bytes>)
                    let band = if i < 14 then wfCapBand2 else wfCapBand5
                    if bands &&& band <> 0 && flags &&& 1 <> 0 then
                        // Normalize to the common FH bitmap: 68..96 are absent.
                        let bit = 1L <<< (if i < 22 then i else i + 8)
                        s.FhChannels <- s.FhChannels ||| bit
                        if flags &&& 0x18 = 8 then s.FhActive <- s.FhActive ||| bit
                if s.FhChannels = 0L || s.FhChains = 0 then false
                elif s.MacLo &&& 1 <> 0 || (s.MacLo = 0 && s.MacHi = 0) ||
                   ((int64 s.MacLo &&& 0xFFFFFFFFL) = 0xFFAACC02L && s.MacHi = 0x00EE) then
                    iwlDecodeMac s (iwlPrphReadHeld s 0x3080) (iwlPrphReadHeld s 0x3084)
                else true
    else
    let sw = iwlFhNvmRead s 1 10
    if sw = kptrNull || kRd32 sw 0<bytes> < 0xA1D then false
    else
        let phy = iwlFhNvmRead s 12 8
        if phy = kptrNull || kRd32 phy 4<bytes> &&& 3 = 0 then false
        else
            let radio = kRd32 phy 0<bytes>
            let bands = kRd32 phy 4<bytes>
            let rx = (radio >>> 28) &&& 3
            let tx = (radio >>> 24) &&& 3
            s.FhChains <- (if rx = 0 then 3 else rx) &&& (if tx = 0 then 3 else tx) &&&
                          (s.PhySku >>> 16) &&& (s.PhySku >>> 20)
            let reg = iwlFhNvmRead s 3 102
            s.FhChannels <- 0L
            s.FhActive <- 0L
            if reg <> kptrNull then
                for i in 0 .. 50 do
                    let flags = kRd16 reg ((2 * i) * 1<bytes>)
                    let band = if i < 14 then wfCapBand2 else wfCapBand5
                    if bands &&& band <> 0 && flags &&& 0x101 = 0x101 then
                        s.FhChannels <- s.FhChannels ||| (1L <<< i)
                        if flags &&& 0x18 = 8 then s.FhActive <- s.FhActive ||| (1L <<< i)
            let addr = iwlFhNvmRead s 11 8
            s.MacLo <- 0
            s.MacHi <- 0
            if addr <> kptrNull then
                s.MacLo <- kRd32 addr 2<bytes>
                s.MacHi <- kRd16 addr 6<bytes>
            if s.FhChannels = 0L || s.FhChains = 0 then false
            elif s.MacLo &&& 1 <> 0 || (s.MacLo = 0 && s.MacHi = 0) ||
               ((int64 s.MacLo &&& 0xFFFFFFFFL) = 0xFFAACC02L && s.MacHi = 0x00EE) then
                iwlDecodeMac s (iwlPrphReadHeld s 0x3080) (iwlPrphReadHeld s 0x3084)
            else true

let private iwlFhAlloc (s: IwlState) =
    iwlRxAlloc s
    iwlCmdAlloc s
    iwlTxAlloc s
    s.FhKeepWarm <- iwlDma 4096
    s.FhBounce <- iwlDma 131072
    s.FhDb <- iwlDma 65536
    s.FhAux <- iwlDma (iwlTxN * 128)
    let low p = dmaHi32 (dmaOfKva p) < 16
    let mutable ok = low s.RxFree && low s.RxStts && low s.CmdTfd && low s.CmdBufs &&
                     low s.TxTfd && low s.TxBc && low s.TxHdr && low s.FhKeepWarm && low s.FhBounce && low s.FhAux
    for i in 1 .. iwlRxN do
        if not (low (iwlRbAddr s i)) then ok <- false
    ok

let private iwlFhStart (s: IwlState) =
    s.CmdPtr <- 0
    s.RespSeq <- -1
    s.RespLen <- 0
    s.Alive <- 0
    s.InitDone <- 0
    s.FhPhyChan <- 0
    s.FhEvent <- 0
    if iwl7265 s then
        // APMG loses its clock request on reset, including INIT -> RT.
        iwlPrphWriteHeld s 0x3004 0x200
        delayUs 20
        iwlPrphWriteHeld s 0x3010 (iwlPrphReadHeld s 0x3010 ||| 0x800)
        iwlPrphWriteHeld s 0x301c 0x10000000
    mmioWr8 s.Ports.Radio.Bar 4 0x40
    iwlRxRestock s
    iwlW s csrUcodeGp1Clr 6
    iwlW s 0x1C00 0
    iwlW s 0x1BC8 0
    iwlW s 0x1BC4 (int (dmaRaw (dmaOfKva s.RxFree) >>> 8))
    iwlW s 0x1BC0 (int (dmaRaw (dmaOfKva s.RxStts) >>> 4))
    iwlW s 0x1C00 ((1 <<< 31) ||| (iwlRxLog <<< 20) ||| 0x1114)
    iwlRxKick s
    iwlPrphWriteHeld s 0x2C10 0
    iwlW s 0x197C (int (dmaRaw (dmaOfKva s.FhKeepWarm) >>> 4))
    iwlW s 0x19D0 (int (dmaRaw (dmaOfKva s.CmdTfd) >>> 8))
    iwlW s 0x19D4 (int (dmaRaw (dmaOfKva s.FhAux) >>> 8))
    iwlW s 0x19E4 (int (dmaRaw (dmaOfKva s.TxTfd) >>> 8))
    iwlPrphWriteHeld s 0x2DA8 0x40001
    iwlSetBit s csrMacShadowCtrl ((0x800 <<< 20) ||| 0xFFFFF)
    if not (iwlFhUpload s) then
        iwlFail s "FH firmware DMA failed"
        false
    elif iwlWaitUntil s 2000 (fun () -> s.Alive <> 0) = 0 || s.Alive <> 1 then
        iwlFail s (if s.FhRuntime then "runtime ALIVE failed" else "INIT ALIVE failed")
        false
    else
        iwlTag ()
        putS (if s.FhRuntime then "ALIVE split RT v3\n" else "ALIVE split INIT v3\n")
        iwlFhScheduler s
        true

// CSS occupies one page; virtual firmware data is mapped in groups of
// eight pages. The last group may be short, but is still backed by 32 KiB.
let private iwlFhPaging (s: IwlState) =
    if iwl7265 s then true else
    let css = s.SecCount - 2
    let len = iwlSecLen s (css + 1)
    let groups = (len + 32767) / 32768
    if s.FhPages = kptrNull then
        s.FhPages <- iwlDma (4096 + groups * 32768)
        kCopy s.FhPages (iwlSecAddr s css) (iwlSecLen s css * 1<bytes>)
        kCopy (kAdd s.FhPages 4096<bytes>) (iwlSecAddr s (css + 1)) (len * 1<bytes>)
    iwlCmdBegin s
    iwlP32 s 0 (0x300 ||| (len / 4096 - 8 * (groups - 1)))
    iwlP32 s 4 15
    iwlP32 s 8 groups
    for i in 0 .. groups do
        let block = if i = 0 then s.FhPages else kAdd s.FhPages ((4096 + (i - 1) * 32768) * 1<bytes>)
        iwlP32 s (12 + i * 4) (int (dmaRaw (dmaOfKva block) >>> 12))
    dmaHi32 (dmaOfKva s.FhPages) < 16 && iwlCmd s grpLong 0x4f 144 = 1

// Replay CFG, non-channel, PAPD and TX power records in group order.
let private iwlFhReplay (s: IwlState) =
    // Resp is reused by each command, so keep the sorted offsets in
    // the service-channel staging buffer, now idle until the next reset.
    let table = s.FhBounce
    kZero table 4096<bytes>
    let mutable pos = 0
    let mutable ok = true
    while ok && pos < s.FhDbLen do
        if pos + 4 > s.FhDbLen then ok <- false
        else
            let p = kAdd s.FhDb (pos * 1<bytes>)
            let typ = kRd16 p 0<bytes>
            let len = kRd16 p 2<bytes>
            if pos + len + 4 > s.FhDbLen then ok <- false
            else
                let group = if typ >= 4 && len >= 2 then kRd16 p 4<bytes> else 0
                let row = if typ = 1 then 0 elif typ = 2 then 1 elif typ = 4 then 2 elif typ = 5 then 3 else -1
                if row < 0 || group > 255 then ok <- false
                else kWr32 table ((row * 1024 + group * 4) * 1<bytes>) (pos + 1)
                pos <- pos + len + 4
    ok <- ok && kRd32 table 0<bytes> <> 0 && kRd32 table 1024<bytes> <> 0
    for i in 0 .. 1023 do
        let off = kRd32 table ((i * 4) * 1<bytes>)
        if ok && off > 0 then
            let p = kAdd s.FhDb ((off - 1) * 1<bytes>)
            let n = kRd16 p 2<bytes> + 4
            iwlPMemcpy s 0 p n
            ok <- iwlCmd s grpLong 0x6c n = 1
    ok

let private iwlFhPhyConfig (s: IwlState) =
    iwlCmdBegin s
    iwlP32 s 0 s.FhChains
    if iwlCmd s grpLong 0x98 4 = 0 || (s.FhRuntime && not (iwlFhReplay s)) then false
    else
        iwlCmdBegin s
        iwlP32 s 0 ((s.PhySku &&& ~~~0xff0000) ||| (s.FhChains <<< 16) ||| (s.FhChains <<< 20))
        iwlPMemcpy s 4 s.FhCalib 8
        iwlCmd s grpLong 0x6a 12 = 1

let private iwlFhConfigure (s: IwlState) =
    iwlCmdBegin s
    iwlP32 s 0 1                                                // enable BT coexistence
    let mutable ok = iwlCmd s grpLong 0x9b 8 = 1
    iwlCmdBegin s
    ok <- ok && iwlCmd s grpDataPath 0 4 = 1                    // DQA command queue 0
    ok <- ok && iwlFhQueue s 1 1 = 1 && iwlFhSta s true 0 0 = 1
    iwlCmdBegin s
    iwlP16 s 0 1
    ok <- ok && iwlCmd s grpLong 0x77 4 = 1
    if iwl7265 s then ok && iwlFhMac s 1 0 0 = 1
    else
        iwlCmdBegin s
        let mutable channels = 0
        for i in 0 .. 50 do
            if s.FhChannels &&& (1L <<< i) <> 0L then
                iwlP8 s (36 + channels) (iwlFhChan i)
                channels <- channels + 1
        iwlP32 s 0 (0x2ef09 ||| (channels <<< 26))
        iwlP32 s 4 s.FhChains
        iwlP32 s 8 s.FhChains
        iwlP32 s 12 0x0fff0fff
        iwlP8 s 24 20
        iwlP8 s 25 110
        iwlP8 s 26 44
        iwlP8 s 27 90
        iwlPMac s 28 s.MacLo s.MacHi
        iwlP8 s 34 1
        ok && iwlCmd s grpLong 0x0c 88 = 1 && iwlFhMac s 1 0 0 = 1

let private iwlFhRun (s: IwlState) =
    // INIT calibration and RT are distinct authenticated images. Retain
    // the owned firmware handle across RF kill, reuse all DMA resources.
    s.FhRuntime <- false
    s.FhDbLen <- 0
    let errors = s.Errors
    if iwlParseUcode s s.FwBuf = 0 then
        iwlFail s "INIT firmware parse failed"
        false
    elif iwlGrab s = 0 then
        iwlFail s "INIT MAC access timeout"
        false
    else
        let mutable ok = iwlFhStart s
        if ok then
            ok <- iwlFhNvm s
            if not ok then iwlFail s "invalid NVM, channels or MAC"
        if ok then
            iwlTag ()
            putS "NVM MAC "
            putMac s.MacLo s.MacHi
            nl ()
            if iwlBlocked s then iwlBlock s
            else
                ok <- iwlFhPhyConfig s && iwlWaitUntil s 3000 (fun () -> s.InitDone = 1) = 1
                if not ok then iwlFail s "INIT calibration failed"
        iwlRelease s
        iwlDeactivate s
        if ok && s.InitDone = 1 && not (iwlBlocked s) then
            s.FhRuntime <- true
            // Keep the MAC awake for FH register access in the service loop.
            let stage success failure =
                if not success then iwlFail s failure
                success
            ok <- stage (iwlParseUcode s s.FwBuf = 1) "RT firmware parse failed" &&
                  stage (iwlActivate s = 1) "RT activation failed" &&
                  stage (iwlGrab s = 1) "RT MAC access timeout" && iwlFhStart s &&
                  stage (iwlFhPaging s) "RT paging failed" &&
                  stage (iwlFhPhyConfig s) "RT PHY configuration failed" &&
                  stage (iwlFhConfigure s) "RT station configuration failed"
            if not ok && s.Activated then
                iwlRelease s
                iwlDeactivate s
        elif ok then
            iwlBlock s
            iwlW s csrIntMask intRfKill
        ok && s.Errors = errors

let private iwlFhBringUp (s: IwlState) =
    let image = if iwl7265 s then "iwlwifi-7265D-29.ucode" elif s.Ports.Radio.DeviceId = 0x24FD then "iwlwifi-8265-36.ucode" else "iwlwifi-8000C-36.ucode"
    if iwlIdentify s then
        iwlTag ()
        putS image
        nl ()
        let firmware = fwClientOpen s.Ports.Firmware
        s.FwBuf <- fwLoad firmware image 120000000
        if s.FwBuf <= 0 then
            logEvent 4 504
            iwlTag (); putS "firmware load failed file="; putS image; putS " status="; putd s.FwBuf; nl ()
    fwClosePort s.Ports.Firmware
    if s.FwBuf <= 0 then 0
    elif not (iwlFhAlloc s) then
        iwlFail s "FH DMA allocation outside controller address range"
        0
    elif iwlFhRun s then 1
    else 0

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
        putS (if state0.Ports.Radio.Msi then " MSI " else " INTx ")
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
    state0.He <- 0
    state0.Port <- 0
    state0.Ptk <- 0
    state0.FhKeyMask <- 0
    state0.FhPn <- 0L
    state0.Scanning <- 0
    state0.SessionStarted <- 0
    state0.Alive <- 0
    state0.InitDone <- 0
    state0.PnvmDone <- 0
    state0.CmdPtr <- 0
    state0.RespSeq <- -1
    state0.RespLen <- 0
    kZero state0.CmdBufs ((iwlCmdN * 4096) * 1<bytes>)
    kZero state0.CmdScratch 4096<bytes>
    if state0.PrphInfo <> kptrNull then kZero state0.PrphInfo 4096<bytes>
    iwlW state0 csrIntMask intRfKill
    iwlTag ()
    putS "radio stopped\n"

let private iwlMaxTxRecovery = 2

let private iwlRestartFw (state0: IwlState) (emitRfkill: bool) =
    let a = state0.SkuA
    let b = state0.SkuB
    let c = state0.SkuC
    let prevRf = state0.Rfkill
    state0.Resuming <- true
    let ok =
        if iwlFhBoot state0 then iwlActivate state0 = 1 && iwlFhRun state0
        else
            iwlRxRestock state0
            iwlActivate state0 = 1 && iwlStartFw state0 = 1 && state0.Alive = 1 &&
            state0.SkuA = a && state0.SkuB = b && state0.SkuC = c &&
            (iwlCc state0 || iwlPnvmKick state0 = 1) && iwlInitCmds state0 = 1
    state0.Resuming <- false
    if ok && not (iwlBlocked state0) then
        state0.Rfkill <- 0
        iwlTag ()
        putS (if emitRfkill then "rfkill off, firmware restored\n" else "controller recovered\n")
        if (emitRfkill || prevRf = 1) && state0.StationAttached then wfRadioChange state0.Notices 0
        true
    else
        let blocked = iwlBlocked state0
        state0.SkuA <- a
        state0.SkuB <- b
        state0.SkuC <- c
        iwlPowerDown state0
        if blocked then iwlBlock state0
        state0.ResumeFailed <- not ok && not blocked
        if not ok && not blocked then iwlFail state0 "radio resume failed"
        false

let private iwlResume (state0: IwlState) =
    iwlRestartFw state0 true |> ignore

let private iwlRecoverTxQuarantine (state0: IwlState) =
    if not state0.TxQuarantined then true
    elif iwlBlocked state0 then
        iwlPowerDown state0
        iwlBlock state0
        false
    elif state0.ResumeFailed || state0.TxRecoveryAttempts >= iwlMaxTxRecovery then false
    else
        state0.TxRecoveryAttempts <- state0.TxRecoveryAttempts + 1
        iwlTag ()
        putS "TX queue quarantined; recovering controller ("
        putd state0.TxRecoveryAttempts
        putS ")\n"
        iwlPowerDown state0
        iwlRestartFw state0 false

let private iwlJoinWithRecovery (state0: IwlState) (band: int) (chan: int) (bi: int) (dtim: int) (lo: int) (hi: int) (mfp: int) =
    if state0.TxQuarantined && not (iwlRecoverTxQuarantine state0) then
        if state0.Rfkill = 1 then 132 else 5
    elif not state0.Activated then 5
    else
        let rc = iwlJoin state0 band chan bi dtim lo hi mfp
        if rc = 5 && state0.TxQuarantined then
            if iwlRecoverTxQuarantine state0 then
                iwlJoin state0 band chan bi dtim lo hi mfp
            elif state0.Rfkill = 1 then 132
            else 5
        else rc

let private iwlPowerStep (state0: IwlState) (delivered: bool) =
    if state0.Activated then iwlService state0
    else iwlW state0 csrInt intRfKill
    // Resume itself waits for firmware interrupts.
    if delivered then iwlIrqDelivered state0
    if state0.Activated then
        if state0.Rfkill = 1 then iwlPowerDown state0
    else
        if iwlBlocked state0 then
            state0.ResumeFailed <- false
            state0.TxRecoveryAttempts <- 0
        elif not state0.ResumeFailed then iwlResume state0

// ---------------------------------------------------------------- serving wlan + the stack


let iwlOnScan (state0: IwlState) (h: int) =
    let m = kStruct<WfScan> (wfBody h)
    let cookie = m.cookie
    if not (wfFits h m.ssidLen) || m.ssidLen > 32 then wfDrvDone state0.Ports.Events cookie wfkScan 22 0
    elif state0.Rfkill = 1 then wfDrvDone state0.Ports.Events cookie wfkScan 132 0
    elif not state0.Activated || state0.ResumeFailed then wfDrvDone state0.Ports.Events cookie wfkScan 5 0
    elif state0.Scanning = 1 then wfDrvDone state0.Ports.Events cookie wfkScan 16 0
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
            if iwl7265 state0 then
                iwlCmd state0 grpLong 0x52 0 |> ignore
            else
                iwlP32 state0 0 state0.ScanUid
                iwlCmd state0 grpLong 0x0e 8 |> ignore
        wfDrvDone state0.Ports.Events c.cookie k 0 0
        bufRelease h
    elif k = wfkJoin then
        let j = kStruct<WfJoin> b
        let st =
            if j.band < wfBand2 || j.band > wfBand6 || iwlBands state0 &&& (1 <<< j.band) = 0 then 22
            elif iwlFhBoot state0 && not (iwlFhCanJoin state0 j.band j.chan) then 22
            else iwlJoinWithRecovery state0 j.band j.chan j.beaconInt j.dtim j.bssidLo j.bssidHi j.mfp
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
        let st =
            if m.he <> 0 && (m.qos <> 1 || not state0.HeCapable || not (wfFits h 16)) then 22
            elif m.assoc = 1 && state0.Band = wfBand6 && m.he = 0 then 22
            else iwlSetAssoc state0 m.assoc m.aid m.mfp m.he (wfTailAddr h)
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
            if state0.NdEvt <> 0 then wfLinkChange state0.Notices c.arg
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
    if state0.StationAttached then
        Choose(Wrap(endpointRecvEvent state0.Ports.Commands, fun h -> state0.PendH <- h; 3), network)
    else network

let private iwlDispatch (state0: IwlState) (r: int) =
    if r = 3 then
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
    let caps = iwlBands state0 ||| wfCapPmf ||| wfCapHwCrypto ||| wfCapFwBeaconLoss ||| wfCapPs ||| (if state0.HeCapable then wfCapHe else 0)
    let registered = ndDrvRegister state0.Ports.Network ndKindWifi 0 1500 state0.Ports.Radio.Bdf
                                  state0.MacLo state0.MacHi state0.NdTx state0.NdRx state0.NdCtl state0.NdEvt
    if registered = 1 then
        state0.StationAttached <- wfDrvRegister state0.Ports.Events wfChipIwl caps state0.MacLo state0.MacHi state0.Rfkill = 1
        iwlTag ()
        putS "serving wlan + netdev\n"
        let irq = Wrap(WaitIrq state0.Ports.Radio.Irq, fun _ -> 2)
        let mutable requests = iwlEvent state0
        let mutable evt = Choose(irq, requests)
        let mutable selected = NOT_READY
        while true do
            iwlPowerStep state0 (selected = 2)
            let attached = state0.StationAttached
            // Give the request rings a turn even under sustained RX.
            let r = if selected = 2 || selected = NOT_READY then trySync requests else selected
            iwlDispatch state0 r
            if attached && not state0.StationAttached then
                requests <- iwlEvent state0
                evt <- Choose(irq, requests)
            let wait = wfNoticeEvent state0.Notices state0.NdEvt state0.Ports.Events state0.StationAttached evt
            selected <- if (state0.Activated && state0.Rfkill = 1) || iwlPending state0 then NOT_READY else syncUntil wait deadlineNever
    else
        ringFree state0.NdTx
        ringFree state0.NdRx
        ringFree state0.NdCtl
        ringFree state0.NdEvt
        iwlTag ()
        putS "netdev registration rejected\n"

let private iwlRun (ports: WfDriverPorts) =
    let state0 = newIwlState ports
    let split = iwlFhBoot state0
    let ready = if split then iwlFhBringUp state0 else iwlBringUp state0
    if not split && state0.FwBuf > 0 then bufRelease state0.FwBuf
    if state0.PnvmBuf > 0 then bufRelease state0.PnvmBuf
    if ready = 0 then
        iwlTag ()
        putS "bring-up FAILED\n"
    else iwlServe state0
    iwlDeactivate state0
    if split && state0.FwBuf > 0 then bufRelease state0.FwBuf

let iwlMain (ports: WfDriverPorts) =
    bufCapStrict ()
    if wfBindIrq ports then
        iwlRun ports
        wfUnbind ports.Radio
