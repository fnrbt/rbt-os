[<AutoOpen>]
module Rtl8125

// ============================================================================
// Realtek RTL8125B 2.5GbE driver (10EC:8125, XID 0x641), on the netdev API.
//
// Register names: fakenic/regs/rtl8125_regs.fs (shared with the emulated
// RTL8125B).  Init order follows Linux r8169 (rtl_hw_init_8125, rtl_hw_reset,
// rtl_hw_start_8125, rtl8125b PHY bring-up); the PHY firmware patch is not
// loaded (r8169 runs without it too; the chip falls back to its ROM code).
//
// Unlike igc there is no RX tail register: the driver hands a descriptor
// back by setting its Own bit, and the chip re-reads it on its own.  TX has a
// doorbell (TxPoll bit 0).  Offloads live in the data descriptor itself
// (opts2 checksum bits + TCPHO), so there is no context descriptor.
//
// Process model: ONE native proc (rtlProc) probes, initialises and serves
// every RTL8125B; all the state below is its own (kernel init only spawns
// it).  It talks to the stack only through netdev rings: NETDEV_REGISTER on
// its wired NETDEV port, frames on each device's RX ring and LINK/STATS on EVT
// ring, frames from the TX ring, control words from the CTL ring.  Frames are netdev bufs
// (out-of-heap); a descriptor owning a buf holds a reference.
// ============================================================================

let rtlMaxDevs = 2
let rtlRingSize = 256                 // descriptors per ring (one 4 KiB page)
let rtlRxBufSize = 2048               // bytes of a netdev buf the chip may fill
let rtlCaps = ndCapTxIpCsum ||| ndCapTxL4Csum ||| ndCapTso4 ||| ndCapRxCsum ||| ndCapVlanTx ||| ndCapVlanRx
// Allocated in rtlProc; never shared with another process.
type RtlState =
    { mutable rtlCount: int
      mutable rtlFaultArm: int
      rtlTxRing: int[]
      rtlRxRing: int[]
      rtlCtlRing: int[]
      rtlEvtRing: int[]
      rtlMac: int[]
      rtlLink: int[]
      rtlMbps: int[]
      rtlTxDrops: int[]
      rtlBus: int[]
      rtlDevN: int[]
      rtlFn: int[]
      rtlIrqMode: int[]
      rtlTxHead: int[]
      rtlTxClean: int[]
      rtlRxNext: int[]
      rtlTxPending: int[]
      rtlRxCount: int[]
      rtlTxCount: int[]
      rtlRxDrops: int[]
      rtlIrqs: int[]
      rtlFeatures: int[]
      rtlTsoSegs: int[]
      rtlRxCsumOk: int[]
      rtlIrqPend: int[]
      rtlWdPend: int[]
      rtlWdIrq: int[]
      rtlLost: int[]
      rtlEvVal: int[]
      rtlBar: MmioBase[]
      rtlIrq: IrqWait[]
      rtlTxDesc: KPtr[]
      rtlRxDesc: KPtr[]
      rtlTxMap: KPtr[]
      rtlRxMap: KPtr[]
      rtlTxDma: DmaBuf[]
      rtlRxDma: DmaBuf[]
    }

let rtlMask32 = -1
let rtlOwn = 1 <<< descOwnBit
let rtlFlagBit = 1 <<< ocpFlagBit

let rtlR8 (s: RtlState) (d: int) (o: int) = regRd8 s.rtlBar.[d] (o * 1<regoff>)
let rtlR16 (s: RtlState) (d: int) (o: int) = regRd16 s.rtlBar.[d] (o * 1<regoff>)
let rtlR32 (s: RtlState) (d: int) (o: int) = regRd32 s.rtlBar.[d] (o * 1<regoff>)
let rtlW8 (s: RtlState) (d: int) (o: int) (v: int) = regWr8 s.rtlBar.[d] (o * 1<regoff>) v
let rtlW16 (s: RtlState) (d: int) (o: int) (v: int) = regWr16 s.rtlBar.[d] (o * 1<regoff>) v
let rtlW32 (s: RtlState) (d: int) (o: int) (v: int) = regWr32 s.rtlBar.[d] (o * 1<regoff>) v

let rtlDesc (s: RtlState) (ring: KPtr) (i: int) = kAdd ring ((i * descSize) * 1<bytes>)
let rtlMapGet (s: RtlState) (map: KPtr) (i: int) = kRd32 map ((i * 4) * 1<bytes>)
let rtlMapSet (s: RtlState) (map: KPtr) (i: int) (h: int) = kWr32 map ((i * 4) * 1<bytes>) h
let rtlWrDma (s: RtlState) (desc: KPtr) (a: DmaAddr) =
    kWr32 desc 8<bytes> (dmaLo32 a)
    kWr32 desc 12<bytes> (dmaHi32 a)

let rtlTag (s: RtlState) (d: int) =
    putS "[RTL8125."
    putd d
    putS "] "

// ============================================================================
// PCI discovery: every 10EC:8125 on every bus (up to rtlMaxDevs)
// ============================================================================
let private rtlFind () =
    let mutable i = pciFindId rtlPciVendor rtlDev8125 0
    if i < 0 then None
    else
        let found = Array.zeroCreate<Bdf> rtlMaxDevs
        let mutable count = 0
        while i >= 0 && count < rtlMaxDevs do
            found.[count] <- pciEntBdf i
            count <- count + 1
            i <- pciFindId rtlPciVendor rtlDev8125 (i + 1)
        Some (found, count)

