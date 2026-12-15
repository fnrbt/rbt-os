/// Host glue for the ACPI EC model in QEMU's `fsc-platform-model` (an ISA
/// device with no PCI function, ABI draft 6): aux I/O windows for ports
/// 0x62/0x66, the aux GPE line (fsc_host_ext.gpe_set_level), the shared
/// timer/log plumbing from ../Native/Host.fs, and the `ctl` channel.
namespace FakeHid.Native

#nowarn "9"

open System
open System.Runtime.InteropServices
open FakeHid

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GpeSetLevelFn = delegate of nativeint * int * int -> unit

[<AllowNullLiteral>]
type EcHost(h: HostStruct, argv: string[]) =
    do
        if h.ClockNowNs = 0n then failwith "fakegpu_host.clock_now_ns is NULL"
        if h.TimerArm = 0n then failwith "fakegpu_host.timer_arm is NULL"
    let opaque = h.Opaque
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))
    let mutable extOpaque = 0n
    let mutable gpeFn : GpeSetLevelFn = null
    let mutable gpeWarned = false
    let gpe =
        IrqLine.ofFn (fun l ->
            if not (isNull gpeFn) then gpeFn.Invoke(extOpaque, 0, (if l then 1 else 0))
            elif l && not gpeWarned then
                gpeWarned <- true
                Log.line "HWLINT host: EC SCI raised but the host has no gpe_set_level (fsc_host_ext < 72 bytes); SCIs lost")
    let opts = EcOptions.parse argv
    let model = EcModel(opts, clock, gpe, Log.line)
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
            if size >= 72 then
                let gp = Marshal.ReadIntPtr(ext, 64)
                if gp <> 0n then gpeFn <- Marshal.GetDelegateForFunctionPointer<GpeSetLevelFn> gp
            Log.line ("host ext size=" + string size + " gpe=" + string (not (isNull gpeFn)))
    member _.Reset() =
        clock.Clear()
        model.Reset()
        Log.line "device reset"
    member _.Start() =
        if not started then started <- true
    member _.OnTimer() = clock.OnTimer()
    member _.Passed = model.Chip.Lints = 0
    member _.Finish() =
        if not finished then
            finished <- true
            Log.line ("ec: ram " + model.RamHex)
            Log.line ((if model.Chip.Lints = 0 then "PASS " else "FAIL ") + model.Summary())
