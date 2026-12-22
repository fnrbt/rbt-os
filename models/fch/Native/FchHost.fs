/// Host glue for the AMD FCH model in QEMU's `fsc-platform-model` (no PCI
/// function): fixed MMIO windows (GPIO bank, I2C controllers), aux interrupt
/// lines 0..3 (aux-gsi, aux-gsi1..3) through fsc_host_ext.aux_irq_set_level,
/// and the shared timer/log plumbing from models/hid/Native/Host.fs.
namespace FakeFch.Native

#nowarn "9"

open System
open System.Runtime.InteropServices
open FakeHid
open FakeHid.Native
open FakeFch

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HostBridgeSwitchFn = delegate of nativeint * int -> int

[<AllowNullLiteral>]
type FchHost(h: HostStruct, argv: string[]) =
    do
        if h.ClockNowNs = 0n then failwith "fakegpu_host.clock_now_ns is NULL"
        if h.TimerArm = 0n then failwith "fakegpu_host.timer_arm is NULL"
    let opaque = h.Opaque
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))
    let mutable extOpaque = 0n
    let mutable aux : AuxIrqFn = null
    let warned = Array.zeroCreate<bool> 4
    let line (n: int) =
        IrqLine.ofFn (fun l ->
            if not (isNull aux) then aux.Invoke(extOpaque, n, (if l then 1 else 0))
            elif l && not warned.[n] then
                warned.[n] <- true
                Log.line ("HWLINT host: fakefch aux line " + string n + " asserted but the host has no aux_irq_set_level; interrupt lost"))
    let opts = FchOptions.parse argv
    let model = FchModel(opts, clock, line, Log.line)
    let mutable started = false
    let mutable finished = false
    member _.Model = model
    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            extOpaque <- Marshal.ReadIntPtr(ext, 32)
            if size >= 56 then
                let lp = Marshal.ReadIntPtr(ext, 40)
                if lp <> 0n then
                    let lf = Marshal.GetDelegateForFunctionPointer<LogFn> lp
                    let op = extOpaque
                    Log.setSink (fun level msg ->
                        let b = Text.Encoding.UTF8.GetBytes(msg + "\000")
                        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                        try lf.Invoke(op, level, gh.AddrOfPinnedObject()) finally gh.Free())
            if size >= 64 then
                let ap = Marshal.ReadIntPtr(ext, 56)
                if ap <> 0n then aux <- Marshal.GetDelegateForFunctionPointer<AuxIrqFn> ap
            let mutable hbs = false
            if size >= 88 then
                let sp = Marshal.ReadIntPtr(ext, 80)
                if sp <> 0n then
                    let f = Marshal.GetDelegateForFunctionPointer<HostBridgeSwitchFn> sp
                    let op = extOpaque
                    hbs <- true
                    model.HostBridgeSwitch <- (fun on -> f.Invoke(op, (if on then 1 else 0)))
            Log.line ("fakefch: host ext size=" + string size + " aux-irq=" + string (not (isNull aux)) + " host-bridge-switch=" + string hbs)
    member _.AuxMmioCount = model.AuxMmio.Length
    member _.AuxMmioInfo(i: int) = if i >= 0 && i < model.AuxMmio.Length then model.AuxMmio.[i] else (0UL, 0UL)
    member _.AuxRead(i: int, off: uint64, buf: nativeint, len: int) =
        let b = Array.zeroCreate<byte> len
        let (_, size) = (if i >= 0 && i < model.AuxMmio.Length then model.AuxMmio.[i] else (0UL, 0UL))
        if off + uint64 len <= size then model.AuxRead(i, off, b) else Array.fill b 0 len 0xffuy
        Marshal.Copy(b, 0, buf, len)
    member _.AuxWrite(i: int, off: uint64, buf: nativeint, len: int) =
        let (_, size) = (if i >= 0 && i < model.AuxMmio.Length then model.AuxMmio.[i] else (0UL, 0UL))
        if off + uint64 len <= size then
            let b = Array.zeroCreate<byte> len
            Marshal.Copy(buf, b, 0, len)
            model.AuxWrite(i, off, b)
    member _.Reset() =
        clock.Clear()
        model.Reset()
        Log.line "fakefch: device reset"
    member _.Start() =
        if not started then
            started <- true
            model.Reset()
    member _.OnTimer() = clock.OnTimer()
    member _.Passed = model.Passed
    member _.Finish() =
        if not finished then
            finished <- true
            Log.line ("fakefch: " + (if model.Passed then "PASS " else "FAIL ") + model.Summary())
