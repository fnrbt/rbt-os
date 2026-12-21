/// Unit tests for the RTL8125B model: `dotnet run` (exit 0 = all pass).
/// The register sequences follow r8169 (v7.0) for RTL_GIGA_MAC_VER_63.
module FakeNic.Rtl.Tests

open System
open System.Collections.Generic
open FakeNic
open FakeNic.Packet
open FakeNic.Rtl
open Rtl8125Regs

type FakeHost() =
    let mem = Array.zeroCreate<byte> (4 <<< 20)
    member val Vectors = List<int>()
    member val Intx = false with get, set
    member val Mode = 2 with get, set
    member val Sent = List<byte[]>()
    member val Logs = List<string>()
    member val RxReadyCalls = 0 with get, set
    member _.Mem = mem
    interface INicHost with
        member _.DmaRead(a, b, o, l) =
            if a + uint64 l > uint64 mem.Length then false else (Array.blit mem (int a) b o l; true)
        member _.DmaWrite(a, b, o, l) =
            if a + uint64 l > uint64 mem.Length then false else (Array.blit b o mem (int a) l; true)
        member this.IrqMode() = this.Mode
        member this.RaiseVector v = this.Vectors.Add v
        member this.SetIntx l = this.Intx <- l
        member this.Log(_, m) = this.Logs.Add m
        member this.Send(f, len) = this.Sent.Add(Array.sub f 0 len); true
        member this.RxReady() = this.RxReadyCalls <- this.RxReadyCalls + 1
        member _.HasBackend = true
        member _.BackendLinkUp() = true

let mutable failures = 0
let check name cond =
    if cond then Console.WriteLine("ok   " + name)
    else
        failures <- failures + 1
        Console.WriteLine("FAIL " + name)

let mac = [| 0x52uy; 0x54uy; 0uy; 0x81uy; 0x25uy; 0x01uy |]

type Dut(args: string[]) =
    let clock = ManualClock()
    let host = FakeHost()
    let opts = RtlOptions.parse (Array.append [| "--hw-lint" |] args)
    let dev = Rtl8125Device(opts, host, clock, Some mac)
    do
        dev.PowerOn()
        // config: memory + bus master
        dev.Pci.Write(0x04, 2, 0x0006u)
    member _.Clock = clock
    member _.Host = host
    member _.Dev = dev
    member _.R (o: int) (n: int) =
        let b = Array.zeroCreate<byte> 4
        dev.BarRead(rtlBarMmio, uint64 o, b, n)
        let mutable v = 0u
        for i in 0 .. n - 1 do v <- v ||| (uint32 b.[i] <<< (8 * i))
        v
    member _.W (o: int) (n: int) (v: uint32) =
        let b = Array.init 4 (fun i -> byte (v >>> (8 * i)))
        dev.BarWrite(rtlBarMmio, uint64 o, b, n)
    member this.R8 o = this.R o 1
    member this.R16 o = this.R o 2
    member this.R32 o = this.R o 4
    member this.W8 o v = this.W o 1 v
    member this.W16 o v = this.W o 2 v
    member this.W32 o v = this.W o 4 v
    member this.MacOcpW (reg: int) (v: int) =
        this.W32 rtlOcpDr ((1u <<< 31) ||| (uint32 reg <<< 15) ||| uint32 v)
    member this.MacOcpR (reg: int) =
        this.W32 rtlOcpDr (uint32 reg <<< 15)
        int (this.R32 rtlOcpDr &&& 0xFFFFu)
    member this.PhyW (reg: int) (v: int) =
        this.W32 rtlGphyOcp ((1u <<< 31) ||| (uint32 reg <<< 15) ||| uint32 v)
        clock.Advance 20_000L
        if this.R32 rtlGphyOcp &&& (1u <<< 31) <> 0u then failwith "PHY write not done"
    member this.PhyR (reg: int) =
        this.W32 rtlGphyOcp (uint32 reg <<< 15)
        clock.Advance 20_000L
        let v = this.R32 rtlGphyOcp
        if v &&& (1u <<< 31) = 0u then failwith "PHY read not valid"
        int (v &&& 0xFFFFu)
    member _.Lint = host.Logs |> Seq.filter (fun l -> l.Contains "HWLINT") |> List.ofSeq

let put32 (m: byte[]) (a: int) (v: uint32) = for i in 0 .. 3 do m.[a + i] <- byte (v >>> (8 * i))
let get32 (m: byte[]) (a: int) = uint32 m.[a] ||| (uint32 m.[a + 1] <<< 8) ||| (uint32 m.[a + 2] <<< 16) ||| (uint32 m.[a + 3] <<< 24)
let put64 (m: byte[]) (a: int) (v: uint64) = for i in 0 .. 7 do m.[a + i] <- byte (v >>> (8 * i))

let txRing = 0x10000
let rxRing = 0x20000
let bufBase = 0x100000

