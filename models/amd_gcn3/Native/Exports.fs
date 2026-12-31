/// NativeAOT C ABI wrapper (fakegpu_model.h + fsc_pci_model.h) for the
/// AMD Radeon R9 M395X (1002:6938, gfx802 Tonga) GPU hardware model (`TongaDevice`).
module FakeAmdGcn3.Native.Exports

#nowarn "9"

open System
open System.Globalization
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeAmdGcn3

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

module private Log =
    let private gate = obj ()
    let raw (text: string) =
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
    let line (msg: string) = raw ("[fakeamdgcn3] " + msg)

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

[<Struct; StructLayout(LayoutKind.Sequential)>]
type BarStruct =
    val mutable Index: uint32
    val mutable Is64: uint32
    val mutable Prefetch: uint32
    val mutable Flags: uint32
    val mutable Size: uint64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private DmaFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IrqRaiseFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IntOfOpaqueFn = delegate of nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private SetLevelFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private LogFn = delegate of nativeint * int * nativeint -> unit

[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    let opaque = h.Opaque
    let dmaReadFn = if h.DmaRead <> 0n then Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaRead else null
    let dmaWriteFn = if h.DmaWrite <> 0n then Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaWrite else null
    let irqRaiseFn = if h.IrqRaise <> 0n then Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise else null

    let mutable extOpaque = 0n
    let mutable irqModeFn : IntOfOpaqueFn = null
    let mutable setLevelFn : SetLevelFn = null
    let mutable extLogFn : LogFn = null
    let mutable started = false
    let mutable stopped = false

    let mutable configuredDid = 0x6938us
    let mutable configuredW = 5120
    let mutable configuredH = 2880
    do
        for raw in argv do
            if not (String.IsNullOrEmpty raw) then
                let arg = raw.Trim()
                if arg.StartsWith("did=", StringComparison.OrdinalIgnoreCase) then
                    let hex = arg.Substring(4).Replace("0x", "").Replace("0X", "")
                    match UInt16.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) with
                    | true, v -> configuredDid <- v
                    | _ -> ()
                elif arg.StartsWith("width=", StringComparison.OrdinalIgnoreCase) then
                    match Int32.TryParse(arg.Substring 6, CultureInfo.InvariantCulture) with
                    | true, v when v > 0 -> configuredW <- v
                    | _ -> ()
                elif arg.StartsWith("height=", StringComparison.OrdinalIgnoreCase) then
                    match Int32.TryParse(arg.Substring 7, CultureInfo.InvariantCulture) with
                    | true, v when v > 0 -> configuredH <- v
                    | _ -> ()

    let logMsg (level: int) (msg: string) =
        if not (isNull extLogFn) then
            let b = Encoding.UTF8.GetBytes(msg + "\000")
            let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
            try extLogFn.Invoke(extOpaque, level, gh.AddrOfPinnedObject())
            finally gh.Free()
        else Log.line msg

    let transfer (isWrite: bool) (addr: uint64) (buf: byte[]) (off: int) (len: int) : bool =
        if len <= 0 then true
        elif off < 0 || off + len > buf.Length then false
        else
            let fn = if isWrite then dmaWriteFn else dmaReadFn
            if isNull fn then false
            else
                let gh = GCHandle.Alloc(buf, GCHandleType.Pinned)
                try fn.Invoke(opaque, addr, gh.AddrOfPinnedObject() + nativeint off, uint64 len) = 0
                finally gh.Free()

    let raiseIrq (asserted: bool) =
        let mode = if isNull irqModeFn then 0 else irqModeFn.Invoke extOpaque
        if mode = 0 && not (isNull setLevelFn) then
            setLevelFn.Invoke(extOpaque, if asserted then 1 else 0)
        elif asserted && not (isNull irqRaiseFn) then
            irqRaiseFn.Invoke(opaque, 0)

    let dmaAdapter =
        { new ITongaHostDma with
            member _.ReadPhys(addr, dst, off, len) = transfer false addr dst off len
            member _.WritePhys(addr, src, off, len) = transfer true addr src off len
            member _.RaiseIrq asserted = raiseIrq asserted }

    let dev = TongaDevice(dmaAdapter, deviceId = configuredDid, gopWidth = configuredW, gopHeight = configuredH)

    member _.Device = dev
    member _.AttachExt(p: nativeint) =
        let size = Marshal.ReadInt32(p, 0)
        extOpaque <- Marshal.ReadIntPtr(p, 32)
        if size >= 40 then
            let m = Marshal.ReadIntPtr(p, 8)
            let s = Marshal.ReadIntPtr(p, 16)
            if m <> 0n then irqModeFn <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn> m
            if s <> 0n then setLevelFn <- Marshal.GetDelegateForFunctionPointer<SetLevelFn> s
        if size >= 56 then
            let l = Marshal.ReadIntPtr(p, 40)
            if l <> 0n then extLogFn <- Marshal.GetDelegateForFunctionPointer<LogFn> l

    member _.Reset() = logMsg 0 "reset"; dev.Reset()
    member _.Start() = if not started then started <- true; logMsg 0 ($"start did=0x{dev.Pci.DeviceId:x4} gop={configuredW}x{configuredH}")
    member _.Stop() =
        if not stopped then
            stopped <- true
            logMsg 0 ($"stop sdma_pkts={dev.SdmaPacketsExecuted} compute={dev.ComputeDispatches} waves={dev.ExecutedWaves} flips={dev.PageFlipCount}")

    member _.Control(cmd: string) : int =
        if String.IsNullOrWhiteSpace cmd then -1
        else
            match cmd.Trim() with
            | "reset" -> dev.Reset(); 0
            | "status" ->
                logMsg 0 ($"did=0x{dev.Pci.DeviceId:x4} tlb={dev.TlbFlushCount} sdma={dev.SdmaPacketsExecuted} compute={dev.ComputeDispatches} waves={dev.ExecutedWaves} flips={dev.PageFlipCount} timing_writes={dev.TimingRegWrites}")
                0
            | _ -> -1

