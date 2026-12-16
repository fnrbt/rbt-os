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
// ndRegRing, frames on each device's RX ring, LINK/STATS messages on its EVT
// ring, frames from the TX ring, control words from the CTL ring.  Frames are netdev bufs
// (out-of-heap); a descriptor owning a buf holds a reference.
//
// int32-clean (os/addr.fs): `int` is a 32-bit value.  Registers are reached
// through a MmioBase, descriptor rings and buf maps are KPtr pages, descriptor
// buffer addresses are DmaAddr split into 32-bit halves, TSC values are int64.
// 32-bit register/descriptor words are raw bits (negative when bit 31 is set):
// only bit tests, never < or >.  Core APIs that still take a raw int address
// (idtSetEntry, isrEmitWakeStub, WaitFlag, pageMapIdentity4k, msixSetEntry,
// ndFrame) are converted at the call until they get typed twins.
// ============================================================================

let rtlMaxDevs = 2
let rtlRingSize = 256                 // descriptors per ring (one 4 KiB page)
let rtlRxBufSize = 2048               // bytes of a netdev buf the chip may fill
let rtlVecBase = 0x5C                 // vector per device: 0x5C, 0x5D

// Per-device state (index = driver slot); owned by rtlProc
let mutable rtlCount = 0
let rtlTxRing : int[] = Array.zeroCreate rtlMaxDevs   // netdev rings (driver-created)
let rtlRxRing : int[] = Array.zeroCreate rtlMaxDevs
let rtlCtlRing : int[] = Array.zeroCreate rtlMaxDevs
let rtlEvtRing : int[] = Array.zeroCreate rtlMaxDevs
let rtlMac : int[] = Array.zeroCreate (rtlMaxDevs * 6)
let rtlLink : int[] = Array.zeroCreate rtlMaxDevs
let rtlMbps : int[] = Array.zeroCreate rtlMaxDevs
let rtlTxDrops : int[] = Array.zeroCreate rtlMaxDevs
let rtlBus : int[] = Array.zeroCreate rtlMaxDevs
let rtlDevN : int[] = Array.zeroCreate rtlMaxDevs
let rtlFn : int[] = Array.zeroCreate rtlMaxDevs
let rtlBar : MmioBase[] = Array.zeroCreate rtlMaxDevs
let rtlIrqMode : int[] = Array.zeroCreate rtlMaxDevs   // 2 MSI-X, 1 MSI, 3 INTx, 0 poll
let rtlFlag : KPtr[] = Array.zeroCreate rtlMaxDevs     // WaitFlag word
let rtlStub : KPtr[] = Array.zeroCreate rtlMaxDevs
let rtlTxDesc : KPtr[] = Array.zeroCreate rtlMaxDevs
let rtlRxDesc : KPtr[] = Array.zeroCreate rtlMaxDevs
let rtlTxMap : KPtr[] = Array.zeroCreate rtlMaxDevs    // buf handle per TX descriptor (32-bit slots)
let rtlRxMap : KPtr[] = Array.zeroCreate rtlMaxDevs
let rtlTxHead : int[] = Array.zeroCreate rtlMaxDevs    // next descriptor to fill
let rtlTxClean : int[] = Array.zeroCreate rtlMaxDevs   // next descriptor to reclaim
let rtlRxNext : int[] = Array.zeroCreate rtlMaxDevs
let rtlTxPending : int[] = Array.zeroCreate rtlMaxDevs
let rtlRxCount : int[] = Array.zeroCreate rtlMaxDevs
let rtlTxCount : int[] = Array.zeroCreate rtlMaxDevs
let rtlRxDrops : int[] = Array.zeroCreate rtlMaxDevs
let rtlIrqs : int[] = Array.zeroCreate rtlMaxDevs
// offloads: caps in effect (ndCtlFeatures), TSO segments produced, RX csum-verified frames
let rtlCaps = ndCapTxIpCsum ||| ndCapTxL4Csum ||| ndCapTso4 ||| ndCapRxCsum ||| ndCapVlanTx ||| ndCapVlanRx
let rtlFeat : int[] = Array.zeroCreate rtlMaxDevs
let rtlTsoSegs : int[] = Array.zeroCreate rtlMaxDevs
let rtlRxCsumOk : int[] = Array.zeroCreate rtlMaxDevs
// lost-interrupt watchdog: work seen pending at a tick, irq count then, lost
let rtlIrqPend : int[] = Array.zeroCreate rtlMaxDevs
let rtlWdPend : int[] = Array.zeroCreate rtlMaxDevs
let rtlWdIrq : int[] = Array.zeroCreate rtlMaxDevs
let rtlLost : int[] = Array.zeroCreate rtlMaxDevs
let mutable rtlFaultArm = 0     // fw_cfg opt/fsc/rtl_fault=1: drop one IMR re-enable

let rtlOwn = 1 <<< descOwnBit          // bit 31: negative as an int32
let rtlFlagBit = 1 <<< ocpFlagBit
let rtlAllOnes = 0xFFFFFFFF            // a 32-bit register of all ones (-1)

let rtlR8 (d: int) (o: int) = mmioRd8 rtlBar.[d] o
let rtlR16 (d: int) (o: int) = mmioRd16 rtlBar.[d] o
let rtlR32 (d: int) (o: int) = mmioRd32 rtlBar.[d] o
let rtlW8 (d: int) (o: int) (v: int) = mmioWr8 rtlBar.[d] o v
let rtlW16 (d: int) (o: int) (v: int) = mmioWr16 rtlBar.[d] o v
let rtlW32 (d: int) (o: int) (v: int) = mmioWr32 rtlBar.[d] o v

