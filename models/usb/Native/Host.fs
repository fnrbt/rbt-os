/// In-process host glue for the QEMU `fsc-usb-model` device: the
/// fakegpu_host life-cycle callbacks (clock, single timer), fsc_host_ext
/// (per-instance log) and fsc_usb_host (wakeup, attach, remote wakeup) from
/// models/gpu/qemu/abi/fsc_usb_model.h, adapted to FakeUsb.Core.
///
/// No F# printf here or in Core (NativeAOT).
namespace FakeUsb.Native

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open FakeUsb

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
type IntArgFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VoidFn = delegate of nativeint -> unit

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
        | Some f -> f level ("[fakeusb] " + msg)
        | None -> stderr ("[fakeusb] " + msg)

/// The single host timer multiplexed into an IDeviceClock.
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
    interface IDeviceClock with
        member _.NowNs() = now ()
        member _.Schedule(due, cb) =
            seq <- seq + 1L
            let key = struct (due, seq)
            q.[key] <- cb
            rearm ()
            { new IDisposable with
                member _.Dispose() =
                    if q.Remove key then rearm () }

/// fsc_usb_host callbacks (filled by fsc_usb_attach_host).
type UsbHostGlue() =
    let mutable opaque = 0n
    let mutable wake : IntArgFn = null
    let mutable setAtt : IntArgFn = null
    let mutable rwake : VoidFn = null
    member _.Attach(p: nativeint) =
        if p <> 0n then
            let size = Marshal.ReadInt32(p, 0)
            opaque <- Marshal.ReadIntPtr(p, 8)
            let fn (off: int) = if size >= off + 8 then Marshal.ReadIntPtr(p, off) else 0n
            let w = fn 16
            if w <> 0n then wake <- Marshal.GetDelegateForFunctionPointer<IntArgFn> w
            let a = fn 24
            if a <> 0n then setAtt <- Marshal.GetDelegateForFunctionPointer<IntArgFn> a
            let r = fn 48
            if r <> 0n then rwake <- Marshal.GetDelegateForFunctionPointer<VoidFn> r
            Log.line ("usb host size=" + string size)
    interface IUsbHost with
        member _.Wakeup ep = if not (isNull wake) then wake.Invoke(opaque, ep)
        member _.SetAttached on = if not (isNull setAtt) then setAtt.Invoke(opaque, (if on then 1 else 0))
        member _.RemoteWakeup() = if not (isNull rwake) then rwake.Invoke opaque

[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    do
        if h.ClockNowNs = 0n then failwith "fakegpu_host.clock_now_ns is NULL"
        if h.TimerArm = 0n then failwith "fakegpu_host.timer_arm is NULL"
    let opaque = h.Opaque
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))
    let usb = UsbHostGlue()
    let opts = CamOptions.parse argv
    /// the device the profile names: a UVC camera or the UAC2 dock audio
    let uac2 = if UsbModels.isUac2 opts.Profile then Some(Uac2Model(opts, clock, Log.line, usb)) else None
    let model : IUsbModel =
        match uac2 with
        | Some m -> m :> IUsbModel
        | None ->
            let c = CameraModel(opts, clock, Log.line, usb)
            { new IUsbModel with
                member _.Name = c.Profile.Name
                member _.ProductName = c.ProductName
                member _.Speedmask = c.Speedmask
                member _.Lint = c.Lint
                member _.ConfigDescriptor v = c.ConfigDescriptor v
                member _.Control(s, d, l) = c.Control(s, d, l)
                member _.DataIn(e, b, l) = c.DataIn(e, b, l)
                member _.DataOut(e, b, l) = c.DataOut(e, b, l)
                member _.PortReset() = c.PortReset()
                member _.Attached sp = c.Attached sp
                member _.PowerOnReset() = c.PowerOnReset()
                member _.Command s = c.Command s
                member _.Summary() = c.Summary() }
    let mutable inBuf : byte[] = Array.zeroCreate 65536
    let mutable finished = false
    do Log.line ("profile " + model.Name + " (" + model.ProductName + "), transport "
                 + (match opts.Transport with Iso -> "iso" | Bulk -> "bulk"))

    member _.Model = model
    member _.AttachUsb(p: nativeint) = usb.Attach p
    member _.AttachExt(ext: nativeint) =
        if ext <> 0n then
            let size = Marshal.ReadInt32(ext, 0)
            let extOpaque = Marshal.ReadIntPtr(ext, 32)
            if size >= 56 then
                let lp = Marshal.ReadIntPtr(ext, 40)
                if lp <> 0n then
                    let lf = Marshal.GetDelegateForFunctionPointer<LogFn> lp
                    Log.setSink (fun level msg ->
                        let b = Encoding.UTF8.GetBytes(msg + "\000")
                        let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                        try lf.Invoke(extOpaque, level, gh.AddrOfPinnedObject()) finally gh.Free())
    member _.Buffer(len: int) =
        if inBuf.Length < len then inBuf <- Array.zeroCreate len
        inBuf
    member _.Reset() =
        model.PowerOnReset()
    member _.OnTimer() = clock.OnTimer()
    member _.Finish() =
        if not finished then
            finished <- true
            uac2 |> Option.iter (fun m -> m.Finish())
            Log.line ((if model.Lint = 0 then "PASS " else "FAIL ") + model.Summary())
    member _.Passed = model.Lint = 0