let private getHost (m: nativeint) : NativeHost =
    if m = 0n then null
    else match GCHandle.FromIntPtr(m).Target with :? NativeHost as h -> h | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex -> Log.line (name + " failed: " + ex.ToString()); fallback

let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: NativeHost -> 'a) : 'a =
    guard name fallback (fun () -> let h = getHost m in if isNull h then fallback else f h)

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
        GCHandle.ToIntPtr(GCHandle.Alloc(NativeHost(hs, args))))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr m
            (match gh.Target with :? NativeHost as h -> h.Stop() | _ -> ())
            gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 = withHost "vendor_id" m 0us (fun h -> h.Device.Pci.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 = withHost "device_id" m 0us (fun h -> h.Device.Pci.DeviceId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 = withHost "class_code" m 0u (fun h -> h.Device.Pci.ClassCode)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte = withHost "revision" m 0uy (fun _ -> 0xF1uy)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "subsystem" m 0 (fun h ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 h.Device.Pci.SubsystemVendor)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 h.Device.Pci.SubsystemId)
        1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withHost "pci_caps" m 0 (fun _ ->
        if c = 0n then 0
        else
            Marshal.WriteInt32(c, 4, 1)      // FSC_CAP_MSI
            Marshal.WriteByte(c, 8, 0xA0uy)  // msi_off
            Marshal.WriteByte(c, 9, 1uy)     // msi_vectors
            Marshal.WriteByte(c, 10, 1uy)    // msi_64bit
            Marshal.WriteByte(c, 11, 0uy)    // msi_maskable
            Marshal.WriteByte(c, 15, 0x48uy) // model_cap_head (PM -> PCIe)
            Marshal.WriteByte(c, 18, 1uy)    // INTA#
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "attach_host_ext" m () (fun h -> if ext <> 0n then h.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "bar_count" m 0 (fun _ -> 3)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "bar_info" m () (fun h ->
        if out <> 0n then
            let mutable s = BarStruct()
            match i with
            | 0 ->
                s.Index <- 0u; s.Is64 <- 1u; s.Prefetch <- 1u; s.Flags <- 0u; s.Size <- h.Device.Pci.Bar0Size
            | 1 ->
                s.Index <- 2u; s.Is64 <- 1u; s.Prefetch <- 1u; s.Flags <- 0u; s.Size <- h.Device.Pci.Bar2Size
            | 2 ->
                s.Index <- 5u; s.Is64 <- 0u; s.Prefetch <- 0u; s.Flags <- 0u; s.Size <- h.Device.Pci.Bar5Size
            | _ -> ()
            NativePtr.write (NativePtr.ofNativeInt<BarStruct> out) s)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "config_read" m 0 (fun h ->
        if value = 0n || len = 0u || len > 4u then 0
        else
            let ioff = int off
            let ilen = int len
            let isModelOwned = (ioff >= 0x48 && ioff < 0xA0) || (ioff >= 0x100 && ioff + ilen <= 4096)
            if not isModelOwned then 0
            else
                let v = h.Device.Pci.Read(ioff, ilen)
                NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
                1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "config_write" m () (fun h -> h.Device.Pci.Write(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_read" m () (fun h ->
        if buf <> 0n && len > 0u then
            let b = Array.zeroCreate<byte> (int len)
            h.Device.BarRead(bar, off, b, int len)
            Marshal.Copy(b, 0, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_write" m () (fun h ->
        if buf <> 0n && len > 0u then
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
let onTimer (m: nativeint) : unit = withHost "on_timer" m () (fun _ -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int =
    withHost "passed" m 0 (fun h ->
        if h.Device.DmaErrors = 0 && h.Device.TimingRegWrites = 0 && h.Device.LastComputeError.IsNone then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "control" m -1 (fun h -> if cmd = 0n then -1 else h.Control(Marshal.PtrToStringUTF8 cmd))
