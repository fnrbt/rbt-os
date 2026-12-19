/// Emulated Intel I226-V (8086:125C): MAC register file, NVM interface,
/// MDIO to the internal GPY211 PHY, interrupts (legacy INTx / MSI / MSI-X
/// with IVAR, EIAC/EIAM auto-clear/mask and EITR throttling), four RX and
/// four TX queues with advanced descriptors, RSS, checksum offload, TSO,
/// VLAN insert/strip, MAC/PHY loopback, clear-on-read statistics, IEEE 1588
/// SYSTIM + TX timestamps, PTM, LTR/EEE registers.
///
/// Ground truth: what the Linux igc driver (v7.0) requires of real hardware
/// and the I225/I226 datasheet.  All delays run on the IDeviceClock.
namespace FakeNic

open System
open System.Collections.Generic
open IgcRegs
open FakeNic.Packet

/// What the model needs from its host (QEMU device or test harness).
type INicHost =
    abstract DmaRead : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    /// 0 = INTx, 1 = MSI, 2 = MSI-X (what the guest enabled in config space).
    abstract IrqMode : unit -> int
    /// MSI / MSI-X message (vector = MSI-X table entry).
    abstract RaiseVector : vector: int -> unit
    /// INTA# level.
    abstract SetIntx : level: bool -> unit
    abstract Log : level: int * msg: string -> unit
    /// Put a frame (no FCS) on the wire; false = no backend / dropped.
    abstract Send : frame: byte[] * len: int -> bool
    /// RX room is available again (the host flushes its queue; may re-enter Receive).
    abstract RxReady : unit -> unit
    abstract HasBackend : bool
    abstract BackendLinkUp : unit -> bool

[<AllowNullLiteral>]
type private TxCtx() =
    member val VlanMacIp = 0u with get, set
    member val TypeTucmd = 0u with get, set
    member val MssL4lenIdx = 0u with get, set