// Descriptor ring / buf map access (descSize bytes per descriptor, 4 per map slot)
let rtlDesc (ring: KPtr) (i: int) = kAdd ring (i * descSize)
let rtlMapGet (map: KPtr) (i: int) = kRd32 map (i * 4)
let rtlMapSet (map: KPtr) (i: int) (h: int) = kWr32 map (i * 4) h
// Descriptor buffer address: the low and high 32 bits of a DmaAddr
let rtlWrDma (desc: KPtr) (off: int) (a: DmaAddr) =
    kWr32 desc off (dmaLo32 a)
    kWr32 desc (off + 4) (dmaHi32 a)
// The frame of a netdev buf, as the device sees it
let rtlFrameK (h: int) = kptrOf (int64 (ndFrame h))

let rtlTag (d: int) =
    putS "[RTL8125."
    putd d
    putS "] "

// ============================================================================
// PCI discovery: every 10EC:8125 on every bus (up to rtlMaxDevs)
// ============================================================================
let mutable rtlFoundCount = 0
let rtlFoundBdf : int[] = Array.zeroCreate rtlMaxDevs

let rtlProbeFn (bus: int) (dev: int) (func: int) =
    let id = pciRead32 bus dev func 0
    if (id &&& 0xFFFF) = rtlPciVendor && ((id >>> 16) &&& 0xFFFF) = rtlDev8125 && rtlFoundCount < rtlMaxDevs then
        rtlFoundBdf.[rtlFoundCount] <- (bus <<< 8) ||| (dev <<< 3) ||| func
        rtlFoundCount <- rtlFoundCount + 1

let rtlScanDev (bus: int) (dev: int) =
    let id = pciRead32 bus dev 0 0
    if (id &&& 0xFFFF) <> 0xFFFF then
        rtlProbeFn bus dev 0
        if pciRead8 bus dev 0 0x0E &&& 0x80 <> 0 then
            let mutable f = 1
            while f < 8 do
                rtlProbeFn bus dev f
                f <- f + 1

let rtlFind () =
    let lastBus = if pciEcamBase <> 0 && pciEcamBusEnd > 0 then pciEcamBusEnd else 255
    let mutable bus = 0
    while bus <= lastBus do
        let mutable dev = 0
        while dev < 32 do
            rtlScanDev bus dev
            dev <- dev + 1
        bus <- bus + 1
    rtlFoundCount

// BAR idx as a 64-bit bus address (memory BARs may be 64-bit)
let rtlBarBase (d: int) (idx: int) : int64 =
    let off = 0x10 + idx * 4
    let lo = int64 (pciRead32 rtlBus.[d] rtlDevN.[d] rtlFn.[d] off) &&& 0xFFFFFFFFL
    if (lo &&& 6L) = 4L then
        let hi = int64 (pciRead32 rtlBus.[d] rtlDevN.[d] rtlFn.[d] (off + 4)) &&& 0xFFFFFFFFL
        (hi <<< 32) ||| (lo &&& ~~~0xFL)
    else lo &&& ~~~0xFL

let rtlMapRange (start: int64) (bytes: int) =
    mmioMapRange (mmioOf start) bytes |> ignore

// ============================================================================
// Indirect windows: MAC OCP (immediate) and PHY OCP (flag-polled)
// ============================================================================
let rtlMacOcpW (d: int) (reg: int) (v: int) =
    rtlW32 d rtlOcpDr (rtlFlagBit ||| (reg <<< ocpRegShift) ||| (v &&& 0xFFFF))

let rtlMacOcpR (d: int) (reg: int) =
    rtlW32 d rtlOcpDr (reg <<< ocpRegShift)
    rtlR32 d rtlOcpDr &&& 0xFFFF

let rtlMacOcpMod (d: int) (reg: int) (clr: int) (set: int) =
    rtlMacOcpW d reg ((rtlMacOcpR d reg &&& ~~~clr) ||| set)

// Wait until GPHY_OCP bit 31 equals `want` (write: 0 = done; read: 1 = data valid)
let rtlPhyWait (d: int) (want: int) =
    let mutable n = 0
    let mutable ok = 0
    while ok = 0 && n < 100 do
        delayUs 10
        if ((rtlR32 d rtlGphyOcp >>> ocpFlagBit) &&& 1) = want then ok <- 1
        n <- n + 1
    ok

let rtlPhyW (d: int) (reg: int) (v: int) =
    rtlW32 d rtlGphyOcp (rtlFlagBit ||| (reg <<< ocpRegShift) ||| (v &&& 0xFFFF))
    rtlPhyWait d 0 |> ignore

let rtlPhyR (d: int) (reg: int) =
    rtlW32 d rtlGphyOcp (reg <<< ocpRegShift)
    if rtlPhyWait d 1 = 1 then rtlR32 d rtlGphyOcp &&& 0xFFFF else 0xFFFF

let rtlPhyMod (d: int) (reg: int) (clr: int) (set: int) =
    rtlPhyW d reg ((rtlPhyR d reg &&& ~~~clr) ||| set)

// Poll `cond` style helpers (bounded; 0 = timed out)
let rtlWaitIntrMitigateIdle (d: int) =
    let mutable n = 0
    while (rtlR16 d rtlIntrMitigate &&& 0x0103) <> 0x0103 && n < 1000 do
        delayUs 10
        n <- n + 1
    if n < 1000 then 1 else 0

let rtlWaitLinkListReady (d: int) =
    let mutable n = 0
    while (rtlR8 d rtlMcu &&& mcuLinkListRdy) = 0 && n < 420 do
        delayUs 100
        n <- n + 1
    if n < 420 then 1 else 0