// ============================================================================
// Indirect windows: MAC OCP (immediate) and PHY OCP (flag-polled)
// ============================================================================
let rtlMacOcpW (s: RtlState) (d: int) (reg: int) (v: int) =
    rtlW32 s d rtlOcpDr (rtlFlagBit ||| (reg <<< ocpRegShift) ||| (v &&& 0xFFFF))

let rtlMacOcpR (s: RtlState) (d: int) (reg: int) =
    rtlW32 s d rtlOcpDr (reg <<< ocpRegShift)
    rtlR32 s d rtlOcpDr &&& 0xFFFF

let rtlMacOcpMod (s: RtlState) (d: int) (reg: int) (clr: int) (set: int) =
    rtlMacOcpW s d reg ((rtlMacOcpR s d reg &&& ~~~clr) ||| set)

// Wait until GPHY_OCP bit 31 equals `want` (write: 0 = done; read: 1 = data valid)
let rtlPhyWait (s: RtlState) (d: int) (want: int) =
    let deadline = deadlineInUs 1000L<us>
    let mutable ok = 0
    while ok = 0 && not (deadlinePassed deadline) do
        spinUs 10L<us>
        if ((rtlR32 s d rtlGphyOcp >>> ocpFlagBit) &&& 1) = want then ok <- 1
    ok

let rtlPhyW (s: RtlState) (d: int) (reg: int) (v: int) =
    rtlW32 s d rtlGphyOcp (rtlFlagBit ||| (reg <<< ocpRegShift) ||| (v &&& 0xFFFF))
    rtlPhyWait s d 0 |> ignore

let rtlPhyR (s: RtlState) (d: int) (reg: int) =
    rtlW32 s d rtlGphyOcp (reg <<< ocpRegShift)
    if rtlPhyWait s d 1 = 1 then rtlR32 s d rtlGphyOcp &&& 0xFFFF else 0xFFFF

let rtlPhyMod (s: RtlState) (d: int) (reg: int) (clr: int) (set: int) =
    rtlPhyW s d reg ((rtlPhyR s d reg &&& ~~~clr) ||| set)

// Poll `cond` style helpers (bounded; 0 = timed out)
let rtlWaitIntrMitigateIdle (s: RtlState) (d: int) =
    let deadline = deadlineInMs 10L<ms>
    while (rtlR16 s d rtlIntrMitigate &&& 0x0103) <> 0x0103 && not (deadlinePassed deadline) do
        spinUs 10L<us>
    if (rtlR16 s d rtlIntrMitigate &&& 0x0103) = 0x0103 then 1 else 0

let rtlWaitLinkListReady (s: RtlState) (d: int) =
    let deadline = deadlineInMs 42L<ms>
    while (rtlR8 s d rtlMcu &&& mcuLinkListRdy) = 0 && not (deadlinePassed deadline) do
        spinUs 100L<us>
    if (rtlR8 s d rtlMcu &&& mcuLinkListRdy) <> 0 then 1 else 0

// ============================================================================
// Chip bring-up (rtl_hw_init_8125 + rtl_hw_reset)
// ============================================================================
let rtlHwInit (s: RtlState) (d: int) =
    rtlW32 s d rtlMisc (rtlR32 s d rtlMisc ||| miscRxdvGatedEn)
    rtlW8 s d rtlChipCmd chipCmdStopReq
    spinUs 1000L<us>
    if rtlWaitIntrMitigateIdle s d = 0 then
        rtlTag s d
        putS "warn: TX/RX FIFOs not empty\n"
    rtlW8 s d rtlMcu (rtlR8 s d rtlMcu &&& ~~~mcuNowIsOob)
    rtlMacOcpMod s d 0xE8DE 0x4000 0
    rtlWaitLinkListReady s d |> ignore
    rtlMacOcpW s d 0xC0AA 0x07D0
    rtlMacOcpW s d 0xC0A6 0x0150
    rtlMacOcpW s d 0xC01E 0x5555
    rtlWaitLinkListReady s d |> ignore

let rtlReset (s: RtlState) (d: int) =
    rtlW8 s d rtlChipCmd chipCmdReset
    let deadline = deadlineInMs 100L<ms>
    while (rtlR8 s d rtlChipCmd &&& chipCmdReset) <> 0 && not (deadlinePassed deadline) do
        spinUs 100L<us>
    if (rtlR8 s d rtlChipCmd &&& chipCmdReset) <> 0 then
        rtlTag s d
        putS "warn: chip reset did not complete\n"

// MAC address: the eFuse copy at MAC0_BKP (r8125), programmed into IDR
let rtlMacB (s: RtlState) (d: int) (i: int) = s.rtlMac.[d * 6 + i]
let rtlMacLo (s: RtlState) (d: int) = rtlMacB s d 0 ||| (rtlMacB s d 1 <<< 8) ||| (rtlMacB s d 2 <<< 16) ||| (rtlMacB s d 3 <<< 24)
let rtlMacHi (s: RtlState) (d: int) = rtlMacB s d 4 ||| (rtlMacB s d 5 <<< 8)

let rtlReadMac (s: RtlState) (d: int) =
    let mutable i = 0
    while i < 6 do
        s.rtlMac.[d * 6 + i] <- rtlR8 s d (rtlMac0Bkp + i)
        i <- i + 1
    rtlW8 s d rtlCfg9346 cfg9346Unlock
    rtlW32 s d rtlMac4 (rtlMacHi s d)
    rtlW32 s d rtlMac0 (rtlMacLo s d)
    rtlW8 s d rtlCfg9346 0

let rtlPutMac (s: RtlState) (d: int) =
    let mutable i = 0
    while i < 6 do
        putx8 (rtlMacB s d i)
        if i < 5 then putc 58
        i <- i + 1

