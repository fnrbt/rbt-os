/// MediaTek MT7922 (AMD RZ616), PCI 14c3:0616, as Linux mt7921e sees it:
/// BAR0 register windows, CONN_INFRA ownership handshake (LPCTL), WFSYS
/// reset, chip id, WFDMA0, the WM firmware and the LMAC on the shared air.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

type IMtHost =
    abstract DmaRead : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    /// FSC_IRQ_INTX 0 / MSI 1 / MSIX 2
    abstract IrqMode : unit -> int
    abstract RaiseVector : vector: int -> unit
    abstract SetIntx : level: bool -> unit
    abstract Log : level: int * msg: string -> unit
    /// Ethernet frame to the QEMU netdev (the simulated APs' uplink).
    abstract Send : frame: byte[] * len: int -> bool
    abstract RxReady : unit -> unit
    abstract HasBackend : bool
    abstract BackendLinkUp : unit -> bool

type Mt7922Device(opts: MtOptions, host: IMtHost, clock: IDeviceClock, qemuMac: byte[] option) =
    let log (level: int) (msg: string) = host.Log(level, msg)
    let mutable lintCount = 0
    let lint (msg: string) =
        lintCount <- lintCount + 1
        if opts.HwLint then host.Log(1, "hw-lint: " + msg)
    let mac =
        match opts.Mac, qemuMac with
        | Some m, _ -> m
        | None, Some m -> m
        | None, None -> [| 0x00uy; 0x0auy; 0xf5uy; 0x79uy; 0x22uy; 0x01uy |]

    let regs = Dictionary<uint32, uint32>()
    let unknownSeen = HashSet<uint32>()
    let mutable remapL1 = 0u
    let mutable fwOwn = true
    let mutable ownTimer : IDisposable = null
    let mutable wfsysRst = Regs.wfsysRstB ||| Regs.wfsysInitDone
    let mutable wfsysTimer : IDisposable = null
    let mutable n9Ready = false
    let mutable fwOwnMmio = 0
    let mutable ownTransitions = 0
    let mutable irqCount = 0L
    let mutable intxLevel = false

    let dmaPort =
        { new IDmaPort with
            member _.Read(a, b, o, l) = host.DmaRead(a, b, o, l)
            member _.Write(a, b, o, l) = host.DmaWrite(a, b, o, l) }
    let wfdma = Wfdma(dmaPort, log, lint)
    let mutable dataTx : byte[] -> unit = ignore
    let fw = Firmware(opts, clock, wfdma, mac, log, lint, fun r -> n9Ready <- r)

    let pci = PciConfig(fun o n -> log 0 ($"power D{o} -> D{n}"))

    // the radio environment (simulated APs) behind the QEMU netdev
    let mediumLog = { new IMediumLog with member _.Log(l, m) = host.Log(l, m) }
    let mutable upTrace = 40
    // A wired host behind the APs (the slirp gateway's addresses), driven by the
    // "wired arp|ping" controls: slirp never starts traffic toward the guest, so
    // inbound traffic to a dozing station needs a source on the wired side.
    let gwMac = Mac.parse "52:55:0a:00:02:02"
    let gwIp = [| 10uy; 0uy; 2uy; 2uy |]
    let wiredIcmpId = 0xf5c0
    let parseIp (t: string) =
        let p = t.Split('.')
        let ok, v = (p.Length = 4), Array.zeroCreate<byte> 4
        if not ok then None
        else
            let good = p |> Array.mapi (fun i x -> let r, b = Byte.TryParse x in v.[i] <- b; r) |> Array.forall id
            if good then Some v else None
    /// RFC 1071 Internet checksum
    let inetSum (b: byte[]) =
        let mutable sum = 0
        let mutable i = 0
        while i + 1 < b.Length do
            sum <- sum + ((int b.[i] <<< 8) ||| int b.[i + 1]); i <- i + 2
        if i < b.Length then sum <- sum + (int b.[i] <<< 8)
        while sum > 0xffff do sum <- (sum &&& 0xffff) + (sum >>> 16)
        (~~~sum) &&& 0xffff
    let mutable wiredArpSent = 0
    let mutable wiredArpReplies = 0
    let mutable wiredPingSent = 0
    let mutable wiredPingReplies = 0
    let mutable wiredMagicSent = 0
    let noteWiredReply (eth: byte[]) =
        if eth.Length >= 42 && Mac.eq eth.[0..5] gwMac then
            let et = (int eth.[12] <<< 8) ||| int eth.[13]
            if et = 0x0806 && eth.[20] = 0uy && eth.[21] = 2uy && eth.[38..41] = gwIp then
                wiredArpReplies <- wiredArpReplies + 1
            elif et = 0x0800 && eth.[23] = 1uy then
                let ihl = (int eth.[14] &&& 0xf) * 4
                let o = 14 + ihl
                if eth.Length >= o + 8 && eth.[o] = 0uy && ((int eth.[o + 4] <<< 8) ||| int eth.[o + 5]) = wiredIcmpId then
                    wiredPingReplies <- wiredPingReplies + 1
    let uplink = { new IUplink with
                     member _.Send(eth) =
                        noteWiredReply eth
                        let ok = host.HasBackend && host.Send(eth, eth.Length)
                        if opts.Verbose && upTrace > 0 && eth.Length >= 14 then
                            upTrace <- upTrace - 1
                            log 0 ($"uplink out {Le.mac eth 0} <- {Le.mac eth 6} et 0x{(int eth.[12] <<< 8) ||| int eth.[13]:x4} {eth.Length}B ok {ok}")
                        ok }
    let env = Environment(clock, mediumLog, uplink, opts.Env)
    do env.Build()
    let radio = Radio(opts, clock, wfdma, fw, mac, log, lint)
    let scanner = Scanner(opts, clock, fw, radio, mac, log, lint)
    let data = DataPath(opts, clock, wfdma, dmaPort, fw, radio, log, lint)
    let pm = StaPm(opts, clock, fw, radio, mac, log, lint)
    let wow =
        WowCtl(opts, fw, data, pm, mac,
               (fun reason ->
                    let asserted = pci.AssertPme()
                    if asserted then log 0 ($"PME# asserted (wake: {reason}), PMCSR D{pci.PowerState}")
                    asserted),
               log, lint)
    do
        radio.Attach env
        radio.OnRxFrame <- (fun f i -> scanner.OnRx f i)
        fw.OnRadioChange <- (fun () -> radio.Retune())
        fw.OnBssChange <- pm.OnBssChange
        fw.OnCe <- (fun c -> radio.OnCe c || scanner.OnCe c || pm.OnCe c)
        radio.OnBeacon <- (fun f i -> pm.OnBeacon f i)
        // the firmware's offload responders see frames after the hardware decryptor (a protected
        // group ARP is decrypted with the installed GTK); undecryptable frames are not intercepted
        radio.RxIntercept <- (fun f w a -> match data.Plain(f, w, a) with Some p -> pm.RxIntercept(p, (fun r -> data.Protect(r, w))) | None -> false)
        data.OnActivity <- (fun tx -> pm.Activity tx)
        fw.OnExt <- (fun c -> radio.OnExt c)
        fw.OnUni <- (fun c -> radio.OnUni c || data.OnUni c || pm.OnUni c || wow.OnUni c)
        radio.WowRx <- (fun f w a -> wow.OnRx f w a)
        pm.OnLoss <- (fun i -> wow.OnBeaconLoss i)
        radio.RxData <- data.RxData
        dataTx <- data.OnTx

    let resetRegs () =
        regs.Clear()
        for (a, v) in Regs.resetValues do regs.[a] <- v
        remapL1 <- 0u

    let known (a: uint32) =
        (a >= 0x820c0000u && a < 0x82100000u)            // WF UMAC/LMAC
        || (a >= Regs.dmashdl && a < Regs.dmashdl + 0x1000u)
        || (a >= 0x7c027000u && a < 0x7c028000u)          // WFDMA ext CSR
        || (a >= 0x74030000u && a < 0x74040000u)          // PCIe MAC
        || (a >= 0x00400000u && a < 0x00420000u)          // MCU SYSRAM (SWDEF)
        || (a >= 0x54000000u && a < 0x54001000u) || (a >= 0x55000000u && a < 0x55001000u)
        || a = Regs.hwBound || a = Regs.cbtopRguWfSubsysRst || a = Regs.connStatus

    do
        resetRegs ()
        wfdma.OnTxPacket <- (fun ring pkt ->
            if ring = Regs.txRingMcu || ring = Regs.txRingFwdl then fw.OnMcuPacket(ring, pkt)
            elif ring = Regs.txRingData then dataTx pkt
            else lint ($"TX ring {ring}: {pkt.Length}-byte packet on a ring the driver does not use"))
        wfdma.OnIrq <- (fun level ->
            match host.IrqMode() with
            | 0 ->
                if level <> intxLevel then
                    intxLevel <- level
                    host.SetIntx level
                    if level then irqCount <- irqCount + 1L
            | _ ->
                if intxLevel then (intxLevel <- false; host.SetIntx false)
                if level then
                    irqCount <- irqCount + 1L
                    host.RaiseVector 0)
        log 0 ($"MT7922 14c3:{opts.DeviceId:x4} rev {opts.Revision:x2} subsys {opts.SubsysVendor:x4}:{opts.SubsysDevice:x4} asic 7922_{opts.AsicRev:x4} mac {Le.mac mac 0} chip_cap 0x{opts.ChipCap:x}")

    let setOwn (toFw: bool) =
        if not (isNull ownTimer) then ownTimer.Dispose()
        ownTimer <- clock.Schedule(clock.NowNs() + opts.OwnSyncNs, fun () ->
            ownTimer <- null
            if fwOwn <> toFw then
                ownTransitions <- ownTransitions + 1
                fwOwn <- toFw
                if opts.Verbose then log 0 (if toFw then "LPCTL: firmware own" else "LPCTL: driver own"))

    let wfsysWrite (v: uint32) =
        let wasOut = wfsysRst &&& Regs.wfsysRstB <> 0u
        let nowOut = v &&& Regs.wfsysRstB <> 0u
        if wasOut && not nowOut then
            log 0 "WFSYS reset asserted"
            wfsysRst <- 0u
            if not (isNull wfsysTimer) then (wfsysTimer.Dispose(); wfsysTimer <- null)
            scanner.Reset(); fw.WfsysReset false; radio.Reset(); data.Reset(); pm.Reset(); wow.Reset()
            wfdma.DropPending()
        elif not wasOut && nowOut then
            wfsysRst <- Regs.wfsysRstB
            wfsysTimer <- clock.Schedule(clock.NowNs() + opts.WfsysInitNs, fun () ->
                wfsysTimer <- null
                wfsysRst <- wfsysRst ||| Regs.wfsysInitDone
                fw.WfsysReset true)

    let chipOf (off: uint32) : uint32 option =
        if off >= Regs.l1WindowBar && off < Regs.l1WindowBar + Regs.l1WindowSize then
            Some ((remapL1 <<< 16) + (off - Regs.l1WindowBar))
        else Regs.chipOfBarFixed off

    // WFDMA0 HOST_INT_STA / HOST_INT_ENA sit in the always-on PCIe host domain: the ISR and
    // tasklet touch them without taking driver own (an event can wake the host from fw own)
    let aonReg (a: uint32) = (a &&& 0xFFFFu) = 0x4200u || (a &&& 0xFFFFu) = 0x4204u
    let regRead (a: uint32) : uint32 =
        if wfdma.Owns a then
            if fwOwn && not (aonReg a) then (fwOwnMmio <- fwOwnMmio + 1; lint ($"WFDMA read 0x{a:x8} while the firmware owns the device"))
            let st = match regs.TryGetValue a with | true, v -> v | _ -> 0u
            wfdma.Read(a, st)
        else
            match a with
            | x when x = Regs.infraRemapL1 -> remapL1
            | x when x = Regs.connOnLpctl -> if fwOwn then Regs.lpcrOwnSync else 0u
            | x when x = Regs.topLpcrHostBand0 -> if fwOwn then Regs.topLpcrFwOwn else 0u
            | x when x = Regs.wfsysSwRst7921 || x = Regs.wfsysSwRst7922 -> wfsysRst
            | x when x = Regs.connOnMisc ->
                (if fw.State <> FwState.Off then Regs.miscFwPwrOn else 0u) ||| (if n9Ready then Regs.miscN9On else 0u)
            | x when x = Regs.hwChipId -> 0x7922u
            | x when x = Regs.hwRev -> 0x8a00u ||| uint32 opts.AsicRev
            | x when x = Regs.pcieMacIntEnable -> wfdma.PcieMacIntEnable
            | x when x = Regs.wtblUpdate -> (match regs.TryGetValue a with | true, v -> v &&& ~~~Regs.wtblUpdateBusy | _ -> 0u)
            | _ ->
                match regs.TryGetValue a with
                | true, v -> v
                | _ ->
                    if not (known a) && unknownSeen.Add a then log 1 ($"read of unmodelled register 0x{a:x8} (returns 0)")
                    0u

    let regWrite (a: uint32) (v: uint32) =
        if wfdma.Owns a then
            if fwOwn && not (aonReg a) then (fwOwnMmio <- fwOwnMmio + 1; lint ($"WFDMA write 0x{a:x8}=0x{v:x} while the firmware owns the device"))
            if not (wfdma.Write(a, v)) then regs.[a] <- v
        else
            match a with
            | x when x = Regs.infraRemapL1 -> remapL1 <- v &&& 0xFFFFu
            | x when x = Regs.connOnLpctl ->
                if v &&& Regs.lpcrSetOwn <> 0u then setOwn true
                if v &&& Regs.lpcrClrOwn <> 0u then setOwn false
            | x when x = Regs.topLpcrHostBand0 ->
                if v &&& Regs.topLpcrDrvOwn <> 0u then setOwn false
                if v &&& Regs.topLpcrFwOwn <> 0u then setOwn true
            | x when x = Regs.wfsysSwRst7921 || x = Regs.wfsysSwRst7922 -> wfsysWrite v
            | x when x = Regs.pcieMacIntEnable ->
                wfdma.PcieMacIntEnable <- v
                wfdma.UpdateIrq()
            | x when x = Regs.wtblUpdate -> regs.[a] <- v &&& ~~~Regs.wtblUpdateBusy
            | x when x = Regs.hwChipId || x = Regs.hwRev -> lint ($"write to read-only chip id register 0x{a:x8}")
            | _ ->
                if not (known a) && not (regs.ContainsKey a) && unknownSeen.Add a then
                    log 1 ($"write of unmodelled register 0x{a:x8} = 0x{v:x} (stored)")
                regs.[a] <- v

    member _.VendorId = 0x14c3
    member _.DeviceId = opts.DeviceId
    member _.Revision = opts.Revision
    member _.ClassCode = 0x028000
    member _.Mac = mac
    member _.Pci = pci
    member _.Wfdma = wfdma
    member _.Firmware = fw
    member _.Opts = opts

    member _.BarRead(bar: int, off: uint64, buf: byte[], len: int) =
        Array.Clear(buf, 0, len)
        if bar = 0 && off + uint64 len <= Regs.barSize then
            let o = uint32 off
            if len = 4 && o &&& 3u = 0u then
                match chipOf o with
                | Some a ->
                    let v = regRead a
                    if opts.TraceRegs then log 0 ($"rd 0x{o:x5} [{a:x8}] = 0x{v:x8}")
                    Le.w32 buf 0 v
                | None -> if unknownSeen.Add (0xFFF00000u ||| o) then log 1 ($"read of undecoded BAR0 offset 0x{o:x}")
            else
                // sub-dword access: read the containing dword
                let dbase = o &&& ~~~3u
                match chipOf dbase with
                | Some a ->
                    let v = uint64 (regRead a)
                    Le.toLen buf len (v >>> (8 * int (o - dbase)))
                | None -> ()

    member _.BarWrite(bar: int, off: uint64, buf: byte[], len: int) =
        if bar = 0 && off + uint64 len <= Regs.barSize then
            let o = uint32 off
            if len = 4 && o &&& 3u = 0u then
                let v = Le.u32 buf 0
                match chipOf o with
                | Some a ->
                    if opts.TraceRegs then log 0 ($"wr 0x{o:x5} [{a:x8}] = 0x{v:x8}")
                    regWrite a v
                | None -> if unknownSeen.Add (0xFFF00000u ||| o) then log 1 ($"write to undecoded BAR0 offset 0x{o:x}")
            else lint ($"{len}-byte BAR0 write at 0x{o:x} (registers are 32-bit)")

    /// Device (function) reset from QEMU: back to the power-on state.
    member _.DeviceReset() =
        resetRegs ()
        wfdma.Reset()
        fwOwn <- true
        wfsysRst <- Regs.wfsysRstB ||| Regs.wfsysInitDone
        scanner.Reset()
        fw.WfsysReset false
        fw.WfsysReset true
        radio.Reset()
        pci.Reset()

    member _.PowerOn() =
        fw.WfsysReset true

    // network backend (the simulated APs' uplink); wired up with the air environment
    member _.CanReceive = true
    member _.Receive(frame: byte[], len: int) : int =
        if opts.Verbose && upTrace > 0 && len >= 14 then
            upTrace <- upTrace - 1
            log 0 ($"uplink in {Le.mac frame 0} <- {Le.mac frame 6} et 0x{(int frame.[12] <<< 8) ||| int frame.[13]:x4} {len}B")
        env.UplinkReceive(if len = frame.Length then frame else frame.[0 .. len - 1])
        len
    member _.BackendLinkChanged(_up: bool) = ()

    member _.WiredPing(m: string, ip: string, delayMs: int64) : int =
        match parseIp ip with
        | None -> log 1 ($"wired ping: bad address '{ip}'"); 1
        | Some tip ->
            let dst = try Some (Mac.parse m) with _ -> None
            match dst with
            | Some d when d.Length = 6 ->
                let send () =
                    wiredPingSent <- wiredPingSent + 1
                    let seq = wiredPingSent
                    let icmp = Array.zeroCreate<byte> 40
                    icmp.[0] <- 8uy
                    icmp.[4] <- byte (wiredIcmpId >>> 8); icmp.[5] <- byte wiredIcmpId
                    icmp.[6] <- byte (seq >>> 8); icmp.[7] <- byte seq
                    for i in 8 .. 39 do icmp.[i] <- byte i
                    let c = inetSum icmp
                    icmp.[2] <- byte (c >>> 8); icmp.[3] <- byte c
                    let ip4 = Array.zeroCreate<byte> 20
                    ip4.[0] <- 0x45uy
                    let tl = 20 + icmp.Length
                    ip4.[2] <- byte (tl >>> 8); ip4.[3] <- byte tl
                    ip4.[4] <- byte (seq >>> 8); ip4.[5] <- byte seq
                    ip4.[8] <- 64uy; ip4.[9] <- 1uy
                    Array.blit gwIp 0 ip4 12 4; Array.blit tip 0 ip4 16 4
                    let hc = inetSum ip4
                    ip4.[10] <- byte (hc >>> 8); ip4.[11] <- byte hc
                    let eth = Array.concat [ d; gwMac; [| 0x08uy; 0x00uy |]; ip4; icmp ]
                    log 0 ($"wired: echo request {seq} to {ip}")
                    env.UplinkReceive eth
                if delayMs = 0L then send ()
                else clock.Schedule(clock.NowNs() + delayMs * 1_000_000L, fun () -> send ()) |> ignore
                0
            | _ -> log 1 ($"wired ping: bad MAC '{m}'"); 1

    member _.WiredArp(ip: string, delayMs: int64) : int =
        match parseIp ip with
        | None -> log 1 ($"wired arp: bad address '{ip}'"); 1
        | Some tip ->
            // broadcast who-has from the wired host
            let send () =
                let arp = Array.concat [ [| 0uy; 1uy; 8uy; 0uy; 6uy; 4uy; 0uy; 1uy |]; gwMac; gwIp; Array.zeroCreate 6; tip ]
                let eth = Array.concat [ Mac.broadcast; gwMac; [| 0x08uy; 0x06uy |]; arp; Array.zeroCreate 18 ]
                wiredArpSent <- wiredArpSent + 1
                log 0 ($"wired: who-has {ip} tell 10.0.2.2")
                env.UplinkReceive eth
            if delayMs = 0L then send ()
            else clock.Schedule(clock.NowNs() + delayMs * 1_000_000L, fun () -> send ()) |> ignore
            0

    /// Wake-on-LAN magic packet (EtherType 0x0842: 6 x 0xFF + 16 x MAC) from the wired host.
    member _.WiredMagic(m: string, delayMs: int64) : int =
        match (try Some (Mac.parse m) with _ -> None) with
        | Some d when d.Length = 6 ->
            let send () =
                let payload = Array.append (Array.create 6 0xFFuy) (Array.concat (List.replicate 16 d))
                let eth = Array.concat [ d; gwMac; [| 0x08uy; 0x42uy |]; payload ]
                wiredMagicSent <- wiredMagicSent + 1
                log 0 ($"wired: magic packet for {m}")
                env.UplinkReceive eth
            if delayMs = 0L then send ()
            else clock.Schedule(clock.NowNs() + delayMs * 1_000_000L, fun () -> send ()) |> ignore
            0
        | _ -> log 1 ($"wired magic: bad MAC '{m}'"); 1

    member this.Control(cmd: string) : int =
        let parts = cmd.Trim().Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)
        match parts with
        | [| "rfkill"; "on" |] -> fw.RfSwitchOn <- true; 0
        | [| "rfkill"; "off" |] -> fw.RfSwitchOn <- false; 0
        | [| "fail-mcu-cmd" |] | [| "fail-mcu-cmd"; "on" |] ->
            fw.FailMcuCmdCount <- 1
            log 0 "fault-inject: armed one-shot MCU command failure"
            0
        | [| "fail-mcu-cmd"; "off" |] ->
            fw.FailMcuCmdCount <- 0
            log 0 "fault-inject: disarmed MCU command failure"
            0
        | [| arg |] when arg.StartsWith("fail-mcu-cmd:", StringComparison.Ordinal) ->
            let countStr = arg.Substring("fail-mcu-cmd:".Length)
            match Int32.TryParse(countStr, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
            | true, 0 ->
                fw.FailMcuCmdCount <- 0
                log 0 "fault-inject: disarmed MCU command failure"
                0
            | true, 1 ->
                fw.FailMcuCmdCount <- 1
                log 0 "fault-inject: armed one-shot MCU command failure"
                0
            | true, n when n > 1 ->
                fw.FailMcuCmdCount <- n
                log 0 ($"fault-inject: armed {n} MCU command failures")
                0
            | _ ->
                log 1 ($"unknown control command '{cmd}'")
                1
        | [| "fail-key-cmd" |] | [| "fail-key-cmd"; "on" |] ->
            fw.FailKeyCmdCount <- 1
            log 0 "fault-inject: armed one-shot KEY_CMD failure"
            0
        | [| "fail-key-cmd"; "off" |] ->
            fw.FailKeyCmdCount <- 0
            log 0 "fault-inject: disarmed KEY_CMD failure"
            0
        | [| arg |] when arg.StartsWith("fail-key-cmd:", StringComparison.Ordinal) ->
            let countStr = arg.Substring("fail-key-cmd:".Length)
            match Int32.TryParse(countStr, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
            | true, 0 ->
                fw.FailKeyCmdCount <- 0
                log 0 "fault-inject: disarmed KEY_CMD failure"
                0
            | true, 1 ->
                fw.FailKeyCmdCount <- 1
                log 0 "fault-inject: armed one-shot KEY_CMD failure"
                0
            | true, n when n > 1 ->
                fw.FailKeyCmdCount <- n
                log 0 ($"fault-inject: armed {n} KEY_CMD failures")
                0
            | _ ->
                log 1 ($"unknown control command '{cmd}'")
                1
        | [| "gtk-rekey" |] ->
            let r = env.Control "gtk-rekey"
            log 0 ($"env: gtk-rekey -> {r}")
            if r = "ok" then 0 else 1
        | [| "igtk-rekey" |] ->
            let r = env.Control "igtk-rekey"
            log 0 ($"env: igtk-rekey -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast" |] ->
            let r = env.Control "deauth-bcast"
            log 0 ($"env: deauth-bcast -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast"; reason |] ->
            let r = env.Control($"deauth-bcast {reason}")
            log 0 ($"env: deauth-bcast {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-bad-mmie" |] ->
            let r = env.Control "deauth-bcast-bad-mmie"
            log 0 ($"env: deauth-bcast-bad-mmie -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-bad-mmie"; reason |] ->
            let r = env.Control($"deauth-bcast-bad-mmie {reason}")
            log 0 ($"env: deauth-bcast-bad-mmie {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-stale-ipn" |] ->
            let r = env.Control "deauth-bcast-stale-ipn"
            log 0 ($"env: deauth-bcast-stale-ipn -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-stale-ipn"; reason |] ->
            let r = env.Control($"deauth-bcast-stale-ipn {reason}")
            log 0 ($"env: deauth-bcast-stale-ipn {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "status" |] ->
            try log 0 ("status: " + this.Summary()); log 0 (wfdma.Describe()); 0
            with ex -> log 2 ("status failed: " + ex.ToString()); 1
        | [| "wired"; "arp"; ip |] -> this.WiredArp(ip, 0L)
        | [| "wired"; "magic"; m |] -> this.WiredMagic(m, 0L)
        | [| "wired"; "wow-arm"; m; ip |] ->
            // handshake now (an echo request the guest can count), then traffic while the
            // host sleeps: who-has (ARP offload), a unicast echo (no trigger: held back), a magic packet
            match this.WiredPing(m, ip, 0L) with
            | 0 ->
                wow.OnHifSuspend <- (fun () ->
                    wow.OnHifSuspend <- ignore
                    log 0 "wired: host suspended, sending ARP / echo / magic packet"
                    this.WiredArp(ip, 300L) |> ignore
                    this.WiredPing(m, ip, 600L) |> ignore
                    this.WiredMagic(m, 900L) |> ignore)
                log 0 ($"wired: armed for the next host suspend ({m} {ip})")
                0
            | r -> r
        | [| "wired"; "ping"; m; ip |] -> this.WiredPing(m, ip, 0L)
        | [| "wired"; "ping"; m; ip; delayMs |] ->
            // delay in model (virtual) time, so a burst of control commands still
            // reaches the air spaced out
            match Int64.TryParse delayMs with
            | true, d when d >= 0L -> this.WiredPing(m, ip, d)
            | _ -> log 1 ($"wired ping: bad delay '{delayMs}'"); 1
        | _ when parts.Length > 0 && (parts.[0] = "ap" || parts.[0] = "aps") ->
            let r = env.Control cmd
            log 0 ($"env: {cmd} -> {r}")
            if r = "ok" || parts.[0] = "aps" then 0 else 1
        | _ -> log 1 ($"unknown control command '{cmd}'"); 1

    member _.Passed = fw.ProtocolErrors = 0 && wfdma.DmaErrors = 0
    member _.Summary() =
        $"{fw.Summary()} {radio.Summary()} {scanner.Summary()} {data.Summary()} {pm.Summary()} {wow.Summary()} wired arp={wiredArpSent}/{wiredArpReplies} ping={wiredPingSent}/{wiredPingReplies} magic={wiredMagicSent} irqs={irqCount} own_transitions={ownTransitions} fw_own_mmio={fwOwnMmio} lint={lintCount} dma_err={wfdma.DmaErrors} rx_pkts={wfdma.RxPackets} tx_pkts={wfdma.TxPackets} rx_drops={wfdma.RxDrops}"
