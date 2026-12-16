[<AutoOpen>]
module Igc

// ============================================================================
// Intel I225/I226 (igc) 2.5GbE driver.
//
// Register names: fakenic/regs/igc_regs.fs (shared with the emulated I226-V).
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

// Driver-private: everything below is touched only by the driver process.
let mutable igcTxRing = 0           // stack -> driver frames
let mutable igcRxRing = 0           // driver -> stack frames
let mutable igcCtlRing = 0          // stack -> driver control words
let mutable igcEvtRing = 0          // driver -> stack LINK / STATS
let mutable igcMac = 0L              // 48-bit: byte 0 in bits 7:0 .. byte 5 in bits 47:40
let mutable igcLinkUp = 0
let mutable igcLinkDowns = 0         // link up -> down transitions seen
let mutable igcLinkMbps = 0
let mutable igcFound = 0
let mutable igcBus = 0
let mutable igcDev = 0
let mutable igcFunc = 0
let mutable igcDevId = 0
let mutable igcBar : MmioBase = mmioOf 0L
let mutable igcIrqMode = 0          // 2 = MSI-X, 1 = MSI, 3 = INTx (IOAPIC), 0 = polling
let mutable igcStubPage : KPtr = kptrNull
let mutable igcFlagPage : KPtr = kptrNull // +0 queue flag, +16 other flag (WaitFlag words)
let mutable igcRxDesc : KPtr = kptrNull
let mutable igcTxDesc : KPtr = kptrNull
let mutable igcRxMap : KPtr = kptrNull  // buf handle per RX descriptor (hardware ref)
let mutable igcTxMap : KPtr = kptrNull  // buf handle per TX descriptor (0 = none / context)
let mutable igcRxNext = 0           // queue 0's next slot (= igcRxNextGet 0)
let mutable igcNq = 1                // RX queues in use (RSS over igcNq with MSI-X)
let mutable igcCaps = igcCapsBase
let mutable igcFeatures = igcCapsBase // cap bits in effect (ndCtlFeatures)
let mutable igcTsoSegs = 0
let mutable igcRxHashed = 0
let mutable igcRxCsumOk = 0
let mutable igcStMode = 0            // 1 = loopback self-test owns RX
let mutable igcStGot = 0
let mutable igcStBad = 0
let mutable igcStQBad = 0
let mutable igcTxTail = 0
let mutable igcTxClean = 0
let mutable igcRxCount = 0
let mutable igcTxCount = 0
let mutable igcRxDrops = 0
let mutable igcTxFull = 0
let mutable igcTxDrops = 0           // dropped while the link is down
let mutable igcIrqs = 0
let mutable igcLost = 0              // events the hardware never signalled
let mutable igcWdSeen = 0            // watchdog: work pending at the last quiet tick
let mutable igcWdIrqs = 0            // igcIrqs at that tick
let mutable igcFault = 0             // test knob opt/fsc/igc_fault: 1 = drop one unmask
let mutable igcServices = 0

let igcRingSize = 64
let igcVecQueue = 0x58
let igcVecOther = 0x59

// Registers are 32-bit; callers only test bits, so the sign of bit 31 does
// not matter (int is 32-bit under the int32 model).
let igcR (off: int) = mmioRd32 igcBar off
let igcW (off: int) (v: int) = mmioWr32 igcBar off v
// 64-bit bus/kernel address -> the low / high 32-bit register halves
let igcLo32 (a: int64) = int (a &&& 0xFFFFFFFFL)
let igcHi32 (a: int64) = int (a >>> 32)
let igcFlush () = igcR regStatus |> ignore
let bit31 = 1 <<< 31

let igcSendStats () =
    ndDrvStatsX igcEvtRing igcRxCount igcTxCount igcRxDrops igcTxDrops igcIrqs igcLost
                igcTsoSegs igcRxHashed igcRxCsumOk igcFeatures |> ignore

// Queue q's descriptor ring / buf map (queues share one page each:
// 64 x 16-byte descriptors = 1 KiB, 64 x 8-byte handles = 512 B)
let igcRxD (q: int) (i: int) : KPtr = kAdd igcRxDesc ((q * 1024 + i * 16) * 1<bytes>)
let igcRxM (q: int) (i: int) : KPtr = kAdd igcRxMap ((q * 512 + i * 8) * 1<bytes>)
// Next RX slot per queue: raw words in the slot-map page after the 4 queues'
// maps (+2048 + q*8), not a module-level array (RC.md 9.3: no F# heap
// tables reached from the driver proc).
let igcRxNextAt (q: int) : KPtr = kAdd igcRxMap ((2048 + q * 8) * 1<bytes>)
let igcRxNextGet (q: int) = kRd32 (igcRxNextAt q) 0<bytes>
let igcRxNextSet (q: int) (v: int) = kWr32 (igcRxNextAt q) 0<bytes> v
let igcTxD (i: int) : KPtr = kAdd igcTxDesc ((i * 16) * 1<bytes>)
let igcTxM (i: int) : KPtr = kAdd igcTxMap ((i * 8) * 1<bytes>)
// buf handle held by a descriptor slot (0 = none)
let igcMapGet (m: KPtr) = int (kRd64 m 0<bytes>)
let igcMapSet (m: KPtr) (buf: int) = kWr64 m 0<bytes> (int64 buf)
// a netdev buf's frame: kernel pointer and bus address
// zero `bytes` (a multiple of 8) of raw kernel memory
let igcZero (k: KPtr) (bytes: int) =
    let mutable off = 0
    while off < bytes do
        kWr64 k (off * 1<bytes>) 0L
        off <- off + 8

let igcFrameK (buf: int) : KPtr = kptrOf (int64 (ndFrame buf))
let igcFrameDma (buf: int) : DmaAddr = dmaOfKva (igcFrameK buf)

let igcIsId (did: int) =
    if did = 0x125C || did = 0x125B || did = 0x125D || did = 0x125F || did = 0x3102 || did = 0x5503 then 1
    elif did = 0x15F2 || did = 0x15F3 || did = 0x15F7 || did = 0x15F8 || did = 0x15FD then 1
    elif did = 0x0D9F || did = 0x3100 || did = 0x3101 || did = 0x5502 || did = 0x125E then 1
    else 0

let igcPutBdf () =
    putx8 igcBus; putc 58; putx8 igcDev; putc 46; putd igcFunc

let igcPutMac () =
    let mutable i = 0
    while i < 6 do
        putx8 (igcMacByte igcMac i)
        if i < 5 then putc 58
        i <- i + 1

// ============================================================================
// PCI discovery (every bus: real boards put the NIC behind a root port)
// ============================================================================

let igcProbeFn (bus: int) (dev: int) (func: int) =
    let id = pciRead32 bus dev func 0
    if (id &&& 0xFFFF) = 0x8086 && igcFound = 0 then
        let did = (id >>> 16) &&& 0xFFFF
        if igcIsId did = 1 then
            igcBus <- bus
            igcDev <- dev
            igcFunc <- func
            igcDevId <- did
            igcFound <- 1

