/// C ABI (fakegpu_model.h + fsc_pci_model.h).  Every entry point catches all
/// exceptions and returns a neutral value so a model bug never unwinds into QEMU.
module FakeWifi.Mt7922.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open FakeWifi.Mt7922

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
let vendorId (m: nativeint) : uint16 = withHost "vendor_id" m 0us (fun _ -> uint16 0x14c3)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 = withHost "device_id" m 0us (fun h -> uint16 h.Opts.DeviceId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 = withHost "class_code" m 0u (fun _ -> uint32 0x028000)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte = withHost "revision" m 1uy (fun h -> byte h.Opts.Revision)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "subsystem" m 0 (fun h ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 h.Opts.SubsysVendor)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 h.Opts.SubsysDevice)
        1)

/// fsc_pci_caps: MSI at 0xe0 (32 vectors, 64-bit, maskable; as lspci shows on
/// real 14c3:0616), no MSI-X, INTA#, model caps from 0x80 (PCIe -> PM).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withHost "pci_caps" m 0 (fun h ->
        Marshal.WriteInt32(c, 4, 1)                  // FSC_CAP_MSI
        Marshal.WriteByte(c, 8, byte PciConfig.MsiOff)
        Marshal.WriteByte(c, 9, 32uy)               // msi_vectors
        Marshal.WriteByte(c, 10, 1uy)               // msi_64bit
        Marshal.WriteByte(c, 11, 1uy)               // msi_maskable
        Marshal.WriteByte(c, 12, 0uy)
        Marshal.WriteByte(c, 13, 0uy)
        Marshal.WriteByte(c, 14, 0uy)
        Marshal.WriteByte(c, 15, byte h.Device.Pci.ModelCapHead)
        Marshal.WriteInt16(c, 16, 0s)
        Marshal.WriteByte(c, 18, 1uy)               // INTA#
        Marshal.WriteInt32(c, 20, 0)
        Marshal.WriteInt32(c, 24, 0)
        1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "attach_host_ext" m () (fun h -> if ext <> 0n then h.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_attach")>]
let netAttach (m: nativeint) (net: nativeint) : unit =
    withHost "net_attach" m () (fun h -> if net <> 0n then h.AttachNet net)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_can_receive")>]
let netCanReceive (m: nativeint) : int =
    withHost "net_can_receive" m 0 (fun h -> if h.Started && h.Device.CanReceive then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_receive")>]
let netReceive (m: nativeint) (frame: nativeint) (len: uint32) : int =
    withHost "net_receive" m -1 (fun h ->
        if not h.Started then int len
        else
            let b = Array.zeroCreate<byte> (int len)
            Marshal.Copy(frame, b, 0, int len)
            h.Device.Receive(b, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_link_changed")>]
let netLinkChanged (m: nativeint) (up: int) : unit =
    withHost "net_link_changed" m () (fun h -> h.LinkChanged(up <> 0))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "bar_count" m 0 (fun _ -> 2)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "bar_info" m () (fun _ ->
        let mutable s = BarStruct()
        // BAR0: 1 MiB 64-bit prefetchable; BAR2: 32 KiB 64-bit non-prefetchable
        s.Index <- (if i = 0 then 0u else 2u)
        s.Is64 <- 1u
        s.Prefetch <- (if i = 0 then 1u else 0u)
        s.Flags <- 0u
        s.Size <- (if i = 0 then Regs.barSize else Regs.bar2Size)
        NativePtr.write (NativePtr.ofNativeInt<BarStruct> out) s)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "config_read" m 0 (fun h ->
        match h.Device.Pci.Read(int off, int len) with
        | Some v ->
            NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
            1
        | None -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "config_write" m () (fun h -> h.Device.Pci.Write(int off, int len, value))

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

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "control" m 1 (fun h ->
        if not h.Started then 1
        else h.Device.Control(if cmd = 0n then "" else Marshal.PtrToStringUTF8 cmd))
