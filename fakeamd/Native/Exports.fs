/// C ABI (fakegpu_model.h + fsc_pci_model.h).  Every entry point catches all
/// exceptions and returns a neutral value so a model bug never unwinds into QEMU.
module FakeAmd.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open FakeAmd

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
            (match gh.Target with :? NativeHost as h -> h.Stop() | _ -> ())
            gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 = withHost "vendor_id" m 0us (fun h -> uint16 h.Device.Chip.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 = withHost "device_id" m 0us (fun h -> uint16 h.Device.Chip.DeviceId)

/// VGA compatible controller (0x030000), as Raven/Picasso iGPUs report.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 = withHost "class_code" m 0u (fun _ -> 0x030000u)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte = withHost "revision" m 1uy (fun h -> byte h.Device.Chip.PciRevision)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "subsystem" m 0 (fun h ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 h.Device.Chip.SubsysVendor)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 h.Device.Chip.SubsysDevice)
        1)

/// MSI at 0xA0 (1 vector, 64-bit), MSI-X at 0xC0 (4 vectors, table BAR5+0x42000,
/// PBA BAR5+0x43000), model caps from 0x48 (vendor -> PM -> PCIe).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withHost "pci_caps" m 0 (fun _ ->
        Marshal.WriteInt32(c, 4, 3)                 // FSC_CAP_MSI | FSC_CAP_MSIX
        Marshal.WriteByte(c, 8, byte PciConfig.MsiOff)
        Marshal.WriteByte(c, 9, 1uy)
        Marshal.WriteByte(c, 10, 1uy)
        Marshal.WriteByte(c, 11, 0uy)
        Marshal.WriteByte(c, 12, byte PciConfig.MsixOff)
        Marshal.WriteByte(c, 13, 5uy)
        Marshal.WriteByte(c, 14, 5uy)
        Marshal.WriteByte(c, 15, 0x48uy)
        Marshal.WriteInt16(c, 16, 4s)
        Marshal.WriteByte(c, 18, 1uy)
        Marshal.WriteInt32(c, 20, 0x42000)
        Marshal.WriteInt32(c, 24, 0x43000)
        1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "attach_host_ext" m () (fun h -> if ext <> 0n then h.AttachExt ext)

/// The UMA carve-out: reserved in E820 like the SBIOS does.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stolen_range")>]
let stolenRange (m: nativeint) (b: nativeint) (s: nativeint) : int =
    withHost "stolen_range" m 0 (fun h ->
        let d = h.Device
        if d.VramBase = 0UL then 0
        else
            Marshal.WriteInt64(b, int64 d.VramBase)
            Marshal.WriteInt64(s, int64 d.VramSize)
            1)

/// BAR0 is a CPU mapping of the same RAM as the UMA carve-out. In
/// particular, CPU writes to the GART do not require PCI bus mastering.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_ram_alias")>]
let barRamAlias (m: nativeint) (bar: int) (barOffset: nativeint) (gpa: nativeint) (len: nativeint) : int =
    withHost "bar_ram_alias" m 0 (fun h ->
        let d = h.Device
        let baseAddr, size = d.VramBase, d.VramSize
        if bar <> 0 || baseAddr = 0UL || size = 0UL || size > UInt64.MaxValue - baseAddr then 0
        else
            Marshal.WriteInt64(barOffset, 0L)
            Marshal.WriteInt64(gpa, int64 baseAddr)
            Marshal.WriteInt64(len, int64 size)
            1)

/// The QEMU host owns discrete VRAM and maps the BAR independently of DMA.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_lmem_info")>]
let lmemInfo (m: nativeint) (out: nativeint) : int =
    withHost "lmem_info" m 0 (fun h ->
        let d = h.Device
        if d.Chip.IsApu || out = 0n || Marshal.ReadInt32(out, 0) < 40 then 0
        else
            Marshal.WriteInt32(out, 4, 0)
            Marshal.WriteInt64(out, 8, int64 d.VramSize)
            Marshal.WriteInt64(out, 16, d.Chip.FbBarSize)
            Marshal.WriteInt64(out, 24, 0L)
            Marshal.WriteInt16(out, 32, 0s)
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_lmem_attach")>]
let lmemAttach (m: nativeint) (ptr: nativeint) (size: uint64) : unit =
    withHost "lmem_attach" m () (fun h -> h.Device.AttachLmem(ptr, size))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "bar_count" m 0 (fun h -> h.Device.Bars.Length)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "bar_info" m () (fun h ->
        let d = h.Device.Bars.[i]
        let mutable s = BarStruct()
        s.Index <- uint32 d.Index
        s.Is64 <- (if d.Is64 then 1u else 0u)
        s.Prefetch <- (if d.Prefetch then 1u else 0u)
        s.Flags <- (if d.Io then 1u else 0u)
        s.Size <- uint64 d.Size
        NativePtr.write (NativePtr.ofNativeInt<BarStruct> out) s)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "config_read" m 0 (fun h ->
        match h.Device.ConfigRead(int off, int len) with
        | Some v ->
            NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
            1
        | None -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "config_write" m () (fun h -> h.Device.ConfigWrite(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_read" m () (fun h ->
        let b = Array.zeroCreate<byte> (int len)
        h.Device.BarRead(bar, off, b, int len)
        Marshal.Copy(b, 0, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_write" m () (fun h ->
        let b = Array.zeroCreate<byte> (int len)
        Marshal.Copy(buf, b, 0, int len)
        h.Device.BarWrite(bar, off, b, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "reset" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit = withHost "start" m () (fun h -> h.Start())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "stop" m () (fun h -> h.Stop())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "on_timer" m () (fun h -> h.OnTimer())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "passed" m 0 (fun h -> if h.Device.Passed then 1 else 0)
