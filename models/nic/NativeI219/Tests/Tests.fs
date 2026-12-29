/// Unit tests for the I219-LM/V model: `dotnet run` (exit 0 = all pass).
module FakeNic.I219.Tests

open System
open System.Collections.Generic
open FakeNic
open FakeNic.Packet

type FakeHost() =
    let mem = Array.zeroCreate<byte> (4 <<< 20)
    member val Vectors = List<int>()
    member val Intx = false with get, set
    member val Mode = 0 with get, set
    member val Sent = List<byte[]>()
    member val Logs = List<string>()
    member val RxReadyCalls = 0 with get, set
    member val FailDmaReadAt : uint64 option = None with get, set
    member _.Mem = mem
    interface INicHost with
        member this.DmaRead(a, b, o, l) =
            match this.FailDmaReadAt with
            | Some bad when bad = a -> false
            | _ when a + uint64 l > uint64 mem.Length -> false
            | _ -> Array.blit mem (int a) b o l; true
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

let mac = [| 0x52uy; 0x54uy; 0x00uy; 0x15uy; 0x6Fuy; 0x07uy |]

type Dut(args: string[]) =
    let clock = ManualClock()
    let host = FakeHost()
    let opts = I219Device.Options(Array.append [| "--hw-lint" |] args)
    let dev = I219Device(opts, host, clock, Some mac)
    do dev.PowerOn()
    member _.Clock = clock
    member _.Host = host
    member _.Dev = dev
    member _.R32(off: int) =
        let b = Array.zeroCreate<byte> 4
        dev.BarRead(uint64 off, b, 4)
        le32 b 0
    member _.W32(off: int, v: uint32) =
        let b = Array.zeroCreate<byte> 4
        put32le b 0 v
        dev.BarWrite(uint64 off, b, 4)
    member this.Mdio(phy: int, reg: int, cmd: uint32) =
        this.W32(0x20, cmd ||| (uint32 phy <<< 21) ||| (uint32 reg <<< 16))
        clock.Advance 1_000_000L
        this.R32(0x20)
    member this.PhyR(phy: int, reg: int) = int (this.Mdio(phy, reg, 0x08000000u) &&& 0xFFFFu)
    member this.PhyW(phy: int, reg: int, v: int) = this.Mdio(phy, reg, 0x04000000u ||| uint32 (v &&& 0xFFFF)) |> ignore
    member this.AcquireSwFlag() = this.W32(0xF00, this.R32(0xF00) ||| 0x20u)
    member this.ReleaseSwFlag() = this.W32(0xF00, this.R32(0xF00) &&& ~~~0x20u)
    member this.MeWake() =
        this.W32(0x5B50, 0x1000u)
        this.W32(0x5B50, 0u)
    member this.GlobalReset(phy: bool) =
        this.AcquireSwFlag()
        this.W32(0x00, if phy then 0x84000000u else 0x04000000u)
        clock.Advance 20_000_000L
    member _.Lint = host.Logs |> Seq.filter (fun l -> l.Contains "HWLINT") |> List.ofSeq

let put64le (m: byte[]) (a: int) (v: uint64) = for i in 0 .. 7 do m.[a + i] <- byte (v >>> (8 * i))
let le16 (m: byte[]) (a: int) = uint16 m.[a] ||| (uint16 m.[a + 1] <<< 8)

let txRing = 0x10000
let rxRing = 0x20000
let txBufBase = 0x100000
let rxBufBase = 0x200000
let ringLen = 128

let setupRings (t: Dut) =
    let m = t.Host.Mem
    Array.fill m txRing (ringLen * 16) 0uy
    Array.fill m rxRing (ringLen * 16) 0uy
    for i in 0 .. ringLen - 1 do
        put64le m (rxRing + i * 16) (uint64 (rxBufBase + i * 2048))
    t.W32(0xF28, t.R32(0xF28) ||| 0x10000u)
    t.W32(0x3840, (t.R32(0x3840) &&& ~~~0x30000000u) ||| 0x20000000u)
    t.W32(0x5BBC, t.R32(0x5BBC) ||| 0x2000u)
    t.W32(0x5008, t.R32(0x5008) &&& ~~~0x8000u)
    t.W32(0x2800, uint32 rxRing)
    t.W32(0x2804, 0u)
    t.W32(0x2808, uint32 (ringLen * 16))
    t.W32(0x2810, 0u)
    t.W32(0x2818, uint32 (ringLen - 1))
    t.W32(0x3800, uint32 txRing)
    t.W32(0x3804, 0u)
    t.W32(0x3808, uint32 (ringLen * 16))
    t.W32(0x3810, 0u)
    t.W32(0x3818, 0u)
    t.W32(0x400, 0x0100000Au ||| (15u <<< 4) ||| (63u <<< 12))
    t.W32(0x100, 0x04008002u)

