[<AutoOpen>]
module E1000

// Intel copper, queue zero, legacy descriptors. The driver owns both
// rings and their references. PCH LAN shares its PHY with the Intel ME.
type private Adapter = PciCopper of IoPort | I82544GC of IoPort | I82574L | I219

let private isPcie adapter =
    match adapter with
    | PciCopper _ | I82544GC _ -> false
    | I82574L | I219 -> true

let private isPch adapter =
    match adapter with
    | I219 -> true
    | _ -> false

let private is82544 adapter =
    match adapter with
    | I82544GC _ -> true
    | _ -> false

let private count = 128
let private next i = (i + 1) &&& (count - 1)
let private rxControl = 0x04008002  // SECRC | BAM | EN, 2048 bytes, MO=0
let private txControl = 0x0100000A ||| (15 <<< 4) ||| (63 <<< 12) // RTLC, PSP, EN, CT, COLD

// Two 128 x 16 byte rings fit in one aligned page, neither crosses 64 KiB.
// Only bus addresses go into those rings. The handle maps live on our heap.
// 82545 erratum 23 also applies to RX buffers. Each ndBufAlloc returns a
// whole page: 32 bytes of headroom plus 2048 writable bytes fit in it.
type private E1000State = {
    adapter: Adapter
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
    irq: IrqWait
    mutable route: int
    mutable irqs: int
    mutable linkWait: Event option
    mutable phyRetry: Deadline
    mutable phyAttempts: int
    mutable fault: int
}

let private rxDesc s i = ringSlotK s.desc 16<bytes> i
let private txDesc s i = ringSlotK s.desc 16<bytes> (count + i)

// Return the completed read, or -1 on timeout or a disconnected device.
let private waitReg regs off mask bits timeout =
    let limit = deadlineInMs timeout
    let interval = if timeout >= 100L<ms> then 1000 else 10
    let mutable v = regRd32 regs off
    while v <> -1 && v &&& mask <> bits && not (deadlinePassed limit) do
        delayUs interval
        v <- regRd32 regs off
    if v &&& mask = bits then v else -1

let private update regs off clear set =
    regWr32 regs off ((regRd32 regs off &&& ~~~clear) ||| set)

// On 82574 and PCH the firmware shares MDIO with the host. Request
// ownership through EXTCNF_CTRL; never take an already held PCH SWFLAG.
let private releaseMdio regs =
    let v = regRd32 regs 0xF00<regoff>
    if v <> -1 then regWr32 regs 0xF00<regoff> (v &&& ~~~0x20)

let private acquireMdio regs =
    let limit = deadlineInMs 20L<ms>
    let mutable owned = false
    while not owned && not (deadlinePassed limit) do
        let cur = regRd32 regs 0xF00<regoff>
        if cur <> -1 then regWr32 regs 0xF00<regoff> (cur ||| 0x20)
        let v = regRd32 regs 0xF00<regoff>
        owned <- v <> -1 && v &&& 0x20 <> 0
        if not owned then delayUs 2000
    if not owned then releaseMdio regs
    owned

let private acquirePch regs =
    let ext = waitReg regs 0xF00<regoff> 0x20 0 100L<ms>
    if ext = -1 then false
    else
        regWr32 regs 0xF00<regoff> (ext ||| 0x20)
        if waitReg regs 0xF00<regoff> 0x20 0x20 100L<ms> <> -1 then true
        else
            releaseMdio regs
            false

// Clause 22. PCH uses address 2 for the copper PHY but address 1 for
// the page selector and port control pages. Verify the echoed register.
let private mdic regs phy index command =
    regWr32 regs 0x20<regoff> (command ||| (phy <<< 21) ||| (index <<< 16))
    let v = waitReg regs 0x20<regoff> 0x10000000 0x10000000 96L<ms>
    if v &&& 0x43FF0000 <> ((phy <<< 21) ||| (index <<< 16)) then -1 else v &&& 0xFFFF

let private readPhy regs phy index = mdic regs phy index 0x08000000
let private writePhy regs phy index value = mdic regs phy index (0x04000000 ||| (value &&& 0xFFFF)) >= 0
let private modifyPhy regs phy index clear set =
    let v = readPhy regs phy index
    v >= 0 && writePhy regs phy index ((v &&& ~~~clear) ||| set)

