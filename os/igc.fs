[<AutoOpen>]
module Igc

// ============================================================================
// Intel I225/I226 (igc) 2.5GbE driver.
//
// Register names: fakenic/regs/igc_regs.fs (shared with the emulated I226-V).
// Init order follows Linux igc (igc_reset_hw_base, igc_init_hw_base,
// igc_setup_copper_link, igc_configure_rx/tx, igc_configure_msix).
//
// Process model: igcProc is a small GC'd driver process.  Packet data never
// lives in a GC heap: every frame is a buf (ipc.fs; out-of-heap,
// ref-counted, named by a handle), allocated only through nicBufAlloc.
// Hardware holds a reference while a descriptor owns the buf.
//
// Process model across procs: processes share nothing but rings and buf
// handles.  The kernel only creates four rings and spawns the driver
// (igcProc tx rx ctl st) and its client; the driver probes, resets and
// owns the device and all igc* state.  Client view:
//   tx  (client -> driver): frame bufs to send.  The reference moves to the
//       driver, which releases it when the descriptor completes (DD), so
//       nobody frees a buffer under DMA.  Keep one (retransmit): bufRetain.
//   rx  (driver -> client): received frame bufs; the client releases them.
//   ctl (client -> driver): requests, nicCtl* (nicCtlStats).
//   st  (driver -> client): status bufs (nicSt* layout): nicStAbsent (no
//       NIC, driver exits), nicStHello (after init: MAC, irq mode),
//       nicStLink (every link change), nicStStats (reply to nicCtlStats).
//       Every status buf is a full snapshot; the client releases it.
// Frame bufs: nicBufAlloc () (0 = none), nicFrame h (bufAddr + 16),
// nicFrameLen / nicSetFrameLen (= bufLen / bufSetLen), nicFlags /
// nicSetFlags (bufAddr + 0):
//   TX: bit0 = insert IPv4 header checksum, bit1 = insert TCP/UDP checksum
//       (the stack leaves the pseudo-header sum, incl. length, in the L4
//       checksum field, as for every Intel NIC)
//   RX: bit0 = IP checksum checked, bit1 = L4 checksum checked,
//       bit2 = IP checksum bad, bit3 = L4 checksum bad
// ============================================================================

let nicHeadroom = 16

// Packet buffers are bufs (ipc.fs): out-of-heap, ref-counted, 32-bit handle.
// One 4 KiB buf per frame (pooled). Layout: [0..3] flags, headroom, frame
// at +16. bufLen = frame length.
let nicBufAlloc () = bufAlloc 4096
let nicBufRelease (h: int) = bufRelease h
let nicFrame (h: int) = bufAddr h + nicHeadroom
let nicFrameLen (h: int) = bufLen h
let nicSetFrameLen (h: int) (n: int) = bufSetLen h n
let nicFlags (h: int) = ptrRead32 (bufAddr h)
let nicSetFlags (h: int) (f: int) = ptrWrite32 (bufAddr h) f

// Status buf layout (driver -> client), 64-bit fields
let nicStKind = 0
let nicStMac = 8                 // byte 0 in bits 7:0 .. byte 5 in bits 47:40
let nicStLinkUp = 16
let nicStMbps = 24
let nicStLinkDowns = 32
let nicStTx = 40
let nicStRx = 48
let nicStRxDrops = 56
let nicStIrqs = 64
let nicStIrqMode = 72            // 2 MSI-X, 1 MSI, 3 INTx, 0 polling
let nicStLost = 80               // lost interrupts caught by the watchdog
let nicStBytes = 88
let nicStAbsent = 0
let nicStHello = 1
let nicStLink = 2
let nicStStats = 3
// Control ring entries (client -> driver)
let nicCtlStats = 1
let nicMacByte (mac: int) (i: int) = (mac >>> (i * 8)) &&& 0xFF

// ============================================================================
// Device state
// ============================================================================

