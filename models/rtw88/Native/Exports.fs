/// NativeAOT C ABI wrapper (fakegpu_model.h + fsc_pci_model.h) for the
/// Realtek RTL8822BE (10ec:b822) PCIe 802.11ac Wi-Fi device model (`Rtw88Device`).
module FakeRtw88.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeRtw88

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
    let line (msg: string) = raw ("[fakertw88] " + msg)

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

module private ExtLayout =
    let OffSize = 0
    let OffIrqMode = 8
    let OffIrqSetLevel = 16
    let OffOpaque = 32
    let OffLog = 40
    let OffInstanceId = 48

module private NetLayout =
    let OffSize = 0
    let OffOpaque = 8
    let OffSend = 16
    let OffRxReady = 24
    let OffLinkUp = 32
    let OffMac = 40
    let OffHasBackend = 46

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
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private SendFn = delegate of nativeint * nativeint * uint32 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private VoidOfOpaqueFn = delegate of nativeint -> unit

let private parseMac (s: string) : byte[] option =
    let parts = s.Split(':')
    if parts.Length <> 6 then None
    else
        let out = Array.zeroCreate<byte> 6
        let mutable ok = true
        for i in 0 .. 5 do
            match Byte.TryParse(parts.[i], Globalization.NumberStyles.HexNumber, Globalization.CultureInfo.InvariantCulture) with
            | true, v -> out.[i] <- v
            | _ -> ok <- false
        if ok then Some out else None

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
    let mutable instanceId = "rtw88"

    let mutable netOpaque = 0n
    let mutable netSendFn : SendFn = null
    let mutable netRxReadyFn : VoidOfOpaqueFn = null
    let mutable netLinkUpFn : IntOfOpaqueFn = null
    let mutable hasBackend = false
    let mutable linkUp = true
    let mutable started = false
    let mutable stopped = false
    let mutable dmaFailLogged = false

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
                try
                    let p = gh.AddrOfPinnedObject() + nativeint off
                    let rc = fn.Invoke(opaque, addr, p, uint64 len)
                    if rc <> 0 && not dmaFailLogged then
                        dmaFailLogged <- true
                        let dir = if isWrite then "write" else "read"
                        logMsg 1 ($"DMA {dir} 0x{addr:x}+{len} failed (rc={rc})")
                    rc = 0
                finally gh.Free()

    let raiseIrq (asserted: bool) =
        let mode = if isNull irqModeFn then 0 else irqModeFn.Invoke extOpaque
        if mode = 0 && not (isNull setLevelFn) then
            setLevelFn.Invoke(extOpaque, if asserted then 1 else 0)
        elif asserted && not (isNull irqRaiseFn) then
            irqRaiseFn.Invoke(opaque, 0)

    let dmaAdapter =
        { new IRtw88Dma with
            member _.ReadPhys(addr, dst, off, len) = transfer false addr dst off len
            member _.WritePhys(addr, src, off, len) = transfer true addr src off len
            member _.RaiseIrq asserted = raiseIrq asserted }

    let dev = Rtw88Device(dmaAdapter)

    do
        dev.SetTxFrameHook(fun frame ->
            if not (isNull netSendFn) && frame.Length > 0 then
                let gh = GCHandle.Alloc(frame, GCHandleType.Pinned)
                try netSendFn.Invoke(netOpaque, gh.AddrOfPinnedObject(), uint32 frame.Length) |> ignore
                finally gh.Free())
        for raw in argv do
            if not (String.IsNullOrEmpty raw) then
                let arg = raw.Trim()
                if arg = "loopback" || arg = "loopback=1" then dev.LoopbackEnabled <- true
                elif arg = "loopback=0" then dev.LoopbackEnabled <- false
                elif arg = "virtualap" || arg = "virtualap=1" then dev.VirtualApEnabled <- true
                elif arg.StartsWith("mac=", StringComparison.OrdinalIgnoreCase) then
                    match parseMac (arg.Substring 4) with
                    | Some mac -> dev.SetMacAddress mac
                    | None -> logMsg 1 ($"ignoring invalid mac arg: {arg}")

    member _.Device = dev
    member _.Started = started && not stopped

    member _.CanReceive() : bool =
        if not (started && not stopped) then false
        else
            let r = dev.RxRing
            r.Num > 0us && r.Desa <> 0UL && uint16 ((int r.Wp + 1) % int r.Num) <> r.Rp

    member _.AttachExt(p: nativeint) =
        let size = Marshal.ReadInt32(p, ExtLayout.OffSize)
        extOpaque <- Marshal.ReadIntPtr(p, ExtLayout.OffOpaque)
        let fp o = Marshal.ReadIntPtr(p, o)
        if size >= 40 then
            if fp ExtLayout.OffIrqMode <> 0n then
                irqModeFn <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn>(fp ExtLayout.OffIrqMode)
            if fp ExtLayout.OffIrqSetLevel <> 0n then
                setLevelFn <- Marshal.GetDelegateForFunctionPointer<SetLevelFn>(fp ExtLayout.OffIrqSetLevel)
        if size >= 56 then
            if fp ExtLayout.OffLog <> 0n then
                extLogFn <- Marshal.GetDelegateForFunctionPointer<LogFn>(fp ExtLayout.OffLog)
            let idp = fp ExtLayout.OffInstanceId
            if idp <> 0n then
                let id = Marshal.PtrToStringUTF8 idp
                if not (String.IsNullOrEmpty id) then instanceId <- id

    member _.AttachNet(p: nativeint) =
        let size = Marshal.ReadInt32(p, NetLayout.OffSize)
        if size >= 48 then
            netOpaque <- Marshal.ReadIntPtr(p, NetLayout.OffOpaque)
            let fp o = Marshal.ReadIntPtr(p, o)
            if fp NetLayout.OffSend <> 0n then
                netSendFn <- Marshal.GetDelegateForFunctionPointer<SendFn>(fp NetLayout.OffSend)
            if fp NetLayout.OffRxReady <> 0n then
                netRxReadyFn <- Marshal.GetDelegateForFunctionPointer<VoidOfOpaqueFn>(fp NetLayout.OffRxReady)
            if fp NetLayout.OffLinkUp <> 0n then
                netLinkUpFn <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn>(fp NetLayout.OffLinkUp)
                linkUp <- netLinkUpFn.Invoke netOpaque = 1
            let m = Array.init 6 (fun i -> Marshal.ReadByte(p, NetLayout.OffMac + i))
            if Array.exists (fun b -> b <> 0uy) m then
                dev.SetMacAddress m
            hasBackend <- Marshal.ReadByte(p, NetLayout.OffHasBackend) <> 0uy

    member this.NotifyRxReadyIfRoom() =
        if not (isNull netRxReadyFn) && this.CanReceive() then
            netRxReadyFn.Invoke netOpaque

    member _.LinkChanged(up: bool) = linkUp <- up
    member _.Reset() = logMsg 0 "reset"; dev.Reset()
    member _.Start() = if not started then started <- true; logMsg 0 "start"
    member _.Stop() =
        if not stopped then
            stopped <- true
            logMsg 0 ($"stop fw_ready={dev.FwReady} tx={dev.TxFramesCount} rx={dev.RxFramesCount} dma_err={dev.DmaErrorCount}")

    member _.Control(cmd: string) : int =
        if String.IsNullOrWhiteSpace cmd then -1
        else
            match cmd.Trim() with
            | "reset" -> dev.Reset(); 0
            | "loopback on" -> dev.LoopbackEnabled <- true; 0
            | "loopback off" -> dev.LoopbackEnabled <- false; 0
            | "dmafault on" -> dev.InjectDmaFault true; 0
            | "dmafault off" -> dev.InjectDmaFault false; 0
            | "status" ->
                logMsg 0 ($"powered={dev.PoweredOn} fw={dev.FwReady} ch={dev.LastChannel} tx={dev.TxFramesCount} rx={dev.RxFramesCount} dma_err={dev.DmaErrorCount}")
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
let revision (m: nativeint) : byte = withHost "revision" m 0uy (fun _ -> 0uy)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withHost "subsystem" m 0 (fun _ ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 0x10ECs)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 0xB822us)
        1)

