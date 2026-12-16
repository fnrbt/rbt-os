/// Host build: the one clock everything runs on. Nothing advances it but the code under test: busy-waits
/// (Raw.pause, delayUs, MMIO polls) step it, and an idle scheduler jumps it to the next event. Timeouts are
/// therefore deterministic and take no wall time. Device models schedule their own events on it.
namespace HostLayer

open System
open System.Collections.Generic

module VirtualClock =
    let mutable private now = 0L                 // ns since boot
    let mutable private seq = 0L
    let private events = SortedDictionary<struct (int64 * int64), unit -> unit>()
    /// Nanoseconds one Raw.pause (spin-loop iteration) takes.
    let mutable PauseNs = 100L

    let reset () =
        now <- 0L
        seq <- 0L
        events.Clear()

    let nowNs () = now

    /// Run `callback` once the clock reaches `dueNs`. The returned handle cancels it.
    let schedule (dueNs: int64) (callback: unit -> unit) : IDisposable =
        seq <- seq + 1L
        let key = struct (max dueNs now, seq)
        events[key] <- callback
        { new IDisposable with member _.Dispose() = events.Remove key |> ignore }

    /// Move the clock forward to `t`, running every event due on the way, in time order.
    let advanceTo (t: int64) =
        let mutable go = true
        while go do
            if events.Count = 0 then go <- false
            else
                let mutable e = events.GetEnumerator()
                e.MoveNext() |> ignore
                let kv = e.Current
                let struct (due, _) = kv.Key
                if due > t then go <- false
                else
                    events.Remove kv.Key |> ignore
                    now <- max now due
                    kv.Value ()
        now <- max now t

    let advance (ns: int64) = advanceTo (now + ns)

    /// Time of the next pending event, if any (an idle scheduler jumps there).
    let nextEvent () : int64 option =
        if events.Count = 0 then None
        else
            let mutable e = events.GetEnumerator()
            e.MoveNext() |> ignore
            let struct (due, _) = e.Current.Key
            Some due