let igcScanDev (bus: int) (dev: int) =
    let id = pciRead32 bus dev 0 0
    if (id &&& 0xFFFF) <> 0xFFFF then
        igcProbeFn bus dev 0
        let hdr = pciRead8 bus dev 0 0x0E
        if hdr &&& 0x80 <> 0 then
            let mutable f = 1
            while f < 8 do
                igcProbeFn bus dev f
                f <- f + 1

let igcFind () =
    let lastBus = if pciEcamBase <> 0 && pciEcamBusEnd > 0 then pciEcamBusEnd else 255
    let mutable bus = 0
    while bus <= lastBus && igcFound = 0 do
        let mutable dev = 0
        while dev < 32 do
            igcScanDev bus dev
            dev <- dev + 1
        bus <- bus + 1
    igcFound

// Memory BAR base (32- or 64-bit)
let igcBarBase (idx: int) : int64 =
    let off = 0x10 + idx * 4
    let raw = pciRead32 igcBus igcDev igcFunc off
    let lo = int64 raw &&& 0xFFFFFFF0L
    if (raw &&& 6) = 4 then
        let hi = int64 (pciRead32 igcBus igcDev igcFunc (off + 4)) &&& 0xFFFFFFFFL
        (hi <<< 32) ||| lo
    else lo

let igcMapRange (start: int64) (bytes: int) =
    let mutable a = start
    while a < start + int64 bytes do
        pageMapIdentity4k (int a) |> ignore
        a <- a + 4096L

// ============================================================================
// Semaphores (SWSM + SW_FW_SYNC) and PHY access through MDIC
// ============================================================================

let igcGetHwSem () =
    // SMBI: reading SWSM sets it when it was clear (read-to-acquire)
    let mutable ok = 0
    let mutable i = 0
    while ok = 0 && i < 2000 do
        if igcR regSwsm &&& swsmSmbi = 0 then ok <- 1
        else
            delayUs 50
            i <- i + 1
    if ok = 1 then
        igcW regSwsm (igcR regSwsm ||| swsmSwesmbi)
        if igcR regSwsm &&& swsmSwesmbi = 0 then ok <- 0
    ok

let igcPutHwSem () =
    igcW regSwsm (igcR regSwsm &&& ~~~(swsmSmbi ||| swsmSwesmbi))

// mask: SW bit; firmware's bit is mask << 16
let igcAcquireSwFw (mask: int) =
    let mutable got = 0
    let mutable tries = 0
    while got = 0 && tries < 200 do
        if igcGetHwSem () = 1 then
            let sync = igcR regSwFwSync
            if sync &&& (mask ||| (mask <<< 16)) = 0 then
                igcW regSwFwSync (sync ||| mask)
                got <- 1
            igcPutHwSem ()
        if got = 0 then
            delayUs 5000
            tries <- tries + 1
    got

let igcReleaseSwFw (mask: int) =
    if igcGetHwSem () = 1 then
        igcW regSwFwSync (igcR regSwFwSync &&& ~~~mask)
        igcPutHwSem ()

// -1 on error
let igcMdicWait () =
    let mutable v = 0
    let mutable i = 0
    let mutable done_ = 0
    while done_ = 0 && i < 1920 do
        delayUs 50
        v <- igcR regMdic
        if v &&& mdicReady <> 0 then done_ <- 1
        i <- i + 1
    if done_ = 0 then -1
    elif v &&& mdicError <> 0 then -1
    else v &&& 0xFFFF

let igcPhyRead (reg: int) =
    igcW regMdic ((reg <<< mdicRegShift) ||| mdicOpRead)
    igcMdicWait ()

let igcPhyWrite (reg: int) (v: int) =
    igcW regMdic ((v &&& 0xFFFF) ||| (reg <<< mdicRegShift) ||| mdicOpWrite)
    igcMdicWait ()

// MMD access through registers 13/14 (IEEE 802.3 clause 22 annex 22D)
let igcMmdWrite (devad: int) (reg: int) (v: int) =
    igcPhyWrite phyMmdCtrl devad |> ignore
    igcPhyWrite phyMmdData reg |> ignore
    igcPhyWrite phyMmdCtrl (mmdCtrlFuncData ||| devad) |> ignore
    igcPhyWrite phyMmdData v

let igcMmdRead (devad: int) (reg: int) =
    igcPhyWrite phyMmdCtrl devad |> ignore
    igcPhyWrite phyMmdData reg |> ignore
    igcPhyWrite phyMmdCtrl (mmdCtrlFuncData ||| devad) |> ignore
    igcPhyRead phyMmdData

// ============================================================================
// Reset, NVM / MAC
// ============================================================================

let igcWaitAutoRead () =
    let mutable i = 0
    while i < 100 && (igcR regEecd &&& eecdAutoRd) = 0 do
        delayUs 1000
        i <- i + 1
    if igcR regEecd &&& eecdAutoRd = 0 then putS "[I226] warn: NVM auto-read timeout\n"

let igcReset () =
    // Stop bus mastering first (GIO master disable handshake)
    igcW regCtrl (igcR regCtrl ||| ctrlGioMasterDisable)
    let mutable i = 0
    while i < 800 && (igcR regStatus &&& statusGioMasterEnable) <> 0 do
        delayUs 100
        i <- i + 1
    igcW regImc (0x7FFFFFFF ||| bit31)
    igcW regRctl 0
    igcW regTctl tctlPsp
    igcFlush ()
    delayUs 10000
    igcW regCtrl (igcR regCtrl ||| ctrlRst)
    delayUs 1000
    igcWaitAutoRead ()
    igcW regImc (0x7FFFFFFF ||| bit31)
    igcR regIcr |> ignore

let igcNvmRead (word: int) =
    igcW regEerd ((word <<< nvmRwAddrShift) ||| nvmRwStart)
    let mutable v = 0
    let mutable i = 0
    while i < 100000 && (v &&& nvmRwDone) = 0 do
        v <- igcR regEerd
        i <- i + 1
    (v >>> nvmRwDataShift) &&& 0xFFFF

let igcReadMac () =
    let ral = igcR (regRal 0)
    let rah = igcR (regRah 0)
    if (rah &&& (1 <<< rahAvBit)) <> 0 && (ral ||| (rah &&& 0xFFFF)) <> 0 then
        igcMac <- (int64 ral &&& 0xFFFFFFFFL) ||| (int64 (rah &&& 0xFFFF) <<< 32)
    else
        // no valid receive address yet: take it from the NVM
        let w0 = igcNvmRead 0 &&& 0xFFFF
        let w1 = igcNvmRead 1 &&& 0xFFFF
        let w2 = igcNvmRead 2 &&& 0xFFFF
        igcMac <- int64 w0 ||| (int64 w1 <<< 16) ||| (int64 w2 <<< 32)
        igcW (regRal 0) (w0 ||| (w1 <<< 16))
        igcW (regRah 0) (w2 ||| (1 <<< rahAvBit))