let makeFrame (dst: byte[]) (src: byte[]) (payloadLen: int) =
    let f = Array.zeroCreate<byte> (14 + payloadLen)
    Array.blit dst 0 f 0 6
    Array.blit src 0 f 6 6
    put16be f 12 0x0800
    for i in 0 .. payloadLen - 1 do f.[14 + i] <- byte i
    f

let flashAndChecksum () =
    let t = Dut [| "--device-id"; "0x156f" |]
    t.MeWake()
    t.GlobalReset true
    let readDword addr =
        t.W32(0xE008, uint32 addr)
        t.W32(0xE004, 0x03010007u) // FDBC=3 (4 bytes), FCYCLE=0 (read), FGO=1, W1C low bits
        t.R32(0xE004), t.R32(0xE010)
    let mutable sum = 0
    for w in 0 .. 31 do
        let st, d = readDword (w * 4)
        if st &&& 3u <> 1u then failures <- failures + 1
        sum <- sum + int (d &&& 0xFFFFu) + int ((d >>> 16) &&& 0xFFFFu)
    check "I219-LM flash 64-word checksum == 0xBABA" ((sum &&& 0xFFFF) = 0xBABA)
    let _, sigD = readDword 0x24
    check "I219-LM flash word 0x13 signature == 0x8000" (((sigD >>> 16) &&& 0xFFFFu) = 0x8000u)
    // Reject non-zero high FCYCLE bits (0x00080000) and high FDBC bits (0x04000000)
    t.W32(0xE008, 0u)
    t.W32(0xE004, 0x03090007u) // FCYCLE=4 (bit 19)
    check "I219 flash rejects FCYCLE high bit with FCERR" (t.R32(0xE004) &&& 3u = 3u)
    t.W32(0xE004, 0x07010007u) // FDBC=7 (bit 26)
    check "I219 flash rejects FDBC high bit with FCERR" (t.R32(0xE004) &&& 3u = 3u)
    check "I219-LM flash RAR0 matches MAC" (t.R32(0x5400) = le32 mac 0 && (t.R32(0x5404) &&& 0x8000FFFFu) = (0x80000000u ||| uint32 (le16 mac 4)))
    check "I219-LM flash no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

let mdioAndSwflag () =
    let t = Dut [| "--device-id"; "0x1570" |]
    t.GlobalReset true
    check "I219-V reset clears spurious ICR.LSC" (t.R32(0xC0) = 0u)
    t.AcquireSwFlag()
    check "I219-V PHY2 ID1/ID2" (t.PhyR(2, 2) = 0x0154 && t.PhyR(2, 3) = 0x00A2)
    t.PhyW(1, 31, 769 <<< 5)
    check "I219-V PHY1 page select" (t.PhyR(1, 31) = (769 <<< 5))
    t.Clock.Advance 4_000_000_000L
    check "I219-V link up 1000/full" (t.R32(0x08) &&& 0x83u = 0x83u)
    let b0 = t.PhyR(2, 1)
    let b1 = t.PhyR(2, 1)
    check "I219-V BMSR latched low then up" (b0 &&& 4 = 0 && b1 &&& 4 <> 0)
    // Verify MDIC-without-SWFLAG triggers HWLINT and error bit
    t.ReleaseSwFlag()
    let errNoSw = t.Mdio(2, 2, 0x08000000u)
    check "I219 MDIC without SWFLAG sets ERR" (errNoSw &&& 0x40000000u <> 0u)
    // Verify MDIC-while-busy triggers HWLINT
    t.AcquireSwFlag()
    t.W32(0x20, 0x08000000u ||| (2u <<< 21) ||| (2u <<< 16))
    t.W32(0x20, 0x08000000u ||| (2u <<< 21) ||| (3u <<< 16))
    t.Clock.Advance 1_000_000L
    check "I219 catches MDIC without SWFLAG and MDIC busy"
        ((t.Lint |> List.exists (fun l -> l.Contains "SWFLAG")) &&
         (t.Lint |> List.exists (fun l -> l.Contains "busy")))

