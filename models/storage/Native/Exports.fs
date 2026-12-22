/// NativeAOT C ABI wrapper (models/gpu/qemu/abi/fakegpu_model.h + fsc_pci_model.h)
/// for the PCIe SDHCI 3.0 SD/eMMC host controller model (`libfakestorage.so`).
/// Every entry point catches all exceptions and returns a neutral value so a
/// model fault never unwinds into QEMU.
module FakeStorage.Native.Exports

#nowarn "9"

open System
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeStorage

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private DmaReadFn = delegate of nativeint * uint64 * nativeint * uint64 -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private DmaWriteFn = delegate of nativeint * uint64 * nativeint * uint64 -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IrqRaiseFn = delegate of nativeint * int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IrqSetLevelFn = delegate of nativeint * int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private LogFn = delegate of nativeint * int * nativeint -> unit

/// fakegpu_host (x86-64 SysV): opaque, dma_read, dma_write, irq_raise,
/// clock_now_ns, timer_arm, ram_region_count, ram_region_start, ram_region_size.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type HostStruct =
    val mutable Opaque: nativeint
    val mutable DmaRead: nativeint
    val mutable DmaWrite: nativeint
    val mutable IrqRaise: nativeint
    val mutable ClockNowNs: nativeint
    val mutable TimerArm: nativeint
    val mutable RamRegionCount: int
    val mutable RamRegionStart: nativeint
    val mutable RamRegionSize: nativeint

module private Log =
    let private gate = obj ()
    let mutable private sink: (int -> string -> unit) option = None

    let stderr (text: string) =
        lock gate (fun () ->
            try
                let b = Encoding.UTF8.GetBytes(text + "\n")
                let h = GCHandle.Alloc(b, GCHandleType.Pinned)
                try
                    let p = h.AddrOfPinnedObject()
                    let mutable off = 0
                    let mutable tries = 0
                    while off < b.Length && tries < 100 do
                        let n = Libc.write(2, p + nativeint off, unativeint (b.Length - off))
                        if n > 0n then off <- off + int n else tries <- tries + 1
                finally
                    h.Free()
            with _ -> ())

    let setSink (f: int -> string -> unit) = sink <- Some f

    let line (msg: string) =
        match sink with
        | Some f -> f 0 ("[fakestorage] " + msg)
        | None -> stderr ("[fakestorage] " + msg)

type private HostDmaMemory(opaque: nativeint, dmaReadPtr: nativeint, dmaWritePtr: nativeint) =
    let dmaRead: DmaReadFn =
        if dmaReadPtr = 0n then null
        else Marshal.GetDelegateForFunctionPointer<DmaReadFn> dmaReadPtr
    let dmaWrite: DmaWriteFn =
        if dmaWritePtr = 0n then null
        else Marshal.GetDelegateForFunctionPointer<DmaWriteFn> dmaWritePtr

    interface IDmaMemory with
        member _.Read(addr, dest, offset, count) =
            if isNull dmaRead || count < 0 || offset < 0 || offset + count > dest.Length then
                false
            elif count = 0 then
                true
            else
                let gh = GCHandle.Alloc(dest, GCHandleType.Pinned)
                try
                    let ptr = gh.AddrOfPinnedObject() + nativeint offset
                    dmaRead.Invoke(opaque, addr, ptr, uint64 count) = 0
                finally
                    gh.Free()

        member _.Write(addr, src, offset, count) =
            if isNull dmaWrite || count < 0 || offset < 0 || offset + count > src.Length then
                false
            elif count = 0 then
                true
            else
                let gh = GCHandle.Alloc(src, GCHandleType.Pinned)
                try
                    let ptr = gh.AddrOfPinnedObject() + nativeint offset
                    dmaWrite.Invoke(opaque, addr, ptr, uint64 count) = 0
                finally
                    gh.Free()

type private ModelOptions =
    { IsMmc: bool
      IsSdsc: bool
      EmbeddedSlot: bool option
      WriteProtected: bool
      EmptySlot: bool
      SizeBytes: int64
      ExtCsdSectorCount: uint32 option
      ImagePath: string option
      VendorId: uint16
      DeviceId: uint16
      BaseClockMhz: int
      ClockStablePolls: int
      InitBusyPolls: int }

