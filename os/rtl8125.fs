[<AutoOpen>]
module Rtl8125

// ============================================================================
// Realtek RTL8125B 2.5GbE and RTL8168H/8111H/8168M GbE on the netdev API.
// They share one stack registration kind; the PCI ID and XID select the MAC.
//
// Register names: models/nic/regs/rtl8125_regs.fs (shared with the emulated
// controllers). Init order follows Linux r8169 v7.0 (MAC versions 46 and
// 63, rtl_hw_init_8168g/8125, rtl_hw_start_*); the PHY firmware patch is not
// loaded (r8169 runs without it too; the chip falls back to its ROM code).
//
// Unlike igc there is no RX tail register: the driver hands a descriptor
// back by setting its Own bit, and the chip re-reads it on its own.  TX has a
// doorbell (TxPoll bit 0 or NPQ). Offloads live in the data descriptor itself
// (opts2 checksum bits + TCPHO), so there is no context descriptor.
//
// Process model: ONE native proc (rtlProc) probes, initialises and serves
// every supported NIC; all the state below is its own (kernel init only spawns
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
      rtlGigabit: bool[]
      rtlPromisc: bool[]
      rtlTxDeadline: Deadline[]
      rtlFailed: bool[]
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
// PCI discovery: 8168H and 8125B both use a 64-bit register BAR at index 2.
// Check its range before touching it; only the 8125 has registers past 4 KiB.
// ============================================================================
let private rtlFind () =
    let mutable i = pciFindClass 2 0 (-1) 0
    let mutable found = Unchecked.defaultof<Bdf[]>
    let mutable count = 0
    while i >= 0 && count < rtlMaxDevs do
        let b = pciEntBdf i
        let id = pciRd32 b 0<regoff>
        let did = (id >>> 16) &&& 0xFFFF
        if id &&& 0xFFFF = rtlPciVendor && (did = rtlDev8125 || did = rtlDevE3000 || did = rtlDev8168) && pciHdrOf i = 0 then
            let bar = pciBarOf b rtlBarMmio
            let size = if did = rtlDev8168 then rtlMmioSize8168 else rtlMmioSize
            if barIsMem bar && barBytes bar >= int64 size * 1L<bytes> then
                if count = 0 then found <- Array.zeroCreate rtlMaxDevs
                found.[count] <- b
                count <- count + 1
        i <- pciFindClass 2 0 (-1) (i + 1)
    if count = 0 then None else Some (found, count)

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

// GPHY, EPHY and ERI share the same busy flag polarity. Never consume
// stale data or issue another command on a timed-out window.
let private rtlWindow (s: RtlState) d reg command =
    if s.rtlFailed.[d] then -1
    else
        rtlW32 s d reg command
        let deadline = deadlineInUs 1000L<us>
        let mutable v = command
        while (v ^^^ command) &&& rtlFlagBit = 0 && not (deadlinePassed deadline) do
            spinUs 10L<us>
            v <- rtlR32 s d reg
        if (v ^^^ command) &&& rtlFlagBit = 0 || v = -1 then
            s.rtlFailed.[d] <- true
            rtlTag s d
            putS "indirect register timeout "
            putx8 reg
            nl ()
        v

let private rtlEriR s d reg =
    rtlWindow s d rtlEriAr (0xF000 ||| reg) |> ignore
    rtlR32 s d rtlEriDr

let private rtlEriW (s: RtlState) d reg lanes value =
    if not s.rtlFailed.[d] then
        rtlW32 s d rtlEriDr value
        rtlWindow s d rtlEriAr (rtlFlagBit ||| (lanes <<< 12) ||| reg) |> ignore

let private rtlEphy s d reg clr bits =
    let addr = reg <<< ephyRegShift
    let old = if clr = 0xFFFF then 0 else rtlWindow s d rtlEphyAr addr &&& 0xFFFF
    rtlWindow s d rtlEphyAr (rtlFlagBit ||| addr ||| (old &&& ~~~clr) ||| bits) |> ignore

let rtlPhyW (s: RtlState) (d: int) (reg: int) (v: int) =
    rtlWindow s d rtlGphyOcp (rtlFlagBit ||| (reg <<< ocpRegShift) ||| (v &&& 0xFFFF)) |> ignore

let rtlPhyR (s: RtlState) (d: int) (reg: int) =
    rtlWindow s d rtlGphyOcp (reg <<< ocpRegShift) &&& 0xFFFF

let rtlPhyMod (s: RtlState) (d: int) (reg: int) (clr: int) (set: int) =
    rtlPhyW s d reg ((rtlPhyR s d reg &&& ~~~clr) ||| set)

