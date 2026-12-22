[<AutoOpen>]
module Igc

// ============================================================================
// Intel I225/I226 (igc) 2.5GbE driver.
//
// Register names: models/nic/regs/igc_regs.fs (shared with the emulated I226-V).
// Init order follows Linux igc (igc_reset_hw_base, igc_init_hw_base,
// igc_setup_copper_link, igc_configure_rx/tx, igc_configure_msix).
//
// Process model: igcProc is ONE small GC'd driver process that probes,
// resets and owns the NIC and all igc* state (nothing here is touched by
// another proc; the kernel only spawns it, igcBoot).  It talks to the
// network stack through netdev (os/netdev.fs) only: it creates its own
// TX/RX/CTL/EVT rings, announces the device with ndDrvRegister, reports
// link changes (ndDrvLink) and, on ndCtlStats, its counters (ndDrvStats).
// Packet data never lives in a GC heap: every frame is a netdev buf
// (ndBufAlloc; flags at +0, frame at ndFrame = +32).  Hardware holds the
// reference while a descriptor owns the buf.
// ============================================================================

let igcMacByte (mac: int64) (i: int) = int ((mac >>> (i * 8)) &&& 0xFFL)
// Offloads the hardware path implements: context descriptor IPv4 header +
// TCP/UDP checksum, TCP segmentation (TSE), RX checksum status and, with
// MSI-X, RSS over igcMaxQ RX queues (hash in the write-back).  No VLAN.
let igcCapsBase = ndCapTxIpCsum ||| ndCapTxL4Csum ||| ndCapTso4 ||| ndCapRxCsum
let igcMaxQ = 4

// ============================================================================
// Device state
// ============================================================================

// Allocated by igcProc in its own heap; never shared with the ISR.
type IgcState =
    { mutable igcTxRing: int
      mutable igcRxRing: int
      mutable igcCtlRing: int
      mutable igcEvtRing: int
      mutable igcMac: int64
      mutable igcLinkUp: int
      mutable igcLinkDowns: int
      mutable igcLinkMbps: int
      device: Bdf
      igcBar: MmioBase
      mutable igcIrqMode: int
      queueIrq: IrqWait
      otherIrq: IrqWait
      igcRxDesc: DmaBuf
      igcTxDesc: DmaBuf
      igcMaps: KPtr
      mutable igcNq: int
      mutable igcCaps: int
      mutable igcFeatures: int
      mutable igcTsoSegs: int
      mutable igcRxHashed: int
      mutable igcRxCsumOk: int
      mutable igcStMode: int
      mutable igcStGot: int
      mutable igcStBad: int
      mutable igcStQBad: int
      mutable igcTxTail: int
      mutable igcTxClean: int
      mutable igcRxCount: int
      mutable igcTxCount: int
      mutable igcRxDrops: int
      mutable igcTxFull: int
      mutable igcTxDrops: int
      mutable igcIrqs: int
      mutable igcLost: int
      mutable igcWdSeen: int
      mutable igcWdIrqs: int
      mutable igcFault: int
      mutable igcServices: int
      mutable igcTxPending: int
      mutable igcFailed: bool
      mutable igcTxDeadline: Deadline
      mutable igcPromisc: int
      igcMulticast: int[]
      discardQ: bool[]
      rxNextQ: int[] }


let igcRingSize = 64
let igcR (s: IgcState) (off: int) = regRd32 s.igcBar (off * 1<regoff>)
let igcW (s: IgcState) (off: int) (v: int) = regWr32 s.igcBar (off * 1<regoff>) v
let igcFlush (s: IgcState) () = igcR s regStatus |> ignore
let bit31 = 1 <<< 31

let igcSendStats (s: IgcState) () =
    ndDrvStatsX s.igcEvtRing s.igcRxCount s.igcTxCount s.igcRxDrops s.igcTxDrops s.igcIrqs s.igcLost
                s.igcTsoSegs s.igcRxHashed s.igcRxCsumOk s.igcFeatures |> ignore

// Queue q's descriptor ring / buf map (queues share one page each:
// 64 x 16-byte descriptors = 1 KiB, 64 x 8-byte handles = 512 B)
let igcRxD (s: IgcState) (q: int) (i: int) = ringSlotK s.igcRxDesc 16<bytes> (q * igcRingSize + i)
// Four RX handle maps and the TX map fit in one CPU-only page.
let igcRxM (s: IgcState) (q: int) (i: int) : KPtr = kAdd s.igcMaps (((q * igcRingSize + i) * 8) * 1<bytes>)
let igcRxNextGet (s: IgcState) (q: int) = s.rxNextQ.[q]
let igcRxNextSet (s: IgcState) (q: int) (v: int) = s.rxNextQ.[q] <- v
let igcTxD (s: IgcState) (i: int) = ringSlotK s.igcTxDesc 16<bytes> i
let igcTxM (s: IgcState) (i: int) : KPtr = kAdd s.igcMaps (((igcMaxQ * igcRingSize + i) * 8) * 1<bytes>)
// buf handle held by a descriptor slot (0 = none)
let igcMapGet (m: KPtr) = int (kRd64 m 0<bytes>)
let igcMapSet (m: KPtr) (buf: int) = kWr64 m 0<bytes> (int64 buf)
// a netdev buf's frame: kernel pointer and bus address
let igcFrameK (buf: int) : KPtr = ndFrameK buf
let igcFrameDma (buf: int) : DmaAddr = dmaOfKva (igcFrameK buf)

let igcIsId (did: int) =
    if did = 0x125C || did = 0x125B || did = 0x125D || did = 0x125F || did = 0x3102 || did = 0x5503 then 1
    elif did = 0x15F2 || did = 0x15F3 || did = 0x15F7 || did = 0x15F8 || did = 0x15FD then 1
    elif did = 0x0D9F || did = 0x3100 || did = 0x3101 || did = 0x5502 || did = 0x125E then 1
    else 0

let igcPutBdf (s: IgcState) () =
    putx8 (bdfBus s.device); putc 58; putx8 (bdfDev s.device); putc 46; putd (bdfFn s.device)

let igcPutMac (s: IgcState) () =
    let mutable i = 0
    while i < 6 do
        putx8 (igcMacByte s.igcMac i)
        if i < 5 then putc 58
        i <- i + 1

// ============================================================================
// PCI discovery (every bus: real boards put the NIC behind a root port)
// ============================================================================

let igcFind () =
    let mutable i = pciFindClass 2 0 (-1) 0
    let mutable found = -1
    while i >= 0 && found < 0 do
        let id = pciRd32 (pciEntBdf i) 0<regoff>
        if id &&& 0xFFFF = 0x8086 && igcIsId ((id >>> 16) &&& 0xFFFF) = 1 then found <- i
        else i <- pciFindClass 2 0 (-1) (i + 1)
    found

// ============================================================================
// Semaphores (SWSM + SW_FW_SYNC) and PHY access through MDIC
// ============================================================================

let igcGetHwSem (s: IgcState) () =
    // SMBI: reading SWSM sets it when it was clear (read-to-acquire)
    let mutable ok = 0
    let mutable i = 0
    while ok = 0 && i < 2000 do
        if igcR s regSwsm &&& swsmSmbi = 0 then ok <- 1
        else
            delayUs 50
            i <- i + 1
    if ok = 1 then
        igcW s regSwsm (igcR s regSwsm ||| swsmSwesmbi)
        if igcR s regSwsm &&& swsmSwesmbi = 0 then ok <- 0
    ok

let igcPutHwSem (s: IgcState) () =
    igcW s regSwsm (igcR s regSwsm &&& ~~~(swsmSmbi ||| swsmSwesmbi))