// ============================================================================
// Chip bring-up (rtl_hw_init_8125 + rtl_hw_reset)
// ============================================================================
let rtlHwInit (d: int) =
    rtlW32 d rtlMisc (rtlR32 d rtlMisc ||| miscRxdvGatedEn)
    rtlW8 d rtlChipCmd chipCmdStopReq
    delayUs 1000
    if rtlWaitIntrMitigateIdle d = 0 then
        rtlTag d
        putS "warn: TX/RX FIFOs not empty\n"
    rtlW8 d rtlMcu (rtlR8 d rtlMcu &&& ~~~mcuNowIsOob)
    rtlMacOcpMod d 0xE8DE 0x4000 0
    rtlWaitLinkListReady d |> ignore
    rtlMacOcpW d 0xC0AA 0x07D0
    rtlMacOcpW d 0xC0A6 0x0150
    rtlMacOcpW d 0xC01E 0x5555
    rtlWaitLinkListReady d |> ignore

let rtlReset (d: int) =
    rtlW8 d rtlChipCmd chipCmdReset
    let mutable n = 0
    while (rtlR8 d rtlChipCmd &&& chipCmdReset) <> 0 && n < 1000 do
        delayUs 100
        n <- n + 1
    if n >= 1000 then
        rtlTag d
        putS "warn: chip reset did not complete\n"

// MAC address: the eFuse copy at MAC0_BKP (r8125), programmed into IDR
let rtlMacB (d: int) (i: int) = rtlMac.[d * 6 + i]
let rtlMacLo (d: int) = rtlMacB d 0 ||| (rtlMacB d 1 <<< 8) ||| (rtlMacB d 2 <<< 16) ||| (rtlMacB d 3 <<< 24)
let rtlMacHi (d: int) = rtlMacB d 4 ||| (rtlMacB d 5 <<< 8)

let rtlReadMac (d: int) =
    let mutable i = 0
    while i < 6 do
        rtlMac.[d * 6 + i] <- rtlR8 d (rtlMac0Bkp + i)
        i <- i + 1
    rtlW8 d rtlCfg9346 cfg9346Unlock
    rtlW32 d rtlMac4 (rtlMacHi d)
    rtlW32 d rtlMac0 (rtlMacLo d)
    rtlW8 d rtlCfg9346 0

let rtlPutMac (d: int) =
    let mutable i = 0
    while i < 6 do
        putx8 (rtlMacB d i)
        if i < 5 then putc 58
        i <- i + 1

// ============================================================================
// PHY (internal RTL8221B core): advertise 10..2500 FD + pause, restart AN
// ============================================================================
let rtlPhySetup (d: int) =
    // power up, wait out a pending soft reset
    rtlPhyMod d phyOcpBmcr miiBmcrPowerDown 0
    rtlPhyW d phyOcpBmcr (1 <<< miiBmcrResetBit)
    let mutable n = 0
    while (rtlPhyR d phyOcpBmcr &&& (1 <<< miiBmcrResetBit)) <> 0 && n < 100 do
        delayUs 1000
        n <- n + 1
    rtlPhyW d phyOcpAnar (0x01 ||| miiAnar10Hd ||| miiAnar10Fd ||| miiAnar100Hd ||| miiAnar100Fd ||| miiAnarPause ||| miiAnarAsym)
    rtlPhyMod d phyOcpGbcr miiGbcr1000Hd miiGbcr1000Fd
    rtlPhyMod d phyOcp10gbtCtrl 0 an10gbtAdv2500
    rtlPhyW d phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)

let rtlSpeedOf (st: int) =
    if st &&& phySts2500 <> 0 then 2500
    elif st &&& phySts1000 <> 0 then 1000
    elif st &&& phySts100 <> 0 then 100
    else 10

let rtlCheckLink (d: int) =
    let st = rtlR16 d rtlPhyStatus
    let up = if st &&& phyStsLink <> 0 then 1 else 0
    let mbps = if up = 1 then rtlSpeedOf st else 0
    if up <> rtlLink.[d] || mbps <> rtlMbps.[d] then
        rtlTag d
        if up = 1 then
            putS "link up "
            putd (rtlSpeedOf st)
            if st &&& phyStsFullDup <> 0 then putS " Mbps full\n" else putS " Mbps half\n"
        else putS "link down\n"
        rtlLink.[d] <- up
        rtlMbps.[d] <- mbps
        ndDrvLink rtlEvtRing.[d] up mbps |> ignore

// ============================================================================
// Rings
// ============================================================================
// RX descriptor i owns buf `h`: opts1 = Own | (EOR on last) | buffer size
let rtlRxArm (d: int) (i: int) =
    let h = ndBufAlloc ()
    let desc = rtlDesc rtlRxDesc.[d] i
    rtlMapSet rtlRxMap.[d] i h
    if h > 0 then
        rtlWrDma desc 8 (dmaOfKva (rtlFrameK h))
        kWr32 desc 4 0
        let eor = if i = rtlRingSize - 1 then descEor else 0
        cpuMfence ()
        kWr32 desc 0 (rtlOwn ||| eor ||| rtlRxBufSize)
        1
    else
        // no buffer: leave the descriptor with the driver; refilled later
        kWr32 desc 0 (if i = rtlRingSize - 1 then descEor else 0)
        0

let rtlSetupRings (d: int) =
    rtlTxDesc.[d] <- pageAllocContiguousK 1
    rtlRxDesc.[d] <- pageAllocContiguousK 1
    rtlTxMap.[d] <- pageAllocContiguousK 1
    rtlRxMap.[d] <- pageAllocContiguousK 1
    kZero rtlTxDesc.[d] 4096
    kZero rtlRxDesc.[d] 4096
    kZero rtlTxMap.[d] 4096
    kZero rtlRxMap.[d] 4096
    // TX: all driver-owned; the last one carries EOR
    kWr32 (rtlDesc rtlTxDesc.[d] (rtlRingSize - 1)) 0 descEor
    let mutable i = 0
    while i < rtlRingSize do
        rtlRxArm d i |> ignore
        i <- i + 1
    rtlTxHead.[d] <- 0
    rtlTxClean.[d] <- 0
    rtlRxNext.[d] <- 0

