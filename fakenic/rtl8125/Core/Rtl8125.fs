/// Emulated Realtek RTL8125B and RTL8168H/8111H controllers:
/// byte-addressed MAC register file (I/O BAR0 aliases the first 256 bytes of
/// the BAR2 MMIO window), single TX/RX descriptor rings (16-byte Realtek
/// descriptors, ownership bit, ring-end bit), TxPoll doorbell, 16/32-bit
/// IntrMask/IntrStatus with INTx (level) / MSI / MSI-X (entry 0) delivery,
/// the indirect access windows r8169 uses (MAC OCP, PHY OCP, ERI, CSI,
/// EPHY, eFuse), the MAC MCU patch RAM the firmware loads, tally counters
/// dumped by DMA (classic and 8125 extended layout), checksum offload (v2
/// descriptors), TSO for IPv4/IPv6, VLAN insert/strip, the RX filter
/// (unicast/multicast hash/broadcast/promiscuous), RX FCS delivery, and
/// wake-on-LAN (link change, magic packet) through PCI PME.
///
/// Ground truth: what the Linux r8169 driver (v7.0) requires of real hardware.
/// All delays run on the IDeviceClock.
namespace FakeNic.Rtl

open System
open System.Collections.Generic
open FakeNic
open FakeNic.Packet
open Rtl8125Regs

/// What the model needs from its host (QEMU device or test harness).
type INicHost =
    abstract DmaRead : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    /// 0 = INTx, 1 = MSI, 2 = MSI-X (what the guest enabled in config space).
    abstract IrqMode : unit -> int
    abstract RaiseVector : vector: int -> unit
    abstract SetIntx : level: bool -> unit
    abstract Log : level: int * msg: string -> unit
    abstract Send : frame: byte[] * len: int -> bool
    abstract RxReady : unit -> unit
    abstract HasBackend : bool
    abstract BackendLinkUp : unit -> bool

/// One indirect window with a busy/ready flag in bit 31 (ERI, CSI, EPHY, PHY OCP).
type private Window() =
    member val Value = 0u with get, set
    member val DoneAt = 0L with get, set
    member val IsWrite = false with get, set
    member val Data = 0u with get, set

