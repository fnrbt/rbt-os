/// The C ABI (fakegpu_model.h life cycle + fsc_usb_model.h) for the Bluetooth
/// dongle model.  Every entry point catches all exceptions and returns a
/// neutral value (STALL for transfers) so a model bug never unwinds into QEMU.
module FakeBt.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open FakeBt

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

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "fakegpu_reset" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit = withHost "fakegpu_start" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "fakegpu_stop" m () (fun h -> h.Finish())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "fakegpu_on_timer" m () (fun h -> h.OnTimer())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "fakegpu_passed" m 0 (fun h -> if h.Passed then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "fakegpu_control" m -1 (fun h ->
        let s = if cmd = 0n then "" else Marshal.PtrToStringUTF8 cmd
        h.Model.Command s)

// ---------------------------------------------------------- fsc_usb_model.h

/// fsc_usb_info { u32 size, abi, speedmask, flags; char product[32] }
[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_get_info")>]
let getInfo (m: nativeint) (out: nativeint) : int =
    withHost "fsc_usb_get_info" m 0 (fun h ->
        if out = 0n then 0
        else
            Marshal.WriteInt32(out, 4, 1)
            Marshal.WriteInt32(out, 8, h.Model.Usb.Speedmask)
            Marshal.WriteInt32(out, 12, 0)
            let name = Text.Encoding.UTF8.GetBytes(h.Model.ProductName)
            let n = min 31 name.Length
            Marshal.Copy(name, 0, out + 16n, n)
            Marshal.WriteByte(out, 16 + n, 0uy)
            1)

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_attach_host")>]
let attachHost (m: nativeint) (p: nativeint) : unit =
    withHost "fsc_usb_attach_host" m () (fun h -> h.AttachUsb p)

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_control")>]
let usbControl (m: nativeint) (setup: nativeint) (data: nativeint) (len: uint32) : int =
    withHost "fsc_usb_control" m -1 (fun h ->
        let s = Array.zeroCreate<byte> 8
        Marshal.Copy(setup, s, 0, 8)
        let n = int len
        let buf = Array.zeroCreate<byte> (max n 1)
        let dirIn = s.[0] &&& 0x80uy <> 0uy
        if not dirIn && n > 0 && data <> 0n then Marshal.Copy(data, buf, 0, n)
        let rc = h.Model.Usb.Control(s, buf, n)
        if dirIn && rc > 0 && data <> 0n then Marshal.Copy(buf, 0, data, min rc n)
        rc)

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_data")>]
let usbData (m: nativeint) (ep: int) (buf: nativeint) (len: uint32) (_flags: uint32) : int =
    withHost "fsc_usb_data" m -1 (fun h ->
        let n = int len
        let b = h.Buffer n
        if ep &&& 0x80 <> 0 then
            let rc = h.Model.Usb.DataIn(ep, b, n)
            if rc > 0 then Marshal.Copy(b, 0, buf, min rc n)
            rc
        else
            if n > 0 then Marshal.Copy(buf, b, 0, n)
            h.Model.Usb.DataOut(ep, b, n))

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_config_desc")>]
let configDesc (m: nativeint) (value: int) (buf: nativeint) (len: uint32) : int =
    withHost "fsc_usb_config_desc" m 0 (fun h ->
        let c = h.Model.Usb.ConfigDescriptor value
        if c.Length > 0 && buf <> 0n then Marshal.Copy(c, 0, buf, min c.Length (int len))
        c.Length)

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_port_reset")>]
let portReset (m: nativeint) : unit = withHost "fsc_usb_port_reset" m () (fun h -> h.Model.Usb.PortReset())

[<UnmanagedCallersOnly(EntryPoint = "fsc_usb_attached")>]
let attached (m: nativeint) (speed: int) : unit = withHost "fsc_usb_attached" m () (fun h -> if speed < 0 then h.Model.Usb.Detached())