// ============================================================================
// PHY / link
// ============================================================================

let igcPhyReset () =
    if igcAcquireSwFw swfwPhy0Sm = 1 then
        igcW regCtrl (igcR regCtrl ||| (1 <<< ctrlPhyRstBit))
        igcFlush ()
        delayUs 100
        igcW regCtrl (igcR regCtrl &&& ~~~(1 <<< ctrlPhyRstBit))
        igcFlush ()
        let mutable i = 0
        while i < 100 && (igcR regPhpm &&& phpmRstComp) = 0 do
            delayUs 100
            i <- i + 1
        igcReleaseSwFw swfwPhy0Sm
        delayUs 1000

// Advertise 10/100/1000/2500 full (+half 10/100) with pause, restart autoneg.
let igcSetupLink () =
    igcW regCtrl ((igcR regCtrl ||| ctrlSlu) &&& ~~~(ctrlFrcspd ||| ctrlFrcdpx))
    if igcAcquireSwFw swfwPhy0Sm = 1 then
        let id1 = igcPhyRead phyId1
        let id2 = igcPhyRead phyId2
        putS "[I226] phy id="
        putx32 (((id1 &&& 0xFFFF) <<< 16) ||| (id2 &&& 0xFFFF))
        nl ()
        igcPhyWrite phyAnar (0x01 ||| anar10Hd ||| anar10Fd ||| anar100Hd ||| anar100Fd ||| anarPause ||| anarAsmDir) |> ignore
        igcPhyWrite phyGbcr gbcr1000Fd |> ignore
        let mg = igcMmdRead mmdAn mmdAnMgbtCtrl
        if mg >= 0 then igcMmdWrite mmdAn mmdAnMgbtCtrl (mg ||| mgbtCtrl2500Fd) |> ignore
        let bmcr = igcPhyRead phyBmcr
        if bmcr >= 0 then igcPhyWrite phyBmcr (bmcr ||| bmcrAnEnable ||| bmcrAnRestart) |> ignore
        igcReleaseSwFw swfwPhy0Sm
    else putS "[I226] warn: PHY semaphore busy\n"

let igcSpeedOf (st: int) =
    if st &&& statusSpeed2500 <> 0 then 2500
    elif st &&& statusSpeed1000 <> 0 then 1000
    elif st &&& statusSpeed100 <> 0 then 100
    else 10

let igcCheckLink () =
    let st = igcR regStatus
    let up = if st &&& statusLu <> 0 then 1 else 0
    if up <> igcLinkUp then
        igcLinkUp <- up
        if up = 1 then
            igcLinkMbps <- igcSpeedOf st
            putS "[I226] link up "
            putd igcLinkMbps
            putS " Mbps "
            if st &&& statusFd <> 0 then putS "full" else putS "half"
            putS " duplex\n"
        else
            igcLinkMbps <- 0
            igcLinkDowns <- igcLinkDowns + 1
            putS "[I226] link down\n"
        ndDrvLink igcEvtRing igcLinkUp igcLinkMbps |> ignore

// ============================================================================
// Rings
// ============================================================================

// Read-format RX descriptor for slot i of queue q with a fresh buffer
let igcRxArm (q: int) (i: int) =
    let buf = ndBufAlloc ()
    igcMapSet (igcRxM q i) buf
    let d = igcRxD q i
    if buf <> 0 then
        kWr64 d 0<bytes> (dmaRaw (igcFrameDma buf))
        kWr64 d 8<bytes> 0L
    else
        kWr64 d 0<bytes> 0L
        kWr64 d 8<bytes> 0L
    buf

let igcSetupRxQueue (q: int) =
    let mutable i = 0
    while i < igcRingSize do
        igcRxArm q i |> ignore
        i <- i + 1
    igcRxNextSet q 0
    let ring = igcRxD q 0
    igcW (regRxdctl q) 0
    let bus = dmaRaw (dmaOfKva ring)
    igcW (regRdbal q) (igcLo32 bus)
    igcW (regRdbah q) (igcHi32 bus)
    igcW (regRdlen q) (igcRingSize * 16)
    igcW (regSrrctl q) (2 ||| srrctlDesctypeAdvOnebuf)     // 2 KiB buffers, advanced one-buffer
    igcW (regRdh q) 0
    igcW (regRdt q) 0
    igcW (regRxdctl q) (8 ||| (8 <<< 8) ||| (4 <<< 16) ||| rxdctlEnable)
    let mutable w = 0
    while w < 100 && (igcR (regRxdctl q) &&& rxdctlEnable) = 0 do
        delayUs 100
        w <- w + 1
    igcW (regRdt q) (igcRingSize - 1)

// RSS (Linux igc_setup_mrqc): Toeplitz key, the 128-entry redirection
// table spread over the queues, hash fields; RXCSUM.PCSD puts the hash in
// the write-back instead of the fragment checksum.
let igcRetaQueue (idx: int) = idx % igcNq

let igcSetupRss () =
    // Toeplitz key (Linux igc's default), RSSRK words 0..9 (raw 32-bit bits)
    igcW (regRssrk 0) 0xda565a6d
    igcW (regRssrk 1) 0xc20e5b25
    igcW (regRssrk 2) 0x3d256741
    igcW (regRssrk 3) 0xb08fa343
    igcW (regRssrk 4) 0xcb2bcad0
    igcW (regRssrk 5) 0xb4307bae
    igcW (regRssrk 6) 0xa32dcb77
    igcW (regRssrk 7) 0x0cf23080
    igcW (regRssrk 8) 0x3bb7426a
    igcW (regRssrk 9) 0xfa01acbe
    let mutable r = 0
    while r < 32 do
        let e = r * 4
        igcW (regReta r) (igcRetaQueue e ||| (igcRetaQueue (e + 1) <<< 8) ||| (igcRetaQueue (e + 2) <<< 16) ||| (igcRetaQueue (e + 3) <<< 24))
        r <- r + 1
    igcW regMrqc (mrqcEnableRss ||| mrqcFieldIpv4 ||| mrqcFieldIpv4Tcp ||| mrqcFieldIpv6 ||| mrqcFieldIpv6Tcp ||| mrqcFieldIpv6TcpEx)

let igcSetupRx () =
    igcRxDesc <- pageAllocContiguousK 1
    igcRxMap <- pageAllocContiguousK 1
    igcZero igcRxDesc 4096
    igcZero igcRxMap 4096
    // multicast table: nothing
    let mutable m = 0
    while m < 128 do
        igcW (regMta + m * 4) 0
        m <- m + 1
    if igcNq > 1 then
        igcSetupRss ()
        igcW regRxcsum (rxcsumIpofl ||| rxcsumTuofl ||| rxcsumPcsd)
    else
        igcW regMrqc 0
        igcW regRxcsum (rxcsumIpofl ||| rxcsumTuofl)
    let mutable q = 0
    while q < igcNq do
        igcSetupRxQueue q
        q <- q + 1
    igcRxNext <- 0
    igcW regRctl (rctlEn ||| rctlBam ||| rctlSecrc)

