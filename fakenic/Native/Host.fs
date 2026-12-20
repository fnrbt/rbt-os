/// In-QEMU host for the Intel models: C callback adapters (fakegpu_host,
/// fsc_host_ext, fsc_net_host) -> INicHost / IDeviceClock.
namespace FakeNic.Native

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Text
open FakeNic

#if I219
type NativeController = I219Device
module Profile =
    let parse = I219Device.Options
    let name = "I219"
    let bars = [| 0, 0x20000UL |]
#else
type NativeController = IgcDevice
module Profile =
    let parse = NicOptions.parse
    let name = "I226-V"
    let bars = [| 0, uint64 IgcRegs.igcBar0Size; 3, uint64 IgcRegs.igcBar3Size |]
#endif

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

module Log =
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
    let line (msg: string) = raw ("[fakenic] " + msg)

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

/// fsc_host_ext (read field by field according to its size).
module ExtLayout =
    let OffSize = 0
    let OffIrqMode = 8
    let OffIrqSetLevel = 16
    let OffMsixMasked = 24
    let OffOpaque = 32
    let OffLog = 40
    let OffInstanceId = 48

/// fsc_net_host.
module NetLayout =
    let OffSize = 0
    let OffOpaque = 8
    let OffSend = 16
    let OffRxReady = 24
    let OffLinkUp = 32
    let OffMac = 40
    let OffHasBackend = 46

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaFn = delegate of nativeint * uint64 * nativeint * uint64 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqRaiseFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TimerArmFn = delegate of nativeint * int64 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IntOfOpaqueFn = delegate of nativeint -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type SetLevelFn = delegate of nativeint * int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LogFn = delegate of nativeint * int * nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type SendFn = delegate of nativeint * nativeint * uint32 -> int
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type VoidOfOpaqueFn = delegate of nativeint -> unit

[<AllowNullLiteral>]
type private TimerEntry(due: int64, seq: int64, cb: unit -> unit) =
    member val Cancelled = false with get, set
    member _.Due = due
    member _.Seq = seq
    member _.Callback = cb

/// IDeviceClock over the host's guest-virtual clock and its single timer.
type HostClock(now: unit -> int64, arm: int64 -> unit) =
    let queue =
        SortedSet<TimerEntry>(Comparer<TimerEntry>.Create(fun a b ->
            match compare a.Due b.Due with 0 -> compare a.Seq b.Seq | c -> c))
    let mutable seq = 0L
    let mutable armed = -1L
    let mutable stopped = false
    let rearm () =
        let want = if stopped || queue.Count = 0 then -1L else max 0L queue.Min.Due
        if want <> armed then
            armed <- want
            arm want
    member val InCallback = false with get, set
    member this.OnTimer() =
        armed <- -1L
        let mutable budget = 100000
        let mutable go = true
        while go do
            let t = now ()
            if not stopped && queue.Count > 0 && queue.Min.Due <= t then
                let e = queue.Min
                queue.Remove e |> ignore
                if not e.Cancelled then
                    try e.Callback()
                    with ex -> Log.line ("timer callback failed: " + ex.ToString())
                budget <- budget - 1
                if budget = 0 then go <- false
            else go <- false
        rearm ()
    member _.Shutdown() =
        stopped <- true
        queue.Clear()
        rearm ()
    interface IDeviceClock with
        member _.NowNs() = now ()
        member _.Schedule(due, cb) =
            seq <- seq + 1L
            let e = TimerEntry(due, seq, cb)
            if not stopped then
                queue.Add e |> ignore
                rearm ()
            { new IDisposable with
                member _.Dispose() =
                    e.Cancelled <- true
                    if queue.Remove e then rearm () }