let flapWrapFlushAndDmaError () =
    let t = Dut [| "--device-id"; "0x156f" |]
    t.MeWake()
    t.GlobalReset true
    setupRings t
    t.Clock.Advance 4_000_000_000L
    check "I219-LM link up before flap test" (t.R32(0x08) &&& 0x83u = 0x83u)
    let m = t.Host.Mem
    let dst = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let txF = makeFrame dst mac 60
    let rxF = makeFrame mac dst 60
    // Wrap TX ring completely (> 128 packets)
    for i in 0 .. 140 do
        let h = int (t.R32(0x3818))
        Array.blit txF 0 m (txBufBase + h * 2048) txF.Length
        put64le m (txRing + h * 16) (uint64 (txBufBase + h * 2048))
        put32le m (txRing + h * 16 + 8) (0x0B000000u ||| uint32 txF.Length)
        put32le m (txRing + h * 16 + 12) 0u
        t.W32(0x3818, uint32 ((h + 1) % ringLen))
    check "I219-LM TX ring wrap sent 141 frames" (t.Host.Sent.Count = 141)
    // Backpressure on RX ring -> cable pull clears waiting and calls RxReady
    for _ in 0 .. ringLen - 2 do t.Dev.Receive(rxF, rxF.Length) |> ignore
    let bp = t.Dev.Receive(rxF, rxF.Length)
    check "I219-LM RX ring full enters backpressure" (bp = 0 && not t.Dev.CanReceive)
    let readyBefore = t.Host.RxReadyCalls
    t.Dev.BackendLinkChanged false
    check "I219-LM link down clears waiting and calls RxReady" (t.Dev.CanReceive && t.Host.RxReadyCalls > readyBefore)
    // Replug and repeat 5 flap cycles with flush + MAC reset
    let mutable flapOk = true
    t.W32(0x2818, uint32 ((int (t.R32(0x2810)) + ringLen - 1) % ringLen))
    for _ in 1 .. 5 do
        t.Dev.BackendLinkChanged false
        if t.R32(0x08) &&& 2u <> 0u then flapOk <- false
        t.Dev.BackendLinkChanged true
        t.Clock.Advance 4_000_000_000L
        if t.R32(0x08) &&& 0x83u <> 0x83u then flapOk <- false
        let h = int (t.R32(0x3818))
        let sentBefore = t.Host.Sent.Count
        Array.blit txF 0 m (txBufBase + h * 2048) txF.Length
        put64le m (txRing + h * 16) (uint64 (txBufBase + h * 2048))
        put32le m (txRing + h * 16 + 8) (0x0B000000u ||| uint32 txF.Length)
        put32le m (txRing + h * 16 + 12) 0u
        t.W32(0x3818, uint32 ((h + 1) % ringLen))
        if t.Host.Sent.Count <> sentBefore + 1 then flapOk <- false
        let nRx = t.Dev.Receive(rxF, rxF.Length)
        if nRx <> rxF.Length then flapOk <- false
        t.W32(0x2818, uint32 ((int (t.R32(0x2810)) + ringLen - 1) % ringLen))
    check "I219-LM 5 cable flap cycles recover TX/RX cleanly" flapOk
    // Non-EOP flush descriptor clears NeedsFlush and stale partial txLen
    let hPartial = int (t.R32(0x3818))
    Array.blit txF 0 m (txBufBase + hPartial * 2048) 32
    put64le m (txRing + hPartial * 16) (uint64 (txBufBase + hPartial * 2048))
    put32le m (txRing + hPartial * 16 + 8) 0x0A000020u // non-EOP partial chunk
    put32le m (txRing + hPartial * 16 + 12) 0u
    t.W32(0x3818, uint32 ((hPartial + 1) % ringLen))
    let hFlush = int (t.R32(0x3818))
    put64le m (txRing + hFlush * 16) (uint64 txRing)
    put32le m (txRing + hFlush * 16 + 8) 0x02000200u
    put32le m (txRing + hFlush * 16 + 12) 0u
    t.W32(0x3818, uint32 ((hFlush + 1) % ringLen))
    check "I219-LM flush clears NeedsFlush" (not t.Dev.Pci.NeedsFlush)
    t.GlobalReset false
    check "I219-LM MAC reset after flush has no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

