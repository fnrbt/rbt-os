[<AutoOpen>]
module E1000

// Intel 82540EM (8086:100e). One poller owns the device, both legacy
// descriptor rings and their outstanding buf references. No packet copies,
// interrupt routing or checksum/segmentation offloads.
let private count = 128
let private next i = (i + 1) &&& (count - 1)
let private rxControl = 0x04008002  // SECRC | BAM | EN, 2048 bytes, MO=0
let private txControl = 0x0100000A ||| (15 <<< 4) ||| (63 <<< 12) // RTLC, PSP, EN, CT, COLD

// Two 128 x 16 byte rings fit in one aligned page, neither crosses 64 KiB.
// Only bus addresses go into those rings. The handle maps live on our heap.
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
}

let private rxDesc s i = ringSlotK s.desc 16<bytes> i
let private txDesc s i = ringSlotK s.desc 16<bytes> (count + i)

// Follow e1000_reset_hw: stop both engines and drain posted writes before
// reset. 82540 has a PCI reset-write erratum; use its indexed I/O port.
let private reset b regs port =
    pciIntxDisable b
    pciEnable b true true false
    regWr32 regs 0xD8<regoff> -1 // IMC
    regWr32 regs 0x100<regoff> 0
    regWr32 regs 0x400<regoff> 8
    regRd32 regs 8<regoff> |> ignore
    delayUs 10000
    pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
    let ctrl = regRd32 regs 0<regoff>
    ioWr32 port 0<regoff> 0
    ioWr32 port 4<regoff> (ctrl ||| (1 <<< 26))
    delayUs 5000
    let ready = regRd32 regs 0<regoff> &&& (1 <<< 26) = 0
    if ready then
        regWr32 regs 0xD8<regoff> -1
        regRd32 regs 0xC0<regoff> |> ignore // drain ICR
        regWr32 regs 0x5800<regoff> 0       // WUC
        regWr32 regs 0x5820<regoff> (regRd32 regs 0x5820<regoff> &&& ~~~0x2000) // no ASF ARP filtering
    ready

// Read the permanent station address, not a firmware-programmed RAR.
let private eepromWord regs index =
    regWr32 regs 0x14<regoff> ((index <<< 8) ||| 1)
    let limit = deadlineInMs 5L<ms>
    let mutable v = regRd32 regs 0x14<regoff>
    while v &&& 16 = 0 && not (deadlinePassed limit) do
        delayUs 5
        v <- regRd32 regs 0x14<regoff>
    if v &&& 16 = 0 || v = -1 then -1 else (v >>> 16) &&& 0xFFFF

// Clause 22 MDIC write to PHY address 1. Wait for READY and reject ERROR.
let private writePhy regs index value =
    regWr32 regs 0x20<regoff> (0x04200000 ||| (index <<< 16) ||| value)
    let limit = deadlineInMs 5L<ms>
    let mutable mdic = 0
    while mdic &&& 0x10000000 = 0 && not (deadlinePassed limit) do
        delayUs 10
        mdic <- regRd32 regs 0x20<regoff>
    mdic &&& 0x50000000 = 0x10000000

let private configureLink regs lo hi =
    regWr32 regs 0x5400<regoff> lo
    regWr32 regs 0x5404<regoff> (hi ||| (1 <<< 31)) // RAH.AV
    for i in 1 .. 15 do regWr32 regs ((0x5404 + i * 8) * 1<regoff>) 0
    for i in 0 .. 127 do regWr32 regs ((0x5200 + i * 4) * 1<regoff>) 0
    let ctrl = regRd32 regs 0<regoff>
    // Set link up, unforce speed/duplex, disable VLAN stripping and pause.
    regWr32 regs 0<regoff> ((ctrl &&& ~~~0x58001808) ||| 0x40)
    // Advertise 10/100 both duplex modes and 1000 full, restart autoneg.
    writePhy regs 4 0x01E1 && writePhy regs 9 0x0200 && writePhy regs 0 0x1200

let private configureRing regs offset addr =
    regWr32 regs offset (dmaLo32 addr)
    regWr32 regs (offset + 4<regoff>) (dmaHi32 addr)
    regWr32 regs (offset + 8<regoff>) (count * 16)
    regWr32 regs (offset + 16<regoff>) 0 // head
    regWr32 regs (offset + 24<regoff>) 0 // tail