let private page regs n = writePhy regs 1 31 (n <<< 5)

// Linux e1000_disable_ulp_lpt_lp: the ME owns ultra-low-power exit
// if present. Otherwise power-cycle LANPHYPC and release SMBus on both
// sides of the MAC/PHY interconnect before accessing the copper page.
let private pchWake regs =
    if regRd32 regs 0x5B54<regoff> &&& 0x8000 <> 0 then
        update regs 0x5B50<regoff> 0x800 0x1000
        let awake = waitReg regs 0x5B54<regoff> 0x400 0 2500L<ms> <> -1
        update regs 0x5B50<regoff> 0x1000 0
        awake
    elif not (acquirePch regs) then false
    else
        update regs 0x3C<regoff> 0x0C000000 0x08000000
        update regs 0<regoff> 0x20000 0x10000
        regRd32 regs 8<regoff> |> ignore
        delayUs 20
        update regs 0<regoff> 0x10000 0
        waitReg regs 0x18<regoff> 4 4 105L<ms> |> ignore
        delayUs 30000
        let mutable smb = page regs 769 && modifyPhy regs 1 23 1 0
        if not smb then
            update regs 0x18<regoff> 0 0x800
            delayUs 50000
            smb <- page regs 769 && modifyPhy regs 1 23 1 0
        update regs 0x18<regoff> 0x800 0
        let awake =
            smb && page regs 770 && modifyPhy regs 1 17 0 0x4000 &&
            page regs 779 && modifyPhy regs 1 16 0x1D75 0 && modifyPhy regs 1 16 0 1
        if awake then update regs 0xE4<regoff> 0x20 0
        releaseMdio regs
        awake

let private resetPch regs keepLink =
    // Never power-cycle the PHY against ME policy (FWSM.RSPCIPHY).
    // An isolated TX stall with live carrier needs only a MAC reset.
    let ready = keepLink || (waitReg regs 0x5B54<regoff> 0x40 0x40 300L<ms> <> -1 && pchWake regs)
    if not ready || not (acquirePch regs) then false
    else
        // Global reset drops SWFLAG. A posted-write flush here can hang
        // the PCH. Only a PHY reset initiates a new LAN configuration.
        update regs 0<regoff> 0x80000000 (if keepLink then 0x04000000 else 0x84000000)
        delayUs 20000
        let status = if keepLink then regRd32 regs 8<regoff> else waitReg regs 8<regoff> 0x200 0x200 150L<ms>
        if status = -1 then false
        else
            regWr32 regs 8<regoff> (status &&& ~~~0x600) // acknowledge LAN_INIT_DONE and PHYRA
            if not keepLink then delayUs 10000
            regRd32 regs 0<regoff> &&& 0x84000000 = 0

let private resetMac regs adapter keepLink =
    let ctrl = regRd32 regs 0<regoff> ||| (1 <<< 26)
    match adapter with
    | PciCopper port | I82544GC port ->
        // PCI reset-write erratum: use the indexed I/O port.
        ioWr32 port 0<regoff> 0
        ioWr32 port 4<regoff> ctrl
        if is82544 adapter then
            // Older silicon needs an explicit EEPROM reload.
            delayUs 10
            update regs 0x18<regoff> 0 0x2000
            regRd32 regs 8<regoff> |> ignore
        delayUs 5000
        regRd32 regs 0<regoff> &&& (1 <<< 26) = 0
    | I219 -> resetPch regs keepLink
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

let private reset b regs adapter keepLink =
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
    let ready = drained && resetMac regs adapter keepLink
    if ready then
        regWr32 regs 0xD8<regoff> -1
        regRd32 regs 0xC0<regoff> |> ignore // drain ICR
        if not (is82544 adapter) then
            regWr32 regs 0x5800<regoff> 0       // WUC
            if not (isPch adapter) then update regs 0x5820<regoff> 0x2000 0 // no ASF ARP filtering
    ready

// 82544GC has a 64-word Microwire EEPROM, no EERD. Send READ
// (110) plus the six-bit word address, then sample DO MSB first.
let private eecd regs bits =
    regWr32 regs 0x10<regoff> bits
    regRd32 regs 8<regoff> |> ignore
    delayUs 50

