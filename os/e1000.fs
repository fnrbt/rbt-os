[<AutoOpen>]
module E1000

// Intel 82540EM/82545EM copper (PCI) and 82574L (PCIe). Queue zero,
// legacy descriptors. The poller owns both rings and their references.
type private Adapter = PciCopper of IoPort | I82574L

let private isPcie adapter =
    match adapter with
    | PciCopper _ -> false
    | I82574L -> true
let private count = 128
let private next i = (i + 1) &&& (count - 1)
let private rxControl = 0x04008002  // SECRC | BAM | EN, 2048 bytes, MO=0
let private txControl = 0x0100000A ||| (15 <<< 4) ||| (63 <<< 12) // RTLC, PSP, EN, CT, COLD

// Two 128 x 16 byte rings fit in one aligned page, neither crosses 64 KiB.
// Only bus addresses go into those rings. The handle maps live on our heap.
// 82545 erratum 23 also applies to RX buffers. Each ndBufAlloc returns a
// whole page: 32 bytes of headroom plus 2048 writable bytes fit in it.
type private E1000State = {
    regs: MmioBase
    desc: DmaBuf
    rx: int
    tx: int
    ctl: int
    evt: int
    rxBuf: int[]
    txBuf: int[]
    mutable rxNext: int
    mutable discarding: bool
    mutable txNext: int
    mutable txClean: int
    mutable speed: int
    mutable received: int
    mutable sent: int
    mutable rxDrops: int
    mutable txDrops: int
    multicast: int[]
    mutable rxMode: int
    mutable stalledAt: Deadline
    mutable fault: bool
}

let private rxDesc s i = ringSlotK s.desc 16<bytes> i
let private txDesc s i = ringSlotK s.desc 16<bytes> (count + i)

// Return the completed read, or -1 on timeout or a disconnected device.
let private waitReg regs off mask bits timeout =
    let limit = deadlineInMs timeout
    let mutable v = regRd32 regs off
    while v <> -1 && v &&& mask <> bits && not (deadlinePassed limit) do
        delayUs 10
        v <- regRd32 regs off
    if v &&& mask = bits then v else -1

// On 82574 the firmware shares MDIO with the host. Request ownership
// through EXTCNF_CTRL before reset, then reacquire it for PHY programming.
let private releaseMdio regs =
    regWr32 regs 0xF00<regoff> (regRd32 regs 0xF00<regoff> &&& ~~~0x20)

let private acquireMdio regs =
    let limit = deadlineInMs 20L<ms>
    let mutable owned = false
    while not owned && not (deadlinePassed limit) do
        regWr32 regs 0xF00<regoff> (regRd32 regs 0xF00<regoff> ||| 0x20)
        let v = regRd32 regs 0xF00<regoff>
        owned <- v <> -1 && v &&& 0x20 <> 0
        if not owned then delayUs 2000
    if not owned then releaseMdio regs
    owned

let private resetMac regs adapter =
    let ctrl = regRd32 regs 0<regoff> ||| (1 <<< 26)
    match adapter with
    | PciCopper port ->
        // PCI reset-write erratum: use the indexed I/O port.
        ioWr32 port 0<regoff> 0
        ioWr32 port 4<regoff> ctrl
        delayUs 5000
        regRd32 regs 0<regoff> &&& (1 <<< 26) = 0
    | I82574L ->
        if not (acquireMdio regs) then false
        else
            regWr32 regs 0<regoff> ctrl
            releaseMdio regs
            // EECD.AUTO_RD marks NVM reload, not the end of PHY configuration.
            if waitReg regs 0x10<regoff> 0x200 0x200 20L<ms> = -1 then false
            else
                delayUs 25000
                regRd32 regs 0<regoff> &&& (1 <<< 26) = 0