// mask: SW bit; firmware's bit is mask << 16
let igcAcquireSwFw (s: IgcState) (mask: int) =
    let mutable got = 0
    let mutable tries = 0
    while got = 0 && tries < 200 do
        if igcGetHwSem s () = 1 then
            let sync = igcR s regSwFwSync
            if sync &&& (mask ||| (mask <<< 16)) = 0 then
                igcW s regSwFwSync (sync ||| mask)
                got <- 1
            igcPutHwSem s ()
        if got = 0 then
            delayUs 5000
            tries <- tries + 1
    got

let igcReleaseSwFw (s: IgcState) (mask: int) =
    if igcGetHwSem s () = 1 then
        igcW s regSwFwSync (igcR s regSwFwSync &&& ~~~mask)
        igcPutHwSem s ()

// -1 on error
let igcMdicWait (s: IgcState) () =
    let mutable v = 0
    let mutable i = 0
    let mutable done_ = 0
    while done_ = 0 && i < 1920 do
        delayUs 50
        v <- igcR s regMdic
        if v &&& mdicReady <> 0 then done_ <- 1
        i <- i + 1
    if done_ = 0 then -1
    elif v &&& mdicError <> 0 then -1
    else v &&& 0xFFFF

let igcPhyRead (s: IgcState) (reg: int) =
    igcW s regMdic ((reg <<< mdicRegShift) ||| mdicOpRead)
    igcMdicWait s ()

let igcPhyWrite (s: IgcState) (reg: int) (v: int) =
    igcW s regMdic ((v &&& 0xFFFF) ||| (reg <<< mdicRegShift) ||| mdicOpWrite)
    igcMdicWait s ()

// MMD access through registers 13/14 (IEEE 802.3 clause 22 annex 22D)
let igcMmdWrite (s: IgcState) (devad: int) (reg: int) (v: int) =
    igcPhyWrite s phyMmdCtrl devad |> ignore
    igcPhyWrite s phyMmdData reg |> ignore
    igcPhyWrite s phyMmdCtrl (mmdCtrlFuncData ||| devad) |> ignore
    igcPhyWrite s phyMmdData v

let igcMmdRead (s: IgcState) (devad: int) (reg: int) =
    igcPhyWrite s phyMmdCtrl devad |> ignore
    igcPhyWrite s phyMmdData reg |> ignore
    igcPhyWrite s phyMmdCtrl (mmdCtrlFuncData ||| devad) |> ignore
    igcPhyRead s phyMmdData

// ============================================================================
// Reset, NVM / MAC
// ============================================================================

let igcWaitAutoRead (s: IgcState) () =
    let mutable i = 0
    while i < 100 && (igcR s regEecd &&& eecdAutoRd) = 0 do
        delayUs 1000
        i <- i + 1
    let eecd = igcR s regEecd
    eecd <> -1 && eecd &&& eecdAutoRd <> 0 && igcR s regCtrl &&& ctrlRst = 0

let igcReset (s: IgcState) () =
    igcW s regEimc -1
    igcW s regImc -1
    // Stop bus mastering first (GIO master disable handshake)
    igcW s regCtrl (igcR s regCtrl ||| ctrlGioMasterDisable)
    let mutable i = 0
    while i < 800 && (igcR s regStatus &&& statusGioMasterEnable) <> 0 do
        delayUs 100
        i <- i + 1
    let drained = igcR s regStatus &&& statusGioMasterEnable = 0
    if drained then
        igcW s regRctl 0
        igcW s regTctl tctlPsp
        igcFlush s ()
        delayUs 10000
        igcW s regCtrl (igcR s regCtrl ||| ctrlRst)
        igcFlush s ()
        delayUs 1000
    if drained && igcWaitAutoRead s () then
        igcW s regImc -1
        igcR s regIcr |> ignore
        igcW s regCtrl (igcR s regCtrl &&& ~~~ctrlGioMasterDisable)
    else
        pciWr16 s.device 4<regoff> (pciRd16 s.device 4<regoff> &&& ~~~4)
        s.igcFailed <- true
        putS "[I226] reset failed, DMA stopped\n"

let igcNvmRead (s: IgcState) (word: int) =
    igcW s regEerd ((word <<< nvmRwAddrShift) ||| nvmRwStart)
    let mutable v = 0
    let mutable i = 0
    while i < 100000 && (v &&& nvmRwDone) = 0 do
        v <- igcR s regEerd
        i <- i + 1
    (v >>> nvmRwDataShift) &&& 0xFFFF

let igcReadMac (s: IgcState) () =
    let ral = igcR s (regRal 0)
    let rah = igcR s (regRah 0)
    if (rah &&& (1 <<< rahAvBit)) <> 0 && (ral ||| (rah &&& 0xFFFF)) <> 0 then
        s.igcMac <- (int64 ral &&& 0xFFFFFFFFL) ||| (int64 (rah &&& 0xFFFF) <<< 32)
    else
        // no valid receive address yet: take it from the NVM
        let w0 = igcNvmRead s 0 &&& 0xFFFF
        let w1 = igcNvmRead s 1 &&& 0xFFFF
        let w2 = igcNvmRead s 2 &&& 0xFFFF
        s.igcMac <- int64 w0 ||| (int64 w1 <<< 16) ||| (int64 w2 <<< 32)
        igcW s (regRal 0) (w0 ||| (w1 <<< 16))
        igcW s (regRah 0) (w2 ||| (1 <<< rahAvBit))

// ============================================================================
// PHY / link
// ============================================================================

let igcPhyReset (s: IgcState) () =
    if igcAcquireSwFw s swfwPhy0Sm = 1 then
        igcW s regCtrl (igcR s regCtrl ||| (1 <<< ctrlPhyRstBit))
        igcFlush s ()
        delayUs 100
        igcW s regCtrl (igcR s regCtrl &&& ~~~(1 <<< ctrlPhyRstBit))
        igcFlush s ()
        let mutable i = 0
        while i < 100 && (igcR s regPhpm &&& phpmRstComp) = 0 do
            delayUs 100
            i <- i + 1
        igcReleaseSwFw s swfwPhy0Sm
        delayUs 1000

// Advertise 10/100/1000/2500 full (+half 10/100) with pause, restart autoneg.
let igcSetupLink (s: IgcState) () =
    igcW s regCtrl ((igcR s regCtrl ||| ctrlSlu) &&& ~~~(ctrlFrcspd ||| ctrlFrcdpx))
    if igcAcquireSwFw s swfwPhy0Sm = 1 then
        let id1 = igcPhyRead s phyId1
        let id2 = igcPhyRead s phyId2
        putS "[I226] phy id="
        putx32 (((id1 &&& 0xFFFF) <<< 16) ||| (id2 &&& 0xFFFF))
        nl ()
        igcPhyWrite s phyAnar (0x01 ||| anar10Hd ||| anar10Fd ||| anar100Hd ||| anar100Fd ||| anarPause ||| anarAsmDir) |> ignore
        igcPhyWrite s phyGbcr gbcr1000Fd |> ignore
        let mg = igcMmdRead s mmdAn mmdAnMgbtCtrl
        if mg >= 0 then igcMmdWrite s mmdAn mmdAnMgbtCtrl (mg ||| mgbtCtrl2500Fd) |> ignore
        let bmcr = igcPhyRead s phyBmcr
        if bmcr >= 0 then igcPhyWrite s phyBmcr (bmcr ||| bmcrAnEnable ||| bmcrAnRestart) |> ignore
        igcReleaseSwFw s swfwPhy0Sm
    else putS "[I226] warn: PHY semaphore busy\n"

let igcSpeedOf (st: int) =
    if st &&& statusSpeed2500 <> 0 then 2500
    elif st &&& statusSpeed1000 <> 0 then 1000
    elif st &&& statusSpeed100 <> 0 then 100
    else 10

