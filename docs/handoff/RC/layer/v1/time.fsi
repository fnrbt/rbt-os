/// time.fs: the ONLY file that knows the TSC and its calibration. Drivers deal in microseconds/milliseconds and
/// Deadlines. 64-bit throughout (waits of 5..600 s do not fit int TSC ticks) (E, V, N2, T, J3, C).
[<AutoOpen>]
module Time
val nowUs : unit -> int64<us>                           // monotonic since boot
val nowMs : unit -> int64<ms>
[<Measure>] type deadline
type Deadline = int64<deadline>                         // measured scalar (no struct records under fsc)
val deadlineInUs : int64<us> -> Deadline              // 0 or negative = already expired
val deadlineInMs : int64<ms> -> Deadline
val deadlineNever : Deadline
val deadlinePassed : Deadline -> bool                   // (expired: name taken by bdev.fs)
val remainingUs : Deadline -> int64<us>                 // 0 if expired
/// Fixed-period ticks without drift: next = d + period (watchdogs: NVMe/AHCI 100 ms) (V)
val deadlineNext : Deadline -> int64<us> -> Deadline
/// Busy-wait (pause loop). Only for sub-millisecond hardware settle times; longer waits use rt.fs syncUs.
val spinUs : int64<us> -> unit                          // (delayUs: name taken by proc.fs)
/// Profiling only: raw cycle counter and its conversion. Not for timeouts. (E, if us proves too coarse)
val cycles : unit -> int64<tsc>
val cyclesToNs : int64<tsc> -> int64<ns>
// Boot-time calibration (kernel only): sets the TSC rate from PIT/HPET/CPUID 0x15.
val timeSetTscPerUs : int64 -> unit                     // proc.fs calibration hands the rate over