let igcSetupTx () =
    igcTxDesc <- pageAllocContiguousK 1
    igcTxMap <- pageAllocContiguousK 1
    igcZero igcTxDesc 4096
    igcZero igcTxMap 4096
    igcTxTail <- 0
    igcTxClean <- 0
    igcW (regTxdctl 0) 0
    let bus = dmaRaw (dmaOfKva igcTxDesc)
    igcW (regTdbal 0) (igcLo32 bus)
    igcW (regTdbah 0) (igcHi32 bus)
    igcW (regTdlen 0) (igcRingSize * 16)
    igcW (regTdh 0) 0
    igcW (regTdt 0) 0
    igcW (regTxdctl 0) (8 ||| (1 <<< 8) ||| txdctlEnable)
    let mutable w = 0
    while w < 100 && (igcR (regTxdctl 0) &&& txdctlEnable) = 0 do
        delayUs 100
        w <- w + 1
    igcW regTctl (tctlEn ||| tctlPsp ||| (15 <<< 4) ||| (0x3F <<< 12) ||| tctlRtlc)

// Free descriptors in the TX ring (one slot stays empty)
let igcTxFree () = (igcTxClean - igcTxTail - 1 + igcRingSize) % igcRingSize

// Release buffers whose packets completed.  A packet is a run of
// descriptors (context, data..., last data); only the last one carries RS
// and the buf handle (map 0 on the others), so DD is checked there.
let igcTxPktEnd (start: int) =
    let mutable i = start
    while i <> igcTxTail && igcMapGet (igcTxM i) = 0 do
        i <- (i + 1) % igcRingSize
    i

let igcTxReclaim () =
    let mutable go = 1
    while go = 1 && igcTxClean <> igcTxTail do
        let e = igcTxPktEnd igcTxClean
        if e = igcTxTail then go <- 0
        elif (kRd32 (igcTxD e) 12<bytes> &&& txdStatDd) = 0 then go <- 0
        else
            bufRelease (igcMapGet (igcTxM e))
            igcMapSet (igcTxM e) 0
            igcTxClean <- (e + 1) % igcRingSize

let igcTxPutCtx (vml: int) (tucmd: int) (mli: int) =
    let d = igcTxD igcTxTail
    kWr32 d 0<bytes> vml
    kWr32 d 4<bytes> 0
    kWr32 d 8<bytes> (txdDtypCtxt ||| txdCmdDext ||| tucmd)
    kWr32 d 12<bytes> mli
    igcMapSet (igcTxM igcTxTail) 0
    igcTxTail <- (igcTxTail + 1) % igcRingSize

// Context descriptor for checksum offload of an IPv4 frame; returns 1 if written
let igcTxContext (frame: KPtr) (flags: int) =
    let ethType = (kRd8 frame 12<bytes> <<< 8) ||| kRd8 frame 13<bytes>
    if ethType <> 0x0800 then 0
    else
        let ihl = (kRd8 frame 14<bytes> &&& 0x0F) * 4
        let proto = kRd8 frame 23<bytes>
        let mutable tucmd = txCtxTucmdIpv4
        if proto = 6 then tucmd <- tucmd ||| txCtxTucmdL4tTcp
        if proto = 17 then tucmd <- tucmd ||| txCtxTucmdL4tUdp
        igcTxPutCtx ((14 <<< txCtxMaclenShift) ||| ihl) tucmd 0
        1

// Data descriptors for len bytes at addr, cut at igcTxChunk (Linux
// IGC_MAX_DATA_PER_TXD); the first carries olinfo, the last EOP|RS + buf.
let igcTxChunk = 32768

let igcTxData (buf: int) (bus: DmaAddr) (len: int) (cmd: int) (olinfo: int) =
    let mutable off = 0
    while off < len do
        let n = if len - off > igcTxChunk then igcTxChunk else len - off
        let last = off + n >= len
        let d = igcTxD igcTxTail
        kWr64 d 0<bytes> (dmaRaw bus + int64 off)
        let c = txdDtypData ||| txdCmdDext ||| txdCmdIfcs ||| cmd ||| n
        kWr32 d 8<bytes> (if last then c ||| txdCmdEop ||| txdCmdRs else c)
        kWr32 d 12<bytes> (if off = 0 then olinfo else 0)
        igcMapSet (igcTxM igcTxTail) (if last then buf else 0)
        igcTxTail <- (igcTxTail + 1) % igcRingSize
        off <- off + n

// TSO (Linux igc_tso): context with MSS / L4LEN and the l2/l3 lengths from
// the buf's +12 offsets; data descriptors with TSE and PAYLEN = bytes after
// the headers.  The stack left the TCP checksum field = pseudo-header sum
// without the length; the hardware fixes IP length/id/checksum, sequence
// numbers, PSH/FIN (last) and CWR (first) per segment.
let igcTxTso (buf: int) =
    let frame = igcFrameK buf
    let len = ndLen buf
    let l3 = ndL3Off buf
    let l4 = ndL4Off buf
    let mss = ndAux buf &&& 0xFFFF
    let l4len = ((kRd8 frame ((l4 + 12) * 1<bytes>) >>> 4) &&& 0xF) * 4
    let hdr = l4 + l4len
    if mss = 0 || l3 = 0 || l4 <= l3 || hdr >= len then 0
    else
        igcTxPutCtx ((l3 <<< txCtxMaclenShift) ||| (l4 - l3)) (txCtxTucmdIpv4 ||| txCtxTucmdL4tTcp)
                    ((mss <<< txCtxMssShift) ||| (l4len <<< txCtxL4lenShift))
        let paylen = len - hdr
        igcTxData buf (igcFrameDma buf) len (1 <<< txdCmdTseBit) (txdPoptsIxsm ||| txdPoptsTxsm ||| (paylen <<< txdPaylenShift))
        igcTsoSegs <- igcTsoSegs + (paylen + mss - 1) / mss
        igcTxCount <- igcTxCount + 1
        1

// Descriptors a buf needs (context + data chunks)
let igcTxNeed (buf: int) = 1 + (ndLen buf + igcTxChunk - 1) / igcTxChunk

let igcTxPlain (buf: int) =
    let frame = igcFrameK buf
    let len = ndLen buf
    let flags = ndFlags buf &&& (ndfTxIpCsum ||| ndfTxL4Csum)
    let mutable popts = 0
    if flags <> 0 then
        if igcTxContext frame flags = 1 then
            if flags &&& 1 <> 0 then popts <- popts ||| txdPoptsIxsm
            if flags &&& 2 <> 0 then popts <- popts ||| txdPoptsTxsm
    igcTxData buf (igcFrameDma buf) len 0 (popts ||| (len <<< txdPaylenShift))
    igcTxCount <- igcTxCount + 1
    1