let private reset b regs adapter =
    pciIntxDisable b
    let pcie = isPcie adapter
    pciEnable b true (not pcie) false
    // Stop new PCIe requests, then drain transactions before MAC reset.
    if pcie then regWr32 regs 0<regoff> (regRd32 regs 0<regoff> ||| 4)
    let drained = not pcie || waitReg regs 8<regoff> 0x80000 0 80L<ms> <> -1
    regWr32 regs 0xD8<regoff> -1 // IMC
    regWr32 regs 0x100<regoff> 0
    regWr32 regs 0x400<regoff> 8
    regRd32 regs 8<regoff> |> ignore
    delayUs 10000
    pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
    let ready = drained && resetMac regs adapter
    if ready then
        regWr32 regs 0xD8<regoff> -1
        regRd32 regs 0xC0<regoff> |> ignore // drain ICR
        regWr32 regs 0x5800<regoff> 0       // WUC
        regWr32 regs 0x5820<regoff> (regRd32 regs 0x5820<regoff> &&& ~~~0x2000) // no ASF ARP filtering
    ready

// Read the permanent station address, not a firmware-programmed RAR.
let private eepromWord regs pcie index =
    // EERD on 82574 has a 14-bit address just above START and DONE.
    let shift = if pcie then 2 else 8
    let doneBit = if pcie then 2 else 16
    regWr32 regs 0x14<regoff> ((index <<< shift) ||| 1)
    let v = waitReg regs 0x14<regoff> doneBit doneBit 5L<ms>
    if v = -1 then -1 else (v >>> 16) &&& 0xFFFF

// Clause 22 MDIC write to PHY address 1. Wait for READY and reject ERROR.
let private writePhy regs index value =
    regWr32 regs 0x20<regoff> (0x04200000 ||| (index <<< 16) ||| value)
    let mdic = waitReg regs 0x20<regoff> 0x10000000 0x10000000 5L<ms>
    mdic &&& 0x40000000 = 0

let private configureLink regs pcie lo hi (multicast: int[]) =
    regWr32 regs 0x5400<regoff> lo
    regWr32 regs 0x5404<regoff> (hi ||| (1 <<< 31)) // RAH.AV
    for i in 1 .. 15 do regWr32 regs ((0x5404 + i * 8) * 1<regoff>) 0
    for i in 0 .. 127 do regWr32 regs ((0x5200 + i * 4) * 1<regoff>) multicast.[i]
    // Unforce speed/duplex, disable VLAN stripping and pause. On 82574
    // also clear reserved bit 29 and release GIO_MASTER_DISABLE.
    let clear = if pcie then 0x7800180C else 0x58001808
    regWr32 regs 0<regoff> ((regRd32 regs 0<regoff> &&& ~~~clear) ||| 0x40)
    if pcie && not (acquireMdio regs) then false
    else
        // Advertise 10/100 both duplex modes and 1000 full, restart autoneg.
        let ok = writePhy regs 4 0x01E1 && writePhy regs 9 0x0200 && writePhy regs 0 0x1200
        if pcie then releaseMdio regs
        ok

let private configureRing regs offset addr =
    regWr32 regs offset (dmaLo32 addr)
    regWr32 regs (offset + 4<regoff>) (dmaHi32 addr)
    regWr32 regs (offset + 8<regoff>) (count * 16)
    regWr32 regs (offset + 16<regoff>) 0 // head
    regWr32 regs (offset + 24<regoff>) 0 // tail

let private start b pcie s =
    let regs = s.regs
    if pcie then
        // 82574 initialization and PCIe completion errata (Linux e1000e,
        // e1000_initialize_hw_bits_82571). Preserve the TARC queue enable.
        regWr32 regs 0x18<regoff> ((regRd32 regs 0x18<regoff> &&& ~~~0x800000) ||| 0x10400000) // DRV_LOAD
        regWr32 regs 0x3840<regoff> ((regRd32 regs 0x3840<regoff> &&& ~~~0x78000000) ||| 0x04000000)
        regWr32 regs 0x5B00<regoff> (regRd32 regs 0x5B00<regoff> ||| 0x08400000)
        regWr32 regs 0x5B64<regoff> (regRd32 regs 0x5B64<regoff> ||| 1)
        regWr32 regs 0x5008<regoff> (regRd32 regs 0x5008<regoff> &&& ~~~0x8000) // RFCTL.EXTEN=0
        regWr32 regs 0x5000<regoff> 0 // RXCSUM defaults to enabled
    configureRing regs 0x2800<regoff> (dmaBufDma s.desc)
    configureRing regs 0x3800<regoff> (ringSlotDma s.desc 16<bytes> count)
    regWr32 regs 0x410<regoff> (8 ||| (8 <<< 10) ||| (6 <<< 20)) // copper TIPG
    // TXDCTL: descriptor-granular writeback, 82574 counts descriptors.
    regWr32 regs 0x3828<regoff> (if pcie then 0x01410000 else 0x01010000)
    regRd32 regs 0x4010<regoff> |> ignore // clear missed packets
    dmaWmb ()
    pciEnable b true false true
    regWr32 regs 0x400<regoff> txControl
    regWr32 regs 0x100<regoff> s.rxMode
    regWr32 regs 0x2818<regoff> (count - 1) // RDT: one slot stays empty