// Driver-private: everything below is touched only by the driver process.
let mutable igcTxRing = 0
let mutable igcRxRing = 0
let mutable igcCtlRing = 0
let mutable igcStRing = 0
let mutable igcMac = 0               // 48-bit, nicStMac layout
let mutable igcLinkUp = 0
let mutable igcLinkDowns = 0         // link up -> down transitions seen
let mutable igcLinkMbps = 0
let mutable igcFound = 0
let mutable igcBus = 0
let mutable igcDev = 0
let mutable igcFunc = 0
let mutable igcDevId = 0
let mutable igcBar = 0
let mutable igcIrqMode = 0          // 2 = MSI-X, 1 = MSI, 3 = INTx (IOAPIC), 0 = polling
let mutable igcStubPage = 0
let mutable igcFlagPage = 0         // +0 queue flag, +16 other flag (WaitFlag words)
let mutable igcRxDesc = 0
let mutable igcTxDesc = 0
let mutable igcRxMap = 0            // buf handle per RX descriptor (hardware ref)
let mutable igcTxMap = 0            // buf handle per TX descriptor (0 = none / context)
let mutable igcRxNext = 0
let mutable igcTxTail = 0
let mutable igcTxClean = 0
let mutable igcRxCount = 0
let mutable igcTxCount = 0
let mutable igcRxDrops = 0
let mutable igcTxFull = 0
let mutable igcIrqs = 0
let mutable igcLost = 0              // events the hardware never signalled
let mutable igcWdSeen = 0            // watchdog: work pending at the last quiet tick
let mutable igcWdIrqs = 0            // igcIrqs at that tick
let mutable igcFault = 0             // test knob opt/fsc/igc_fault: 1 = drop one unmask
let mutable igcServices = 0

let igcRingSize = 64
let igcVecQueue = 0x58
let igcVecOther = 0x59

// 32-bit mask (a 0xFFFFFFFF literal sign-extends to -1 in fsc)
let igcMask32 = (1 <<< 32) - 1
let igcR (off: int) = ptrRead32 (igcBar + off) &&& igcMask32
let igcW (off: int) (v: int) = ptrWrite32 (igcBar + off) (v &&& igcMask32)
let igcFlush () = igcR regStatus |> ignore
let bit31 = 1 <<< 31

// Snapshot to the client on the status ring (dropped when the ring is full)
let igcSendStatus (kind: int) =
    let h = bufAlloc nicStBytes
    if h > 0 then
        bufWr64 h nicStKind kind
        bufWr64 h nicStMac igcMac
        bufWr64 h nicStLinkUp igcLinkUp
        bufWr64 h nicStMbps igcLinkMbps
        bufWr64 h nicStLinkDowns igcLinkDowns
        bufWr64 h nicStTx igcTxCount
        bufWr64 h nicStRx igcRxCount
        bufWr64 h nicStRxDrops igcRxDrops
        bufWr64 h nicStIrqs igcIrqs
        bufWr64 h nicStIrqMode igcIrqMode
        bufWr64 h nicStLost igcLost
        bufSetLen h nicStBytes
        if ringTryWriteWake igcStRing h = 0 then bufRelease h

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
        putx8 (nicMacByte igcMac i)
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
let igcBarBase (idx: int) =
    let off = 0x10 + idx * 4
    let lo = pciRead32 igcBus igcDev igcFunc off &&& igcMask32
    if (lo &&& 6) = 4 then
        let hi = pciRead32 igcBus igcDev igcFunc (off + 4) &&& igcMask32
        (hi <<< 32) ||| (lo &&& ~~~0xF)
    else lo &&& ~~~0xF

let igcMapRange (start: int) (bytes: int) =
    let mutable a = start
    while a < start + bytes do
        pageMapIdentity4k a |> ignore
        a <- a + 4096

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
        igcMac <- ral ||| ((rah &&& 0xFFFF) <<< 32)
    else
        // no valid receive address yet: take it from the NVM
        let w0 = igcNvmRead 0 &&& 0xFFFF
        let w1 = igcNvmRead 1 &&& 0xFFFF
        let w2 = igcNvmRead 2 &&& 0xFFFF
        igcMac <- w0 ||| (w1 <<< 16) ||| (w2 <<< 32)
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
        igcSendStatus nicStLink

// ============================================================================
// Rings
// ============================================================================

// Read-format RX descriptor for slot i with a fresh buffer
let igcRxArm (i: int) =
    let buf = nicBufAlloc ()
    ptrWrite64 (igcRxMap + i * 8) buf
    let d = igcRxDesc + i * 16
    if buf <> 0 then
        ptrWrite64 d (nicFrame buf)
        ptrWrite64 (d + 8) 0
    else
        ptrWrite64 d 0
        ptrWrite64 (d + 8) 0
    buf