// Poll `cond` style helpers (bounded; 0 = timed out)
let private rtlFifoIdle (s: RtlState) d =
    let empty = mcuTxEmpty ||| mcuRxEmpty
    rtlR8 s d rtlMcu &&& empty = empty &&
    (if s.rtlGigabit.[d] then rtlR32 s d rtlTxConfig &&& txCfgEmpty <> 0
     else rtlR16 s d rtlIntrMitigate &&& 0x0103 = 0x0103)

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
    spinUs 2000L<us>
    if not s.rtlGigabit.[d] then rtlW8 s d rtlChipCmd (rtlR8 s d rtlChipCmd ||| chipCmdStopReq)
    let deadline = deadlineInMs 10L<ms>
    while not (rtlFifoIdle s d) && not (deadlinePassed deadline) do spinUs 100L<us>
    rtlW8 s d rtlChipCmd 0
    spinUs 1000L<us>
    rtlW8 s d rtlMcu (rtlR8 s d rtlMcu &&& ~~~mcuNowIsOob)
    rtlMacOcpMod s d 0xE8DE 0x4000 0
    if rtlWaitLinkListReady s d = 0 then s.rtlFailed.[d] <- true
    elif s.rtlGigabit.[d] then rtlMacOcpMod s d 0xE8DE 0 0x8000
    else
        rtlMacOcpW s d 0xC0AA 0x07D0
        rtlMacOcpW s d 0xC0A6 0x0150
        rtlMacOcpW s d 0xC01E 0x5555
    if rtlWaitLinkListReady s d = 0 then s.rtlFailed.[d] <- true

let rtlReset (s: RtlState) (d: int) =
    rtlW8 s d rtlChipCmd chipCmdReset
    let deadline = deadlineInMs 100L<ms>
    while (rtlR8 s d rtlChipCmd &&& chipCmdReset) <> 0 && not (deadlinePassed deadline) do
        spinUs 100L<us>
    if (rtlR8 s d rtlChipCmd &&& chipCmdReset) <> 0 then
        rtlTag s d
        putS "chip reset did not complete\n"
        s.rtlFailed.[d] <- true

// MAC address: the eFuse copy at MAC0_BKP (r8125), programmed into IDR
let rtlMacB (s: RtlState) (d: int) (i: int) = s.rtlMac.[d * 6 + i]
let rtlMacLo (s: RtlState) (d: int) = rtlMacB s d 0 ||| (rtlMacB s d 1 <<< 8) ||| (rtlMacB s d 2 <<< 16) ||| (rtlMacB s d 3 <<< 24)
let rtlMacHi (s: RtlState) (d: int) = rtlMacB s d 4 ||| (rtlMacB s d 5 <<< 8)

let private rtlProgramMac s d =
    rtlW8 s d rtlCfg9346 cfg9346Unlock
    rtlW32 s d rtlMac4 (rtlMacHi s d)
    rtlW32 s d rtlMac0 (rtlMacLo s d)
    rtlW8 s d rtlCfg9346 0

let private rtlValidMac s d =
    rtlMacLo s d &&& 1 = 0 && (rtlMacLo s d ||| rtlMacHi s d) <> 0