// ============================================================================
// PHY (internal RTL8221B core): advertise 10..2500 FD + pause, restart AN
// ============================================================================
let rtlPhySetup (s: RtlState) (d: int) =
    // power up, wait out a pending soft reset
    rtlPhyMod s d phyOcpBmcr miiBmcrPowerDown 0
    rtlPhyW s d phyOcpBmcr (1 <<< miiBmcrResetBit)
    let deadline = deadlineInMs 100L<ms>
    while (rtlPhyR s d phyOcpBmcr &&& (1 <<< miiBmcrResetBit)) <> 0 && not (deadlinePassed deadline) do
        spinUs 1000L<us>
    rtlPhyW s d phyOcpAnar (0x01 ||| miiAnar10Hd ||| miiAnar10Fd ||| miiAnar100Hd ||| miiAnar100Fd ||| miiAnarPause ||| miiAnarAsym)
    rtlPhyMod s d phyOcpGbcr miiGbcr1000Hd miiGbcr1000Fd
    rtlPhyMod s d phyOcp10gbtCtrl 0 an10gbtAdv2500
    rtlPhyW s d phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)

let rtlSpeedOf (s: RtlState) (st: int) =
    if st &&& phySts2500 <> 0 then 2500
    elif st &&& phySts1000 <> 0 then 1000
    elif st &&& phySts100 <> 0 then 100
    else 10

let rtlCheckLink (s: RtlState) (d: int) =
    let st = rtlR16 s d rtlPhyStatus
    let up = if st &&& phyStsLink <> 0 then 1 else 0
    let mbps = if up = 1 then rtlSpeedOf s st else 0
    if up <> s.rtlLink.[d] || mbps <> s.rtlMbps.[d] then
        rtlTag s d
        if up = 1 then
            putS "link up "
            putd (rtlSpeedOf s st)
            if st &&& phyStsFullDup <> 0 then putS " Mbps full\n" else putS " Mbps half\n"
        else putS "link down\n"
        s.rtlLink.[d] <- up
        s.rtlMbps.[d] <- mbps
        ndDrvLink s.rtlEvtRing.[d] up mbps |> ignore

// ============================================================================
// Rings
// ============================================================================
// RX descriptor i owns buf `h`: opts1 = Own | (EOR on last) | buffer size
let rtlRxArm (s: RtlState) (d: int) (i: int) =
    let h = ndBufAlloc ()
    let desc = rtlDesc s s.rtlRxDesc.[d] i
    rtlMapSet s s.rtlRxMap.[d] i h
    if h > 0 then
        rtlWrDma s desc (dmaOfKva (ndFrameK h))
        kWr32 desc 4<bytes> 0
        let eor = if i = rtlRingSize - 1 then descEor else 0
        dmaWmb ()
        kWr32 desc 0<bytes> (rtlOwn ||| eor ||| rtlRxBufSize)
        1
    else
        // no buffer: leave the descriptor with the driver; refilled later
        kWr32 desc 0<bytes> (if i = rtlRingSize - 1 then descEor else 0)
        0

let rtlSetupRings (s: RtlState) (d: int) =
    s.rtlTxDma.[d] <- dmaPages 1<pages>
    s.rtlRxDma.[d] <- dmaPages 1<pages>
    s.rtlTxDesc.[d] <- dmaBufK s.rtlTxDma.[d]
    s.rtlRxDesc.[d] <- dmaBufK s.rtlRxDma.[d]
    s.rtlTxMap.[d] <- dmaBufK (dmaPages 1<pages>)
    s.rtlRxMap.[d] <- dmaBufK (dmaPages 1<pages>)
    // TX: all driver-owned; the last one carries EOR
    kWr32 (rtlDesc s s.rtlTxDesc.[d] (rtlRingSize - 1)) 0<bytes> descEor
    let mutable i = 0
    while i < rtlRingSize do
        rtlRxArm s d i |> ignore
        i <- i + 1
    s.rtlTxHead.[d] <- 0
    s.rtlTxClean.[d] <- 0
    s.rtlRxNext.[d] <- 0

// ============================================================================
// rtl_hw_start_8125 (the parts a driver needs on real silicon + the model)
// ============================================================================
let rtlHwStart (s: RtlState) (d: int) =
    rtlW8 s d rtlCfg9346 cfg9346Unlock
    rtlW16 s d rtlIntrMitigate 0
    let txa = dmaBufDma s.rtlTxDma.[d]
    let rxa = dmaBufDma s.rtlRxDma.[d]
    rtlW32 s d rtlTxDescStartHigh (dmaHi32 txa)
    rtlW32 s d rtlTxDescStartLow (dmaLo32 txa)
    rtlW32 s d rtlRxDescAddrHigh (dmaHi32 rxa)
    rtlW32 s d rtlRxDescAddrLow (dmaLo32 rxa)
    rtlW16 s d rtlRxMaxSize (rtlRxBufSize + 1)
    // ext tally counters, RX/TX descriptor format v1 (one RX queue, no RSS)
    rtlMacOcpMod s d 0xEA84 0 3
    rtlW32 s d rtlRssCtrl 0
    rtlW16 s d rtlQNumCtrl 0
    // C+ mode: RX checksum + VLAN strip
    rtlW16 s d rtlCPlusCmd (cpNormalMode ||| cpRxChkSum ||| cpRxVlan)
    rtlW32 s d rtlTxConfig ((3 <<< txCfgIfgShift) ||| (7 <<< txCfgDmaShift) ||| txCfgAutoFifo)
    // multicast: accept all (no filter management yet)
    rtlW32 s d rtlMar0 rtlMask32
    rtlW32 s d (rtlMar0 + 4) rtlMask32
    rtlW32 s d rtlRxConfig (rxFetchDflt8125 ||| rxDmaBurst ||| rxVlanInner8125 ||| rxVlanOuter8125
                          ||| rxAcceptMyPhys ||| rxAcceptMulticast ||| rxAcceptBroadcast)
    rtlW32 s d rtlMisc (rtlR32 s d rtlMisc &&& ~~~miscRxdvGatedEn)
    rtlW8 s d rtlChipCmd (chipCmdTxEnb ||| chipCmdRxEnb)
    rtlW8 s d rtlCfg9346 0
    rtlR8 s d rtlChipCmd |> ignore