// Queue one frame; 0 = ring full (caller keeps the buffer).  A malformed
// TSO request is dropped (consumed, counted), never sent half-built.
let igcTxOne (buf: int) =
    igcTxReclaim ()
    if igcTxFree () < igcTxNeed buf then 0
    elif ndFlags buf &&& ndfTxTso = 0 then igcTxPlain buf
    elif igcTxTso buf = 1 then 1
    else
        putS "[I226] warn: bad TSO request dropped\n"
        igcTxDrops <- igcTxDrops + 1
        bufRelease buf
        1

// A buffer sync already took off the TX ring (waiting on Recv dequeues it)
let mutable igcTxPending = 0

let igcTxSendOrDrop (buf: int) =
    if igcLinkUp = 1 then
        if igcTxOne buf = 0 then
            igcTxPending <- buf
            0
        else 1
    else
        igcTxDrops <- igcTxDrops + 1
        bufRelease buf
        0

// Drain the stack's TX ring into the hardware ring
let igcTxPump () =
    let mutable n = 0
    let mutable go = 1
    if igcTxPending <> 0 then
        let b = igcTxPending
        igcTxPending <- 0
        n <- n + igcTxSendOrDrop b
        if igcTxPending <> 0 then go <- 0
    while go = 1 do
        if igcTxFree () < 2 then
            igcTxReclaim ()
        if igcTxFree () < 2 then
            igcTxFull <- igcTxFull + 1
            go <- 0
        else
            let buf = ringTryRead igcTxRing
            if buf <= 0 then go <- 0
            else n <- n + igcTxSendOrDrop buf
    if n > 0 then igcW (regTdt 0) igcTxTail
    igcTxReclaim ()

// RX write-back status -> NIC flag bits (only the offloads in effect, like
// Linux igc_rx_checksum / igc_rx_hash honouring NETIF_F_RXCSUM / RXHASH)
let igcRxFlags (st: int) =
    let mutable f = 0
    if igcFeatures &&& ndCapRxCsum <> 0 then
        if st &&& rxdStatIpcs <> 0 then f <- f ||| ndfRxIpOk
        if st &&& (rxdStatTcpcs ||| rxdStatUdpcs) <> 0 then f <- f ||| ndfRxL4Ok
        if st &&& rxdErrIpe <> 0 then f <- f ||| ndfRxIpBad
        if st &&& rxdErrL4e <> 0 then f <- f ||| ndfRxL4Bad
    f

// RSS type (write-back dword 0 bits 3:0) and hash (dword 1)
let igcRxHash (buf: int) (d: KPtr) (f: int) =
    let rssType = kRd32 d 0<bytes> &&& 0xF
    if igcNq > 1 && rssType <> 0 && igcFeatures &&& ndCapRss <> 0 then
        bufWr32 buf ndOffHash (kRd32 d 4<bytes>)
        igcRxHashed <- igcRxHashed + 1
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
let igcStQueueBad (q: int) (buf: int) (fl: int) =
    if igcNq <= 1 then 0
    elif fl &&& ndfRxHash = 0 then 1
    elif igcRetaQueue (bufRd32 buf ndOffHash &&& 0x7F) <> q then 1
    else 0

let igcStCheck (q: int) (buf: int) (len: int) (fl: int) =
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
    igcStQBad <- igcStQBad + igcStQueueBad q buf fl
    igcStGot <- igcStGot + 1
    igcStBad <- igcStBad + bad
    bufRelease buf

let igcRxOne (q: int) (i: int) (st: int) =
    let d = igcRxD q i
    let len = kRd16 d 12<bytes>
    let buf = igcMapGet (igcRxM q i)
    let good = (st &&& rxdStatEop) <> 0 && (st &&& (1 <<< rxdErrRxeBit)) = 0 && buf <> 0
    if good then
        ndSetLen buf len
        let fl = igcRxHash buf d (igcRxFlags st)
        ndSetFlags buf fl
        if igcStMode = 1 then igcStCheck q buf len fl
        else
            igcRxCount <- igcRxCount + 1
            if fl &&& ndfRxL4Ok <> 0 then igcRxCsumOk <- igcRxCsumOk + 1
            if ndDrvDeliver igcRxRing buf = 0 then igcRxDrops <- igcRxDrops + 1
    else
        igcRxDrops <- igcRxDrops + 1
        if buf <> 0 then bufRelease buf
    igcRxArm q i |> ignore

let igcRxPollQ (q: int) =
    let mutable n = 0
    let mutable go = 1
    let mutable nx = igcRxNextGet q
    while go = 1 do
        let st = kRd32 (igcRxD q nx) 8<bytes>
        if st &&& rxdStatDd = 0 then go <- 0
        else
            igcRxOne q nx st
            nx <- (nx + 1) % igcRingSize
            n <- n + 1
            if n >= igcRingSize then go <- 0
    igcRxNextSet q nx
    if n > 0 then
        igcW (regRdt q) ((nx - 1 + igcRingSize) % igcRingSize)
    n

let igcRxPoll () =
    let mutable n = 0
    let mutable q = 0
    while q < igcNq do
        n <- n + igcRxPollQ q
        q <- q + 1
    igcRxNext <- igcRxNextGet 0
    n

// ---- loopback self-test send side -------------------------------------------
let igcPut16be (f: KPtr) (off: int) (v: int) =
    kWr8 f (off * 1<bytes>) ((v >>> 8) &&& 0xFF)
    kWr8 f ((off + 1) * 1<bytes>) (v &&& 0xFF)

let igcPut32be (f: KPtr) (off: int) (v: int) =
    igcPut16be f off ((v >>> 16) &&& 0xFFFF)
    igcPut16be f (off + 2) (v &&& 0xFFFF)

let igcStMacTo (f: KPtr) (off: int) =
    let mutable i = 0
    while i < 6 do
        kWr8 f ((off + i) * 1<bytes>) (igcMacByte igcMac i)
        i <- i + 1

// IPv4/TCP super-frame from igcMac to itself, 10.99.0.1 -> 10.99.0.2
let igcStBuild (f: KPtr) =
    igcZero f 56
    igcStMacTo f 0
    igcStMacTo f 6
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

let igcStReport (segs: int) =
    if igcStGot = segs && igcStBad = 0 && igcStQBad = 0 then
        putS "[I226] selftest tso ok segs="
        putd segs
        putS " bytes="
        putd igcStPayload
        putS " rxq="
        putd igcNq
        nl ()
    else
        putS "[I226] FAIL: selftest tso got="
        putd igcStGot
        putS "/"
        putd segs
        putS " bad="
        putd igcStBad
        putS " badq="
        putd igcStQBad
        nl ()

