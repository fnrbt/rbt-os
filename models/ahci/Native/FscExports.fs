/// NativeAOT C ABI wrapper (fakegpu_model.h + fsc_pci_model.h) for the
/// FakeAhci AHCI 1.3.1 SATA HBA controller model, allowing QEMU's
/// `fsc-pci-model` device to dlopen() libfakeahci.so directly alongside
/// the standalone fakeahci_* C ABI in Exports.fs.
///
/// Every exported entry point catches all exceptions so managed exceptions
/// never unwind into QEMU.
module FakeAhci.Native.FscExports

#nowarn "9"

open System
open System.Globalization
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeAhci

module private FscLibc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

module private FscLog =
    let private gate = obj ()

    let stderr (text: string) =
        lock gate (fun () ->
            try
                let b = Encoding.UTF8.GetBytes("[fakeahci-fsc] " + text + "\n")
                let h = GCHandle.Alloc(b, GCHandleType.Pinned)
                try
                    let p = h.AddrOfPinnedObject()
                    let mutable off = 0
                    let mutable tries = 0
                    while off < b.Length && tries < 100 do
                        let n = FscLibc.write(2, p + nativeint off, unativeint (b.Length - off))
                        if n > 0n then off <- off + int n else tries <- tries + 1
                finally
                    h.Free()
            with _ -> ())

/// Matches `fakegpu_host` in models/gpu/qemu/abi/fakegpu_model.h (x86-64 SysV ABI).
[<Struct; StructLayout(LayoutKind.Sequential)>]
type FscHostStruct =
    val mutable Opaque: nativeint
    val mutable DmaRead: nativeint
    val mutable DmaWrite: nativeint
    val mutable IrqRaise: nativeint
    val mutable ClockNowNs: nativeint
    val mutable TimerArm: nativeint
    val mutable RamRegionCount: int
    val mutable RamRegionStart: nativeint
    val mutable RamRegionSize: nativeint

/// Matches `fakegpu_bar` in models/gpu/qemu/abi/fakegpu_model.h.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type FscBarStruct =
    val mutable Index: uint32
    val mutable Is64: uint32
    val mutable Prefetch: uint32
    val mutable Flags: uint32
    val mutable Size: uint64

/// fsc_host_ext field offsets (models/gpu/qemu/abi/fsc_pci_model.h).
module private ExtLayout =
    let OffSize = 0
    let OffIrqMode = 8
    let OffIrqSetLevel = 16
    let OffMsixMasked = 24
    let OffOpaque = 32
    let OffLog = 40
    let OffInstanceId = 48

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private DmaFn = delegate of nativeint * uint64 * nativeint * uint64 -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IrqRaiseFn = delegate of nativeint * int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private ClockFn = delegate of nativeint -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private IntOfOpaqueFn = delegate of nativeint -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private SetLevelFn = delegate of nativeint * int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type private ExtLogFn = delegate of nativeint * int * nativeint -> unit

let private roundUpPow2 (v: uint64) (minSize: uint64) : uint64 =
    let target = max v minSize
    let mutable p = 1UL
    while p < target && p <> 0UL do
        p <- p <<< 1
    if p = 0UL then minSize else p

let private parseHexU16 (s: string) (fallback: uint16) : uint16 =
    let t = if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then s.Substring 2 else s
    match UInt16.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture) with
    | true, v -> v
    | _ -> fallback

let private parseArgs (argv: string[]) =
    let mutable cfg = AhciConfig.Default
    // Intel ICH9 AHCI identity by default (class 0x010601 = SATA AHCI 1.0).
    let mutable vid = 0x8086us
    let mutable did = 0x2922us
    let mutable svid = 0x1AF4us
    let mutable ssid = 0x1100us
    let mutable rev = 0x02uy
    let mutable trace = false

    for raw in argv do
        if not (String.IsNullOrEmpty raw) then
            for tok in raw.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries) do
                let arg = tok.Trim()
                let eq = arg.IndexOf '='
                if eq > 0 then
                    let k = arg.Substring(0, eq).ToLowerInvariant()
                    let v = arg.Substring(eq + 1)
                    match k with
                    | "ports" ->
                        match Int32.TryParse v with
                        | true, n when n >= 1 && n <= AhciRegs.MaxPorts -> cfg <- { cfg with PortCount = n }
                        | _ -> ()
                    | "slots" ->
                        match Int32.TryParse v with
                        | true, n when n >= 1 && n <= AhciRegs.MaxCommandSlots -> cfg <- { cfg with CommandSlots = n }
                        | _ -> ()
                    | "sectors" ->
                        match UInt64.TryParse v with
                        | true, n -> cfg <- { cfg with DefaultDiskSectors = n }
                        | _ -> ()
                    | "s64a" -> cfg <- { cfg with Supports64Bit = (v <> "0") }
                    | "bios" -> cfg <- { cfg with BiosOwnedAtPowerOn = (v <> "0") }
                    | "vid" -> vid <- parseHexU16 v vid
                    | "did" -> did <- parseHexU16 v did
                    | "svid" -> svid <- parseHexU16 v svid
                    | "ssid" -> ssid <- parseHexU16 v ssid
                    | "rev" -> rev <- byte (parseHexU16 v (uint16 rev))
                    | "trace" -> trace <- (v <> "0")
                    | _ -> ()
                elif arg.Equals("trace", StringComparison.OrdinalIgnoreCase) then
                    trace <- true

    (cfg, vid, did, svid, ssid, rev, trace)