// ============================================================================
// rtl_hw_start_8125 (the parts a driver needs on real silicon + the model)
// ============================================================================
let rtlHwStart (d: int) =
    rtlW8 d rtlCfg9346 cfg9346Unlock
    rtlW16 d rtlIntrMitigate 0
    let txa = dmaOfKva rtlTxDesc.[d]
    let rxa = dmaOfKva rtlRxDesc.[d]
    rtlW32 d rtlTxDescStartHigh (dmaHi32 txa)
    rtlW32 d rtlTxDescStartLow (dmaLo32 txa)
    rtlW32 d rtlRxDescAddrHigh (dmaHi32 rxa)
    rtlW32 d rtlRxDescAddrLow (dmaLo32 rxa)
    rtlW16 d rtlRxMaxSize (rtlRxBufSize + 1)
    // ext tally counters, RX/TX descriptor format v1 (one RX queue, no RSS)
    rtlMacOcpMod d 0xEA84 0 3
    rtlW32 d rtlRssCtrl 0
    rtlW16 d rtlQNumCtrl 0
    // C+ mode: RX checksum + VLAN strip
    rtlW16 d rtlCPlusCmd (cpNormalMode ||| cpRxChkSum ||| cpRxVlan)
    rtlW32 d rtlTxConfig ((3 <<< txCfgIfgShift) ||| (7 <<< txCfgDmaShift) ||| txCfgAutoFifo)
    // multicast: accept all (no filter management yet)
    rtlW32 d rtlMar0 rtlAllOnes
    rtlW32 d (rtlMar0 + 4) rtlAllOnes
    rtlW32 d rtlRxConfig (rxFetchDflt8125 ||| rxDmaBurst ||| rxVlanInner8125 ||| rxVlanOuter8125
                          ||| rxAcceptMyPhys ||| rxAcceptMulticast ||| rxAcceptBroadcast)
    rtlW32 d rtlMisc (rtlR32 d rtlMisc &&& ~~~miscRxdvGatedEn)
    rtlW8 d rtlChipCmd (chipCmdTxEnb ||| chipCmdRxEnb)
    rtlW8 d rtlCfg9346 0
    rtlR8 d rtlChipCmd |> ignore

let rtlIrqBits = intRxOk ||| intRxErr ||| intTxOk ||| intTxErr ||| intLinkChg ||| intRxDescUnavail ||| intSysErr

let rtlEnableIrqs (d: int) =
    rtlW32 d rtlIntrStatus rtlAllOnes
    if rtlIrqMode.[d] <> 0 then rtlW32 d rtlIntrMask rtlIrqBits

// ============================================================================
// TX
// ============================================================================
let rtlTxFree (d: int) = (rtlTxClean.[d] - rtlTxHead.[d] - 1 + rtlRingSize) % rtlRingSize

let rtlTxReclaim (d: int) =
    let mutable go = 1
    while go = 1 && rtlTxClean.[d] <> rtlTxHead.[d] do
        let i = rtlTxClean.[d]
        let desc = rtlDesc rtlTxDesc.[d] i
        if kRd32 desc 0 &&& rtlOwn <> 0 then go <- 0
        else
            let h = rtlMapGet rtlTxMap.[d] i
            if h <> 0 then
                bufRelease h
                rtlMapSet rtlTxMap.[d] i 0
            rtlTxClean.[d] <- (i + 1) % rtlRingSize

// TSO (r8169 rtl8169_tso_csum_v2): opts1 GTSENV4 + transport offset, opts2
// MSS; the chip cuts the payload into MSS segments and fixes lengths/ids and
// checksums per segment.  0 when the buf is not a TSO request.
let rtlIsTso (d: int) (h: int) =
    if ndFlags h &&& ndfTxTso <> 0 && rtlFeat.[d] &&& ndCapTso4 <> 0 && ndL4Off h > 0 && (ndAux h &&& 0xFFFF) > 0 then 1 else 0

let rtlTxOpts1Tso (h: int) = txGtsenV4 ||| ((ndL4Off h &&& txGttcphoMask) <<< txGttcphoShift)

// opts2 for the netdev TX flags: checksum v2 bits with the transport offset
let rtlTxOpts2 (d: int) (h: int) =
    let f = ndFlags h
    let mutable o2 = 0
    if rtlIsTso d h = 1 then
        o2 <- ((ndAux h &&& 0xFFFF) &&& txMssMask) <<< txMssShift
    elif f &&& (ndfTxIpCsum ||| ndfTxL4Csum) <> 0 then
        let fr = rtlFrameK h
        let l3 = 14
        let ihl = (kRd8 fr l3 &&& 15) * 4
        let proto = kRd8 fr (l3 + 9)
        o2 <- txIpv4Cs
        if f &&& ndfTxL4Csum <> 0 then
            if proto = 6 then o2 <- o2 ||| txTcpCs
            if proto = 17 then o2 <- o2 ||| (1 <<< txUdpCsBit)
            o2 <- o2 ||| ((l3 + ihl) <<< txTcphoShift)
    if f &&& ndfTxVlan <> 0 then
        let tci = (ndAux h >>> 16) &&& 0xFFFF
        o2 <- o2 ||| txVlanTag ||| ((tci >>> 8) &&& 0xFF) ||| ((tci &&& 0xFF) <<< 8)
    o2