module private ModelOptions =
    let private tryParseU16 (s: string) : uint16 option =
        let t = s.Trim()
        if t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
            let mutable v = 0us
            if UInt16.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, &v) then Some v else None
        else
            let mutable v = 0us
            if UInt16.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, &v) then Some v else None

    let private tryParseU32 (s: string) : uint32 option =
        let t = s.Trim()
        if t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
            let mutable v = 0u
            if UInt32.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, &v) then Some v else None
        else
            let mutable v = 0u
            if UInt32.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, &v) then Some v else None

    let private tryParseInt (s: string) : int option =
        let mutable v = 0
        if Int32.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, &v) then Some v else None

    let parse (argv: string[]) : ModelOptions =
        let mutable opts =
            { IsMmc = false
              IsSdsc = false
              EmbeddedSlot = None
              WriteProtected = false
              EmptySlot = false
              SizeBytes = 4L * 1024L * 1024L
              ExtCsdSectorCount = None
              ImagePath = None
              VendorId = SdhciConfig.defaultV3.VendorId
              DeviceId = SdhciConfig.defaultV3.DeviceId
              BaseClockMhz = SdhciConfig.defaultV3.BaseClockMhz
              ClockStablePolls = SdhciConfig.defaultV3.ClockStablePolls
              InitBusyPolls = 0 }
        let mutable i = 0
        while i < argv.Length do
            let a = argv.[i]
            let nextVal () =
                if i + 1 < argv.Length then
                    i <- i + 1
                    Some argv.[i]
                else
                    None
            let splitKV (prefix: string) =
                if a.StartsWith(prefix, StringComparison.Ordinal) then
                    Some (a.Substring(prefix.Length))
                else
                    None
            match a with
            | "--emmc" | "emmc" -> opts <- { opts with IsMmc = true; IsSdsc = false }
            | "--sdsc" | "sdsc" -> opts <- { opts with IsSdsc = true; IsMmc = false }
            | "--embedded" -> opts <- { opts with EmbeddedSlot = Some true }
            | "--removable" -> opts <- { opts with EmbeddedSlot = Some false }
            | "--wp" | "--ro" | "--readonly" -> opts <- { opts with WriteProtected = true }
            | "--empty" -> opts <- { opts with EmptySlot = true }
            | "--size-mb" ->
                match nextVal () |> Option.bind tryParseInt with
                | Some mb when mb > 0 -> opts <- { opts with SizeBytes = int64 mb * 1024L * 1024L }
                | _ -> ()
            | "--ext-csd-sectors" ->
                match nextVal () |> Option.bind tryParseU32 with
                | Some sc -> opts <- { opts with ExtCsdSectorCount = Some sc }
                | _ -> ()
            | "--image" ->
                match nextVal () with
                | Some p when p.Length > 0 -> opts <- { opts with ImagePath = Some p }
                | _ -> ()
            | "--vendor-id" ->
                match nextVal () |> Option.bind tryParseU16 with
                | Some v -> opts <- { opts with VendorId = v }
                | _ -> ()
            | "--device-id" ->
                match nextVal () |> Option.bind tryParseU16 with
                | Some v -> opts <- { opts with DeviceId = v }
                | _ -> ()
            | "--base-clk-mhz" ->
                match nextVal () |> Option.bind tryParseInt with
                | Some m when m > 0 && m <= 255 -> opts <- { opts with BaseClockMhz = m }
                | _ -> ()
            | "--clock-polls" ->
                match nextVal () |> Option.bind tryParseInt with
                | Some p when p >= 0 -> opts <- { opts with ClockStablePolls = p }
                | _ -> ()
            | "--busy-polls" ->
                match nextVal () |> Option.bind tryParseInt with
                | Some p when p >= 0 -> opts <- { opts with InitBusyPolls = p }
                | _ -> ()
            | _ ->
                match splitKV "--size-mb=" with
                | Some v ->
                    match tryParseInt v with
                    | Some mb when mb > 0 -> opts <- { opts with SizeBytes = int64 mb * 1024L * 1024L }
                    | _ -> ()
                | None ->
                match splitKV "--ext-csd-sectors=" with
                | Some v ->
                    match tryParseU32 v with
                    | Some sc -> opts <- { opts with ExtCsdSectorCount = Some sc }
                    | _ -> ()
                | None ->
                match splitKV "--image=" with
                | Some v when v.Length > 0 -> opts <- { opts with ImagePath = Some v }
                | _ ->
                match splitKV "--vendor-id=" with
                | Some v ->
                    match tryParseU16 v with
                    | Some id -> opts <- { opts with VendorId = id }
                    | _ -> ()
                | None ->
                match splitKV "--device-id=" with
                | Some v ->
                    match tryParseU16 v with
                    | Some id -> opts <- { opts with DeviceId = id }
                    | _ -> ()
                | None ->
                match splitKV "--base-clk-mhz=" with
                | Some v ->
                    match tryParseInt v with
                    | Some m when m > 0 && m <= 255 -> opts <- { opts with BaseClockMhz = m }
                    | _ -> ()
                | None ->
                match splitKV "--clock-polls=" with
                | Some v ->
                    match tryParseInt v with
                    | Some p when p >= 0 -> opts <- { opts with ClockStablePolls = p }
                    | _ -> ()
                | None ->
                match splitKV "--busy-polls=" with
                | Some v ->
                    match tryParseInt v with
                    | Some p when p >= 0 -> opts <- { opts with InitBusyPolls = p }
                    | _ -> ()
                | None -> ()
            i <- i + 1
        opts

