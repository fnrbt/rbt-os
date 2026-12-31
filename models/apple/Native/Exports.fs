module FakeApple.Native.Exports

#nowarn "9"

open System
open System.Text
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

let private getHost (m: nativeint) : NativeHost voption =
    if m = 0n then ValueNone
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? NativeHost as h -> ValueSome h
        | _ -> ValueNone

let inline private guard (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        Console.Error.WriteLine("[fakeapple] exception: " + ex.ToString())
        fallback

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_abi_version")>]
let abiVersion () : uint32 = 1u

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_create")>]
let create (hostPtr: nativeint) : nativeint =
    guard 0n (fun () ->
        if hostPtr = 0n then 0n
        else
            let hs = NativePtr.read (NativePtr.ofNativeInt<HostStruct> hostPtr)
            let h = NativeHost(hs)
            h.Init()
            GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_destroy")>]
let destroy (m: nativeint) : unit =
    guard () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr(m)
            gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_mmio_read")>]
let mmioRead (m: nativeint) (devId: int32) (off: uint64) (size: uint32) : uint64 =
    guard 0UL (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.MmioRead(devId, off, size)
        | ValueNone -> 0UL)

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_mmio_write")>]
let mmioWrite (m: nativeint) (devId: int32) (off: uint64) (value: uint64) (size: uint32) : unit =
    guard () (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.MmioWrite(devId, off, value, size)
        | ValueNone -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_sysreg_read")>]
let sysregRead (m: nativeint) (cpu: int32) (regId: uint32) : uint64 =
    guard 0UL (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.SysRegRead(cpu, regId)
        | ValueNone -> 0UL)

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_sysreg_write")>]
let sysregWrite (m: nativeint) (cpu: int32) (regId: uint32) (value: uint64) : unit =
    guard () (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.SysRegWrite(cpu, regId, value)
        | ValueNone -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_uart_rx_push")>]
let uartRxPush (m: nativeint) (ch: byte) : unit =
    guard () (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.UartRxPush(ch)
        | ValueNone -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_set_hw_irq")>]
let setHwIrq (m: nativeint) (die: int32) (irq: int32) (level: int32) : unit =
    guard () (fun () ->
        match getHost m with
        | ValueSome h -> h.Model.SetHwIrq(die, irq, level <> 0)
        | ValueNone -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakeapple_get_stats")>]
let getStats (m: nativeint) (buf: nativeint) (buflen: int32) : int32 =
    guard 0 (fun () ->
        match getHost m with
        | ValueSome h when buf <> 0n && buflen > 1 ->
            let s = h.Model.FormatStats()
            let bytes = Encoding.UTF8.GetBytes(s)
            let n = min bytes.Length (buflen - 1)
            Marshal.Copy(bytes, 0, buf, n)
            Marshal.WriteByte(buf, n, 0uy)
            n
        | _ -> 0)