/// Probe: rtl_hw_init_8125 + reset + MAC + PHY identity.
let probe () =
    let t = Dut [||]
    let xid = (t.R32 rtlTxConfig >>> 20) &&& 0xFCFu
    check "XID 0x641" (xid = 0x641u)
    check "MAC0_BKP = -device mac" ([| for i in 0 .. 5 -> byte (t.R8 (rtlMac0Bkp + i)) |] = mac)
    t.W32 rtlMisc (t.R32 rtlMisc ||| uint32 miscRxdvGatedEn)
    t.W8 rtlChipCmd (uint32 chipCmdStopReq)
    check "FIFOs empty (IntrMitigate 0x0103)" (t.R16 rtlIntrMitigate &&& 0x103u = 0x103u)
    t.W8 rtlMcu (t.R8 rtlMcu &&& ~~~(uint32 mcuNowIsOob))
    check "NOW_IS_OOB cleared" (t.R8 rtlMcu &&& uint32 mcuNowIsOob = 0u)
    t.MacOcpW 0xE8DE (t.MacOcpR 0xE8DE &&& ~~~0x4000)
    check "link list ready" (t.R8 rtlMcu &&& uint32 mcuLinkListRdy <> 0u)
    t.W8 rtlChipCmd (uint32 chipCmdReset)
    check "reset bit set while resetting" (t.R8 rtlChipCmd &&& uint32 chipCmdReset <> 0u)
    t.Clock.Advance 100_000L
    check "reset self-clears" (t.R8 rtlChipCmd &&& uint32 chipCmdReset = 0u)
    check "PHY ID1" (t.PhyR phyOcpId1 = phyIdHi)
    check "PHY ID2" (t.PhyR phyOcpId2 = phyIdLo)
    check "2.5G ability (OCP 0xA616 bit 13)" (t.PhyR phyOcpPmaSpeed &&& pmaSpeed2500 <> 0)
    check "MMD indirect reads 0 (C22 13/14)" (t.PhyR phyOcpMmdCtrl = 0 && t.PhyR phyOcpMmdData = 0)
    check "no lint" (t.Lint.IsEmpty)
    for l in t.Lint do Console.WriteLine("  " + l)

/// Link: AN at 2.5G, PHYstatus, LinkChg through MSI-X vector 0.
let link (mode: int) =
    let t = Dut [||]
    t.Host.Mode <- mode
    t.W32 rtlIntrMask (uint32 intLinkChg)
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
    t.Clock.Advance 4_000_000_000L
    let st = t.R16 rtlPhyStatus
    check $"""[mode {mode}] PHYstatus link + 2500 + FD""" (st &&& uint32 phyStsLink <> 0u && st &&& uint32 phySts2500 <> 0u && st &&& uint32 phyStsFullDup <> 0u)
    check $"""[mode {mode}] LinkChg latched""" (t.R32 rtlIntrStatus &&& uint32 intLinkChg <> 0u)
    if mode = 0 then check "INTx asserted" t.Host.Intx
    else check $"""[mode {mode}] vector 0 raised""" (t.Host.Vectors.Contains 0)
    t.W32 rtlIntrStatus (uint32 intLinkChg)
    check $"""[mode {mode}] W1C clears""" (t.R32 rtlIntrStatus = 0u)
    if mode = 0 then check "INTx deasserted" (not t.Host.Intx)
    // BMSR link is latched-low: the first read reports the earlier link-down
    let bmsr0 = t.PhyR phyOcpBmsr
    let bmsr1 = t.PhyR phyOcpBmsr
    check "BMSR link latched low, then up" (bmsr0 &&& miiBmsrLink = 0 && bmsr1 &&& miiBmsrLink <> 0)
    t

/// r8169/realtek expose these two words as ethtool --show-eee partner modes.
let eee () =
    for speed, expected in [ 10, (0, 0); 100, (2, 0); 1000, (6, 0); 2500, (6, 1) ] do
        let t = Dut [| "--link-speed"; string speed |]
        t.Clock.Advance 4_000_000_000L
        check $"EEE partner at {speed} Mb/s" ((t.PhyR phyOcpEeeLpAble, t.PhyR phyOcpEeeLpAble2) = expected)
    let t = Dut [| "--lp-no-eee" |]
    t.Clock.Advance 4_000_000_000L
    check "EEE disabled by partner only" (t.PhyR phyOcpEeeLpAble = 0 && t.PhyR phyOcpEeeLpAble2 = 0
                                          && t.PhyR phyOcpEeeAble = 6 && t.PhyR phyOcpEeeAble2 = 1)
    let t = Dut [||]
    t.PhyW phyOcp10gbtCtrl 0
    t.PhyW phyOcpGbcr 0
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
    t.Clock.Advance 4_000_000_000L
    check "local 100M limit preserves partner EEE modes" (t.R16 rtlPhyStatus &&& uint32 phySts100 <> 0u
                                                         && t.PhyR phyOcpEeeLpAble = 6 && t.PhyR phyOcpEeeLpAble2 = 1)
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrPowerDown)
    check "power-down clears AN and partner abilities" (t.PhyR phyOcpBmsr &&& miiBmsrAnComplete = 0
                                                       && t.PhyR phyOcpEeeLpAble = 0 && t.PhyR phyOcpEeeLpAble2 = 0)

/// Linux sets MII_CTRL1000, then reads resolved status after a new AN.
let masterSlave () =
    for speed in [ 2500; 1000; 100 ] do
        let t = Dut [| "--link-speed"; string speed |]
        let role () =
            (t.PhyR phyOcpPhysr &&& physrMaster <> 0,
             t.PhyR phyOcpGbsr &&& miiGbsrMaster <> 0,
             t.PhyR phyOcp10gbtStat &&& an10gbtMaster <> 0)
        let restart () = t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
        let resolved = (speed >= 1000, speed >= 1000, speed = 2500)
        let cleared = (false, false, false)
        t.PhyW phyOcpGbcr (miiGbcr1000Fd ||| miiGbcrForceRole ||| miiGbcrAsMaster)
        restart ()
        t.Clock.Advance 4_000_000_000L
        check $"forced master status at {speed}" (role () = resolved)
        // Forced slave overrides even a pending master preference.
        t.PhyW phyOcpGbcr (miiGbcr1000Fd ||| miiGbcrForceRole ||| miiGbcrPreferMaster)
        check $"pending role does not change live link at {speed}" (role () = resolved)
        restart ()
        check $"role cleared during AN at {speed}" (role () = cleared)
        t.Clock.Advance 4_000_000_000L
        check $"forced slave at {speed}" (t.PhyR phyOcpPhysr &&& physrLink <> 0 && role () = cleared)
        t.PhyW phyOcpGbcr (miiGbcr1000Fd ||| miiGbcrPreferMaster)
        restart ()
        t.Clock.Advance 4_000_000_000L
        check $"preferred master at {speed}" (role () = resolved)