// fw_cfg opt/fsc/igc_selftest=1: before interrupts are enabled, put the MAC
// in loopback, send one 40000-byte TSO super-frame and check the segments.
let igcSelfTest () =
    let h = bufAlloc ndTsoBufBytes
    if h = 0 then putS "[I226] FAIL: selftest tso: no buf\n"
    else
        igcStBuild (igcFrameK h)
        ndSetLen h (54 + igcStPayload)
        ndSetFlags h (ndfTxIpCsum ||| ndfTxL4Csum ||| ndfTxTso)
        ndSetAux h igcStMss
        ndSetHdrs h 14 34
        let rctl = igcR regRctl
        igcW regRctl (rctl ||| rctlLbmMac)
        igcStMode <- 1
        let segs = igcStSegs ()
        let tso0 = igcTsoSegs
        let tx0 = igcTxCount
        if igcTxOne h = 1 then igcW (regTdt 0) igcTxTail
        else bufRelease h
        let mutable w = 0
        while w < 2000 && igcStGot < segs do
            delayUs 100
            igcRxPoll () |> ignore
            w <- w + 1
        igcTxReclaim ()
        igcStMode <- 0
        igcW regRctl rctl
        igcTxCount <- tx0
        igcTsoSegs <- tso0
        igcStReport segs

// ============================================================================
// Interrupts: ISR stubs set a flag word and wake the waiting driver
// ============================================================================

// The wake is a lock cmpxchg SLEEPING(3) -> READY(1) on the waiter's state:
// a plain "state = READY" store could hit a proc that is already running
// (woken by another source, waiter not yet cleared) and let a second CPU
// dispatch it from a stale save area. The flag word persists, so a skipped
// wake is never lost: the proc's next sync sees the flag.
// byte k (little-endian) of a 64-bit address, for code patching
let igcByte (a: int64) (k: int) = int ((a >>> (8 * k)) &&& 0xFFL)

let igcWriteStub (stub: KPtr) (flag: KPtr) (flagVal: int) =
    let flagAddr = int64 flag                 // below 4 GiB: mov ecx, imm32
    let eoiAddr = 0xFEE000B0L
    let code = [| 0x50; 0x51; 0x52;                                   // push rax, rcx, rdx
                  0xB9; igcByte flagAddr 0; igcByte flagAddr 1; igcByte flagAddr 2; igcByte flagAddr 3;
                  0xC7; 0x01; flagVal; 0x00; 0x00; 0x00;              // mov dword [rcx], flagVal
                  0x8B; 0x41; 0x04;                                   // mov eax, [rcx+4]  (waiter state addr)
                  0x85; 0xC0;                                         // test eax, eax
                  0x74; 0x11;                                         // jz eoi
                  0x48; 0x89; 0xC2;                                   // mov rdx, rax
                  0xB8; 0x03; 0x00; 0x00; 0x00;                       // mov eax, PROC_SLEEPING
                  0xB9; 0x01; 0x00; 0x00; 0x00;                       // mov ecx, PROC_READY
                  0xF0; 0x0F; 0xB1; 0x0A;                             // lock cmpxchg [rdx], ecx
                  0xB9; igcByte eoiAddr 0; igcByte eoiAddr 1; igcByte eoiAddr 2; igcByte eoiAddr 3;
                  0x31; 0xC0;                                         // xor eax, eax
                  0x89; 0x01;                                         // mov [rcx], eax  (EOI)
                  0x5A; 0x59; 0x58;                                   // pop rdx, rcx, rax
                  0x48; 0xCF |]                                       // iretq
    let mutable i = 0
    while i < Array.length code do
        kWr8 stub (i * 1<bytes>) code.[i]
        i <- i + 1

// INTx is level-triggered: the line stays asserted until ICR is read, so the
// ISR first masks every cause (IMC = all) and the driver re-enables IMS after
// reading ICR. Prefix (18 bytes) falls through into a normal stub at +18:
//   push rax ; movabs rax, bar+IMC ; mov dword [rax], -1 ; pop rax
let igcWriteIntxStub (stub: KPtr) (flag: KPtr) =
    let a = int64 igcBar + int64 regImc
    let pre = [| 0x50; 0x48; 0xB8;
                 igcByte a 0; igcByte a 1; igcByte a 2; igcByte a 3;
                 igcByte a 4; igcByte a 5; igcByte a 6; igcByte a 7;
                 0xC7; 0x00; 0xFF; 0xFF; 0xFF; 0xFF;
                 0x58 |]
    let mutable i = 0
    while i < Array.length pre do
        kWr8 stub (i * 1<bytes>) pre.[i]
        i <- i + 1
    igcWriteStub (kAdd stub 18<bytes>) flag 1

// EIMS/EICR bits: queue vectors, then "other"
let igcQueueBits () = (1 <<< igcNq) - 1
let igcOtherBit () = 1 <<< igcNq
let igcIvarRx (q: int) = if q < igcNq then q ||| ivarValid else 0

let igcSetupMsix (cap: int) =
    let tableBase = igcBarBase 3 + (int64 (pciRead32 igcBus igcDev igcFunc (cap + 4)) &&& 0xFFFFFFF8L)
    igcMapRange (tableBase &&& ~~~0xFFFL) 8192
    msixEnable igcBus igcDev igcFunc cap
    // Vectors 0..igcNq-1: RX queue q (TX queue 0 shares vector 0); vector
    // igcNq: "other".  The queue vectors all enter one stub: the driver is
    // one proc and drains every queue on any queue interrupt.
    let mutable v = 0
    while v < igcNq do
        msixSetEntry msixLastTableBase v igcVecQueue
        igcW (regEitr v) (196 <<< 2)
        v <- v + 1
    msixSetEntry msixLastTableBase igcNq igcVecOther
    igcW regGpie (gpieMsixMode ||| (1 <<< gpiePbaBit) ||| gpieEiame ||| gpieNsicr)
    // IVAR(n): RX 2n bits 7:0, TX 2n bits 15:8, RX 2n+1 bits 23:16, TX 2n+1 bits 31:24
    igcW regIvar0 ((0 ||| ivarValid) ||| ((0 ||| ivarValid) <<< 8) ||| (igcIvarRx 1 <<< 16))
    igcW (regIvar0 + 4) (igcIvarRx 2 ||| (igcIvarRx 3 <<< 16))
    igcW regIvarMisc ((igcNq ||| ivarValid) <<< 8)
    igcW regEiac (igcQueueBits () ||| igcOtherBit ())   // auto-clear all vectors (Linux: eims_enable_mask)
    igcW regEiam (igcQueueBits () ||| igcOtherBit ())
    msixUnmask igcBus igcDev igcFunc cap
    igcIrqMode <- 2

let igcSetupMsi (cap: int) =
    // 64-bit MSI: addr lo @+4, hi @+8, data @+12; 32-bit: data @+8
    let ctl = pciRead16 igcBus igcDev igcFunc (cap + 2)
    pciWrite32 igcBus igcDev igcFunc (cap + 4) (0xFEE <<< 20)
    if ctl &&& 0x80 <> 0 then
        pciWrite32 igcBus igcDev igcFunc (cap + 8) 0
        pciWrite16 igcBus igcDev igcFunc (cap + 12) igcVecQueue
    else pciWrite16 igcBus igcDev igcFunc (cap + 8) igcVecQueue
    pciWrite16 igcBus igcDev igcFunc (cap + 2) ((ctl &&& ~~~0x70) ||| 1)
    // INTx off while MSI is used
    pciWrite16 igcBus igcDev igcFunc 0x04 (pciRead16 igcBus igcDev igcFunc 0x04 ||| 0x400)
    igcIrqMode <- 1