let private microwire regs index =
    let idle = regRd32 regs 0x10<regoff> &&& ~~~15
    eecd regs idle
    let cs = idle ||| 2
    eecd regs cs
    let command = (6 <<< 6) ||| index
    for i in 0 .. 8 do
        let bits = cs ||| (((command >>> (8 - i)) &&& 1) <<< 2)
        eecd regs bits
        eecd regs (bits ||| 1)
        eecd regs bits
    eecd regs cs
    let mutable value = 0
    for i in 1 .. 16 do
        eecd regs (cs ||| 1)
        value <- (value <<< 1) ||| ((regRd32 regs 0x10<regoff> >>> 3) &&& 1)
        eecd regs cs
    eecd regs idle
    value

let private eepromWord regs adapter index =
    if is82544 adapter then microwire regs index
    else
        // EERD on 82574 has a 14-bit address just above START and DONE.
        let shift = if isPcie adapter then 2 else 8
        let doneBit = if isPcie adapter then 2 else 16
        regWr32 regs 0x14<regoff> ((index <<< shift) ||| 1)
        let v = waitReg regs 0x14<regoff> doneBit doneBit 5L<ms>
        if v = -1 then -1 else (v >>> 16) &&& 0xFFFF

// SPT PCH flash registers (Linux e1000e/ich8lan.c):
// HSFSTS_CTL (0xE004), FADDR (0xE008), FDATA0 (0xE010).
// Two 4 KiB banks; word 0x13 bits 15:14 == 10b (0x8000) marks a valid bank,
// and words 0..63 must sum modulo 2^16 to 0xBABA.
let private pchFlashReadDword regs addr =
    if waitReg regs 0xE004<regoff> 0x20 0 10L<ms> = -1 then struct (false, 0)
    else
        regWr32 regs 0xE008<regoff> (addr &&& 0xFFFFFF)
        // FDBC=3 (4 bytes), FCYCLE=0 (read), FGO=1, W1C FDONE|FCERR|AEL
        regWr32 regs 0xE004<regoff> 0x03010007
        let st = waitReg regs 0xE004<regoff> 1 1 50L<ms>
        if st = -1 || st &&& 2 <> 0 then struct (false, 0)
        else struct (true, regRd32 regs 0xE010<regoff>)

let private pchValidateBank regs bankBase =
    let struct (sigOk, sigD) = pchFlashReadDword regs (bankBase + 0x24)
    if not sigOk || (sigD >>> 16) &&& 0xC000 <> 0x8000 then struct (0, -1)
    else
        let mutable ok = true
        let mutable sum = 0
        let mutable w0 = 0
        let mutable w1 = 0
        let mutable w2 = 0
        let mutable dIdx = 0
        while ok && dIdx < 32 do
            let struct (rdOk, d) = pchFlashReadDword regs (bankBase + dIdx * 4)
            if not rdOk then ok <- false
            else
                let lo = d &&& 0xFFFF
                let hi = (d >>> 16) &&& 0xFFFF
                if dIdx = 0 then
                    w0 <- lo
                    w1 <- hi
                elif dIdx = 1 then
                    w2 <- lo
                sum <- (sum + lo + hi) &&& 0xFFFF
                dIdx <- dIdx + 1
        let lo = w0 ||| (w1 <<< 16)
        if ok && sum = 0xBABA && lo &&& 1 = 0 && (lo ||| w2) <> 0 then struct (lo, w2)
        else struct (0, -1)

let private stationAddress regs adapter =
    if isPch adapter then
        // Verify the active PCH flash bank signature and 64-word checksum
        // before accepting its station address (never use a corrupt MAC).
        let hsf = regRd32 regs 0xE004<regoff>
        if hsf = -1 || hsf &&& 0x4000 = 0 then
            putS "[E1000] ICH flash descriptor invalid\n"
            struct (0, -1)
        elif not (acquirePch regs) then
            putS "[E1000] ICH flash SWFLAG timeout\n"
            struct (0, -1)
        else
            let struct (lo0, hi0) = pchValidateBank regs 0
            let addr =
                if hi0 >= 0 then struct (lo0, hi0)
                else
                    let struct (lo1, hi1) = pchValidateBank regs 0x1000
                    if hi1 >= 0 then
                        putS "[E1000] ICH flash using bank 1\n"
                        struct (lo1, hi1)
                    else
                        putS "[E1000] ICH flash signature or checksum invalid\n"
                        struct (0, -1)
            releaseMdio regs
            addr
    else
        let w0 = eepromWord regs adapter 0
        let w1 = eepromWord regs adapter 1
        let hi = eepromWord regs adapter 2
        struct (w0 ||| (w1 <<< 16), if w0 < 0 || w1 < 0 then -1 else hi)