let rtlIrqBits = intRxOk ||| intRxErr ||| intTxOk ||| intTxErr ||| intLinkChg ||| intRxDescUnavail ||| intSysErr

let rtlEnableIrqs (s: RtlState) (d: int) =
    rtlW32 s d rtlIntrStatus rtlMask32
    if s.rtlIrqMode.[d] <> 0 then rtlW32 s d rtlIntrMask rtlIrqBits

// ============================================================================
// TX
// ============================================================================
let rtlTxFree (s: RtlState) (d: int) = (s.rtlTxClean.[d] - s.rtlTxHead.[d] - 1 + rtlRingSize) % rtlRingSize

let rtlTxReclaim (s: RtlState) (d: int) =
    let mutable go = 1
    while go = 1 && s.rtlTxClean.[d] <> s.rtlTxHead.[d] do
        let i = s.rtlTxClean.[d]
        let desc = rtlDesc s s.rtlTxDesc.[d] i
        if kRd32 desc 0<bytes> &&& rtlOwn <> 0 then go <- 0
        else
            dmaRmb ()
            let h = rtlMapGet s s.rtlTxMap.[d] i
            if h <> 0 then
                bufRelease h
                rtlMapSet s s.rtlTxMap.[d] i 0
            s.rtlTxClean.[d] <- (i + 1) % rtlRingSize

// TSO uses the MSS in opts2 instead of the checksum/transport offset fields.
let private rtlTxOpts2 (h: int) (f: int) (mss: int) =
    let mutable o2 = 0
    if mss > 0 then o2 <- mss <<< txMssShift
    else
        if f &&& ndfTxIpCsum <> 0 then o2 <- txIpv4Cs
        if f &&& ndfTxL4Csum <> 0 then
            let fr = ndFrameK h
            let ihl = (kRd8 fr 14<bytes> &&& 15) * 4
            let proto = kRd8 fr 23<bytes>
            if proto = 6 then o2 <- o2 ||| txTcpCs
            if proto = 17 then o2 <- o2 ||| (1 <<< txUdpCsBit)
            o2 <- o2 ||| ((14 + ihl) <<< txTcphoShift)
    if f &&& ndfTxVlan <> 0 then
        let tci = (ndAux h >>> 16) &&& 0xFFFF
        o2 <- o2 ||| txVlanTag ||| ((tci >>> 8) &&& 0xFF) ||| ((tci &&& 0xFF) <<< 8)
    o2

// One frame, one descriptor. 0 = ring full (caller keeps the buf).
let private rtlTxOne (s: RtlState) (d: int) (h: int) (f: int) (mss: int) (l4: int) (segs: int) =
    if rtlTxFree s d < 1 then 0
    else
        let i = s.rtlTxHead.[d]
        let desc = rtlDesc s s.rtlTxDesc.[d] i
        rtlMapSet s s.rtlTxMap.[d] i h
        rtlWrDma s desc (dmaOfKva (ndFrameK h))
        kWr32 desc 4<bytes> (rtlTxOpts2 h f mss)
        let eor = if i = rtlRingSize - 1 then descEor else 0
        let tso = if mss > 0 then txGtsenV4 ||| (l4 <<< txGttcphoShift) else 0
        dmaWmb ()
        kWr32 desc 0<bytes> (rtlOwn ||| eor ||| descFirstFrag ||| descLastFrag ||| tso ||| ndLen h)
        s.rtlTxHead.[d] <- (i + 1) % rtlRingSize
        s.rtlTxCount.[d] <- s.rtlTxCount.[d] + 1
        s.rtlTsoSegs.[d] <- s.rtlTsoSegs.[d] + segs
        1

let rtlTxSendOrDrop (s: RtlState) (d: int) (h: int) =
    let f = ndFlags h
    let tso = f &&& ndfTxTso <> 0
    let mss = if tso then ndAux h &&& 0xFFFF else 0
    let l4 = if tso then ndL4Off h else 0
    let segs =
        if tso && s.rtlFeatures.[d] &&& ndCapTso4 <> 0 && mss > 0 && mss <= txMssMask &&
           l4 > 0 && l4 <= txGttcphoMask && l4 + 20 < ndLen h then
            let hdr = (kRd8 (ndFrameK h) ((l4 + 12) * 1<bytes>) >>> 4) * 4
            let payload = ndLen h - l4 - hdr
            if hdr >= 20 && payload > 0 then (payload + mss - 1) / mss else 0
        else 0
    // A queued TSO frame can race a feature change. Never send it unsegmented.
    if s.rtlLink.[d] = 0 || (tso && segs = 0) then
        s.rtlTxDrops.[d] <- s.rtlTxDrops.[d] + 1
        bufRelease h
        0
    elif rtlTxOne s d h f mss l4 segs = 0 then
        s.rtlTxPending.[d] <- h
        0
    else 1