/// ethtool -s ... autoneg off: local duplex follows BMCR, not the partner.
let forcedDuplex () =
    let t = Dut [||]
    let flow = uint32 (phyStsRxFlow ||| phyStsTxFlow)
    t.Clock.Advance 4_000_000_000L
    let adv = t.PhyR phyOcpAnar
    t.PhyW phyOcpAnar (adv &&& ~~~miiAnarPause)
    check "pending advertisement preserves live pause" (t.R16 rtlPhyStatus &&& flow = flow)
    t.PhyW phyOcpAnar adv
    for rate, bmcr, status in [ 100, miiBmcrSpeed100, phySts100; 10, 0, phySts10 ] do
        for full in [ false; true ] do
            t.PhyW phyOcpBmcr (bmcr ||| (if full then miiBmcrFullDuplex else 0))
            t.Clock.Advance 4_000_000_000L
            let phy = t.PhyR phyOcpPhysr
            let mac = t.R16 rtlPhyStatus
            check $"forced {rate} full={full} PHY and MAC duplex"
                (phy &&& physrLink <> 0 && (phy &&& physrDuplex <> 0) = full
                 && mac &&& uint32 (phyStsLink ||| status) = uint32 (phyStsLink ||| status)
                 && (mac &&& uint32 phyStsFullDup <> 0u) = full)
            check $"forced {rate} full={full} no negotiation or pause"
                (mac &&& flow = 0u && t.PhyR phyOcpBmsr &&& miiBmsrAnComplete = 0 && t.PhyR phyOcpAnlpar = 0)
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
    t.Clock.Advance 4_000_000_000L
    check "autoneg restores pause" (t.R16 rtlPhyStatus &&& flow = flow)

let setupRings (t: Dut) (nrx: int) =
    let m = t.Host.Mem
    Array.fill m txRing 0x2000 0uy
    for i in 0 .. nrx - 1 do
        let d = rxRing + i * 16
        put32 m d ((1u <<< 31) ||| (if i = nrx - 1 then uint32 descEor else 0u) ||| 2048u)
        put32 m (d + 4) 0u
        put64 m (d + 8) (uint64 (bufBase + 0x10000 + i * 2048))
    t.W8 rtlCfg9346 (uint32 cfg9346Unlock)
    t.W32 rtlTxDescStartLow (uint32 txRing)
    t.W32 rtlTxDescStartHigh 0u
    t.W32 rtlRxDescAddrLow (uint32 rxRing)
    t.W32 rtlRxDescAddrHigh 0u
    t.W16 rtlCPlusCmd (uint32 (cpNormalMode ||| cpRxChkSum ||| cpRxVlan))
    let gigabit = t.Dev.DeviceId = 0x8168us
    let rxCfg = if gigabit then 0 else rxFetchDflt8125 ||| rxVlanInner8125
    t.W32 rtlRxConfig (uint32 (rxCfg ||| rxDmaBurst ||| rxAcceptMyPhys ||| rxAcceptBroadcast))
    t.W32 rtlMisc (t.R32 rtlMisc &&& ~~~(uint32 miscRxdvGatedEn))
    t.W8 rtlChipCmd (uint32 (chipCmdTxEnb ||| chipCmdRxEnb))
    t.W8 rtlCfg9346 0u
    let mask = uint32 (intRxOk ||| intTxOk ||| intLinkChg ||| intRxDescUnavail)
    if gigabit then t.W16 rtlIntrMask8168 mask else t.W32 rtlIntrMask mask

/// UDP/IPv4 frame from us to 10.0.2.2
let udpFrame (dst: byte[]) (payload: int) =
    let n = 14 + 20 + 8 + payload
    let f = Array.zeroCreate<byte> n
    Array.blit dst 0 f 0 6
    Array.blit mac 0 f 6 6
    put16be f 12 0x0800
    f.[14] <- 0x45uy
    put16be f 16 (20 + 8 + payload)
    f.[22] <- 64uy
    f.[23] <- 17uy
    f.[26] <- 10uy; f.[29] <- 15uy
    f.[30] <- 10uy; f.[33] <- 2uy
    put16be f 34 5000
    put16be f 36 6000
    put16be f 38 (8 + payload)
    for i in 0 .. payload - 1 do f.[42 + i] <- byte i
    f

