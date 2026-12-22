/// Shared machinery for the command processors (CP, SDMA, VCN): each engine
/// runs on the device clock, not inside the MMIO write that kicked it, the
/// way the real micro-engines run asynchronously from the host.  A kick
/// schedules a run shortly after; a run that stops on an unsatisfied wait
/// (WAIT_REG_MEM, POLL_REGMEM) re-polls on its interval.
namespace FakeAmd

open System

type RunResult =
    /// Nothing more to do until the next kick.
    | Idle
    /// Budget exhausted with work pending: continue soon.
    | Busy
    /// Blocked on a condition: re-poll after the given delay.
    | Waiting of ns: int64

type Runner(clock: IDeviceClock, run: unit -> RunResult) =
    let mutable pending : IDisposable = null
    let mutable dueAt = Int64.MaxValue
    let mutable running = false
    let rec arm (delay: int64) =
        let due = clock.NowNs() + delay
        if isNull pending || due < dueAt then
            if not (isNull pending) then pending.Dispose()
            dueAt <- due
            pending <- clock.Schedule(due, fun () ->
                pending <- null
                dueAt <- Int64.MaxValue
                fire ())
    and fire () =
        if not running then
            running <- true
            let r = try run () finally running <- false
            match r with
            | Idle -> ()
            | Busy -> arm 1000L
            | Waiting ns -> arm ns
    /// New work: run about 1 us from now (the engine's reaction latency).
    member _.Kick() = arm 1000L
    member _.Cancel() =
        if not (isNull pending) then pending.Dispose()
        pending <- null
        dueAt <- Int64.MaxValue

/// Firmware presence for a micro-engine: loaded by the PSP (front door on
/// Raven) or streamed through the engine's direct-load ucode port.
type FwSlot(name: string) =
    let mutable present = false
    let mutable reported = false
    member _.Name = name
    member _.Present = present
    member _.Load() = present <- true
    member _.Clear() = present <- false; reported <- false
    /// True once; for a single "engine has no firmware" log line.
    member _.ReportMissing() = if reported then false else (reported <- true; true)

module Cmp =
    /// PM4 waits, conditional IBs and SDMA POLL_REGMEM share the unsigned
    /// comparison codes; the packet determines the operand width.
    let inline test (func: uint32) v refv =
        match func with
        | 0u -> true
        | 1u -> v < refv
        | 2u -> v <= refv
        | 3u -> v = refv
        | 4u -> v <> refv
        | 5u -> v >= refv
        | 6u -> v > refv
        | _ -> true