/// What `void *m` points at.
[<AllowNullLiteral>]
type NativeHost(h: HostStruct, argv: string[]) =
    let opts = Profile.parse argv
    let opaque = h.Opaque
    let dmaRead = Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaRead
    let dmaWrite = Marshal.GetDelegateForFunctionPointer<DmaFn> h.DmaWrite
    let irqRaise = Marshal.GetDelegateForFunctionPointer<IrqRaiseFn> h.IrqRaise
    let clockNow = Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let timerArm = Marshal.GetDelegateForFunctionPointer<TimerArmFn> h.TimerArm
    let clock = HostClock((fun () -> clockNow.Invoke opaque), (fun d -> timerArm.Invoke(opaque, d)))

    // fsc_host_ext
    let mutable extOpaque = 0n
    let mutable irqMode : IntOfOpaqueFn = null
    let mutable setLevel : SetLevelFn = null
    let mutable extLog : LogFn = null
    let mutable instanceId = "igc"
    // fsc_net_host
    let mutable netOpaque = 0n
    let mutable netSend : SendFn = null
    let mutable netRxReady : VoidOfOpaqueFn = null
    let mutable netLinkUp : IntOfOpaqueFn = null
    let mutable netMac : byte[] option = None
    let mutable hasBackend = false
    let mutable pendingLink : bool option = None

    let mutable dev : NativeController = Unchecked.defaultof<_>
    let mutable started = false
    let mutable stopped = false
    let mutable dmaFailLogged = false

    let logMsg (level: int) (msg: string) =
        if not (isNull extLog) then
            let b = Encoding.UTF8.GetBytes(msg + "\000")
            let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
            try extLog.Invoke(extOpaque, level, gh.AddrOfPinnedObject())
            finally gh.Free()
        else Log.line msg

    let transfer (isWrite: bool) (addr: uint64) (buf: byte[]) (off: int) (len: int) =
        if len <= 0 then true
        else
            let gh = GCHandle.Alloc(buf, GCHandleType.Pinned)
            try
                let p = gh.AddrOfPinnedObject() + nativeint off
                let rc = if isWrite then dmaWrite.Invoke(opaque, addr, p, uint64 len) else dmaRead.Invoke(opaque, addr, p, uint64 len)
                if rc <> 0 && not dmaFailLogged then
                    dmaFailLogged <- true
                    logMsg 1 ($"""DMA {(if isWrite then "write" else "read")} 0x{addr:x}+{len} failed (bus mastering off?); further failures not logged""")
                rc = 0
            finally gh.Free()

    let nicHost =
        { new INicHost with
            member _.DmaRead(a, b, o, l) = transfer false a b o l
            member _.DmaWrite(a, b, o, l) = transfer true a b o l
            member _.IrqMode() = if isNull irqMode then 1 else irqMode.Invoke extOpaque
            member _.RaiseVector v = irqRaise.Invoke(opaque, v)
            member _.SetIntx level =
                if not (isNull setLevel) then setLevel.Invoke(extOpaque, (if level then 1 else 0))
                elif level then irqRaise.Invoke(opaque, 0)
            member _.Log(level, msg) = logMsg level msg
            member _.Send(f, len) =
                if isNull netSend then false
                else
                    let gh = GCHandle.Alloc(f, GCHandleType.Pinned)
                    try netSend.Invoke(netOpaque, gh.AddrOfPinnedObject(), uint32 len) = 1
                    finally gh.Free()
            member _.RxReady() = if not (isNull netRxReady) then netRxReady.Invoke netOpaque
            member _.HasBackend = hasBackend
            member _.BackendLinkUp() = if isNull netLinkUp then true else netLinkUp.Invoke netOpaque = 1 }

    let device () =
        if isNull (box dev) then
            dev <- NativeController(opts, nicHost, clock, netMac)
            logMsg 0 ($"""{Profile.name} {dev.VendorId:x4}:{dev.DeviceId:x4} rev {dev.Revision:x2} mac {(String.Join(":", dev.Mac |> Array.map (fun b -> b.ToString("x2"))))} backend={hasBackend} link-partner={opts.LinkPartnerMbps} Mb/s""")
        dev

    member _.Opts = opts
    member _.Device = device ()
    member _.Clock = clock

    member _.AttachExt(p: nativeint) =
        let size = Marshal.ReadInt32(p, ExtLayout.OffSize)
        extOpaque <- Marshal.ReadIntPtr(p, ExtLayout.OffOpaque)
        let fp o = Marshal.ReadIntPtr(p, o)
        if size >= 40 then
            if fp ExtLayout.OffIrqMode <> 0n then irqMode <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn>(fp ExtLayout.OffIrqMode)
            if fp ExtLayout.OffIrqSetLevel <> 0n then setLevel <- Marshal.GetDelegateForFunctionPointer<SetLevelFn>(fp ExtLayout.OffIrqSetLevel)
        if size >= 56 then
            if fp ExtLayout.OffLog <> 0n then extLog <- Marshal.GetDelegateForFunctionPointer<LogFn>(fp ExtLayout.OffLog)
            let idp = fp ExtLayout.OffInstanceId
            if idp <> 0n then instanceId <- Marshal.PtrToStringUTF8 idp

    member _.AttachNet(p: nativeint) =
        let size = Marshal.ReadInt32(p, NetLayout.OffSize)
        if size >= 48 then
            netOpaque <- Marshal.ReadIntPtr(p, NetLayout.OffOpaque)
            let fp o = Marshal.ReadIntPtr(p, o)
            if fp NetLayout.OffSend <> 0n then netSend <- Marshal.GetDelegateForFunctionPointer<SendFn>(fp NetLayout.OffSend)
            if fp NetLayout.OffRxReady <> 0n then netRxReady <- Marshal.GetDelegateForFunctionPointer<VoidOfOpaqueFn>(fp NetLayout.OffRxReady)
            if fp NetLayout.OffLinkUp <> 0n then netLinkUp <- Marshal.GetDelegateForFunctionPointer<IntOfOpaqueFn>(fp NetLayout.OffLinkUp)
            let m = Array.init 6 (fun i -> Marshal.ReadByte(p, NetLayout.OffMac + i))
            if Array.exists (fun b -> b <> 0uy) m then netMac <- Some m
            hasBackend <- Marshal.ReadByte(p, NetLayout.OffHasBackend) <> 0uy

    member _.LinkChanged(up: bool) =
        // Latched; applied immediately once the device runs, else at start.
        if started && not stopped then (device ()).BackendLinkChanged up
        else pendingLink <- Some up

    member _.Reset() =
        logMsg 0 "reset type=device"
        (device ()).DeviceReset()

    member _.Start() =
        if not started then
            started <- true
            let d = device ()
            d.PowerOn()
            match pendingLink with
            | Some up -> d.BackendLinkChanged up; pendingLink <- None
            | None -> ()
            logMsg 0 "start"

    member _.Stop() =
        if not stopped then
            stopped <- true
            clock.Shutdown()
            let d = device ()
            logMsg (if d.Passed then 0 else 2) ((if d.Passed then "PASS " else "FAIL ") + d.Summary())

    member _.OnTimer() = clock.OnTimer()
    member _.Started = started && not stopped