let igcSetupRx () =
    igcRxDesc <- pageAllocContiguous 1
    igcRxMap <- pageAllocContiguous 1
    memzero igcRxDesc 4096
    memzero igcRxMap 4096
    let mutable i = 0
    while i < igcRingSize do
        igcRxArm i |> ignore
        i <- i + 1
    igcRxNext <- 0
    // multicast table: nothing
    let mutable m = 0
    while m < 128 do
        igcW (regMta + m * 4) 0
        m <- m + 1
    igcW (regRxdctl 0) 0
    igcW (regRdbal 0) (igcRxDesc &&& igcMask32)
    igcW (regRdbah 0) (igcRxDesc >>> 32)
    igcW (regRdlen 0) (igcRingSize * 16)
    igcW (regSrrctl 0) (2 ||| srrctlDesctypeAdvOnebuf)     // 2 KiB buffers, advanced one-buffer
    igcW (regRdh 0) 0
    igcW (regRdt 0) 0
    igcW (regRxcsum) (rxcsumIpofl ||| rxcsumTuofl)
    igcW (regRxdctl 0) (8 ||| (8 <<< 8) ||| (4 <<< 16) ||| rxdctlEnable)
    let mutable w = 0
    while w < 100 && (igcR (regRxdctl 0) &&& rxdctlEnable) = 0 do
        delayUs 100
        w <- w + 1
    igcW (regRdt 0) (igcRingSize - 1)
    igcW regRctl (rctlEn ||| rctlBam ||| rctlSecrc)

let igcSetupTx () =
    igcTxDesc <- pageAllocContiguous 1
    igcTxMap <- pageAllocContiguous 1
    memzero igcTxDesc 4096
    memzero igcTxMap 4096
    igcTxTail <- 0
    igcTxClean <- 0
    igcW (regTxdctl 0) 0
    igcW (regTdbal 0) (igcTxDesc &&& igcMask32)
    igcW (regTdbah 0) (igcTxDesc >>> 32)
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

// Release buffers whose descriptors completed (DD written back)
let igcTxReclaim () =
    let mutable go = 1
    while go = 1 && igcTxClean <> igcTxTail do
        let d = igcTxDesc + igcTxClean * 16
        let buf = ptrRead64 (igcTxMap + igcTxClean * 8)
        if buf <> 0 then
            if (ptrRead32 (d + 12) &&& txdStatDd) <> 0 then
                nicBufRelease buf
                ptrWrite64 (igcTxMap + igcTxClean * 8) 0
                igcTxClean <- (igcTxClean + 1) % igcRingSize
            else go <- 0
        else
            // context descriptor: completes with the data descriptor after it
            let nxt = (igcTxClean + 1) % igcRingSize
            if nxt = igcTxTail then go <- 0
            else
                let nd = igcTxDesc + nxt * 16
                if (ptrRead32 (nd + 12) &&& txdStatDd) <> 0 then igcTxClean <- nxt
                else go <- 0

// Context descriptor for checksum offload of an IPv4 frame; returns 1 if written
let igcTxContext (frame: int) (flags: int) =
    let ethType = (ptrRead8 (frame + 12) <<< 8) ||| ptrRead8 (frame + 13)
    if ethType <> 0x0800 then 0
    else
        let ihl = (ptrRead8 (frame + 14) &&& 0x0F) * 4
        let proto = ptrRead8 (frame + 23)
        let mutable tucmd = txdDtypCtxt ||| txdCmdDext ||| txCtxTucmdIpv4
        if proto = 6 then tucmd <- tucmd ||| txCtxTucmdL4tTcp
        if proto = 17 then tucmd <- tucmd ||| txCtxTucmdL4tUdp
        let d = igcTxDesc + igcTxTail * 16
        ptrWrite32 d ((14 <<< txCtxMaclenShift) ||| ihl)
        ptrWrite32 (d + 4) 0
        ptrWrite32 (d + 8) tucmd
        ptrWrite32 (d + 12) 0
        ptrWrite64 (igcTxMap + igcTxTail * 8) 0
        igcTxTail <- (igcTxTail + 1) % igcRingSize
        1