[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    let opaque = h.Opaque
    let irqRaise: IrqRaiseFn =
        if h.IrqRaise = 0n then null
        else Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise
    let mutable extOpaque = 0n
    let mutable setLevel: IrqSetLevelFn = null
    let mutable prevIntx = false
    let mutable started = false
    let mutable finished = false

    let opts = ModelOptions.parse argv
    let embedded =
        match opts.EmbeddedSlot with
        | Some e -> e
        | None -> opts.IsMmc

    let cfg =
        { SdhciConfig.defaultV3 with
            VendorId = opts.VendorId
            DeviceId = opts.DeviceId
            BaseClockMhz = opts.BaseClockMhz
            EmbeddedSlot = embedded
            ClockStablePolls = opts.ClockStablePolls }

    let dmaMem = HostDmaMemory(opaque, h.DmaRead, h.DmaWrite)

    let irqSink =
        { new ISdhciIrqSink with
            member _.SetIntx(level) =
                if not (isNull setLevel) then
                    setLevel.Invoke(extOpaque, (if level then 1 else 0))
                elif level && not prevIntx && not (isNull irqRaise) then
                    irqRaise.Invoke(opaque, 0)
                prevIntx <- level
            member _.SendMsi(_addr, _data) =
                if not (isNull irqRaise) then
                    irqRaise.Invoke(opaque, 0) }

    let buildCard () : SdCard option =
        if opts.EmptySlot then
            None
        else
            let backingOpt =
                match opts.ImagePath with
                | Some path when File.Exists path ->
                    let raw = File.ReadAllBytes path
                    let aligned = (raw.Length / 512) * 512
                    if aligned >= 512 then
                        if aligned = raw.Length then Some raw
                        else
                            let trimmed = Array.zeroCreate<byte> aligned
                            Array.Copy(raw, 0, trimmed, 0, aligned)
                            Some trimmed
                    else None
                | _ -> None
            let sizeBytes =
                match backingOpt with
                | Some b -> int64 b.Length
                | None -> opts.SizeBytes
            let baseCardCfg =
                if opts.IsMmc then SdCardConfig.defaultMmc sizeBytes
                elif opts.IsSdsc then SdCardConfig.defaultSdsc sizeBytes
                else SdCardConfig.defaultSdhc sizeBytes
            let cardCfg =
                { baseCardCfg with
                    WriteProtected = opts.WriteProtected
                    InitBusyPolls = opts.InitBusyPolls
                    ExtCsdSectorCount = opts.ExtCsdSectorCount }
            match backingOpt with
            | Some b -> Some (SdCard(cardCfg, b))
            | None -> Some (SdCard(cardCfg))

    let initialCard = buildCard ()
    let ctrl =
        match initialCard with
        | Some c -> SdhciController(cfg, dmaMem, irqSink, c)
        | None -> SdhciController(cfg, dmaMem, irqSink)

    member _.Config = cfg
    member _.Controller = ctrl

    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            extOpaque <- Marshal.ReadIntPtr(ext, 32)
            let p = Marshal.ReadIntPtr(ext, 16)
            if size >= 40 && p <> 0n then
                setLevel <- Marshal.GetDelegateForFunctionPointer<IrqSetLevelFn> p
            if size >= 56 then
                let lp = Marshal.ReadIntPtr(ext, 40)
                if lp <> 0n then
                    let lf = Marshal.GetDelegateForFunctionPointer<LogFn> lp
                    let op = extOpaque
                    Log.setSink (fun level msg ->
                        let b = Encoding.UTF8.GetBytes(msg + "\000")
                        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                        try lf.Invoke(op, level, gh.AddrOfPinnedObject())
                        finally gh.Free())
            Log.line ("host ext size=" + string size + " level-intx=" + string (not (isNull setLevel)))

    member _.ConfigRead(off: int, len: int) : uint32 voption =
        // Standard header (0x00..0x3F) and host-owned MSI cap (0x90..0x9F) belong to QEMU.
        if off < 0x40 || off + len > 0x100 || (off < 0xA0 && off + len > 0x90) then
            ValueNone
        else
            match len with
            | 1 -> ValueSome (uint32 (ctrl.PciRead8 off))
            | 2 -> ValueSome (uint32 (ctrl.PciRead16 off))
            | 4 -> ValueSome (ctrl.PciRead32 off)
            | _ -> ValueNone

    member _.ConfigWrite(off: int, len: int, v: uint32) =
        if off >= 0 && off + len <= 0x100 then
            match len with
            | 1 -> ctrl.PciWrite8(off, byte v)
            | 2 -> ctrl.PciWrite16(off, uint16 v)
            | 4 -> ctrl.PciWrite32(off, v)
            | _ -> ()

    member _.BarRead(bar: int, off: uint64, buf: nativeint, len: int) =
        if bar <> 0 || off + uint64 len > uint64 SdhciReg.BAR_SIZE then
            for i = 0 to len - 1 do
                Marshal.WriteByte(buf, i, 0xFFuy)
        else
            let ioff = int off
            match len with
            | 1 -> Marshal.WriteByte(buf, ctrl.Read8 ioff)
            | 2 -> Marshal.WriteInt16(buf, int16 (ctrl.Read16 ioff))
            | 4 -> Marshal.WriteInt32(buf, int (ctrl.Read32 ioff))
            | 8 ->
                Marshal.WriteInt32(buf, 0, int (ctrl.Read32 ioff))
                Marshal.WriteInt32(buf, 4, int (ctrl.Read32 (ioff + 4)))
            | _ ->
                for i = 0 to len - 1 do
                    Marshal.WriteByte(buf, i, ctrl.Read8 (ioff + i))

    member _.BarWrite(bar: int, off: uint64, buf: nativeint, len: int) =
        if bar = 0 && off + uint64 len <= uint64 SdhciReg.BAR_SIZE then
            let ioff = int off
            match len with
            | 1 -> ctrl.Write8(ioff, Marshal.ReadByte buf)
            | 2 -> ctrl.Write16(ioff, uint16 (Marshal.ReadInt16 buf))
            | 4 -> ctrl.Write32(ioff, uint32 (Marshal.ReadInt32 buf))
            | 8 ->
                ctrl.Write32(ioff, uint32 (Marshal.ReadInt32(buf, 0)))
                ctrl.Write32(ioff + 4, uint32 (Marshal.ReadInt32(buf, 4)))
            | _ ->
                for i = 0 to len - 1 do
                    ctrl.Write8(ioff + i, Marshal.ReadByte(buf, i))

    member _.Reset() =
        ctrl.ClearFaults()
        ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.ALL)
        match ctrl.Card with
        | Some c -> c.Reset()
        | None -> ()
        Log.line "device reset"

    member _.Start() =
        if not started then
            started <- true

    member _.Finish() =
        if not finished then
            finished <- true