let private setupPchPhy regs =
    // HV port page: release host wake. Page zero at address 2 is
    // I217-family copper: assert CRS on TX, downshift, auto MDI-X.
    page regs 769 && modifyPhy regs 1 17 0x10 0 &&
    page regs 0 && readPhy regs 2 2 = 0x0154 && readPhy regs 2 3 &&& 0xFFF0 = 0x00A0 &&
    modifyPhy regs 2 22 0 0x8C00 && modifyPhy regs 2 18 0x600 0x400

let private configureLink regs adapter lo hi (multicast: int[]) renegotiate =
    let pcie = isPcie adapter
    let pch = isPch adapter
    regWr32 regs 0x5400<regoff> lo
    regWr32 regs 0x5404<regoff> (hi ||| (1 <<< 31)) // RAH.AV
    if not pch then
        for i in 1 .. 15 do regWr32 regs ((0x5404 + i * 8) * 1<regoff>) 0
    // On 82544 an odd write can clobber the preceding even word.
    for j in 1 .. multicast.Length do
        let i = multicast.Length - j
        regWr32 regs ((0x5200 + i * 4) * 1<regoff>) multicast.[i]
    let clear = if pcie then 0x7800180C else 0x58001808
    update regs 0<regoff> clear 0x40 // SLU, release GIO, unforce speed and duplex
    if not renegotiate && regRd32 regs 8<regoff> &&& 2 <> 0 then true
    elif pch && not (acquirePch regs) then false
    elif pcie && not pch && not (acquireMdio regs) then false
    else
        let phy = if pch then 2 else 1
        let ok =
            (not pch || setupPchPhy regs) &&
            writePhy regs phy 4 0x01E1 && writePhy regs phy 9 0x0200 && writePhy regs phy 0 0x1200
        if pcie then releaseMdio regs
        ok

let private configureRing regs offset addr =
    regWr32 regs offset (dmaLo32 addr)
    regWr32 regs (offset + 4<regoff>) (dmaHi32 addr)
    regWr32 regs (offset + 8<regoff>) (count * 16)
    regWr32 regs (offset + 16<regoff>) 0 // head
    regWr32 regs (offset + 24<regoff>) 0 // tail

let private start b s =
    let regs = s.regs
    let pcie = isPcie s.adapter
    let pch = isPch s.adapter
    if pch then
        // Linux e1000_initialize_hw_bits_ich8lan and configure_tx:
        // enable ECC, disable relaxed ordering and NFS filters, and
        // cap SPT/KBL outstanding requests at two to avoid a TX hang.
        update regs 0x3004<regoff> 0 0x50000
        update regs 0x18<regoff> 0 0x10520000
        update regs 0x100C<regoff> 0 0x10000
        update regs 0<regoff> 0 0x80000
        update regs 0x5B00<regoff> 0x3F 0
        update regs 0x5008<regoff> 0 0xC0
        update regs 0xF28<regoff> 0 0x10000
        update regs 0x3840<regoff> 0x30000000 0x2D800000
        update regs 0x3940<regoff> 0 0x55000000
        regWr32 regs 0x3928<regoff> 0x0141001F
        update regs 0x24<regoff> 0 7 // 8 us beacon
    elif pcie then
        // 82574 initialization and PCIe completion errata (Linux e1000e,
        // e1000_initialize_hw_bits_82571). Preserve the TARC queue enable.
        regWr32 regs 0x18<regoff> ((regRd32 regs 0x18<regoff> &&& ~~~0x800000) ||| 0x10400000) // DRV_LOAD
        regWr32 regs 0x3840<regoff> ((regRd32 regs 0x3840<regoff> &&& ~~~0x78000000) ||| 0x04000000)
        regWr32 regs 0x5B00<regoff> (regRd32 regs 0x5B00<regoff> ||| 0x08400000)
        regWr32 regs 0x5B64<regoff> (regRd32 regs 0x5B64<regoff> ||| 1)
    if pcie then
        update regs 0x5008<regoff> 0x8000 0 // RFCTL.EXTEN=0
        regWr32 regs 0x5000<regoff> 0 // RXCSUM defaults to enabled
    configureRing regs 0x2800<regoff> (dmaBufDma s.desc)
    configureRing regs 0x3800<regoff> (ringSlotDma s.desc 16<bytes> count)
    regWr32 regs 0x410<regoff> (8 ||| (8 <<< 10) ||| (6 <<< 20)) // copper TIPG
    // TXDCTL: descriptor-granular writeback, 82574 counts descriptors.
    regWr32 regs 0x3828<regoff> (if pch then 0x0141001F elif pcie then 0x01410000 else 0x01010000)
    regRd32 regs 0x4010<regoff> |> ignore // clear missed packets
    dmaWmb ()
    pciEnable b true false true
    regWr32 regs 0x400<regoff> txControl
    regWr32 regs 0x100<regoff> s.rxMode
    regWr32 regs 0x2818<regoff> (count - 1) // RDT: one slot stays empty
    if s.route >= 0 then pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
    // TXDW, LSC, RXDMT0, RXO and RXT0. Every TX packet requests RS.
    regWr32 regs 0xD0<regoff> 0xD5
    regRd32 regs 8<regoff> |> ignore