/// fsc_pci_caps: MSI at 0x50 (1 vector, 64-bit), model caps at 0x40 (PM -> PCIe 0x70).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withHost "pci_caps" m 0 (fun _ ->
        if c = 0n then 0
        else
            Marshal.WriteInt32(c, 4, 1)      // FSC_CAP_MSI
            Marshal.WriteByte(c, 8, 0x50uy)  // msi_off
            Marshal.WriteByte(c, 9, 1uy)     // msi_vectors
            Marshal.WriteByte(c, 10, 1uy)    // msi_64bit
            Marshal.WriteByte(c, 11, 0uy)    // msi_maskable
            Marshal.WriteByte(c, 15, 0x40uy) // model_cap_head (PM)
            Marshal.WriteByte(c, 18, 1uy)    // INTA#
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "attach_host_ext" m () (fun h -> if ext <> 0n then h.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_attach")>]
let netAttach (m: nativeint) (net: nativeint) : unit =
    withHost "net_attach" m () (fun h -> if net <> 0n then h.AttachNet net)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_can_receive")>]
let netCanReceive (m: nativeint) : int =
    withHost "net_can_receive" m 0 (fun h -> if h.CanReceive() then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_receive")>]
let netReceive (m: nativeint) (frame: nativeint) (len: uint32) : int =
    withHost "net_receive" m -1 (fun h ->
        if not h.Started then int len
        elif frame = 0n || len = 0u || len > 65536u then -1
        else
            let b = Array.zeroCreate<byte> (int len)
            Marshal.Copy(frame, b, 0, int len)
            if h.Device.InjectRxFrame b then int len else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_net_link_changed")>]
let netLinkChanged (m: nativeint) (up: int) : unit =
    withHost "net_link_changed" m () (fun h -> h.LinkChanged(up <> 0))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "bar_count" m 0 (fun _ -> 1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "bar_info" m () (fun h ->
        if i = 0 && out <> 0n then
            let mutable s = BarStruct()
            s.Index <- 2u
            s.Is64 <- 1u
            s.Prefetch <- 0u
            s.Flags <- 0u
            s.Size <- h.Device.Pci.Bar2Size
            NativePtr.write (NativePtr.ofNativeInt<BarStruct> out) s)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "config_read" m 0 (fun h ->
        if value = 0n || len = 0u || len > 4u then 0
        else
            let ioff = int off
            let ilen = int len
            let isModelOwned =
                (ioff >= 0x40 && ioff < 0x50)
                || (ioff >= 0x70 && ioff < 0xB0)
                || (ioff >= 0x100 && ioff + ilen <= 4096)
            if not isModelOwned then 0
            else
                let mutable v = h.Device.Pci.Read(ioff, ilen)
                for i in 0 .. ilen - 1 do
                    let o = ioff + i
                    if o = 0x41 then
                        let shift = i * 8
                        v <- (v &&& ~~~(0xFFu <<< shift)) ||| (0x70u <<< shift)
                    elif o = 0x71 then
                        let shift = i * 8
                        v <- v &&& ~~~(0xFFu <<< shift)
                NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
                1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "config_write" m () (fun h ->
        h.Device.Pci.Write(int off, int len, value)
        if off <= 0x05u && off + len > 0x04u then h.Device.RefreshIrq())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_read" m () (fun h ->
        if buf <> 0n && len > 0u then
            let b = Array.zeroCreate<byte> (int len)
            if bar = 2 then h.Device.BarRead(off, b, int len)
            Marshal.Copy(b, 0, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "bar_write" m () (fun h ->
        if bar = 2 && buf <> 0n && len > 0u then
            let b = Array.zeroCreate<byte> (int len)
            Marshal.Copy(buf, b, 0, int len)
            h.Device.BarWrite(off, b, int len)
            if uint32 off = 0x03B4u then h.NotifyRxReadyIfRoom())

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
    withHost "passed" m 0 (fun h -> if h.Device.FwReady && h.Device.DmaErrorCount = 0 then 1 else 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "control" m -1 (fun h -> if cmd = 0n then -1 else h.Control(Marshal.PtrToStringUTF8 cmd))