let txDmaReadFailureNoStaleAdvance () =
    let t = Dut [| "--device-id"; "0x156f" |]
    t.MeWake()
    t.GlobalReset true
    setupRings t
    t.Clock.Advance 4_000_000_000L
    let m = t.Host.Mem
    let dst = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let txF = makeFrame dst mac 60
    // Slot 0 succeeds with RS=1 (leaves RS set in internal txd buffer)
    Array.blit txF 0 m txBufBase txF.Length
    put64le m txRing (uint64 txBufBase)
    put32le m (txRing + 8) (0x0B000000u ||| uint32 txF.Length)
    put32le m (txRing + 12) 0u
    // Slot 1 fails descriptor DMA read; slot 1 status byte MUST stay 0 and TDH MUST stay 1 (not 2)
    put32le m (txRing + 16 + 12) 0u
    t.Host.FailDmaReadAt <- Some (uint64 (txRing + 16))
    t.W32(0x3818, 2u)
    t.Host.FailDmaReadAt <- None
    check "I219 TX DMA read failure leaves TDH at failed slot" (t.R32(0x3810) = 1u)
    check "I219 TX DMA read failure does not write stale DD" (m.[txRing + 16 + 12] = 0uy)

let resetUnblocksWaitingAndGio () =
    let t = Dut [| "--device-id"; "0x156f" |]
    t.MeWake()
    t.GlobalReset true
    setupRings t
    t.Clock.Advance 4_000_000_000L
    let dst = [| 0x52uy; 0x55uy; 10uy; 0uy; 2uy; 2uy |]
    let rxF = makeFrame mac dst 60
    // Set GIO_MASTER_DISABLE (bit 2) so receive stalls with waiting=true
    t.W32(0x00, t.R32(0x00) ||| 4u)
    let stalled = t.Dev.Receive(rxF, rxF.Length)
    check "I219 GIO_MASTER_DISABLE pauses RX" (stalled = 0 && not t.Dev.CanReceive)
    let ready0 = t.Host.RxReadyCalls
    t.W32(0x00, t.R32(0x00) &&& ~~~4u)
    check "I219 clearing GIO_MASTER_DISABLE wakes RX" (t.Dev.CanReceive && t.Host.RxReadyCalls > ready0)
    // Enter waiting again, then flush + reset must wake RX
    t.W32(0x00, t.R32(0x00) ||| 4u)
    t.Dev.Receive(rxF, rxF.Length) |> ignore
    let ready1 = t.Host.RxReadyCalls
    t.GlobalReset false
    check "I219 reset clears waiting and calls RxReady" (t.Dev.CanReceive && t.Host.RxReadyCalls > ready1)
    check "I219 reset leaves ICR=0" (t.R32(0xC0) = 0u)