let rtlReadMac (s: RtlState) (d: int) =
    if s.rtlGigabit.[d] then
        let lo = rtlEriR s d 0xE0
        let hi = rtlEriR s d 0xE4
        for i in 0 .. 5 do
            let v = if i < 4 then lo else hi
            s.rtlMac.[d * 6 + i] <- (v >>> ((i &&& 3) * 8)) &&& 0xFF
    else
        for i in 0 .. 5 do s.rtlMac.[d * 6 + i] <- rtlR8 s d (rtlMac0Bkp + i)
    if not (rtlValidMac s d) then
        for i in 0 .. 5 do s.rtlMac.[d * 6 + i] <- rtlR8 s d (rtlMac0 + i)
    if not (rtlValidMac s d) then s.rtlFailed.[d] <- true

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
    rtlW8 s d rtlPmch (rtlR8 s d rtlPmch ||| pmchD3ColdNoPllDown ||| pmchD3HotNoPllDown)
    // power up, wait out a pending soft reset
    rtlPhyMod s d phyOcpBmcr miiBmcrPowerDown 0
    rtlPhyW s d phyOcpBmcr (1 <<< miiBmcrResetBit)
    let deadline = deadlineInMs 100L<ms>
    while not s.rtlFailed.[d] && (rtlPhyR s d phyOcpBmcr &&& (1 <<< miiBmcrResetBit)) <> 0 && not (deadlinePassed deadline) do
        spinUs 1000L<us>
    if rtlPhyR s d phyOcpBmcr &&& (1 <<< miiBmcrResetBit) <> 0 then s.rtlFailed.[d] <- true
    // r8169_phy_config: 10M GPHY, ALDPS disable, family-specific tuning.
    rtlPhyMod s d 0xA442 0 0x0800
    if s.rtlGigabit.[d] then
        rtlPhyW s d phyOcpParamAddr 0x808A
        rtlPhyMod s d phyOcpParamData 0x003F 0x000A
        rtlPhyW s d phyOcpParamAddr 0x0811
        rtlPhyMod s d phyOcpParamData 0 0x0800
        rtlPhyMod s d 0xA42C 0 2
        rtlMacOcpW s d 0xDD02 0x807D
        let high = (rtlMacOcpR s d 0xDD02 &&& 0x80) <<< 8
        let raw = rtlMacOcpR s d 0xDD00
        let bias = high ||| ((raw >>> 1) &&& 0x7FF8) ||| (raw &&& 7)
        if bias <> 0xFFFF then rtlPhyW s d 0xBCFC bias
        let rlen = max 0 ((rtlPhyR s d 0xBCDC &&& 15) - 3)
        rtlPhyW s d 0xBCDE (rlen * 0x1111)
        rtlPhyMod s d 0xA442 0x80 0
        rtlPhyMod s d 0xA430 1 0
    else
        rtlPhyMod s d 0xAC46 0xF0 0x90
        rtlPhyMod s d 0xAD30 3 1
        rtlPhyW s d phyOcpSramAddr 0x80F5
        rtlPhyW s d phyOcpSramData 0x760E
        rtlPhyW s d phyOcpSramAddr 0x8107
        rtlPhyW s d phyOcpSramData 0x360E
        rtlPhyW s d phyOcpSramAddr 0x8551
        rtlPhyMod s d phyOcpSramData 0xFF00 0x0800
        rtlPhyMod s d 0xBF00 0xE000 0xA000
        rtlPhyMod s d 0xBF46 0x0F00 0x0300
        for i in 0 .. 9 do
            rtlPhyW s d phyOcpParamAddr (0x8044 + i * 6)
            rtlPhyW s d phyOcpParamData 0x2417
        rtlPhyMod s d 0xA4CA 0 0x40
        rtlPhyMod s d 0xBF84 0xE000 0xA000
        rtlPhyMod s d 0xA5B4 0x8000 0
    rtlPhyMod s d 0xA430 4 0
    rtlPhyW s d phyOcpAnar (0x01 ||| miiAnar10Hd ||| miiAnar10Fd ||| miiAnar100Hd ||| miiAnar100Fd ||| miiAnarPause ||| miiAnarAsym)
    rtlPhyMod s d phyOcpGbcr miiGbcr1000Hd miiGbcr1000Fd
    if not s.rtlGigabit.[d] then rtlPhyMod s d phyOcp10gbtCtrl 0 an10gbtAdv2500
    rtlPhyW s d phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)

let rtlSpeedOf (s: RtlState) (st: int) =
    if st &&& phySts2500 <> 0 then 2500
    elif st &&& phySts1000 <> 0 then 1000
    elif st &&& phySts100 <> 0 then 100
    else 10

let rtlCheckLink (s: RtlState) (d: int) =
    let st = if s.rtlGigabit.[d] then rtlR8 s d rtlPhyStatus else rtlR16 s d rtlPhyStatus
    let up = if st <> 0xFF && st <> 0xFFFF && not s.rtlFailed.[d] && st &&& phyStsLink <> 0 then 1 else 0
    let mbps = if up = 1 then rtlSpeedOf s st else 0
    if (up <> s.rtlLink.[d] || mbps <> s.rtlMbps.[d]) && ndDrvLink s.rtlEvtRing.[d] up mbps = 1 then
        rtlTag s d
        if up = 1 then
            putS "link up "
            putd (rtlSpeedOf s st)
            if st &&& phyStsFullDup <> 0 then putS " Mbps full\n" else putS " Mbps half\n"
        else putS "link down\n"
        s.rtlLink.[d] <- up
        s.rtlMbps.[d] <- mbps

// ============================================================================
// Rings
// ============================================================================
// Hand ownership back only after a replacement buffer is installed.
let private rtlRxArm s d i h =
    let desc = rtlDesc s s.rtlRxDesc.[d] i
    rtlMapSet s s.rtlRxMap.[d] i h
    rtlWrDma s desc (dmaOfKva (ndFrameK h))
    kWr32 desc 4<bytes> 0
    let eor = if i = rtlRingSize - 1 then descEor else 0
    dmaWmb ()
    kWr32 desc 0<bytes> (rtlOwn ||| eor ||| rtlRxBufSize)