let igcCheckLink (s: IgcState) () =
    let st = igcR s regStatus
    let up = if not s.igcFailed && st <> -1 && st &&& statusLu <> 0 then 1 else 0
    let speed = if up = 1 then igcSpeedOf st else 0
    if speed <> s.igcLinkMbps && ndDrvLink s.igcEvtRing up speed = 1 then
        s.igcLinkUp <- up
        s.igcLinkMbps <- speed
        if up = 1 then
            putS "[I226] link up "
            putd s.igcLinkMbps
            putS " Mbps "
            if st &&& statusFd <> 0 then putS "full" else putS "half"
            putS " duplex\n"
        else
            s.igcLinkDowns <- s.igcLinkDowns + 1
            putS "[I226] link down\n"

// ============================================================================
// Rings
// ============================================================================

// Prepare the complete receive pool before exposing any descriptor to DMA.
let private igcReserveRx (s: IgcState) =
    let mutable n = 0
    let mutable ready = true
    while ready && n < s.igcNq * igcRingSize do
        let buf = ndBufAlloc ()
        if buf = 0 then ready <- false
        else
            igcMapSet (igcRxM s (n / igcRingSize) (n % igcRingSize)) buf
            n <- n + 1
    n

let private igcRxArm (s: IgcState) q i buf =
    let d = igcRxD s q i
    kWrDma d 0<bytes> (igcFrameDma buf)
    kWr64 d 8<bytes> 0L

let igcSetupRxQueue (s: IgcState) (q: int) =
    let mutable i = 0
    while i < igcRingSize do
        igcRxArm s q i (igcMapGet (igcRxM s q i))
        i <- i + 1
    s.discardQ.[q] <- false
    igcRxNextSet s q 0
    igcW s (regRxdctl q) 0
    let bus = ringSlotDma s.igcRxDesc 16<bytes> (q * igcRingSize)
    igcW s (regRdbal q) (dmaLo32 bus)
    igcW s (regRdbah q) (dmaHi32 bus)
    igcW s (regRdlen q) (igcRingSize * 16)
    igcW s (regSrrctl q) (2 ||| srrctlDesctypeAdvOnebuf)     // 2 KiB buffers, advanced one-buffer
    igcW s (regRdh q) 0
    igcW s (regRdt q) 0
    igcW s (regRxdctl q) (8 ||| (8 <<< 8) ||| (4 <<< 16) ||| rxdctlEnable)
    let mutable w = 0
    while w < 100 && (igcR s (regRxdctl q) &&& rxdctlEnable) = 0 do
        delayUs 100
        w <- w + 1
    dmaWmb ()
    igcW s (regRdt q) (igcRingSize - 1)

// RSS (Linux igc_setup_mrqc): Toeplitz key, the 128-entry redirection
// table spread over the queues, hash fields; RXCSUM.PCSD puts the hash in
// the write-back instead of the fragment checksum.
let igcRetaQueue (s: IgcState) (idx: int) = idx % s.igcNq

let igcSetupRss (s: IgcState) () =
    // Toeplitz key (Linux igc's default), RSSRK words 0..9 (raw 32-bit bits)
    igcW s (regRssrk 0) 0xda565a6d
    igcW s (regRssrk 1) 0xc20e5b25
    igcW s (regRssrk 2) 0x3d256741
    igcW s (regRssrk 3) 0xb08fa343
    igcW s (regRssrk 4) 0xcb2bcad0
    igcW s (regRssrk 5) 0xb4307bae
    igcW s (regRssrk 6) 0xa32dcb77
    igcW s (regRssrk 7) 0x0cf23080
    igcW s (regRssrk 8) 0x3bb7426a
    igcW s (regRssrk 9) 0xfa01acbe
    let mutable r = 0
    while r < 32 do
        let e = r * 4
        igcW s (regReta r) (igcRetaQueue s e ||| (igcRetaQueue s (e + 1) <<< 8) ||| (igcRetaQueue s (e + 2) <<< 16) ||| (igcRetaQueue s (e + 3) <<< 24))
        r <- r + 1
    igcW s regMrqc (mrqcEnableRss ||| mrqcFieldIpv4 ||| mrqcFieldIpv4Tcp ||| mrqcFieldIpv6 ||| mrqcFieldIpv6Tcp ||| mrqcFieldIpv6TcpEx)

let igcSetupRx (s: IgcState) () =
    let mutable m = 0
    while m < 128 do
        igcW s (regMta + m * 4) s.igcMulticast.[m]
        m <- m + 1
    if s.igcNq > 1 then
        igcSetupRss s ()
        igcW s regRxcsum (rxcsumIpofl ||| rxcsumTuofl ||| rxcsumPcsd)
    else
        igcW s regMrqc 0
        igcW s regRxcsum (rxcsumIpofl ||| rxcsumTuofl)
    let mutable q = 0
    while q < s.igcNq do
        igcSetupRxQueue s q
        q <- q + 1
    igcW s regRctl (rctlEn ||| rctlBam ||| rctlSecrc ||| s.igcPromisc)

let igcSetupTx (s: IgcState) () =
    s.igcTxTail <- 0
    s.igcTxClean <- 0
    igcW s (regTxdctl 0) 0
    let bus = dmaBufDma s.igcTxDesc
    igcW s (regTdbal 0) (dmaLo32 bus)
    igcW s (regTdbah 0) (dmaHi32 bus)
    igcW s (regTdlen 0) (igcRingSize * 16)
    igcW s (regTdh 0) 0
    igcW s (regTdt 0) 0
    igcW s (regTxdctl 0) (8 ||| (1 <<< 8) ||| txdctlEnable)
    let mutable w = 0
    while w < 100 && (igcR s (regTxdctl 0) &&& txdctlEnable) = 0 do
        delayUs 100
        w <- w + 1
    igcW s regTctl (tctlEn ||| tctlPsp ||| (15 <<< 4) ||| (0x3F <<< 12) ||| tctlRtlc)

// Free descriptors in the TX ring (one slot stays empty)
let igcTxFree (s: IgcState) () = (s.igcTxClean - s.igcTxTail - 1 + igcRingSize) % igcRingSize

// Release buffers whose packets completed.  A packet is a run of
// descriptors (context, data..., last data); only the last one carries RS
// and the buf handle (map 0 on the others), so DD is checked there.
let igcTxPktEnd (s: IgcState) (start: int) =
    let mutable i = start
    while i <> s.igcTxTail && igcMapGet (igcTxM s i) = 0 do
        i <- (i + 1) % igcRingSize
    i

let igcTxReclaim (s: IgcState) () =
    let mutable go = 1
    while go = 1 && s.igcTxClean <> s.igcTxTail do
        let e = igcTxPktEnd s s.igcTxClean
        if e = s.igcTxTail then go <- 0
        elif (kRd32 (igcTxD s e) 12<bytes> &&& txdStatDd) = 0 then go <- 0
        else
            dmaRmb ()
            s.igcTxDeadline <- deadlineNever
            bufRelease (igcMapGet (igcTxM s e))
            igcMapSet (igcTxM s e) 0
            s.igcTxClean <- (e + 1) % igcRingSize

let igcTxPutCtx (s: IgcState) (vml: int) (tucmd: int) (mli: int) =
    let d = igcTxD s s.igcTxTail
    kWr32 d 0<bytes> vml
    kWr32 d 4<bytes> 0
    kWr32 d 8<bytes> (txdDtypCtxt ||| txdCmdDext ||| tucmd)
    kWr32 d 12<bytes> mli
    igcMapSet (igcTxM s s.igcTxTail) 0
    s.igcTxTail <- (s.igcTxTail + 1) % igcRingSize