type Rtl8125Device(opts: RtlOptions, host: INicHost, clock: IDeviceClock, qemuMac: byte[] option) =
    let mac =
        match opts.Mac, qemuMac with
        | Some m, _ -> m
        | None, Some m -> m
        | None, None -> [| 0x00uy; 0xE0uy; 0x4Cuy; 0x68uy; 0x01uy; 0x25uy |]
    let regs = Array.zeroCreate<byte> opts.MmioSize
    let xid = if opts.Is8168 then rtlXid8168H else rtlXid8125B
    let poll = if opts.Is8168 then rtlTxPoll8168 else rtlTxPoll
    let pollBit = if opts.Is8168 then uint32 rtlNpq else 1u
    let maskReg = if opts.Is8168 then rtlIntrMask8168 else rtlIntrMask
    let statusReg = if opts.Is8168 then rtlIntrStatus8168 else rtlIntrStatus
    let irqWidth = if opts.Is8168 then 2 else 4
    let pollWidth = if opts.Is8168 then 1 else 2
    let bit (n: int) = 1u <<< n
    let flag31 = bit ocpFlagBit
    let now () = clock.NowNs()

    let log (s: string) = host.Log(0, s)
    let mutable lintCount = 0
    let lintSeen = HashSet<string>()
    let lint (rule: string) (msg: string) =
        lintCount <- lintCount + 1
        if opts.HwLint && lintSeen.Count < 200 && lintSeen.Add(rule + msg) then
            host.Log(2, "HWLINT " + rule + ": " + msg)

    // ---------------------------------------------------------------- raw register file
    let r8 o = regs.[o]
    let r16 o = uint16 regs.[o] ||| (uint16 regs.[o + 1] <<< 8)
    let r32 o = uint32 regs.[o] ||| (uint32 regs.[o + 1] <<< 8) ||| (uint32 regs.[o + 2] <<< 16) ||| (uint32 regs.[o + 3] <<< 24)
    let w8 o (v: byte) = regs.[o] <- v
    let w16 o (v: uint16) = regs.[o] <- byte v; regs.[o + 1] <- byte (v >>> 8)
    let w32 o (v: uint32) = for i in 0 .. 3 do regs.[o + i] <- byte (v >>> (8 * i))

    // ---------------------------------------------------------------- state
    let mutable isr = 0u
    let mutable imr = 0u
    let mutable lastAsserted = false
    let mutable irqCount = 0L
    let mutable resetDoneAt = 0L
    let mutable resets = 0
    let mutable txIdx = 0
    let mutable rxIdx = 0
    let mutable txBusy = false
    let mutable stopReq = false
    let mutable rxWaiting = false
    let mutable inRx = false
    let mutable llReadyAt = 0L
    let mutable counterDoneAt = 0L
    let mutable powerOnDone = false
    let macOcp = Dictionary<int, uint16>()
    let eri = Dictionary<int, uint32>()
    let ephy = Array.zeroCreate<uint16> 128
    let gphy = Window()
    let csi = Window()
    let eriW = Window()
    let ephyW = Window()
    let efuse = Window()
    let mutable macMcuWords = 0
    let mutable macMcuEnabled = false
    let mutable pmeCount = 0
    let mutable wakeReason = ""

    // statistics (tally counters, cleared by CounterReset)
    let mutable cTxPackets = 0UL
    let mutable cRxPackets = 0UL
    let mutable cTxErrors = 0UL
    let mutable cRxErrors = 0u
    let mutable cRxMissed = 0u
    let mutable cRxUnicast = 0UL
    let mutable cRxBroadcast = 0UL
    let mutable cRxMulticast = 0UL
    let mutable cTxOctets = 0UL
    let mutable cRxOctets = 0UL
    let mutable cTxUnicast = 0UL
    let mutable cTxBroadcast = 0UL
    let mutable cTxMulticast = 0UL
    let mutable cTxPauseOn = 0u
    let mutable cRxPauseOn = 0u
    let mutable cTdu = 0u
    let mutable cRdu = 0u
    let mutable framesSent = 0L
    let mutable framesRecv = 0L
    let mutable framesDropped = 0L
    let mutable tsoFrames = 0L

    // ---------------------------------------------------------------- PCI / PHY
    let mutable onPowerStateRef : int -> int -> unit = fun _ _ -> ()
    let pci = RtlPciConfig(fun a b -> onPowerStateRef a b)
    let mutable onPhyLinkRef : unit -> unit = ignore
    let phy = RtlPhy(clock, opts, log, lint, fun () -> onPhyLinkRef ())

    let cfgUnlocked () = int (r8 rtlCfg9346) &&& cfg9346Unlock = cfg9346Unlock
    let chipCmd () = int (r8 rtlChipCmd)
    let txEnabled () = chipCmd () &&& chipCmdTxEnb <> 0
    let rxEnabled () = chipCmd () &&& chipCmdRxEnb <> 0
    let inReset () = now () < resetDoneAt
    let d0 () = pci.PowerState = 0
    let macLinkUp () = phy.Link

    // ---------------------------------------------------------------- interrupts
    let mutable intxLevel = false
    let updateIrq () =
        let asserted = (isr &&& imr) <> 0u && d0 ()
        match host.IrqMode() with
        | 0 ->
            if asserted <> intxLevel then
                if asserted then irqCount <- irqCount + 1L
                host.SetIntx asserted
                intxLevel <- asserted
            lastAsserted <- asserted
        | 1 | 2 ->
            // the guest switched INTx off (MSI enable / INTx disable): drop the line
            if intxLevel then
                host.SetIntx false
                intxLevel <- false
            if asserted && not lastAsserted then
                irqCount <- irqCount + 1L
                host.RaiseVector 0
            lastAsserted <- asserted
        | _ -> lastAsserted <- asserted

    let raise (bits: uint32) =
        isr <- isr ||| bits
        updateIrq ()

    // ---------------------------------------------------------------- wake (PME)
    let wolLinkArmed () =
        int (r8 rtlConfig3) &&& config3LinkUp <> 0 && int (r8 rtlConfig5) &&& config5LanWake <> 0
    let pmeSignal (why: string) =
        if int (r8 rtlConfig2) &&& config2PmeSignal <> 0 && not pci.PmeStatus then
            pci.SetPmeStatus()
            pmeCount <- pmeCount + 1
            wakeReason <- why
            log ($"""PME: {why} (PME_En={pci.PmeEnabled})""")

    let phyStatus () =
        if not phy.Link then 0
        else
            let sp =
                match phy.Speed with
                | 2500 -> phySts2500
                | 1000 -> phySts1000
                | 100 -> phySts100
                | _ -> phySts10
            let fc = if phy.PauseResolved then phyStsRxFlow ||| phyStsTxFlow else 0
            phyStsLink ||| sp ||| fc ||| (if phy.FullDuplex then phyStsFullDup else 0)

    do onPhyLinkRef <- fun () ->
        isr <- isr ||| uint32 intLinkChg
        if not (d0 ()) && phy.Link && wolLinkArmed () then pmeSignal "link up (WAKE_PHY)"
        updateIrq ()

    // ---------------------------------------------------------------- DMA helpers
    let dmaRead (a: uint64) (b: byte[]) (o: int) (n: int) =
        if not pci.BusMaster then
            lint "dma" ($"""DMA read 0x{a:x} with bus mastering disabled""")
            false
        else host.DmaRead(a, b, o, n)
    let dmaWrite (a: uint64) (b: byte[]) (o: int) (n: int) =
        if not pci.BusMaster then
            lint "dma" ($"""DMA write 0x{a:x} with bus mastering disabled""")
            false
        else host.DmaWrite(a, b, o, n)
    let ringBase (lo: int) = (uint64 (r32 (lo + 4)) <<< 32) ||| uint64 (r32 lo)
    let readDesc (baseLo: int) (idx: int) =
        let b = Array.zeroCreate<byte> 16
        if dmaRead (ringBase baseLo + uint64 (idx * descSize)) b 0 16 then
            Some(le32 b 0, le32 b 4, le64 b 8)
        else None
    let writeDescWords (baseLo: int) (idx: int) (opts1: uint32) (opts2: uint32 option) =
        let a = ringBase baseLo + uint64 (idx * descSize)
        match opts2 with
        | Some o2 ->
            let b = Array.zeroCreate<byte> 8
            put32le b 0 opts1
            put32le b 4 o2
            // opts2 first: the owner bit in opts1 must flip last
            dmaWrite (a + 4UL) b 4 4 |> ignore
            dmaWrite a b 0 4 |> ignore
        | None ->
            let b = Array.zeroCreate<byte> 4
            put32le b 0 opts1
            dmaWrite a b 0 4 |> ignore

    // ---------------------------------------------------------------- tally counters
    let counterBlock (ext: bool) =
        let b = Array.zeroCreate<byte> (if ext then counterBytesExt else counterBytes)
        let p64 o (v: uint64) = BitConverter.TryWriteBytes(Span<byte>(b, o, 8), v) |> ignore
        let p32 o (v: uint32) = put32le b o v
        let p16 o (v: uint32) = put16le b o (uint16 (min v 0xFFFFu))
        p64 0 cTxPackets
        p64 8 cRxPackets
        p64 16 cTxErrors
        p32 24 cRxErrors
        p16 28 cRxMissed
        p16 30 0u
        p32 32 0u
        p32 36 0u
        p64 40 cRxUnicast
        p64 48 cRxBroadcast
        p32 56 (uint32 cRxMulticast)
        p16 60 0u
        p16 62 0u
        if ext then
            p64 64 cTxOctets
            p64 72 cRxOctets
            p64 80 cRxMulticast
            p64 88 cTxUnicast
            p64 96 cTxBroadcast
            p64 104 cTxMulticast
            p32 112 cTxPauseOn
            p32 152 cRxPauseOn
            p32 176 cRxMissed
            p32 184 cTdu
            p32 188 cRdu
        b
    let clearCounters () =
        cTxPackets <- 0UL; cRxPackets <- 0UL; cTxErrors <- 0UL; cRxErrors <- 0u; cRxMissed <- 0u
        cRxUnicast <- 0UL; cRxBroadcast <- 0UL; cRxMulticast <- 0UL; cTxOctets <- 0UL; cRxOctets <- 0UL
        cTxUnicast <- 0UL; cTxBroadcast <- 0UL; cTxMulticast <- 0UL; cTxPauseOn <- 0u; cRxPauseOn <- 0u
        cTdu <- 0u; cRdu <- 0u
    let macOcpGet a = match macOcp.TryGetValue a with | true, v -> v | _ -> 0us
    let counterTimer = DeviceTimer(clock, fun () ->
        let lo = r32 rtlCounterAddrLow
        let addr = (uint64 (r32 rtlCounterAddrHigh) <<< 32) ||| uint64 (lo &&& ~~~0x3Fu)
        if lo &&& uint32 counterReset <> 0u then clearCounters ()
        if lo &&& uint32 counterDump <> 0u then
            if lo &&& 0x30u <> 0u then lint "counter-align" ($"""tally dump address 0x{addr:x} not 64-byte aligned""")
            let ext = int (macOcpGet 0xEA84) &&& 3 <> 0
            let b = counterBlock ext
            dmaWrite addr b 0 b.Length |> ignore
        w32 rtlCounterAddrLow (lo &&& ~~~(uint32 (counterReset ||| counterDump))))

    // ---------------------------------------------------------------- TX
    let mutable txTimerRef : DeviceTimer = Unchecked.defaultof<_>
    let mutable txBusyUntil = 0L

    let wireNs (bytes: int) =
        let sp = max 10 phy.Speed
        // preamble + IFG + FCS: 24 bytes of overhead per frame
        int64 (bytes + 24) * 8000L / int64 sp

    let fixL4 (f: byte[]) (n: int) (l3: int) (l4: int) (isV6: bool) (proto: int) =
        let l4len = n - l4
        if l4len > 0 then
            let ckOff = if proto = 6 then l4 + 16 else l4 + 6
            if ckOff + 2 <= n then
                f.[ckOff] <- 0uy; f.[ckOff + 1] <- 0uy
                let pseudo = if isV6 then sum16 f (l3 + 8) 32 else sum16 f (l3 + 12) 8
                let s = pseudo + uint64 proto + uint64 l4len + sum16 f l4 l4len
                let mutable c = (~~~(fold s)) &&& 0xFFFF
                if proto = 17 && c = 0 then c <- 0xFFFF
                put16be f ckOff c

    let fixIp4 (f: byte[]) (l3: int) =
        let ihl = int (f.[l3] &&& 0x0Fuy) * 4
        f.[l3 + 10] <- 0uy; f.[l3 + 11] <- 0uy
        put16be f (l3 + 10) (inetChecksum f l3 ihl)

    /// Put one frame on the wire (VLAN insert, pad, statistics).
    let transmit (f0: byte[]) (n0: int) (opts2: uint32) =
        let f, n =
            if opts2 &&& uint32 txVlanTag <> 0u then
                let tci = ((int opts2 &&& 0xFF) <<< 8) ||| ((int opts2 >>> 8) &&& 0xFF)   // swab16
                let g = Array.zeroCreate<byte> (n0 + 4)
                Array.blit f0 0 g 0 12
                put16be g 12 0x8100
                put16be g 14 tci
                Array.blit f0 12 g 16 (n0 - 12)
                g, n0 + 4
            else f0, n0
        let f, n = if n < 60 then (let g = Array.zeroCreate<byte> 60 in Array.blit f 0 g 0 n; g, 60) else f, n
        if macLinkUp () then
            host.Send(f, n) |> ignore
            framesSent <- framesSent + 1L
            cTxPackets <- cTxPackets + 1UL
            cTxOctets <- cTxOctets + uint64 (n + 4)
            if f.[0] = 0xFFuy && f.[1] = 0xFFuy && f.[2] = 0xFFuy && f.[3] = 0xFFuy && f.[4] = 0xFFuy && f.[5] = 0xFFuy then
                cTxBroadcast <- cTxBroadcast + 1UL
            elif f.[0] &&& 1uy <> 0uy then cTxMulticast <- cTxMulticast + 1UL
            else cTxUnicast <- cTxUnicast + 1UL
        else framesDropped <- framesDropped + 1L
        txBusyUntil <- max (now ()) txBusyUntil + wireNs n

    let tso (f: byte[]) (n: int) (opts1: uint32) (opts2: uint32) =
        let l4 = int ((opts1 >>> txGttcphoShift) &&& uint32 txGttcphoMask)
        let mss = int ((opts2 >>> txMssShift) &&& uint32 txMssMask)
        let p = parse f n
        let isV6 = opts1 &&& uint32 txGtsenV6 <> 0u
        if mss = 0 || l4 + 20 > n || p.L3 = L3.NoL3 || p.L4Proto <> 6 || p.L4Off <> l4 then
            lint "tso" ($"""bad TSO request mss={mss} l4off={l4} parsed-l4={p.L4Off} proto={p.L4Proto}""")
            transmit f n opts2
        else
            let l3 = p.L3Off
            let thl = int (f.[l4 + 12] >>> 4) * 4
            let hdr = l4 + thl
            let payload = n - hdr
            let seq0 = be32 f (l4 + 4)
            let id0 = if isV6 then 0 else be16 f (l3 + 4)
            let flags0 = f.[l4 + 13]
            let segs = max 1 ((payload + mss - 1) / mss)
            for i in 0 .. segs - 1 do
                let off = i * mss
                let len = min mss (payload - off)
                let len = max 0 len
                let s = Array.zeroCreate<byte> (hdr + len)
                Array.blit f 0 s 0 hdr
                Array.blit f (hdr + off) s hdr len
                put32be s (l4 + 4) (seq0 + uint32 off)
                let last = i = segs - 1
                // FIN/PSH only on the last segment, CWR only on the first
                let mutable fl = flags0
                if not last then fl <- fl &&& ~~~0x09uy
                if i > 0 then fl <- fl &&& ~~~0x80uy
                s.[l4 + 13] <- fl
                if isV6 then put16be s (l3 + 4) (hdr + len - l3 - 40)
                else
                    put16be s (l3 + 2) (hdr + len - l3)
                    put16be s (l3 + 4) ((id0 + i) &&& 0xFFFF)
                    fixIp4 s l3
                fixL4 s (hdr + len) l3 l4 isV6 6
                transmit s (hdr + len) opts2
            tsoFrames <- tsoFrames + 1L

    let csumOffload (f: byte[]) (n: int) (opts2: uint32) =
        let wantTcp = opts2 &&& uint32 txTcpCs <> 0u
        let wantUdp = opts2 &&& bit txUdpCsBit <> 0u
        let wantIp4 = opts2 &&& uint32 txIpv4Cs <> 0u
        let isV6 = opts2 &&& uint32 txIpv6Cs <> 0u
        if wantTcp || wantUdp || wantIp4 then
            let p = parse f n
            let l4 = int ((opts2 >>> txTcphoShift) &&& uint32 txTcphoMask)
            if wantIp4 && p.L3 = L3.Ipv4 then fixIp4 f p.L3Off
            if wantTcp || wantUdp then
                let proto = if wantTcp then 6 else 17
                if p.L3 = L3.NoL3 || p.L4Proto <> proto then
                    lint "csum-proto" ($"""{(if wantTcp then "TCP" else "UDP")} checksum requested on a frame with L4 protocol {p.L4Proto}""")
                elif l4 <> p.L4Off then
                    lint "csum-offset" ($"""TCPHO {l4} but the transport header is at {p.L4Off}""")
                else fixL4 f n p.L3Off l4 isV6 proto

    let txFrame (descs: (int * uint32 * uint32 * uint64) list) =
        let total = descs |> List.sumBy (fun (_, o1, _, _) -> int (o1 &&& uint32 txLenMask))
        let f = Array.zeroCreate<byte> total
        let mutable pos = 0
        let mutable ok = true
        for (_, o1, _, a) in descs do
            let len = int (o1 &&& uint32 txLenMask)
            if len = 0 then lint "tx-len0" "TX descriptor with zero length"
            if ok && len > 0 then ok <- dmaRead a f pos len
            pos <- pos + len
        let (_, o1, o2, _) = List.head descs
        if ok then
            if o1 &&& uint32 (txGtsenV4 ||| txGtsenV6) <> 0u then tso f total o1 o2
            else
                csumOffload f total o2
                transmit f total o2

    let txStep () =
        txBusy <- false
        let mutable go = txEnabled () && not stopReq && not (inReset ()) && d0 ()
        let mutable frames = 0
        while go do
            match readDesc rtlTxDescStartLow txIdx with
            | None -> go <- false
            | Some(o1, _, _) when o1 &&& flag31 = 0u ->
                isr <- isr ||| uint32 intTxDescUnavail
                cTdu <- cTdu + 1u
                go <- false
            | Some(o1, o2, a) ->
                if o1 &&& uint32 descFirstFrag = 0u then
                    lint "tx-fs" ($"""TX descriptor {txIdx} owned without FirstFrag""")
                // collect the chain up to LastFrag; every descriptor must already be owned
                let mutable chain = [ (txIdx, o1, o2, a) ]
                let mutable idx = txIdx
                let mutable cur = o1
                let mutable complete = cur &&& uint32 descLastFrag <> 0u
                let mutable stalled = false
                while not complete && not stalled do
                    idx <- if cur &&& uint32 descEor <> 0u then 0 else (idx + 1) % 4096
                    match readDesc rtlTxDescStartLow idx with
                    | Some(n1, n2, na) when n1 &&& flag31 <> 0u ->
                        chain <- chain @ [ (idx, n1, n2, na) ]
                        cur <- n1
                        complete <- n1 &&& uint32 descLastFrag <> 0u
                    | _ ->
                        lint "tx-frag" ($"""TX chain from descriptor {txIdx} reaches non-owned descriptor {idx} before LastFrag""")
                        stalled <- true
                if stalled then go <- false
                else
                    txFrame chain
                    for (i, d1, _, _) in chain do
                        writeDescWords rtlTxDescStartLow i (d1 &&& ~~~flag31) None
                    txIdx <- if cur &&& uint32 descEor <> 0u then 0 else (idx + 1) % 4096
                    frames <- frames + 1
                    isr <- isr ||| uint32 intTxOk
                    // pace on wire time: continue later if the wire is busy
                    if txBusyUntil > now () + 2_000L then
                        txBusy <- true
                        txTimerRef.ArmAt txBusyUntil
                        go <- false
        updateIrq ()

    do txTimerRef <- DeviceTimer(clock, txStep)

    let kickTx () =
        if not (txEnabled ()) then lint "tx-no-enable" "TxPoll doorbell while ChipCmd.TxEnb is clear"
        elif not txBusy then
            txBusy <- true
            txTimerRef.ArmAt(max (now () + 500L) txBusyUntil)

    // ---------------------------------------------------------------- RX
    let mutable rxPollRef : DeviceTimer = Unchecked.defaultof<_>

    let mcHashHit (f: byte[]) =
        // inverse of r8169's rtl_set_rx_mode: bit_nr = ether_crc(addr) >> 26,
        // filter words swapped and byte-swapped into MAR0..7
        let mutable crc = 0xFFFFFFFFu
        for i in 0 .. 5 do
            let mutable b = uint32 f.[i]
            for _ in 0 .. 7 do
                let fb = ((crc >>> 31) ^^^ b) &&& 1u
                crc <- crc <<< 1
                if fb <> 0u then crc <- crc ^^^ 0x04C11DB7u
                b <- b >>> 1
        let n = int (crc >>> 26)
        let w = n / 32
        let bitn = n % 32
        let byteAddr = (if w = 1 then rtlMar0 else rtlMar0 + 4) + 3 - bitn / 8
        int (r8 byteAddr) &&& (1 <<< (bitn % 8)) <> 0

    let isMagic (f: byte[]) (n: int) =
        let mutable found = false
        let mutable i = 0
        while not found && i + 102 <= n do
            let mutable ok = true
            for k in 0 .. 5 do if f.[i + k] <> 0xFFuy then ok <- false
            if ok then
                for r in 0 .. 15 do
                    for k in 0 .. 5 do
                        if f.[i + 6 + r * 6 + k] <> mac.[k] then ok <- false
            if ok then found <- true
            i <- i + 1
        found

    /// Destination filter -> Some(opts1 address-match bits) or None (dropped).
    let rxFilter (f: byte[]) =
        let rc = int (r32 rtlRxConfig)
        let promisc = rc &&& rxAcceptAllPhys <> 0
        let bcast = Array.forall (fun i -> f.[i] = 0xFFuy) [| 0 .. 5 |]
        if bcast then (if rc &&& rxAcceptBroadcast <> 0 || promisc then Some(uint32 rxBar) else None)
        elif f.[0] &&& 1uy <> 0uy then
            if promisc || (rc &&& rxAcceptMulticast <> 0 && mcHashHit f) then Some(uint32 rxMar) else None
        else
            let mine = Array.forall (fun i -> f.[i] = r8 (rtlMac0 + i)) [| 0 .. 5 |]
            if mine && rc &&& rxAcceptMyPhys <> 0 then Some(uint32 rxPam)
            elif promisc then Some 0u
            else None

    let rxChecksum (f: byte[]) (n: int) =
        if int (r16 rtlCPlusCmd) &&& cpRxChkSum = 0 then 0u
        else
            let p = parse f n
            match p.L3 with
            | L3.Ipv4 ->
                let ipBad = inetChecksum f p.L3Off p.L3HdrLen <> 0
                let mutable st = if ipBad then uint32 rxIpFail else 0u
                match p.L4Proto with
                | 6 ->
                    st <- st ||| uint32 rxPid0
                    if verifyL4 f p = Some false then st <- st ||| uint32 rxTcpFail
                | 17 ->
                    st <- st ||| uint32 rxPid1
                    if verifyL4 f p = Some false then st <- st ||| uint32 rxUdpFail
                | _ -> st <- st ||| uint32 (rxPid0 ||| rxPid1)
                st
            | L3.Ipv6 ->
                match p.L4Proto with
                | 6 -> uint32 rxPid0 ||| (if verifyL4 f p = Some false then uint32 rxTcpFail else 0u)
                | 17 -> uint32 rxPid1 ||| (if verifyL4 f p = Some false then uint32 rxUdpFail else 0u)
                | _ -> uint32 (rxPid0 ||| rxPid1)
            | _ -> 0u

    let receiveCore (frame: byte[]) (len: int) : int =
        if not powerOnDone then len
        elif not (d0 ()) then
            // D3hot: only the wake logic looks at frames
            if int (macOcpGet 0xC0B6) &&& 1 <> 0 && int (r8 rtlConfig5) &&& config5LanWake <> 0 && isMagic frame len then
                pmeSignal "magic packet (WAKE_MAGIC)"
            len
        elif not (rxEnabled ()) || inReset () || stopReq || r32 rtlMisc &&& uint32 miscRxdvGatedEn <> 0u || not (macLinkUp ()) then
            len
        elif len < 14 then len
        else
            match rxFilter frame with
            | None -> len
            | Some amBits ->
                // the wire frame: padded to 60 bytes; check RxMaxSize before delivery
                let padded = max 60 len
                let rawTotal = padded + 4
                let rc = r32 rtlRxConfig
                let maxSize = int (r16 rtlRxMaxSize)
                let oversize = maxSize > 0 && rawTotal > maxSize
                if oversize && rc &&& uint32 rxAcceptErr = 0u then
                    cRxErrors <- cRxErrors + 1u
                    framesDropped <- framesDropped + 1L
                    len
                else
                    let mutable f = Array.zeroCreate<byte> padded
                    Array.blit frame 0 f 0 len
                    let mutable n = padded
                    let mutable opts2 = 0u
                    let mutable errBits = if oversize then uint32 (rxRes ||| rxRwt) else 0u
                    if oversize then cRxErrors <- cRxErrors + 1u
                    let strip =
                        if opts.Is8168 then int (r16 rtlCPlusCmd) &&& cpRxVlan <> 0
                        else rc &&& uint32 (rxVlanInner8125 ||| rxVlanOuter8125) <> 0u
                    if strip && be16 f 12 = 0x8100 && n >= 18 then
                        let tci = be16 f 14
                        let g = Array.zeroCreate<byte> (n - 4)
                        Array.blit f 0 g 0 12
                        Array.blit f 16 g 12 (n - 16)
                        f <- g
                        n <- n - 4
                        opts2 <- uint32 rxVlanTagAvail ||| uint32 (((tci &&& 0xFF) <<< 8) ||| (tci >>> 8))
                    let p = parse f n
                    if p.L3 = L3.Ipv4 then opts2 <- opts2 ||| uint32 rxV4f
                    elif p.L3 = L3.Ipv6 then opts2 <- opts2 ||| bit rxV6fBit
                    let cs = rxChecksum f n
                    // append the FCS as received (truncate to RxMaxSize on accepted oversize)
                    let fullTotal = n + 4
                    let wire = Array.zeroCreate<byte> fullTotal
                    Array.blit f 0 wire 0 n
                    put32le wire n (crc32 f 0 n)
                    let total = if oversize then min fullTotal maxSize else fullTotal
                    // fill descriptors
                    let mutable idx = rxIdx
                    let mutable off = 0
                    let mutable first = true
                    let mutable stalled = false
                    let mutable used = []
                    while off < total && not stalled do
                        match readDesc rtlRxDescAddrLow idx with
                        | Some(o1, _, a) when o1 &&& flag31 <> 0u ->
                            let size = int (o1 &&& uint32 rxBufSizeMask)
                            if size = 0 then
                                lint "rx-bufsize" ($"""RX descriptor {idx} owned with buffer size 0""")
                                stalled <- true
                            else
                                let chunk = min size (total - off)
                                used <- used @ [ (idx, o1, a, off, chunk, first) ]
                                off <- off + chunk
                                first <- false
                                idx <- if o1 &&& uint32 descEor <> 0u then 0 else idx + 1
                        | _ -> stalled <- true
                    if stalled then
                        // no free descriptor: the frame waits in the RX FIFO (RDU), polled again shortly
                        if not rxWaiting then
                            isr <- isr ||| uint32 intRxDescUnavail
                            cRdu <- cRdu + 1u
                            updateIrq ()
                        rxWaiting <- true
                        rxPollRef.ArmNoLaterThan(now () + 20_000L)
                        0
                    else
                        let mutable ok = true
                        for (_, _, a, o, c, _) in used do
                            if ok then ok <- dmaWrite a wire o c
                        if not ok && errBits = 0u then
                            errBits <- uint32 rxRes
                            cRxErrors <- cRxErrors + 1u
                        let lastI = List.length used - 1
                        used |> List.iteri (fun i (di, o1, _, _, c, fs) ->
                            let ls = i = lastI
                            let mutable st = (o1 &&& uint32 descEor) ||| amBits
                            if fs then st <- st ||| uint32 descFirstFrag
                            if ls then st <- st ||| uint32 descLastFrag ||| errBits ||| cs ||| uint32 (total &&& rxLenMask)
                            else st <- st ||| uint32 (c &&& rxLenMask)
                            writeDescWords rtlRxDescAddrLow di st (Some(if ls then opts2 else 0u)))
                        rxIdx <- idx
                        rxWaiting <- false
                        if errBits = 0u then
                            framesRecv <- framesRecv + 1L
                            cRxPackets <- cRxPackets + 1UL
                            cRxOctets <- cRxOctets + uint64 total
                            if amBits = uint32 rxBar then cRxBroadcast <- cRxBroadcast + 1UL
                            elif amBits = uint32 rxMar then cRxMulticast <- cRxMulticast + 1UL
                            elif amBits = uint32 rxPam then cRxUnicast <- cRxUnicast + 1UL
                            raise (uint32 intRxOk)
                        else
                            raise (uint32 intRxErr)
                        len

    do rxPollRef <- DeviceTimer(clock, fun () ->
        if rxWaiting then
            // re-fetch the descriptor at the RX index; hand the FIFO back to QEMU when free
            match (if d0 () && pci.BusMaster then readDesc rtlRxDescAddrLow rxIdx else None) with
            | Some(o1, _, _) when o1 &&& flag31 <> 0u ->
                rxWaiting <- false
                host.RxReady()
            | _ ->
                if rxEnabled () && d0 () then rxPollRef.ArmAt(now () + 20_000L)
                else
                    rxWaiting <- false
                    host.RxReady())

    // ---------------------------------------------------------------- resets
    let stopEngines () =
        txTimerRef.Cancel()
        txBusy <- false
        if rxWaiting then
            rxWaiting <- false
            rxPollRef.Cancel()
            host.RxReady()

    let macReset () =
        resets <- resets + 1
        stopEngines ()
        counterTimer.Cancel()
        counterDoneAt <- 0L
        w32 rtlCounterAddrLow (r32 rtlCounterAddrLow &&& ~~~(uint32 (counterReset ||| counterDump)))
        txBusyUntil <- 0L
        isr <- 0u
        imr <- 0u
        txIdx <- 0
        rxIdx <- 0
        stopReq <- false
        w8 rtlChipCmd 0uy
        resetDoneAt <- now () + 5_000L
        updateIrq ()

    let powerOnDefaults () =
        counterTimer.Cancel()
        resetDoneAt <- 0L
        llReadyAt <- 0L
        counterDoneAt <- 0L
        txBusyUntil <- 0L
        Array.Clear regs
        macOcp.Clear()
        eri.Clear()
        Array.Clear ephy
        for i in 0 .. 5 do
            regs.[rtlMac0 + i] <- mac.[i]
            if not opts.Is8168 then regs.[rtlMac0Bkp + i] <- mac.[i]
        if opts.Is8168 then
            eri.[0xE0] <- r32 rtlMac0
            eri.[0xE4] <- uint32 (r16 rtlMac4)
        w32 rtlTxConfig (0x03000700u)                    // IFG 3, DMA burst unlimited (XID added on read)
        w32 rtlRxConfig (uint32 ((if opts.Is8168 then rxCfg8168H else rxFetchDflt8125) ||| rxDmaBurst))
        w16 rtlCPlusCmd (uint16 cpNormalMode)
        w8 rtlConfig1 0x8Cuy                             // LEDS, MEMMAP, IOMAP
        w8 rtlConfig2 0x80uy                             // ClkReqEn (board default)
        w8 rtlConfig3 0x02uy                             // Rdy_to_L23
        w8 rtlConfig5 0x01uy                             // ASPM enabled by the board firmware
        w8 rtlMcu (byte (mcuNowIsOob ||| mcuTxEmpty ||| mcuRxEmpty ||| mcuLinkListRdy))
        w16 rtlRxMaxSize 0x4000us
        w16 rtlLedSel0 0x0200us
        w16 rtlLedSel1 0x0028us
        w16 rtlLedSel2 0x0000us
        w16 rtlLedSel3 0x0000us
        macOcp.[0xD006] <- 0x0000us                      // not SFP mode
        macOcp.[0xC0B2] <- 0x0000us                      // system vendor did not flag ASPM L1.2 safe
        isr <- 0u
        imr <- 0u
        txIdx <- 0
        rxIdx <- 0
        stopReq <- false
        macMcuEnabled <- false
        macMcuWords <- 0
        clearCounters ()
        lastAsserted <- false

    // ---------------------------------------------------------------- indirect windows
    let macOcpWrite (a: int) (v: uint16) =
        match a with
        | 0xE8DE ->
            let old = macOcpGet a
            macOcp.[a] <- v
            // link-list (shared FIFO) re-init: LINK_LIST_RDY drops while the MAC rebuilds it
            if (int old &&& 0x4000 <> 0 && int v &&& 0x4000 = 0) || (int v &&& 0x8000 <> 0 && int old &&& 0x8000 = 0) then
                llReadyAt <- now () + 30_000L
        | 0xFC26 ->
            macOcp.[a] <- v
            let en = int v &&& 0x8000 <> 0
            if en && not macMcuEnabled then
                log ($"""MAC MCU patch enabled: {macMcuWords} code words, breakpoint enable 0x{macOcpGet 0xFC48:x4}""")
            macMcuEnabled <- en
        | x when x >= 0xF800 && x < 0xFC00 ->
            // the code RAM is live while any breakpoint is armed (0xFC48):
            // rtl8125b-2.fw clears 0xFC48 before it loads code
            if macOcpGet 0xFC48 <> 0us then lint "mac-mcu" ($"""MAC MCU code RAM 0x{x:x4} written while breakpoints are armed (0xFC48=0x{macOcpGet 0xFC48:x4})""")
            macOcp.[a] <- v
            macMcuWords <- macMcuWords + 1
        | _ -> macOcp.[a] <- v

    let macOcpRead (a: int) : uint16 =
        match a with
        | 0xE00E -> macOcpGet a &&& ~~~0x2000us          // bit 13: MAC busy, never stuck
        | _ -> macOcpGet a

    // OCP address: r8169 writes (reg << 15) | data with an even reg, so the
    // address word is bits 16..30 (reg / 2); bit 15 belongs to the data.
    let ocpAddr (v: uint32) = int ((v >>> 16) &&& 0x7FFFu) <<< 1

    let windowRead (w: Window) =
        // flag semantics: write cmd = flag set until done; read cmd = flag set when data valid
        if now () < w.DoneAt then (if w.IsWrite then w.Value ||| flag31 else w.Value &&& ~~~flag31)
        else (if w.IsWrite then w.Value &&& ~~~flag31 else (w.Value &&& 0xFFFF0000u) ||| flag31 ||| (w.Data &&& 0xFFFFu))

    let phyOcpAccess (v: uint32) =
        if now () < gphy.DoneAt then lint "phy-ocp-busy" "GPHY_OCP written while the previous PHY access is in flight"
        let a = ocpAddr v
        gphy.Value <- v
        gphy.IsWrite <- v &&& flag31 <> 0u
        gphy.DoneAt <- now () + opts.PhyOcpNs
        if gphy.IsWrite then phy.Write(a, uint16 v)
        else gphy.Data <- uint32 (phy.Read a)

    let ephyAccess (v: uint32) =
        let r = int ((v >>> ephyRegShift) &&& 0x7Fu)
        ephyW.Value <- v
        ephyW.IsWrite <- v &&& flag31 <> 0u
        ephyW.DoneAt <- now () + 5_000L
        if ephyW.IsWrite then ephy.[r] <- uint16 v
        else ephyW.Data <- uint32 ephy.[r]

    let csiAccess (v: uint32) =
        let a = int (v &&& 0xFFFu)
        csi.Value <- v
        csi.IsWrite <- v &&& flag31 <> 0u
        csi.DoneAt <- now () + 5_000L
        if int (v >>> 12) &&& 0xF <> 0xF then lint "csi" ($"""CSI access 0x{a:x3} with partial byte enables""")
        if csi.IsWrite then pci.CsiWrite(a, r32 rtlCsiDr)
        else csi.Data <- pci.CsiRead a

    let eriAccess (v: uint32) =
        let a = int (v &&& 0xFFFu)
        let typ = int ((v >>> 16) &&& 3u)
        let key = (typ <<< 16) ||| a
        eriW.Value <- v
        eriW.IsWrite <- v &&& flag31 <> 0u
        eriW.DoneAt <- now () + 5_000L
        if eriW.IsWrite then
            let mask = int ((v >>> 12) &&& 0xFu)
            let old = match eri.TryGetValue key with | true, x -> x | _ -> 0u
            let mutable m = 0u
            for i in 0 .. 3 do if mask &&& (1 <<< i) <> 0 then m <- m ||| (0xFFu <<< (8 * i))
            eri.[key] <- (old &&& ~~~m) ||| (r32 rtlEriDr &&& m)
        else eriW.Data <- (match eri.TryGetValue key with | true, x -> x | _ -> 0u)

    // ---------------------------------------------------------------- register access
    let busyOrIdle () = not txBusy && not rxWaiting

    /// Live value of a dynamic register, written into the byte array before a read.
    let refresh (o: int) =
        match o with
        | x when x = rtlChipCmd ->
            let mutable v = int (r8 x) &&& (chipCmdTxEnb ||| chipCmdRxEnb)
            if inReset () then v <- v ||| chipCmdReset
            v <- v ||| chipCmdRxBufEmpty
            w8 x (byte v)
        | x when x = maskReg -> if opts.Is8168 then w16 x (uint16 imr) else w32 x imr
        | x when x = statusReg -> if opts.Is8168 then w16 x (uint16 isr) else w32 x isr
        | x when x = rtlTxConfig ->
            let v = (r32 x &&& 0x030F0FFFu &&& ~~~(uint32 txCfgEmpty)) ||| (uint32 xid <<< 20)
            w32 x (if txBusy then v else v ||| uint32 txCfgEmpty)
        | x when x = rtlPhyStatus -> w16 x (uint16 (phyStatus ()))
        | x when x = rtlGphyOcp -> w32 x (windowRead gphy)
        | x when x = rtlCsiAr -> w32 x (windowRead csi)
        | x when x = rtlCsiDr -> (if not csi.IsWrite && now () >= csi.DoneAt then w32 x csi.Data)
        | x when x = rtlEphyAr -> w32 x (windowRead ephyW)
        | x when x = rtlEriAr -> w32 x (windowRead eriW)
        | x when x = rtlEriDr -> (if not eriW.IsWrite && now () >= eriW.DoneAt then w32 x eriW.Data)
        | x when x = rtlEfuseAr -> w32 x (windowRead efuse)
        | x when x = poll -> if opts.Is8168 then w8 x 0uy else w16 x 0us
        | x when x = rtlMcu ->
            let mutable v = int (r8 x) &&& (mcuNowIsOob ||| 0x0C)
            if busyOrIdle () then v <- v ||| mcuTxEmpty ||| mcuRxEmpty
            if now () >= llReadyAt then v <- v ||| mcuLinkListRdy
            w8 x (byte v)
        | x when x = rtlIntrMitigate && not opts.Is8168 ->
            let v = int (r16 x) &&& ~~~0x0103
            w16 x (uint16 (if busyOrIdle () then v ||| 0x0103 else v))
        | x when x = rtlCounterAddrLow ->
            if now () >= counterDoneAt then ()
        | _ -> ()

    let dynamicRegs =
        [| rtlChipCmd; maskReg; statusReg; rtlTxConfig; rtlPhyStatus; rtlGphyOcp; rtlCsiAr; rtlCsiDr
           rtlEphyAr; rtlEriAr; rtlEriDr; rtlEfuseAr; poll; rtlMcu; rtlIntrMitigate |]
    let dynWidth o =
        if o = rtlChipCmd || o = rtlMcu then 1
        elif o = maskReg || o = statusReg then irqWidth
        elif o = poll then pollWidth
        elif o = rtlPhyStatus || o = rtlIntrMitigate then 2
        else 4

    let readBytes (off: int) (len: int) : uint32 =
        for o in dynamicRegs do
            if o < off + len && o + dynWidth o > off then refresh o
        let mutable v = 0u
        for i in 0 .. len - 1 do v <- v ||| (uint32 regs.[off + i] <<< (8 * i))
        v

    /// Registers with write side effects: (start, width).
    let writeRegs =
        [| rtlMac0, 4; rtlMac4, 4; rtlCounterAddrLow, 4; rtlTxDescStartLow, 4; rtlTxDescStartHigh, 4
           rtlChipCmd, 1; maskReg, irqWidth; statusReg, irqWidth; rtlTxConfig, 4; rtlRxConfig, 4; rtlCfg9346, 1
           rtlConfig0, 1; rtlConfig1, 1; rtlConfig2, 1; rtlConfig3, 1; rtlConfig4, 1; rtlConfig5, 1
           rtlCsiAr, 4; rtlPhyStatus, 2; rtlEriAr, 4; rtlEphyAr, 4; poll, pollWidth; rtlOcpDr, 4; rtlGphyOcp, 4
           rtlMcu, 1; rtlEfuseAr, 4; rtlRxDescAddrLow, 4; rtlRxDescAddrHigh, 4; rtlMac0Bkp, 8 |]
    let writeRegIndex =
        let d = Dictionary<int, int * int>()
        for (s, w) in writeRegs do
            for i in 0 .. w - 1 do d.[s + i] <- (s, w)
        d

    let ringWrite (o: int) (v: uint32) (mask: uint32) =
        let isTx = o = rtlTxDescStartLow || o = rtlTxDescStartHigh
        if (isTx && txEnabled ()) || (not isTx && rxEnabled ()) then
            lint "ring-move" ($"""{(if isTx then "TX" else "RX")} ring base 0x{o:x2} written while the engine is enabled""")
        let nv = (r32 o &&& ~~~mask) ||| (v &&& mask)
        if (o = rtlTxDescStartLow || o = rtlRxDescAddrLow) && nv &&& 0xFFu <> 0u then
            lint "ring-align" ($"""ring base 0x{o:x2} = 0x{nv:x8} is not 256-byte aligned""")
        w32 o nv

    /// Write `v` (already positioned within the register) with byte-lane `mask`.
    let writeReg (o: int) (width: int) (v: uint32) (mask: uint32) =
        let merged (cur: uint32) = (cur &&& ~~~mask) ||| (v &&& mask)
        match o with
        | x when x = rtlMac0 || x = rtlMac4 ->
            if cfgUnlocked () then
                let nv = merged (r32 x)
                w32 x (if x = rtlMac4 then nv &&& 0xFFFFu else nv)
            else lint "idr-locked" ($"""MAC address register 0x{x:x2} written while Cfg9346 is locked (ignored)""")
        | x when x = rtlCounterAddrLow ->
            let nv = merged (r32 x)
            w32 x nv
            if nv &&& uint32 (counterDump ||| counterReset) <> 0u then
                counterDoneAt <- now () + 3_000L
                counterTimer.ArmAt counterDoneAt
        | x when x = rtlTxDescStartLow || x = rtlTxDescStartHigh || x = rtlRxDescAddrLow || x = rtlRxDescAddrHigh ->
            ringWrite x v mask
        | x when x = rtlChipCmd ->
            let b = int v &&& 0xFF
            if b &&& chipCmdReset <> 0 then macReset ()
            else
                if b &&& chipCmdStopReq <> 0 then
                    stopReq <- true
                    stopEngines ()
                elif b &&& (chipCmdTxEnb ||| chipCmdRxEnb) <> 0 then
                    stopReq <- false
                let wasRx = rxEnabled ()
                w8 x (byte (b &&& (chipCmdTxEnb ||| chipCmdRxEnb)))
                if rxEnabled () && not wasRx && rxWaiting then rxPollRef.ArmAt(now () + 1_000L)
        | x when x = maskReg ->
            imr <- merged imr
            updateIrq ()
        | x when x = statusReg ->
            isr <- isr &&& ~~~(v &&& mask)
            updateIrq ()
        | x when x = rtlTxConfig -> w32 x (merged (r32 x) &&& 0x038F0FFFu)
        | x when x = rtlRxConfig -> w32 x (merged (r32 x))
        | x when x = rtlCfg9346 -> w8 x (byte (v &&& 0xC0u))
        | x when x >= rtlConfig0 && x <= rtlConfig5 ->
            if cfgUnlocked () then w8 x (byte v)
            else lint "config-locked" ($"""Config{x - rtlConfig0} written while Cfg9346 is locked (ignored)""")
        | x when x = rtlCsiAr -> csiAccess v
        | x when x = rtlPhyStatus -> ()
        | x when x = rtlEriAr -> eriAccess v
        | x when x = rtlEphyAr -> ephyAccess v
        | x when x = poll -> if v &&& pollBit <> 0u then kickTx ()
        | x when x = rtlOcpDr ->
            let a = ocpAddr v
            if v &&& flag31 <> 0u then macOcpWrite a (uint16 v)
            else w32 x ((v &&& 0xFFFF0000u) ||| uint32 (macOcpRead a))
            if v &&& flag31 <> 0u then w32 x v
        | x when x = rtlGphyOcp -> phyOcpAccess v
        | x when x = rtlMcu ->
            // NOW_IS_OOB and EN_NDP/EN_OOB_RESET are writable; FIFO/ready bits are status
            w8 x (byte ((int (r8 x) &&& ~~~(mcuNowIsOob ||| 0x0C)) ||| (int v &&& (mcuNowIsOob ||| 0x0C))))
        | x when x = rtlEfuseAr ->
            efuse.Value <- v
            efuse.IsWrite <- v &&& flag31 <> 0u
            efuse.DoneAt <- now () + 10_000L
            efuse.Data <- 0xFFu                               // unprogrammed eFuse
        | x when x = rtlMac0Bkp -> lint "read-only" "MAC0_BKP is read-only"
        | _ ->
            for i in 0 .. width - 1 do
                if (mask >>> (8 * i)) &&& 0xFFu <> 0u then regs.[o + i] <- byte (v >>> (8 * i))

    let writeBytes (off: int) (len: int) (value: uint32) =
        let mutable i = 0
        while i < len do
            let a = off + i
            match writeRegIndex.TryGetValue a with
            | true, (s, w) ->
                // gather every byte of this access that falls into register [s, s+w)
                let mutable v = 0u
                let mutable m = 0u
                let mutable j = i
                while j < len && off + j < s + w do
                    let sh = 8 * (off + j - s)
                    if sh < 32 then
                        v <- v ||| (((value >>> (8 * j)) &&& 0xFFu) <<< sh)
                        m <- m ||| (0xFFu <<< sh)
                    j <- j + 1
                writeReg s w v m
                i <- j
            | _ ->
                regs.[a] <- byte (value >>> (8 * i))
                i <- i + 1

    do onPowerStateRef <- fun oldPs ps ->
        if ps = 3 then
            log "D0 -> D3hot"
            stopEngines ()
            updateIrq ()
        elif oldPs = 3 && ps = 0 then
            log "D3hot -> D0 (NoSoftRst: MAC state kept)"
            updateIrq ()

    member _.Mac = mac
    member _.Phy = phy
    member _.Pci = pci
    member _.LintCount = lintCount
    member _.Resets = resets
    member _.IrqCount = irqCount
    member _.FramesSent = framesSent
    member _.FramesReceived = framesRecv
    member _.Isr = isr
    member _.Imr = imr
    member _.VendorId = uint16 rtlPciVendor
    member _.DeviceId = uint16 opts.DeviceId
    member _.Revision = byte opts.Revision
    member _.PmeCount = pmeCount

    member this.PowerOn() =
        powerOnDefaults ()
        let cable = if host.HasBackend then host.BackendLinkUp() else opts.Cable
        phy.SetCable cable
        phy.PowerOn()
        powerOnDone <- true

    /// BAR access.  bar 0 = I/O (aliases MMIO 0x00-0xFF), bar 2 = MMIO.
    member this.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        let o = int off
        let size = if bar = rtlBarIo then rtlIoSize else opts.MmioSize
        if o < 0 || o + len > size || (bar <> rtlBarIo && bar <> rtlBarMmio) then Array.fill buf 0 len 0xFFuy
        elif not (d0 ()) then
            lint "d3-access" ($"""BAR{bar} read 0x{o:x} in D3hot""")
            Array.fill buf 0 len 0xFFuy
        else
            let mutable i = 0
            while i < len do
                let n = min 4 (len - i)
                let v = readBytes (o + i) n
                for j in 0 .. n - 1 do buf.[i + j] <- byte (v >>> (8 * j))
                i <- i + n
            if opts.TraceRegs then
                let mutable v = 0UL
                for j in 0 .. min 7 (len - 1) do v <- v ||| (uint64 buf.[j] <<< (8 * j))
                log ($"""rd{len * 8} {o:x4} = {v:x}""")

    member this.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        let o = int off
        let size = if bar = rtlBarIo then rtlIoSize else opts.MmioSize
        if o >= 0 && o + len <= size && (bar = rtlBarIo || bar = rtlBarMmio) then
            if not (d0 ()) then lint "d3-access" ($"""BAR{bar} write 0x{o:x} in D3hot""")
            else
                let mutable i = 0
                while i < len do
                    let n = min 4 (len - i)
                    let mutable v = 0u
                    for j in 0 .. n - 1 do v <- v ||| (uint32 buf.[i + j] <<< (8 * j))
                    if opts.TraceRegs then log ($"""wr{n * 8} {o + i:x4} = {v:x}""")
                    writeBytes (o + i) n v
                    i <- i + n

    member _.Receive(frame: byte[], len: int) : int =
        if inRx then len
        else
            inRx <- true
            try receiveCore frame len
            finally inRx <- false

    member _.CanReceive = not rxWaiting
    member _.BackendLinkChanged(up: bool) = phy.SetCable up

    /// QEMU device reset (PCI reset / power cycle of the function).
    member this.DeviceReset() =
        pci.Reset()
        stopEngines ()
        this.PowerOn()

    member _.Passed = lintCount = 0

    member _.Summary() =
        $"""resets={resets} irqs={irqCount} tx={framesSent} rx={framesRecv} tso={tsoFrames} dropped={framesDropped} linkups={phy.LinkUps} phy_patched={phy.Patched} phy_patch_ver=0x{(max 0 phy.PatchVersion):x4} mac_mcu_words={macMcuWords} pme={pmeCount}{(if wakeReason <> "" then " wake=" + wakeReason.Replace(' ', '_') else "")} lint={lintCount}"""