let private setRx s i h =
    s.rxBuf.[i] <- h
    kWrDma (rxDesc s i) 0<bytes> (dmaOfKva (ndFrameK h))

let private receive s =
    let mutable more = true
    let mutable last = -1
    let mutable budget = count
    while more && budget > 0 do
        budget <- budget - 1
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
    let mutable budget = count
    while more && budget > 0 && next s.txNext <> s.txClean do
        budget <- budget - 1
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
        // Fault 2 exercises the watchdog in the middle of an established
        // TCP stream, after both descriptor rings have been in use.
        if s.fault = 2 && s.sent >= count then
            s.fault <- 1
            putS "[E1000] fault: withholding TX tail after wrap\n"
        if s.fault <> 1 then regWr32 s.regs 0x3818<regoff> s.txNext

let private control s word =
    let op = word >>> 24
    let arg = word &&& 0xFFFFFF
    if op = ndCtlStats || op = ndCtlFeatures then
        let mpc = regRd32 s.regs 0x4010<regoff>
        if mpc > 0 then s.rxDrops <- s.rxDrops + mpc
        ndDrvStatsX s.evt s.received s.sent s.rxDrops s.txDrops s.irqs 0 0 0 0 ndCapMulticastHash |> ignore
    elif op = ndCtlMcAdd then
        // MO=0 uses the top ten destination bits on the 32-word PCH MTA.
        let hash = if isPch s.adapter then (arg &&& 4095) >>> 2 else arg &&& 4095
        let i = hash >>> 5
        s.multicast.[i] <- s.multicast.[i] ||| (1 <<< (hash &&& 31))
        regWr32 s.regs ((0x5200 + 4 * i) * 1<regoff>) s.multicast.[i]
        if is82544 s.adapter && i &&& 1 <> 0 then
            regWr32 s.regs ((0x5200 + 4 * (i - 1)) * 1<regoff>) s.multicast.[i - 1]
    elif op = ndCtlPromisc then
        s.rxMode <- if arg = 0 then rxControl else rxControl ||| 0x18
        regWr32 s.regs 0x100<regoff> s.rxMode

// Apply negotiated-speed workarounds before handing carrier to the stack.
// See e1000_check_for_copper_link_ich8lan (I217 and SPT pointer gap).
let private pchLink regs speed full =
    if not (acquirePch regs) then false
    else
        let gig = speed = 1000
        let slowHalf = speed = 10 && not full
        let gap = if slowHalf then 255 elif full && not gig then 12 else 8
        update regs 0x410<regoff> 0x3FF gap
        update regs 0x10<regoff> 0x80000000 (regRd32 regs 0xF18<regoff> &&& 0x80000000)
        let ok =
            page regs 0 && writePhy regs 2 16 0xB20C && writePhy regs 2 17 (if slowHalf then 0 else 1) &&
            page regs 772 && modifyPhy regs 1 28 0x7FF (if gig then 250 else 1000) &&
            (not gig || (page regs 770 && modifyPhy regs 1 17 0 0x200)) && page regs 776
        let configured =
            if not ok then false
            elif not gig then writePhy regs 1 20 0xC023
            else
                let v = readPhy regs 1 20
                v >= 0 && (v &&& 0xFFC >= 0x60 || writePhy regs 1 20 ((v &&& ~~~0xFFC) ||| 0x60))
        releaseMdio regs
        configured