// One frame, one descriptor.  0 = ring full (caller keeps the buf).
let rtlTxOne (d: int) (h: int) =
    if rtlTxFree d < 1 then 0
    else
        let i = rtlTxHead.[d]
        let desc = rtlDesc rtlTxDesc.[d] i
        let len = ndLen h
        rtlMapSet rtlTxMap.[d] i h
        rtlWrDma desc 8 (dmaOfKva (rtlFrameK h))
        kWr32 desc 4 (rtlTxOpts2 d h)
        let eor = if i = rtlRingSize - 1 then descEor else 0
        let tso = rtlIsTso d h
        let o1x = if tso = 1 then rtlTxOpts1Tso h else 0
        if tso = 1 then
            let mss = ndAux h &&& 0xFFFF
            let pay = len - ndL4Off h - ((kRd8 (rtlFrameK h) (ndL4Off h + 12) >>> 4) * 4)
            rtlTsoSegs.[d] <- rtlTsoSegs.[d] + (if pay <= 0 then 1 else (pay + mss - 1) / mss)
        cpuMfence ()
        kWr32 desc 0 (rtlOwn ||| eor ||| descFirstFrag ||| descLastFrag ||| o1x ||| len)
        rtlTxHead.[d] <- (i + 1) % rtlRingSize
        rtlTxCount.[d] <- rtlTxCount.[d] + 1
        1

let rtlTxSendOrDrop (d: int) (h: int) =
    // a TSO super-frame while TSO is off (raced a feature change): never put it on the wire
    let badTso = if ndFlags h &&& ndfTxTso <> 0 && rtlIsTso d h = 0 then 1 else 0
    if badTso = 1 then
        rtlTxDrops.[d] <- rtlTxDrops.[d] + 1
        bufRelease h
        0
    elif rtlLink.[d] = 1 then
        if rtlTxOne d h = 0 then
            rtlTxPending.[d] <- h
            0
        else 1
    else
        rtlTxDrops.[d] <- rtlTxDrops.[d] + 1
        bufRelease h
        0

let rtlTxPump (d: int) =
    rtlTxReclaim d
    let ring = rtlTxRing.[d]
    let mutable n = 0
    let mutable go = 1
    if rtlTxPending.[d] <> 0 then
        let h = rtlTxPending.[d]
        rtlTxPending.[d] <- 0
        n <- n + rtlTxSendOrDrop d h
        if rtlTxPending.[d] <> 0 then go <- 0
    while go = 1 do
        let h = ringTryRead ring
        if h <= 0 then go <- 0
        else
            n <- n + rtlTxSendOrDrop d h
            if rtlTxPending.[d] <> 0 then go <- 0
    if n > 0 then rtlW16 d rtlTxPoll 1

// ============================================================================
// RX
// ============================================================================
// opts1 status -> netdev RX flags (PID: TCP = PID0, UDP = PID1, IP = both)
let rtlRxFlags (o1: int) (o2: int) =
    let mutable f = 0
    let pid = o1 &&& (rxPid0 ||| rxPid1)
    if o2 &&& rxV4f <> 0 then
        f <- f ||| (if o1 &&& rxIpFail <> 0 then ndfRxIpBad else ndfRxIpOk)
    if pid = rxPid0 then f <- f ||| (if o1 &&& rxTcpFail <> 0 then ndfRxL4Bad else ndfRxL4Ok)
    if pid = rxPid1 then f <- f ||| (if o1 &&& rxUdpFail <> 0 then ndfRxL4Bad else ndfRxL4Ok)
    if o2 &&& rxVlanTagAvail <> 0 then f <- f ||| ndfRxVlan
    f

let rtlRxOne (d: int) (i: int) (o1: int) =
    let desc = rtlDesc rtlRxDesc.[d] i
    let o2 = kRd32 desc 4
    let h = rtlMapGet rtlRxMap.[d] i
    let whole = (o1 &&& (descFirstFrag ||| descLastFrag)) = (descFirstFrag ||| descLastFrag)
    let len = (o1 &&& rxLenMask) - 4
    if whole && (o1 &&& rxRes) = 0 && h <> 0 && len >= 14 then
        ndSetLen h len
        let rf0 = rtlRxFlags o1 o2
        // RX checksum reporting off (ndCtlFeatures): report nothing, like Linux with rx-checksumming off
        let rf = if rtlFeat.[d] &&& ndCapRxCsum = 0 then rf0 &&& ~~~(ndfRxIpOk ||| ndfRxL4Ok ||| ndfRxIpBad ||| ndfRxL4Bad) else rf0
        if rf &&& ndfRxL4Ok <> 0 then rtlRxCsumOk.[d] <- rtlRxCsumOk.[d] + 1
        ndSetFlags h rf
        let tci = o2 &&& 0xFFFF
        ndSetAux h ((((tci &&& 0xFF) <<< 8) ||| ((tci >>> 8) &&& 0xFF)) <<< 16)
        rtlRxCount.[d] <- rtlRxCount.[d] + 1
        if ndDrvDeliver rtlRxRing.[d] h = 0 then rtlRxDrops.[d] <- rtlRxDrops.[d] + 1
    else
        rtlRxDrops.[d] <- rtlRxDrops.[d] + 1
        if h <> 0 then bufRelease h
    rtlRxArm d i |> ignore

let rtlRxPoll (d: int) =
    let mutable n = 0
    let mutable go = 1
    while go = 1 do
        let i = rtlRxNext.[d]
        let o1 = kRd32 (rtlDesc rtlRxDesc.[d] i) 0
        let h = rtlMapGet rtlRxMap.[d] i
        if h = 0 then
            // an earlier refill failed: retry it; stop if still no memory
            if rtlRxArm d i = 0 then go <- 0
        elif o1 &&& rtlOwn <> 0 then go <- 0
        else
            rtlRxOne d i o1
            rtlRxNext.[d] <- (i + 1) % rtlRingSize
            n <- n + 1
            if n >= rtlRingSize then go <- 0
    n

