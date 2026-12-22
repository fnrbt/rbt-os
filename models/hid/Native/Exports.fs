/// The C ABI (models/gpu/qemu/abi/fakegpu_model.h + fsc_pci_model.h draft 3)
/// for the LPSS I2C + I2C-HID touchpad model.  Every entry point catches
/// all exceptions and returns a neutral value so a model bug never unwinds
/// into QEMU.
module FakeHid.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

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
            finally gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "fakegpu_attach_host_ext" m () (fun h -> h.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 = withHost "fakegpu_vendor_id" m 0us (fun h -> h.Model.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 = withHost "fakegpu_device_id" m 0us (fun h -> h.Model.DeviceId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 = withHost "fakegpu_class_code" m 0u (fun h -> h.Model.ClassCode)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte = withHost "fakegpu_revision" m 1uy (fun h -> h.Model.Revision)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "fakegpu_subsystem" m 0 (fun h ->
        let (v, d) = h.Model.Subsystem
        if svid <> 0n then Marshal.WriteInt16(svid, int16 v)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 d)
        1)

/// fsc_pci_caps: no MSI/MSI-X (real LPSS has neither), INTA#, model
/// capabilities from 0x80 (PM) -> 0x90 (vendor-specific).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (out: nativeint) : int =
    withHost "fakegpu_pci_caps" m 0 (fun _ ->
        if out = 0n then 0
        else
            Marshal.WriteInt32(out, 4, 0)          // flags: neither MSI nor MSI-X
            Marshal.WriteByte(out, 15, 0x80uy)     // model_cap_head
            Marshal.WriteByte(out, 18, 1uy)        // intx_pin = INTA#
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "fakegpu_bar_count" m 0 (fun _ -> 1)

/// fakegpu_bar { index, is64, prefetch, flags; size }
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "fakegpu_bar_info" m () (fun h ->
        if out <> 0n && i = 0 then
            Marshal.WriteInt32(out, 0, 0)
            Marshal.WriteInt32(out, 4, 1)
            Marshal.WriteInt32(out, 8, 0)
            Marshal.WriteInt32(out, 12, 0)
            Marshal.WriteInt64(out, 16, int64 h.Model.Bar0Size))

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
        if len >= 1u && len <= 4u then h.ConfigWrite(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_read" m () (fun h -> if buf <> 0n && len > 0u then h.BarRead(bar, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_write" m () (fun h -> if buf <> 0n && len > 0u then h.BarWrite(bar, off, buf, int len))

// fsc_pci_model.h draft v4 proposal (track T -> Q): fixed-address MMIO
// windows outside the PCI BARs (here: the PCH GPIO communities in --irq gpio).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_count")>]
let auxMmioCount (m: nativeint) : int = withHost "fakegpu_aux_mmio_count" m 0 (fun h -> h.AuxMmioCount)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_info")>]
let auxMmioInfo (m: nativeint) (i: int) (gpa: nativeint) (size: nativeint) : unit =
    withHost "fakegpu_aux_mmio_info" m () (fun h ->
        let (g, s) = h.AuxMmioInfo i
        if gpa <> 0n then Marshal.WriteInt64(gpa, int64 g)
        if size <> 0n then Marshal.WriteInt64(size, int64 s))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_read")>]
let auxMmioRead (m: nativeint) (i: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_mmio_read" m () (fun h -> if buf <> 0n && len > 0u then h.AuxRead(i, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_write")>]
let auxMmioWrite (m: nativeint) (i: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_mmio_write" m () (fun h -> if buf <> 0n && len > 0u then h.AuxWrite(i, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "fakegpu_reset" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit = withHost "fakegpu_start" m () (fun h -> h.Start())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "fakegpu_stop" m () (fun h -> h.Finish())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "fakegpu_on_timer" m () (fun h -> h.OnTimer())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "fakegpu_passed" m 0 (fun h -> if h.Passed then 1 else 0)