let badChecksumAndBankSelection () =
    let readDword (t: Dut) addr =
        t.W32(0xE008, uint32 addr)
        t.W32(0xE004, 0x03010007u)
        t.R32(0xE004), t.R32(0xE010)
    // Mirrors drivers/network/e1000.fs pchValidateBank + stationAddress logic
    let validateBank (t: Dut) bankBase =
        let stSig, sigD = readDword t (bankBase + 0x24)
        if stSig &&& 3u <> 1u || ((sigD >>> 16) &&& 0xC000u) <> 0x8000u then None
        else
            let mutable ok = true
            let mutable sum = 0
            let mutable w0, w1, w2 = 0u, 0u, 0u
            let mutable i = 0
            while ok && i < 32 do
                let st, d = readDword t (bankBase + i * 4)
                if st &&& 3u <> 1u then ok <- false
                else
                    let lo = d &&& 0xFFFFu
                    let hi = (d >>> 16) &&& 0xFFFFu
                    if i = 0 then w0 <- lo; w1 <- hi
                    elif i = 1 then w2 <- lo
                    sum <- (sum + int lo + int hi) &&& 0xFFFF
                    i <- i + 1
            let lo = w0 ||| (w1 <<< 16)
            if ok && sum = 0xBABA && (lo &&& 1u) = 0u && (lo ||| w2) <> 0u then Some (lo, w2)
            else None
    let selectStation (t: Dut) =
        if t.R32(0xE004) &&& 0x4000u = 0u then None
        else
            match validateBank t 0 with
            | Some m -> Some (0, m)
            | None -> validateBank t 0x1000 |> Option.map (fun m -> 1, m)
    // 1. --bad-nvm-checksum must fail validation on both banks
    let tBad = Dut [| "--device-id"; "0x156f"; "--bad-nvm-checksum" |]
    tBad.MeWake()
    tBad.GlobalReset true
    let st0, sig0 = readDword tBad 0x24
    check "I219 --bad-nvm-checksum preserves word 0x13 sig 0x8000" (st0 &&& 3u = 1u && ((sig0 >>> 16) &&& 0xFFFFu) = 0x8000u)
    check "I219 --bad-nvm-checksum rejected by bank validation" (selectStation tBad = None)
    // 2. Bank 0 invalid signature (0xC000 in-progress), Bank 1 valid -> select Bank 1 + autoRead loads Bank 1
    let mac1 = [| 0x52uy; 0x54uy; 0x00uy; 0x15uy; 0x6Fuy; 0x11uy |]
    let tBank = Dut [| "--device-id"; "0x156f" |]
    tBank.MeWake()
    tBank.Dev.WriteFlashForTest(0, mac, 0xC000us, false)
    tBank.Dev.WriteFlashForTest(1, mac1, 0x8000us, false)
    tBank.GlobalReset true
    check "I219 autoRead falls back to bank 1 when bank 0 sig invalid"
        (tBank.R32(0x5400) = le32 mac1 0 && (tBank.R32(0x5404) &&& 0x8000FFFFu) = (0x80000000u ||| uint32 (le16 mac1 4)))
    check "I219 bank selection picks bank 1 MAC when bank 0 sig invalid"
        (selectStation tBank = Some (1, (le32 mac1 0, uint32 (le16 mac1 4))))
    // 3. Bank 0 valid sig + bad checksum, Bank 1 valid -> fallback to Bank 1
    tBank.Dev.WriteFlashForTest(0, mac, 0x8000us, true)
    tBank.Dev.WriteFlashForTest(1, mac1, 0x8000us, false)
    check "I219 bank selection falls back to bank 1 on bank 0 bad checksum"
        (selectStation tBank = Some (1, (le32 mac1 0, uint32 (le16 mac1 4))))
    // 4. Both banks invalid signature -> autoRead clears RAR0.AV and validation rejects
    tBank.Dev.ClearFlashForTest 0
    tBank.Dev.ClearFlashForTest 1
    tBank.GlobalReset true
    check "I219 autoRead clears RAR0.AV when neither bank has valid sig" (tBank.R32(0x5404) &&& 0x80000000u = 0u)
    check "I219 corrupt flash in both banks rejected" (selectStation tBank = None)
    // 5. Out-of-bounds flash read sets FCERR | FDONE
    let stOob, _ = readDword tBank 0x2000
    check "I219 flash rejects out-of-bounds address with FCERR" (stOob &&& 3u = 3u)
    check "I219 flash bank tests no lint" (tBad.Lint.IsEmpty && tBank.Lint.IsEmpty)

