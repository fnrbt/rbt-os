namespace FakeGpu

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading

type private TimerEntry = { Due: int64; Seq: int64; Callback: unit -> unit; mutable Cancelled: bool }

/// Wall-clock IDeviceClock: monotonic Stopwatch time, one background thread
/// that fires due one-shot callbacks (coarse wait, then spin for the last ms).
type WallClock() =
    let sw = Stopwatch.StartNew()
    let nsPerTick = 1e9 / float Stopwatch.Frequency
    let sync = obj ()
    let queue = SortedSet<TimerEntry>(Comparer<TimerEntry>.Create(fun a b ->
        match compare a.Due b.Due with 0 -> compare a.Seq b.Seq | c -> c))
    let wake = new AutoResetEvent(false)
    let mutable seq = 0L
    let mutable thread : Thread = null
    let now () = int64 (float sw.ElapsedTicks * nsPerTick)

    let loop () =
        while true do
            let next = lock sync (fun () -> if queue.Count = 0 then None else Some queue.Min)
            match next with
            | None -> wake.WaitOne(1000) |> ignore
            | Some e ->
                let remaining = e.Due - now ()
                if remaining > 1_500_000L then
                    wake.WaitOne(TimeSpan.FromTicks((remaining - 1_000_000L) / 100L)) |> ignore
                elif remaining > 0L then
                    Thread.Yield() |> ignore
                else
                    let fire = lock sync (fun () -> queue.Remove e && not e.Cancelled)
                    if fire then
                        try e.Callback()
                        with ex -> Console.Error.WriteLine("[vfio-fakegpu] clock callback failed: " + ex.ToString())

    interface IDeviceClock with
        member _.NowNs() = now ()
        member _.Schedule(dueNs, callback) =
            let e = lock sync (fun () ->
                seq <- seq + 1L
                let e = { Due = dueNs; Seq = seq; Callback = callback; Cancelled = false }
                queue.Add e |> ignore
                if isNull thread then
                    thread <- Thread(loop, IsBackground = true, Name = "fakegpu-clock")
                    thread.Start()
                e)
            wake.Set() |> ignore
            { new IDisposable with
                member _.Dispose() =
                    lock sync (fun () -> e.Cancelled <- true; queue.Remove e |> ignore) }

/// Manually advanced virtual clock for tests and trace replay.
type ManualClock(?startNs: int64) =
    let mutable now = defaultArg startNs 0L
    let queue = SortedSet<TimerEntry>(Comparer<TimerEntry>.Create(fun a b ->
        match compare a.Due b.Due with 0 -> compare a.Seq b.Seq | c -> c))
    let mutable seq = 0L
    member _.Now = now
    member _.NextDue = if queue.Count = 0 then None else Some queue.Min.Due
    /// Advance to `t`, firing due callbacks in order (time steps to each due).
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
        member _.Schedule(dueNs, callback) =
            seq <- seq + 1L
            let e = { Due = dueNs; Seq = seq; Callback = callback; Cancelled = false }
            queue.Add e |> ignore
            { new IDisposable with
                member _.Dispose() = e.Cancelled <- true; queue.Remove e |> ignore }