// Context descriptor for checksum offload of an IPv4 frame; returns 1 if written
let igcTxContext (s: IgcState) (frame: KPtr) (flags: int) =
    let ethType = (kRd8 frame 12<bytes> <<< 8) ||| kRd8 frame 13<bytes>
    if ethType <> 0x0800 then 0
    else
        let ihl = (kRd8 frame 14<bytes> &&& 0x0F) * 4
        let proto = kRd8 frame 23<bytes>
        let mutable tucmd = txCtxTucmdIpv4
        if proto = 6 then tucmd <- tucmd ||| txCtxTucmdL4tTcp
        if proto = 17 then tucmd <- tucmd ||| txCtxTucmdL4tUdp
        igcTxPutCtx s ((14 <<< txCtxMaclenShift) ||| ihl) tucmd 0
        1

// Data descriptors for len bytes at addr, cut at igcTxChunk (Linux
// IGC_MAX_DATA_PER_TXD); the first carries olinfo, the last EOP|RS + buf.
let igcTxChunk = 32768

let igcTxData (s: IgcState) (buf: int) (bus: DmaAddr) (len: int) (cmd: int) (olinfo: int) =
    let mutable off = 0
    while off < len do
        let n = if len - off > igcTxChunk then igcTxChunk else len - off
        let last = off + n >= len
        let d = igcTxD s s.igcTxTail
        kWrDma d 0<bytes> (dmaAdd bus (int64 off * 1L<bytes>))
        let c = txdDtypData ||| txdCmdDext ||| txdCmdIfcs ||| cmd ||| n
        kWr32 d 8<bytes> (if last then c ||| txdCmdEop ||| txdCmdRs else c)
        kWr32 d 12<bytes> (if off = 0 then olinfo else 0)
        igcMapSet (igcTxM s s.igcTxTail) (if last then buf else 0)
        s.igcTxTail <- (s.igcTxTail + 1) % igcRingSize
        off <- off + n

// TSO (Linux igc_tso): context with MSS / L4LEN and the l2/l3 lengths from
// the buf's +12 offsets; data descriptors with TSE and PAYLEN = bytes after
// the headers.  The stack left the TCP checksum field = pseudo-header sum
// without the length; the hardware fixes IP length/id/checksum, sequence
// numbers, PSH/FIN (last) and CWR (first) per segment.
let igcTxTso (s: IgcState) (buf: int) =
    let frame = igcFrameK buf
    let len = ndLen buf
    let l3 = ndL3Off buf
    let l4 = ndL4Off buf
    let mss = ndAux buf &&& 0xFFFF
    let l4len = ((kRd8 frame ((l4 + 12) * 1<bytes>) >>> 4) &&& 0xF) * 4
    let hdr = l4 + l4len
    if mss = 0 || l3 = 0 || l4 <= l3 || hdr >= len then 0
    else
        igcTxPutCtx s ((l3 <<< txCtxMaclenShift) ||| (l4 - l3)) (txCtxTucmdIpv4 ||| txCtxTucmdL4tTcp)
                    ((mss <<< txCtxMssShift) ||| (l4len <<< txCtxL4lenShift))
        let paylen = len - hdr
        igcTxData s buf (igcFrameDma buf) len (1 <<< txdCmdTseBit) (txdPoptsIxsm ||| txdPoptsTxsm ||| (paylen <<< txdPaylenShift))
        s.igcTsoSegs <- s.igcTsoSegs + (paylen + mss - 1) / mss
        s.igcTxCount <- s.igcTxCount + 1
        1

// Descriptors a buf needs (context + data chunks)
let igcTxNeed (buf: int) = 1 + (ndLen buf + igcTxChunk - 1) / igcTxChunk

let igcTxPlain (s: IgcState) (buf: int) =
    let frame = igcFrameK buf
    let len = ndLen buf
    let flags = ndFlags buf &&& (ndfTxIpCsum ||| ndfTxL4Csum)
    let mutable popts = 0
    if flags <> 0 then
        if igcTxContext s frame flags = 1 then
            if flags &&& 1 <> 0 then popts <- popts ||| txdPoptsIxsm
            if flags &&& 2 <> 0 then popts <- popts ||| txdPoptsTxsm
    igcTxData s buf (igcFrameDma buf) len 0 (popts ||| (len <<< txdPaylenShift))
    s.igcTxCount <- s.igcTxCount + 1
    1

// Queue one frame; 0 = ring full (caller keeps the buffer).  A malformed
// TSO request is dropped (consumed, counted), never sent half-built.
let igcTxOne (s: IgcState) (buf: int) =
    igcTxReclaim s ()
    if igcTxFree s () < igcTxNeed buf then 0
    elif ndFlags buf &&& ndfTxTso = 0 then igcTxPlain s buf
    elif igcTxTso s buf = 1 then 1
    else
        putS "[I226] warn: bad TSO request dropped\n"
        s.igcTxDrops <- s.igcTxDrops + 1
        bufRelease buf
        1

// A buffer sync already took off the TX ring (waiting on Recv dequeues it)

let igcTxSendOrDrop (s: IgcState) (buf: int) =
    if s.igcLinkUp = 1 then
        if igcTxOne s buf = 0 then
            s.igcTxPending <- buf
            0
        else 1
    else
        s.igcTxDrops <- s.igcTxDrops + 1
        bufRelease buf
        0

// Drain the stack's TX ring into the hardware ring
let igcTxPump (s: IgcState) () =
    let mutable n = 0
    let mutable go = 1
    if s.igcTxPending <> 0 then
        let b = s.igcTxPending
        s.igcTxPending <- 0
        n <- n + igcTxSendOrDrop s b
        if s.igcTxPending <> 0 then go <- 0
    while go = 1 && s.igcTxPending = 0 do
        if igcTxFree s () < 2 then
            igcTxReclaim s ()
        if igcTxFree s () < 2 then
            s.igcTxFull <- s.igcTxFull + 1
            go <- 0
        else
            let buf = ringTryRead s.igcTxRing
            if buf <= 0 then go <- 0
            elif bufTake buf = 1 then n <- n + igcTxSendOrDrop s buf
    if n > 0 then
        dmaWmb ()
        if s.igcFault = 2 then
            s.igcFault <- -2
            putS "[I226] fault: withholding TX tail\n"
        elif s.igcFault <> -2 then igcW s (regTdt 0) s.igcTxTail
    igcTxReclaim s ()

// RX write-back status -> NIC flag bits (only the offloads in effect, like
// Linux igc_rx_checksum / igc_rx_hash honouring NETIF_F_RXCSUM / RXHASH)
let igcRxFlags (s: IgcState) (st: int) =
    let mutable f = 0
    if s.igcFeatures &&& ndCapRxCsum <> 0 then
        if st &&& rxdStatIpcs <> 0 then f <- f ||| ndfRxIpOk
        if st &&& (rxdStatTcpcs ||| rxdStatUdpcs) <> 0 then f <- f ||| ndfRxL4Ok
        if st &&& rxdErrIpe <> 0 then f <- f ||| ndfRxIpBad
        if st &&& rxdErrL4e <> 0 then f <- f ||| ndfRxL4Bad
    f

// RSS type (write-back dword 0 bits 3:0) and hash (dword 1)
let igcRxHash (s: IgcState) (buf: int) (d: KPtr) (f: int) =
    let rssType = kRd32 d 0<bytes> &&& 0xF
    if s.igcNq > 1 && rssType <> 0 && s.igcFeatures &&& ndCapRss <> 0 then
        bufWr32 buf ndOffHash (kRd32 d 4<bytes>)
        s.igcRxHashed <- s.igcRxHashed + 1
        f ||| ndfRxHash
    else f