let private rtlSetupRings (s: RtlState) d =
    // Two descriptor pages and one page for both handle maps.
    let tx = dmaPagesTry 1<pages>
    let rx = dmaPagesTry 1<pages>
    let maps = dmaPagesTry 1<pages>
    let mutable count = 0
    if dmaBufValid tx && dmaBufValid rx && dmaBufValid maps then
        s.rtlTxDma.[d] <- tx
        s.rtlRxDma.[d] <- rx
        s.rtlTxDesc.[d] <- dmaBufK tx
        s.rtlRxDesc.[d] <- dmaBufK rx
        s.rtlTxMap.[d] <- dmaBufK maps
        s.rtlRxMap.[d] <- kAdd (dmaBufK maps) ((rtlRingSize * 4) * 1<bytes>)
        kWr32 (rtlDesc s s.rtlTxDesc.[d] (rtlRingSize - 1)) 0<bytes> descEor
        while not s.rtlFailed.[d] && count < rtlRingSize do
            let h = ndBufAlloc ()
            if h = 0 then s.rtlFailed.[d] <- true
            else
                rtlRxArm s d count h
                count <- count + 1
    if count = rtlRingSize then maps
    else
        for i in 0 .. count - 1 do bufRelease (rtlMapGet s s.rtlRxMap.[d] i)
        dmaFree tx
        dmaFree rx
        dmaFree maps
        0<dmabuf>

// ============================================================================
// Linux rtl_hw_start_8168h_1 and rtl_hw_start_8125b: EPHY, FIFO and
// descriptor-mode setup. Never touch the extended 8125 window on 8168.
// ============================================================================
let private rtlStart8168 s d =
    rtlW8 s d rtlMaxTxPacketSize 0x27
    rtlMacOcpW s d 0xE048 1546
    rtlEphy s d 0x1E 0x0800 1
    rtlEphy s d 0x1D 0 0x0800
    rtlEphy s d 5 0xFFFF 0x2089
    rtlEphy s d 6 0xFFFF 0x5881
    rtlEphy s d 4 0xFFFF 0x854A
    rtlEphy s d 1 0xFFFF 0x068B
    rtlEriW s d 0xC8 15 0x00080010
    rtlEriW s d 0xE8 15 0x00020006
    rtlEriW s d 0xCC 1 0x38
    rtlEriW s d 0xD0 1 0x48
    let filter = rtlEriR s d 0xDC
    rtlEriW s d 0xDC 15 (filter &&& ~~~1)
    rtlEriW s d 0xDC 15 (filter ||| 0x1D)
    rtlEriW s d 0x5F0 3 0x4F87
    rtlEriW s d 0xC0 3 0
    rtlEriW s d 0xB8 3 0
    rtlW8 s d 0xD0 (rtlR8 s d 0xD0 &&& ~~~0xC0)
    rtlW8 s d 0xF2 (rtlR8 s d 0xF2 &&& ~~~0x40)
    rtlEriW s d 0x1B0 15 (rtlEriR s d 0x1B0 &&& ~~~0x1000)
    let saw = rtlPhyR s d 0xC426 &&& 0x3FFF
    if saw > 0 then rtlMacOcpMod s d 0xD412 0x0FFF ((16000000 / saw) &&& 0x0FFF)
    rtlMacOcpMod s d 0xE056 0x00F0 0
    rtlMacOcpMod s d 0xE052 0x6000 0x8008
    rtlMacOcpMod s d 0xE0D6 0x01FF 0x017F
    rtlMacOcpMod s d 0xD420 0x0FFF 0x047F
    rtlMacOcpW s d 0xE63E 1
    rtlMacOcpW s d 0xE63E 0
    rtlMacOcpW s d 0xC094 0
    rtlMacOcpW s d 0xC09E 0
    rtlW16 s d rtlIntrMitigate 0