let private checkLink s online =
    let st = if online then regRd32 s.regs 8<regoff> else 0
    let speed =
        if st = -1 || st &&& 2 = 0 then 0
        elif st &&& 0x80 <> 0 then 1000
        elif st &&& 0x40 <> 0 then 100
        else 10
    let publishing = s.linkWait.IsSome
    s.linkWait <- None
    s.phyRetry <- deadlineNever
    if speed <> s.speed then
        let configured = speed = 0 || not (isPch s.adapter) || publishing || pchLink s.regs speed (st &&& 1 <> 0)
        if configured then
            s.linkWait <- ndLinkWait s.evt (if speed = 0 then 0 else 1) speed
            if s.linkWait.IsNone then s.speed <- speed
        elif s.phyAttempts < 3 then
            // ME can hold SWFLAG across LSC. Retry this negotiation only;
            // an idle, unplugged port has no link deadline.
            s.phyAttempts <- s.phyAttempts + 1
            s.phyRetry <- deadlineInMs 100L<ms>
        else putS "[E1000] PHY link configuration failed\n"

// Linux e1000_clean_tx_irq / e1000e: require outstanding work, lack of
// progress and no flow-control pause. New posts cannot extend the deadline.
let private txHung s =
    let st = regRd32 s.regs 8<regoff>
    if s.speed <= 0 || s.txClean = s.txNext || st = -1 || st &&& 2 = 0 then
        s.stalledAt <- deadlineNever
        false
    elif deadlineIsNever s.stalledAt || (deadlinePassed s.stalledAt && st &&& 0x10 <> 0) then
        let timeout = if s.speed = 10 then 16000L<ms> elif s.speed = 100 then 10000L<ms> else 1000L<ms>
        s.stalledAt <- deadlineInMs timeout
        false
    else deadlinePassed s.stalledAt && kRd8 (txDesc s s.txClean) 12<bytes> &&& 1 = 0

// SPT can hang until a PCI reset if its descriptor cache is not emptied
// before CTRL.RST. Flush *before* disabling DMA, with a non-EOP descriptor
// at hardware's first unused slot. Keep all mappings until reset completes.
let private flushPch b s =
    let regs = s.regs
    update regs 0x5BBC<regoff> 0 0x2000 // FEXTNVM11.DISABLE_MULR_FIX
    if regRd32 regs 0x3808<regoff> <> 0 && pciRd16 b 0xE4<regoff> &&& 0x100 <> 0 then
        let i = regRd32 regs 0x3818<regoff>
        if i >= 0 && i < count then
            update regs 0x400<regoff> 0 2
            let d = txDesc s i
            kWrDma d 0<bytes> (ringSlotDma s.desc 16<bytes> count)
            kWr32 d 8<bytes> 0x02000200
            kWr32 d 12<bytes> 0
            dmaWmb ()
            regWr32 regs 0x3818<regoff> (next i)
            delayUs 250
            if pciRd16 b 0xE4<regoff> &&& 0x100 <> 0 then
                regWr32 regs 0x100<regoff> (s.rxMode &&& ~~~2)
                regRd32 regs 8<regoff> |> ignore
                delayUs 150
                update regs 0x2828<regoff> 0x3FFF 0x0100011F
                regWr32 regs 0x100<regoff> s.rxMode
                regRd32 regs 8<regoff> |> ignore
                delayUs 150
                regWr32 regs 0x100<regoff> (s.rxMode &&& ~~~2)

let private recover b lo hi s =
    if isPch s.adapter then flushPch b s
    let keepLink = s.speed > 0 && regRd32 s.regs 8<regoff> &&& 2 <> 0
    if not (reset b s.regs s.adapter keepLink) then false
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
        s.fault <- 0
        kZero (dmaBufK s.desc) 4096<bytes>
        for i in 0 .. count - 1 do setRx s i s.rxBuf.[i]
        if not (configureLink s.regs s.adapter lo hi s.multicast (not keepLink)) then false
        else
            start b s
            if isPch s.adapter then s.speed <- -1
            s.linkWait <- None
            s.phyAttempts <- 0
            checkLink s true
            putS "[E1000] TX watchdog recovered\n"
            true

