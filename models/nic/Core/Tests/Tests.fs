/// Unit tests for the I226 model: run with `dotnet run` (exit 0 = all pass).
module FakeNic.Tests

open System
open System.Collections.Generic
open FakeNic
open FakeNic.Packet
open IgcRegs

type FakeHost() =
    let mem = Array.zeroCreate<byte> (4 <<< 20)
    member val Vectors = List<int>()
    member val Intx = false with get, set
    member val Mode = 2 with get, set
    member val Sent = List<byte[]>()
    member val Logs = List<string>()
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
        member _.RxReady() = ()
        member _.HasBackend = true
        member _.BackendLinkUp() = true

let mutable failures = 0
let check name cond =
    if cond then printfn "ok   %s" name
    else
        failures <- failures + 1
        printfn "FAIL %s" name

let mac = [| 0x52uy; 0x54uy; 0uy; 0x12uy; 0x34uy; 0x56uy |]

let make (args: string[]) =
    let clock = ManualClock()
    let host = FakeHost()
    let opts = NicOptions.parse (Array.append [| "--hw-lint" |] args)
    let dev = IgcDevice(opts, host, clock, Some mac)
    dev.PowerOn()
    clock, host, dev

let mdicRead (clock: ManualClock) (dev: IgcDevice) (reg: int) =
    dev.Write32(regMdic, uint32 mdicOpRead ||| (uint32 reg <<< 16))
    clock.Advance 50_000L
    let v = dev.Read32 regMdic
    if v &&& uint32 mdicReady = 0u then failwith "MDIC not ready"
    int (v &&& 0xFFFFu)

/// Probe + link: what igc_probe/igc_reset/igc_up need.
let probeAndLink () =
    let clock, host, dev = make [||]
    dev.Write32(regCtrl, dev.Read32 regCtrl ||| uint32 ctrlRst)
    check "AUTO_RD clear right after reset" (dev.Read32 regEecd &&& uint32 eecdAutoRd = 0u)
    clock.Advance 2_000_000L
    check "AUTO_RD set after NVM load" (dev.Read32 regEecd &&& uint32 eecdAutoRd <> 0u)
    let ral, rah = dev.Read32(regRal 0), dev.Read32(regRah 0)
    check "RAL0/RAH0 from NVM = -device mac" (ral = 0x12000054u * 0u + (0x52u ||| (0x54u <<< 8) ||| (0x12u <<< 24)) && (rah &&& 0xFFFFu) = 0x5634u && rah &&& 0x80000000u <> 0u)
    let mutable sum = 0
    for w in 0 .. 0x3F do
        dev.Write32(regEerd, (uint32 w <<< nvmRwAddrShift) ||| uint32 nvmRwStart)
        let v = dev.Read32 regEerd
        sum <- (sum + int (v >>> nvmRwDataShift)) &&& 0xFFFF
    check "NVM checksum 0xBABA" (sum = 0xBABA)
    check "PHY ID1 via MDIC" (mdicRead clock dev 2 = 0x67C9)
    dev.Write32(regIms, uint32 icrLsc)
    host.Mode <- 0
    dev.Write32(regCtrl, dev.Read32 regCtrl ||| uint32 ctrlSlu)
    clock.Advance 3_000_000_000L
    let st = dev.Read32 regStatus
    check "STATUS LU + 2.5G after autoneg" (st &&& uint32 statusLu <> 0u && st &&& uint32 statusSpeed2500 <> 0u && st &&& uint32 statusFd <> 0u)
    check "INTx asserted for LSC" host.Intx
    let icr = dev.Read32 regIcr
    check "ICR has LSC + INT_ASSERTED" (icr &&& uint32 icrLsc <> 0u && icr &&& 0x80000000u <> 0u)
    check "INTx deasserted after ICR read" (not host.Intx)
    check "no lint" dev.Passed

/// igc_diag.c reg_test pattern semantics.
let regTest () =
    let _, _, dev = make [||]
    for v in [ 0x5A5A5A5Au; 0xA5A5A5A5u; 0xFFFFFFFFu; 0u ] do
        dev.Write32(regRdlen 0, v)
        check (sprintf "RDLEN mask %08x" v) (dev.Read32(regRdlen 0) = (v &&& 0x000FFF80u))
        dev.Write32(regRdbal 1, v)
        check (sprintf "RDBAL mask %08x" v) (dev.Read32(regRdbal 1) = (v &&& 0xFFFFFF80u))
        dev.Write32(regRah 3, v)
        check (sprintf "RAH mask %08x" v) (dev.Read32(regRah 3) = (v &&& 0x900FFFFFu))
        dev.Write32(regTipg, v)
        check (sprintf "TIPG mask %08x" v) (dev.Read32 regTipg = (v &&& 0x3FFFFFFFu))
    let s = dev.Read32 regStatus
    dev.Write32(regStatus, s ^^^ 0x6800D3u)
    check "STATUS read-only" (dev.Read32 regStatus = s)