// Queue one frame; 0 = ring full (caller keeps the buffer)
let igcTxOne (buf: int) =
    igcTxReclaim ()
    if igcTxFree () < 2 then 0
    else
        let frame = nicFrame buf
        let len = nicFrameLen buf
        let flags = nicFlags buf &&& 3
        let mutable popts = 0
        if flags <> 0 then
            if igcTxContext frame flags = 1 then
                if flags &&& 1 <> 0 then popts <- popts ||| txdPoptsIxsm
                if flags &&& 2 <> 0 then popts <- popts ||| txdPoptsTxsm
        let d = igcTxDesc + igcTxTail * 16
        ptrWrite64 d frame
        ptrWrite32 (d + 8) (txdDtypData ||| txdCmdDext ||| txdCmdIfcs ||| txdCmdEop ||| txdCmdRs ||| (len &&& 0xFFFF))
        ptrWrite32 (d + 12) (popts ||| (len <<< txdPaylenShift))
        ptrWrite64 (igcTxMap + igcTxTail * 8) buf
        igcTxTail <- (igcTxTail + 1) % igcRingSize
        igcTxCount <- igcTxCount + 1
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
        nicBufRelease buf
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

// RX write-back status -> NIC flag bits
let igcRxFlags (st: int) =
    let mutable f = 0
    if st &&& rxdStatIpcs <> 0 then f <- f ||| 1
    if st &&& (rxdStatTcpcs ||| rxdStatUdpcs) <> 0 then f <- f ||| 2
    if st &&& rxdErrIpe <> 0 then f <- f ||| 4
    if st &&& rxdErrL4e <> 0 then f <- f ||| 8
    f

let igcRxOne (i: int) (st: int) =
    let d = igcRxDesc + i * 16
    let len = ptrRead16 (d + 12)
    let buf = ptrRead64 (igcRxMap + i * 8)
    let good = (st &&& rxdStatEop) <> 0 && (st &&& (1 <<< rxdErrRxeBit)) = 0 && buf <> 0
    if good then
        nicSetFrameLen buf len
        nicSetFlags buf (igcRxFlags st)
        igcRxCount <- igcRxCount + 1
        if ringTryWriteWake igcRxRing buf = 0 then
            igcRxDrops <- igcRxDrops + 1
            nicBufRelease buf
    else
        igcRxDrops <- igcRxDrops + 1
        if buf <> 0 then nicBufRelease buf
    igcRxArm i |> ignore

let igcRxPoll () =
    let mutable n = 0
    let mutable go = 1
    while go = 1 do
        let d = igcRxDesc + igcRxNext * 16
        let st = ptrRead32 (d + 8) &&& igcMask32
        if st &&& rxdStatDd = 0 then go <- 0
        else
            igcRxOne igcRxNext st
            igcRxNext <- (igcRxNext + 1) % igcRingSize
            n <- n + 1
            if n >= igcRingSize then go <- 0
    if n > 0 then
        igcW (regRdt 0) ((igcRxNext - 1 + igcRingSize) % igcRingSize)
    n

// ============================================================================
// Interrupts: ISR stubs set a flag word and wake the waiting driver
// ============================================================================

// The wake is a lock cmpxchg SLEEPING(3) -> READY(1) on the waiter's state:
// a plain "state = READY" store could hit a proc that is already running
// (woken by another source, waiter not yet cleared) and let a second CPU
// dispatch it from a stale save area. The flag word persists, so a skipped
// wake is never lost: the proc's next sync sees the flag.
let igcWriteStub (stub: int) (flagAddr: int) (flagVal: int) =
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let code = [| 0x50; 0x51; 0x52;                                   // push rax, rcx, rdx
                  0xB9; flagAddr &&& 0xFF; (flagAddr >>> 8) &&& 0xFF; (flagAddr >>> 16) &&& 0xFF; (flagAddr >>> 24) &&& 0xFF;
                  0xC7; 0x01; flagVal; 0x00; 0x00; 0x00;              // mov dword [rcx], flagVal
                  0x8B; 0x41; 0x04;                                   // mov eax, [rcx+4]  (waiter state addr)
                  0x85; 0xC0;                                         // test eax, eax
                  0x74; 0x11;                                         // jz eoi
                  0x48; 0x89; 0xC2;                                   // mov rdx, rax
                  0xB8; 0x03; 0x00; 0x00; 0x00;                       // mov eax, PROC_SLEEPING
                  0xB9; 0x01; 0x00; 0x00; 0x00;                       // mov ecx, PROC_READY
                  0xF0; 0x0F; 0xB1; 0x0A;                             // lock cmpxchg [rdx], ecx
                  0xB9; eoiAddr &&& 0xFF; (eoiAddr >>> 8) &&& 0xFF; (eoiAddr >>> 16) &&& 0xFF; (eoiAddr >>> 24) &&& 0xFF;
                  0x31; 0xC0;                                         // xor eax, eax
                  0x89; 0x01;                                         // mov [rcx], eax  (EOI)
                  0x5A; 0x59; 0x58;                                   // pop rdx, rcx, rax
                  0x48; 0xCF |]                                       // iretq
    let mutable i = 0
    while i < Array.length code do
        ptrWrite8 (stub + i) code.[i]
        i <- i + 1