// ---- loopback self-test receive side (igcStMode = 1) -----------------------
// The TSO self-test (igcSelfTest, below) sends one super-frame through MAC
// loopback; every segment must come back on the queue the redirection table
// names for its hash, with good IP + TCP checksums, the right length,
// sequence number and payload, PSH only on the last.
let igcStPayload = 40000
let igcStMss = 1448
let igcStSeq0 = 0x01020304
let igcStSegs () = (igcStPayload + igcStMss - 1) / igcStMss
let igcStByte (i: int) = (i * 7 + 3) &&& 0xFF

let igcStCheckPayload (f: KPtr) (seg: int) (n: int) =
    let mutable bad = 0
    let mutable i = 0
    while i < n do
        if kRd8 f ((54 + i) * 1<bytes>) <> igcStByte (seg * igcStMss + i) then bad <- 1
        i <- i + 1
    bad

// RSS: hashed, and on the queue RETA[hash & 127] names
let igcStQueueBad (s: IgcState) (q: int) (buf: int) (fl: int) =
    if s.igcNq <= 1 then 0
    elif fl &&& ndfRxHash = 0 then 1
    elif igcRetaQueue s (bufRd32 buf ndOffHash &&& 0x7F) <> q then 1
    else 0

let igcStCheck (s: IgcState) (q: int) (buf: int) (len: int) (fl: int) =
    let f = igcFrameK buf
    let seq = (kRd8 f 38<bytes> <<< 24) ||| (kRd8 f 39<bytes> <<< 16) ||| (kRd8 f 40<bytes> <<< 8) ||| kRd8 f 41<bytes>
    let seg = (seq - igcStSeq0) / igcStMss
    let last = seg = igcStSegs () - 1
    let n = if last then igcStPayload - seg * igcStMss else igcStMss
    let psh = (kRd8 f 47<bytes> &&& 8) <> 0
    let mutable bad = 0
    if fl &&& (ndfRxIpOk ||| ndfRxL4Ok) <> (ndfRxIpOk ||| ndfRxL4Ok) then bad <- 1
    if fl &&& (ndfRxIpBad ||| ndfRxL4Bad) <> 0 then bad <- 1
    if seq <> igcStSeq0 + seg * igcStMss || len <> 54 + n || psh <> last then bad <- 1
    if bad = 0 then bad <- igcStCheckPayload f seg n
    s.igcStQBad <- s.igcStQBad + igcStQueueBad s q buf fl
    s.igcStGot <- s.igcStGot + 1
    s.igcStBad <- s.igcStBad + bad
    bufRelease buf

let igcRxOne (s: IgcState) (q: int) (i: int) (st: int) =
    let d = igcRxD s q i
    let len = kRd16 d 12<bytes>
    let buf = igcMapGet (igcRxM s q i)
    let last = st &&& rxdStatEop <> 0
    let good = last && not s.discardQ.[q] && st &&& (1 <<< rxdErrRxeBit) = 0 && len >= 14 && len <= 2048
    s.discardQ.[q] <- not last
    let fresh = if good then ndBufAlloc () else 0
    if fresh <> 0 then
        igcMapSet (igcRxM s q i) fresh
        ndSetLen buf len
        let fl = igcRxHash s buf d (igcRxFlags s st)
        ndSetFlags buf fl
        if s.igcStMode = 1 then igcStCheck s q buf len fl
        else
            s.igcRxCount <- s.igcRxCount + 1
            if fl &&& ndfRxL4Ok <> 0 then s.igcRxCsumOk <- s.igcRxCsumOk + 1
            if ndDrvDeliver s.igcRxRing buf = 0 then s.igcRxDrops <- s.igcRxDrops + 1
        igcRxArm s q i fresh
    else
        if last then s.igcRxDrops <- s.igcRxDrops + 1
        igcRxArm s q i buf

let igcRxPollQ (s: IgcState) (q: int) =
    let mutable n = 0
    let mutable go = 1
    let mutable nx = igcRxNextGet s q
    while go = 1 do
        let st = kRd32 (igcRxD s q nx) 8<bytes>
        if st &&& rxdStatDd = 0 then go <- 0
        else
            dmaRmb ()
            igcRxOne s q nx st
            nx <- (nx + 1) % igcRingSize
            n <- n + 1
            if n >= igcRingSize then go <- 0
    igcRxNextSet s q nx
    if n > 0 then
        dmaWmb ()
        igcW s (regRdt q) ((nx - 1 + igcRingSize) % igcRingSize)
    n

let igcRxPoll (s: IgcState) () =
    let mutable n = 0
    let mutable q = 0
    while q < s.igcNq do
        n <- n + igcRxPollQ s q
        q <- q + 1
    n

// ---- loopback self-test send side -------------------------------------------
let igcPut16be (f: KPtr) (off: int) (v: int) =
    kWr8 f (off * 1<bytes>) ((v >>> 8) &&& 0xFF)
    kWr8 f ((off + 1) * 1<bytes>) (v &&& 0xFF)

let igcPut32be (f: KPtr) (off: int) (v: int) =
    igcPut16be f off ((v >>> 16) &&& 0xFFFF)
    igcPut16be f (off + 2) (v &&& 0xFFFF)

let igcStMacTo (s: IgcState) (f: KPtr) (off: int) =
    let mutable i = 0
    while i < 6 do
        kWr8 f ((off + i) * 1<bytes>) (igcMacByte s.igcMac i)
        i <- i + 1

// IPv4/TCP super-frame from igcMac to itself, 10.99.0.1 -> 10.99.0.2
let igcStBuild (s: IgcState) (f: KPtr) =
    kZero f 56<bytes>
    igcStMacTo s f 0
    igcStMacTo s f 6
    igcPut16be f 12 0x0800
    kWr8 f 14<bytes> 0x45
    igcPut16be f 16 (40 + igcStMss)       // the first segment's length
    igcPut16be f 18 0x1234
    igcPut16be f 20 0x4000
    kWr8 f 22<bytes> 64
    kWr8 f 23<bytes> 6
    let src = (10 <<< 24) ||| (99 <<< 16) ||| 1
    let dst = (10 <<< 24) ||| (99 <<< 16) ||| 2
    igcPut32be f 26 src
    igcPut32be f 30 dst
    igcPut16be f 34 40000
    igcPut16be f 36 5201
    igcPut32be f 38 igcStSeq0
    kWr8 f 46<bytes> 0x50
    kWr8 f 47<bytes> 0x18                   // ACK | PSH (hardware keeps PSH for the last)
    igcPut16be f 48 0xFFFF
    // pseudo-header sum without the length (the TSO contract)
    let mutable ps = ((src >>> 16) &&& 0xFFFF) + (src &&& 0xFFFF) + ((dst >>> 16) &&& 0xFFFF) + (dst &&& 0xFFFF) + 6
    ps <- (ps &&& 0xFFFF) + (ps >>> 16)
    ps <- (ps &&& 0xFFFF) + (ps >>> 16)
    igcPut16be f 50 ps
    let mutable i = 0
    while i < igcStPayload do
        kWr8 f ((54 + i) * 1<bytes>) (igcStByte i)
        i <- i + 1

let igcStReport (s: IgcState) (segs: int) =
    if s.igcStGot = segs && s.igcStBad = 0 && s.igcStQBad = 0 then
        putS "[I226] selftest tso ok segs="
        putd segs
        putS " bytes="
        putd igcStPayload
        putS " rxq="
        putd s.igcNq
        nl ()
    else
        putS "[I226] FAIL: selftest tso got="
        putd s.igcStGot
        putS "/"
        putd segs
        putS " bad="
        putd s.igcStBad
        putS " badq="
        putd s.igcStQBad
        nl ()

