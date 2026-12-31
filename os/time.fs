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

/// Kernel boot only: the measured counter rate (ticks per microsecond).
let timeSetTscPerUs (ticksPerUs: int64) =
    if ticksPerUs > 0L then
        lyrTimeTscPerUs <- ticksPerUs
        ArchHw.setCounterFreqHz (ticksPerUs * 1000000L)
        if lyrTimeTsc0 = 0L then lyrTimeTsc0 <- ArchHw.rdCounter ()

let lyrTimePanicEmit (emit: int -> unit) =
    let msg = "\nPANIC [TIME] time read before timeSetTscPerUs\n"
    let mutable i = 0
    while i < msg.Length do
        emit (int msg.[i])
        i <- i + 1

let lyrTimePanic () =
    lyrTimePanicEmit ArchHw.putCh
    ArchHw.irqDisable ()
    while true do ArchHw.cpuHalt ()

let lyrTimeRate () =
    if lyrTimeTscPerUs <= 0L then lyrTimePanic ()
    lyrTimeTscPerUs

/// Monotonic microseconds since the rate was set. Panics if called before timeSetTscPerUs.
let nowUs () : int64<us> = ((ArchHw.rdCounter () - lyrTimeTsc0) / lyrTimeRate ()) * 1L<us>
let nowMs () : int64<ms> = usToMsFloor (nowUs ())

/// An absolute time in microseconds on the nowUs clock. A measured scalar avoids heap allocation in PID 0.
[<Measure>] type deadline
type Deadline = int64<deadline>

let deadlineNever : Deadline = 9223372036854775807L * 1L<deadline>
let deadlineIsNever (d: Deadline) : bool = d = deadlineNever

// A finite interval must be shorter than half the clock range. Differences,
// not the signed values of the stamps, give their order across rollover.
let lyrDeadlineDelta (now: int64<us>) (d: Deadline) : int64<us> =
    (int64 d - int64 now) * 1L<us>

let lyrDeadlineAt (now: int64<us>) (delay: int64<us>) : Deadline =
    let d = (int64 now + int64 delay) * 1L<deadline>
    // Don't turn a finite wait into "never" when it lands on the reserved stamp.
    if not (deadlineIsNever d) then d
    elif delay > 0L<us> then d + 1L<deadline>
    else d - 1L<deadline>

let deadlineAtUs (t: int64<us>) : Deadline = lyrDeadlineAt t 0L<us>

// sync takes a positive TSC interval but the timer queue stores whole µs.
// Round the end stamp up, not the interval alone: nowUs would discard
// the part of the current microsecond already elapsed at entry.
let internal deadlineAfterTicks (at: int64<tsc>) (ticks: int) : Deadline =
    let rate = lyrTimeRate ()
    let elapsed = int64 at - lyrTimeTsc0
    let whole = elapsed / rate
    let phase = elapsed - whole * rate
    let delay = (phase + int64 ticks + rate - 1L) / rate
    lyrDeadlineAt (whole * 1L<us>) (delay * 1L<us>)

/// 0 or negative = already passed.
let deadlineInUs (d: int64<us>) : Deadline = lyrDeadlineAt (nowUs ()) d
let deadlineInMs (d: int64<ms>) : Deadline = deadlineInUs (msToUs d)
let deadlinePassed (d: Deadline) : bool =
    not (deadlineIsNever d) && lyrDeadlineDelta (nowUs ()) d <= 0L<us>
let remainingUs (d: Deadline) : int64<us> =
    if deadlineIsNever d then 9223372036854775807L<us>
    else
        let r = lyrDeadlineDelta (nowUs ()) d
        if r > 0L<us> then r else 0L<us>
/// Fixed-period ticks without drift: next = d + period (watchdogs).
let deadlineNext (d: Deadline) (period: int64<us>) : Deadline =
    if deadlineIsNever d then d
    else lyrDeadlineAt (int64 d * 1L<us>) period

/// Compare absolute deadlines, preserving ties and putting "never" last.
let deadlineBeforeOrEqual (a: Deadline) (b: Deadline) : bool =
    deadlineIsNever b || (not (deadlineIsNever a) && lyrDeadlineDelta (int64 a * 1L<us>) b >= 0L<us>)
let deadlineEarliest (a: Deadline) (b: Deadline) : Deadline =
    if deadlineBeforeOrEqual a b then a else b

/// Store an opaque deadline in kernel memory without exposing its encoding.
let kRdDeadline (p: KPtr) (off: int<bytes>) : Deadline = kRd64 p off * 1L<deadline>
let kWrDeadline (p: KPtr) (off: int<bytes>) (d: Deadline) : unit = kWr64 p off (int64 d)

/// Busy-wait (pause loop) for sub-millisecond hardware settle times. Longer waits sleep via syncUs.
let spinUs (d: int64<us>) =
    let dl = deadlineInUs d
    while not (deadlinePassed dl) do ArchHw.cpuPause ()

/// Profiling only: the raw cycle counter and its conversion. Not for timeouts.
let cycles () : int64<tsc> = ArchHw.rdCounter () * 1L<tsc>
let usToCycles (interval: int64<us>) : int64<tsc> = int64 interval * lyrTimeRate () * 1L<tsc>
let cyclesToNs (c: int64<tsc>) : int64<ns> = (int64 c * 1000L / lyrTimeRate ()) * 1L<ns>

/// Scheduler profiling: elapsed cycles since a finite deadline on the nowUs
/// clock, or -1 while the deadline is still pending (including never).
let deadlineOverdueCycles (d: Deadline) (at: int64<tsc>) : int64<tsc> =
    if deadlineIsNever d then -1L<tsc>
    else
        let rate = lyrTimeRate ()
        let elapsed = int64 at - lyrTimeTsc0
        let left = lyrDeadlineDelta ((elapsed / rate) * 1L<us>) d
        if left > 0L<us> then -1L<tsc>
        else (elapsed % rate - int64 left * rate) * 1L<tsc>