// ============================================================================
// Interrupts: the ISR stub sets the flag word and wakes rtlProc.
// ============================================================================
let rtlWriteStub (stub: KPtr) (flagAddr: KPtr) =
    // the shared ISR wake path (proc.fs, track L): flag + wake + kick + EOI + iretq
    isrEmitWakeStub (kRaw stub) (kRaw flagAddr) |> ignore

// INTx is a level: mask the chip (IntrMask = 0) first, the driver re-enables
// after acknowledging IntrStatus.  movabs rax, bar+0x38 ; mov dword [rax], 0
let rtlWriteIntxStub (d: int) (stub: KPtr) (flagAddr: KPtr) =
    let a = int64 rtlBar.[d] + int64 rtlIntrMask
    let ab (sh: int) = int ((a >>> sh) &&& 0xFFL)
    let pre = [| 0x50; 0x48; 0xB8;
                 ab 0; ab 8; ab 16; ab 24; ab 32; ab 40; ab 48; ab 56;
                 0xC7; 0x00; 0x00; 0x00; 0x00; 0x00;
                 0x58 |]
    let mutable i = 0
    while i < Array.length pre do
        kWr8 stub i pre.[i]
        i <- i + 1
    rtlWriteStub (kAdd stub 18) flagAddr

let rtlSetupMsix (d: int) (cap: int) (vec: int) =
    let b = rtlBus.[d]
    let dv = rtlDevN.[d]
    let fn = rtlFn.[d]
    let bir = pciRead32 b dv fn (cap + 4) &&& 7
    let tableBase = rtlBarBase d bir + int64 (pciRead32 b dv fn (cap + 4) &&& ~~~7)
    rtlMapRange (tableBase &&& ~~~0xFFFL) 4096
    msixEnable b dv fn cap
    msixSetEntry (rawWord tableBase) 0 vec
    msixUnmask b dv fn cap
    rtlIrqMode.[d] <- 2

let rtlSetupMsi (d: int) (cap: int) (vec: int) =
    let b = rtlBus.[d]
    let dv = rtlDevN.[d]
    let fn = rtlFn.[d]
    let ctl = pciRead16 b dv fn (cap + 2)
    pciWrite32 b dv fn (cap + 4) (0xFEE <<< 20)
    if ctl &&& 0x80 <> 0 then
        pciWrite32 b dv fn (cap + 8) 0
        pciWrite16 b dv fn (cap + 12) vec
    else pciWrite16 b dv fn (cap + 8) vec
    pciWrite16 b dv fn (cap + 2) ((ctl &&& ~~~0x70) ||| 1)
    pciWrite16 b dv fn 0x04 (pciRead16 b dv fn 0x04 ||| 0x400)
    rtlIrqMode.[d] <- 1

// fw_cfg opt/fsc/rtl_irq: highest interrupt mode (0 INTx/poll, 1 MSI, 2 MSI-X)
let rtlIrqLimit () =
    let key = fwcfgFind "opt/fsc/rtl_irq"
    if key = 0 then 2
    else
        fwcfgSel key
        let c = fwcfgByte ()
        if c >= 48 && c <= 50 then c - 48 else 2

let rtlSetupIrq (d: int) =
    let vec = rtlVecBase + d
    let page = pageAllocContiguousK 1
    rtlFlag.[d] <- page
    rtlStub.[d] <- kAdd page 2048
    if page = kptrNull then rtlIrqMode.[d] <- 0
    else
        kZero page 4096
        rtlWriteStub rtlStub.[d] page
        idtSetEntry vec (kRaw rtlStub.[d])
        let lim = rtlIrqLimit ()
        let msix = pciFindCap rtlBus.[d] rtlDevN.[d] rtlFn.[d] 0x11
        let msi = pciFindCap rtlBus.[d] rtlDevN.[d] rtlFn.[d] 0x05
        if msix <> 0 && lim >= 2 then rtlSetupMsix d msix vec
        elif msi <> 0 && lim >= 1 then rtlSetupMsi d msi vec
        else rtlIrqMode.[d] <- 0

// No MSI: INTx through the IOAPIC (ACPI _PRT route); runs in the proc.
let rtlSetupIntx (d: int) =
    let b = rtlBus.[d]
    let dv = rtlDevN.[d]
    let fn = rtlFn.[d]
    let pin = pciRead8 b dv fn 0x3D
    let r = if pin >= 1 && pin <= 4 then pciIrqRoute b dv pin else -1
    let vec = rtlVecBase + d
    if r < 0 then
        rtlTag d
        putS "irq intx: no route, polling\n"
    else
        let gsi = r &&& 0xFFFFFF
        rtlWriteIntxStub d (kAdd rtlStub.[d] 256) rtlFlag.[d]
        idtSetEntry vec (kRaw (kAdd rtlStub.[d] 256))
        if ioapicRouteGsi gsi vec bspLapicId ((r >>> 24) &&& 1) ((r >>> 25) &&& 1) = 1 then
            pciWrite16 b dv fn 0x04 (pciRead16 b dv fn 0x04 &&& ~~~0x400)
            rtlIrqMode.[d] <- 3
            rtlEnableIrqs d
            rtlTag d
            putS "irq intx gsi="
            putd gsi
            nl ()
        else
            rtlTag d
            putS "irq intx: gsi not on the IOAPIC, polling\n"

let rtlPutIrqMode (d: int) =
    let m = rtlIrqMode.[d]
    if m = 2 then putS "msix"
    elif m = 1 then putS "msi"
    elif m = 3 then putS "intx"
    else putS "poll"