// fw_cfg opt/fsc/igc_selftest=1: before interrupts are enabled, put the MAC
// in loopback, send one 40000-byte TSO super-frame and check the segments.
let igcSelfTest (s: IgcState) () =
    let h = bufAlloc ndTsoBufBytes
    if h = 0 then putS "[I226] FAIL: selftest tso: no buf\n"
    else
        igcStBuild s (igcFrameK h)
        ndSetLen h (54 + igcStPayload)
        ndSetFlags h (ndfTxIpCsum ||| ndfTxL4Csum ||| ndfTxTso)
        ndSetAux h igcStMss
        ndSetHdrs h 14 34
        let rctl = igcR s regRctl
        igcW s regRctl (rctl ||| rctlLbmMac)
        s.igcStMode <- 1
        let segs = igcStSegs ()
        let tso0 = s.igcTsoSegs
        let tx0 = s.igcTxCount
        if igcTxOne s h = 1 then
            dmaWmb ()
            igcW s (regTdt 0) s.igcTxTail
        else bufRelease h
        let mutable w = 0
        while w < 2000 && s.igcStGot < segs do
            delayUs 100
            igcRxPoll s () |> ignore
            w <- w + 1
        igcTxReclaim s ()
        s.igcStMode <- 0
        igcW s regRctl rctl
        s.igcTxCount <- tx0
        s.igcTsoSegs <- tso0
        igcStReport s segs

// ============================================================================
// Interrupt vectors and wakeup code are owned by the runtime.
// ============================================================================

// EIMS/EICR bits: queue vectors, then "other"
let igcQueueBits (s: IgcState) () = (1 <<< s.igcNq) - 1
let igcOtherBit (s: IgcState) () = 1 <<< s.igcNq
let igcIvarRx (s: IgcState) (q: int) = if q < s.igcNq then q ||| ivarValid else 0

let igcSetupMsix (s: IgcState) =
    // Vectors 0..igcNq-1: RX queue q (TX queue 0 shares vector 0); vector
    // igcNq: "other".  The queue vectors all enter one stub: the driver is
    // one proc and drains every queue on any queue interrupt.
    let mutable v = 0
    while v < s.igcNq do
        msixSetVector s.device v (irqWaitVector s.queueIrq) bspLapicId
        igcW s (regEitr v) (196 <<< 2)
        v <- v + 1
    msixSetVector s.device s.igcNq (irqWaitVector s.otherIrq) bspLapicId
    igcW s regGpie (gpieMsixMode ||| (1 <<< gpiePbaBit) ||| gpieEiame ||| gpieNsicr)
    // IVAR(n): RX 2n bits 7:0, TX 2n bits 15:8, RX 2n+1 bits 23:16, TX 2n+1 bits 31:24
    igcW s regIvar0 ((0 ||| ivarValid) ||| ((0 ||| ivarValid) <<< 8) ||| (igcIvarRx s 1 <<< 16))
    igcW s (regIvar0 + 4) (igcIvarRx s 2 ||| (igcIvarRx s 3 <<< 16))
    igcW s regIvarMisc ((s.igcNq ||| ivarValid) <<< 8)
    igcW s regEiac (igcQueueBits s () ||| igcOtherBit s ())   // auto-clear all vectors (Linux: eims_enable_mask)
    igcW s regEiam (igcQueueBits s () ||| igcOtherBit s ())
    s.igcIrqMode <- 2

// fw_cfg opt/fsc/igc_irq: highest interrupt mode to use (0 = INTx/poll,
// 1 = MSI, 2 = MSI-X, the default), like Linux pci=nomsi. A test knob.
let igcCfgDigit (name: string) (dflt: int) =
    let key = fwcfgFind name
    if key = 0 then dflt
    else
        fwcfgSel key
        let c = fwcfgByte ()
        if c >= 48 && c <= 57 then c - 48 else dflt

let igcSetupIrq (s: IgcState) irqMode =
    if s.igcNq > 1 && msixOn s.device then igcSetupMsix s
    elif irqMode >= 1 && msiProgram s.device (irqWaitVector s.queueIrq) bspLapicId then
        pciIntxDisable s.device
        s.igcIrqMode <- 1

// Causes used with a single MSI / INTx vector
let igcImsLegacy = icrRxt0 ||| icrTxdw ||| icrLsc ||| icrRxdmt0 ||| icrDrsta

// Unmask what the driver handles
let igcEnableIrqs (s: IgcState) () =
    if s.igcIrqMode = 2 then
        igcW s regIms (icrLsc ||| icrDoutsync ||| icrDrsta)
        igcW s regEims (igcQueueBits s () ||| igcOtherBit s ())
    elif s.igcIrqMode = 1 || s.igcIrqMode = 3 then
        igcW s regIms igcImsLegacy
    igcFlush s ()

// ============================================================================
// Bring-up (in the driver process) and the driver loop
// ============================================================================

let igcPutIrqMode (s: IgcState) () =
    if s.igcIrqMode = 2 then
        putS "msix vectors="
        putd (s.igcNq + 1)
        putS " rxq="
        putd s.igcNq
    elif s.igcIrqMode = 1 then putS "msi"
    elif s.igcIrqMode = 3 then putS "intx"
    else putS "poll"

// RSS needs a vector per queue: igcMaxQ RX queues with MSI-X (and the
// igc_irq limit allowing it), else one.  Decided before registering.
let igcPlanQueues (s: IgcState) irqMode =
    if msixCount s.device > igcMaxQ && irqMode >= 2 then s.igcNq <- igcMaxQ else s.igcNq <- 1
    s.igcCaps <- if s.igcNq > 1 then igcCapsBase ||| ndCapRss else igcCapsBase
    s.igcFeatures <- s.igcCaps

// Announce the device as soon as the MAC is known (the stack's client
// waits for registrations; link and IRQ setup take a while)
let igcRegister port (s: IgcState) =
    let bdf = (bdfBus s.device <<< 8) ||| (bdfDev s.device <<< 3) ||| bdfFn s.device
    let macLo = int (s.igcMac &&& 0xFFFFFFFFL)
    let macHi = int ((s.igcMac >>> 32) &&& 0xFFFFL)
    ndDrvRegisterQ port ndKindIgc s.igcCaps 1500 bdf macLo macHi s.igcTxRing s.igcRxRing s.igcCtlRing s.igcEvtRing s.igcNq = 1

let igcInit port (s: IgcState) limit selfTest =
    putS "[I226] probe "
    igcPutBdf s ()
    putS " 8086:"
    putx16 (pciRd16 s.device 2<regoff>)
    nl ()
    pciEnable s.device true false true
    igcReset s ()
    if not s.igcFailed then igcReadMac s ()
    if s.igcMac = 0L || s.igcMac &&& 1L <> 0L then
        putS "[I226] no valid station address\n"
        0
    else
        putS "[I226] MAC "
        igcPutMac s ()
        nl ()
        igcPlanQueues s limit
        let n = igcReserveRx s
        if n <> s.igcNq * igcRingSize || not (igcRegister port s) then
            for i in 0 .. n - 1 do bufRelease (igcMapGet (igcRxM s (i / igcRingSize) (i % igcRingSize)))
            putS "[I226] queue allocation or registration failed\n"
            0
        else
            igcW s regCtrlExt (igcR s regCtrlExt ||| ctrlExtDrvLoad)
            igcPhyReset s ()
            igcSetupLink s ()
            igcSetupIrq s limit
            igcSetupTx s ()
            igcSetupRx s ()
            if selfTest then igcSelfTest s ()
            igcEnableIrqs s ()
            putS "[I226] irq "
            igcPutIrqMode s ()
            putS " rx/tx ring "
            putd igcRingSize
            nl ()
            1