[<AllowNullLiteral>]
type FscAhciInstance(h: FscHostStruct, argv: string[]) =
    let (cfg, vid, did, svid, ssid, rev, traceMmio) = parseArgs argv
    let opaque = h.Opaque
    let dmaReadFn =
        if h.DmaRead <> 0n then Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaRead else null
    let dmaWriteFn =
        if h.DmaWrite <> 0n then Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaWrite else null
    let irqRaiseFn =
        if h.IrqRaise <> 0n then Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise else null
    let clockNowFn =
        if h.ClockNowNs <> 0n then Marshal.GetDelegateForFunctionPointer<ClockFn> h.ClockNowNs else null

    // fsc_host_ext callbacks
    let mutable extOpaque = 0n
    let mutable irqModeFn : IntOfOpaqueFn = null
    let mutable setLevelFn : SetLevelFn = null
    let mutable extLogFn : ExtLogFn = null
    let mutable instanceId = "ahci"

    let mutable started = false
    let mutable stopped = false
    let mutable lastIrqAsserted = false
    let mutable lastIrqMode = 0
    let mutable dmaFailLogged = false
    let mutable traceCount = 0
    let mutable lastTraceKey = ""
    let mutable pciCmd = 0us

    // ICH9 PCS (0x92) register: low byte = port enable, high byte = port present.
    let portMask =
        if cfg.PortCount >= 8 then 0xFFus
        else uint16 ((1 <<< cfg.PortCount) - 1)
    let mutable ichPcs = portMask ||| (portMask <<< 8)

    let logMsg (level: int) (msg: string) =
        if not (isNull extLogFn) then
            let b = Encoding.UTF8.GetBytes(msg + "\000")
            let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
            try extLogFn.Invoke(extOpaque, level, gh.AddrOfPinnedObject())
            finally gh.Free()
        else
            FscLog.stderr msg

    let currentIrqMode () =
        if isNull irqModeFn then 0 else irqModeFn.Invoke extOpaque

    let setIrq (asserted: bool) =
        let mode = currentIrqMode ()
        if mode = 0 then
            if not (isNull setLevelFn) then
                setLevelFn.Invoke(extOpaque, if asserted then 1 else 0)
            elif asserted && not lastIrqAsserted && not (isNull irqRaiseFn) then
                irqRaiseFn.Invoke(opaque, 0)
        else
            // MSI / MSI-X: edge-triggered message on rising transition.
            if asserted && (not lastIrqAsserted || lastIrqMode <> mode) && not (isNull irqRaiseFn) then
                irqRaiseFn.Invoke(opaque, 0)
        lastIrqAsserted <- asserted
        lastIrqMode <- mode

    let transfer (isWrite: bool) (addr: uint64) (buf: byte[]) (off: int) (len: int) : bool =
        if len = 0 then true
        elif len < 0 || off < 0 || off + len > buf.Length then false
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
                        logMsg 1 ($"DMA {dir} 0x{addr:x}+{len} failed (rc={rc}); further failures not logged")
                    rc = 0
                finally
                    gh.Free()

    let hostAdapter =
        { new IAhciHost with
            member _.DmaRead(addr, dst, off, len) = transfer false addr dst off len
            member _.DmaWrite(addr, src, off, len) = transfer true addr src off len
            member _.IrqSetLevel(asserted) = setIrq asserted
            member _.ClockNowNs() = if isNull clockNowFn then 0L else clockNowFn.Invoke opaque
            member _.Log(msg) = logMsg 0 msg }

    let ctrl = AhciController(hostAdapter, cfg)
    let barSize = roundUpPow2 ctrl.BarSize 0x1000UL

    member _.Controller = ctrl
    member _.VendorId = vid
    member _.DeviceId = did
    member _.SubsystemVendorId = svid
    member _.SubsystemDeviceId = ssid
    member _.Revision = rev
    member _.BarSize = barSize
    member _.InstanceId = instanceId
    member _.Started = started && not stopped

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
                extLogFn <- Marshal.GetDelegateForFunctionPointer<ExtLogFn>(fp ExtLayout.OffLog)
            let idp = fp ExtLayout.OffInstanceId
            if idp <> 0n then
                let id = Marshal.PtrToStringUTF8 idp
                if not (String.IsNullOrEmpty id) then instanceId <- id

    member _.ConfigRead(off: uint32, len: uint32) : (bool * uint32) =
        // Provide ICH9 MAP (0x90) and PCS (0x92) when emulating 8086:2922 so
        // ahci_intel_pcs_quirk sees implemented ports cleanly.
        if vid = 0x8086us && did = 0x2922us && len >= 1u && len <= 4u then
            let ioff = int off
            if ioff >= 0x90 && ioff < 0x94 then
                let reg = 0x40u ||| (uint32 ichPcs <<< 16)
                let shift = (ioff - 0x90) * 8
                let mask =
                    if len = 4u then 0xFFFFFFFFu
                    else (1u <<< (int len * 8)) - 1u
                (true, (reg >>> shift) &&& mask)
            else
                (false, 0u)
        else
            (false, 0u)

    member _.ConfigWrite(off: uint32, len: uint32, value: uint32) =
        if off = 0x04u && len >= 2u then
            pciCmd <- uint16 value
        elif vid = 0x8086us && did = 0x2922us && off = 0x92u && len = 2u then
            // Keep port-present high byte intact while accepting enable writes.
            ichPcs <- (ichPcs &&& 0xFF00us) ||| (uint16 value &&& portMask)
        let mode = currentIrqMode ()
        if mode <> lastIrqMode then
            lastIrqMode <- mode
            lastIrqAsserted <- ctrl.IrqAsserted

    member _.TraceMmio(op: string, off: uint64, len: int, v: uint32) =
        if traceMmio && traceCount < 400 then
            let key = $"{op}:{off:x}:{len}:{v:x}"
            if key <> lastTraceKey then
                lastTraceKey <- key
                traceCount <- traceCount + 1
                logMsg 0 ($"mmio {op} 0x{off:x3} len={len} val=0x{v:x8}")

    member _.Reset() =
        logMsg 0 "reset"
        lastIrqAsserted <- false
        lastIrqMode <- currentIrqMode ()
        ctrl.Reset()

    member _.Start() =
        if not started then
            started <- true
            logMsg 0 ($"start vid=0x{vid:x4} did=0x{did:x4} ports={cfg.PortCount} sectors={cfg.DefaultDiskSectors} bar5=0x{barSize:x} s64a={cfg.Supports64Bit}")

    member _.Stop() =
        if not stopped then
            stopped <- true
            let st = ctrl.Stats
            logMsg 0 ($"stop cmds={st.CommandsCompleted} err={st.CommandsErrored} flushes={st.Flushes} rx={st.BytesRead} tx={st.BytesWritten} hba_resets={st.HbaResets} com_resets={st.ComResets}")

    member _.Passed() =
        if started then 1 else 0