let private run b lo hi s =
    let ctl = RingReadable s.ctl
    let busy = Choose(Wrap(WaitIrq s.irq, fun _ -> 2), ctl)
    let tx = RingReadable s.tx
    let work = Choose(busy, tx)
    let offline = Choose(ctl, tx)
    let mutable online = true
    let mutable initial = true
    let mutable delivered = false
    while true do
        // Acknowledge before draining. The NIC stays enabled; any later
        // assertion increments the counted wait, even before we block.
        let irq = online && (delivered || irqConsume s.irq)
        delivered <- false
        if irq then s.irqs <- s.irqs + 1
        let cause = if irq then regRd32 s.regs 0xC0<regoff> else 0
        if irq && s.route >= 0 then ioapicRearmIntx s.route s.irq
        if initial || cause &&& 4 <> 0 then
            s.phyAttempts <- 0
            s.linkWait <- None
            checkLink s online
        elif s.linkWait.IsSome || deadlinePassed s.phyRetry then checkLink s online
        initial <- false
        let word = ringTryRead s.ctl
        if word > 0 && (online || word >>> 24 = ndCtlStats) then control s word
        if online then
            receive s
            transmit s
            if txHung s then
                online <- recover b lo hi s
                if not online then
                    if s.route >= 0 then ioapicUnbindIntx s.route s.irq
                    s.stalledAt <- deadlineNever
                    checkLink s false
                    putS "[E1000] reset failed, DMA stopped\n"
        else
            let h = ringTryRead s.tx
            if h > 0 && bufTake h = 1 then
                bufRelease h
                s.txDrops <- s.txDrops + 1
        let more = online && (kRd8 (rxDesc s s.rxNext) 12<bytes> &&& 1 <> 0 ||
                              (s.txClean <> s.txNext && kRd8 (txDesc s s.txClean) 12<bytes> &&& 1 <> 0))
        if more then yieldProc ()
        else
            let wait = if not online then offline elif next s.txNext = s.txClean then busy else work
            let evt = match s.linkWait with Some e -> Choose(e, wait) | None -> wait
            // WaitIrq consumes the delivery. Handle it at the next pass,
            // including the INTx acknowledgement owed to the shared line.
            delivered <- syncUntil evt (deadlineEarliest s.stalledAt s.phyRetry) = 2

let private attach port acpi b regs adapter lo hi multicast fault =
    let s =
        { adapter = adapter; regs = regs; desc = dmaPagesTry 1<pages>
          tx = ringCreate 256; rx = ringCreate 256; ctl = ringCreate 16; evt = ringCreate 16
          rxBuf = Array.zeroCreate count; txBuf = Array.zeroCreate count
          rxNext = 0; discarding = false; txNext = 0; txClean = 0; speed = -1
          multicast = multicast; rxMode = rxControl; stalledAt = deadlineNever; fault = fault
          irq = irqWaitAlloc (); route = -1; irqs = 0; linkWait = None
          phyRetry = deadlineNever; phyAttempts = 0
          received = 0; sent = 0; rxDrops = 0; txDrops = 0 }
    let mutable ready = dmaBufValid s.desc && s.tx <> 0 && s.rx <> 0 && s.ctl <> 0 && s.evt <> 0
    let mutable i = 0
    while ready && i < count do
        let frame = ndBufAlloc ()
        if frame = 0 then ready <- false
        else
            setRx s i frame
            i <- i + 1
    if ready && not (msiProgram b (irqWaitVector s.irq) bspLapicId) then
        let route = pciIntxRoute acpi b
        if ioapicBindIntx route s.irq then s.route <- route
        else
            ready <- false
            putS "[E1000] no usable interrupt route\n"
    if ready && ndDrvRegister port ndKindE1000 ndCapMulticastHash 1500 (int b) lo hi s.tx s.rx s.ctl s.evt = 1 then
        start b s
        if isPch adapter then putS "[E1000] I219"
        elif isPcie adapter then putS "[E1000] 82574L"
        elif is82544 adapter then putS "[E1000] 82544GC"
        elif pciRd16 b 2<regoff> = 0x100F then putS "[E1000] 82545EM"
        else putS "[E1000] 82540EM"
        putS (if s.route >= 0 then " irq intx\n" else " irq msi\n")
        if fault = 1 then putS "[E1000] fault: withholding TX tail\n"
        run b lo hi s
    else
        // The NIC has never owned a descriptor on this path.
        if s.route >= 0 then ioapicUnbindIntx s.route s.irq
        irqWaitFree s.irq true |> ignore
        for j in 0 .. i - 1 do bufRelease s.rxBuf.[j]
        dmaFree s.desc
        ndDrvFreeRings s.tx s.rx s.ctl s.evt
        putS "[E1000] allocation or registration failed\n"