let datapath () =
    let t = link 2
    setupRings t 4
    let m = t.Host.Mem
    // TX: one UDP frame with IPv4 + UDP checksum offload (v2: TCPHO = 34)
    let f = udpFrame [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |] 100
    Array.blit f 0 m bufBase f.Length
    put32 m (txRing + 4) (uint32 txIpv4Cs ||| (1u <<< txUdpCsBit) ||| (34u <<< txTcphoShift))
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 f.Length)
    t.W16 rtlTxPoll 1u
    t.Clock.Advance 1_000_000L
    check "TX frame sent" (t.Host.Sent.Count = 1)
    if t.Host.Sent.Count = 1 then
        let s = t.Host.Sent.[0]
        let p = parse s s.Length
        check "TX IPv4 header checksum valid" (inetChecksum s 14 20 = 0)
        check "TX UDP checksum valid" (verifyL4 s p = Some true)
    check "TX descriptor returned (Own clear)" (get32 m txRing &&& (1u <<< 31) = 0u)
    check "TxOk raised" (t.R32 rtlIntrStatus &&& uint32 intTxOk <> 0u)
    // RX: broadcast-free unicast to our MAC, delivered with FCS, PID1 (UDP)
    let r = udpFrame mac 64
    Array.blit [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |] 0 r 6 6
    r.[24] <- 0uy; r.[25] <- 0uy
    put16be r 24 (inetChecksum r 14 20)
    let n = t.Dev.Receive(r, r.Length)
    check "RX accepted" (n = r.Length)
    let o1 = get32 m rxRing
    check "RX descriptor owned by driver" (o1 &&& (1u <<< 31) = 0u)
    check "RX length includes FCS" (int (o1 &&& uint32 rxLenMask) = r.Length + 4)
    check "RX FS+LS" (o1 &&& uint32 (descFirstFrag ||| descLastFrag) = uint32 (descFirstFrag ||| descLastFrag))
    check "RX PID1 (UDP), IP ok" (o1 &&& uint32 (rxPid0 ||| rxPid1) = uint32 rxPid1 && o1 &&& uint32 rxIpFail = 0u)
    check "RX opts2 V4F" (get32 m (rxRing + 4) &&& uint32 rxV4f <> 0u)
    check "RX data" (Array.sub m (bufBase + 0x10000) r.Length = r)
    // fill the rest, then RDU + backpressure + re-poll
    for _ in 1 .. 3 do t.Dev.Receive(r, r.Length) |> ignore
    let n5 = t.Dev.Receive(r, r.Length)
    check "RX ring full -> backpressure (0)" (n5 = 0)
    check "RDU raised" (t.R32 rtlIntrStatus &&& uint32 intRxDescUnavail <> 0u)
    put32 m rxRing ((1u <<< 31) ||| 2048u)
    t.Clock.Advance 100_000L
    check "re-poll finds the descriptor, RxReady called" (t.Host.RxReadyCalls > 0)
    check "no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

let gigabit () =
    let t = Dut [| "--device-id"; "0x8168" |]
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
    t.Clock.Advance 4_000_000_000L
    let speed = uint32 (phyStsLink ||| phySts1000)
    check "8168H: AN tops out at 1000" (t.R16 rtlPhyStatus &&& (speed ||| uint32 phySts2500) = speed)
    check "masked link change remains pending" (t.Host.Vectors.Count = 0 && t.R16 rtlIntrStatus8168 &&& uint32 intLinkChg <> 0u)
    setupRings t 2
    check "16-bit unmask redelivers link interrupt" (t.Host.Vectors.Contains 0)
    t.W16 rtlIntrStatus8168 (uint32 intLinkChg)
    let m = t.Host.Mem
    let f = udpFrame mac 100
    Array.blit f 0 m bufBase f.Length
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 f.Length)
    t.W8 rtlTxPoll8168 1u
    t.Clock.Advance 1_000_000L
    check "non-NPQ write cannot start TX" (t.Host.Sent.Count = 0)
    t.W8 rtlTxPoll8168 (uint32 rtlNpq)
    t.Clock.Advance 1_000_000L
    check "NPQ byte starts TX" (t.Host.Sent.Count = 1 && t.Host.Sent.[0] = f)
    let tagged = Array.concat [f.[..11]; [| 0x81uy; 0uy; 0x01uy; 0x23uy |]; f.[12..]]
    t.Dev.Receive(tagged, tagged.Length) |> ignore
    check "CPlusCmd strips VLAN, returns byte-swapped TCI"
        (get32 m (rxRing + 4) &&& 0x1ffffu = (uint32 rxVlanTagAvail ||| 0x2301u) &&
         Array.sub m (bufBase + 0x10000) f.Length = f)
    t.W16 rtlCPlusCmd (uint32 cpNormalMode)
    t.Dev.Receive(tagged, tagged.Length) |> ignore
    check "CPlusCmd disabled keeps VLAN in frame"
        (get32 m (rxRing + 20) &&& uint32 rxVlanTagAvail = 0u &&
         Array.sub m (bufBase + 0x10800) tagged.Length = tagged)
    t.W16 rtlIntrStatus8168 (uint32 intTxOk)
    check "W1C clears only TX, not RX or mask"
        (t.R16 rtlIntrStatus8168 &&& uint32 (intRxOk ||| intTxOk) = uint32 intRxOk &&
         t.R16 rtlIntrMask8168 &&& uint32 intTxOk <> 0u)
    t.Dev.BackendLinkChanged false
    check "cable removal notifies" (t.R16 rtlPhyStatus &&& uint32 phyStsLink = 0u && t.R16 rtlIntrStatus8168 &&& uint32 intLinkChg <> 0u)
    t.Dev.BackendLinkChanged true
    t.Clock.Advance 4_000_000_000L
    check "1000 restored after cable return" (t.R16 rtlPhyStatus &&& speed = speed)
    check "8168H no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

