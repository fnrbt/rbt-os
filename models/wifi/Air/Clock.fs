/// Device time.  The model never reads wall time: every delay (MDIC
/// completion, auto-read after reset, autonegotiation, interrupt throttling,
/// wire time, SYSTIM) is measured on an IDeviceClock.  In QEMU that is the
/// guest virtual clock (deterministic under -icount); in unit tests it is a
/// ManualClock.
namespace FakeWifi.Air

open System
open System.Collections.Generic

type IDeviceClock =
    abstract NowNs : unit -> int64
    /// One-shot: run `callback` once NowNs >= dueNs.  Dispose to cancel.
    abstract Schedule : dueNs: int64 * callback: (unit -> unit) -> IDisposable

[<AllowNullLiteral>]
type private Entry(due: int64, seq: int64, cb: unit -> unit) =
    member val Cancelled = false with get, set
    member _.Due = due
    member _.Seq = seq
    member _.Callback = cb

/// Test clock: time moves only through Advance/AdvanceTo.
type ManualClock(?startNs: int64) =
    let mutable now = defaultArg startNs 0L
    let mutable seq = 0L
    let queue =
        SortedSet<Entry>(Comparer<Entry>.Create(fun a b ->
            match compare a.Due b.Due with 0 -> compare a.Seq b.Seq | c -> c))
    member _.Now = now
    member _.Pending = queue.Count
    member _.AdvanceTo(t: int64) =
        let mutable go = true
        while go do
            if queue.Count > 0 && queue.Min.Due <= t then
                let e = queue.Min
                queue.Remove e |> ignore
                if e.Due > now then now <- e.Due
                if not e.Cancelled then e.Callback()
            else go <- false
        if t > now then now <- t
    member this.Advance(ns: int64) = this.AdvanceTo(now + ns)
    interface IDeviceClock with
        member _.NowNs() = now
        member _.Schedule(due, cb) =
            seq <- seq + 1L
            let e = Entry(due, seq, cb)
            queue.Add e |> ignore
            { new IDisposable with
                member _.Dispose() =
                    e.Cancelled <- true
                    queue.Remove e |> ignore }

/// A re-armable one-shot timer on an IDeviceClock.
type DeviceTimer(clock: IDeviceClock, callback: unit -> unit) =
    let mutable handle : IDisposable = null
    let mutable due = -1L
    member _.Armed = not (isNull handle)
    member _.Due = due
    member this.Cancel() =
        if not (isNull handle) then
            handle.Dispose()
            handle <- null
            due <- -1L
    /// Arm at absolute time `t` (replacing any earlier arming).
    member this.ArmAt(t: int64) =
        this.Cancel()
        due <- t
        let cell : IDisposable ref = ref null
        cell.Value <- clock.Schedule(t, fun () ->
            if obj.ReferenceEquals(handle, cell.Value) then
                handle <- null
                due <- -1L
                callback ())
        handle <- cell.Value
    /// Arm only if not armed or armed later than `t`.
    member this.ArmNoLaterThan(t: int64) =
        if isNull handle || due > t then this.ArmAt t