let private setRx s i h =
    s.rxBuf.[i] <- h
    kWrDma (rxDesc s i) 0<bytes> (dmaOfKva (ndFrameK h))

let private receive s =
    let mutable more = true
    let mutable last = -1
    while more do
        let i = s.rxNext
        let d = rxDesc s i
        if kRd8 d 12<bytes> &&& 1 = 0 then more <- false
        else
            dmaRmb ()
            let eop = kRd8 d 12<bytes> &&& 2 <> 0
            let len = kRd16 d 8<bytes>
            // A standard frame fits a single descriptor. Discard through
            // EOP, never deliver the final fragment as a standalone frame.
            if eop then
                let valid = not s.discarding && len >= 14 && len <= 1518 && kRd8 d 13<bytes> &&& 0x97 = 0
                let replacement = if valid then ndBufAlloc () else 0
                if replacement = 0 then s.rxDrops <- s.rxDrops + 1
                else
                    let frame = s.rxBuf.[i]
                    setRx s i replacement
                    ndSetLen frame len
                    if ndDrvDeliver s.rx frame = 1 then s.received <- s.received + 1
                    else s.rxDrops <- s.rxDrops + 1
            s.discarding <- not eop
            // Invalid frame or allocation failure: reuse the same buffer.
            kWr64 d 8<bytes> 0L
            s.rxNext <- next i
            last <- i
    if last >= 0 then
        dmaWmb ()
        regWr32 s.regs 0x2818<regoff> last
    last >= 0

let private transmit s =
    // Reclaim only after DD, not just TDH advancement: the latter does not
    // imply that hardware is finished reading the frame.
    while s.txClean <> s.txNext && kRd8 (txDesc s s.txClean) 12<bytes> &&& 1 <> 0 do
        dmaRmb ()
        let i = s.txClean
        if kRd8 (txDesc s i) 12<bytes> &&& 14 <> 0 then s.txDrops <- s.txDrops + 1
        else s.sent <- s.sent + 1
        bufRelease s.txBuf.[i]
        s.txBuf.[i] <- 0
        s.txClean <- next i
        s.stalledAt <- deadlineNever
    let first = s.txNext
    let mutable more = true
    while more && next s.txNext <> s.txClean do
        let frame = ringTryRead s.tx
        if frame <= 0 then more <- false
        elif bufTake frame = 1 then
            let len = ndLen frame
            if s.speed <= 0 || len < 14 || len > 1518 || ndFlags frame <> 0 then
                s.txDrops <- s.txDrops + 1
                bufRelease frame
            else
                let i = s.txNext
                let d = txDesc s i
                s.txBuf.[i] <- frame
                kWrDma d 0<bytes> (dmaOfKva (ndFrameK frame))
                kWr32 d 8<bytes> (0x0B000000 ||| len) // RS | IFCS | EOP
                kWr32 d 12<bytes> 0
                s.txNext <- next i
    if first <> s.txNext then
        dmaWmb ()
        // Withhold the tail until the real watchdog recovers this queue.
        if not s.fault then regWr32 s.regs 0x3818<regoff> s.txNext
    first <> s.txNext

