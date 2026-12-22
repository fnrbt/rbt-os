/// QEMU `fsc-platform-model` host for the UCSI PPM (C ABI in
/// models/gpu/qemu/abi/fsc_pci_model.h: fakegpu_* entry points).
///
/// The model is an embedded controller's PPM, not a PCI function:
///   aux MMIO window 0 (--ppm-base, 4 KiB)
///     +0x000  the PPM's mailbox registers (UCSI layout, see UcsiRegs)
///     +0x800  interrupt register: read = pending, write 1 = acknowledge
///   aux GPE line 0: level, asserted from a PPM notification until the
///     acknowledge, like an EC's SCI
///   aux I/O ports (--harness-port, 4 bytes), test harness only:
///     +0 connector, +1 write = run an event (Event below), +2 last result
///
/// The OPM's mailbox is ordinary reserved RAM.  The firmware in
/// harness/gen_ssdt_ucsi.py copies between it and window 0 in the UCSI _DSM
/// and in the GPE handler, which is what ucsi_acpi expects of a real BIOS.
module FakeUcsi.Native.FscExports

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeUcsi
open FakeUcsi.UcsiRegs

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TimerArmFn = delegate of nativeint * int64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LogFn = delegate of nativeint * int * nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LineLevelFn = delegate of nativeint * int * int -> unit

/// fakegpu_host (x86-64 SysV).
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

/// Harness events (write to harness port +1).
module Event =
    [<Literal>]
    let PlugDock = 1
    [<Literal>]
    let PlugMonitor = 2
    [<Literal>]
    let Unplug = 3
    [<Literal>]
    let Overcurrent = 4
    [<Literal>]
    let HardReset = 5
    [<Literal>]
    let HpdHigh = 6
    [<Literal>]
    let HpdLow = 7
    [<Literal>]
    let CommandError = 8
    /// Unplug now; plug the dock back in between the OPM's next
    /// GET_CONNECTOR_STATUS of this connector and its ACK_CC_CI.
    [<Literal>]
    let ReplugBeforeAck = 9

let private hex (digits: int) (v: uint64) = v.ToString("x" + string digits)

let private stderrLine (text: string) =
    let b = Encoding.UTF8.GetBytes(text + "\n")
    let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
    try Libc.write(2, gh.AddrOfPinnedObject(), unativeint b.Length) |> ignore
    finally gh.Free()

let private parseNum (s: string) =
    if s.StartsWith "0x" then Convert.ToUInt64(s.Substring 2, 16) else UInt64.Parse s