/// Killer E3000 (10ec:3000 rev 06, XID 0x641): repeated cable unplug/replug,
/// StopReq while TX/RX enabled, and MAC/device reset recovery.
let killerE3000FlapAndReset () =
    let t = Dut [| "--device-id"; "0x3000"; "--revision"; "0x06"; "--subsys"; "1028:0cd6" |]
    check "E3000 PCI ID/rev" (t.Dev.DeviceId = 0x3000us && t.Dev.Revision = 0x06uy)
    let xid = (t.R32 rtlTxConfig >>> 20) &&& 0xFCFu
    check "E3000 XID 0x641" (xid = 0x641u)
    t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
    t.Clock.Advance 4_000_000_000L
    let speed2500 = uint32 (phyStsLink ||| phySts2500 ||| phyStsFullDup)
    check "E3000 initial link 2500/full" (t.R16 rtlPhyStatus &&& speed2500 = speed2500)
    setupRings t 4
    t.W32 rtlIntrStatus (uint32 intLinkChg)
    let m = t.Host.Mem
    let dst = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let txFrame = udpFrame dst 64
    let rxFrame = udpFrame mac 64
    Array.blit dst 0 rxFrame 6 6
    rxFrame.[24] <- 0uy; rxFrame.[25] <- 0uy
    put16be rxFrame 24 (inetChecksum rxFrame 14 20)
    let mutable okCycles = true
    let mutable txSlot = 0
    let mutable rxSlot = 0
    for cycle in 1 .. 5 do
        t.Dev.BackendLinkChanged false
        if t.R16 rtlPhyStatus &&& uint32 phyStsLink <> 0u then okCycles <- false
        if t.R32 rtlIntrStatus &&& uint32 intLinkChg = 0u then okCycles <- false
        t.W32 rtlIntrStatus (uint32 intLinkChg)
        // TX while link down is dropped cleanly and descriptor returned
        Array.blit txFrame 0 m (bufBase + txSlot * 2048) txFrame.Length
        put32 m (txRing + txSlot * 16 + 4) 0u
        put64 m (txRing + txSlot * 16 + 8) (uint64 (bufBase + txSlot * 2048))
        let eor = if txSlot = 3 then uint32 descEor else 0u
        put32 m (txRing + txSlot * 16) ((1u <<< 31) ||| eor ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txFrame.Length)
        t.W16 rtlTxPoll 1u
        t.Clock.Advance 1_000_000L
        if get32 m (txRing + txSlot * 16) &&& (1u <<< 31) <> 0u then okCycles <- false
        txSlot <- (txSlot + 1) % 4
        // RX while link down is discarded
        let nDown = t.Dev.Receive(rxFrame, rxFrame.Length)
        if nDown <> rxFrame.Length then okCycles <- false
        // Replug cable -> autonegotiation restores 2500/full
        t.Dev.BackendLinkChanged true
        t.Clock.Advance 4_000_000_000L
        if t.R16 rtlPhyStatus &&& speed2500 <> speed2500 then okCycles <- false
        t.W32 rtlIntrStatus (uint32 intLinkChg)
        // Verify TX + RX flow after reconnect
        let sentBefore = t.Host.Sent.Count
        Array.blit txFrame 0 m (bufBase + txSlot * 2048) txFrame.Length
        put32 m (txRing + txSlot * 16 + 4) 0u
        put64 m (txRing + txSlot * 16 + 8) (uint64 (bufBase + txSlot * 2048))
        let eor2 = if txSlot = 3 then uint32 descEor else 0u
        put32 m (txRing + txSlot * 16) ((1u <<< 31) ||| eor2 ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txFrame.Length)
        t.W16 rtlTxPoll 1u
        t.Clock.Advance 1_000_000L
        if t.Host.Sent.Count <> sentBefore + 1 then okCycles <- false
        txSlot <- (txSlot + 1) % 4
        let nUp = t.Dev.Receive(rxFrame, rxFrame.Length)
        if nUp <> rxFrame.Length then okCycles <- false
        let rEor = if rxSlot = 3 then uint32 descEor else 0u
        put32 m (rxRing + rxSlot * 16) ((1u <<< 31) ||| rEor ||| 2048u)
        rxSlot <- (rxSlot + 1) % 4
    check "E3000 5 cable flap cycles recover TX/RX cleanly" okCycles
    // StopReq combined with TxEnb|RxEnb must actually stop engines
    for _ in 0 .. 3 do t.Dev.Receive(rxFrame, rxFrame.Length) |> ignore
    let backpressured = t.Dev.Receive(rxFrame, rxFrame.Length) = 0
    check "E3000 RX ring full enters backpressure" backpressured
    let readyBefore = t.Host.RxReadyCalls
    t.W8 rtlChipCmd (uint32 (chipCmdStopReq ||| chipCmdTxEnb ||| chipCmdRxEnb))
    check "E3000 StopReq clears rxWaiting and calls RxReady" (t.Dev.CanReceive && t.Host.RxReadyCalls > readyBefore)
    let sentAtStop = t.Host.Sent.Count
    Array.blit txFrame 0 m bufBase txFrame.Length
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txFrame.Length)
    t.W16 rtlTxPoll 1u
    t.Clock.Advance 1_000_000L
    check "E3000 StopReq halts TX even with TxEnb set" (t.Host.Sent.Count = sentAtStop)
    // ChipCmd.Reset recovers cleanly and resets ring indices
    t.W8 rtlChipCmd (uint32 chipCmdReset)
    t.Clock.Advance 100_000L
    check "E3000 reset completes" (t.R8 rtlChipCmd &&& uint32 chipCmdReset = 0u)
    setupRings t 4
    Array.blit txFrame 0 m bufBase txFrame.Length
    put32 m (txRing + 4) 0u
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txFrame.Length)
    t.W16 rtlTxPoll 1u
    t.Clock.Advance 1_000_000L
    check "E3000 TX resumes after MAC reset" (t.Host.Sent.Count = sentAtStop + 1)
    // DeviceReset cancels pending counter dump timer (no stale DMA with BME off)
    let counterAddr = 0x300000
    put32 m counterAddr 0xDEADBEEFu
    t.W32 rtlCounterAddrHigh 0u
    t.W32 rtlCounterAddrLow (uint32 (counterAddr ||| counterDump))
    t.Dev.DeviceReset()
    t.Clock.Advance 100_000L
    check "E3000 DeviceReset cancels pending counter dump" (get32 m counterAddr = 0xDEADBEEFu)
    check "E3000 no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