let rtlTxPump (s: RtlState) (d: int) =
    rtlTxReclaim s d
    let ring = s.rtlTxRing.[d]
    let mutable n = 0
    let mutable go = 1
    if s.rtlTxPending.[d] <> 0 then
        let h = s.rtlTxPending.[d]
        s.rtlTxPending.[d] <- 0
        n <- n + rtlTxSendOrDrop s d h
        if s.rtlTxPending.[d] <> 0 then go <- 0
    while go = 1 do
        let h = ringTryRead ring
        if h <= 0 then go <- 0
        elif bufTake h = 1 then
            n <- n + rtlTxSendOrDrop s d h
            if s.rtlTxPending.[d] <> 0 then go <- 0
    if n > 0 then rtlW16 s d rtlTxPoll 1

// ============================================================================
// RX
// ============================================================================
// opts1 status -> netdev RX flags (PID: TCP = PID0, UDP = PID1, IP = both)
let rtlRxFlags (s: RtlState) (o1: int) (o2: int) =
    let mutable f = 0
    let pid = o1 &&& (rxPid0 ||| rxPid1)
    if o2 &&& rxV4f <> 0 then
        f <- f ||| (if o1 &&& rxIpFail <> 0 then ndfRxIpBad else ndfRxIpOk)
    if pid = rxPid0 then f <- f ||| (if o1 &&& rxTcpFail <> 0 then ndfRxL4Bad else ndfRxL4Ok)
    if pid = rxPid1 then f <- f ||| (if o1 &&& rxUdpFail <> 0 then ndfRxL4Bad else ndfRxL4Ok)
    if o2 &&& rxVlanTagAvail <> 0 then f <- f ||| ndfRxVlan
    f

let rtlRxOne (s: RtlState) (d: int) (i: int) (o1: int) =
    let desc = rtlDesc s s.rtlRxDesc.[d] i
    dmaRmb ()
    let o2 = kRd32 desc 4<bytes>
    let h = rtlMapGet s s.rtlRxMap.[d] i
    let whole = (o1 &&& (descFirstFrag ||| descLastFrag)) = (descFirstFrag ||| descLastFrag)
    let len = (o1 &&& rxLenMask) - 4
    if whole && (o1 &&& rxRes) = 0 && h <> 0 && len >= 14 then
        ndSetLen h len
        let f0 = rtlRxFlags s o1 o2
        let csum = ndfRxIpOk ||| ndfRxL4Ok ||| ndfRxIpBad ||| ndfRxL4Bad
        let f = if s.rtlFeatures.[d] &&& ndCapRxCsum = 0 then f0 &&& ~~~csum else f0
        if f &&& ndfRxL4Ok <> 0 then s.rtlRxCsumOk.[d] <- s.rtlRxCsumOk.[d] + 1
        ndSetFlags h f
        let tci = o2 &&& 0xFFFF
        ndSetAux h ((((tci &&& 0xFF) <<< 8) ||| ((tci >>> 8) &&& 0xFF)) <<< 16)
        s.rtlRxCount.[d] <- s.rtlRxCount.[d] + 1
        if ndDrvDeliver s.rtlRxRing.[d] h = 0 then s.rtlRxDrops.[d] <- s.rtlRxDrops.[d] + 1
    else
        s.rtlRxDrops.[d] <- s.rtlRxDrops.[d] + 1
        if h <> 0 then bufRelease h
    rtlRxArm s d i |> ignore

let rtlRxPoll (s: RtlState) (d: int) =
    let mutable n = 0
    let mutable go = 1
    while go = 1 do
        let i = s.rtlRxNext.[d]
        let o1 = kRd32 (rtlDesc s s.rtlRxDesc.[d] i) 0<bytes>
        let h = rtlMapGet s s.rtlRxMap.[d] i
        if h = 0 then
            // an earlier refill failed: retry it; stop if still no memory
            if rtlRxArm s d i = 0 then go <- 0
        elif o1 &&& rtlOwn <> 0 then go <- 0
        else
            rtlRxOne s d i o1
            s.rtlRxNext.[d] <- (i + 1) % rtlRingSize
            n <- n + 1
            if n >= rtlRingSize then go <- 0
    n

// ============================================================================
// Interrupts: the ISR stub sets the flag word and wakes rtlProc.
// ============================================================================
// irqWaitAlloc installs the shared counted wake stub.

// fw_cfg opt/fsc/rtl_irq: highest interrupt mode (0 INTx/poll, 1 MSI, 2 MSI-X)
let private rtlIrqLimit () =
    let key = fwcfgFind "opt/fsc/rtl_irq"
    if key = 0 then 2
    else
        fwcfgSel key
        let c = fwcfgByte ()
        if c >= 48 && c <= 50 then c - 48 else 2

let rtlSetupIrq lim (s: RtlState) (d: int) =
    s.rtlIrq.[d] <- irqWaitAlloc ()
    let b = bdfOf s.rtlBus.[d] s.rtlDevN.[d] s.rtlFn.[d]
    if lim >= 2 && msixOn b then
        msixSetVector b 0 (irqWaitVector s.rtlIrq.[d]) bspLapicId
        s.rtlIrqMode.[d] <- 2
    elif lim >= 1 && msiProgram b (irqWaitVector s.rtlIrq.[d]) bspLapicId then
        pciIntxDisable b
        s.rtlIrqMode.[d] <- 1
    else s.rtlIrqMode.[d] <- 0