// fw_cfg opt/fsc/igc_irq: highest interrupt mode to use (0 = INTx/poll,
// 1 = MSI, 2 = MSI-X, the default), like Linux pci=nomsi. A test knob.
let igcCfgDigit (name: string) (dflt: int) =
    let key = fwcfgFind name
    if key = 0 then dflt
    else
        fwcfgSel key
        let c = fwcfgByte ()
        if c >= 48 && c <= 57 then c - 48 else dflt

let igcIrqLimit () =
    let key = fwcfgFind "opt/fsc/igc_irq"
    if key = 0 then 2
    else
        fwcfgSel key
        let c = fwcfgByte ()
        if c >= 48 && c <= 50 then c - 48 else 2

let igcSetupIrq () =
    igcFlagPage <- pageAllocContiguousK 1
    let stubPage = pageAllocContiguousK 1
    igcStubPage <- stubPage
    let lim = igcIrqLimit ()
    if igcFlagPage = kptrNull || stubPage = kptrNull then igcIrqMode <- 0
    else
        igcZero igcFlagPage 4096
        igcWriteStub stubPage igcFlagPage 1
        igcWriteStub (kAdd stubPage 64<bytes>) (kAdd igcFlagPage 16<bytes>) 2
        idtSetEntry igcVecQueue (kRaw stubPage)
        idtSetEntry igcVecOther (kRaw (kAdd stubPage 64<bytes>))
        let msix = pciFindCap igcBus igcDev igcFunc 0x11
        let msi = pciFindCap igcBus igcDev igcFunc 0x05
        if msix <> 0 && lim >= 2 then igcSetupMsix msix
        elif msi <> 0 && lim >= 1 then igcSetupMsi msi
        else igcIrqMode <- 0

// Causes used with a single MSI / INTx vector
let igcImsLegacy = icrRxt0 ||| icrTxdw ||| icrLsc ||| icrRxdmt0 ||| icrDrsta

// Unmask what the driver handles
let igcEnableIrqs () =
    if igcIrqMode = 2 then
        igcW regIms (icrLsc ||| icrDoutsync ||| icrDrsta)
        igcW regEims (igcQueueBits () ||| igcOtherBit ())
    elif igcIrqMode = 1 || igcIrqMode = 3 then
        igcW regIms igcImsLegacy
    igcFlush ()

// ============================================================================
// Bring-up (in the driver process) and the driver loop
// ============================================================================

let igcPutIrqMode () =
    if igcIrqMode = 2 then
        putS "msix vectors="
        putd (igcNq + 1)
        putS " rxq="
        putd igcNq
    elif igcIrqMode = 1 then putS "msi"
    elif igcIrqMode = 3 then putS "intx"
    else putS "poll"

// RSS needs a vector per queue: igcMaxQ RX queues with MSI-X (and the
// igc_irq limit allowing it), else one.  Decided before registering.
let igcPlanQueues () =
    let msix = pciFindCap igcBus igcDev igcFunc 0x11
    if msix <> 0 && igcIrqLimit () >= 2 then igcNq <- igcMaxQ else igcNq <- 1
    igcCaps <- if igcNq > 1 then igcCapsBase ||| ndCapRss else igcCapsBase
    igcFeatures <- igcCaps

// Announce the device as soon as the MAC is known (the stack's client
// waits for registrations; link and IRQ setup take a while)
let igcRegister () =
    let bdf = (igcBus <<< 8) ||| (igcDev <<< 3) ||| igcFunc
    let macLo = igcLo32 igcMac
    let macHi = int ((igcMac >>> 32) &&& 0xFFFFL)
    if ndDrvRegisterQ ndKindIgc igcCaps 1500 bdf macLo macHi igcTxRing igcRxRing igcCtlRing igcEvtRing igcNq = 0 then
        putS "[I226] warn: netdev registration failed\n"

let igcInit () =
    if igcFind () = 0 then 0
    else
    putS "[I226] probe "
    igcPutBdf ()
    putS " 8086:"
    putx16 igcDevId
    let barPhys = igcBarBase 0
    igcBar <- mmioOf barPhys
    putS " bar0="
    putx32 (igcLo32 barPhys)
    nl ()
    pciEnableMemoryBusMaster igcBus igcDev igcFunc
    igcMapRange barPhys 0x20000
    igcReset ()
    igcReadMac ()
    putS "[I226] MAC "
    igcPutMac ()
    nl ()
    igcPlanQueues ()
    igcRegister ()
    igcW regCtrlExt (igcR regCtrlExt ||| ctrlExtDrvLoad)
    igcPhyReset ()
    igcSetupLink ()
    igcSetupIrq ()
    igcSetupTx ()
    igcSetupRx ()
    if igcCfgDigit "opt/fsc/igc_selftest" 0 = 1 then igcSelfTest ()
    igcEnableIrqs ()
    putS "[I226] irq "
    igcPutIrqMode ()
    putS " rx/tx ring "
    putd igcRingSize
    nl ()
    1

// The "other" cause (link change, ...) in MSI-X mode; any cause in MSI mode
let igcHandleOther () =
    let icr = igcR regIcr
    if icr &&& icrLsc <> 0 then igcCheckLink ()
    if icr &&& icrDrsta <> 0 then putS "[I226] warn: device reset asserted\n"
    if igcIrqMode = 2 then igcW regEims (igcOtherBit ())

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
let igcUnmask () =
    igcServices <- igcServices + 1
    if igcFault = 1 && igcServices = 20 && igcIrqMode >= 2 then
        putS "[I226] fault: dropping one unmask (opt/fsc/igc_fault)\n"
    else
        if igcIrqMode = 2 then igcW regEims (igcQueueBits ())
        if igcIrqMode = 3 then igcW regIms igcImsLegacy     // the ISR masked everything

let igcService () =
    if igcIrqMode = 1 || igcIrqMode = 3 then igcHandleOther ()
    if igcIrqMode = 0 then igcCheckLink ()
    igcRxPoll () |> ignore
    igcTxPump ()
    igcUnmask ()

// Lost-interrupt watchdog (interrupt modes). Only an interrupt drains RX
// and unmasks; other wakes (TX buffers, client requests) just pump TX, so
// a missing interrupt cannot hide behind unrelated traffic. Every 100 ms
// the watchdog looks for work the hardware completed (RX DD at the next
// slot, DD on the last TX descriptor not yet reclaimed). Work pending on
// two ticks in a row with no interrupt in between was never signalled:
// count it, warn, service it. (One tick is not proof: the interrupt may
// be in flight or EITR-deferred.)
let igcWorkPending () =
    let mutable rx = 0
    let mutable q = 0
    while q < igcNq do
        rx <- rx ||| (kRd32 (igcRxD q (igcRxNextGet q)) 8<bytes> &&& rxdStatDd)
        q <- q + 1
    let last = (igcTxTail - 1 + igcRingSize) % igcRingSize
    let tx = if igcTxClean <> igcTxTail then kRd32 (igcTxD last) 12<bytes> &&& txdStatDd else 0
    if rx <> 0 || tx <> 0 then 1 else 0