let private rtlStart8125 s d =
    rtlW16 s d rtlEeeTxIdleTimer 1546
    rtlW8 s d rtlIntCfg0 0
    for i in 0 .. 31 do rtlW32 s d (rtlIntMitigateBase + 4 * i) 0
    rtlW16 s d rtlIntCfg1 0
    rtlMacOcpMod s d 0xEA84 0 3
    for i in 0 .. 1 do
        let bank = i * 0x40
        rtlEphy s d (bank + 0x0B) 0xFFFF 0xA908
        rtlEphy s d (bank + 0x1E) 0xFFFF 0x20EB
        rtlEphy s d (bank + 0x22) 0x30 0x20
    rtlW16 s d 0x382 0x221B
    rtlW32 s d rtlRssCtrl 0
    rtlW16 s d rtlQNumCtrl 0
    rtlMacOcpMod s d 0xD40A 0x0010 0
    rtlW8 s d rtlConfig1 (rtlR8 s d rtlConfig1 &&& ~~~0x10)
    rtlMacOcpW s d 0xC140 0xFFFF
    rtlMacOcpW s d 0xC142 0xFFFF
    rtlMacOcpMod s d 0xD3E2 0x0FFF 0x03A9
    rtlMacOcpMod s d 0xD3E4 0x00FF 0
    rtlMacOcpMod s d 0xE860 0 0x0080
    rtlMacOcpMod s d 0xEB58 1 0 // legacy 16-byte descriptors
    rtlMacOcpMod s d 0xE614 0x0700 0x0200
    rtlMacOcpMod s d 0xE63E 0x0C30 0
    rtlMacOcpMod s d 0xC0B4 0 0x000C
    rtlMacOcpMod s d 0xEB6A 0x00FF 0x0033
    rtlMacOcpMod s d 0xEB50 0x03E0 0x0040
    rtlMacOcpMod s d 0xE056 0x00F0 0
    rtlMacOcpMod s d 0xE040 0x1000 0
    rtlMacOcpMod s d 0xEA1C 7 1
    rtlMacOcpMod s d 0xE0C0 0x4F0F 0x4403
    rtlMacOcpMod s d 0xE052 0x0080 0x0068
    rtlMacOcpMod s d 0xD430 0x0FFF 0x047F
    rtlMacOcpMod s d 0xEB54 0 1
    spinUs 1L<us>
    rtlMacOcpMod s d 0xEB54 1 0
    rtlW16 s d 0x1880 (rtlR16 s d 0x1880 &&& ~~~0x30)
    rtlMacOcpW s d 0xE098 0xC302
    let deadline = deadlineInMs 10L<ms>
    while rtlMacOcpR s d 0xE00E &&& 0x2000 <> 0 && not (deadlinePassed deadline) do spinUs 100L<us>
    if rtlMacOcpR s d 0xE00E &&& 0x2000 <> 0 then s.rtlFailed.[d] <- true

let private rtlConfigureMac (s: RtlState) d =
    rtlProgramMac s d
    rtlW8 s d rtlCfg9346 cfg9346Unlock
    rtlW8 s d rtlConfig5 (rtlR8 s d rtlConfig5 &&& ~~~config5AspmEn)
    rtlW8 s d rtlConfig2 (rtlR8 s d rtlConfig2 &&& ~~~config2ClkReqEn)
    rtlW8 s d rtlConfig3 (rtlR8 s d rtlConfig3 &&& ~~~config3RdyToL23)
    if s.rtlGigabit.[d] then rtlStart8168 s d else rtlStart8125 s d
    rtlW32 s d rtlMisc (rtlR32 s d rtlMisc &&& ~~~miscRxdvGatedEn)
    rtlW8 s d rtlCfg9346 0

let private rtlRxMode (s: RtlState) d features =
    let vlan = features &&& ndCapVlanRx <> 0
    let csum = if features &&& ndCapRxCsum <> 0 then cpRxChkSum else 0
    let legacy = if vlan && s.rtlGigabit.[d] then cpRxVlan else 0
    rtlW16 s d rtlCPlusCmd (cpNormalMode ||| csum ||| legacy)
    let cfg =
        if s.rtlGigabit.[d] then rxCfg8168H
        elif vlan then rxFetchDflt8125 ||| rxPauseSlotOn ||| rxVlanInner8125 ||| rxVlanOuter8125
        else rxFetchDflt8125 ||| rxPauseSlotOn
    let promisc = if s.rtlPromisc.[d] then rxAcceptAllPhys else 0
    rtlW32 s d rtlRxConfig (cfg ||| rxDmaBurst ||| promisc ||| rxAcceptMyPhys ||| rxAcceptMulticast ||| rxAcceptBroadcast)

let rtlHwStart (s: RtlState) (d: int) =
    rtlW8 s d rtlCfg9346 cfg9346Unlock
    let txa = dmaBufDma s.rtlTxDma.[d]
    let rxa = dmaBufDma s.rtlRxDma.[d]
    rtlW32 s d rtlTxDescStartHigh (dmaHi32 txa)
    rtlW32 s d rtlTxDescStartLow (dmaLo32 txa)
    rtlW32 s d rtlRxDescAddrHigh (dmaHi32 rxa)
    rtlW32 s d rtlRxDescAddrLow (dmaLo32 rxa)
    rtlW16 s d rtlRxMaxSize (rtlRxBufSize + 1)
    rtlRxMode s d s.rtlFeatures.[d]
    rtlW32 s d rtlTxConfig ((3 <<< txCfgIfgShift) ||| (7 <<< txCfgDmaShift) ||| txCfgAutoFifo)
    // multicast: accept all (no filter management yet)
    rtlW32 s d rtlMar0 rtlMask32
    rtlW32 s d (rtlMar0 + 4) rtlMask32
    rtlW8 s d rtlCfg9346 0
    dmaWmb ()
    rtlW8 s d rtlChipCmd (chipCmdTxEnb ||| chipCmdRxEnb)
    rtlR8 s d rtlChipCmd |> ignore