let private powerUp b =
    let pm = pciCapFind b 1
    if pm = 0<regoff> then true
    else
        let off = pm + 4<regoff>
        let csr = pciRd16 b off
        if csr &&& 3 <> 0 then
            pciWr16 b off (csr &&& ~~~0x8003) // D0; do not ack PME_STATUS
            delayUs 10000
        pciRd16 b off &&& 3 = 0

let private e1000Proc (port, acpi, (b: Bdf, adapter, fault)) =
    bufCapStrict ()
    if not (powerUp b) then putS "[E1000] D0 failed\n"
    else
        let regs = barMap (pciBarOf b 0)
        if not (reset b regs adapter false) then putS "[E1000] reset failed\n"
        elif is82544 adapter && regRd32 regs 8<regoff> &&& 0x2000 <> 0 then
            // PCI-X requires split TX buffers for the end-dword hang erratum.
            putS "[E1000] 82544GC PCI-X unsupported\n"
        else
            let struct (lo, hi) = stationAddress regs adapter
            if hi < 0 || lo &&& 1 <> 0 || (lo ||| hi) = 0 then
                putS "[E1000] invalid station address\n"
            else
                let multicast = Array.zeroCreate<int> (if isPch adapter then 32 else 128)
                if not (configureLink regs adapter lo hi multicast true) then putS "[E1000] PHY setup failed\n"
                else attach port acpi b regs adapter lo hi multicast fault

let private findAdapter () =
    // One service port. Preserve mixed-system priority, and only bind
    // I219 generations using the SPT MAC/PHY flow (including T460).
    let mutable i = pciFindClass 2 0 0 0
    let mutable device = None
    let mutable best = 5
    while i >= 0 && best > 0 do
        let id = pciDeviceOf i
        let rank =
            match id with
            | 0x100E -> 0
            | 0x10D3 -> 1
            | 0x100F -> 2
            | 0x100C -> 3
            | 0x156F | 0x1570 | 0x15B7 | 0x15B8 | 0x15D7 | 0x15D8 | 0x15E3 | 0x15D6 -> 4
            | _ -> 5
        if rank < best && pciVendorOf i = 0x8086 && pciHdrOf i = 0 then
            let b = pciEntBdf i
            let mem = pciBarOf b 0
            if barIsMem mem && not (barIs64 mem) && barBytes mem = 131072L<bytes> then
                if rank = 4 then
                    device <- Some (b, I219)
                    best <- rank
                elif rank = 1 then
                    device <- Some (b, I82574L)
                    best <- rank
                else
                    let io = if barIsIo (pciBarOf b 1) then pciBarOf b 1 else pciBarOf b 2
                    if barIsIo io && int (barPort io) <> 0 && barBytes io >= 8L<bytes> then
                        let port = barPort io
                        device <- Some (b, if rank = 3 then I82544GC port else PciCopper port)
                        best <- rank
        i <- pciFindClass 2 0 0 (i + 1)
    device

let e1000Boot port acpi =
    let device = findAdapter ()
    let entry = device |> Option.map (fun (b, adapter) ->
        let key = fwcfgFind "opt/fsc/e1000_fault"
        if key <> 0 then fwcfgSel key
        let fault = if key <> 0 then fwcfgByte () - 48 else 0
        b, adapter, fault)
    let p = ndSpawnRouted "e1000" port acpi entry e1000Proc
    if device.IsSome && p = 0<pid> then kernelPanic "e1000 wiring"