let swflagPhyPagesFlowAndDctl () =
    let t = Dut [| "--device-id"; "0x1570" |]
    t.GlobalReset true
    // 1. SWFLAG contention: simulate ME holding SWFLAG (0x20) + another EXTCNF_CTRL bit (0x100)
    t.W32(0xF00, 0x120u)
    let tryAcquireContended (maxPolls: int) =
        let mutable i = 0
        let mutable acquired = false
        while not acquired && i < maxPolls do
            if t.R32(0xF00) &&& 0x20u = 0u then
                t.W32(0xF00, t.R32(0xF00) ||| 0x20u)
                acquired <- t.R32(0xF00) &&& 0x20u <> 0u
            i <- i + 1
        acquired
    check "I219 SWFLAG contention times out without stealing flag"
        (not (tryAcquireContended 5) && t.R32(0xF00) = 0x120u)
    t.W32(0xF00, 0x100u)
    check "I219 SWFLAG re-acquired cleanly after release preserves EXTCNF bits"
        (tryAcquireContended 5 && t.R32(0xF00) = 0x120u)
    // 2. PHY page select isolation across PCH port pages 0, 769, 770, 772, 779
    t.PhyW(1, 31, (769 <<< 5) ||| 0x1F) // low 5 bits must be masked
    check "I219 PHY page select masks low 5 bits" (t.PhyR(1, 31) = (769 <<< 5))
    t.PhyW(1, 17, 0x1234)
    t.PhyW(1, 31, 770 <<< 5)
    t.PhyW(1, 17, 0x4000)
    t.PhyW(1, 31, 772 <<< 5)
    t.PhyW(1, 28, 250)
    t.PhyW(1, 31, 779 <<< 5)
    t.PhyW(1, 16, 0x0001)
    t.PhyW(1, 31, 769 <<< 5)
    let p769 = t.PhyR(1, 17)
    t.PhyW(1, 31, 770 <<< 5)
    let p770 = t.PhyR(1, 17)
    t.PhyW(1, 31, 772 <<< 5)
    let p772 = t.PhyR(1, 28)
    t.PhyW(1, 31, 779 <<< 5)
    let p779 = t.PhyR(1, 16)
    check "I219 PHY port pages remain isolated" (p769 = 0x1234 && p770 = 0x4000 && p772 = 250 && p779 = 1)
    t.PhyW(2, 0, 0x8000) // PHY reset clears page selector and port registers
    check "I219 PHY soft reset resets page select to 0" (t.PhyR(1, 31) = 0 && t.PhyR(1, 17) = 0)
    // 3. Flow-control registers (FCAL/FCAH/FCT/FCTTV/FCRTL/FCRTH) and CTRL.RFCE/TFCE
    t.W32(0x0028, 0x00C28001u) // FCAL
    t.W32(0x002C, 0x00000100u) // FCAH
    t.W32(0x0030, 0x00008808u) // FCT
    t.W32(0x0170, 0x0000FFFFu) // FCTTV
    t.W32(0x2160, 0x80001000u) // FCRTL
    t.W32(0x2168, 0x00002000u) // FCRTH
    check "I219 flow-control registers read back cleanly"
        (t.R32(0x0028) = 0x00C28001u && t.R32(0x002C) = 0x00000100u &&
         t.R32(0x0030) = 0x00008808u && t.R32(0x0170) = 0x0000FFFFu &&
         t.R32(0x2160) = 0x80001000u && t.R32(0x2168) = 0x00002000u)
    t.W32(0x00, t.R32(0x00) &&& ~~~0x18000000u)
    check "I219 CTRL.RFCE/TFCE clear cleanly" (t.R32(0x00) &&& 0x18000000u = 0u)
    // 4. RXDCTL/TXDCTL descriptor-granularity bits (GRAN + COUNT_DESC + WTHRESH + PTHRESH)
    t.W32(0x2828, 0x0100011Fu) // RXDCTL: GRAN | HTHRESH=1 | PTHRESH=31
    t.W32(0x3828, 0x0141001Fu) // TXDCTL: GRAN | COUNT_DESC | WTHRESH=1 | PTHRESH=31
    t.W32(0x3928, 0x0141001Fu) // TXDCTL(1)
    check "I219 RXDCTL/TXDCTL descriptor granularity preserved"
        (t.R32(0x2828) = 0x0100011Fu && t.R32(0x3828) = 0x0141001Fu && t.R32(0x3928) = 0x0141001Fu)
    check "I219 SWFLAG/PHY/FC/DCTL no lint" t.Lint.IsEmpty
    for l in t.Lint do Console.WriteLine("  " + l)

[<EntryPoint>]
let main _ =
    flashAndChecksum ()
    badChecksumAndBankSelection ()
    mdioAndSwflag ()
    swflagPhyPagesFlowAndDctl ()
    flapWrapFlushAndDmaError ()
    txDmaReadFailureNoStaleAdvance ()
    resetUnblocksWaitingAndGio ()
    Console.WriteLine(if failures = 0 then "ALL PASS" else $"{failures} FAILED")
    if failures = 0 then 0 else 1