// Linux igc_reset_task: keep the registered endpoint and IRQ routes, but
// reconstruct all MAC state. Do not recycle anything until DMA is drained.
let private igcRecover (s: IgcState) =
    igcReset s ()
    if not s.igcFailed then
        dmaRmb ()
        while s.igcTxClean <> s.igcTxTail do
            let m = igcTxM s s.igcTxClean
            let h = igcMapGet m
            if h <> 0 then
                bufRelease h
                igcMapSet m 0
                s.igcTxDrops <- s.igcTxDrops + 1
            s.igcTxClean <- (s.igcTxClean + 1) % igcRingSize
        s.igcTxDeadline <- deadlineNever
        s.igcWdSeen <- 0
        if s.igcFault = -2 then s.igcFault <- 0
        igcW s regCtrlExt (igcR s regCtrlExt ||| ctrlExtDrvLoad)
        igcW s (regRal 0) (int s.igcMac)
        igcW s (regRah 0) (int (s.igcMac >>> 32) ||| (1 <<< rahAvBit))
        igcW s regCtrl (igcR s regCtrl ||| ctrlSlu)
        if s.igcIrqMode = 2 then igcSetupMsix s
        elif s.igcIrqMode = 3 then igcW s regGpie gpieNsicr
        igcSetupTx s ()
        igcSetupRx s ()
        igcEnableIrqs s ()
        putS "[I226] MAC recovered\n"
    igcCheckLink s ()

// The "other" cause (link change, ...) in MSI-X mode; any cause in MSI mode
let igcHandleOther (s: IgcState) () =
    let icr = igcR s regIcr
    if icr &&& icrDrsta <> 0 then igcRecover s
    else
        if icr &&& icrLsc <> 0 then igcCheckLink s ()
        if s.igcIrqMode = 2 then igcW s regEims (igcOtherBit s ())

// Interrupt ordering (edge-triggered MSI/MSI-X: an event that races the ack
// must not be lost). Every mode acks BEFORE it drains and unmasks AFTER:
//   MSI-X  the vector fires with EIAC (EICR auto-cleared) and EIAM (vector
//          auto-masked); drain; EIMS re-enables. A cause that arrives while
//          masked stays latched in EICR and fires on the EIMS write.
//   MSI    ICR read (ack, deasserts) first, then drain: a cause after the
//          read is a new 0 -> 1 assertion and sends a new message.
//   INTx   the ISR masks (IMC = all); ICR read; drain; IMS rewrite: a cause
//          latched meanwhile asserts the line again.
// The watchdog (igcWdTick) checks that nothing slips through anyway.
let igcUnmask (s: IgcState) () =
    s.igcServices <- s.igcServices + 1
    if s.igcFault = 1 && s.igcServices = 20 && s.igcIrqMode >= 2 then
        putS "[I226] fault: dropping one unmask (opt/fsc/igc_fault)\n"
    else
        if s.igcIrqMode = 2 then igcW s regEims (igcQueueBits s ())
        if s.igcIrqMode = 3 then igcW s regIms igcImsLegacy     // the ISR masked everything

let igcService (s: IgcState) () =
    if s.igcIrqMode <> 2 then igcHandleOther s ()
    if not s.igcFailed then
        igcRxPoll s () |> ignore
        igcTxPump s ()
        igcUnmask s ()

// Lost-interrupt watchdog (interrupt modes). Only an interrupt drains RX
// and unmasks; other wakes (TX buffers, client requests) just pump TX, so
// a missing interrupt cannot hide behind unrelated traffic. Every 100 ms
// the watchdog looks for work the hardware completed (RX DD at the next
// slot, DD on the last TX descriptor not yet reclaimed). Work pending on
// two ticks in a row with no interrupt in between was never signalled:
// count it, warn, service it. (One tick is not proof: the interrupt may
// be in flight or EITR-deferred.)
let igcWorkPending (s: IgcState) () =
    let mutable rx = 0
    let mutable q = 0
    while q < s.igcNq do
        rx <- rx ||| (kRd32 (igcRxD s q (igcRxNextGet s q)) 8<bytes> &&& rxdStatDd)
        q <- q + 1
    let last = (s.igcTxTail - 1 + igcRingSize) % igcRingSize
    let tx = if s.igcTxClean <> s.igcTxTail then kRd32 (igcTxD s last) 12<bytes> &&& txdStatDd else 0
    if rx <> 0 || tx <> 0 then 1 else 0

let igcWdLost (s: IgcState) () =
    s.igcLost <- s.igcLost + 1
    putS "[I226] warn: lost interrupt (work pending, no interrupt for 100 ms) lost="
    putd s.igcLost
    nl ()
    s.igcWdSeen <- 0
    igcService s ()

let igcWdTick (s: IgcState) () =
    igcCheckLink s ()
    if s.igcIrqMode = 0 || igcWorkPending s () = 0 then s.igcWdSeen <- 0
    elif s.igcWdSeen = 1 && s.igcWdIrqs = s.igcIrqs then igcWdLost s ()
    else
        s.igcWdSeen <- 1
        s.igcWdIrqs <- s.igcIrqs
    // A queue that never wrote DD is a TX hang, not a lost interrupt.
    // Do not reset while the link partner has paused transmission.
    if s.igcTxClean = s.igcTxTail || igcR s regStatus &&& statusTxoff <> 0 then
        s.igcTxDeadline <- deadlineNever
    elif deadlineIsNever s.igcTxDeadline then
        s.igcTxDeadline <- deadlineInMs (if s.igcLinkMbps = 10 then 16000L<ms> else 1000L<ms>)
    elif not s.igcFailed && deadlinePassed s.igcTxDeadline then
        igcTxReclaim s ()
        if not (deadlineIsNever s.igcTxDeadline) then
            igcRecover s
            if not s.igcFailed then igcTxPump s ()

// No MSI/MSI-X: route INTx through the IOAPIC from the ACPI _PRT
// (pciIrqRoute, track P's ACPI service; must run in a proc). Falls back to
// polling when there is no pin, no route or no IOAPIC.
let igcSetupIntx acpi (s: IgcState) =
    let pin = pciRd8 s.device 0x3D<regoff>
    let r = if pin >= 1 && pin <= 4 then pciIrqRoute acpi (bdfBus s.device) (bdfDev s.device) pin else -1
    if r < 0 then putS "[I226] irq intx: no route, polling\n"
    else
        let gsi = r &&& 0xFFFFFF
        let low = (r >>> 24) &&& 1
        let level = (r >>> 25) &&& 1
        irqWaitMask s.queueIrq s.igcBar (regImc * 1<regoff>) (-1)
        if ioapicRouteGsi gsi (int (irqWaitVector s.queueIrq)) bspLapicId low level = 1 then
            // ICR clears on read only while the interrupt is asserted, unless
            // GPIE.NSICR: the ISR has masked it (IMC) by the time we read ICR.
            igcW s regGpie (igcR s regGpie ||| gpieNsicr)
            pciWr16 s.device 4<regoff> (pciRd16 s.device 4<regoff> &&& ~~~0x400)
            s.igcIrqMode <- 3
            igcEnableIrqs s ()
            putS "[I226] irq intx pin="
            putc (64 + pin)
            putS " gsi="
            putd gsi
            if level = 1 then putS " level" else putS " edge"
            if low = 1 then putS " active-low\n" else putS " active-high\n"
        else putS "[I226] irq intx: gsi not on the IOAPIC, polling\n"