let rtlIrqBits = intRxOk ||| intRxErr ||| intTxOk ||| intTxErr ||| intLinkChg ||| intRxDescUnavail ||| intSysErr

let private rtlMask (s: RtlState) d mask =
    if s.rtlGigabit.[d] then rtlW16 s d rtlIntrMask8168 mask else rtlW32 s d rtlIntrMask mask

let private rtlIsr (s: RtlState) d =
    if s.rtlGigabit.[d] then rtlR16 s d rtlIntrStatus8168 else rtlR32 s d rtlIntrStatus

let private rtlAck (s: RtlState) d st =
    if s.rtlGigabit.[d] then rtlW16 s d rtlIntrStatus8168 st else rtlW32 s d rtlIntrStatus st

let rtlEnableIrqs (s: RtlState) (d: int) =
    rtlAck s d rtlMask32
    if s.rtlIrqMode.[d] <> 0 then rtlMask s d rtlIrqBits

// ============================================================================
// TX
// ============================================================================
let rtlTxFree (s: RtlState) (d: int) = (s.rtlTxClean.[d] - s.rtlTxHead.[d] - 1 + rtlRingSize) % rtlRingSize

let rtlTxReclaim (s: RtlState) (d: int) =
    let first = s.rtlTxClean.[d]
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
    if first <> s.rtlTxClean.[d] then s.rtlTxDeadline.[d] <- deadlineNever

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
    let len = ndLen h
    if s.rtlFailed.[d] || s.rtlLink.[d] = 0 || len < 14 || (not tso && len > 1526) || (tso && segs = 0) then
        s.rtlTxDrops.[d] <- s.rtlTxDrops.[d] + 1
        bufRelease h
        0
    elif rtlTxOne s d h f mss l4 segs = 0 then
        s.rtlTxPending.[d] <- h
        0
    else 1

let rtlTxPump (s: RtlState) (d: int) =
    if not s.rtlFailed.[d] then rtlTxReclaim s d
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
    if n > 0 then
        if s.rtlFaultArm = 2 then
            s.rtlFaultArm <- -1 - d
            rtlTag s d
            putS "fault: withholding TX poll\n"
        elif s.rtlFaultArm = -1 - d then ()
        elif s.rtlGigabit.[d] then rtlW8 s d rtlTxPoll8168 rtlNpq
        else rtlW16 s d rtlTxPoll 1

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
    let valid = whole && (o1 &&& (rxRes ||| rxRwt ||| rxRunt ||| rxCrc)) = 0 && len >= 14 && len <= rtlRxBufSize - 4
    let replacement = if valid then ndBufAlloc () else 0
    if replacement <> 0 then
        rtlRxArm s d i replacement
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
        rtlRxArm s d i h