/// Microsoft RSS verification vector.
let toeplitzVector () =
    let key = [| 0x6d;0x5a;0x56;0xda;0x25;0x5b;0x0e;0xc2;0x41;0x67;0x25;0x3d;0x43;0xa3;0x8f;0xb0
                 0xd0;0xca;0x2b;0xcb;0xae;0x7b;0x30;0xb4;0x77;0xcb;0x2d;0xa3;0x80;0x30;0xf2;0x0c
                 0x6a;0x42;0xb7;0x3b;0xbe;0xac;0x01;0xfa |] |> Array.map byte
    let input = [| 66;9;149;187; 161;142;100;80; 0x0a;0xea; 0x06;0xe6 |] |> Array.map byte
    check "Toeplitz MS vector 0x51ccc178" (toeplitz key input = 0x51ccc178u)

let ip4tcp (payload: int) =
    let f = Array.zeroCreate<byte> (54 + payload)
    Array.blit [| 0x52uy; 0x54uy; 0uy; 0x12uy; 0x34uy; 0x56uy |] 0 f 0 6
    Array.blit [| 0x02uy; 0uy; 0uy; 0uy; 0uy; 1uy |] 0 f 6 6
    put16be f 12 0x0800
    f.[14] <- 0x45uy
    put16be f 16 (40 + payload)
    put16be f 18 0x1234
    f.[22] <- 64uy; f.[23] <- 6uy
    Array.blit [| 10uy; 0uy; 2uy; 15uy; 10uy; 0uy; 2uy; 2uy |] 0 f 26 8
    put16be f 34 40000; put16be f 36 80
    put32be f 38 1000u
    f.[46] <- 0x50uy; f.[47] <- 0x19uy        // FIN|PSH|ACK
    for i in 0 .. payload - 1 do f.[54 + i] <- byte (i * 7)
    // pseudo-header seed without length, as Linux does for TSO
    let ph = Array.zeroCreate<byte> 12
    Array.blit f 26 ph 0 8
    ph.[9] <- 6uy
    put16be f 50 (fold (sum16 ph 0 12))
    f