// Wait for work. Interrupt modes block in an untimed sync (link changes
// arrive as the LSC interrupt); polling mode never blocks, it yields.
// Result: 1 = queue interrupt / poll pass, 2 = "other" interrupt (MSI-X),
// <= igcCtlTag = a client request (word = igcCtlTag - r), else (> 2) a TX
// buffer taken from the TX ring; NOT_READY (-1) = watchdog tick. Control
// words are small and non-negative, so the negative encoding fits a 32-bit
// int. The event is built once by the caller: the hot loop allocates
// nothing, so the driver heap stays idle. The Wrap only tags (pure).
let igcCtlTag = -16

let igcWaitEvent (s: IgcState) (tx: bool) =
    let ctl = Wrap(Recv s.igcCtlRing, fun v -> igcCtlTag - v)
    let work = if tx then Choose(ctl, Recv s.igcTxRing) else ctl
    let rest = if s.igcIrqMode = 2 then Choose(Wrap(WaitIrq s.otherIrq, fun _ -> 2), work) else work
    Choose(WaitIrq s.queueIrq, rest)

let igcWait (s: IgcState) (evt: Event) (limit: Deadline) =
    if s.igcIrqMode > 0 then syncUntil evt limit
    else
        let c = ringTryRead s.igcCtlRing
        if c >= 0 then igcCtlTag - c
        else
            let b = if s.igcTxPending = 0 then ringTryRead s.igcTxRing else 0
            if b > 0 then b
            else
                yieldProc ()
                1

// Control words from the stack: (op <<< 24) ||| arg
let igcSetPromisc (s: IgcState) (on: int) =
    let v = igcR s regRctl
    s.igcPromisc <- if on = 1 then rctlUpe ||| rctlMpe else 0
    igcW s regRctl ((v &&& ~~~(rctlUpe ||| rctlMpe)) ||| s.igcPromisc)

// Multicast hash (12 bits, MO = 0): MTA[hash >> 5] bit (hash & 31)
let igcMcAdd (s: IgcState) (hash: int) =
    let m = (hash >>> 5) &&& 0x7F
    s.igcMulticast.[m] <- s.igcMulticast.[m] ||| (1 <<< (hash &&& 31))
    igcW s (regMta + m * 4) s.igcMulticast.[m]

let igcSetMtu (mtu: int) =
    if mtu > 1500 then
        putS "[I226] mtu "
        putd mtu
        putS " not supported (2 KiB buffers): keeping 1500\n"

// ethtool -K: the stack decides the TX offloads (it reads the mask back
// from STATS); RX csum / hash are reported only while enabled.
let igcSetFeatures (s: IgcState) (mask: int) =
    s.igcFeatures <- mask &&& s.igcCaps
    igcSendStats s ()

let igcOnCtl (s: IgcState) (r: int) =
    let op = (r >>> 24) &&& 0xFF
    let arg = r &&& 0xFFFFFF
    if op = ndCtlStats then igcSendStats s ()
    if op = ndCtlPromisc then igcSetPromisc s arg
    if op = ndCtlMcAdd then igcMcAdd s arg
    if op = ndCtlMtu then igcSetMtu arg
    if op = ndCtlFeatures then igcSetFeatures s arg

let igcLoop acpi (s: IgcState) =
    if s.igcIrqMode = 0 then igcSetupIntx acpi s
    let evt = igcWaitEvent s true
    let busy = igcWaitEvent s false
    igcCheckLink s ()
    putS "[I226] driver running\n"
    let mutable nextWatchdog = deadlineInMs 100L<ms>
    if s.igcFault = 3 then
        putS "[I226] fault: asserting DRSTA\n"
        igcW s regIcs icrDrsta
    while not s.igcFailed do
        let r = igcWait s (if s.igcTxPending = 0 then evt else busy) nextWatchdog
        if s.igcIrqMode <> 0 && (r = 1 || r = 2) then s.igcIrqs <- s.igcIrqs + 1
        if r = 2 then igcHandleOther s ()
        if r <= igcCtlTag then igcOnCtl s (igcCtlTag - r)
        if r > 2 && bufTake r = 1 then s.igcTxPending <- r
        if not s.igcFailed then
            if r = 1 || s.igcIrqMode = 0 then igcService s () else igcTxPump s ()
        if not s.igcFailed && deadlinePassed nextWatchdog then
            igcWdTick s ()
            nextWatchdog <- deadlineInMs 100L<ms>
    // Failed quiescence: pin DMA references, but keep answering the stack.
    if s.igcTxPending <> 0 then bufRelease s.igcTxPending
    let offline = Choose(Wrap(Recv s.igcCtlRing, fun v -> igcCtlTag - v), Recv s.igcTxRing)
    while true do
        let r = syncUntil offline (deadlineInMs 100L<ms>)
        if r > 0 && bufTake r = 1 then bufRelease r
        if r <= igcCtlTag then igcSendStats s ()
        if s.igcLinkUp <> 0 then igcCheckLink s ()

let private igcProc (port, acpi, (b: Bdf, limit, selfTest, fault)) =
    bufCapStrict ()
    let s =
        { igcTxRing = 0
          igcRxRing = 0
          igcCtlRing = 0
          igcEvtRing = 0
          igcMac = 0L
          igcLinkUp = 0
          igcLinkDowns = 0
          igcLinkMbps = 0
          device = b
          igcBar = barMap (pciBarOf b 0)
          igcIrqMode = 0
          queueIrq = irqWaitAlloc ()
          otherIrq = irqWaitAlloc ()
          igcRxDesc = dmaPagesTry 1<pages>
          igcTxDesc = dmaPagesTry 1<pages>
          igcMaps = pageAllocK ()
          igcNq = 1
          igcCaps = igcCapsBase
          igcFeatures = igcCapsBase
          igcTsoSegs = 0
          igcRxHashed = 0
          igcRxCsumOk = 0
          igcStMode = 0
          igcStGot = 0
          igcStBad = 0
          igcStQBad = 0
          igcTxTail = 0
          igcTxClean = 0
          igcRxCount = 0
          igcTxCount = 0
          igcRxDrops = 0
          igcTxFull = 0
          igcTxDrops = 0
          igcIrqs = 0
          igcLost = 0
          igcWdSeen = 0
          igcWdIrqs = 0
          igcFault = fault
          igcServices = 0
          igcTxPending = 0
          igcFailed = false
          igcTxDeadline = deadlineNever
          igcPromisc = 0
          igcMulticast = Array.zeroCreate 128
          discardQ = Array.zeroCreate igcMaxQ
          rxNextQ = Array.zeroCreate igcMaxQ }
    s.igcTxRing <- ringCreate 256
    s.igcRxRing <- ringCreate 256
    s.igcCtlRing <- ringCreate 16
    s.igcEvtRing <- ringCreate 16
    let rings = s.igcMaps <> kptrNull && dmaBufValid s.igcRxDesc && dmaBufValid s.igcTxDesc
    if s.igcTxRing <> 0 && s.igcRxRing <> 0 && s.igcCtlRing <> 0 && s.igcEvtRing <> 0 &&
       rings && igcInit port s limit selfTest = 1 then igcLoop acpi s
    else
        ndDrvFreeRings s.igcTxRing s.igcRxRing s.igcCtlRing s.igcEvtRing
        dmaFree s.igcTxDesc
        dmaFree s.igcRxDesc
        if s.igcMaps <> kptrNull then pageFreeK s.igcMaps

let igcBoot port acpi =
    let i = igcFind ()
    let entry =
        if i < 0 then None
        else Some (pciEntBdf i, min 2 (igcCfgDigit "opt/fsc/igc_irq" 2),
                   igcCfgDigit "opt/fsc/igc_selftest" 0 = 1, igcCfgDigit "opt/fsc/igc_fault" 0)
    let p = ndSpawnRouted "igc" port acpi entry igcProc
    if entry.IsSome && p = 0<pid> then kernelPanic "igc wiring"
