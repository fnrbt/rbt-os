/// NativeAOT C ABI wrapper (libfakenvme.so) conforming to models/gpu/qemu/abi/fsc_pci_model.h.
/// Every exported entry point catches all exceptions so managed exceptions never unwind into C/QEMU.
namespace FakeNvme.Native

#nowarn "9"

open System
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeNvme
open FakeNvme.NvmeRegs

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaReadFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaWriteFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqRaiseFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TimerArmFn = delegate of nativeint * int64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqModeFn = delegate of nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqSetLevelFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type MsixMaskedFn = delegate of nativeint * int -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LogFn = delegate of nativeint * int * nativeint -> unit

/// Matches `fakegpu_host` in models/gpu/qemu/abi/fakegpu_model.h (x86-64 SysV ABI).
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
    let mutable private sink : (int -> string -> unit) option = None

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
                finally h.Free()
            with _ -> ())

    let setSink (f: int -> string -> unit) = sink <- Some f

    let line (msg: string) =
        let prefixed = "[fakenvme] " + msg
        match sink with
        | Some f -> f 0 prefixed
        | None -> stderr prefixed

[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    let req (p: nativeint) (name: string) =
        if p = 0n then failwith ("fakegpu_host." + name + " is NULL")
    do
        req h.DmaRead "dma_read"
        req h.DmaWrite "dma_write"
        req h.IrqRaise "irq_raise"
        req h.ClockNowNs "clock_now_ns"

    let opaque = h.Opaque
    let dmaReadFn = Marshal.GetDelegateForFunctionPointer<DmaReadFn> h.DmaRead
    let dmaWriteFn = Marshal.GetDelegateForFunctionPointer<DmaWriteFn> h.DmaWrite
    let irqRaiseFn = Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise
    let clockNowFn = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs

    // Optional fsc_host_ext callbacks
    let mutable extOpaque = 0n
    let mutable irqModeFn : IrqModeFn = null
    let mutable setLevelFn : IrqSetLevelFn = null
    let mutable msixMaskedFn : MsixMaskedFn = null
    let mutable finished = false

    let hostAdapter =
        { new INvmeHost with
            member _.DmaRead(addr, dst, off, len) =
                if len <= 0 then 0
                elif off < 0 || off + len > dst.Length then -1
                else
                    let gh = GCHandle.Alloc(dst, GCHandleType.Pinned)
                    try
                        dmaReadFn.Invoke(opaque, addr, gh.AddrOfPinnedObject() + nativeint off, uint64 len)
                    finally gh.Free()

            member _.DmaWrite(addr, src, off, len) =
                if len <= 0 then 0
                elif off < 0 || off + len > src.Length then -1
                else
                    let gh = GCHandle.Alloc(src, GCHandleType.Pinned)
                    try
                        dmaWriteFn.Invoke(opaque, addr, gh.AddrOfPinnedObject() + nativeint off, uint64 len)
                    finally gh.Free()

            member _.IrqRaise(vector) =
                irqRaiseFn.Invoke(opaque, vector)

            member _.IrqSetLevel(asserted) =
                if not (isNull setLevelFn) then
                    setLevelFn.Invoke(extOpaque, if asserted then 1 else 0)
                elif asserted then
                    irqRaiseFn.Invoke(opaque, 0)

            member _.IrqMode() =
                if not (isNull irqModeFn) then irqModeFn.Invoke(extOpaque)
                else IrqModeIntx

            member _.MsixVectorMasked(vector) =
                if not (isNull msixMaskedFn) then msixMaskedFn.Invoke(extOpaque, vector) <> 0
                else false

            member _.ClockNowNs() = clockNowFn.Invoke(opaque)
            member _.Log(msg) = Log.line msg }

    let opts = { NvmeOptions.ParseArgs argv with HostOwnsPciCaps = true }
    let ctrl = NvmeController(hostAdapter, opts)

    member _.Controller = ctrl

    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            if size >= 40 then
                let im = Marshal.ReadIntPtr(ext, 8)
                let sl = Marshal.ReadIntPtr(ext, 16)
                let mm = Marshal.ReadIntPtr(ext, 24)
                extOpaque <- Marshal.ReadIntPtr(ext, 32)
                if im <> 0n then irqModeFn <- Marshal.GetDelegateForFunctionPointer<IrqModeFn> im
                if sl <> 0n then setLevelFn <- Marshal.GetDelegateForFunctionPointer<IrqSetLevelFn> sl
                if mm <> 0n then msixMaskedFn <- Marshal.GetDelegateForFunctionPointer<MsixMaskedFn> mm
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

    member _.ConfigRead(off: int, len: int) = ctrl.ConfigRead(off, len)
    member _.ConfigWrite(off: int, len: int, v: uint32) = ctrl.ConfigWrite(off, len, v)

    member _.BarRead(bar: int, off: uint64, buf: nativeint, len: int) =
        let b = Array.zeroCreate<byte> len
        if bar = 0 && off + uint64 len <= ctrl.Bar0Size then
            ctrl.BarRead(off, b)
        else
            Array.fill b 0 len 0xFFuy
        Marshal.Copy(b, 0, buf, len)

    member _.BarWrite(bar: int, off: uint64, buf: nativeint, len: int) =
        if bar = 0 && off + uint64 len <= ctrl.Bar0Size then
            let b = Array.zeroCreate<byte> len
            Marshal.Copy(buf, b, 0, len)
            ctrl.BarWrite(off, b)

    member _.Reset() = ctrl.Reset()
    member _.Start() = ()
    member _.OnTimer() = ()
    member _.Control(cmd: string) = ctrl.HandleControl(cmd)
    member _.Passed = ctrl.Passed

    member _.Finish() =
        if not finished then
            finished <- true
            Log.line ("summary " + ctrl.Summary())

module Exports =

    let private hostOf (m: nativeint) : NativeHost =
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
            let h = hostOf m
            if isNull h then fallback else f h)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_abi_version")>]
    let abiVersion () : uint32 = 1u

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_create")>]
    let create (hostPtr: nativeint) (argc: int) (argv: nativeint) : nativeint =
        guard "fakegpu_create" 0n (fun () ->
            if hostPtr = 0n then failwith "host is NULL"
            let hs = NativePtr.read (NativePtr.ofNativeInt<HostStruct> hostPtr)
            let args =
                if argc <= 0 || argv = 0n then [||]
                else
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
    let vendorId (m: nativeint) : uint16 =
        withHost "fakegpu_vendor_id" m 0us (fun h -> h.Controller.VendorId)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
    let deviceId (m: nativeint) : uint16 =
        withHost "fakegpu_device_id" m 0us (fun h -> h.Controller.DeviceId)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
    let classCode (m: nativeint) : uint32 =
        withHost "fakegpu_class_code" m 0u (fun h -> h.Controller.ClassCode)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
    let revision (m: nativeint) : byte =
        withHost "fakegpu_revision" m 1uy (fun h -> h.Controller.Revision)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
    let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
        withHost "fakegpu_subsystem" m 0 (fun h ->
            let (v, d) = h.Controller.Subsystem
            if svid <> 0n then Marshal.WriteInt16(svid, int16 v)
            if ssid <> 0n then Marshal.WriteInt16(ssid, int16 d)
            1)

    /// Reports MSI (at 0x50, 16 vectors, 64-bit, maskable) and MSI-X (at 0x70, 16 vectors,
    /// BAR0 table=0x2000, PBA=0x3000), chaining model capabilities from 0x40 (PM -> PCIe).
    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
    let pciCaps (m: nativeint) (out: nativeint) : int =
        withHost "fakegpu_pci_caps" m 0 (fun _ ->
            if out = 0n then 0
            else
                let inSize = Marshal.ReadInt32(out, 0)
                if inSize < 28 then 0
                else
                    Marshal.WriteInt32(out, 4, 3)                  // FSC_CAP_MSI | FSC_CAP_MSIX
                    Marshal.WriteByte(out, 8, byte PciCapMsiOff)   // msi_off
                    Marshal.WriteByte(out, 9, MsiVectors)          // msi_vectors
                    Marshal.WriteByte(out, 10, 1uy)                // msi_64bit
                    Marshal.WriteByte(out, 11, 1uy)                // msi_maskable
                    Marshal.WriteByte(out, 12, byte PciCapMsixOff) // msix_off
                    Marshal.WriteByte(out, 13, MsixTableBar)       // msix_table_bar
                    Marshal.WriteByte(out, 14, MsixPbaBar)         // msix_pba_bar
                    Marshal.WriteByte(out, 15, byte PciCapPmOff)   // model_cap_head (0x40 PM -> 0x80 PCIe)
                    Marshal.WriteInt16(out, 16, int16 MsixVectors) // msix_vectors
                    Marshal.WriteByte(out, 18, 1uy)                // intx_pin = INTA#
                    Marshal.WriteByte(out, 19, 0uy)                // reserved0
                    Marshal.WriteInt32(out, 20, int MsixTableOff)  // msix_table_off
                    Marshal.WriteInt32(out, 24, int MsixPbaOff)    // msix_pba_off
                    1)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
    let barCount (m: nativeint) : int =
        withHost "fakegpu_bar_count" m 0 (fun _ -> 1)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
    let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
        withHost "fakegpu_bar_info" m () (fun h ->
            if out <> 0n && i = 0 then
                Marshal.WriteInt32(out, 0, 0)                      // index = 0
                Marshal.WriteInt32(out, 4, 1)                      // is64 = 1
                Marshal.WriteInt32(out, 8, 0)                      // prefetch = 0
                Marshal.WriteInt32(out, 12, 0)                     // flags = 0 (MMIO)
                Marshal.WriteInt64(out, 16, int64 h.Controller.Bar0Size))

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
        withHost "fakegpu_bar_read" m () (fun h ->
            if buf <> 0n && len > 0u then h.BarRead(bar, off, buf, int len))

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
    let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
        withHost "fakegpu_bar_write" m () (fun h ->
            if buf <> 0n && len > 0u then h.BarWrite(bar, off, buf, int len))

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
    let onTimer (m: nativeint) : unit =
        withHost "fakegpu_on_timer" m () (fun h -> h.OnTimer())

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
    let passed (m: nativeint) : int =
        withHost "fakegpu_passed" m 0 (fun h -> if h.Passed then 1 else 0)

    [<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
    let control (m: nativeint) (cmd: nativeint) : int =
        withHost "fakegpu_control" m -1 (fun h ->
            if cmd = 0n then -1
            else
                let s = Marshal.PtrToStringUTF8 cmd
                h.Control(s))
