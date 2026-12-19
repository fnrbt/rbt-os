/// The PCI bus, MSI/MSI-X, DMA and the virtual clock, with a small IPciDeviceModel: a DMA engine
/// that, 5 us after a doorbell, reads a buffer from bus memory, inverts it, writes it back and raises entry 0.
module PciTests
open System
open HostLayer
open FakeGpu
open Check

type InvertDevice() =
    let regs = Array.zeroCreate<int64> 8         // 0x00 addr, 0x08 len, 0x10 doorbell, 0x18 status, 0x20 dma failures
    let mutable dma = Unchecked.defaultof<IDmaMemory>
    let mutable irq = Unchecked.defaultof<IIrqSink>
    member val Writes = ResizeArray<int * int * uint32>()
    interface IPciDeviceModel with
        member _.VendorId = 0x1AF4us
        member _.DeviceId = 0x10FFus
        member _.ClassCode = 0x018000u
        member _.Bars = [ { Index = 0; Size = 4096UL; Is64 = true; Prefetchable = false } ]
        member _.ConfigRead(off, _) = if off = 0x40 then Some 0xC0FFEEu else None
        member this.ConfigWrite(off, len, v) = this.Writes.Add((off, len, v))
        member _.BarRead(_, off, buf, o, len) =
            let b = BitConverter.GetBytes regs[int off / 8]
            Array.blit b 0 buf o len
        member _.BarWrite(_, off, buf, o, len) =
            let b = Array.zeroCreate<byte> 8
            Array.blit buf o b 0 len
            let r = int off / 8
            regs[r] <- BitConverter.ToInt64(b, 0)
            if r = 2 then
                VirtualClock.schedule (VirtualClock.nowNs () + 5000L) (fun () ->
                    let n = int regs[1]
                    let data = Array.zeroCreate<byte> n
                    if dma.Read(uint64 regs[0], data, 0, n) then
                        dma.Write(uint64 regs[0], Array.map (fun x -> ~~~x) data, 0, n) |> ignore
                        regs[3] <- 1L
                    else regs[4] <- regs[4] + 1L
                    irq.Raise 0) |> ignore
        member _.Attach(d, i) = dma <- d; irq <- i
        member _.DmaMapChanged(_, _, _) = ()
        member _.Start() = ()
        member _.Stop() = ()
        member _.Passed = true

let private cfgAddr dev off = 0x80000000 ||| (dev <<< 11) ||| (off &&& 0xFC)
let private cfgRd dev off = HostMem.portOut 0xCF8 4 (cfgAddr dev off); HostMem.portIn 0xCFC 4
let private cfgWr dev off v = HostMem.portOut 0xCF8 4 (cfgAddr dev off); HostMem.portOut 0xCFC 4 v
let private ecam dev off = HostMem.mmioMap HostPci.EcamPhys 0x100000L + int64 ((dev <<< 15) + off)

/// Spin like a driver poll loop: each step is a pause (100 ns of virtual time).
let private pollUntil (f: unit -> bool) =
    let mutable n = 0
    while not (f ()) && n < 1_000_000 do
        VirtualClock.advance VirtualClock.PauseNs
        n <- n + 1
    f ()