let igcWdLost () =
    igcLost <- igcLost + 1
    putS "[I226] warn: lost interrupt (work pending, no interrupt for 100 ms) lost="
    putd igcLost
    nl ()
    igcWdSeen <- 0
    igcService ()

let igcWdTick () =
    if igcWorkPending () = 0 then igcWdSeen <- 0
    elif igcWdSeen = 1 && igcWdIrqs = igcIrqs then igcWdLost ()
    else
        igcWdSeen <- 1
        igcWdIrqs <- igcIrqs

// No MSI/MSI-X: route INTx through the IOAPIC from the ACPI _PRT
// (pciIrqRoute, track P's ACPI service; must run in a proc). Falls back to
// polling when there is no pin, no route or no IOAPIC.
let igcSetupIntx () =
    let pin = pciRead8 igcBus igcDev igcFunc 0x3D
    let r = if pin >= 1 && pin <= 4 then pciIrqRoute igcBus igcDev pin else -1
    if r < 0 then putS "[I226] irq intx: no route, polling\n"
    else
        let gsi = r &&& 0xFFFFFF
        let low = (r >>> 24) &&& 1
        let level = (r >>> 25) &&& 1
        igcWriteIntxStub (kAdd igcStubPage 128<bytes>) igcFlagPage
        idtSetEntry igcVecQueue (kRaw (kAdd igcStubPage 128<bytes>))
        if ioapicRouteGsi gsi igcVecQueue bspLapicId low level = 1 then
            // ICR clears on read only while the interrupt is asserted, unless
            // GPIE.NSICR: the ISR has masked it (IMC) by the time we read ICR.
            igcW regGpie (igcR regGpie ||| gpieNsicr)
            pciWrite16 igcBus igcDev igcFunc 0x04 (pciRead16 igcBus igcDev igcFunc 0x04 &&& ~~~0x400)
            igcIrqMode <- 3
            igcEnableIrqs ()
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

let igcWaitEvent (qFlag: KPtr) (oFlag: KPtr) =
    let ctl = Wrap(Recv igcCtlRing, fun v -> igcCtlTag - v)
    let qFlag = int qFlag
    let oFlag = int oFlag
    if igcIrqMode = 2 then Choose(WaitFlag qFlag, Choose(WaitFlag oFlag, Choose(ctl, Recv igcTxRing)))
    else Choose(WaitFlag qFlag, Choose(ctl, Recv igcTxRing))

let igcPollWait () =
    let c = ringTryRead igcCtlRing
    if c >= 0 then igcCtlTag - c
    else
        let b = ringTryRead igcTxRing
        if b > 0 then b
        else
            yield_ ()
            1

// 100 ms in TSC ticks (int64: TSC values exceed 32 bits)
let igcWdTsc () : int64 = if tscPerUs > 0 then 100000L * int64 tscPerUs else 100000000L
let mutable igcWdNext = 0L
let igcTsc () : int64 = int64 (cpuRdtsc ())

// NOT_READY (-1) = nothing until the next watchdog tick (left < 2^31: 100 ms)
let igcWaitIrq (evt: Event) =
    let left = igcWdNext - igcTsc ()
    if left <= 0L then NOT_READY else sync evt (int left)

let igcWait (evt: Event) =
    if igcIrqMode > 0 then igcWaitIrq evt else igcPollWait ()

let igcWdDue () =
    if igcIrqMode > 0 && igcTsc () >= igcWdNext then
        igcWdTick ()
        igcWdNext <- igcTsc () + igcWdTsc ()

// Control words from the stack: (op <<< 24) ||| arg
let igcSetPromisc (on: int) =
    let v = igcR regRctl
    if on = 1 then igcW regRctl (v ||| rctlUpe ||| rctlMpe)
    else igcW regRctl (v &&& ~~~(rctlUpe ||| rctlMpe))

// Multicast hash (12 bits, MO = 0): MTA[hash >> 5] bit (hash & 31)
let igcMcAdd (hash: int) =
    let reg = regMta + ((hash >>> 5) &&& 0x7F) * 4
    igcW reg (igcR reg ||| (1 <<< (hash &&& 31)))

let igcSetMtu (mtu: int) =
    if mtu > 1500 then
        putS "[I226] mtu "
        putd mtu
        putS " not supported (2 KiB buffers): keeping 1500\n"

// ethtool -K: the stack decides the TX offloads (it reads the mask back
// from STATS); RX csum / hash are reported only while enabled.
let igcSetFeatures (mask: int) =
    igcFeatures <- mask &&& igcCaps
    igcSendStats ()

let igcOnCtl (r: int) =
    let op = (r >>> 24) &&& 0xFF
    let arg = r &&& 0xFFFFFF
    if op = ndCtlStats then igcSendStats ()
    if op = ndCtlPromisc then igcSetPromisc arg
    if op = ndCtlMcAdd then igcMcAdd arg
    if op = ndCtlMtu then igcSetMtu arg
    if op = ndCtlFeatures then igcSetFeatures arg

let igcOnTx (r: int) =
    if igcTxPending = 0 then igcTxPending <- r
    else bufRelease r

let igcLoop () =
    let qFlag = igcFlagPage
    let oFlag = kAdd igcFlagPage 16<bytes>
    if igcIrqMode = 0 && igcStubPage <> kptrNull then igcSetupIntx ()
    let evt = igcWaitEvent qFlag oFlag
    igcCheckLink ()
    putS "[I226] driver running\n"
    igcWdNext <- igcTsc () + igcWdTsc ()
    let mutable running = 1
    while running = 1 do
        let r = igcWait evt
        if r = 1 || r = 2 then igcIrqs <- igcIrqs + 1
        if r = 2 then igcHandleOther ()
        if r <= igcCtlTag then igcOnCtl (igcCtlTag - r)
        if r > 2 then igcOnTx r
        if r = 1 || igcIrqMode = 0 then igcService () else igcTxPump ()
        igcWdDue ()

// The driver process: its own netdev rings, then probe + init; no NIC ->
// exit quietly (nothing registered).
let igcProc () =
    igcTxRing <- ringCreate 256
    igcRxRing <- ringCreate 256
    igcCtlRing <- ringCreate 16
    igcEvtRing <- ringCreate 16
    igcFault <- igcCfgDigit "opt/fsc/igc_fault" 0
    if igcTxRing <> 0 && igcRxRing <> 0 && igcCtlRing <> 0 && igcEvtRing <> 0 then
        if igcInit () = 1 then igcLoop ()

// kernel.fs hook (after ndInit): spawn the driver; it does everything else
let igcBoot () =
    spawnWith 0 0 50 (fun () -> igcProc ()) |> ignore