let etherCrc (addr: byte[]) =
    let mutable crc = 0xFFFFFFFFu
    for i in 0 .. 5 do
        let mutable b = uint32 addr.[i]
        for _ in 0 .. 7 do
            let fb = ((crc >>> 31) ^^^ b) &&& 1u
            crc <- crc <<< 1
            if fb <> 0u then crc <- crc ^^^ 0x04C11DB7u
            b <- b >>> 1
    crc

let swab32 (v: uint32) =
    ((v &&& 0xFFu) <<< 24) ||| ((v &&& 0xFF00u) <<< 8) ||| ((v >>> 8) &&& 0xFF00u) ||| ((v >>> 24) &&& 0xFFu)

/// BMCR soft reset clears partner/negotiation status and re-negotiates cleanly.
let phyResetAndPartnerEdges () =
    for devArgs, expectedMbps, is2500 in [ [||], 2500, true; [| "--device-id"; "0x8168" |], 1000, false ] do
        let label = if is2500 then "E3000/8125B" else "8168H"
        let t = Dut devArgs
        t.Clock.Advance 4_000_000_000L
        let upBits = uint32 (phyStsLink ||| (if is2500 then phySts2500 else phySts1000) ||| phyStsFullDup)
        check $"{label} link up at {expectedMbps} before PHY reset" (t.R16 rtlPhyStatus &&& upBits = upBits)
        check $"{label} ANLPAR/GBSR non-zero before PHY reset"
            (t.PhyR phyOcpAnlpar <> 0 && t.PhyR phyOcpGbsr &&& miiGbsr1000Fd <> 0)
        // Soft reset: BMCR reset bit visible during reset, partner state cleared
        t.PhyW phyOcpBmcr ((1 <<< miiBmcrResetBit) ||| miiBmcrAnEnable)
        // Immediately after PhyW (20 us < 2 ms PhyResetNs) link is down and partner regs cleared
        check $"{label} PHY reset drops link and clears ANLPAR/GBSR/10GBT"
            (t.R16 rtlPhyStatus &&& uint32 phyStsLink = 0u &&
             t.PhyR phyOcpAnlpar = 0 &&
             t.PhyR phyOcpGbsr = 0 &&
             t.PhyR phyOcp10gbtStat = 0 &&
             t.PhyR phyOcpBmsr &&& miiBmsrLink = 0)
        // Advance past PhyResetNs + AutonegNs -> self-clears and re-negotiates
        t.Clock.Advance 4_000_000_000L
        check $"{label} PHY reset self-clears and restores {expectedMbps}/full"
            (t.PhyR phyOcpBmcr &&& (1 <<< miiBmcrResetBit) = 0 &&
             t.R16 rtlPhyStatus &&& upBits = upBits &&
             t.PhyR phyOcpAnlpar <> 0 &&
             (not is2500 || t.PhyR phyOcp10gbtStat &&& an10gbtLp2500 <> 0))
        // Soft reset with PDOWN stays powered down until PDOWN cleared
        t.PhyW phyOcpBmcr ((1 <<< miiBmcrResetBit) ||| miiBmcrPowerDown)
        t.Clock.Advance 4_000_000_000L
        check $"{label} PHY reset with PDOWN stays down"
            (t.R16 rtlPhyStatus &&& uint32 phyStsLink = 0u &&
             t.PhyR phyOcpBmcr &&& miiBmcrPowerDown <> 0)
        t.PhyW phyOcpBmcr (miiBmcrAnEnable ||| miiBmcrAnRestart)
        t.Clock.Advance 4_000_000_000L
        check $"{label} clearing PDOWN restores {expectedMbps}/full" (t.R16 rtlPhyStatus &&& upBits = upBits)
        check $"{label} PHY reset test no lint" t.Lint.IsEmpty