let private host (m: nativeint) : NativeHost =
    if m = 0n then null
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? NativeHost as h -> h
        | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        Log.line (name + " failed: " + ex.ToString())
        fallback

let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: NativeHost -> 'a) : 'a =
    guard name fallback (fun () ->
        let h = host m
        if isNull h then fallback else f h)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_abi_version")>]
let abiVersion () : uint32 = 1u

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_create")>]
let create (hostPtr: nativeint) (argc: int) (argv: nativeint) : nativeint =
    guard "fakegpu_create" 0n (fun () ->
        if hostPtr = 0n then failwith "host is NULL"
        let hs = NativePtr.read (NativePtr.ofNativeInt<HostStruct> hostPtr)
        let args =
            [| for i in 0 .. argc - 1 ->
                 let p = Marshal.ReadIntPtr(argv, i * IntPtr.Size)
                 if p = 0n then "" else Marshal.PtrToStringUTF8 p |]
        let h = NativeHost(hs, args)
        GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr m
            try
                match gh.Target with
                | :? NativeHost as h -> h.Finish()
                | _ -> ()
            finally
                gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "fakegpu_attach_host_ext" m () (fun h -> h.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 =
    withHost "fakegpu_vendor_id" m 0us (fun h -> h.Config.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 =
    withHost "fakegpu_device_id" m 0us (fun h -> h.Config.DeviceId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 =
    withHost "fakegpu_class_code" m 0u (fun _ -> PciCfg.SDHCI_CLASS_CODE)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte =
    withHost "fakegpu_revision" m 1uy (fun h -> h.Config.RevisionId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "fakegpu_subsystem" m 0 (fun h ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 h.Config.SubsystemVendorId)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 h.Config.SubsystemId)
        1)

/// fsc_pci_caps: 64-bit MSI at 0x90 (1 vector), INTA#, PM cap at 0x80.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (out: nativeint) : int =
    withHost "fakegpu_pci_caps" m 0 (fun _ ->
        if out = 0n then 0
        else
            Marshal.WriteInt32(out, 4, 1)              // flags: FSC_CAP_MSI
            Marshal.WriteByte(out, 8, byte PciCfg.MSI_CAP) // msi_off = 0x90
            Marshal.WriteByte(out, 9, 1uy)             // msi_vectors = 1
            Marshal.WriteByte(out, 10, 1uy)            // msi_64bit = 1
            Marshal.WriteByte(out, 11, 0uy)            // msi_maskable = 0
            Marshal.WriteByte(out, 15, byte PciCfg.PM_CAP) // model_cap_head = 0x80
            Marshal.WriteByte(out, 18, 1uy)            // intx_pin = INTA#
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int =
    withHost "fakegpu_bar_count" m 0 (fun _ -> 1)

/// fakegpu_bar { index, is64, prefetch, flags; size }
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "fakegpu_bar_info" m () (fun _ ->
        if out <> 0n && i = 0 then
            Marshal.WriteInt32(out, 0, 0)
            Marshal.WriteInt32(out, 4, 0) // 32-bit BAR0 matching SdhciController
            Marshal.WriteInt32(out, 8, 0) // non-prefetchable
            Marshal.WriteInt32(out, 12, 0) // memory BAR
            Marshal.WriteInt64(out, 16, int64 SdhciReg.BAR_SIZE))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "fakegpu_config_read" m 0 (fun h ->
        if len < 1u || len > 4u then 0
        else
            match h.ConfigRead(int off, int len) with
            | ValueSome v ->
                if value <> 0n then Marshal.WriteInt32(value, int v)
                1
            | ValueNone -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "fakegpu_config_write" m () (fun h ->
        if len >= 1u && len <= 4u then
            h.ConfigWrite(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_read" m () (fun h ->
        if buf <> 0n && len > 0u then
            h.BarRead(bar, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_write" m () (fun h ->
        if buf <> 0n && len > 0u then
            h.BarWrite(bar, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit =
    withHost "fakegpu_reset" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit =
    withHost "fakegpu_start" m () (fun h -> h.Start())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit =
    withHost "fakegpu_stop" m () (fun h -> h.Finish())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (_m: nativeint) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int =
    withHost "fakegpu_passed" m 0 (fun _ -> 1)