[<AllowNullLiteral>]
type PlatformHost(h: HostStruct, argv: string[]) =
    do
        if h.ClockNowNs = 0n then failwith "fakegpu_host.clock_now_ns is NULL"
        if h.TimerArm = 0n then failwith "fakegpu_host.timer_arm is NULL"
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm

    let mutable version = Version20
    let mutable connectors = 2
    let mutable ppmBase = 0xfed50000UL
    let mutable harnessPort = 0x0ef4us
    let plugged = List<struct (int * int)>()          // connected at power-on
    do
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith ("missing value for " + argv.[i - 1])
            argv.[i]
        while i < argv.Length do
            match argv.[i] with
            | "--ucsi-version" -> version <- uint16 (parseNum (next ()))
            | "--connectors" -> connectors <- int (parseNum (next ()))
            | "--ppm-base" -> ppmBase <- parseNum (next ())
            | "--harness-port" -> harnessPort <- uint16 (parseNum (next ()))
            | "--plug" ->
                let p = (next ()).Split(':')
                let kind =
                    match p.[1] with
                    | "dock" -> Event.PlugDock
                    | "monitor" -> Event.PlugMonitor
                    | k -> failwith ("--plug N:dock|monitor, not " + k)
                plugged.Add(struct (int (parseNum p.[0]), kind))
            | a -> failwith ("unknown model flag " + a)
            i <- i + 1

    let mutable extOpaque = 0n
    let mutable logFn : LogFn = null
    let mutable gpe : LineLevelFn = null
    let mutable irqPending = false
    let mutable commands = 0
    let mutable errors = 0
    let mutable lint = 0
    let mutable harnessCon = 0
    let mutable harnessResult = 0uy
    let mutable replugCon = 0
    let mutable finished = false

    let log (msg: string) =
        let text = "[fakeucsi] " + msg
        if isNull logFn then stderrLine text
        else
            let b = Encoding.UTF8.GetBytes(text + "\000")
            let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
            try logFn.Invoke(extOpaque, 0, gh.AddrOfPinnedObject()) finally gh.Free()

    let hwlint (msg: string) =
        lint <- lint + 1
        log ("HWLINT " + msg)

    let setIrq (level: bool) =
        irqPending <- level
        if not (isNull gpe) then gpe.Invoke(extOpaque, 0, (if level then 1 else 0))
        elif level then hwlint "notification lost: the host has no gpe_set_level"

    let build () =
        let c = UcsiController(version, connectors)
        for struct (con, kind) in plugged do
            let cfg = if kind = Event.PlugMonitor then PartnerConfig.DefaultDpMonitor else PartnerConfig.DefaultPdDock
            if not (c.Plug(con, cfg)) then failwith ("--plug: no connector " + string con)
        c.SetIrqCallback(fun () -> setIrq true)
        c

    let mutable ctrl = build ()

    let portState (con: int) =
        let role = if ctrl.GetPowerDirection con = 1 then "source" else "sink"
        let data = if ctrl.GetDataRole con = 1 then "host" else "device"
        "con" + string con + " " + role + " " + data + " mv=" + string (ctrl.GetNegotiatedMv con)
        + " cam=" + string (ctrl.GetActiveCam con) + " pin=0x" + hex 2 (uint64 (ctrl.GetDpPinAssignment con))

    let runEvent (ev: int) =
        let con = harnessCon
        let ok =
            match ev with
            | Event.PlugDock -> ctrl.Plug(con, PartnerConfig.DefaultPdDock)
            | Event.PlugMonitor -> ctrl.Plug(con, PartnerConfig.DefaultDpMonitor)
            | Event.Unplug -> ctrl.Unplug con
            | Event.Overcurrent -> ctrl.InjectOvercurrent con
            | Event.HardReset -> ctrl.InjectHardReset con
            | Event.HpdHigh -> ctrl.SetHpd(con, true, false)
            | Event.HpdLow -> ctrl.SetHpd(con, false, false)
            | Event.CommandError -> ctrl.InjectCommandError ErrCcCommError; true
            | Event.ReplugBeforeAck ->
                replugCon <- con
                ctrl.Unplug con
            | _ -> false
        harnessResult <- if ok then 1uy else 0uy
        log ("event " + string ev + " con=" + string con + " ok=" + string ok)

    /// A CONTROL write completed: log it, and run what the harness armed.
    let afterCommand () =
        let control = ctrl.ReadU64 OffControl
        let cci = ctrl.ReadCci()
        commands <- commands + 1
        if (cci &&& CciError) <> 0u then errors <- errors + 1
        let cmd = controlCommand control
        let con = if cmd = CmdGetAlternateModes then int ((control >>> 24) &&& 0x7FUL) else int ((control >>> 16) &&& 0x7FUL)
        log ("cmd 0x" + hex 2 (uint64 cmd) + " control=0x" + hex 16 control + " cci=0x" + hex 8 (uint64 cci)
             + (if cmd >= CmdSetUom && cmd <= CmdSetPdr || cmd = CmdSetNewCam || cmd = CmdConnectorReset then " " + portState con else ""))
        if cmd = CmdGetConnectorStatus && replugCon <> 0 && replugCon = con then
            replugCon <- 0
            log ("replug con=" + string con + " after its status was read, before the ACK")
            ctrl.Plug(con, PartnerConfig.DefaultPdDock) |> ignore
        // The OPM's acknowledge frees the PPM for the next queued change.
        if cmd = CmdAckCcCi then timerArm.Invoke(h.Opaque, clockNow.Invoke h.Opaque + 1_000_000L)

    do
        log ("PPM UCSI 0x" + hex 4 (uint64 version) + ", " + string connectors + " connectors, registers @0x" + hex 8 ppmBase
             + ", harness port 0x" + hex 4 (uint64 harnessPort))

    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32 ext
            extOpaque <- Marshal.ReadIntPtr(ext, 32)
            if size >= 56 then
                let p = Marshal.ReadIntPtr(ext, 40)
                if p <> 0n then logFn <- Marshal.GetDelegateForFunctionPointer<LogFn> p
            if size >= 72 then
                let p = Marshal.ReadIntPtr(ext, 64)
                if p <> 0n then gpe <- Marshal.GetDelegateForFunctionPointer<LineLevelFn> p
            log ("host ext size=" + string size + " gpe=" + string (not (isNull gpe)))

    member _.PpmBase = ppmBase
    member _.HarnessPort = harnessPort

    member _.MmioRead(off: int, len: int) : byte[] =
        if off >= 0x800 then
            Array.init len (fun k -> if off + k = 0x800 && irqPending then 1uy else 0uy)
        else ctrl.Read(off, len)

    member _.MmioWrite(off: int, data: byte[]) =
        if off >= 0x800 then
            if off = 0x800 && data.[0] &&& 1uy <> 0uy then setIrq false
            elif off <> 0x800 then hwlint ("write to reserved PPM register +0x" + hex 3 (uint64 off))
        else
            ctrl.Write(off, data)
            if off <= OffControl + 7 && off + data.Length > OffControl + 7 then afterCommand ()

    member _.IoRead(off: int) : byte =
        match off with
        | 0 -> byte harnessCon
        | 2 -> harnessResult
        | _ -> 0uy

    member _.IoWrite(off: int, v: byte) =
        match off with
        | 0 -> harnessCon <- int v
        | 1 -> runEvent (int v)
        | _ -> ()

    member _.OnTimer() = ctrl.Tick()

    member _.Reset() =
        ctrl.ClearIrqCallback()
        timerArm.Invoke(h.Opaque, -1L)
        setIrq false
        replugCon <- 0
        ctrl <- build ()
        log "reset"

    member _.Passed = lint = 0

    member _.Finish() =
        if not finished then
            finished <- true
            log ((if lint = 0 then "PASS" else "FAIL") + " commands=" + string commands + " errors=" + string errors
                 + " irqs=" + string ctrl.IrqCount + " lint=" + string lint)