// INTx is level-triggered: the line stays asserted until ICR is read, so the
// ISR first masks every cause (IMC = all) and the driver re-enables IMS after
// reading ICR. Prefix (18 bytes) falls through into a normal stub at +18:
//   push rax ; movabs rax, bar+IMC ; mov dword [rax], -1 ; pop rax
let igcWriteIntxStub (stub: int) (flagAddr: int) =
    let a = igcBar + regImc
    let pre = [| 0x50; 0x48; 0xB8;
                 a &&& 0xFF; (a >>> 8) &&& 0xFF; (a >>> 16) &&& 0xFF; (a >>> 24) &&& 0xFF;
                 (a >>> 32) &&& 0xFF; (a >>> 40) &&& 0xFF; (a >>> 48) &&& 0xFF; (a >>> 56) &&& 0xFF;
                 0xC7; 0x00; 0xFF; 0xFF; 0xFF; 0xFF;
                 0x58 |]
    let mutable i = 0
    while i < Array.length pre do
        ptrWrite8 (stub + i) pre.[i]
        i <- i + 1
    igcWriteStub (stub + 18) flagAddr 1

let igcSetupMsix (cap: int) =
    let tableBase = igcBarBase 3 + (pciRead32 igcBus igcDev igcFunc (cap + 4) &&& ~~~7)
    igcMapRange (tableBase &&& ~~~0xFFF) 8192
    msixEnable igcBus igcDev igcFunc cap
    msixSetEntry msixLastTableBase 0 igcVecQueue
    msixSetEntry msixLastTableBase 1 igcVecOther
    igcW regGpie (gpieMsixMode ||| (1 <<< gpiePbaBit) ||| gpieEiame ||| gpieNsicr)
    // RX queue 0 -> vector 0 (bits 7:0), TX queue 0 -> vector 0 (bits 15:8)
    igcW regIvar0 ((0 ||| ivarValid) ||| ((0 ||| ivarValid) <<< 8))
    igcW regIvarMisc ((1 ||| ivarValid) <<< 8)
    igcW (regEitr 0) (196 <<< 2)
    igcW regEiac 3            // auto-clear both vectors (Linux: eims_enable_mask)
    igcW regEiam 3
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
    igcFlagPage <- pageAllocContiguous 1
    let stubPage = pageAllocContiguous 1
    igcStubPage <- stubPage
    let lim = igcIrqLimit ()
    if igcFlagPage = 0 || stubPage = 0 then igcIrqMode <- 0
    else
        memzero igcFlagPage 4096
        igcWriteStub stubPage igcFlagPage 1
        igcWriteStub (stubPage + 64) (igcFlagPage + 16) 2
        idtSetEntry igcVecQueue stubPage
        idtSetEntry igcVecOther (stubPage + 64)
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
        igcW regEims 3
    elif igcIrqMode = 1 || igcIrqMode = 3 then
        igcW regIms igcImsLegacy
    igcFlush ()

// ============================================================================
// Bring-up (in the driver process) and the driver loop
// ============================================================================

let igcPutIrqMode () =
    if igcIrqMode = 2 then putS "msix vectors=2"
    elif igcIrqMode = 1 then putS "msi"
    elif igcIrqMode = 3 then putS "intx"
    else putS "poll"