let private start b s =
    let regs = s.regs
    configureRing regs 0x2800<regoff> (dmaBufDma s.desc)
    configureRing regs 0x3800<regoff> (ringSlotDma s.desc 16<bytes> count)
    regWr32 regs 0x410<regoff> (8 ||| (8 <<< 10) ||| (6 <<< 20)) // copper TIPG
    regWr32 regs 0x3828<regoff> 0x01010000 // TXDCTL: descriptor-granular writeback
    regRd32 regs 0x4010<regoff> |> ignore // clear missed packets
    dmaWmb ()
    pciEnable b true false true
    regWr32 regs 0x400<regoff> txControl
    regWr32 regs 0x100<regoff> rxControl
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
        regWr32 s.regs 0x3818<regoff> s.txNext
    first <> s.txNext

let private control s word =
    let op = word >>> 24
    let arg = word &&& 0xFFFFFF
    if op = ndCtlStats || op = ndCtlFeatures then
        s.rxDrops <- s.rxDrops + regRd32 s.regs 0x4010<regoff>
        ndDrvStatsX s.evt s.received s.sent s.rxDrops s.txDrops 0 0 0 0 0 ndCapMulticastHash |> ignore
    elif op = ndCtlMcAdd then
        let off = (0x5200 + ((arg >>> 5) &&& 127) * 4) * 1<regoff>
        regWr32 s.regs off (regRd32 s.regs off ||| (1 <<< (arg &&& 31)))
    elif op = ndCtlPromisc then
        regWr32 s.regs 0x100<regoff> (if arg = 0 then rxControl else rxControl ||| 0x18)

let private checkLink s =
    let st = regRd32 s.regs 8<regoff>
    let speed =
        if st = -1 || st &&& 2 = 0 then 0
        elif st &&& 0x80 <> 0 then 1000
        elif st &&& 0x40 <> 0 then 100
        else 10
    if speed <> s.speed && ndDrvLink s.evt (if speed = 0 then 0 else 1) speed = 1 then
        s.speed <- speed

let private poll s =
    let ctl = Recv s.ctl
    let mutable linkAt = deadlineInMs 0L<ms>
    while true do
        if deadlinePassed linkAt then
            checkLink s
            linkAt <- deadlineInMs 100L<ms>
        let received = receive s
        let posted = transmit s
        // Bound latency without keeping a core runnable on an idle link.
        let word =
            if received || posted then
                yieldProc ()
                ringTryRead s.ctl
            else syncUntil ctl (deadlineInMs 1L<ms>)
        if word > 0 then control s word

let private attach port b regs lo hi =
    let s =
        { regs = regs; desc = dmaPagesTry 1<pages>
          tx = ringCreate 256; rx = ringCreate 256; ctl = ringCreate 16; evt = ringCreate 16
          rxBuf = Array.zeroCreate count; txBuf = Array.zeroCreate count
          rxNext = 0; discarding = false; txNext = 0; txClean = 0; speed = -1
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
        start b s
        putS "[E1000] 82540EM polling\n"
        poll s
    else
        // The NIC has never owned a descriptor on this path.
        for j in 0 .. i - 1 do bufRelease s.rxBuf.[j]
        dmaFree s.desc
        ndDrvFreeRings s.tx s.rx s.ctl s.evt
        putS "[E1000] allocation or registration failed\n"

let private e1000Proc (port, _, (b: Bdf, io)) =
    bufCapStrict ()
    let regs = barMap (pciBarOf b 0)
    if not (reset b regs io) then putS "[E1000] reset failed\n"
    else
        let w0 = eepromWord regs 0
        let w1 = eepromWord regs 1
        let hi = eepromWord regs 2
        let lo = w0 ||| (w1 <<< 16)
        if w0 < 0 || w1 < 0 || hi < 0 || lo &&& 1 <> 0 || (lo ||| hi) = 0 then
            putS "[E1000] invalid EEPROM station address\n"
        elif not (configureLink regs lo hi) then putS "[E1000] PHY setup failed\n"
        else attach port b regs lo hi

let e1000Boot port =
    let mutable i = pciFindId 0x8086 0x100E 0
    let mutable device = None
    while i >= 0 && device.IsNone do
        let b = pciEntBdf i
        let mem = pciBarOf b 0
        let io = if barIsIo (pciBarOf b 1) then pciBarOf b 1 else pciBarOf b 2
        if pciClassOf i = 0x020000 && pciHdrOf i = 0 && barIsMem mem && not (barIs64 mem) &&
           barBytes mem = 131072L<bytes> && barIsIo io && int (barPort io) <> 0 && barBytes io >= 8L<bytes> then
            device <- Some (b, barPort io)
        else i <- pciFindId 0x8086 0x100E (i + 1)
    let p = ndSpawnRouted "e1000" port None device e1000Proc
    if device.IsSome && p = 0<pid> then kernelPanic "e1000 wiring"