let rtlRxPoll (s: RtlState) (d: int) =
    let mutable n = 0
    let mutable go = 1
    while go = 1 do
        let i = s.rtlRxNext.[d]
        let o1 = kRd32 (rtlDesc s s.rtlRxDesc.[d] i) 0<bytes>
        if o1 &&& rtlOwn <> 0 then go <- 0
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
        // The ISR writes a DWORD. On 8168 the high word is ISR (W1C):
        // zero leaves all causes latched while clearing the 16-bit IMR.
        let imr = if s.rtlGigabit.[d] then rtlIntrMask8168 else rtlIntrMask
        irqWaitMask s.rtlIrq.[d] s.rtlBar.[d] (imr * 1<regoff>) 0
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
    let cmd = pciRd16 bdf 4<regoff>
    pciEnable bdf true false false
    s.rtlBar.[d] <- barMap (pciBarOf bdf rtlBarMmio)
    let xid = (rtlR32 s d rtlTxConfig >>> 20) &&& 0x7CF
    let did = pciRd16 bdf 2<regoff>
    let gigabit = did = rtlDev8168
    s.rtlGigabit.[d] <- gigabit
    s.rtlFailed.[d] <- false
    s.rtlTxDeadline.[d] <- deadlineNever
    rtlTag s d
    putS "probe "
    putx8 s.rtlBus.[d]; putc 58; putx8 s.rtlDevN.[d]; putc 46; putd s.rtlFn.[d]
    putS " XID "
    putx16 xid
    putS " bar2="
    putx32 (int (int64 s.rtlBar.[d]))
    putS " pci=10ec:"
    putx16 did
    nl ()
    let supported = if gigabit then xid = rtlXid8168H || xid = rtlXid8168M else xid = rtlXid8125B
    if not supported then
        pciWr16 bdf 4<regoff> cmd
        rtlTag s d
        putS "unsupported chip, skipped\n"
        0
    else
        pciIntxDisable bdf
        rtlMask s d 0
        rtlHwInit s d
        rtlReset s d
        pciWr16 bdf 4<regoff> (pciRd16 bdf 4<regoff> &&& ~~~4)
        if not s.rtlFailed.[d] then rtlReadMac s d
        if not s.rtlFailed.[d] then rtlPhySetup s d
        if not s.rtlFailed.[d] then rtlConfigureMac s d
        if s.rtlFailed.[d] then
            rtlTag s d
            putS "MAC/PHY unavailable\n"
            0
        else
            rtlTag s d
            putS (if gigabit then "8168H/8111H family MAC " else "MAC ")
            rtlPutMac s d
            nl ()
            let tx = ringCreate 256
            let rx = ringCreate 256
            let ctl = ringCreate 16
            let evt = ringCreate 16
            let maps = if tx <> 0 && rx <> 0 && ctl <> 0 && evt <> 0 then rtlSetupRings s d else 0<dmabuf>
            if dmaBufValid maps && ndDrvRegister port ndKindRtl8125 rtlCaps 1500 (int bdf) (rtlMacLo s d) (rtlMacHi s d) tx rx ctl evt = 1 then
                s.rtlTxRing.[d] <- tx
                s.rtlRxRing.[d] <- rx
                s.rtlCtlRing.[d] <- ctl
                s.rtlEvtRing.[d] <- evt
                s.rtlFeatures.[d] <- rtlCaps
                rtlSetupIrq limit s d
                pciEnable bdf true false true
                rtlHwStart s d
                rtlEnableIrqs s d
                rtlTag s d
                putS "irq "
                rtlPutIrqMode s d
                putS " rings "
                putd rtlRingSize
                nl ()
                1
            else
                if dmaBufValid maps then
                    for i in 0 .. rtlRingSize - 1 do bufRelease (rtlMapGet s s.rtlRxMap.[d] i)
                    dmaFree s.rtlTxDma.[d]
                    dmaFree s.rtlRxDma.[d]
                    dmaFree maps
                ndDrvFreeRings tx rx ctl evt
                0

let private rtlInit port limit (s: RtlState) (devices: Bdf[]) count =
    let mutable i = 0
    while i < count do
        if rtlInitOne port limit s s.rtlCount devices.[i] = 1 then s.rtlCount <- s.rtlCount + 1
        i <- i + 1
    s.rtlCount

// ============================================================================
// The driver process: one for all supported devices
// ============================================================================
let rtlSendStats (s: RtlState) (d: int) =
    ndDrvStatsX s.rtlEvtRing.[d] s.rtlRxCount.[d] s.rtlTxCount.[d] s.rtlRxDrops.[d] s.rtlTxDrops.[d]
                s.rtlIrqs.[d] s.rtlLost.[d] s.rtlTsoSegs.[d] 0 s.rtlRxCsumOk.[d] s.rtlFeatures.[d] |> ignore

let private rtlSetFeatures (s: RtlState) (d: int) (mask: int) =
    let features = mask &&& rtlCaps
    let changed = features ^^^ s.rtlFeatures.[d]
    if changed &&& (ndCapRxCsum ||| ndCapVlanRx) <> 0 then rtlRxMode s d features
    s.rtlFeatures.[d] <- features
    rtlSendStats s d

let rtlControl (s: RtlState) (d: int) (c: int) =
    let op = (c >>> 24) &&& 0xFF
    if op = ndCtlPromisc then
        s.rtlPromisc.[d] <- c &&& 1 <> 0
        rtlRxMode s d s.rtlFeatures.[d]
    if op = ndCtlStats then rtlSendStats s d
    if op = ndCtlFeatures then rtlSetFeatures s d c
    // ndCtlMcAdd: the hash filter is all-ones already; ndCtlMtu: 1500 only