// No MSI: INTx through the IOAPIC (ACPI _PRT route); runs in the proc.
let rtlSetupIntx acpi (s: RtlState) (d: int) =
    let b = s.rtlBus.[d]
    let dv = s.rtlDevN.[d]
    let fn = s.rtlFn.[d]
    let device = bdfOf b dv fn
    let pin = pciRd8 device 0x3D<regoff>
    let r = if pin >= 1 && pin <= 4 then pciIrqRoute acpi b dv pin else -1
    let vec = int (irqWaitVector s.rtlIrq.[d])
    if r < 0 then
        rtlTag s d
        putS "irq intx: no route, polling\n"
    else
        let gsi = r &&& 0xFFFFFF
        irqWaitMask s.rtlIrq.[d] s.rtlBar.[d] (rtlIntrMask * 1<regoff>) 0
        if ioapicRouteGsi gsi vec bspLapicId ((r >>> 24) &&& 1) ((r >>> 25) &&& 1) = 1 then
            pciWr16 device 4<regoff> (pciRd16 device 4<regoff> &&& ~~~0x400)
            s.rtlIrqMode.[d] <- 3
            rtlEnableIrqs s d
            rtlTag s d
            putS "irq intx gsi="
            putd gsi
            nl ()
        else
            rtlTag s d
            putS "irq intx: gsi not on the IOAPIC, polling\n"

let rtlPutIrqMode (s: RtlState) (d: int) =
    let m = s.rtlIrqMode.[d]
    if m = 2 then putS "msix"
    elif m = 1 then putS "msi"
    elif m = 3 then putS "intx"
    else putS "poll"

// ============================================================================
// Bring-up of driver slot d (BDF from the scan)
// ============================================================================
let rtlInitOne port limit (s: RtlState) (d: int) (bdf: Bdf) =
    s.rtlBus.[d] <- bdfBus bdf
    s.rtlDevN.[d] <- bdfDev bdf
    s.rtlFn.[d] <- bdfFn bdf
    pciEnable bdf true false true
    s.rtlBar.[d] <- barMap (pciBarOf bdf rtlBarMmio)
    let xid = (rtlR32 s d rtlTxConfig >>> 20) &&& 0xFCF
    rtlTag s d
    putS "probe "
    putx8 s.rtlBus.[d]; putc 58; putx8 s.rtlDevN.[d]; putc 46; putd s.rtlFn.[d]
    putS " XID "
    putx16 xid
    putS " bar2="
    putx32 (int (int64 s.rtlBar.[d]))
    nl ()
    if xid <> rtlXid8125B then
        rtlTag s d
        putS "unsupported chip, skipped\n"
        0
    else
        s.rtlTxRing.[d] <- ringCreate 256
        s.rtlRxRing.[d] <- ringCreate 256
        s.rtlCtlRing.[d] <- ringCreate 16
        s.rtlEvtRing.[d] <- ringCreate 16
        if s.rtlTxRing.[d] = 0 || s.rtlRxRing.[d] = 0 || s.rtlCtlRing.[d] = 0 || s.rtlEvtRing.[d] = 0 then 0
        else
            rtlHwInit s d
            rtlReset s d
            rtlReadMac s d
            rtlTag s d
            putS "MAC "
            rtlPutMac s d
            nl ()
            rtlPhySetup s d
            rtlSetupIrq limit s d
            rtlSetupRings s d
            rtlHwStart s d
            rtlEnableIrqs s d
            rtlTag s d
            putS "irq "
            rtlPutIrqMode s d
            putS " rings "
            putd rtlRingSize
            nl ()
            s.rtlFeatures.[d] <- rtlCaps
            ndDrvRegister port ndKindRtl8125 rtlCaps 1500 (int bdf) (rtlMacLo s d) (rtlMacHi s d) s.rtlTxRing.[d] s.rtlRxRing.[d] s.rtlCtlRing.[d] s.rtlEvtRing.[d]

let private rtlInit port limit (s: RtlState) (devices: Bdf[]) count =
    let mutable i = 0
    while i < count do
        if rtlInitOne port limit s s.rtlCount devices.[i] = 1 then s.rtlCount <- s.rtlCount + 1
        i <- i + 1
    s.rtlCount

// ============================================================================
// The driver process: one for all RTL8125B devices
// ============================================================================
let rtlSendStats (s: RtlState) (d: int) =
    ndDrvStatsX s.rtlEvtRing.[d] s.rtlRxCount.[d] s.rtlTxCount.[d] s.rtlRxDrops.[d] s.rtlTxDrops.[d]
                s.rtlIrqs.[d] s.rtlLost.[d] s.rtlTsoSegs.[d] 0 s.rtlRxCsumOk.[d] s.rtlFeatures.[d] |> ignore

let private rtlSetFeatures (s: RtlState) (d: int) (mask: int) =
    let features = mask &&& rtlCaps
    let changed = features ^^^ s.rtlFeatures.[d]
    if changed &&& (ndCapRxCsum ||| ndCapVlanRx) <> 0 then
        let cp = rtlR16 s d rtlCPlusCmd &&& ~~~(cpRxChkSum ||| cpRxVlan)
        let csum = if features &&& ndCapRxCsum <> 0 then cpRxChkSum else 0
        let vlan = if features &&& ndCapVlanRx <> 0 then cpRxVlan else 0
        rtlW16 s d rtlCPlusCmd (cp ||| csum ||| vlan)
        let vlanCfg = rxVlanInner8125 ||| rxVlanOuter8125
        let rc = rtlR32 s d rtlRxConfig &&& ~~~vlanCfg
        rtlW32 s d rtlRxConfig (if vlan <> 0 then rc ||| vlanCfg else rc)
    s.rtlFeatures.[d] <- features
    rtlSendStats s d