let private host (m: nativeint) : PlatformHost =
    if m = 0n then null
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? PlatformHost as p -> p
        | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        stderrLine ("[fakeucsi] " + name + " failed: " + ex.ToString())
        fallback

let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: PlatformHost -> 'a) : 'a =
    guard name fallback (fun () ->
        let p = host m
        if isNull p then fallback else f p)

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
        GCHandle.ToIntPtr(GCHandle.Alloc(PlatformHost(hs, args))))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let p = host m
            if not (isNull p) then p.Finish()
            GCHandle.FromIntPtr(m).Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "fakegpu_attach_host_ext" m () (fun p -> p.AttachExt ext)

// The base ABI's PCI identity and BARs: fsc-platform-model has no PCI function.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (_m: nativeint) : uint16 = 0x1b36us

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (_m: nativeint) : uint16 = 0x0feeus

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

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_count")>]
let auxMmioCount (_m: nativeint) : int = 1

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_info")>]
let auxMmioInfo (m: nativeint) (_i: int) (gpa: nativeint) (size: nativeint) : unit =
    withHost "fakegpu_aux_mmio_info" m () (fun p ->
        Marshal.WriteInt64(gpa, int64 p.PpmBase)
        Marshal.WriteInt64(size, 0x1000L))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_read")>]
let auxMmioRead (m: nativeint) (_i: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_mmio_read" m () (fun p -> Marshal.Copy(p.MmioRead(int off, int len), 0, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_mmio_write")>]
let auxMmioWrite (m: nativeint) (_i: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_mmio_write" m () (fun p ->
        let b = Array.zeroCreate<byte> (int len)
        Marshal.Copy(buf, b, 0, b.Length)
        p.MmioWrite(int off, b))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_count")>]
let auxIoCount (_m: nativeint) : int = 1

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_info")>]
let auxIoInfo (m: nativeint) (_i: int) (port: nativeint) (size: nativeint) : unit =
    withHost "fakegpu_aux_io_info" m () (fun p ->
        Marshal.WriteInt16(port, int16 p.HarnessPort)
        Marshal.WriteInt16(size, 4s))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_read")>]
let auxIoRead (m: nativeint) (_i: int) (off: uint16) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_io_read" m () (fun p ->
        for k in 0 .. int len - 1 do Marshal.WriteByte(buf, k, p.IoRead(int off + k)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aux_io_write")>]
let auxIoWrite (m: nativeint) (_i: int) (off: uint16) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_aux_io_write" m () (fun p ->
        for k in 0 .. int len - 1 do p.IoWrite(int off + k, Marshal.ReadByte(buf, k)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "fakegpu_reset" m () (fun p -> p.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (_m: nativeint) : unit = ()

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "fakegpu_stop" m () (fun p -> p.Finish())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "fakegpu_on_timer" m () (fun p -> p.OnTimer())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "fakegpu_passed" m 0 (fun p -> if p.Passed then 1 else 0)
