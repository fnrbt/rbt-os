/// Sunrise Point integrated LAN (I219-LM/V). Single queue, standard MTU,
/// legacy and extended descriptors. Register semantics follow Linux e1000e
/// ich8lan.c, phy.c and netdev.c. The GbE flash region is read-only.
namespace FakeNic

open System
open FakeNic.Packet

/// Integrated function: PM capability, host-built MSI, PCI descriptor cache
/// status (PCICFG_DESC_RING_STATUS). There is no discrete PCIe link or MSI-X.
type PchPci() =
    let config = Array.zeroCreate<byte> 256
    do
        put16le config 0x40 1us
        put16le config 0x42 0xC803us
        put16le config 0x44 8us
    member _.NeedsFlush
        with get () = config.[0xE5] <> 0uy
        and set v = config.[0xE5] <- if v then 1uy else 0uy
    member _.D0 = config.[0x44] &&& 3uy = 0uy
    member _.Read(off: int, len: int) =
        if off < 0x40 || off + len > config.Length || (off >= 0x50 && off < 0x68) then None
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 config.[off+i] <<< (8*i))
            Some v
    member _.Write(off: int, len: int, value: uint32) =
        if off = 0x44 then
            let state = value &&& 3u
            if state = 0u || state = 3u then config.[0x44] <- 8uy ||| byte state
            if len >= 2 then config.[0x45] <- byte (value >>> 8) &&& 1uy