let run () =
    group "PCI config space: 0xCF8/0xCFC, ECAM, BAR sizing, capabilities" (fun () ->
        let model = InvertDevice()
        let f = HostPci.attach 0 3 0 4 model
        eq "empty slot reads all ones" -1 (cfgRd 2 0)
        eq "vendor/device through the ports" 0x10FF1AF4 (cfgRd 3 0)
        eq "same through ECAM" 0x10FF1AF4L (HostMem.read (ecam 3 0) 4 &&& 0xFFFFFFFFL)
        eq "class code" 0x018000 ((cfgRd 3 8) >>> 8)
        let bar0 = cfgRd 3 0x10
        eq "BAR0 is 64-bit memory" 0x4 (bar0 &&& 0xF)
        eq "BAR0 low = placed physical address" (f.BarPhys 0 &&& 0xFFFFFFF0L) (int64 bar0 &&& 0xFFFFFFF0L)
        cfgWr 3 0x10 -1
        eq "sizing BAR0 reads the size mask" (0xFFFFF000 ||| 0x4) (cfgRd 3 0x10)
        cfgWr 3 0x10 bar0
        eq "restoring BAR0 reads it back" bar0 (cfgRd 3 0x10)
        faults "moving a BAR is refused (not modelled)" (fun () -> cfgWr 3 0x10 0x1000)
        eq "capability pointer -> MSI" 0x80 (cfgRd 3 0x34 &&& 0xFF)
        eq "MSI -> MSI-X" 0x9805 (cfgRd 3 0x80 &&& 0xFFFF)
        eq "MSI-X: 4 entries" 3 ((cfgRd 3 0x98 >>> 16) &&& 0x7FF)
        eq "MSI-X table in the first free BAR (BAR2)" 2 (cfgRd 3 0x9C)
        eq "model-owned config space" 0xC0FFEE (cfgRd 3 0x40)
        cfgWr 3 0x44 0x1234
        check "config writes reach the model" (model.Writes.Contains((0x44, 4, 0x1234u))) "")

    group "DMA, MSI-X and virtual time" (fun () ->
        let model = InvertDevice()
        let f = HostPci.attach 0 4 0 2 model
        let regs = HostMem.mmioMap (f.BarPhys 0) 4096L
        let table = HostMem.mmioMap (f.BarPhys f.MsixBar) 4096L
        let buf = HostMem.allocPhys 4096L
        let kva = HostMem.physToKva buf
        HostMem.write kva 4 0x0F0F0F0FL
        let hits = ResizeArray<int64>()
        HostIrq.setHandler 0x41 (fun () -> hits.Add(VirtualClock.nowNs ()))
        // MSI-X: entry 0 -> vector 0x41, unmasked; enable
        HostMem.write table 4 0xFEE00000L
        HostMem.write (table + 8L) 4 0x41L
        HostMem.write (table + 12L) 4 0L
        cfgWr 4 0x98 0x80000000
        // a kernel address is not a bus address: the device's DMA fails
        cfgWr 4 0x04 0x6
        HostMem.write regs 8 kva
        HostMem.write (regs + 8L) 8 4L
        HostMem.write (regs + 16L) 8 1L
        check "doorbell completes (interrupt)" (pollUntil (fun () -> hits.Count = 1)) ""
        eq "DMA to a kernel address fails" 1L (HostMem.read (regs + 32L) 8)
        eq "memory untouched" 0x0F0F0F0FL (HostMem.read kva 4 &&& 0xFFFFFFFFL)
        // bus master off: refused
        cfgWr 4 0x04 0x2
        HostMem.write regs 8 (HostMem.physToDma buf)
        HostMem.write (regs + 16L) 8 1L
        check "second doorbell completes" (pollUntil (fun () -> hits.Count = 2)) ""
        eq "DMA without bus mastering fails" 2L (HostMem.read (regs + 32L) 8)
        cfgWr 4 0x04 0x6
        let t0 = VirtualClock.nowNs ()
        HostMem.write (regs + 16L) 8 1L
        check "third doorbell completes" (pollUntil (fun () -> hits.Count = 3)) ""
        eq "DMA through the bus address inverts the buffer" 0xF0F0F0F0L (HostMem.read kva 4 &&& 0xFFFFFFFFL)
        eq "status set" 1L (HostMem.read (regs + 24L) 8)
        eq "the device took exactly 5 us of virtual time" 5000L (hits[2] - t0)
        // masked entry: held pending (PBA bit), delivered on unmask
        HostMem.write (table + 12L) 4 1L
        HostMem.write (regs + 16L) 8 1L
        VirtualClock.advance 10_000L
        eq "masked: not delivered" 3 hits.Count
        eq "masked: PBA bit 0" 1L (HostMem.read (table + 0x800L) 4)
        HostMem.write (table + 12L) 4 0L
        eq "unmask delivers" 4 hits.Count
        eq "PBA clear" 0L (HostMem.read (table + 0x800L) 4)
        eq "vectors seen" [0x41; 0x41; 0x41; 0x41] (HostIrq.deliveredVectors ())
        // interrupts disabled (cli): held until sti
        HostIrq.setEnabled false
        HostMem.write (regs + 16L) 8 1L
        VirtualClock.advance 10_000L
        eq "cli: held" 4 hits.Count
        HostIrq.setEnabled true
        eq "sti: taken" 5 hits.Count
        faults "MSI to a non-LAPIC address faults" (fun () -> HostIrq.msiWrite 0x1000L 0x41))