/// Multicast hash filter uses Linux r8169 swab32 word-swapped MAR0..7 layout.
let multicastHashFilter () =
    let t = link 2
    setupRings t 8
    let m = t.Host.Mem
    // Find one multicast MAC in bucket w=0 (bit_nr < 32) and one in w=1 (bit_nr >= 32)
    let findMc wantW =
        let mutable found = [||]
        let mutable k = 1
        while found.Length = 0 && k < 255 do
            let addr = [| 0x01uy; 0x00uy; 0x5Euy; 0x00uy; 0x00uy; byte k |]
            let bitNr = int (etherCrc addr >>> 26)
            if bitNr / 32 = wantW then found <- addr
            k <- k + 1
        found
    let mc0 = findMc 0
    let mc1 = findMc 1
    check "found multicast MACs in both MAR buckets" (mc0.Length = 6 && mc1.Length = 6)
    let setMarFor (addr: byte[]) (swapped: bool) =
        let bitNr = int (etherCrc addr >>> 26)
        let f0 = if bitNr < 32 then 1u <<< bitNr else 0u
        let f1 = if bitNr >= 32 then 1u <<< (bitNr - 32) else 0u
        if swapped then
            t.W32 rtlMar0 (swab32 f1)
            t.W32 (rtlMar0 + 4) (swab32 f0)
        else
            t.W32 rtlMar0 f0
            t.W32 (rtlMar0 + 4) f1
    let src = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let mkMc dst =
        let f = udpFrame dst 64
        Array.blit src 0 f 6 6
        f.[24] <- 0uy; f.[25] <- 0uy
        put16be f 24 (inetChecksum f 14 20)
        f
    let f0 = mkMc mc0
    let f1 = mkMc mc1
    let baseRxCfg = uint32 (rxFetchDflt8125 ||| rxDmaBurst ||| rxAcceptMyPhys ||| rxAcceptMulticast ||| rxAcceptBroadcast)
    t.W32 rtlRxConfig baseRxCfg
    // 1. MAR = 0 drops multicast
    t.W32 rtlMar0 0u
    t.W32 (rtlMar0 + 4) 0u
    let rxBefore = t.Dev.FramesReceived
    t.Dev.Receive(f0, f0.Length) |> ignore
    t.Dev.Receive(f1, f1.Length) |> ignore
    check "multicast dropped when MAR=0" (t.Dev.FramesReceived = rxBefore)
    // 2. Unswapped MAR misses both buckets
    setMarFor mc0 false
    t.Dev.Receive(f0, f0.Length) |> ignore
    setMarFor mc1 false
    t.Dev.Receive(f1, f1.Length) |> ignore
    check "multicast dropped with unswapped MAR" (t.Dev.FramesReceived = rxBefore)
    // 3. Swapped MAR accepts mc0 in bucket w=0 with rxMar, drops mc1
    setMarFor mc0 true
    t.Dev.Receive(f0, f0.Length) |> ignore
    t.Dev.Receive(f1, f1.Length) |> ignore
    check "multicast w=0 accepted with rxMar, w=1 dropped"
        (t.Dev.FramesReceived = rxBefore + 1L && (get32 m rxRing &&& uint32 rxMar) <> 0u)
    // 4. Swapped MAR accepts mc1 in bucket w=1 with rxMar, drops mc0
    setMarFor mc1 true
    t.Dev.Receive(f0, f0.Length) |> ignore
    t.Dev.Receive(f1, f1.Length) |> ignore
    check "multicast w=1 accepted with rxMar, w=0 dropped"
        (t.Dev.FramesReceived = rxBefore + 2L && (get32 m (rxRing + 16) &&& uint32 rxMar) <> 0u)
    // 5. Promiscuous accepts multicast even with MAR=0
    t.W32 rtlMar0 0u
    t.W32 (rtlMar0 + 4) 0u
    t.W32 rtlRxConfig (baseRxCfg ||| uint32 rxAcceptAllPhys)
    t.Dev.Receive(f0, f0.Length) |> ignore
    check "promiscuous accepts multicast with MAR=0" (t.Dev.FramesReceived = rxBefore + 3L)
    // 6. Clearing rxAcceptMulticast drops even with MAR=all-ones
    t.W32 rtlMar0 0xFFFFFFFFu
    t.W32 (rtlMar0 + 4) 0xFFFFFFFFu
    t.W32 rtlRxConfig (baseRxCfg &&& ~~~(uint32 rxAcceptMulticast))
    t.Dev.Receive(f0, f0.Length) |> ignore
    check "clearing rxAcceptMulticast drops even with MAR=all-ones" (t.Dev.FramesReceived = rxBefore + 3L)
    check "multicast filter test no lint" t.Lint.IsEmpty

/// RxMaxSize (0xDA) drops oversize/jumbo frames unless rxAcceptErr (AER) is set,
/// in which case it truncates and marks RxRES | RxRWT and raises IntRxErr.
let rxJumboAndOversize () =
    let t = Dut [| "--device-id"; "0x3000"; "--revision"; "0x06"; "--subsys"; "1028:0cd6" |]
    t.Clock.Advance 4_000_000_000L
    setupRings t 4
    let m = t.Host.Mem
    t.W16 rtlRxMaxSize 1522u // 1518 (max VLAN Ethernet) + 4-byte FCS
    let baseRxCfg = uint32 (rxFetchDflt8125 ||| rxDmaBurst ||| rxAcceptMyPhys ||| rxAcceptBroadcast)
    t.W32 rtlRxConfig baseRxCfg
    t.W32 rtlIntrMask (uint32 (intRxOk ||| intRxErr ||| intRxDescUnavail))
    t.W32 rtlIntrStatus 0xFFFFFFFFu
    let dst = mac
    let src = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let mkOversize n =
        let f = Array.zeroCreate<byte> n
        Array.blit dst 0 f 0 6
        Array.blit src 0 f 6 6
        put16be f 12 0x0800
        f.[14] <- 0x45uy
        f
    let dumpRxErrors () =
        let cAddr = 0x310000
        put32 m (cAddr + 24) 0xFFFFFFFFu
        t.W32 rtlCounterAddrHigh 0u
        t.W32 rtlCounterAddrLow (uint32 (cAddr ||| counterDump))
        t.Clock.Advance 10_000L
        get32 m (cAddr + 24)
    // 1. Oversize (1600 + 4 FCS = 1604 > 1522) dropped when AER=0
    let big = mkOversize 1600
    let rxBefore = t.Dev.FramesReceived
    t.Dev.Receive(big, big.Length) |> ignore
    check "oversize dropped when rxAcceptErr=0"
        (t.Dev.FramesReceived = rxBefore && (get32 m rxRing &&& (1u <<< 31)) <> 0u)
    check "oversize increments tally cRxErrors" (dumpRxErrors () = 1u)
    // 2. Oversize delivered with RxRES | RxRWT and truncated to 1522 when AER=1
    t.W32 rtlRxConfig (baseRxCfg ||| uint32 rxAcceptErr)
    t.W32 rtlIntrStatus 0xFFFFFFFFu
    t.Dev.Receive(big, big.Length) |> ignore
    let o1 = get32 m rxRing
    let errMask = uint32 (rxRes ||| rxRwt)
    check "oversize with AER sets RxRES|RxRWT, truncates to RxMaxSize, raises IntRxErr"
        ((o1 &&& (1u <<< 31)) = 0u &&
         (o1 &&& errMask) = errMask &&
         int (o1 &&& uint32 rxLenMask) = 1522 &&
         (t.R32 rtlIntrStatus &&& uint32 intRxErr) <> 0u &&
         t.Dev.FramesReceived = rxBefore)
    check "oversize with AER increments tally cRxErrors" (dumpRxErrors () = 2u)
    // 3. Normal 1518-byte frame (1518 + 4 FCS = 1522 <= 1522) accepted cleanly without errors
    let okFrame = mkOversize 1518
    t.W32 rtlIntrStatus 0xFFFFFFFFu
    t.Dev.Receive(okFrame, okFrame.Length) |> ignore
    let o1Ok = get32 m (rxRing + 16)
    check "1518-byte frame (1522 w/ FCS) accepted cleanly"
        ((o1Ok &&& (1u <<< 31)) = 0u &&
         (o1Ok &&& errMask) = 0u &&
         int (o1Ok &&& uint32 rxLenMask) = 1522 &&
         (t.R32 rtlIntrStatus &&& uint32 intRxOk) <> 0u &&
         t.Dev.FramesReceived = rxBefore + 1L)
    check "rxJumboAndOversize no lint" t.Lint.IsEmpty