[<Sealed>]
type I219Device(opts: NicOptions, host: INicHost, clock: IDeviceClock, netMac: byte[] option) =
    let mac = opts.Mac |> Option.orElse netMac |> Option.defaultWith (fun () -> invalidArg "mac" "missing station address")
    let managed = opts.DeviceId = 0x156F
    let pci = PchPci()
    let regs = Array.zeroCreate<uint32> (0x20000 / 4)
    let rd off = regs.[off >>> 2]
    let wr off value = regs.[off >>> 2] <- value
    let incr off n = wr off (rd off + uint32 n)
    let mutable resets, flashReads, mdios, flushes, tx, rx, lint = 0, 0, 0, 0, 0, 0, 0
    let fail msg =
        if opts.HwLint && lint < 10 then host.Log(2, "HWLINT " + msg)
        lint <- lint + 1

    // Two 4 KiB banks. Signature in word 13h, checksum over 64 words.
    let flash = Array.zeroCreate<byte> 8192
    do
        Array.Copy(mac, flash, 6)
        put16le flash 6 0x0801us
        put16le flash 0x26 0x8000us
        let mutable sum = 0
        for i in 0 .. 62 do sum <- sum + int (BitConverter.ToUInt16(flash, i*2))
        put16le flash 126 (uint16 ((if opts.BadChecksum then 0xBAD0 else 0xBABA) - sum))

    let flashCommand v =
        let status = (rd 0xE004 &&& 0xFFFFu &&& ~~~(v &&& 7u)) ||| (v &&& 0xFFFE0000u)
        if v &&& 0x10000u = 0u then wr 0xE004 status
        else
            let addr = int (rd 0xE008 &&& 0xFFFFFFu)
            if v &&& 0x3F1E0000u <> 0x03000000u || addr > flash.Length - 4 then
                wr 0xE004 (status ||| 3u) // FCERR | FDONE
            else
                flashReads <- flashReads + 1
                wr 0xE010 (le32 flash addr)
                wr 0xE004 (status ||| 1u)

    let mutable asserted = false
    let irq () =
        let pending = rd 0xC0 &&& rd 0xD0 <> 0u
        if pending <> asserted then
            asserted <- pending
            if host.IrqMode() = 0 then host.SetIntx pending
            elif pending then host.RaiseVector 0
    let cause bits =
        wr 0xC0 (rd 0xC0 ||| bits)
        irq ()

    // Copper page at PHY 2. PHY 1 owns page select, OEM and port pages.
    let copper = Array.zeroCreate<uint16> 32
    let port = Array.zeroCreate<uint16> 65536
    let emi = Array.zeroCreate<uint16> 65536
    let mutable page = 0
    let mutable cable = opts.Cable
    let mutable link = false
    let mutable latchedLow = true
    let mutable waiting = false
    let setLink up =
        if link <> up then
            link <- up
            if not up then
                latchedLow <- true
                if waiting then
                    waiting <- false
                    host.RxReady()
            wr 8 ((rd 8 &&& ~~~0xC3u) ||| (if up then 0x83u else 0u))
            cause 4u
            if up && not waiting then host.RxReady()
    let negotiation = DeviceTimer(clock, fun () ->
        if cable && copper.[0] &&& 0xC00us = 0us && copper.[9] &&& 0x200us <> 0us then setLink true)
    let restart () =
        negotiation.Cancel()
        setLink false
        if cable && copper.[0] &&& 0xC00us = 0us then negotiation.ArmAt(clock.NowNs() + opts.AutonegNs)
    let resetPhy () =
        page <- 0
        Array.Clear copper
        Array.Clear port
        copper.[0] <- 0x1140us
        copper.[2] <- 0x0154us
        copper.[3] <- 0x00A2us
        copper.[4] <- 0x01E1us
        copper.[9] <- 0x0200us
        copper.[15] <- 0x3000us
        restart ()
    let phyRead addr index =
        if addr = 1 then
            if index = 31 then uint16 page else port.[page + index]
        else
            match index with
            | 1 ->
                let v = 0x7949us ||| (if link then 0x20us else 0us) ||| (if link && not latchedLow then 4us else 0us)
                latchedLow <- not link
                v
            | 5 -> if link then 0x41E1us else 0us
            | 10 -> if link then 0x3800us else 0us
            | 17 -> emi.[int copper.[16]]
            | 26 -> if link then 0x0200us else 0us
            | _ -> copper.[index]
    let phyWrite addr index value =
        if addr = 1 then
            if index = 31 then page <- int value &&& 0xFFE0
            else port.[page + index] <- value
        else
            match index with
            | 0 when value &&& 0x8000us <> 0us -> resetPhy ()
            | 0 ->
                let changed = (copper.[0] ^^^ value) &&& 0x1C00us <> 0us
                copper.[0] <- value &&& ~~~0x200us
                if changed || value &&& 0x200us <> 0us then restart ()
            | 17 -> emi.[int copper.[16]] <- value
            | 1 | 2 | 3 | 5 | 10 | 15 | 26 -> () // read only
            | _ -> copper.[index] <- value
    let mutable mdioBusy = false
    let mdio = DeviceTimer(clock, fun () ->
        mdioBusy <- false
        let cmd = rd 0x20
        let addr = int ((cmd >>> 21) &&& 31u)
        let index = int ((cmd >>> 16) &&& 31u)
        let mutable result = cmd ||| 0x10000000u
        if rd 0xF00 &&& 0x20u = 0u || (addr <> 1 && addr <> 2) then
            result <- result ||| 0x40000000u
            fail $"MDIC without SWFLAG or invalid PHY: {cmd:x8}"
        elif cmd &&& 0x0C000000u = 0x08000000u then
            result <- (result &&& 0xFFFF0000u) ||| uint32 (phyRead addr index)
        elif cmd &&& 0x0C000000u = 0x04000000u then phyWrite addr index (uint16 cmd)
        else result <- result ||| 0x40000000u
        mdios <- mdios + 1
        wr 0x20 result
        if cmd &&& 0x20000000u <> 0u then cause 0x200u)

    let activeBank () =
        if (BitConverter.ToUInt16(flash, 0x26) &&& 0xC000us) = 0x8000us then Some 0
        elif (BitConverter.ToUInt16(flash, 0x1026) &&& 0xC000us) = 0x8000us then Some 0x1000
        else None
    let autoRead = DeviceTimer(clock, fun () ->
        match activeBank () with
        | Some b ->
            wr 0x5400 (le32 flash b)
            wr 0x5404 (0x80000000u ||| uint32 (BitConverter.ToUInt16(flash, b + 4)))
        | None ->
            wr 0x5400 0u
            wr 0x5404 0u
        wr 8 (rd 8 ||| 0x200u))
    let mutable txLen = 0
    let mutable csum = 0u
    let reset full =
        resets <- resets + 1
        if pci.NeedsFlush then fail "reset with cached descriptors"
        if managed && rd 0x5B54 &&& 0x400u <> 0u then fail "reset before management engine ULP exit"
        pci.NeedsFlush <- false
        mdio.Cancel()
        mdioBusy <- false
        autoRead.Cancel()
        let wasWaiting = waiting
        Array.Clear regs
        irq ()
        txLen <- 0
        csum <- 0u
        waiting <- false
        if full then resetPhy ()
        wr 0xC0 0u
        wr 8 ((if link then 0x83u else 0u) ||| (if full then 0x400u else 0u))
        wr 0x0C 2u // STRAP.NVMS = 1
        wr 0x18 4u // LANPHYPC cycle complete
        wr 0x1000 0x0006001Au // 26 KiB RX / 6 KiB TX
        wr 0x5B54 (if managed then 0x8040u else 0x40u)
        wr 0xE004 0xC001u
        if wasWaiting then host.RxReady()
        autoRead.ArmAt(clock.NowNs() + opts.AutoReadNs)

    let ring off = uint64 (rd off) ||| (uint64 (rd (off+4)) <<< 32)
    let count off = int (rd (off+8) &&& 0xFFF80u) / 16
    let dmaAllowed () = pci.D0 && rd 0 &&& 4u = 0u
    let txd, rxd = Array.zeroCreate<byte> 16, Array.zeroCreate<byte> 16
    let packet = Array.zeroCreate<byte> 2048
    let transmit () =
        let n, tail = count 0x3800, int (rd 0x3818)
        let mutable h = int (rd 0x3810)
        let mutable complete = false
        if h <> tail && (uint32 tail >= uint32 n || uint32 h >= uint32 n) then fail "bad TX ring"
        elif dmaAllowed () && rd 0x400 &&& 2u <> 0u then
            if h <> tail && (rd 0xF28 &&& 0x10000u = 0u || rd 0x3840 &&& 0x30000000u <> 0x20000000u) then
                fail "TX without SPT IOSFPC/TARC workarounds"
            let mutable dmaFailed = false
            while h <> tail && not dmaFailed do
                let slot = ring 0x3800 + uint64 (16*h)
                if not (host.DmaRead(slot, txd, 0, 16)) then
                    fail "TX descriptor DMA"
                    dmaFailed <- true
                else
                    let cmd = le32 txd 8
                    if cmd &&& 0x20100000u = 0x20000000u then csum <- le32 txd 4
                    else
                        let len = int (cmd &&& 0xFFFFu)
                        if len > packet.Length - txLen || not (host.DmaRead(le64 txd 0, packet, txLen, len)) then
                            fail "TX buffer DMA or unsupported jumbo"
                        elif cmd = 0x02000200u && le64 txd 0 = ring 0x3800 then
                            // Non-EOP flush consumes the TX cache without putting data on the wire.
                            if rd 0x5BBC &&& 0x2000u = 0u then fail "flush without disabling MULR fix"
                            txLen <- 0
                            csum <- 0u
                            pci.NeedsFlush <- false
                            flushes <- flushes + 1
                        else
                            txLen <- txLen + len
                            if cmd &&& 0x01000000u <> 0u then
                                if txd.[13] &&& 2uy <> 0uy then
                                    let first, target = int (csum &&& 255u), int ((csum >>> 8) &&& 255u)
                                    let last = if csum >>> 16 = 0u then txLen else int (csum >>> 16) + 1
                                    if first > target || target+2 > last || last > txLen then fail "TX checksum context"
                                    else put16be packet target (inetChecksum packet first (last-first))
                                if txLen > 0 && link && host.Send(packet, txLen) then
                                    tx <- tx + 1
                                    incr 0x4080 1
                                    incr 0x4090 txLen
                                txLen <- 0
                                pci.NeedsFlush <- true
                    if cmd &&& 0x08000000u <> 0u then
                        txd.[12] <- txd.[12] ||| 1uy
                        if not (host.DmaWrite(slot+12UL, txd, 12, 1)) then fail "TX writeback DMA"
                        complete <- true
                    h <- (h+1) % n
                    wr 0x3810 (uint32 h)
            if complete then cause 1u

    let accepts (frame: byte[]) =
        let rctl = rd 0x100
        if frame.[0] &&& 1uy = 0uy then
            rctl &&& 8u <> 0u || (rd 0x5404 &&& 0x80000000u <> 0u && le32 frame 0 = rd 0x5400 &&
                uint32 (BitConverter.ToUInt16(frame,4)) = (rd 0x5404 &&& 0xFFFFu))
        elif le32 frame 0 = UInt32.MaxValue && BitConverter.ToUInt16(frame,4) = 65535us then rctl &&& 0x8000u <> 0u
        else
            let hash = (int frame.[5] <<< 2) ||| (int frame.[4] >>> 6)
            rctl &&& 16u <> 0u || rd (0x5200 + 4*(hash >>> 5)) &&& (1u <<< (hash &&& 31)) <> 0u
    let receive frame len =
        let n, h = count 0x2800, int (rd 0x2810)
        if not link || len < 14 || len > 1518 || not (accepts frame) then len
        elif not (dmaAllowed ()) || rd 0x100 &&& 2u = 0u || uint32 h >= uint32 n || uint32 h = rd 0x2818 then
            waiting <- true
            0
        else
            let slot = ring 0x2800 + uint64 (16*h)
            let crc = rd 0x100 &&& 0x04000000u = 0u
            let extended = rd 0x5008 &&& 0x8000u <> 0u
            if not (host.DmaRead(slot, rxd, 0, 16)) then fail "RX descriptor DMA"
            else
                let addr = le64 rxd 0
                if not (host.DmaWrite(addr, frame, 0, len)) then fail "RX buffer DMA"
                if crc then
                    put32le rxd 0 (crc32 frame 0 len)
                    if not (host.DmaWrite(addr + uint64 len, rxd, 0, 4)) then fail "RX FCS DMA"
                let first = if extended then 0 else 8
                Array.Clear(rxd, first, 16-first)
                put16le rxd (if extended then 12 else 8) (uint16 (if crc then len+4 else len))
                rxd.[if extended then 8 else 12] <- 7uy // DD, EOP, IXSM
                if not (host.DmaWrite(slot + uint64 first, rxd, first, 16-first)) then fail "RX writeback DMA"
                wr 0x2810 (uint32 ((h+1) % n))
                incr 0x4074 1
                incr 0x4088 len
                rx <- rx + 1
                cause 0x80u
            len

    let read off =
        let v = rd off
        match off with
        | 0xC0 ->
            let pending = asserted
            if pending && rd 0x18 &&& 0x08000000u <> 0u then wr 0xD0 (rd 0xD0 &&& ~~~(rd 0xE0))
            wr 0xC0 0u
            irq ()
            if pending then v ||| 0x80000000u else v
        | _ when off >= 0x4000 && off <= 0x41FF -> wr off 0u; v
        | _ -> v
    let write off v =
        match off with
        | 0 when v &&& 0x04000000u <> 0u ->
            if rd 0xF00 &&& 0x20u = 0u then fail "global reset without SWFLAG"
            reset (v &&& 0x80000000u <> 0u)
        | 0 ->
            let old = rd 0
            wr 0 v
            if v &&& 0x80000000u <> 0u then setLink false
            elif old &&& 0x80000000u <> 0u then resetPhy ()
            if v &&& 0x10000u <> 0u then wr 0x18 (rd 0x18 &&& ~~~4u)
            elif old &&& 0x10000u <> 0u then
                resetPhy ()
                wr 0x18 (rd 0x18 ||| 4u)
            if waiting && dmaAllowed () && rd 0x100 &&& 2u <> 0u && rd 0x2810 <> rd 0x2818 then
                waiting <- false
                host.RxReady()
        | 8 -> wr 8 (rd 8 &&& (v ||| ~~~0x600u))
        | 0x20 ->
            if mdioBusy then fail "MDIC written while previous MDIO busy"
            mdioBusy <- true
            wr off (v &&& ~~~0x50000000u)
            mdio.ArmAt(clock.NowNs() + opts.MdioNs)
        | 0xC0 -> wr off (rd off &&& ~~~v); irq ()
        | 0xC8 -> cause v
        | 0xD0 -> wr off (rd off ||| v); irq ()
        | 0xD8 -> wr 0xD0 (rd 0xD0 &&& ~~~v); irq ()
        | 0x100 | 0x2818 ->
            wr off v
            if waiting && rd 0x100 &&& 2u <> 0u && rd 0x2810 <> rd 0x2818 then
                waiting <- false
                host.RxReady()
        | 0x3818 | 0x400 -> wr off v; transmit ()
        | 0x5B50 ->
            wr off v
            if managed && v &&& 0x1000u <> 0u then
                wr 0x5B54 ((rd 0x5B54 &&& ~~~0x400u) ||| ((v &&& 0x800u) >>> 1))
        | 0xE004 -> flashCommand v
        | _ -> wr off v

    static member Options argv =
        let o = NicOptions.parse (Array.append [| "--device-id"; "0x156f"; "--revision"; "0x21"; "--link-speed"; "1000" |] argv)
        if (o.DeviceId <> 0x156F && o.DeviceId <> 0x1570) || o.LinkPartnerMbps <> 1000 then
            invalidArg "args" "I219 requires 156f or 1570 and a 1000BASE-T partner"
        { o with NoMsix = true }
    member _.VendorId = 0x8086us
    member _.DeviceId = uint16 opts.DeviceId
    member _.Revision = byte opts.Revision
    member _.Mac = mac
    member _.Pci = pci
    member _.Passed = lint = 0
    member _.Summary() = $"resets={resets} mdio={mdios} flash={flashReads} flush={flushes} tx={tx} rx={rx} lint={lint}"
    member _.CanReceive = not waiting
    member _.Receive(frame, len) = receive frame len
    member _.BackendLinkChanged(up) =
        if up <> cable then
            cable <- up
            restart ()
    member _.PowerOn() =
        if host.HasBackend then cable <- host.BackendLinkUp()
        pci.NeedsFlush <- false
        wr 0x5B54 0u
        reset true
        if managed then
            wr 0x5B50 0x800u
            wr 0x5B54 (rd 0x5B54 ||| 0x400u)
    member this.DeviceReset() =
        pci.Write(0x44, 2, 0u)
        this.PowerOn()
    // QEMU permits unaligned accesses up to eight bytes. Invoke each
    // register's side effects once, even for partial or spanning reads.
    member internal _.WriteFlashForTest(bank: int, bankMac: byte[], signature: uint16, badChecksum: bool) =
        let baseOff = if bank = 0 then 0 else 0x1000
        Array.Clear(flash, baseOff, 4096)
        Array.Copy(bankMac, 0, flash, baseOff, 6)
        put16le flash (baseOff + 6) 0x0801us
        put16le flash (baseOff + 0x26) signature
        let mutable sum = 0
        for i in 0 .. 62 do sum <- sum + int (BitConverter.ToUInt16(flash, baseOff + i * 2))
        put16le flash (baseOff + 126) (uint16 ((if badChecksum then 0xBAD0 else 0xBABA) - sum))
    member internal _.ClearFlashForTest(bank: int) =
        let baseOff = if bank = 0 then 0 else 0x1000
        Array.Clear(flash, baseOff, 4096)
    member _.BarRead(offset: uint64, buf: byte[], len: int) =
        let mutable i = 0
        while i < len do
            let a = int offset + i
            let off = a &&& ~~~3
            let n = min (len-i) (4 - (a &&& 3))
            let v = read off
            if opts.TraceRegs then host.Log(0, $"rd {off:x5}={v:x8}")
            for j in 0 .. n-1 do buf.[i+j] <- byte (v >>> (8*((a &&& 3)+j)))
            i <- i + n
    member _.BarWrite(offset: uint64, buf: byte[], len: int) =
        let mutable i = 0
        while i < len do
            let a = int offset + i
            let off = a &&& ~~~3
            let n = min (len-i) (4 - (a &&& 3))
            let mutable v = if n = 4 || off = 0xC0 || off = 0xC8 || off = 0xD8 then 0u else rd off
            for j in 0 .. n-1 do
                let shift = 8*((a &&& 3)+j)
                v <- (v &&& ~~~(255u <<< shift)) ||| (uint32 buf.[i+j] <<< shift)
            if opts.TraceRegs then host.Log(0, $"wr {off:x5}={v:x8}")
            write off v
            i <- i + n
