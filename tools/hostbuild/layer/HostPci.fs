/// Host build: a PCI bus for device models with fakegpu's frozen IPciDeviceModel contract
/// (models/gpu/Core/Interfaces.fs, compiled into Layer.Host from that file). The bus owns what a frontend
/// owns there: the standard header (0x00-0x3F), BAR placement and sizing, an MSI capability at 0x80 and an
/// MSI-X capability at 0x98 (table at offset 0 and PBA at 0x800 of a bus-owned BAR). Other config space is
/// the model's, and every config write is passed on to the model. Config space is reachable through ports
/// 0xCF8/0xCFC and through an ECAM window at EcamPhys, so OS PCI code runs unchanged. DMA works only while
/// Bus Master Enable is set and goes through HostMem's bus addresses (a kernel or physical address faults).
/// Interrupts become MSI writes to the LAPIC (HostIrq). Model timers run on the VirtualClock.
namespace HostLayer

open System
open System.Collections.Generic
open FakeGpu

/// The VirtualClock as fakegpu's IDeviceClock.
type VirtualDeviceClock() =
    interface IDeviceClock with
        member _.NowNs() = VirtualClock.nowNs ()
        member _.Schedule(dueNs, callback) = VirtualClock.schedule dueNs callback

/// msiCap/msixCap: where the bus puts its MSI and MSI-X capabilities (0x80/0x98 by default; a model that
/// leaves a hole for host-built capabilities, like fakenic's I226 at 0x50/0x70, gets them there).
type HostPciFunction(bus: int, dev: int, fn: int, model: IPciDeviceModel, msixEntries: int, msiCap: int, msixCap: int) =
    let MsiCap = msiCap
    let MsixCap = msixCap
    let cfg = Array.zeroCreate<byte> 256              // bus-owned bytes: header and our two capabilities
    let barPhys = Array.zeroCreate<int64> 6
    let barSize = Array.zeroCreate<int64> 6
    let barIs64 = Array.zeroCreate<bool> 6
    let barPref = Array.zeroCreate<bool> 6
    let isHigh = Array.zeroCreate<bool> 6             // the upper half of a 64-bit BAR
    let sizing = HashSet<int>()                       // BARs written all-ones (the next read returns the size mask)
    let mutable msixBar = -1
    let msixAddr = Array.zeroCreate<int64> (max 1 msixEntries)
    let msixData = Array.zeroCreate<int> (max 1 msixEntries)
    let msixMasked = Array.create (max 1 msixEntries) true
    let msixPending = Array.zeroCreate<bool> (max 1 msixEntries)
    let mutable dmaFaults = 0
    let mutable intx = 0
    let rd16 (o: int) = int cfg[o] ||| (int cfg[o + 1] <<< 8)
    let wr16 (o: int) (v: int) = cfg[o] <- byte v; cfg[o + 1] <- byte (v >>> 8)
    let rd32 (o: int) = rd16 o ||| (rd16 (o + 2) <<< 16)
    let wr32 (o: int) (v: int) = wr16 o (v &&& 0xFFFF); wr16 (o + 2) ((v >>> 16) &&& 0xFFFF)
    let busMaster () = rd16 0x04 &&& 4 <> 0
    let msixCtrl () = rd16 (MsixCap + 2)

    let deliverMsix (e: int) =
        if msixMasked[e] || msixCtrl () &&& 0x4000 <> 0 then msixPending[e] <- true
        else
            msixPending[e] <- false
            HostIrq.msiWrite msixAddr[e] msixData[e]

    let raiseIrq (v: int) =
        if msixEntries > 0 && msixCtrl () &&& 0x8000 <> 0 then
            if v < 0 || v >= msixEntries then raise (HostFault(sprintf "model raised MSI-X entry %d of %d" v msixEntries))
            deliverMsix v
        elif rd16 (MsiCap + 2) &&& 1 <> 0 then
            let addr = (int64 (rd32 (MsiCap + 8)) <<< 32) ||| (int64 (rd32 (MsiCap + 4)) &&& 0xFFFFFFFFL)
            HostIrq.msiWrite addr (rd16 (MsiCap + 12) + v)
        elif rd16 0x04 &&& 0x400 = 0 then intx <- intx + 1

    let dmaOp (f: unit -> unit) =
        if not (busMaster ()) then dmaFaults <- dmaFaults + 1; false
        else
            try f (); true
            with HostFault _ -> dmaFaults <- dmaFaults + 1; false
    let dma =
        { new IDmaMemory with
            member _.Read(iova, buf, off, len) = dmaOp (fun () -> HostMem.dmaRead (int64 iova) buf off len)
            member _.Write(iova, buf, off, len) = dmaOp (fun () -> HostMem.dmaWrite (int64 iova) buf off len) }
    let irq = { new IIrqSink with member _.Raise v = raiseIrq v }

    let barWindow (i: int) =
        { new IIoWindow with
            member _.Read(off, width) =
                let b = Array.zeroCreate<byte> 8
                model.BarRead(i, uint64 off, b, 0, width)
                BitConverter.ToInt64(b, 0)
            member _.Write(off, width, v) = model.BarWrite(i, uint64 off, BitConverter.GetBytes v, 0, width) }
    let msixWindow =
        { new IIoWindow with
            member _.Read(off, width) =
                if off >= 0x800L then
                    let mutable bits = 0L
                    for e in 0 .. min 63 (msixEntries - 1) do if msixPending[e] then bits <- bits ||| (1L <<< e)
                    if width = 8 then bits else bits &&& 0xFFFFFFFFL
                else
                    let e = int (off / 16L)
                    if e >= msixEntries then 0L
                    else
                        let lo, hi =
                            msixAddr[e] &&& 0xFFFFFFFFL, msixAddr[e] >>> 32
                        let data, ctrl = int64 msixData[e] &&& 0xFFFFFFFFL, (if msixMasked[e] then 1L else 0L)
                        match off % 16L, width with
                        | 0L, 8 -> msixAddr[e]
                        | 0L, _ -> lo
                        | 4L, _ -> hi
                        | 8L, 8 -> data ||| (ctrl <<< 32)
                        | 8L, _ -> data
                        | _ -> ctrl
            member _.Write(off, width, v) =
                let e = int (off / 16L)
                if off < 0x800L && e < msixEntries then
                    let setCtrl (c: int64) =
                        msixMasked[e] <- c &&& 1L <> 0L
                        if not msixMasked[e] && msixPending[e] then deliverMsix e
                    match off % 16L, width with
                    | 0L, 8 -> msixAddr[e] <- v
                    | 0L, _ -> msixAddr[e] <- (msixAddr[e] &&& ~~~0xFFFFFFFFL) ||| (v &&& 0xFFFFFFFFL)
                    | 4L, _ -> msixAddr[e] <- (msixAddr[e] &&& 0xFFFFFFFFL) ||| (v <<< 32)
                    | 8L, 8 -> msixData[e] <- int v; setCtrl (v >>> 32)
                    | 8L, _ -> msixData[e] <- int v
                    | 12L, _ -> setCtrl v
                    | _ -> () }

    do
        wr16 0x00 (int model.VendorId)
        wr16 0x02 (int model.DeviceId)
        wr16 0x06 0x10                                     // status: capability list
        let cc = int model.ClassCode
        cfg[0x09] <- byte cc; cfg[0x0A] <- byte (cc >>> 8); cfg[0x0B] <- byte (cc >>> 16)
        cfg[0x3D] <- 1uy                                   // INTA#
        for b in model.Bars do
            if b.Size > 0UL then
                let i = b.Index
                barSize[i] <- max 4096L (int64 b.Size)
                barIs64[i] <- b.Is64
                barPref[i] <- b.Prefetchable
                if b.Is64 then isHigh[i + 1] <- true
                barPhys[i] <- HostMem.addWindow barSize[i] (barWindow i)
        if msixEntries > 0 then
            msixBar <- [0 .. 5] |> List.find (fun i -> barSize[i] = 0L && not isHigh[i])
            barSize[msixBar] <- 4096L
            barPhys[msixBar] <- HostMem.addWindow 4096L msixWindow
        // the model's own capability chain (vendor caps) follows ours
        let modelCaps = match model.ConfigRead(0x34, 1) with Some p -> int p &&& 0xFC | None -> 0
        cfg[0x34] <- byte MsiCap
        cfg[MsiCap] <- 0x05uy
        cfg[MsiCap + 1] <- byte (if msixEntries > 0 then MsixCap else modelCaps)
        wr16 (MsiCap + 2) 0x80                             // 64-bit address, 1 message
        if msixEntries > 0 then
            cfg[MsixCap] <- 0x11uy
            cfg[MsixCap + 1] <- byte modelCaps
            wr16 (MsixCap + 2) (msixEntries - 1)
            wr32 (MsixCap + 4) msixBar                     // table: BIR, offset 0
            wr32 (MsixCap + 8) (0x800 ||| msixBar)         // PBA: BIR, offset 0x800
        model.Attach(dma, irq)
        match model with
        | :? IPciDeviceModelExt as x -> x.SetClock(VirtualDeviceClock())
        | _ -> ()
        model.Start()

    member _.Bus = bus
    member _.Dev = dev
    member _.Fn = fn
    member _.Model = model
    /// DMA attempts refused (bus mastering off, or not a mapped bus address).
    member _.DmaFaults = dmaFaults
    /// Interrupts raised with neither MSI nor MSI-X enabled (and INTx not disabled).
    member _.IntxRaised = intx
    member _.BarPhys(i: int) = barPhys[i]
    member _.MsixBar = msixBar
    /// What the guest enabled: 0 = INTx, 1 = MSI, 2 = MSI-X.
    member _.IrqMode =
        if msixEntries > 0 && msixCtrl () &&& 0x8000 <> 0 then 2
        elif rd16 (MsiCap + 2) &&& 1 <> 0 then 1
        else 0

    member private _.BarValue(i: int) : int =
        if isHigh[i] then int (barPhys[i - 1] >>> 32)
        elif barSize[i] = 0L then 0
        else int (barPhys[i] &&& 0xFFFFFFF0L) ||| (if barIs64[i] then 0x4 else 0) ||| (if barPref[i] then 0x8 else 0)

    member private this.Dword(off: int) : int =
        if off >= 0x10 && off < 0x28 then
            let i = (off - 0x10) / 4
            if not (sizing.Contains i) then this.BarValue i
            elif isHigh[i] then int (~~~(barSize[i - 1] - 1L) >>> 32)
            elif barSize[i] = 0L then 0
            else int (~~~(barSize[i] - 1L) &&& 0xFFFFFFF0L) ||| (this.BarValue i &&& 0xF)
        elif off < 0x40 || (off >= MsiCap && off < MsixCap + 12) then rd32 off
        else
            match model.ConfigRead(off, 4) with
            | Some v -> int v
            | None -> 0

    member this.ConfigRead(off: int, width: int) : int =
        let d = this.Dword(off &&& ~~~3)
        let sh = 8 * (off &&& 3)
        match width with
        | 1 -> (d >>> sh) &&& 0xFF
        | 2 -> (d >>> sh) &&& 0xFFFF
        | _ -> d

    member this.ConfigWrite(off: int, width: int, value: int) =
        if off >= 0x10 && off < 0x28 then
            let i = (off - 0x10) / 4
            if width = 4 && value = -1 then sizing.Add i |> ignore
            else
                sizing.Remove i |> ignore
                let cur = this.BarValue i
                if (barSize[i] > 0L || isHigh[i]) && (value &&& ~~~0xF) <> (cur &&& ~~~0xF) then
                    raise (HostFault(sprintf "PCI %02x:%02x.%x BAR%d: moving a BAR (0x%X -> 0x%X) is not modelled" bus dev fn i cur value))
        elif off >= 0x04 && off < 0x06 then
            let v = if width = 1 then (rd16 0x04 &&& 0xFF00) ||| (value &&& 0xFF) else value &&& 0xFFFF
            wr16 0x04 (v &&& 0x0507)                       // io, mem, bus master, SERR, INTx disable
        elif off >= MsiCap && off < MsixCap + 12 then
            let before = msixCtrl ()
            for b in 0 .. width - 1 do
                let o = off + b
                // ids, next pointers, MSI-X table size and table/PBA locations are read-only
                let ro = o = MsiCap || o = MsiCap + 1 || o = MsiCap + 3 || o = MsixCap || o = MsixCap + 1
                         || o = MsixCap + 2 || (o >= MsixCap + 4 && o < MsixCap + 12)
                if not ro then cfg[o] <- byte (value >>> (8 * b))
            // the function mask going off delivers what it held
            if before &&& 0x4000 <> 0 && msixCtrl () &&& 0xC000 = 0x8000 then
                for e in 0 .. msixEntries - 1 do if msixPending[e] then deliverMsix e
        model.ConfigWrite(off, width, uint32 value)

