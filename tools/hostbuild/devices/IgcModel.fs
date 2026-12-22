/// Host build: fakenic's I226 model (models/nic/Core, compiled from its own files) on the host PCI bus.
/// The model leaves 0x50/0x70 for host-built MSI/MSI-X (as under QEMU); the bus puts its capabilities there
/// and chains them to the model's own (PM at 0x40 -> PCIe at 0xA0 -> extended caps). DMA, interrupts and
/// the clock are the bus's; frames the driver transmits are captured (and can be looped back).
module HostDevices.Igc

open System
open HostLayer
open FakeNic

/// fakenic's clock contract on the virtual clock.
type private NicClock() =
    interface FakeNic.IDeviceClock with
        member _.NowNs() = VirtualClock.nowNs ()
        member _.Schedule(dueNs, cb) = VirtualClock.schedule dueNs cb

type IgcModel(opts: NicOptions) =
    let mutable dev : IgcDevice = Unchecked.defaultof<IgcDevice>
    let mutable dma = Unchecked.defaultof<FakeGpu.IDmaMemory>
    let mutable irq = Unchecked.defaultof<FakeGpu.IIrqSink>
    let sent = Collections.Generic.List<byte[]>()
    let log = Collections.Generic.List<string>()
    /// The bus's view of what the driver enabled (0 INTx, 1 MSI, 2 MSI-X); set by `attach`.
    member val IrqModeOf : unit -> int = (fun () -> 0) with get, set
    /// Transmitted frames go back to the receiver (link partner = mirror).
    member val Loopback = false with get, set
    member _.Device = dev
    member _.Sent = sent
    member _.Log = log
    member this.Host =
        { new INicHost with
            member _.DmaRead(a, b, o, l) = dma.Read(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = dma.Write(a, b, o, l)
            member _.IrqMode() = this.IrqModeOf ()
            member _.RaiseVector v = irq.Raise v
            member _.SetIntx level = if level then irq.Raise 0
            member _.Log(level, msg) = log.Add(sprintf "[%d] %s" level msg)
            member _.Send(f, len) =
                let frame = Array.sub f 0 len
                sent.Add frame
                if this.Loopback then dev.Receive(frame, len) |> ignore
                true
            member _.RxReady() = ()
            member _.HasBackend = false
            member _.BackendLinkUp() = true }
    interface FakeGpu.IPciDeviceModel with
        member _.VendorId = uint16 IgcRegs.igcPciVendor
        member _.DeviceId = uint16 opts.DeviceId
        member _.ClassCode = uint32 IgcRegs.igcPciClassEthernet
        member _.Bars = [ { FakeGpu.BarInfo.Index = 0; Size = uint64 IgcRegs.igcBar0Size; Is64 = true; Prefetchable = false } ]
        member _.ConfigRead(off, len) =
            if off = 0x34 then Some 0x40u          // the bus's caps chain on to the model's (PM at 0x40)
            else dev.Pci.Read(off, len)
        member _.ConfigWrite(off, len, v) = dev.Pci.Write(off, len, v)
        member _.BarRead(_, off, buf, o, len) =
            let tmp = Array.zeroCreate<byte> len
            dev.BarRead(off, tmp, len)
            Array.blit tmp 0 buf o len
        member _.BarWrite(_, off, buf, o, len) = dev.BarWrite(off, Array.sub buf o len, len)
        member this.Attach(d, i) =
            dma <- d
            irq <- i
            dev <- IgcDevice(opts, this.Host, NicClock(), None)
        member _.DmaMapChanged(_, _, _) = ()
        member _.Start() = dev.PowerOn()
        member _.Stop() = ()
        member _.Passed = dev.Passed

/// Plug an I226 in at bus:dev.fn with 5 MSI-X vectors (4 queues + other, as igc uses).
let attach (bus: int) (d: int) (fn: int) (opts: NicOptions) : IgcModel * HostPciFunction =
    let m = IgcModel(opts)
    let f = HostPci.attachAt bus d fn 5 0x50 0x70 m
    m.IrqModeOf <- fun () -> f.IrqMode
    m, f