let igcInit () =
    if igcFind () = 0 then 0
    else
    putS "[I226] probe "
    igcPutBdf ()
    putS " 8086:"
    putx16 igcDevId
    igcBar <- igcBarBase 0
    putS " bar0="
    putx32 igcBar
    nl ()
    pciEnableMemoryBusMaster igcBus igcDev igcFunc
    igcMapRange igcBar 0x20000
    igcReset ()
    igcReadMac ()
    putS "[I226] MAC "
    igcPutMac ()
    nl ()
    igcW regCtrlExt (igcR regCtrlExt ||| ctrlExtDrvLoad)
    igcPhyReset ()
    igcSetupLink ()
    igcSetupIrq ()
    igcSetupTx ()
    igcSetupRx ()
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
    if igcIrqMode = 2 then igcW regEims 2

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
        if igcIrqMode = 2 then igcW regEims 1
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
    let rx = ptrRead32 (igcRxDesc + igcRxNext * 16 + 8) &&& rxdStatDd
    let last = (igcTxTail - 1 + igcRingSize) % igcRingSize
    let tx = if igcTxClean <> igcTxTail then ptrRead32 (igcTxDesc + last * 16 + 12) &&& txdStatDd else 0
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
        igcWriteIntxStub (igcStubPage + 128) igcFlagPage
        idtSetEntry igcVecQueue (igcStubPage + 128)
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
// >= igcCtlTag = a client request, else (> 2) a TX buffer taken from the
// TX ring. The event is built once by the caller: the hot loop allocates
// nothing, so the driver heap stays idle.
let igcCtlTag = 1 <<< 40

let igcWaitEvent (qFlag: int) (oFlag: int) =
    let ctl = Wrap(Recv igcCtlRing, fun v -> v ||| igcCtlTag)
    if igcIrqMode = 2 then Choose(WaitFlag qFlag, Choose(WaitFlag oFlag, Choose(ctl, Recv igcTxRing)))
    else Choose(WaitFlag qFlag, Choose(ctl, Recv igcTxRing))

let igcPollWait () =
    let c = ringTryRead igcCtlRing
    if c >= 0 then c ||| igcCtlTag
    else
        let b = ringTryRead igcTxRing
        if b > 0 then b
        else
            yield_ ()
            1

let igcWdTsc () = if tscPerUs > 0 then 100000 * tscPerUs else 100000000
let mutable igcWdNext = 0

// NOT_READY (-1) = nothing until the next watchdog tick
let igcWaitIrq (evt: Event) =
    let left = igcWdNext - cpuRdtsc ()
    if left <= 0 then NOT_READY else sync evt left

let igcWait (evt: Event) =
    if igcIrqMode > 0 then igcWaitIrq evt else igcPollWait ()

let igcWdDue () =
    if igcIrqMode > 0 && cpuRdtsc () >= igcWdNext then
        igcWdTick ()
        igcWdNext <- cpuRdtsc () + igcWdTsc ()

let igcOnCtl (r: int) =
    if (r &&& 0xFF) = nicCtlStats then igcSendStatus nicStStats

let igcOnTx (r: int) =
    if igcTxPending = 0 then igcTxPending <- r
    else nicBufRelease r

let igcLoop () =
    let qFlag = igcFlagPage
    let oFlag = igcFlagPage + 16
    if igcIrqMode = 0 && igcStubPage <> 0 then igcSetupIntx ()
    let evt = igcWaitEvent qFlag oFlag
    igcSendStatus nicStHello
    igcCheckLink ()
    putS "[I226] driver running\n"
    igcWdNext <- cpuRdtsc () + igcWdTsc ()
    let mutable running = 1
    while running = 1 do
        let r = igcWait evt
        if r = 1 || r = 2 then igcIrqs <- igcIrqs + 1
        if r = 2 then igcHandleOther ()
        if r >= igcCtlTag then igcOnCtl r
        if r > 2 && r < igcCtlTag then igcOnTx r
        if r = 1 || igcIrqMode = 0 then igcService () else igcTxPump ()
        igcWdDue ()

// The driver process. Rings from the spawner (see the header); no NIC ->
// one nicStAbsent status and exit.
let igcProc (tx: int) (rx: int) (ctl: int) (st: int) =
    igcTxRing <- tx
    igcRxRing <- rx
    igcCtlRing <- ctl
    igcStRing <- st
    igcFault <- igcCfgDigit "opt/fsc/igc_fault" 0
    if igcInit () = 1 then igcLoop ()
    else igcSendStatus nicStAbsent