/// The bus: functions by (bus, dev, fn), the 0xCF8/0xCFC mechanism and the ECAM window.
module HostPci =
    let EcamPhys = 0xB000_0000L
    let EcamBuses = 16
    let private funcs = Dictionary<struct (int * int * int), HostPciFunction>()
    let mutable private cf8 = 0

    /// Plug a model in at bus:dev.fn with `msixEntries` MSI-X vectors (0 = MSI only).
    /// As attach, with the bus capabilities at msiCap/msixCap.
    let attachAt (bus: int) (dev: int) (fn: int) (msixEntries: int) (msiCap: int) (msixCap: int) (model: IPciDeviceModel) : HostPciFunction =
        let f = HostPciFunction(bus, dev, fn, model, msixEntries, msiCap, msixCap)
        funcs[struct (bus, dev, fn)] <- f
        f
    let attach (bus: int) (dev: int) (fn: int) (msixEntries: int) (model: IPciDeviceModel) : HostPciFunction =
        let f = HostPciFunction(bus, dev, fn, model, msixEntries, 0x80, 0x98)
        funcs[struct (bus, dev, fn)] <- f
        f

    let tryFind (bus: int) (dev: int) (fn: int) =
        match funcs.TryGetValue(struct (bus, dev, fn)) with
        | true, f -> Some f
        | _ -> None

    /// A config read of an empty slot returns all ones, as on hardware.
    let configRead (bus: int) (dev: int) (fn: int) (off: int) (width: int) : int =
        match tryFind bus dev fn with
        | Some f -> f.ConfigRead(off, width)
        | None -> match width with 1 -> 0xFF | 2 -> 0xFFFF | _ -> -1
    let configWrite (bus: int) (dev: int) (fn: int) (off: int) (width: int) (value: int) =
        match tryFind bus dev fn with
        | Some f -> f.ConfigWrite(off, width, value)
        | None -> ()

    let private ecam =
        { new IIoWindow with
            member _.Read(off, width) =
                let o = int off
                int64 (configRead (o >>> 20) ((o >>> 15) &&& 31) ((o >>> 12) &&& 7) (o &&& 0xFFF) width) &&& 0xFFFFFFFFL
            member _.Write(off, width, v) =
                let o = int off
                configWrite (o >>> 20) ((o >>> 15) &&& 31) ((o >>> 12) &&& 7) (o &&& 0xFFF) width (int v) }
    let private cfgPorts =
        { new IIoWindow with
            member _.Read(off, width) =
                if off < 4L then int64 cf8 &&& 0xFFFFFFFFL
                elif cf8 &&& 0x80000000 = 0 then 0xFFFFFFFFL
                else
                    let o = (cf8 &&& 0xFC) + int (off - 4L)
                    int64 (configRead ((cf8 >>> 16) &&& 0xFF) ((cf8 >>> 11) &&& 31) ((cf8 >>> 8) &&& 7) o width) &&& 0xFFFFFFFFL
            member _.Write(off, width, v) =
                if off < 4L then (if width = 4 then cf8 <- int v)
                elif cf8 &&& 0x80000000 <> 0 then
                    let o = (cf8 &&& 0xFC) + int (off - 4L)
                    configWrite ((cf8 >>> 16) &&& 0xFF) ((cf8 >>> 11) &&& 31) ((cf8 >>> 8) &&& 7) o width (int v) }

    let reset () =
        for f in funcs.Values do (try f.Model.Stop() with _ -> ())
        funcs.Clear()
        cf8 <- 0
        HostMem.addWindowAt EcamPhys (int64 EcamBuses <<< 20) ecam |> ignore
        HostMem.mapPorts 0xCF8 8 cfgPorts
