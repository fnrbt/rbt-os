// STAND-IN for os/time.fs: RC.20 verbatim (track RC). Replaced by the tree's file when the layer lands.
[<AutoOpen>]
module Time

// ============================================================================
// OS layer v1 (track RC): time. The ONLY file that knows the TSC and its
// rate; drivers deal in microseconds/milliseconds and Deadlines (64-bit, so
// waits of minutes fit). Interface: docs/handoff/RC/layer/v1/time.fsi.
// Sleeping waits (syncUs/syncUntil) live in ipc.fs: they need the scheduler.
//
// Calibration: the kernel measures the TSC rate at boot (proc.fs, PM timer or
// PIT) and kernel.fs hands it over with timeSetTscPerUs right after. Reading
// time before that is a bug: nowUs/cyclesToNs PANIC (COM1 message, then halt)
// instead of assuming a rate. Boot code that runs before calibration must not
// use this file.
// ============================================================================

open Raw

let mutable lyrTimeTscPerUs = 0L
let mutable lyrTimeTsc0 = 0L

/// Kernel boot only: the measured TSC rate (ticks per microsecond).
let timeSetTscPerUs (ticksPerUs: int64) =
    if ticksPerUs > 0L then
        lyrTimeTscPerUs <- ticksPerUs
        if lyrTimeTsc0 = 0L then lyrTimeTsc0 <- rdtsc ()

let lyrTimePanicEmit (emit: int -> unit) =
    let msg = "\nPANIC [TIME] time read before timeSetTscPerUs\n"
    let mutable i = 0
    while i < msg.Length do
        emit (int msg.[i])
        i <- i + 1

let lyrTimePanic () =
    lyrTimePanicEmit (fun c -> out8 1016 c)
    cli ()
    while true do hlt ()

let lyrTimeRate () =
    if lyrTimeTscPerUs <= 0L then lyrTimePanic ()
    lyrTimeTscPerUs

/// Monotonic microseconds since the rate was set. Panics if called before timeSetTscPerUs.
let nowUs () : int64<us> = ((rdtsc () - lyrTimeTsc0) / lyrTimeRate ()) * 1L<us>
let nowMs () : int64<ms> = usToMsFloor (nowUs ())

/// An absolute time in microseconds on the nowUs clock. A measured scalar, not a record: fsc treats
/// every [<Struct>] record as a memory overlay, and a heap record would allocate in PID 0.
[<Measure>] type deadline
type Deadline = int64<deadline>

let deadlineNever : Deadline = 9223372036854775807L * 1L<deadline>
/// 0 or negative = already passed.
let deadlineInUs (d: int64<us>) : Deadline = (int64 (nowUs ()) + int64 d) * 1L<deadline>
let deadlineInMs (d: int64<ms>) : Deadline = deadlineInUs (msToUs d)
let deadlinePassed (d: Deadline) : bool = int64 d <> 9223372036854775807L && int64 (nowUs ()) >= int64 d
let remainingUs (d: Deadline) : int64<us> =
    if int64 d = 9223372036854775807L then 9223372036854775807L * 1L<us>
    else
        let r = int64 d - int64 (nowUs ())
        (if r > 0L then r else 0L) * 1L<us>
/// Fixed-period ticks without drift: next = d + period (watchdogs).
let deadlineNext (d: Deadline) (period: int64<us>) : Deadline = (int64 d + int64 period) * 1L<deadline>

/// Busy-wait (pause loop) for sub-millisecond hardware settle times. Longer waits sleep via syncUs.
let spinUs (d: int64<us>) =
    let dl = deadlineInUs d
    while not (deadlinePassed dl) do pause ()

/// Profiling only: the raw cycle counter and its conversion. Not for timeouts.
let cycles () : int64<tsc> = rdtsc () * 1L<tsc>
let cyclesToNs (c: int64<tsc>) : int64<ns> = (int64 c * 1000L / lyrTimeRate ()) * 1L<ns>
