/// NativeAOT C ABI (libfakexhci.so) of the xHCI model: the fakegpu_* entry
/// points of models/gpu/qemu/abi/fsc_pci_model.h, for QEMU's fsc-pci-model.
/// Every entry point catches all exceptions so none unwinds into QEMU.
module FakeXhci.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open FakeUsb.Native
open FakeXhci

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IntOfOpaqueFn = delegate of nativeint -> int

[<AllowNullLiteral>]
type XhciHost(h: HostStruct, argv: string[]) =
    do
        if h.DmaRead = 0n || h.DmaWrite = 0n || h.IrqRaise = 0n || h.ClockNowNs = 0n || h.TimerArm = 0n then
            failwith "fakegpu_host lacks a required callback"
    let opaque = h.Opaque
    let dmaRead = Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaRead
    let dmaWrite = Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaWrite
    let irqRaise = Marshal.GetDelegateForFunctionPointer<IntArgFn> h.IrqRaise
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))
    // fsc_host_ext
    let mutable extOpaque = 0n
    let mutable irqMode : IntOfOpaqueFn = null
    let mutable setLevel : IntArgFn = null
    let mutable finished = false
    let pinned (b: byte[]) off (f: nativeint -> int) =
        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
        try f (gh.AddrOfPinnedObject() + nativeint off) = 0 finally gh.Free()
    let host =
        { new IXhciHost with
            member _.DmaRead(a, b, o, n) = pinned b o (fun p -> dmaRead.Invoke(opaque, a, p, uint64 n))
            member _.DmaWrite(a, b, o, n) = pinned b o (fun p -> dmaWrite.Invoke(opaque, a, p, uint64 n))
            member _.IrqRaise v =
                // a function with fewer MSI messages than interrupters aliases them to message 0
                let single = not (isNull irqMode) && irqMode.Invoke extOpaque = 1
                irqRaise.Invoke(opaque, (if single then 0 else v))
            member _.IrqSetLevel on =
                if not (isNull setLevel) then setLevel.Invoke(extOpaque, (if on then 1 else 0))
                elif on then irqRaise.Invoke(opaque, 0)
            member _.MsgIrqEnabled() =
                not (isNull irqMode) && (match irqMode.Invoke extOpaque with 1 | 2 -> true | _ -> false) }
    let ctrl = XhciController(host, clock, XhciOptions.parse argv, Log.line)

    member _.Ctrl = ctrl
    member _.OnTimer() = clock.OnTimer()
    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            if size >= 40 then
                let im, sl = Marshal.ReadIntPtr(ext, 8), Marshal.ReadIntPtr(ext, 16)
                extOpaque <- Marshal.ReadIntPtr(ext, 32)
                if im <> 0n then irqMode <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn> im
                if sl <> 0n then setLevel <- Marshal.GetDelegateForFunctionPointer<IntArgFn> sl
            if size >= 56 then
                let lp = Marshal.ReadIntPtr(ext, 40)
                if lp <> 0n then
                    let lf = Marshal.GetDelegateForFunctionPointer<LogFn> lp
                    let op = extOpaque
                    Log.setSink (fun level msg ->
                        let b = Text.Encoding.UTF8.GetBytes(msg + "\000")
                        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                        try lf.Invoke(op, level, gh.AddrOfPinnedObject()) finally gh.Free())
    member _.Finish() =
        if not finished then
            finished <- true
            ctrl.Finish()
            Log.line ((if ctrl.Lint = 0 then "PASS " else "FAIL ") + ctrl.Summary())

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        Log.line ("HWLINT " + name + " failed: " + ex.ToString())
        fallback