let rtlControl (s: RtlState) (d: int) (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlPromisc then
        let rc = rtlR32 s d rtlRxConfig
        if c &&& 1 <> 0 then rtlW32 s d rtlRxConfig (rc ||| rxAcceptAllPhys)
        else rtlW32 s d rtlRxConfig (rc &&& ~~~rxAcceptAllPhys)
    if op = ndCtlStats then rtlSendStats s d
    if op = ndCtlFeatures then rtlSetFeatures s d c
    // ndCtlMcAdd: the hash filter is all-ones already; ndCtlMtu: 1500 only

// MSI/MSI-X fire on a rising edge of (IntrStatus & IntrMask): an event that
// lands between our read and the W1C ack would stay pending with no new
// message.  Like r8169 (rtl_irq_disable ... rtl_irq_enable), mask on entry and
// unmask at the end, so anything still pending re-fires.
let rtlService (s: RtlState) (d: int) =
    if s.rtlIrqMode.[d] = 1 || s.rtlIrqMode.[d] = 2 then rtlW32 s d rtlIntrMask 0
    let st = rtlR32 s d rtlIntrStatus
    if st <> 0 then rtlW32 s d rtlIntrStatus st
    if st &&& intLinkChg <> 0 then rtlCheckLink s d
    if s.rtlIrqMode.[d] = 0 then rtlCheckLink s d
    if st &&& intSysErr <> 0 then
        rtlTag s d
        putS "warn: SYSErr\n"
    let c = ringTryRead s.rtlCtlRing.[d]
    if c > 0 then rtlControl s d c
    rtlRxPoll s d |> ignore
    rtlTxPump s d
    if s.rtlIrqMode.[d] <> 0 then
        // fault injection: once traffic flows, "forget" one unmask
        if s.rtlFaultArm = 1 && s.rtlRxCount.[d] >= 16 then
            s.rtlFaultArm <- 0
            rtlTag s d
            putS "fault: IMR re-enable dropped\n"
        else rtlW32 s d rtlIntrMask rtlIrqBits

// Completed work the driver has not looked at: an RX descriptor handed back
// (OWN clear), a sent TX descriptor not yet reclaimed, or a latched cause.
let rtlWorkPending (s: RtlState) (d: int) =
    let i = s.rtlRxNext.[d]
    let rxo = kRd32 (rtlDesc s s.rtlRxDesc.[d] i) 0<bytes>
    let rx = if rtlMapGet s s.rtlRxMap.[d] i <> 0 && rxo &&& rtlOwn = 0 then 1 else 0
    let c = s.rtlTxClean.[d]
    let tx = if c <> s.rtlTxHead.[d] && (kRd32 (rtlDesc s s.rtlTxDesc.[d] c) 0<bytes> &&& rtlOwn) = 0 then 1 else 0
    // a latched cause (link change, error) with no interrupt delivered is
    // pending work too: the watchdog must catch a lost link interrupt
    let st = if (rtlR32 s d rtlIntrStatus &&& rtlIrqBits) <> 0 then 1 else 0
    if rx = 1 || tx = 1 || st = 1 then 1 else 0

// 100 ms tick: work that was already pending at the previous tick, with no
// interrupt since, means an interrupt was lost.  Count it, say so, serve it.
let rtlWatchdog (s: RtlState) (d: int) =
    let p = rtlWorkPending s d
    if p = 1 && s.rtlWdPend.[d] = 1 && s.rtlIrqs.[d] = s.rtlWdIrq.[d] then
        s.rtlLost.[d] <- s.rtlLost.[d] + 1
        rtlTag s d
        putS "warn: lost interrupt (work pending 100 ms, no irq) lost="
        putd s.rtlLost.[d]
        nl ()
        rtlService s d
    s.rtlWdPend.[d] <- rtlWorkPending s d
    s.rtlWdIrq.[d] <- s.rtlIrqs.[d]

// A TX buf taken by the event: queue it (the pump sends it)
let rtlTxAccept (s: RtlState) (d: int) (h: int) =
    if s.rtlTxPending.[d] = 0 then s.rtlTxPending.[d] <- h
    else
        s.rtlTxDrops.[d] <- s.rtlTxDrops.[d] + 1
        bufRelease h
    1

// Wrap functions must be PURE (tag the value only): syncBlock re-runs the
// event's Wraps while holding schedLock, so a Wrap that wakes a proc (any
// ringTryWriteWake) deadlocks the CPU on schedLock.  Handlers run after sync.
let rtlEv (s: RtlState) (kind: int) (d: int) (v: int) =
    s.rtlEvVal.[d * 4 + kind] <- v
    (kind <<< 8) ||| d

let rtlDevEvent (s: RtlState) (d: int) =
    let work = Choose(Wrap(Recv s.rtlTxRing.[d], fun h -> rtlEv s 2 d h),
                      Wrap(Recv s.rtlCtlRing.[d], fun c -> rtlEv s 3 d c))
    if s.rtlIrqMode.[d] = 0 then work
    else Choose(Wrap(WaitIrq s.rtlIrq.[d], fun _ -> rtlEv s 1 d 0), work)

// What the event delivered, handled outside the scheduler lock
let rtlDispatch (s: RtlState) (r: int) =
    let kind = (r >>> 8) &&& 0xFF
    let d = r &&& 0xFF
    let v = s.rtlEvVal.[d * 4 + kind]
    if kind = 1 then
        s.rtlIrqs.[d] <- s.rtlIrqs.[d] + 1
        s.rtlIrqPend.[d] <- 1
    if kind = 2 && bufTake v = 1 then rtlTxAccept s d v |> ignore
    if kind = 3 then rtlControl s d v

// All devices' interrupts, TX rings and control rings
let rtlEvent (s: RtlState) () =
    let mutable e = rtlDevEvent s 0
    let mutable d = 1
    while d < s.rtlCount do
        e <- Choose(rtlDevEvent s d, e)
        d <- d + 1
    e

let rtlAnyPolled (s: RtlState) () =
    let mutable r = 0
    let mutable d = 0
    while d < s.rtlCount do
        if s.rtlIrqMode.[d] = 0 then r <- 1
        d <- d + 1
    r

let private rtlProc (port, acpi, (devices, count, limit, fault)) =
    bufCapStrict ()
    let s =
        { rtlCount = 0
          rtlFaultArm = fault
          rtlTxRing = Array.zeroCreate rtlMaxDevs
          rtlRxRing = Array.zeroCreate rtlMaxDevs
          rtlCtlRing = Array.zeroCreate rtlMaxDevs
          rtlEvtRing = Array.zeroCreate rtlMaxDevs
          rtlMac = Array.zeroCreate (rtlMaxDevs * 6)
          rtlLink = Array.zeroCreate rtlMaxDevs
          rtlMbps = Array.zeroCreate rtlMaxDevs
          rtlTxDrops = Array.zeroCreate rtlMaxDevs
          rtlBus = Array.zeroCreate rtlMaxDevs
          rtlDevN = Array.zeroCreate rtlMaxDevs
          rtlFn = Array.zeroCreate rtlMaxDevs
          rtlIrqMode = Array.zeroCreate rtlMaxDevs
          rtlTxHead = Array.zeroCreate rtlMaxDevs
          rtlTxClean = Array.zeroCreate rtlMaxDevs
          rtlRxNext = Array.zeroCreate rtlMaxDevs
          rtlTxPending = Array.zeroCreate rtlMaxDevs
          rtlRxCount = Array.zeroCreate rtlMaxDevs
          rtlTxCount = Array.zeroCreate rtlMaxDevs
          rtlRxDrops = Array.zeroCreate rtlMaxDevs
          rtlIrqs = Array.zeroCreate rtlMaxDevs
          rtlFeatures = Array.zeroCreate rtlMaxDevs
          rtlTsoSegs = Array.zeroCreate rtlMaxDevs
          rtlRxCsumOk = Array.zeroCreate rtlMaxDevs
          rtlIrqPend = Array.zeroCreate rtlMaxDevs
          rtlWdPend = Array.zeroCreate rtlMaxDevs
          rtlWdIrq = Array.zeroCreate rtlMaxDevs
          rtlLost = Array.zeroCreate rtlMaxDevs
          rtlEvVal = Array.zeroCreate (rtlMaxDevs * 4)
          rtlBar = Array.zeroCreate rtlMaxDevs
          rtlIrq = Array.zeroCreate rtlMaxDevs
          rtlTxDesc = Array.zeroCreate rtlMaxDevs
          rtlRxDesc = Array.zeroCreate rtlMaxDevs
          rtlTxMap = Array.zeroCreate rtlMaxDevs
          rtlRxMap = Array.zeroCreate rtlMaxDevs
          rtlTxDma = Array.zeroCreate rtlMaxDevs
          rtlRxDma = Array.zeroCreate rtlMaxDevs
        }
    let n = rtlInit port limit s devices count
    if fault = 1 then putS "[RTL8125] fault injection armed: one IMR re-enable will be dropped\n"
    let mutable d = 0
    while d < n do
        if s.rtlIrqMode.[d] = 0 then rtlSetupIntx acpi s d
        rtlCheckLink s d
        d <- d + 1
    if n > 0 then
        putS "[RTL8125] driver running devices="
        putd n
        nl ()
        let evt = rtlEvent s ()
        // Polling and the interrupt watchdog have independent deadlines.
        let polled = rtlAnyPolled s ()
        let mutable nextPoll = if polled = 1 then deadlineInMs 2L<ms> else deadlineNever
        let mutable nextWatchdog = deadlineInMs 100L<ms>
        let mutable running = 1
        while running = 1 do
            let next = deadlineEarliest nextPoll nextWatchdog
            let r = Proc.syncUntil evt next
            if r > 0 then rtlDispatch s r
            let pollTick = deadlinePassed nextPoll
            let watchdogTick = deadlinePassed nextWatchdog
            if pollTick then nextPoll <- deadlineInMs 2L<ms>
            if watchdogTick then nextWatchdog <- deadlineInMs 100L<ms>
            let mutable k = 0
            while k < n do
                if s.rtlIrqMode.[k] = 0 then
                    if pollTick || r <> NOT_READY then rtlService s k
                elif s.rtlIrqPend.[k] = 1 then
                    s.rtlIrqPend.[k] <- 0
                    rtlService s k
                else
                    // TX/control wake: only push TX; RX is the interrupt's job
                    if r <> NOT_READY then rtlTxPump s k
                    if watchdogTick then rtlWatchdog s k
                k <- k + 1

let rtlBoot port acpi =
    let entry = rtlFind () |> Option.map (fun (devices, count) ->
        let key = fwcfgFind "opt/fsc/rtl_fault"
        let fault =
            if key = 0 then 0
            else
                fwcfgSel key
                if fwcfgByte () = 49 then 1 else 0
        devices, count, rtlIrqLimit (), fault)
    let p = ndSpawnRouted "rtl8125" port acpi entry rtlProc
    if entry.IsSome && p = 0<pid> then kernelPanic "rtl8125 wiring"
    putS "[RTL8125] driver pid="
    putd (int p)
    nl ()