let private control s word =
    let op = word >>> 24
    let arg = word &&& 0xFFFFFF
    if op = ndCtlStats || op = ndCtlFeatures then
        s.rxDrops <- s.rxDrops + regRd32 s.regs 0x4010<regoff>
        ndDrvStatsX s.evt s.received s.sent s.rxDrops s.txDrops 0 0 0 0 0 ndCapMulticastHash |> ignore
    elif op = ndCtlMcAdd then
        let i = (arg >>> 5) &&& 127
        s.multicast.[i] <- s.multicast.[i] ||| (1 <<< (arg &&& 31))
        regWr32 s.regs ((0x5200 + 4 * i) * 1<regoff>) s.multicast.[i]
    elif op = ndCtlPromisc then
        s.rxMode <- if arg = 0 then rxControl else rxControl ||| 0x18
        regWr32 s.regs 0x100<regoff> s.rxMode

let private checkLink s =
    let st = regRd32 s.regs 8<regoff>
    let speed =
        if st = -1 || st &&& 2 = 0 then 0
        elif st &&& 0x80 <> 0 then 1000
        elif st &&& 0x40 <> 0 then 100
        else 10
    if speed <> s.speed && ndDrvLink s.evt (if speed = 0 then 0 else 1) speed = 1 then
        s.speed <- speed

// Linux e1000_clean_tx_irq / e1000e: require outstanding work, lack of
// progress and no flow-control pause. New posts cannot extend the deadline.
let private txHung s =
    if s.txClean = s.txNext || regRd32 s.regs 8<regoff> &&& 0x10 <> 0 then
        s.stalledAt <- deadlineNever
        false
    elif deadlineIsNever s.stalledAt then
        let timeout = if s.speed = 10 then 16000L<ms> elif s.speed = 100 then 10000L<ms> else 1000L<ms>
        s.stalledAt <- deadlineInMs timeout
        false
    else deadlinePassed s.stalledAt && kRd8 (txDesc s s.txClean) 12<bytes> &&& 1 = 0

let private recover b adapter lo hi s =
    let pcie = isPcie adapter
    if not (reset b s.regs adapter) then false
    else
        // The old DMA engine is quiescent. Never replay a possibly
        // transmitted packet, or post an old DD in a fresh queue.
        dmaRmb ()
        while s.txClean <> s.txNext do
            let i = s.txClean
            bufRelease s.txBuf.[i]
            s.txBuf.[i] <- 0
            s.txDrops <- s.txDrops + 1
            s.txClean <- next i
        s.rxNext <- 0
        s.txClean <- 0
        s.txNext <- 0
        s.discarding <- false
        s.stalledAt <- deadlineNever
        s.fault <- false
        kZero (dmaBufK s.desc) 4096<bytes>
        for i in 0 .. count - 1 do setRx s i s.rxBuf.[i]
        if not (configureLink s.regs pcie lo hi s.multicast) then false
        else
            start b pcie s
            checkLink s
            putS "[E1000] TX watchdog recovered\n"
            true

let private poll b adapter lo hi s =
    let ctl = Recv s.ctl
    let mutable linkAt = deadlineInMs 0L<ms>
    let mutable online = true
    while true do
        let tick = deadlinePassed linkAt
        if tick then
            if online then checkLink s
            elif s.speed <> 0 && ndDrvLink s.evt 0 0 = 1 then s.speed <- 0
            linkAt <- deadlineInMs 100L<ms>
        if not online then
            let h = ringTryRead s.tx
            if h > 0 && bufTake h = 1 then
                bufRelease h
                s.txDrops <- s.txDrops + 1
        let received = online && receive s
        let posted = online && transmit s
        if tick && online && txHung s then
            online <- recover b adapter lo hi s
            if not online then putS "[E1000] reset failed, DMA stopped\n"
        // Bound latency without keeping a core runnable on an idle link.
        let word =
            if received || posted then
                yieldProc ()
                ringTryRead s.ctl
            else syncUntil ctl (deadlineInMs 1L<ms>)
        if word > 0 && (online || word >>> 24 = ndCtlStats) then control s word