let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: XhciHost -> 'a) : 'a =
    guard name fallback (fun () ->
        if m = 0n then fallback
        else
            match GCHandle.FromIntPtr(m).Target with
            | :? XhciHost as h -> f h
            | _ -> fallback)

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
        GCHandle.ToIntPtr(GCHandle.Alloc(XhciHost(hs, args))))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    withHost "fakegpu_destroy" m () (fun h ->
        h.Finish()
        GCHandle.FromIntPtr(m).Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "fakegpu_attach_host_ext" m () (fun h -> h.AttachExt ext)

// QEMU's generic xHCI identity, which no Linux quirk table singles out
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (_m: nativeint) : uint16 = 0x1b36us
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (_m: nativeint) : uint16 = 0x000dus
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (_m: nativeint) : uint32 = 0x0c0330u
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (_m: nativeint) : byte = 1uy
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (_m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    if svid <> 0n then Marshal.WriteInt16(svid, 0x1af4s)
    if ssid <> 0n then Marshal.WriteInt16(ssid, 0x1100s)
    1

/// fsc_pci_caps: MSI-X (table and PBA in BAR0), MSI with one message, INTA#.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (out: nativeint) : int =
    withHost "fakegpu_pci_caps" m 0 (fun h ->
        if out = 0n || Marshal.ReadInt32(out, 0) < 28 then 0
        else
            let o = h.Ctrl.Options
            Marshal.WriteInt32(out, 4, (if o.Msi then 1 else 0) ||| (if o.Msix then 2 else 0))
            Marshal.WriteByte(out, 8, byte Regs.CfgMsi)
            Marshal.WriteByte(out, 9, 1uy)
            Marshal.WriteByte(out, 10, 1uy)
            Marshal.WriteByte(out, 11, 0uy)
            Marshal.WriteByte(out, 12, byte Regs.CfgMsix)
            Marshal.WriteByte(out, 13, 0uy)
            Marshal.WriteByte(out, 14, 0uy)
            Marshal.WriteByte(out, 15, byte Regs.CfgPm)
            Marshal.WriteInt16(out, 16, int16 o.Intrs)
            Marshal.WriteByte(out, 18, 1uy)
            Marshal.WriteInt32(out, 20, Regs.MsixTable)
            Marshal.WriteInt32(out, 24, Regs.MsixPba)
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (_m: nativeint) : int = 1
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (_m: nativeint) (i: int) (out: nativeint) : unit =
    if i = 0 && out <> 0n then
        Marshal.WriteInt32(out, 0, 0)
        Marshal.WriteInt32(out, 4, 1)       // 64-bit
        Marshal.WriteInt32(out, 8, 0)
        Marshal.WriteInt32(out, 12, 0)
        Marshal.WriteInt64(out, 16, int64 Regs.BarSize)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "fakegpu_config_read" m 0 (fun h ->
        match h.Ctrl.ConfigRead(int off, int len) with
        | ValueSome v ->
            if value <> 0n then Marshal.WriteInt32(value, int v)
            1
        | ValueNone -> 0)
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "fakegpu_config_write" m () (fun h -> h.Ctrl.ConfigWrite(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (_bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_read" m () (fun h ->
        let b = Array.zeroCreate<byte> (int len)
        h.Ctrl.BarRead(off, b)
        Marshal.Copy(b, 0, buf, b.Length))
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (_bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_write" m () (fun h ->
        let b = Array.zeroCreate<byte> (int len)
        Marshal.Copy(buf, b, 0, b.Length)
        h.Ctrl.BarWrite(off, b))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "fakegpu_reset" m () (fun h -> h.Ctrl.Reset())
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit = withHost "fakegpu_start" m () (fun h -> h.Ctrl.Reset())
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "fakegpu_stop" m () (fun h -> h.Finish())
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "fakegpu_on_timer" m () (fun h -> h.OnTimer())
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "fakegpu_passed" m 0 (fun h -> if h.Ctrl.Lint = 0 then 1 else 0)
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "fakegpu_control" m -1 (fun h -> if cmd = 0n then -1 else h.Ctrl.Command(Marshal.PtrToStringUTF8 cmd))