// ============================================================================
// Bring-up of driver slot d (BDF from the scan)
// ============================================================================
let rtlInitOne (d: int) (bdf: int) =
    rtlBus.[d] <- (bdf >>> 8) &&& 0xFF
    rtlDevN.[d] <- (bdf >>> 3) &&& 31
    rtlFn.[d] <- bdf &&& 7
    let bar = rtlBarBase d rtlBarMmio
    rtlBar.[d] <- mmioOf bar
    pciEnableMemoryBusMaster rtlBus.[d] rtlDevN.[d] rtlFn.[d]
    rtlMapRange bar rtlMmioSize
    let xid = (rtlR32 d rtlTxConfig >>> 20) &&& 0xFCF
    rtlTag d
    putS "probe "
    putx8 rtlBus.[d]; putc 58; putx8 rtlDevN.[d]; putc 46; putd rtlFn.[d]
    putS " XID "
    putx16 xid
    putS " bar2="
    putx32 (int (bar &&& 0xFFFFFFFFL))
    nl ()
    if xid <> rtlXid8125B then
        rtlTag d
        putS "unsupported chip, skipped\n"
        0
    else
        rtlTxRing.[d] <- ringCreate 256
        rtlRxRing.[d] <- ringCreate 256
        rtlCtlRing.[d] <- ringCreate 16
        rtlEvtRing.[d] <- ringCreate 16
        if rtlTxRing.[d] = 0 || rtlRxRing.[d] = 0 || rtlCtlRing.[d] = 0 || rtlEvtRing.[d] = 0 then 0
        else
            rtlHwInit d
            rtlReset d
            rtlReadMac d
            rtlTag d
            putS "MAC "
            rtlPutMac d
            nl ()
            rtlPhySetup d
            rtlSetupIrq d
            rtlSetupRings d
            rtlHwStart d
            rtlEnableIrqs d
            rtlTag d
            putS "irq "
            rtlPutIrqMode d
            putS " rings "
            putd rtlRingSize
            nl ()
            let caps = rtlCaps
            rtlFeat.[d] <- caps
            ndDrvRegister ndKindRtl8125 caps 1500 bdf (rtlMacLo d) (rtlMacHi d) rtlTxRing.[d] rtlRxRing.[d] rtlCtlRing.[d] rtlEvtRing.[d]

// Every RTL8125B found (runs in rtlProc).  Returns the count.
let rtlInit () =
    rtlFind () |> ignore
    let mutable i = 0
    while i < rtlFoundCount do
        if rtlInitOne rtlCount rtlFoundBdf.[i] = 1 then rtlCount <- rtlCount + 1
        i <- i + 1
    rtlCount

// ============================================================================
// The driver process: one for all RTL8125B devices
// ============================================================================
let rtlSendStats (d: int) =
    ndDrvStatsX rtlEvtRing.[d] rtlRxCount.[d] rtlTxCount.[d] rtlRxDrops.[d] rtlTxDrops.[d] rtlIrqs.[d] rtlLost.[d]
                rtlTsoSegs.[d] 0 rtlRxCsumOk.[d] rtlFeat.[d] |> ignore