/// TX stall recovery across repeated mid-transfer link flaps + ChipCmd.Reset
/// cancels pending CounterDump timers cleanly.
let txStallRecoveryUnderMidFlap () =
    let t = Dut [| "--device-id"; "0x3000"; "--revision"; "0x06"; "--subsys"; "1028:0cd6" |]
    t.Clock.Advance 4_000_000_000L
    setupRings t 4
    let m = t.Host.Mem
    let dst = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let txF = udpFrame dst 64
    let rxF = udpFrame mac 64
    Array.blit dst 0 rxF 6 6
    rxF.[24] <- 0uy; rxF.[25] <- 0uy
    put16be rxF 24 (inetChecksum rxF 14 20)
    // Stage a TX descriptor with OWN=1 without ringing TxPoll (simulates stalled TX queue)
    Array.blit txF 0 m bufBase txF.Length
    put32 m (txRing + 4) 0u
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txF.Length)
    // Flap link 3 times while descriptor remains stalled
    let mutable flapDownUp = true
    for _ in 1 .. 3 do
        t.Dev.BackendLinkChanged false
        if t.R16 rtlPhyStatus &&& uint32 phyStsLink <> 0u then flapDownUp <- false
        t.Dev.BackendLinkChanged true
        t.Clock.Advance 4_000_000_000L
        if t.R16 rtlPhyStatus &&& uint32 (phyStsLink ||| phySts2500) <> uint32 (phyStsLink ||| phySts2500) then flapDownUp <- false
    check "E3000 link flaps settle cleanly while TX stalled" flapDownUp
    check "E3000 stalled descriptor still unconsumed before recovery" ((get32 m txRing &&& (1u <<< 31)) <> 0u && t.Host.Sent.Count = 0)
    // Queue a CounterDump right before ChipCmd.Reset: reset must cancel it and clear command bits
    let cAddr = 0x320000
    put32 m cAddr 0xCAFEBABEu
    t.W32 rtlCounterAddrHigh 0u
    t.W32 rtlCounterAddrLow (uint32 (cAddr ||| counterDump))
    t.W8 rtlChipCmd (uint32 chipCmdReset)
    check "E3000 ChipCmd.Reset clears pending CounterDump bits"
        ((t.R32 rtlCounterAddrLow &&& uint32 (counterDump ||| counterReset)) = 0u)
    t.Clock.Advance 100_000L
    check "E3000 ChipCmd.Reset cancels pending CounterDump DMA" (get32 m cAddr = 0xCAFEBABEu)
    // Re-initialize rings and confirm TX/RX flow cleanly after recovery
    setupRings t 4
    Array.blit txF 0 m bufBase txF.Length
    put32 m (txRing + 4) 0u
    put64 m (txRing + 8) (uint64 bufBase)
    put32 m txRing ((1u <<< 31) ||| uint32 (descFirstFrag ||| descLastFrag) ||| uint32 txF.Length)
    t.W16 rtlTxPoll 1u
    t.Clock.Advance 1_000_000L
    let rxBefore = t.Dev.FramesReceived
    t.Dev.Receive(rxF, rxF.Length) |> ignore
    check "E3000 TX/RX recover after stalled mid-flap ChipCmd.Reset"
        (t.Host.Sent.Count = 1 && (get32 m txRing &&& (1u <<< 31)) = 0u && t.Dev.FramesReceived = rxBefore + 1L)
    check "E3000 stall recovery test no lint" t.Lint.IsEmpty

[<EntryPoint>]
let main _ =
    probe ()
    link 0 |> ignore
    link 1 |> ignore
    eee ()
    masterSlave ()
    forcedDuplex ()
    datapath ()
    gigabit ()
    killerE3000FlapAndReset ()
    phyResetAndPartnerEdges ()
    multicastHashFilter ()
    rxJumboAndOversize ()
    txStallRecoveryUnderMidFlap ()
    Console.WriteLine(if failures = 0 then "ALL PASS" else $"""{failures} FAILED""")
    if failures = 0 then 0 else 1
