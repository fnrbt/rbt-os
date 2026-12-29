/// In-process host glue: the fakegpu_host / fsc_host_ext callbacks from the
/// QEMU `fsc-pci-model` device (models/gpu/qemu/abi/fsc_pci_model.h) adapted
/// to the FakeHid.Core interfaces (IClock on the single host timer, the
/// INTx level and the auxiliary GSI line for the touchpad interrupt).
///
/// No F# printf here or in Core (NativeAOT, see models/gpu/Native/README.md).
namespace FakeHid.Native

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open FakeHid

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqRaiseFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TimerArmFn = delegate of nativeint * int64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqSetLevelFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LogFn = delegate of nativeint * int * nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AuxIrqFn = delegate of nativeint * int * int -> unit

/// fakegpu_host (x86-64 SysV): opaque, dma_read, dma_write, irq_raise,
/// clock_now_ns, timer_arm, ram_region_count, ram_region_start, ram_region_size.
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

module Log =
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
        let level = if msg.Contains "HWLINT" then 1 else 0
        match sink with
        | Some f -> f level ("[fakehid] " + msg)
        | None -> stderr ("[fakehid] " + msg)

/// The single host timer multiplexed into an IClock.
type HostClock(now: unit -> int64, arm: int64 -> unit) =
    let q = SortedDictionary<struct (int64 * int64), unit -> unit>()
    let mutable seq = 0L
    let mutable armed = Int64.MaxValue
    let mutable firing = false
    let rearm () =
        if not firing then
            if q.Count = 0 then
                if armed <> Int64.MaxValue then
                    armed <- Int64.MaxValue
                    arm -1L
            else
                let struct (due, _) = (Seq.head q).Key
                if due <> armed then
                    armed <- due
                    arm due
    member _.OnTimer() =
        firing <- true
        armed <- Int64.MaxValue
        try
            let mutable go = true
            let mutable guard = 0
            while go && guard < 100000 do
                guard <- guard + 1
                if q.Count = 0 then go <- false
                else
                    let first = Seq.head q
                    let struct (due, _) = first.Key
                    if due > now () then go <- false
                    else
                        q.Remove first.Key |> ignore
                        try first.Value ()
                        with ex -> Log.line ("timer callback failed: " + ex.ToString())
        finally
            firing <- false
        rearm ()
    member _.Clear() =
        q.Clear()
        rearm ()
    interface IClock with
        member _.NowNs() = now ()
        member _.Schedule(due, cb) =
            seq <- seq + 1L
            let key = struct (due, seq)
            q.[key] <- cb
            rearm ()
            { new IDisposable with
                member _.Dispose() =
                    if q.Remove key then rearm () }

[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    let req (p: nativeint) (name: string) = if p = 0n then failwith ("fakegpu_host." + name + " is NULL")
    do
        req h.IrqRaise "irq_raise"
        req h.ClockNowNs "clock_now_ns"
        req h.TimerArm "timer_arm"
    let opaque = h.Opaque
    let irqRaise = Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))
    // filled by fakegpu_attach_host_ext
    let mutable extOpaque = 0n
    let mutable setLevel : IrqSetLevelFn = null
    let mutable aux : AuxIrqFn = null
    let mutable intxWanted = false
    let mutable auxWanted = false
    let mutable auxWarned = false
    let intx =
        IrqLine.ofFn (fun l ->
            intxWanted <- l
            if not (isNull setLevel) then setLevel.Invoke(extOpaque, (if l then 1 else 0))
            elif l then irqRaise.Invoke(opaque, 0))     // no level support: pulse
    let touch =
        IrqLine.ofFn (fun l ->
            auxWanted <- l
            if not (isNull aux) then aux.Invoke(extOpaque, 0, (if l then 1 else 0))
            elif l && not auxWarned then
                auxWarned <- true
                Log.line "HWLINT host: touchpad interrupt asserted but the host has no aux_irq_set_level (fsc_host_ext < 64 bytes); touchpad interrupt lost")
    let opts = ModelOptions.parse argv
    let model = FakeHidModel(opts, clock, intx, touch, Log.line)
    let mutable started = false
    let mutable finished = false

    member _.Model = model
    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            extOpaque <- Marshal.ReadIntPtr(ext, 32)
            let p = Marshal.ReadIntPtr(ext, 16)
            if size >= 40 && p <> 0n then setLevel <- Marshal.GetDelegateForFunctionPointer<IrqSetLevelFn> p
            if size >= 56 then
                let lp = Marshal.ReadIntPtr(ext, 40)
                if lp <> 0n then
                    let lf = Marshal.GetDelegateForFunctionPointer<LogFn> lp
                    let op = extOpaque
                    Log.setSink (fun level msg ->
                        let b = Encoding.UTF8.GetBytes(msg + "\000")
                        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                        try lf.Invoke(op, level, gh.AddrOfPinnedObject()) finally gh.Free())
            if size >= 64 then
                let ap = Marshal.ReadIntPtr(ext, 56)
                if ap <> 0n then aux <- Marshal.GetDelegateForFunctionPointer<AuxIrqFn> ap
            Log.line ("host ext size=" + string size + " level-intx=" + string (not (isNull setLevel))
                      + " aux-irq=" + string (not (isNull aux)))
            // the constructor logged its identity before the sink was set, so
            // repeat it here for the host's log (harness/verdict.py model_family)
            Log.line ("fakehid: LPSS I2C " + model.VendorId.ToString("x4") + ":" + model.DeviceId.ToString("x4"))
    member _.ConfigRead(off: int, len: int) = model.ConfigRead(off, len)
    member _.ConfigWrite(off: int, len: int, v: uint32) = model.ConfigWrite(off, len, v)
    member _.BarRead(bar: int, off: uint64, buf: nativeint, len: int) =
        let b = Array.zeroCreate<byte> len
        if bar = 0 && off + uint64 len <= model.Bar0Size then model.BarRead(off, b)
        else Array.fill b 0 len 0xffuy
        Marshal.Copy(b, 0, buf, len)
    member _.BarWrite(bar: int, off: uint64, buf: nativeint, len: int) =
        if bar = 0 && off + uint64 len <= model.Bar0Size then
            let b = Array.zeroCreate<byte> len
            Marshal.Copy(buf, b, 0, len)
            model.BarWrite(off, b)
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
        Log.line "device reset"
    member _.Start() =
        if not started then
            started <- true
            model.Reset()
    member _.OnTimer() = clock.OnTimer()
    member _.Finish() =
        if not finished then
            finished <- true
            Log.line ("summary " + model.Summary())
            Log.line ((if model.Passed then "PASS " else "FAIL ") + model.Summary())
    member _.Passed = model.Passed