/// TSO through MAC loopback: 3 segments, valid checksums, sequence numbers.
let tsoLoopback () =
    let clock, host, dev = make [||]
    clock.Advance 2_000_000L
    dev.Write32(regCtrl, dev.Read32 regCtrl ||| uint32 ctrlSlu)
    clock.Advance 3_000_000_000L
    let txr, rxr, bufs = 0x10000UL, 0x20000UL, 0x100000UL
    dev.Write32(regTdbal 0, uint32 txr); dev.Write32(regTdlen 0, 256u * 16u)
    dev.Write32(regRdbal 0, uint32 rxr); dev.Write32(regRdlen 0, 256u * 16u)
    dev.Write32(regSrrctl 0, 0x02000002u)
    for i in 0 .. 255 do put32le host.Mem (int rxr + 16 * i) (uint32 (bufs + uint64 (2048 * i)))
    dev.Write32(regRxdctl 0, uint32 rxdctlEnable)
    dev.Write32(regRdt 0, 255u)
    dev.Write32(regRctl, uint32 rctlEn ||| uint32 rctlLbmMac ||| uint32 rctlSecrc ||| uint32 rctlBam)
    dev.Write32(regTxdctl 0, uint32 txdctlEnable)
    dev.Write32(regTctl, dev.Read32 regTctl ||| uint32 tctlEn)
    let pkt = ip4tcp 3000
    let pa = 0x80000
    Array.blit pkt 0 host.Mem pa pkt.Length
    // context descriptor
    let c = int txr
    put32le host.Mem c ((14u <<< txCtxMaclenShift) ||| 20u)
    put32le host.Mem (c + 8) (uint32 txdDtypCtxt ||| uint32 txdCmdDext ||| uint32 txCtxTucmdIpv4 ||| uint32 txCtxTucmdL4tTcp)
    put32le host.Mem (c + 12) ((1000u <<< txCtxMssShift) ||| (20u <<< txCtxL4lenShift))
    // data descriptor
    let d = c + 16
    put32le host.Mem d (uint32 pa); put32le host.Mem (d + 4) 0u
    put32le host.Mem (d + 8) (uint32 txdDtypData ||| uint32 txdCmdDext ||| uint32 txdCmdIfcs ||| uint32 txdCmdEop
                              ||| uint32 txdCmdRs ||| (1u <<< txdCmdTseBit) ||| uint32 pkt.Length)
    put32le host.Mem (d + 12) (uint32 txdPoptsIxsm ||| uint32 txdPoptsTxsm ||| (3000u <<< txdPaylenShift))
    dev.Write32(regRxcsum, uint32 rxcsumIpofl ||| uint32 rxcsumTuofl)
    dev.Write32(regTdt 0, 2u)
    clock.Advance 1_000_000L
    check "TDH advanced" (dev.Read32(regTdh 0) = 2u)
    check "DD written back" (le32 host.Mem (d + 12) &&& 1u <> 0u)
    check "3 segments received" (dev.Read32(regRdh 0) = 3u)
    let mutable ok = true
    for s in 0 .. 2 do
        let wb = int rxr + 16 * s
        let st = le32 host.Mem (wb + 8)
        let len = int (BitConverter.ToUInt16(host.Mem, wb + 12))
        let f = Array.sub host.Mem (int bufs + 2048 * s) len
        let p = parse f len
        let good = st &&& uint32 rxdStatDd <> 0u && st &&& uint32 rxdStatTcpcs <> 0u && st &&& 0xE0000000u = 0u
                   && len = 54 + 1000 && inetChecksum f 14 20 = 0 && verifyL4 f p = Some true
                   && be32 f 38 = 1000u + uint32 (1000 * s) && (f.[47] &&& 0x09uy <> 0uy) = (s = 2)
        if not good then printfn "  segment %d: st=%08x len=%d seq=%d flags=%02x" s st len (be32 f 38) f.[47]
        ok <- ok && good
    check "segments valid (len, IP csum, TCP csum, seq, FIN/PSH last)" ok
    check "no lint" dev.Passed

/// MSI-X: IVAR routes RX queue 1 to vector 2; EIAC auto-clears.
let msix () =
    let clock, host, dev = make [||]
    clock.Advance 2_000_000L
    dev.Write32(regCtrl, dev.Read32 regCtrl ||| uint32 ctrlSlu)
    clock.Advance 3_000_000_000L
    dev.Write32(regGpie, uint32 gpieMsixMode ||| uint32 gpieEiame ||| uint32 gpieNsicr ||| (1u <<< gpiePbaBit))
    dev.Write32(regIvar0, (2u ||| uint32 ivarValid) <<< 16)
    dev.Write32(regEiac, 4u); dev.Write32(regEiam, 4u); dev.Write32(regEims, 4u)
    let rxr, bufs = 0x20000UL, 0x100000UL
    dev.Write32(regRdbal 1, uint32 rxr); dev.Write32(regRdlen 1, 128u * 16u)
    for i in 0 .. 127 do put32le host.Mem (int rxr + 16 * i) (uint32 (bufs + uint64 (2048 * i)))
    dev.Write32(regRxdctl 1, uint32 rxdctlEnable); dev.Write32(regRdt 1, 127u)
    dev.Write32(regMrqc, 1u <<< mrqcDefQShift)
    dev.Write32(regRctl, uint32 rctlEn ||| uint32 rctlSecrc)
    host.Vectors.Clear()
    let f = ip4tcp 100
    check "frame consumed" (dev.Receive(f, f.Length) = f.Length)
    check "vector 2 raised" (List.ofSeq host.Vectors = [ 2 ])
    check "EICR auto-cleared" (dev.Read32 regEicr = 0u)
    check "EIMS auto-masked" (dev.Read32 regEims &&& 4u = 0u)
    dev.Write32(regEims, 4u)
    f.[5] <- 0x99uy
    check "unicast to other MAC filtered" (dev.Receive(f, f.Length) = f.Length && dev.Read32(regRdh 1) = 1u)

[<EntryPoint>]
let main _ =
    for name, t in [ "probe+link", probeAndLink; "reg-test", regTest; "toeplitz", toeplitzVector
                     "tso-loopback", tsoLoopback; "msix", msix ] do
        printfn "== %s" name
        try t ()
        with ex ->
            failures <- failures + 1
            printfn "FAIL %s threw %s" name (ex.ToString())
    printfn "%s (%d failures)" (if failures = 0 then "ALL PASS" else "FAILED") failures
    if failures = 0 then 0 else 1