let private getInst (m: nativeint) : FscAhciInstance =
    if m = 0n then null
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? FscAhciInstance as inst -> inst
        | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        FscLog.stderr (name + " failed: " + ex.ToString())
        fallback

let inline private withInst (name: string) (m: nativeint) (fallback: 'a) (f: FscAhciInstance -> 'a) : 'a =
    guard name fallback (fun () ->
        let inst = getInst m
        if isNull inst then fallback else f inst)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_abi_version")>]
let abiVersion () : uint32 = 1u

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_create")>]
let create (hostPtr: nativeint) (argc: int) (argv: nativeint) : nativeint =
    guard "fakegpu_create" 0n (fun () ->
        if hostPtr = 0n then failwith "host is NULL"
        let hs = NativePtr.read (NativePtr.ofNativeInt<FscHostStruct> hostPtr)
        let args =
            [| for i in 0 .. argc - 1 ->
                 let p = Marshal.ReadIntPtr(argv, i * IntPtr.Size)
                 if p = 0n then "" else Marshal.PtrToStringUTF8 p |]
        let inst = FscAhciInstance(hs, args)
        GCHandle.ToIntPtr(GCHandle.Alloc(inst)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr m
            (match gh.Target with :? FscAhciInstance as inst -> inst.Stop() | _ -> ())
            gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 =
    withInst "vendor_id" m 0us (fun inst -> inst.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 =
    withInst "device_id" m 0us (fun inst -> inst.DeviceId)

/// Mass Storage (0x01), SATA (0x06), AHCI 1.0 (0x01).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 =
    withInst "class_code" m 0u (fun _ -> 0x010601u)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte =
    withInst "revision" m 0uy (fun inst -> inst.Revision)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_subsystem")>]
let subsystem (m: nativeint) (svid: nativeint) (ssid: nativeint) : int =
    withInst "subsystem" m 0 (fun inst ->
        if svid <> 0n then Marshal.WriteInt16(svid, int16 inst.SubsystemVendorId)
        if ssid <> 0n then Marshal.WriteInt16(ssid, int16 inst.SubsystemDeviceId)
        1)

/// Host-built MSI capability at 0x80 (1 vector, 64-bit, non-maskable), INTA#.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withInst "pci_caps" m 0 (fun _ ->
        if c = 0n then 0
        else
            Marshal.WriteInt32(c, 4, 1)      // FSC_CAP_MSI
            Marshal.WriteByte(c, 8, 0x80uy)  // msi_off
            Marshal.WriteByte(c, 9, 1uy)     // msi_vectors
            Marshal.WriteByte(c, 10, 1uy)    // msi_64bit
            Marshal.WriteByte(c, 11, 0uy)    // msi_maskable
            Marshal.WriteByte(c, 12, 0uy)    // msix_off
            Marshal.WriteByte(c, 15, 0uy)    // model_cap_head
            Marshal.WriteByte(c, 18, 1uy)    // INTA#
            1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withInst "attach_host_ext" m () (fun inst ->
        if ext <> 0n then inst.AttachExt ext)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int =
    withInst "bar_count" m 0 (fun _ -> 1)

/// AHCI ABAR lives at BAR5 (32-bit non-prefetchable MMIO).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withInst "bar_info" m () (fun inst ->
        if i = 0 && out <> 0n then
            let mutable s = FscBarStruct()
            s.Index <- 5u
            s.Is64 <- 0u
            s.Prefetch <- 0u
            s.Flags <- 0u
            s.Size <- inst.BarSize
            NativePtr.write (NativePtr.ofNativeInt<FscBarStruct> out) s)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withInst "config_read" m 0 (fun inst ->
        if value = 0n then 0
        else
            let (handled, v) = inst.ConfigRead(off, len)
            if handled then
                NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
                1
            else
                0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withInst "config_write" m () (fun inst ->
        inst.ConfigWrite(off, len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withInst "bar_read" m () (fun inst ->
        if buf <> 0n && len > 0u then
            let tmp = Array.zeroCreate<byte> (int len)
            if bar = 5 then
                inst.Controller.MmioRead(off, tmp)
                let v =
                    if len = 1u then uint32 tmp.[0]
                    elif len = 2u then uint32 (AhciRegs.readU16 tmp 0)
                    elif len >= 4u then AhciRegs.readU32 tmp 0
                    else 0u
                inst.TraceMmio("R", off, int len, v)
            Marshal.Copy(tmp, 0, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withInst "bar_write" m () (fun inst ->
        if bar = 5 && buf <> 0n && len > 0u then
            let tmp = Array.zeroCreate<byte> (int len)
            Marshal.Copy(buf, tmp, 0, int len)
            let v =
                if len = 1u then uint32 tmp.[0]
                elif len = 2u then uint32 (AhciRegs.readU16 tmp 0)
                elif len >= 4u then AhciRegs.readU32 tmp 0
                else 0u
            inst.TraceMmio("W", off, int len, v)
            inst.Controller.MmioWrite(off, tmp))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit =
    withInst "reset" m () (fun inst -> inst.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit =
    withInst "start" m () (fun inst -> inst.Start())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit =
    withInst "stop" m () (fun inst -> inst.Stop())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit =
    withInst "on_timer" m () (fun _ -> ())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int =
    withInst "passed" m 0 (fun inst -> inst.Passed())