let private attach port b regs adapter lo hi multicast fault =
    let pcie = isPcie adapter
    let s =
        { regs = regs; desc = dmaPagesTry 1<pages>
          tx = ringCreate 256; rx = ringCreate 256; ctl = ringCreate 16; evt = ringCreate 16
          rxBuf = Array.zeroCreate count; txBuf = Array.zeroCreate count
          rxNext = 0; discarding = false; txNext = 0; txClean = 0; speed = -1
          multicast = multicast; rxMode = rxControl; stalledAt = deadlineNever; fault = fault
          received = 0; sent = 0; rxDrops = 0; txDrops = 0 }
    let mutable ready = dmaBufValid s.desc && s.tx <> 0 && s.rx <> 0 && s.ctl <> 0 && s.evt <> 0
    let mutable i = 0
    while ready && i < count do
        let frame = ndBufAlloc ()
        if frame = 0 then ready <- false
        else
            setRx s i frame
            i <- i + 1
    if ready && ndDrvRegister port ndKindE1000 ndCapMulticastHash 1500 (int b) lo hi s.tx s.rx s.ctl s.evt = 1 then
        start b pcie s
        if pcie then putS "[E1000] 82574L polling\n"
        elif pciRd16 b 2<regoff> = 0x100F then putS "[E1000] 82545EM polling\n"
        else putS "[E1000] 82540EM polling\n"
        if fault then putS "[E1000] fault: withholding TX tail\n"
        poll b adapter lo hi s
    else
        // The NIC has never owned a descriptor on this path.
        for j in 0 .. i - 1 do bufRelease s.rxBuf.[j]
        dmaFree s.desc
        ndDrvFreeRings s.tx s.rx s.ctl s.evt
        putS "[E1000] allocation or registration failed\n"

let private e1000Proc (port, _, (b: Bdf, adapter, fault)) =
    bufCapStrict ()
    let regs = barMap (pciBarOf b 0)
    if not (reset b regs adapter) then putS "[E1000] reset failed\n"
    else
        let pcie = isPcie adapter
        let w0 = eepromWord regs pcie 0
        let w1 = eepromWord regs pcie 1
        let hi = eepromWord regs pcie 2
        let lo = w0 ||| (w1 <<< 16)
        let multicast = Array.zeroCreate<int> 128
        if w0 < 0 || w1 < 0 || hi < 0 || lo &&& 1 <> 0 || (lo ||| hi) = 0 then
            putS "[E1000] invalid EEPROM station address\n"
        elif not (configureLink regs pcie lo hi multicast) then putS "[E1000] PHY setup failed\n"
        else attach port b regs adapter lo hi multicast fault

let private findAdapter id =
    let mutable i = pciFindId 0x8086 id 0
    let mutable device = None
    while i >= 0 && device.IsNone do
        let b = pciEntBdf i
        let mem = pciBarOf b 0
        if pciClassOf i = 0x020000 && pciHdrOf i = 0 && barIsMem mem && not (barIs64 mem) &&
           barBytes mem = 131072L<bytes> then
            if id = 0x10D3 then device <- Some (b, I82574L)
            else
                let io = if barIsIo (pciBarOf b 1) then pciBarOf b 1 else pciBarOf b 2
                if barIsIo io && int (barPort io) <> 0 && barBytes io >= 8L<bytes> then
                    device <- Some (b, PciCopper (barPort io))
        if device.IsNone then i <- pciFindId 0x8086 id (i + 1)
    device

let e1000Boot port =
    // One service port: retain the original choice on mixed systems.
    let legacy = findAdapter 0x100E
    let primary = if legacy.IsSome then legacy else findAdapter 0x10D3
    let device = if primary.IsSome then primary else findAdapter 0x100F
    let entry = device |> Option.map (fun (b, adapter) ->
        let key = fwcfgFind "opt/fsc/e1000_fault"
        if key <> 0 then fwcfgSel key
        b, adapter, (key <> 0 && fwcfgByte () = 49))
    let p = ndSpawnRouted "e1000" port None entry e1000Proc
    if device.IsSome && p = 0<pid> then kernelPanic "e1000 wiring"
