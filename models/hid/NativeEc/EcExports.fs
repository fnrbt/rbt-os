/// C ABI of the ACPI EC model (models/gpu/qemu/abi/fsc_pci_model.h, draft 6:
/// fsc-platform-model).  Every entry point catches all exceptions.
module FakeHid.Native.EcExports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

let private host (m: nativeint) : EcHost =
    if m = 0n then null
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? EcHost as h -> h
        | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        Log.line (name + " failed: " + ex.ToString())
        fallback

let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: EcHost -> 'a) : 'a =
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
        let h = EcHost(hs, args)
        GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr m
            try
                match gh.Target with
                | :? EcHost as h -> h.Finish()
                | _ -> ()
            finally gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "fakegpu_attach_host_ext" m () (fun h -> h.AttachExt ext)

// PCI identity: unused by fsc-platform-model; neutral values in case a
// PCI host loads this model (the fallback in the draft-6 discussion).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (_m: nativeint) : uint16 = 0x1b36us

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (_m: nativeint) : uint16 = 0x0fecus

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (_m: nativeint) : uint32 = 0xff0000u

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (_m: nativeint) : int = 0

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (_m: nativeint) (_i: int) (_out: nativeint) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (_m: nativeint) (_bar: int) (_off: uint64) (buf: nativeint) (len: uint32) : unit =
    if buf <> 0n then for i in 0 .. int len - 1 do Marshal.WriteByte(buf, i, 0xffuy)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (_m: nativeint) (_bar: int) (_off: uint64) (_buf: nativeint) (_len: uint32) : unit = ()

// draft 6: fixed legacy I/O windows outside any BAR
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_count")>]
let auxIoCount (m: nativeint) : int = withHost "fakegpu_aux_io_count" m 0 (fun h -> h.Model.AuxIo.Length)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_info")>]
let auxIoInfo (m: nativeint) (i: int) (port: nativeint) (size: nativeint) : unit =
    withHost "fakegpu_aux_io_info" m () (fun h ->
        let w = h.Model.AuxIo
        let (p, s) = if i >= 0 && i < w.Length then w.[i] else (0us, 0us)
        if port <> 0n then Marshal.WriteInt16(port, int16 p)
        if size <> 0n then Marshal.WriteInt16(size, int16 s))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_read")>]
let auxIoRead (m: nativeint) (i: int) (off: uint16) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_io_read" m () (fun h ->
        if buf <> 0n then
            for k in 0 .. int len - 1 do
                Marshal.WriteByte(buf, k, h.Model.IoRead(i, int off + k)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_write")>]
let auxIoWrite (m: nativeint) (i: int) (off: uint16) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_io_write" m () (fun h ->
        if buf <> 0n then
            for k in 0 .. int len - 1 do
                h.Model.IoWrite(i, int off + k, Marshal.ReadByte(buf, k)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "fakegpu_control" m -1 (fun h ->
        if cmd = 0n then -1 else h.Model.Control(Marshal.PtrToStringUTF8 cmd))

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