type IgcDevice(opts: NicOptions, host: INicHost, clock: IDeviceClock, qemuMac: byte[] option) =
    let mac =
        match opts.Mac, qemuMac with
        | Some m, _ -> m
        | None, Some m -> m
        | None, None -> [| 0x00uy; 0xA0uy; 0xC9uy; 0x12uy; 0x34uy; 0x56uy |]
    let regs = Array.zeroCreate<uint32> (igcBar0Size / 4)
    let nvm = Nvm(opts, mac)
    do nvm.Build()

    let log (s: string) = host.Log(0, s)
    let warn (s: string) = host.Log(1, s)
    let mutable lintCount = 0
    let lintSeen = HashSet<string>()
    let lint (rule: string) (msg: string) =
        lintCount <- lintCount + 1
        if opts.HwLint && lintSeen.Count < 200 && lintSeen.Add(rule + msg) then
            host.Log(2, "HWLINT " + rule + ": " + msg)

    let now () = clock.NowNs()
    let rd (r: int) = regs.[r >>> 2]
    let wr (r: int) (v: uint32) = regs.[r >>> 2] <- v
    let bit (n: int) = 1u <<< n
    let u (v: int) = uint32 v

    // ---------------------------------------------------------------- state
    let mutable autoRdAt = 0L
    let mutable flashBusyUntil = 0L
    let mutable mdicDoneAt = 0L
    let mutable mdicResult = 0u
    let mutable gioMasterOff = false
    let mutable macLink = false
    let mutable resets = 0
    let mutable phyRstCompAt = Int64.MaxValue

    // interrupts
    let mutable icrSeen = 0u              // (ICR & IMS) already folded into EICR "other"
    let mutable signaled = 0u              // EICR bits already sent as messages
    let mutable lastAsserted = false
    let vecLast = Array.create 32 Int64.MinValue
    let vecDeferred = Array.zeroCreate<bool> 32
    let mutable irqCount = 0L

    // 64-bit statistics (clear on read of the high dword)
    let mutable gorc = 0UL
    let mutable gotc = 0UL
    let mutable tor = 0UL
    let mutable tot = 0UL
    let mutable hgorc = 0UL
    let mutable hgotc = 0UL

    // TX/RX
    let txCtx = Array.init igcMaxQueues (fun _ -> Array.init 8 (fun _ -> TxCtx()))
    let mutable txBusyUntil = 0L
    let mutable rxWaiting = false
    let mutable inRx = false
    let mutable framesSent = 0L
    let mutable framesRecv = 0L
    // offload accounting (Summary; the Linux/OS harnesses prove the paths ran)
    let mutable tsoPkts = 0L          // TSE super-frames
    let mutable tsoSegs = 0L          // frames cut from them
    let mutable txCsumPkts = 0L       // frames with IXSM/TXSM insertion
    let mutable rxCsumPkts = 0L       // frames with RXCSUM status (IPCS/TCPCS/UDPCS)
    let mutable rxHashPkts = 0L       // frames delivered with an RSS hash type
    let rxQueuePkts = Array.zeroCreate<int64> igcMaxQueues
    let mutable framesLooped = 0L
    let mutable framesDropped = 0L

    // time sync
    let mutable sysBase = 0L                // SYSTIM0 ns at sysAt
    let mutable sysAt = 0L
    let mutable sysAdjPpb = 0.0
    let mutable sysFrozen = false
    let mutable systimlPending = 0u
    let mutable systimhLatch = 0u
    let mutable sys1Latch = 0u
    let mutable sys1At = 0L
    let mutable txstmpLocked = 0           // bitmask of TXSTMP slots holding a value

    let writeMasks =
        dict [
            regFcah, 0x0000FFFFu; regFct, 0x0000FFFFu; regFcrth, 0x0003FFF0u; regFcrtl, 0x8000FFF0u
            regFcttv, 0x0000FFFFu; regTipg, 0x3FFFFFFFu; regRctl, 0x07FFFFFEu; regVet, 0xFFFFFFFFu
            regEeeSu, 0x00FFFFFFu; regLtrminv, 0x0000FFFFu; regLtrmaxv, 0x0000FFFFu ]

    // ---------------------------------------------------------------- PHY
    let mutable phyRef : Gpy211 = Unchecked.defaultof<_>
    let mutable updateMacLinkRef : unit -> unit = ignore

    let phy = Gpy211(clock, opts, log, (fun () -> updateMacLinkRef ()))
    do phyRef <- phy

    // ---------------------------------------------------------------- time sync helpers
    let systimNow () =
        if sysFrozen then sysBase
        else
            let dt = float (now () - sysAt)
            sysBase + int64 (dt * (1.0 + sysAdjPpb * 1e-9))
    let systimSet (t: int64) =
        sysBase <- t
        sysAt <- now ()

    // ---------------------------------------------------------------- interrupts
    let timerIrq = DeviceTimer(clock, fun () -> ())   // replaced below
    let mutable irqTimer : DeviceTimer = timerIrq

    let eitrInterval (v: int) =
        if v < 5 then int64 ((rd (regEitr v) &&& u eitrIntervalMask) >>> 2) * 1000L else 0L

    let msixMode () = rd regGpie &&& u gpieMsixMode <> 0u

    /// Can vector v fire now (EITR)?  If not, remember it and arm the timer.
    let throttleOk (v: int) =
        let iv = eitrInterval v
        let t = now ()
        if iv = 0L || vecLast.[v] = Int64.MinValue || t >= vecLast.[v] + iv then true
        else
            vecDeferred.[v] <- true
            irqTimer.ArmNoLaterThan(vecLast.[v] + iv)
            false

    let send (v: int) =
        vecLast.[v] <- now ()
        vecDeferred.[v] <- false
        irqCount <- irqCount + 1L
        wr regIac (rd regIac + 1u)
        host.RaiseVector v

    let rec updateIrq () =
        let ims = rd regIms
        let icr = rd regIcr
        if msixMode () then
            // "other" causes -> EICR bit of IVAR_MISC
            let act = icr &&& ims
            let fresh = act &&& ~~~icrSeen
            icrSeen <- act
            let misc = rd regIvarMisc
            if fresh <> 0u && (misc >>> 8) &&& u ivarValid <> 0u then
                wr regEicr (rd regEicr ||| bit (int ((misc >>> 8) &&& 0x1Fu)))
            let pend = rd regEicr &&& rd regEims &&& ~~~signaled
            if pend <> 0u then
                let mode = host.IrqMode()
                for v in 0 .. 31 do
                    if pend &&& bit v <> 0u && throttleOk v then
                        signaled <- signaled ||| bit v
                        if rd regEiac &&& bit v <> 0u then
                            wr regEicr (rd regEicr &&& ~~~(bit v))
                            signaled <- signaled &&& ~~~(bit v)
                        if rd regGpie &&& u gpieEiame <> 0u && rd regEiam &&& bit v <> 0u then
                            wr regEims (rd regEims &&& ~~~(bit v))
                        if mode = 2 then send v
                        elif mode = 1 then send 0
                        else lint "irq-mode" "GPIE.MSIX_MODE set but the function has no MSI-X enabled"
        else
            let asserted = (icr &&& ims) <> 0u
            match host.IrqMode() with
            | 0 ->
                if asserted <> lastAsserted then
                    if asserted then
                        irqCount <- irqCount + 1L
                        wr regIac (rd regIac + 1u)
                    host.SetIntx asserted
                lastAsserted <- asserted
            | _ ->
                if asserted && not lastAsserted then
                    if throttleOk 0 then
                        send 0
                        lastAsserted <- true
                elif not asserted then lastAsserted <- false

    let onIrqTimer () =
        let t = now ()
        for v in 0 .. 31 do
            if vecDeferred.[v] && t >= vecLast.[v] + eitrInterval v then
                vecDeferred.[v] <- false
                if not (msixMode ()) && v = 0 then
                    if (rd regIcr &&& rd regIms) <> 0u && host.IrqMode() <> 0 && not lastAsserted then
                        send 0
                        lastAsserted <- true
        updateIrq ()
        for v in 0 .. 31 do
            if vecDeferred.[v] then irqTimer.ArmNoLaterThan(vecLast.[v] + eitrInterval v)
    do irqTimer <- DeviceTimer(clock, onIrqTimer)

    let raiseIcr (bits: uint32) =
        wr regIcr (rd regIcr ||| bits)
        updateIrq ()

    /// Queue interrupt cause (RX or TX) for queue q.
    let queueCause (isTx: bool) (q: int) =
        if msixMode () then
            let ivar = rd (regIvar0 + 4 * (q >>> 1))
            let sh = ((q &&& 1) <<< 4) + (if isTx then 8 else 0)
            let e = (ivar >>> sh) &&& 0xFFu
            if e &&& u ivarValid <> 0u then
                wr regEicr (rd regEicr ||| bit (int (e &&& 0x1Fu)))
                updateIrq ()
        else raiseIcr (u (if isTx then icrTxdw else icrRxt0))

    let tsCause (bits: uint32) =
        wr regTsicr (rd regTsicr ||| bits)
        if rd regTsim &&& bits <> 0u then raiseIcr (u icrTs)

    // ---------------------------------------------------------------- link
    let updateMacLink () =
        let up = phy.Link && (rd regCtrl &&& u ctrlSlu <> 0u || phy.Loopback)
        if up <> macLink then
            macLink <- up
            if opts.Verbose then log ($"""mac: link {(if up then "up" else "down")}""")
            raiseIcr (u icrLsc)
    do updateMacLinkRef <- updateMacLink

    let statusValue () =
        let mutable v = u statusLanInitDone ||| u statusPfRstDone
        if macLink then
            v <- v ||| u statusLu
            if phy.FullDuplex then v <- v ||| u statusFd
            match phy.Speed with
            | 2500 -> v <- v ||| u statusSpeed1000 ||| u statusSpeed2500
            | 1000 -> v <- v ||| u statusSpeed1000
            | 100 -> v <- v ||| u statusSpeed100
            | _ -> ()
        if not gioMasterOff then v <- v ||| u statusGioMasterEnable
        v

    // ---------------------------------------------------------------- statistics
    let inc (r: int) = wr r (rd r + 1u)
    let addSat (r: int) (n: uint32) = wr r (rd r + n)

    let countTx (f: byte[]) (len: int) =
        let wireLen = max len 60 + 4
        inc regGptc
        inc regTpt
        inc regHgptc
        gotc <- gotc + uint64 wireLen
        tot <- tot + uint64 wireLen
        hgotc <- hgotc + uint64 wireLen
        let r =
            if wireLen <= 64 then regPtc64 elif wireLen <= 127 then regPtc127 elif wireLen <= 255 then regPtc255
            elif wireLen <= 511 then regPtc511 elif wireLen <= 1023 then regPtc1023 else regPtc1522
        if wireLen <= 1522 then inc r
        if len >= 6 && f.[0] &&& 1uy <> 0uy then
            if Array.forall (fun i -> f.[i] = 0xFFuy) [| 0 .. 5 |] then inc regBptc else inc regMptc

    let countRxAll (len: int) =
        inc regTpr
        tor <- tor + uint64 (len + 4)

    let countRxGood (f: byte[]) (len: int) =
        let wireLen = len + 4
        inc regGprc
        inc regRpthc
        gorc <- gorc + uint64 wireLen
        hgorc <- hgorc + uint64 wireLen
        let r =
            if wireLen <= 64 then regPrc64 elif wireLen <= 127 then regPrc127 elif wireLen <= 255 then regPrc255
            elif wireLen <= 511 then regPrc511 elif wireLen <= 1023 then regPrc1023 else regPrc1522
        if wireLen <= 1522 then inc r
        if f.[0] &&& 1uy <> 0uy then
            if Array.forall (fun i -> f.[i] = 0xFFuy) [| 0 .. 5 |] then inc regBprc else inc regMprc

    // ---------------------------------------------------------------- RX path
    let ringCount (lenReg: int) = int (rd lenReg) / 16

    let macMatch (f: byte[]) =
        let rctl = rd regRctl
        let isMc = f.[0] &&& 1uy <> 0uy
        let isBc = isMc && Array.forall (fun i -> f.[i] = 0xFFuy) [| 0 .. 5 |]
        if isBc then rctl &&& u rctlBam <> 0u || rctl &&& u rctlMpe <> 0u, -1
        else
            // exact filters (RAL/RAH, destination address select)
            let mutable hit = -1
            for n in 0 .. igcRarEntries - 1 do
                let rah = rd (regRah n)
                if hit < 0 && rah &&& bit rahAvBit <> 0u && (rah &&& u rahAsselMask) = 0u then
                    let ral = rd (regRal n)
                    if f.[0] = byte ral && f.[1] = byte (ral >>> 8) && f.[2] = byte (ral >>> 16) && f.[3] = byte (ral >>> 24)
                       && f.[4] = byte rah && f.[5] = byte (rah >>> 8) then hit <- n
            if hit >= 0 then true, hit
            elif isMc then
                if rctl &&& u rctlMpe <> 0u then true, -1
                else
                    // MTA hash: filter type RCTL.MO selects the 12 address bits.
                    let mo = int ((rctl >>> rctlMoShift) &&& 3u)
                    let sh = match mo with 0 -> 4 | 1 -> 3 | 2 -> 2 | _ -> 0
                    let h = ((int f.[4] >>> sh) ||| (int f.[5] <<< (8 - sh))) &&& 0xFFF
                    (rd (regMta + 4 * (h >>> 5)) &&& bit (h &&& 31)) <> 0u, -1
            else rctl &&& u rctlUpe <> 0u, -1

    let rssKey () =
        let k = Array.zeroCreate<byte> 40
        for i in 0 .. 9 do
            let v = rd (regRssrk i)
            for j in 0 .. 3 do k.[4 * i + j] <- byte (v >>> (8 * j))
        k

    /// (hash, rssType) per MRQC field selection.
    let rssHash (f: byte[]) (p: Parsed) =
        let mrqc = rd regMrqc
        let has (m: int) = mrqc &&& u m <> 0u
        let key () = rssKey ()
        match p.L3 with
        | L3.Ipv4 ->
            let ips = Array.sub f (p.L3Off + 12) 8
            if p.L4Proto = 6 && has mrqcFieldIpv4Tcp then
                toeplitz (key ()) (Array.append ips (Array.sub f p.L4Off 4)), rssTypeTcpIpv4
            elif p.L4Proto = 17 && has mrqcFieldIpv4Udp then
                toeplitz (key ()) (Array.append ips (Array.sub f p.L4Off 4)), rssTypeUdpIpv4
            elif has mrqcFieldIpv4 then toeplitz (key ()) ips, rssTypeIpv4
            else 0u, rssTypeNone
        | L3.Ipv6 ->
            let ips = Array.sub f (p.L3Off + 8) 32
            if p.L4Proto = 6 && (has mrqcFieldIpv6Tcp || (p.Ipv6Ext && has mrqcFieldIpv6TcpEx)) then
                toeplitz (key ()) (Array.append ips (Array.sub f p.L4Off 4)), rssTypeTcpIpv6
            elif p.L4Proto = 17 && has mrqcFieldIpv6Udp then
                toeplitz (key ()) (Array.append ips (Array.sub f p.L4Off 4)), rssTypeUdpIpv6
            elif has mrqcFieldIpv6 then toeplitz (key ()) ips, rssTypeIpv6
            else 0u, rssTypeNone
        | _ -> 0u, rssTypeNone

    let selectQueue (f: byte[]) (p: Parsed) (rarHit: int) (hash: uint32) (rssType: int) =
        // 1. EtherType filters with queue assignment
        let mutable q = -1
        for n in 0 .. 7 do
            let e = rd (regEtqf n)
            if q < 0 && e &&& u etqfFilterEnable <> 0u && int (e &&& 0xFFFFu) = p.EtherType
               && e &&& bit etqfQueueEnableBit <> 0u then
                q <- int ((e &&& u etqfQueueMask) >>> etqfQueueShift)
        // 2. MAC address filter queue select
        if q < 0 && rarHit >= 0 then
            let rah = rd (regRah rarHit)
            if rah &&& u rahQselEnable <> 0u then q <- int ((rah &&& u rahQselMask) >>> rahQselShift)
        // 3. RSS / default queue
        if q < 0 then
            let mrqc = rd regMrqc
            if (mrqc &&& u mrqcRssMask) = u mrqcEnableRss && rssType <> rssTypeNone then
                let idx = int (hash &&& 0x7Fu)
                q <- int ((rd (regReta (idx >>> 2)) >>> (8 * (idx &&& 3))) &&& 0x3u)
            else q <- int ((mrqc >>> mrqcDefQShift) &&& 0x7u) &&& 3
        q &&& 3

    let rxTsHeader () =
        // 16-byte timestamp header: timer0 then timer1, each {u32 ns, u32 sec}
        // (igc_ptp_rx_pktstamp reads le32 ns at +8 / sec at +12 for timer 0 when
        //  SRRCTL.TIMER0SEL = 0 ... both fields are written identically here).
        let b = Array.zeroCreate<byte> igcTsHdrLen
        let t = systimNow ()
        let ns = uint32 (t % 1_000_000_000L)
        let s = uint32 (t / 1_000_000_000L)
        put32le b 0 0u
        put32le b 4 0u
        put32le b 8 ns
        put32le b 12 s
        b

    /// Deliver one frame into the RX queues.  Returns len if consumed
    /// (including filtered/dropped), 0 if there is no descriptor room
    /// (the frame stays with the caller).
    let receiveCore (frame: byte[]) (len0: int) (internalLoop: bool) : int =
        let rctl = rd regRctl
        if rctl &&& u rctlEn = 0u then len0
        elif not internalLoop && ((rctl &&& u rctlLbmMask) <> 0u || phy.Loopback) then len0
        elif not internalLoop && not macLink then len0
        else
            // wire minimum: 60 bytes + FCS
            let len = max len0 60
            let f = if len0 >= 60 then frame else Array.append (Array.sub frame 0 len0) (Array.zeroCreate (60 - len0))
            countRxAll len
            let maxLen =
                if rctl &&& u rctlLpe <> 0u then (let r = int (rd regRlpml &&& 0x3FFFu) in if r = 0 then 9728 else r)
                else 1518
            let tagged = len >= 18 && be16 f 12 = int (rd regVet &&& 0xFFFFu)
            if len + 4 > maxLen + (if tagged then 4 else 0) then
                inc regRoc
                len0
            else
                let ok, rarHit = macMatch f
                if not ok then len0
                else
                    // VLAN strip
                    let strip = tagged && rd regCtrl &&& u ctrlVme <> 0u
                    let vlanTci = if tagged then be16 f 14 else 0
                    let data, dlen =
                        if strip then Array.append (Array.sub f 0 12) (Array.sub f 16 (len - 16)), len - 4
                        else f, len
                    let p = parse data dlen
                    let hash, rssType = rssHash data p
                    let q = selectQueue data p rarHit hash rssType
                    let rxdctl = rd (regRxdctl q)
                    let count = ringCount (regRdlen q)
                    if rxdctl &&& u rxdctlEnable = 0u || count = 0 then
                        inc (regRqdpc q)
                        inc regMpc
                        len0
                    else
                        let srr = rd (regSrrctl q)
                        let bufSize = let b = int (srr &&& u srrctlBsizepktMask) * 1024 in if b = 0 then 2048 else b
                        let withTs = srr &&& u srrctlTimestamp <> 0u && rd regTsyncrxctl &&& u tsyncrxctlEnabled <> 0u
                                     && rd regRxpbs &&& bit 31 <> 0u
                        // FCS kept unless RCTL.SECRC
                        let payload =
                            let body = if rctl &&& u rctlSecrc <> 0u then Array.sub data 0 dlen
                                       else (let c = crc32 data 0 dlen in Array.append (Array.sub data 0 dlen) (BitConverter.GetBytes c))
                            if withTs then Array.append (rxTsHeader ()) body else body
                        let needed = (payload.Length + bufSize - 1) / bufSize
                        let head = int (rd (regRdh q))
                        let tail = int (rd (regRdt q))
                        let avail = (tail - head + count) % count
                        if avail < needed then
                            inc regRnbc
                            if internalLoop then
                                inc regMpc
                                inc (regRqdpc q)
                                len0
                            else
                                rxWaiting <- true
                                0
                        else
                            // checksum status
                            let rxcsum = rd regRxcsum
                            let mutable status = u rxdStatDd
                            let mutable ptype = 0
                            match p.L3 with
                            | L3.Ipv4 ->
                                ptype <- ptype ||| 0x1
                                if rxcsum &&& u rxcsumIpofl <> 0u then
                                    status <- status ||| u rxdStatIpcs
                                    if inetChecksum data p.L3Off p.L3HdrLen <> 0 then status <- status ||| u rxdErrIpe
                            | L3.Ipv6 -> ptype <- ptype ||| (if p.Ipv6Ext then 0x8 else 0x4)
                            | _ -> ()
                            if p.L4Proto = 6 then ptype <- ptype ||| 0x10
                            elif p.L4Proto = 17 then ptype <- ptype ||| 0x20
                            elif p.L4Proto = 132 then ptype <- ptype ||| 0x40
                            if rxcsum &&& u rxcsumTuofl <> 0u then
                                match verifyL4 data p with
                                | Some good ->
                                    status <- status ||| (if p.L4Proto = 6 then u rxdStatTcpcs else u rxdStatUdpcs)
                                    if not good then status <- status ||| u rxdErrL4e
                                | None -> ()
                            if strip then status <- status ||| u rxdStatVp
                            if internalLoop then status <- status ||| u rxdStatLb
                            let lowerHi =
                                if rxcsum &&& u rxcsumPcsd <> 0u then hash
                                else (if p.L3 = L3.Ipv4 then uint32 (be16 data (p.L3Off + 4)) else 0u)
                            let lowerLo = uint32 rssType ||| (uint32 ptype <<< 4)
                            let ring = (uint64 (rd (regRdbah q)) <<< 32) ||| uint64 (rd (regRdbal q))
                            let desc = Array.zeroCreate<byte> 16
                            let mutable h = head
                            let mutable off = 0
                            let mutable ok = true
                            let mutable i = 0
                            while ok && i < needed do
                                let da = ring + uint64 (16 * h)
                                if not (host.DmaRead(da, desc, 0, 16)) then ok <- false
                                else
                                    let buf = le64 desc 0
                                    let n = min bufSize (payload.Length - off)
                                    if not (host.DmaWrite(buf, payload, off, n)) then ok <- false
                                    else
                                        let last = i = needed - 1
                                        let wb = Array.zeroCreate<byte> 16
                                        let mutable st = if last then status ||| u rxdStatEop else u rxdStatDd
                                        if i = 0 && withTs then st <- st ||| u rxdStatTsip
                                        put32le wb 0 (if last then lowerLo else 0u)
                                        put32le wb 4 (if last then lowerHi else 0u)
                                        put32le wb 8 st
                                        put16le wb 12 (uint16 n)
                                        put16le wb 14 (if last && strip then uint16 vlanTci else 0us)
                                        if not (host.DmaWrite(da, wb, 0, 16)) then ok <- false
                                        off <- off + n
                                        h <- (h + 1) % count
                                        i <- i + 1
                            if not ok then
                                lint "rx-dma" ($"""queue {q}: RX DMA failed (bus mastering off or bad address)""")
                                len0
                            else
                                wr (regRdh q) (u h)
                                countRxGood f len
                                framesRecv <- framesRecv + 1L
                                rxQueuePkts.[q] <- rxQueuePkts.[q] + 1L
                                if status &&& (u rxdStatIpcs ||| u rxdStatTcpcs ||| u rxdStatUdpcs) <> 0u then
                                    rxCsumPkts <- rxCsumPkts + 1L
                                if rssType <> rssTypeNone && (rd regMrqc &&& u mrqcRssMask) = u mrqcEnableRss then
                                    rxHashPkts <- rxHashPkts + 1L
                                queueCause false q
                                len0

    // ---------------------------------------------------------------- TX path
    let txDue = HashSet<int>()

    /// Insert an 802.1Q tag after the MAC addresses.
    let insertVlan (f: byte[]) (tci: int) =
        let o = Array.zeroCreate<byte> (f.Length + 4)
        Array.blit f 0 o 0 12
        o.[12] <- byte ((rd regVet) >>> 8)
        o.[13] <- byte (rd regVet)
        o.[14] <- byte (tci >>> 8)
        o.[15] <- byte tci
        Array.blit f 12 o 16 (f.Length - 12)
        o

    /// L4 checksum: sum from csumStart to end, stored at csumStart+off.
    let l4Checksum (f: byte[]) (start: int) (l4t: int) (extra: uint64) =
        if l4t = txCtxTucmdL4tSctp then
            if start + 12 <= f.Length then
                put32le f (start + 8) 0u
                put32le f (start + 8) (crc32c f start (f.Length - start))
        else
            let off = if l4t = txCtxTucmdL4tTcp then 16 else 6
            if start + off + 2 <= f.Length then
                let s = sum16 f start (f.Length - start) + extra
                let mutable c = (~~~(fold s)) &&& 0xFFFF
                if c = 0 && l4t = txCtxTucmdL4tUdp then c <- 0xFFFF
                put16be f (start + off) c

    let ipv4HdrChecksum (f: byte[]) (l3: int) (iplen: int) =
        if l3 + 20 <= f.Length then
            put16be f (l3 + 10) 0
            put16be f (l3 + 10) (inetChecksum f l3 iplen)

    /// Wire delivery of one finished frame (no FCS).
    let outFrames = List<byte[]>()
    let emit (f: byte[]) =
        let f = if f.Length < 60 && rd regTctl &&& u tctlPsp <> 0u then Array.append f (Array.zeroCreate (60 - f.Length)) else f
        countTx f f.Length
        outFrames.Add f

    let wireNs (len: int) =
        let sp = match phy.Speed with 0 -> 2500 | s -> s
        // preamble+SFD (8) + frame + FCS (4) + IPG (12)
        int64 (max len 60 + 24) * 8000L / int64 sp

    /// Build the outgoing frame(s) of one packet.
    let buildPacket (q: int) (data: byte[]) (cmd: uint32) (olinfo: uint32) =
        let idx = int ((olinfo >>> txdIdxShift) &&& 7u)
        let ctx = txCtx.[q].[idx]
        let vml = ctx.VlanMacIp
        let iplen = int (vml &&& u txCtxIplenMask)
        let maclen = int ((vml >>> txCtxMaclenShift) &&& u txCtxMaclenMask)
        let tci = int (vml >>> txCtxVlanShift)
        let tucmd = ctx.TypeTucmd
        let l4t = int (tucmd &&& u txCtxTucmdL4tMask)
        let vle = cmd &&& u txdCmdVle <> 0u
        let tse = cmd &&& bit txdCmdTseBit <> 0u
        let ixsm = olinfo &&& u txdPoptsIxsm <> 0u
        let txsm = olinfo &&& u txdPoptsTxsm <> 0u
        let finish (f: byte[]) = emit (if vle then insertVlan f tci else f)
        if cmd &&& u txdCmdIfcs = 0u then lint "tx-ifcs" "data descriptor without IFCS (no FCS would be sent)"
        if tse then
            let mss = int (ctx.MssL4lenIdx >>> txCtxMssShift)
            let l4len = int ((ctx.MssL4lenIdx >>> txCtxL4lenShift) &&& 0xFFu)
            let hdr = maclen + iplen + l4len
            let paylen = int (olinfo >>> txdPaylenShift)
            inc regTsctc
            if mss <= 0 || hdr > data.Length || maclen = 0 || iplen = 0 || l4len = 0 then
                lint "tso-ctx" ($"""TSO with bad context mss={mss} maclen={maclen} iplen={iplen} l4len={l4len} len={data.Length}""")
            else
                if paylen <> data.Length - hdr then
                    lint "tso-paylen" ($"""PAYLEN {paylen} but packet carries {(data.Length - hdr)} bytes after a {hdr}-byte header""")
                let isV4 = tucmd &&& u txCtxTucmdIpv4 <> 0u
                let l3 = maclen
                let l4 = maclen + iplen
                let total = data.Length - hdr
                let nseg = max 1 ((total + mss - 1) / mss)
                tsoPkts <- tsoPkts + 1L
                tsoSegs <- tsoSegs + int64 nseg
                let seq0 = be32 data (l4 + 4)
                let ipid0 = if isV4 then be16 data (l3 + 4) else 0
                let flags0 = int data.[l4 + 13]
                let seed = be16 data (l4 + (if l4t = txCtxTucmdL4tTcp then 16 else 6))
                for s in 0 .. nseg - 1 do
                    let segLen = min mss (total - s * mss)
                    let f = Array.zeroCreate<byte> (hdr + segLen)
                    Array.blit data 0 f 0 hdr
                    Array.blit data (hdr + s * mss) f hdr segLen
                    if isV4 then
                        put16be f (l3 + 2) (iplen + l4len + segLen)
                        put16be f (l3 + 4) ((ipid0 + s) &&& 0xFFFF)
                        if ixsm then ipv4HdrChecksum f l3 iplen
                    else
                        put16be f (l3 + 4) (iplen - 40 + l4len + segLen)
                    if l4t = txCtxTucmdL4tTcp then
                        put32be f (l4 + 4) (seq0 + uint32 (s * mss))
                        let mutable fl = flags0
                        if s < nseg - 1 then fl <- fl &&& ~~~0x09     // FIN, PSH only on the last segment
                        if s > 0 then fl <- fl &&& ~~~0x80            // CWR only on the first
                        f.[l4 + 13] <- byte fl
                        put16be f (l4 + 16) seed
                    else
                        put16be f (l4 + 4) (l4len + segLen)           // UDP length (USO)
                        put16be f (l4 + 6) seed
                    // pseudo-header seed in the checksum field lacks the length: add it
                    l4Checksum f l4 l4t (uint64 (l4len + segLen))
                    finish f
        else
            let f = Array.copy data
            if ixsm || txsm then txCsumPkts <- txCsumPkts + 1L
            if ixsm && maclen > 0 then ipv4HdrChecksum f maclen iplen
            if txsm then
                if maclen = 0 && iplen = 0 then lint "tx-csum-ctx" "TXSM with an empty context"
                else l4Checksum f (maclen + iplen) l4t 0UL
            finish f

    let txTimestamp (cmd: uint32) =
        if cmd &&& u txdMacTstamp <> 0u && rd regTsynctxctl &&& u tsynctxctlEnabled <> 0u then
            let slot = int ((cmd &&& u txdTstampRegMask) >>> 16)
            if txstmpLocked &&& (1 <<< slot) = 0 then
                let t = systimNow ()
                let lo, hi =
                    match slot with
                    | 0 -> regTxstmpl0, regTxstmph0
                    | 1 -> 0x0B698, 0x0B69C
                    | 2 -> 0x0B6B8, 0x0B6BC
                    | _ -> 0x0B6D8, 0x0B6DC
                wr lo (uint32 (t % 1_000_000_000L))
                wr hi (uint32 (t / 1_000_000_000L))
                txstmpLocked <- txstmpLocked ||| (1 <<< slot)
                wr regTsynctxctl (rd regTsynctxctl ||| bit slot)
                tsCause (u tsicrTxts)

    /// Process queue q from TDH.  Returns true if more work remains.
    let serviceQueue (q: int) (deadline: int64) : bool =
        let count = ringCount (regTdlen q)
        let ring = (uint64 (rd (regTdbah q)) <<< 32) ||| uint64 (rd (regTdbal q))
        let desc = Array.zeroCreate<byte> 16
        let mutable more = true
        let mutable stop = false
        while not stop do
            let head = int (rd (regTdh q))
            let tail = int (rd (regTdt q))
            if head = tail || count = 0 then
                more <- false
                stop <- true
            elif txBusyUntil > deadline then stop <- true
            else
                // Fetch descriptors up to an EOP without consuming them yet.
                let parts = List<byte[]>()
                let rsDescs = List<int>()
                let mutable h = head
                let mutable eop = false
                let mutable cmd0 = 0u
                let mutable oli0 = 0u
                let mutable firstData = true
                let mutable bad = false
                while not eop && not bad && h <> tail do
                    let da = ring + uint64 (16 * h)
                    if not (host.DmaRead(da, desc, 0, 16)) then
                        lint "tx-dma" ($"""queue {q}: descriptor fetch at 0x{da:x} failed""")
                        bad <- true
                    else
                        let cmd = le32 desc 8
                        let dtyp = cmd &&& u txdDtypMask
                        if cmd &&& u txdCmdDext = 0u then
                            lint "tx-legacy" ($"""queue {q} desc {h}: legacy descriptor (DEXT=0) not used by igc""")
                        if dtyp = u txdDtypCtxt then
                            let mli = le32 desc 12
                            let c = txCtx.[q].[int ((mli >>> 4) &&& 7u)]
                            c.VlanMacIp <- le32 desc 0
                            c.TypeTucmd <- cmd
                            c.MssL4lenIdx <- mli
                            if cmd &&& u txdCmdRs <> 0u then rsDescs.Add h
                        else
                            if dtyp <> u txdDtypData then lint "tx-dtyp" ($"""queue {q} desc {h}: DTYP 0x{(dtyp >>> 20):x}""")
                            let addr = le64 desc 0
                            let n = int (cmd &&& u txdDtalenMask)
                            let b = Array.zeroCreate<byte> n
                            if n > 0 && not (host.DmaRead(addr, b, 0, n)) then
                                lint "tx-dma" ($"""queue {q}: buffer read at 0x{addr:x} len {n} failed""")
                                bad <- true
                            parts.Add b
                            if firstData then
                                cmd0 <- cmd
                                oli0 <- le32 desc 12
                                firstData <- false
                            if cmd &&& u txdCmdRs <> 0u then rsDescs.Add h
                            if cmd &&& u txdCmdEop <> 0u then
                                eop <- true
                                // TSE/VLE/TSTAMP come from the first descriptor; EOP's RS etc. from its own
                                cmd0 <- (cmd0 &&& ~~~(u txdCmdEop ||| u txdCmdRs)) ||| (cmd &&& (u txdCmdEop ||| u txdCmdRs))
                        h <- (h + 1) % count
                if bad then
                    more <- false
                    stop <- true
                elif not eop then
                    // context descriptors alone can be consumed; partial packets wait for more
                    if parts.Count = 0 && h = tail then
                        wr (regTdh q) (u h)
                        for d in rsDescs do host.DmaWrite(ring + uint64 (16 * d) + 12UL, BitConverter.GetBytes(u txdStatDd), 0, 4) |> ignore
                        if rsDescs.Count > 0 then queueCause true q
                    more <- false
                    stop <- true
                else
                    let data = Array.concat parts
                    let before = outFrames.Count
                    buildPacket q data cmd0 oli0
                    txTimestamp cmd0
                    let mutable wire = 0L
                    for i in before .. outFrames.Count - 1 do wire <- wire + wireNs outFrames.[i].Length
                    txBusyUntil <- (max txBusyUntil (now ())) + wire
                    // write back DD on RS descriptors, then advance TDH
                    for d in rsDescs do
                        host.DmaWrite(ring + uint64 (16 * d) + 12UL, BitConverter.GetBytes(u txdStatDd), 0, 4) |> ignore
                    wr (regTdh q) (u h)
                    if rsDescs.Count > 0 then queueCause true q
        more

    let txTimer = DeviceTimer(clock, fun () -> ())
    let mutable txTimerRef = txTimer

    let txEnabled (q: int) =
        rd regTctl &&& u tctlEn <> 0u && rd (regTxdctl q) &&& u txdctlEnable <> 0u

    let flushOut () =
        // Frames leave after all register state is consistent: Send may re-enter Receive.
        if outFrames.Count > 0 then
            let frames = outFrames.ToArray()
            outFrames.Clear()
            let loopMac = rd regRctl &&& u rctlLbmMask <> 0u
            for f in frames do
                framesSent <- framesSent + 1L
                if loopMac || phy.Loopback then
                    framesLooped <- framesLooped + 1L
                    receiveCore f f.Length true |> ignore
                elif not (host.Send(f, f.Length)) then
                    framesDropped <- framesDropped + 1L

    let rec txService () =
        let t = now ()
        let deadline = t + 100_000L
        let loop = rd regRctl &&& u rctlLbmMask <> 0u || phy.Loopback
        let mutable again = false
        if macLink || loop then
            for q in 0 .. igcMaxQueues - 1 do
                if txEnabled q then
                    if serviceQueue q deadline then again <- true
        flushOut ()
        if again then txTimerRef.ArmNoLaterThan(max (t + 1000L) (txBusyUntil - 100_000L))
    do txTimerRef <- DeviceTimer(clock, txService)

    let kickTx () =
        // descriptor fetch latency ~1 us after the tail write
        txTimerRef.ArmNoLaterThan(now () + 1000L)

    let rxReadyTimer = DeviceTimer(clock, fun () -> host.RxReady())

    // ---------------------------------------------------------------- reset
    let ptmTimer = DeviceTimer(clock, fun () -> ())
    let mutable ptmTimerRef = ptmTimer

    let loadFromNvm () =
        let m = nvm.MacFromShadow()
        wr (regRal 0) (uint32 m.[0] ||| (uint32 m.[1] <<< 8) ||| (uint32 m.[2] <<< 16) ||| (uint32 m.[3] <<< 24))
        wr (regRah 0) (uint32 m.[4] ||| (uint32 m.[5] <<< 8) ||| bit rahAvBit)

    let macDefaults () =
        Array.Clear regs
        wr regCtrl (u ctrlFd ||| 0x00100000u)
        wr regCtrlExt 0u
        wr regTctl (u tctlPsp ||| (15u <<< 4) ||| (0x3Fu <<< 12))
        wr regTipg 0x00600008u
        wr regRxcsum (u rxcsumIpofl ||| u rxcsumTuofl)
        wr regVet 0x8100u
        wr regRxpbs 0x000000A2u
        wr regTxpbs 0x04000014u
        wr regLedctl 0x07068302u
        wr regPhpm (u phpmRstComp)
        wr regTiminca 0u
        wr regRlpml 0x2600u
        wr regIpcnfg (u ipcnfgEee100M ||| u ipcnfgEee1G ||| u ipcnfgEee2500)
        wr regEeer (u eeerTxLpiEn ||| u eeerRxLpiEn ||| u eeerLpiFc)
        wr regEeeSu 0x00002000u
        wr regDtxmxpktsz 0x98u
        for q in 0 .. igcMaxQueues - 1 do
            wr (regSrrctl q) 0x02000002u                 // adv one buffer, 2 KiB
            wr (regRxdctl q) 0x00040C0Cu
            wr (regTxdctl q) 0u
        wr regFwsm 0u

    let mutable autoRdDone = false
    // NVM auto-read completes on its own: RAL0/RAH0 load without any register access.
    let autoRdTimer = DeviceTimer(clock, fun () ->
        if not autoRdDone then
            autoRdDone <- true
            loadFromNvm ())

    let softwareReset (device: bool) =
        resets <- resets + 1
        txTimerRef.Cancel()
        irqTimer.Cancel()
        rxReadyTimer.Cancel()
        ptmTimerRef.Cancel()
        outFrames.Clear()
        if host.IrqMode() = 0 && lastAsserted then host.SetIntx false
        lastAsserted <- false
        icrSeen <- 0u
        signaled <- 0u
        Array.fill vecLast 0 32 Int64.MinValue
        Array.fill vecDeferred 0 32 false
        gorc <- 0UL; gotc <- 0UL; tor <- 0UL; tot <- 0UL; hgorc <- 0UL; hgotc <- 0UL
        for q in txCtx do for c in q do (c.VlanMacIp <- 0u; c.TypeTucmd <- 0u; c.MssL4lenIdx <- 0u)
        txBusyUntil <- 0L
        txstmpLocked <- 0
        systimSet 0L
        sysAdjPpb <- 0.0
        sysFrozen <- false
        sys1At <- now ()
        gioMasterOff <- false
        macDefaults ()
        autoRdAt <- now () + opts.AutoReadNs
        autoRdDone <- false
        autoRdTimer.ArmAt autoRdAt
        mdicDoneAt <- 0L
        macLink <- false
        if device then wr regIcr (u icrDrsta)
        if rxWaiting then
            rxWaiting <- false
            rxReadyTimer.ArmAt(now ())       // QEMU's queued frames are dropped by the disabled receiver
        updateMacLink ()


    // ---------------------------------------------------------------- register read
    let readReg (r: int) : uint32 =
        let t = now ()
        match r with
        | _ when r = regCtrl -> rd regCtrl &&& ~~~(u ctrlRst ||| bit ctrlDevRstBit)
        | _ when r = regStatus -> statusValue ()
        | _ when r = regEecd ->
            let mutable v = u eecdPres ||| (u Nvm.SizeEx <<< eecdSizeExShift) ||| u eecdAddrBits
            if opts.Flash then v <- v ||| u eecdFlashDetected
            if t >= autoRdAt then
                if not autoRdDone then
                    autoRdDone <- true
                    loadFromNvm ()
                v <- v ||| u eecdAutoRd
            if t >= flashBusyUntil then v <- v ||| u eecdFludone
            v
        | _ when r = regMdic ->
            if mdicDoneAt = 0L then rd regMdic
            elif t >= mdicDoneAt then mdicResult ||| u mdicReady
            else mdicResult &&& ~~~(u mdicReady ||| u mdicError) &&& ~~~(u mdicDataMask)
        | _ when r = regPhpm ->
            let v = rd regPhpm
            if t >= phyRstCompAt then v ||| u phpmRstComp else v &&& ~~~(u phpmRstComp)
        | _ when r = regSwsm ->
            let v = rd regSwsm
            // SMBI is set by hardware when software reads it as 0 (read-to-acquire).
            if v &&& u swsmSmbi = 0u then wr regSwsm (v ||| u swsmSmbi)
            v
        | _ when r = regIcr ->
            let icr = rd regIcr
            let ims = rd regIms
            let asserted = icr &&& ims <> 0u
            let v = if asserted then icr ||| bit icrIntAssertedBit else icr
            if asserted || rd regGpie &&& u gpieNsicr <> 0u then
                wr regIcr 0u
                if asserted then wr regIms (ims &&& ~~~(rd regIam))
                icrSeen <- 0u
            updateIrq ()
            v
        | _ when r = regEicr ->
            let v = rd regEicr
            wr regEicr 0u
            signaled <- 0u
            v
        | _ when r = regIcs || r = regImc || r = regEimc || r = regEics -> 0u
        | _ when r >= statsFirst && r <= statsLast ->
            match r with
            | _ when r = regGorcl -> uint32 gorc
            | _ when r = regGorch -> (let v = uint32 (gorc >>> 32) in gorc <- 0UL; v)
            | _ when r = regGotcl -> uint32 gotc
            | _ when r = regGotch -> (let v = uint32 (gotc >>> 32) in gotc <- 0UL; v)
            | _ when r = regTorl -> uint32 tor
            | _ when r = regTorh -> (let v = uint32 (tor >>> 32) in tor <- 0UL; v)
            | _ when r = regTotl -> uint32 tot
            | _ when r = regToth -> (let v = uint32 (tot >>> 32) in tot <- 0UL; v)
            | _ when r = regHgorcl -> uint32 hgorc
            | _ when r = regHgorch -> (let v = uint32 (hgorc >>> 32) in hgorc <- 0UL; v)
            | _ when r = regHgotcl -> uint32 hgotc
            | _ when r = regHgotch -> (let v = uint32 (hgotc >>> 32) in hgotc <- 0UL; v)
            | _ ->
                let v = rd r
                wr r 0u
                v
        | _ when r >= 0x0C030 && r < 0x0C030 + 0x40 * igcMaxQueues && (r - 0x0C030) % 0x40 = 0 ->
            let v = rd r            // RQDPC: clear on read
            wr r 0u
            v
        | _ when r = regSystiml ->
            let ts = systimNow ()
            systimhLatch <- uint32 (ts / 1_000_000_000L)
            uint32 (ts % 1_000_000_000L)
        | _ when r = regSystimh -> systimhLatch
        | _ when r = regSystimr -> 0u
        | _ when r = regSystiml1 ->
            let ts = now () - sys1At
            sys1Latch <- uint32 (ts / 1_000_000_000L)
            uint32 (ts % 1_000_000_000L)
        | _ when r = regSystimh1 -> sys1Latch
        | _ when r = regTsicr ->
            let v = rd regTsicr
            wr regTsicr 0u
            v
        | _ when r = regTxstmph0 || r = 0x0B69C || r = 0x0B6BC || r = 0x0B6DC ->
            // reading the high dword releases the slot for the next timestamp
            let slot = match r with 0x0B61C -> 0 | 0x0B69C -> 1 | 0x0B6BC -> 2 | _ -> 3
            txstmpLocked <- txstmpLocked &&& ~~~(1 <<< slot)
            wr regTsynctxctl (rd regTsynctxctl &&& ~~~(bit slot))
            rd r
        | _ -> rd r

    // ---------------------------------------------------------------- register write
    let mdicOp (v: uint32) =
        let reg = int ((v &&& u mdicRegMask) >>> mdicRegShift)
        let op = v &&& (u mdicOpRead ||| u mdicOpWrite)
        let res =
            if op = u mdicOpWrite then
                if phy.Write(reg, uint16 (v &&& u mdicDataMask)) then v &&& ~~~(u mdicError)
                else v ||| u mdicError
            elif op = u mdicOpRead then
                match phy.Read reg with
                | Some d -> (v &&& ~~~(u mdicDataMask) &&& ~~~(u mdicError)) ||| uint32 d
                | None -> v ||| u mdicError ||| u mdicDataMask
            else
                lint "mdic-op" ($"""MDIC write 0x{v:x8} without a read/write opcode""")
                v ||| u mdicError
        mdicResult <- res &&& ~~~(u mdicReady)
        mdicDoneAt <- now () + opts.MdioNs

    let writeReg (r: int) (v: uint32) =
        match r with
        | _ when r = regCtrl ->
            let old = rd regCtrl
            if v &&& u ctrlRst <> 0u || v &&& bit ctrlDevRstBit <> 0u then
                if opts.Verbose then log ($"""CTRL reset ({(if v &&& u ctrlRst <> 0u then "RST" else "DEV_RST")})""")
                softwareReset (v &&& bit ctrlDevRstBit <> 0u)
                autoRdDone <- false
            else
                wr regCtrl v
                gioMasterOff <- v &&& u ctrlGioMasterDisable <> 0u
                let phyRst = v &&& bit ctrlPhyRstBit <> 0u
                let wasRst = old &&& bit ctrlPhyRstBit <> 0u
                if phyRst && not wasRst then
                    phy.SetHwReset true
                    phyRstCompAt <- Int64.MaxValue
                elif not phyRst && wasRst then
                    phy.SetHwReset false
                    phyRstCompAt <- now () + opts.PhyResetNs / 10L
                updateMacLink ()
        | _ when r = regStatus -> ()      // read-only
        | _ when r = regEecd ->
            if v &&& u eecdFlupd <> 0u && opts.Flash then
                nvm.CommitShadow()
                flashBusyUntil <- now () + 2_000_000L
                if opts.Verbose then log "NVM: flash update"
        | _ when r = regMdic -> mdicOp v
        | _ when r = regEerd ->
            if v &&& u nvmRwStart <> 0u then
                let a = int (v >>> nvmRwAddrShift) &&& 0x3FFF
                let d = if a < Nvm.Words then uint32 nvm.Shadow.[a] else 0xFFFFu
                wr regEerd ((d <<< nvmRwDataShift) ||| (uint32 a <<< nvmRwAddrShift) ||| u nvmRwDone)
        | _ when r = regSrwr ->
            if v &&& u nvmRwStart <> 0u then
                let a = int (v >>> nvmRwAddrShift) &&& 0x3FFF
                if a < Nvm.Words then nvm.Shadow.[a] <- uint16 (v >>> nvmRwDataShift)
                wr regSrwr ((v &&& ~~~(u nvmRwStart)) ||| u nvmRwDone)
        | _ when r = regSwsm -> wr regSwsm (v &&& 3u)
        | _ when r = regSwFwSync -> wr regSwFwSync (v &&& 0xFFFFu)   // firmware bits (31:16) are hardware-owned
        | _ when r = regPhpm -> wr regPhpm (v &&& ~~~(u phpmRstComp))
        | _ when r = regIcr ->
            wr regIcr (rd regIcr &&& ~~~v)
            icrSeen <- icrSeen &&& rd regIcr
            updateIrq ()
        | _ when r = regIcs -> raiseIcr v
        | _ when r = regIms ->
            wr regIms (rd regIms ||| v)
            updateIrq ()
        | _ when r = regImc ->
            wr regIms (rd regIms &&& ~~~v)
            icrSeen <- icrSeen &&& rd regIms
            updateIrq ()
        | _ when r = regEicr ->
            wr regEicr (rd regEicr &&& ~~~v)
            signaled <- signaled &&& ~~~v
        | _ when r = regEics ->
            wr regEicr (rd regEicr ||| v)
            signaled <- signaled &&& ~~~v
            updateIrq ()
        | _ when r = regEims ->
            wr regEims (rd regEims ||| v)
            signaled <- signaled &&& ~~~v
            updateIrq ()
        | _ when r = regEimc -> wr regEims (rd regEims &&& ~~~v)
        | _ when r = regGpie ->
            wr regGpie v
            updateIrq ()
        | _ when r >= 0x01680 && r < 0x01680 + 4 * igcMsixVectors -> wr r (v &&& ~~~(bit eitrCntIgnrBit))
        | _ when r = regRctl ->
            wr regRctl (v &&& 0x07FFFFFEu)
            if v &&& u rctlEn <> 0u && rxWaiting then rxReadyTimer.ArmAt(now ())
            kickTx ()
        | _ when r = regTctl ->
            wr regTctl v
            if v &&& u tctlEn <> 0u then kickTx ()
        | _ when r >= 0x0C000 && r < 0x0C000 + 0x40 * igcMaxQueues ->
            let q = (r - 0x0C000) / 0x40
            match (r - 0x0C000) % 0x40 with
            | 0x00 -> wr r (v &&& 0xFFFFFF80u)
            | 0x08 ->
                wr r (v &&& 0x000FFF80u)
            | 0x10 -> wr r (v &&& 0xFFFFu)
            | 0x18 ->
                let n = ringCount (regRdlen q)
                if n > 0 && int (v &&& 0xFFFFu) >= n && rd (regRxdctl q) &&& u rxdctlEnable <> 0u then
                    lint "rdt-range" ($"""RDT({q})={v} beyond a {n}-descriptor ring""")
                wr r (v &&& 0xFFFFu)
                if rxWaiting then rxReadyTimer.ArmAt(now ())
            | 0x28 ->
                let en = v &&& u rxdctlEnable <> 0u
                if en && ringCount (regRdlen q) = 0 then lint "rx-enable" ($"""RXDCTL({q}) enabled with RDLEN=0""")
                wr r (v &&& ~~~(u rxdctlSwflush))
                if en && rxWaiting then rxReadyTimer.ArmAt(now ())
            | 0x30 -> ()
            | _ -> wr r v
        | _ when r >= 0x0E000 && r < 0x0E000 + 0x40 * igcMaxQueues ->
            let q = (r - 0x0E000) / 0x40
            match (r - 0x0E000) % 0x40 with
            | 0x00 -> wr r (v &&& 0xFFFFFF80u)
            | 0x08 ->
                wr r (v &&& 0x000FFF80u)
            | 0x10 -> wr r (v &&& 0xFFFFu)
            | 0x18 ->
                let n = ringCount (regTdlen q)
                if n > 0 && int (v &&& 0xFFFFu) >= n && txEnabled q then
                    lint "tdt-range" ($"""TDT({q})={v} beyond a {n}-descriptor ring""")
                wr r (v &&& 0xFFFFu)
                if txEnabled q then kickTx ()
            | 0x28 ->
                let en = v &&& u txdctlEnable <> 0u
                if en && ringCount (regTdlen q) = 0 then lint "tx-enable" ($"""TXDCTL({q}) enabled with TDLEN=0""")
                wr r (v &&& ~~~(u txdctlSwflush))
                if en then kickTx ()
            | _ -> wr r v
        | _ when r >= regRal 0 && r < regRal igcRarEntries ->
            if (r - regRal 0) % 8 = 4 then wr r (v &&& 0x900FFFFFu) else wr r v
        | _ when r = regSystiml -> systimlPending <- v
        | _ when r = regSystimh ->
            systimSet (int64 v * 1_000_000_000L + int64 (systimlPending % 1_000_000_000u))
        | _ when r = regTimadj ->
            let d = int64 (v &&& 0x3FFFFFFFu)
            systimSet (systimNow () + (if v &&& bit timadjSignBit <> 0u then -d else d))
            wr regTimadj (v &&& u timadjAdjustMeth)
        | _ when r = regTiminca ->
            let t = systimNow ()
            let inc = float (v &&& 0x7FFFFFFFu)
            sysAdjPpb <- (if v &&& bit 31 <> 0u then -1.0 else 1.0) * inc * 78125.0 / 1073741824.0 * 1000.0
            systimSet t
            wr regTiminca v
        | _ when r = regTsauxc ->
            let t = systimNow ()
            sysFrozen <- v &&& bit tsauxcDisable0Bit <> 0u
            systimSet t
            wr regTsauxc v
        | _ when r = regTsicr -> wr regTsicr (rd regTsicr &&& ~~~v)
        | _ when r = regTsim ->
            wr regTsim v
            if rd regTsicr &&& v <> 0u then raiseIcr (u icrTs)
        | _ when r = regPtmCtrl ->
            wr regPtmCtrl (v &&& ~~~(bit ptmCtrlTrigBit))
            if v &&& bit ptmCtrlTrigBit <> 0u && v &&& u ptmCtrlEn <> 0u then
                ptmTimerRef.ArmAt(now () + 10_000L)
        | _ when r = regPtmStat -> wr regPtmStat (rd regPtmStat &&& ~~~v)
        | _ when r >= statsFirst && r <= statsLast -> ()     // counters are read-only
        | _ when r = regFwsm -> ()
        | _ ->
            match writeMasks.TryGetValue r with
            | true, m -> wr r (v &&& m)
            | _ -> wr r v

    let mutable ptmCfgEnabled : unit -> bool = fun () -> false
    do ptmTimerRef <- DeviceTimer(clock, fun () ->
        // A PTM requester needs a PTM-capable root; without one (no PTM enable
        // in config space) the hardware reports a root-port timeout.
        if ptmCfgEnabled () then
            let ts = systimNow ()
            wr regPtmT1Tim0L (uint32 (ts % 1_000_000_000L))
            wr regPtmT1Tim0H (uint32 (ts / 1_000_000_000L))
            wr regPtmStat (rd regPtmStat ||| u ptmStatValid)
        else wr regPtmStat (rd regPtmStat ||| u ptmStatRetErr))

    // ---------------------------------------------------------------- PCI
    let mutable powerOnDone = false
    let functionReset () =
        // FLR / D3hot->D0: the function's MAC state returns to power-on defaults
        // (the PHY keeps running, as on the I226 where FLR does not reset the PHY).
        nvm.Reload()
        softwareReset false
        autoRdDone <- false
        phyRstCompAt <- 0L
    let pci =
        PciConfig(mac, (fun () -> log "PCIe FLR"; functionReset ()),
                  (fun oldPs ps -> if oldPs = 3 && ps = 0 then (log "D3hot -> D0 (NoSoftRst=1: state kept)")))

    member _.Mac = mac
    member _.Nvm = nvm
    member _.Phy = phy
    member _.Pci = pci
    member _.MacLink = macLink
    member _.LintCount = lintCount
    member _.Resets = resets
    member _.IrqCount = irqCount
    member _.FramesSent = framesSent
    member _.FramesReceived = framesRecv
    member _.FramesLooped = framesLooped
    member _.FramesDropped = framesDropped
    member _.VendorId = uint16 igcPciVendor
    member _.DeviceId = uint16 opts.DeviceId
    member _.ClassCode = uint32 igcPciClassEthernet
    member _.Revision = byte opts.Revision

    /// Power-on reset: MAC defaults, NVM auto-load, PHY autonegotiation starts.
    member this.PowerOn() =
        nvm.Reload()
        softwareReset false
        autoRdDone <- false
        phyRstCompAt <- 0L
        let cable = if host.HasBackend then host.BackendLinkUp() else opts.Cable
        phy.SetCable cable
        phy.PowerOn()
        ptmCfgEnabled <- fun () -> pci.PtmEnabled
        powerOnDone <- true

    member _.Read32(off: int) : uint32 =
        if off < 0 || off + 4 > igcBar0Size then 0u
        else
            let v = readReg (off &&& ~~~3)
            if opts.TraceRegs then log ($"""rd {off:x5} = {v:x8}""")
            v

    member _.Write32(off: int, v: uint32) =
        if off >= 0 && off + 4 <= igcBar0Size then
            if opts.TraceRegs then log ($"""wr {off:x5} = {v:x8}""")
            writeReg (off &&& ~~~3) v

    /// Byte-granular BAR0 access (aligned dwords go through the register logic).
    member this.BarRead(off: uint64, buf: byte[], len: int) =
        let mutable i = 0
        while i < len do
            let a = int off + i
            let d = a &&& ~~~3
            let v = this.Read32 d
            let n = min (len - i) (4 - (a &&& 3))
            for j in 0 .. n - 1 do buf.[i + j] <- byte (v >>> (8 * ((a &&& 3) + j)))
            i <- i + n

    member this.BarWrite(off: uint64, buf: byte[], len: int) =
        let mutable i = 0
        while i < len do
            let a = int off + i
            let d = a &&& ~~~3
            let n = min (len - i) (4 - (a &&& 3))
            let mutable v = if n = 4 then 0u else rd d
            for j in 0 .. n - 1 do
                let sh = 8 * ((a &&& 3) + j)
                v <- (v &&& ~~~(0xFFu <<< sh)) ||| (uint32 buf.[i + j] <<< sh)
            if n <> 4 then lint "sub-dword" ($"""{n}-byte access at 0x{a:x}""")
            this.Write32(d, v)
            i <- i + n

    /// Frame from the network backend.  len = consumed, 0 = no room (retry after RxReady).
    member _.Receive(frame: byte[], len: int) : int =
        if inRx then len    // never re-entered in practice; drop defensively
        else
            inRx <- true
            try receiveCore frame len false
            finally inRx <- false

    member _.CanReceive = not rxWaiting

    member _.BackendLinkChanged(up: bool) = phy.SetCable up

    /// Function-level / bus reset from the host (QEMU device reset).
    member this.DeviceReset() =
        pci.Reset()
        this.PowerOn()

    member _.Passed = lintCount = 0

    member _.Summary() =
        $"""resets={resets} irqs={irqCount} tx={framesSent} rx={framesRecv} looped={framesLooped} dropped={framesDropped} linkups={phy.LinkUps} nvm_flash_updates={nvm.FlashUpdates} tso={tsoPkts}/{tsoSegs} txcsum={txCsumPkts} rxcsum={rxCsumPkts} rxhash={rxHashPkts} rxq={String.Join(",", rxQueuePkts)} lint={lintCount}"""