// Like rtl_reset_work: reset the MAC, not the PHY or the stack endpoint.
// A failed reset leaves DMA references pinned; never hand live memory back.
let private rtlRecover (s: RtlState) d =
    rtlMask s d 0
    rtlReset s d
    if not s.rtlFailed.[d] then rtlConfigureMac s d
    if not s.rtlFailed.[d] then
        dmaRmb ()
        rtlTxReclaim s d
        for i in 0 .. rtlRingSize - 1 do
            let h = rtlMapGet s s.rtlTxMap.[d] i
            if h <> 0 then
                bufRelease h
                rtlMapSet s s.rtlTxMap.[d] i 0
                s.rtlTxDrops.[d] <- s.rtlTxDrops.[d] + 1
            let txD = rtlDesc s s.rtlTxDesc.[d] i
            kWr32 txD 0<bytes> (if i = rtlRingSize - 1 then descEor else 0)
            kWr32 txD 4<bytes> 0
            rtlRxArm s d i (rtlMapGet s s.rtlRxMap.[d] i)
        s.rtlTxHead.[d] <- 0
        s.rtlTxClean.[d] <- 0
        s.rtlRxNext.[d] <- 0
        s.rtlIrqPend.[d] <- 0
        s.rtlWdPend.[d] <- 0
        s.rtlWdIrq.[d] <- s.rtlIrqs.[d]
        if s.rtlFaultArm = -1 - d then s.rtlFaultArm <- 0
        s.rtlTxDeadline.[d] <- deadlineNever
        rtlHwStart s d
        rtlEnableIrqs s d
        rtlTag s d
        putS "MAC recovered\n"
    else
        let b = bdfOf s.rtlBus.[d] s.rtlDevN.[d] s.rtlFn.[d]
        pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
    rtlCheckLink s d
    rtlTxPump s d

// MSI/MSI-X fire on a rising edge of (IntrStatus & IntrMask): an event that
// lands between our read and the W1C ack would stay pending with no new
// message.  Like r8169 (rtl_irq_disable ... rtl_irq_enable), mask on entry and
// unmask at the end, so anything still pending re-fires.
let rtlService (s: RtlState) (d: int) =
    if s.rtlIrqMode.[d] = 1 || s.rtlIrqMode.[d] = 2 then rtlMask s d 0
    let st = rtlIsr s d
    if st <> 0 then rtlAck s d st
    if st &&& intSysErr <> 0 then rtlRecover s d
    else
        if st &&& intLinkChg <> 0 || s.rtlIrqMode.[d] = 0 then rtlCheckLink s d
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
            else rtlMask s d rtlIrqBits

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
    let st = if (rtlIsr s d &&& rtlIrqBits) <> 0 then 1 else 0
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

// An OWN bit that never clears is not a missed interrupt. Track progress
// independently of IRQ traffic so busy RX cannot conceal a stalled TX queue.
let private rtlTxWatchdog (s: RtlState) d =
    rtlCheckLink s d
    if s.rtlLink.[d] = 0 || s.rtlTxClean.[d] = s.rtlTxHead.[d] then s.rtlTxDeadline.[d] <- deadlineNever
    elif deadlineIsNever s.rtlTxDeadline.[d] then s.rtlTxDeadline.[d] <- deadlineInMs 5000L<ms>
    elif deadlinePassed s.rtlTxDeadline.[d] then
        rtlTxReclaim s d
        if not (deadlineIsNever s.rtlTxDeadline.[d]) then rtlRecover s d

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
          rtlGigabit = Array.zeroCreate rtlMaxDevs
          rtlPromisc = Array.zeroCreate rtlMaxDevs
          rtlTxDeadline = Array.zeroCreate rtlMaxDevs
          rtlFailed = Array.zeroCreate rtlMaxDevs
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
                if s.rtlFailed.[k] then
                    if watchdogTick then rtlCheckLink s k
                    if s.rtlTxPending.[k] <> 0 then rtlTxPump s k
                elif s.rtlIrqMode.[k] = 0 then
                    if pollTick || r <> NOT_READY then rtlService s k
                elif s.rtlIrqPend.[k] = 1 then
                    s.rtlIrqPend.[k] <- 0
                    rtlService s k
                else
                    // TX/control wake: only push TX; RX is the interrupt's job
                    if r <> NOT_READY then rtlTxPump s k
                    if watchdogTick then rtlWatchdog s k
                if watchdogTick && not s.rtlFailed.[k] then rtlTxWatchdog s k
                k <- k + 1

let rtlBoot port acpi =
    let entry = rtlFind () |> Option.map (fun (devices, count) ->
        let key = fwcfgFind "opt/fsc/rtl_fault"
        let fault =
            if key = 0 then 0
            else
                fwcfgSel key
                let n = fwcfgByte () - 48
                if n = 1 || n = 2 then n else 0
        devices, count, rtlIrqLimit (), fault)
    let p = ndSpawnRouted "rtl8125" port acpi entry rtlProc
    if entry.IsSome && p = 0<pid> then kernelPanic "rtl8125 wiring"
    putS "[RTL8125] driver pid="
    putd (int p)
    nl ()