let rtlControl (d: int) (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlPromisc then
        let rc = rtlR32 d rtlRxConfig
        if c &&& 1 <> 0 then rtlW32 d rtlRxConfig (rc ||| rxAcceptAllPhys)
        else rtlW32 d rtlRxConfig (rc &&& ~~~rxAcceptAllPhys)
    if op = ndCtlStats then rtlSendStats d
    // like ethtool -K: TX offloads gate what the driver honours, RX csum
    // gates reporting; answered with STATS carrying the mask in effect
    if op = ndCtlFeatures then
        rtlFeat.[d] <- (c &&& 0xFFFFFF) &&& rtlCaps
        rtlSendStats d
    // ndCtlMcAdd: the hash filter is all-ones already; ndCtlMtu: 1500 only

// MSI/MSI-X fire on a rising edge of (IntrStatus & IntrMask): an event that
// lands between our read and the W1C ack would stay pending with no new
// message.  Like r8169 (rtl_irq_disable ... rtl_irq_enable), mask on entry and
// unmask at the end, so anything still pending re-fires.
let rtlService (d: int) =
    if rtlIrqMode.[d] = 1 || rtlIrqMode.[d] = 2 then rtlW32 d rtlIntrMask 0
    let st = rtlR32 d rtlIntrStatus
    if st <> 0 then rtlW32 d rtlIntrStatus st
    if st &&& intLinkChg <> 0 then rtlCheckLink d
    if rtlIrqMode.[d] = 0 then rtlCheckLink d
    if st &&& intSysErr <> 0 then
        rtlTag d
        putS "warn: SYSErr\n"
    let c = ringTryRead rtlCtlRing.[d]
    if c > 0 then rtlControl d c
    rtlRxPoll d |> ignore
    rtlTxPump d
    if rtlIrqMode.[d] <> 0 then
        // fault injection: once traffic flows, "forget" one unmask
        if rtlFaultArm = 1 && rtlRxCount.[d] >= 16 then
            rtlFaultArm <- 0
            rtlTag d
            putS "fault: IMR re-enable dropped\n"
        else rtlW32 d rtlIntrMask rtlIrqBits

// Completed work the driver has not looked at: an RX descriptor handed back
// (OWN clear), a sent TX descriptor not yet reclaimed, or a latched cause.
let rtlWorkPending (d: int) =
    let i = rtlRxNext.[d]
    let rxo = kRd32 (rtlDesc rtlRxDesc.[d] i) 0
    let rx = if rtlMapGet rtlRxMap.[d] i <> 0 && rxo &&& rtlOwn = 0 then 1 else 0
    let c = rtlTxClean.[d]
    let tx = if c <> rtlTxHead.[d] && (kRd32 (rtlDesc rtlTxDesc.[d] c) 0 &&& rtlOwn) = 0 then 1 else 0
    // a latched cause (link change, error) with no interrupt delivered is
    // pending work too: the watchdog must catch a lost link interrupt
    let st = if (rtlR32 d rtlIntrStatus &&& rtlIrqBits) <> 0 then 1 else 0
    if rx = 1 || tx = 1 || st = 1 then 1 else 0

// 100 ms tick: work that was already pending at the previous tick, with no
// interrupt since, means an interrupt was lost.  Count it, say so, serve it.
let rtlWatchdog (d: int) =
    let p = rtlWorkPending d
    if p = 1 && rtlWdPend.[d] = 1 && rtlIrqs.[d] = rtlWdIrq.[d] then
        rtlLost.[d] <- rtlLost.[d] + 1
        rtlTag d
        putS "warn: lost interrupt (work pending 100 ms, no irq) lost="
        putd rtlLost.[d]
        nl ()
        rtlService d
    rtlWdPend.[d] <- rtlWorkPending d
    rtlWdIrq.[d] <- rtlIrqs.[d]

// A TX buf taken by the event: queue it (the pump sends it)
let rtlTxAccept (d: int) (h: int) =
    if rtlTxPending.[d] = 0 then rtlTxPending.[d] <- h
    else
        rtlTxDrops.[d] <- rtlTxDrops.[d] + 1
        bufRelease h
    1

// Wrap functions must be PURE (tag the value only): syncBlock re-runs the
// event's Wraps while holding schedLock, so a Wrap that wakes a proc (any
// ringTryWriteWake) deadlocks the CPU on schedLock.  Handlers run after sync.
// sync returns a 32-bit int, so the Wrap returns only kind<<<8 | d and stashes
// the value (a buf handle or ctl word, up to 32 bits) in rtlEvVal.
let rtlEvVal : int[] = Array.zeroCreate (rtlMaxDevs * 4)
let rtlEv (kind: int) (d: int) (v: int) =
    rtlEvVal.[d * 4 + kind] <- v
    (kind <<< 8) ||| d
let rtlDevEvent (d: int) =
    Choose(Wrap(WaitFlag (kRaw rtlFlag.[d]), fun _ -> rtlEv 1 d 0),
           Choose(Wrap(Recv rtlTxRing.[d], fun h -> rtlEv 2 d h),
                  Wrap(Recv rtlCtlRing.[d], fun c -> rtlEv 3 d c)))

// What the event delivered, handled outside the scheduler lock
let rtlDispatch (r: int) =
    let kind = (r >>> 8) &&& 0xFF
    let d = r &&& 0xFF
    let v = rtlEvVal.[d * 4 + (kind &&& 3)]
    if kind = 1 then
        rtlIrqs.[d] <- rtlIrqs.[d] + 1
        rtlIrqPend.[d] <- 1
    if kind = 2 then rtlTxAccept d v |> ignore
    if kind = 3 then rtlControl d v

// All devices' interrupts, TX rings and control rings
let rtlEvent () =
    let mutable e = rtlDevEvent 0
    let mutable d = 1
    while d < rtlCount do
        e <- Choose(rtlDevEvent d, e)
        d <- d + 1
    e

let rtlAnyPolled () =
    let mutable r = 0
    let mutable d = 0
    while d < rtlCount do
        if rtlIrqMode.[d] = 0 then r <- 1
        d <- d + 1
    r

let rtlProc () =
    let n = rtlInit ()
    let fk = fwcfgFind "opt/fsc/rtl_fault"
    if fk <> 0 then
        fwcfgSel fk
        if fwcfgByte () = 49 then
            rtlFaultArm <- 1
            putS "[RTL8125] fault injection armed: one IMR re-enable will be dropped\n"
    let mutable d = 0
    while d < n do
        if rtlIrqMode.[d] = 0 && rtlStub.[d] <> kptrNull then rtlSetupIntx d
        rtlCheckLink d
        d <- d + 1
    if n > 0 then
        putS "[RTL8125] driver running devices="
        putd n
        nl ()
        let evt = rtlEvent ()
        let us = if tscPerUs > 0 then tscPerUs else 1000
        // a polled device is served every 2 ms; interrupt devices get the
        // 100 ms lost-interrupt watchdog tick
        let polled = rtlAnyPolled ()
        let period = int64 (if polled = 1 then 2000 * us else 100000 * us)
        let mutable nextTick = int64 (cpuRdtsc ()) + period
        let mutable running = 1
        while running = 1 do
            let left = nextTick - int64 (cpuRdtsc ())
            let r = if left > 0L then syncUntil evt nextTick else NOT_READY
            if r > 0 then rtlDispatch r
            let tick = if int64 (cpuRdtsc ()) >= nextTick then 1 else 0
            if tick = 1 then nextTick <- int64 (cpuRdtsc ()) + period
            let mutable k = 0
            while k < n do
                if rtlIrqMode.[k] = 0 then
                    if tick = 1 || r <> NOT_READY then rtlService k
                elif rtlIrqPend.[k] = 1 then
                    rtlIrqPend.[k] <- 0
                    rtlService k
                else
                    // TX/control wake: only push TX; RX is the interrupt's job
                    if r <> NOT_READY then rtlTxPump k
                    if tick = 1 then rtlWatchdog k
                k <- k + 1

// kernel.fs hook: start the RTL8125 driver proc (it probes on its own)
let rtlBoot () =
    let p = spawnWith 0 0 50 (fun () -> rtlProc ())
    putS "[RTL8125] driver pid="
    putd p
    nl ()
