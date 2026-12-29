/// waveOut signal path: S16LE stereo at 44.1 or 48 kHz to S16LE stereo at 48 kHz.
/// `s` is the address of struct Core, owned by winmm.c. Nothing here allocates.
///
/// Output frame k is the input at time k * step / 160, held exactly as `center` + `phase` / 160, so
/// the conversion never drifts and does not depend on how the input was divided into buffers.
/// 44.1 kHz uses a 32-tap Blackman-windowed sinc. 48 kHz always has phase 0, a plain copy.
module Wave

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

// --- struct Core (winmm.c asserts every offset) -----------------------------

let [<Literal>] Pushed = 0L  // Input frames accepted since the last rewind.
let [<Literal>] Center = 8L  // Input frame at or before the next output frame.
let [<Literal>] Phase = 16L  // Its distance past Center, in 1/160 frame.
let [<Literal>] Step = 24L
let [<Literal>] Ring = 32L   // 2048 input frames.
let [<Literal>] Taps = 8224L // 160 phases x 32 x i64, each phase summing to One.

let [<Literal>] RingFrames = 2048L
let [<Literal>] Phases = 160L
let [<Literal>] TapCount = 32L
let [<Literal>] Before = 15L // Taps before Center; the other 16 are after it.
let [<Literal>] After = 16L
let [<Literal>] One = 4194304L // 2^22

// --- filter -----------------------------------------------------------------

/// sin(pi * x) for |x| <= 1.
let private sinPi (x: float) : float =
    let angle = 3.141592653589793 * x
    let square = angle * angle
    let mutable term = angle
    let mutable total = angle
    let mutable n = 2.0
    while n < 26.0 do
        term <- 0.0 - term * square / (n * (n + 1.0))
        total <- total + term
        n <- n + 2.0
    total

/// Unnormalised weight of `tap` at a fraction strictly between 0 and 1. `sine` is sinPi fraction.
let private weight (tap: int64) (fraction: float) (sine: float) : float =
    let time = float (tap - Before) - fraction
    let half = sinPi (time / 32.0)
    let cosine = 1.0 - 2.0 * half * half // cos(pi * time / 16)
    let window = 0.42 + 0.5 * cosine + 0.08 * (2.0 * cosine * cosine - 1.0)
    let numerator = if (tap &&& 1L) = 0L then sine else 0.0 - sine
    window * numerator / (3.141592653589793 * time)

let private buildPhase (row: int64) (phase: int64) : unit =
    let fraction = float phase / 160.0
    let sine = sinPi fraction
    let mutable total = 0.0
    let mutable tap = 0L
    while tap < TapCount do
        total <- total + weight tap fraction sine
        tap <- tap + 1L
    let mutable left = One
    tap <- 0L
    while tap < TapCount do
        // The bias makes truncation round to nearest for either sign.
        let value = int64 (weight tap fraction sine / total * 4194304.0 + 4194304.5) - One
        ptrWrite64 (row + tap * 8L) value
        left <- left - value
        tap <- tap + 1L
    // Give the rounding residue to the center, so that a constant input stays constant.
    let center = row + Before * 8L
    ptrWrite64 center (ptrRead64 center + left)

/// Input before the first frame or not yet supplied is silence.
let private sample (s: int64) (frame: int64) (channel: int64) (pushed: int64) : int64 =
    if frame < 0L || frame >= pushed then 0L
    else
        let bits = int64 (ptrRead16 (s + Ring + (frame &&& (RingFrames - 1L)) * 4L + channel)) &&& 0xFFFFL
        (bits ^^^ 0x8000L) - 0x8000L

/// One output sample. Rounding and clipping happen once, after the gain.
let private mix (s: int64) (center: int64) (phase: int64) (channel: int64) (gain: int64) : int =
    let pushed = ptrRead64 (s + Pushed)
    let mutable total = 0L
    if phase = 0L then total <- sample s center channel pushed * One
    else
        let row = s + Taps + phase * TapCount * 8L
        let mutable tap = 0L
        while tap < TapCount do
            total <- total + sample s (center + tap - Before) channel pushed * ptrRead64 (row + tap * 8L)
            tap <- tap + 1L
    let value = (total * gain + 0x2000000000L) >>> 38
    let clipped = if value > 32767L then 32767L elif value < -32768L then -32768L else value
    int (clipped &&& 0xFFFFL)

/// A 16-bit volume as 16.16 fixed point. Full volume is exactly one.
let private gainOf (volume: int64) : int64 = volume + (volume >>> 15)

// --- entries ----------------------------------------------------------------

/// The formats this device plays, given the WAVEFORMATEX fields in order.
[<UnmanagedCallersOnly(EntryPoint = "RbtWaveFormat")>]
let format (tag: int64) (channels: int64) (rate: int64) (average: int64) (align: int64) (bits: int64) : int64 =
    if tag = 1L && channels = 2L && bits = 16L && align = 4L && (rate = 44100L || rate = 48000L)
       && average = rate * 4L then 1L
    else 0L

/// Forget all input and restart at frame zero.
[<UnmanagedCallersOnly(EntryPoint = "RbtWaveRewind")>]
let rewind (s: int64) : unit =
    ptrWrite64 (s + Pushed) 0L
    ptrWrite64 (s + Center) 0L
    ptrWrite64 (s + Phase) 0L

/// `rate` has passed RbtWaveFormat. A rewind must follow.
[<UnmanagedCallersOnly(EntryPoint = "RbtWaveStart")>]
let start (s: int64) (rate: int64) : unit =
    if rate = 48000L then ptrWrite64 (s + Step) Phases
    else
        ptrWrite64 (s + Step) 147L
        let mutable phase = 1L // Phase 0 needs no filter.
        while phase < Phases do
            buildPhase (s + Taps + phase * TapCount * 8L) phase
            phase <- phase + 1L

/// Copy in as many of `frames` as fit, keeping the history the filter still needs.
[<UnmanagedCallersOnly(EntryPoint = "RbtWavePush")>]
let push (s: int64) (source: int64) (frames: int64) : int64 =
    let pushed = ptrRead64 (s + Pushed)
    let room = RingFrames - Before - (pushed - ptrRead64 (s + Center))
    let count = if frames < room then frames else room
    let mutable i = 0L
    while i < count do
        ptrWrite32 (s + Ring + ((pushed + i) &&& (RingFrames - 1L)) * 4L) (ptrRead32 (source + i * 4L))
        i <- i + 1L
    ptrWrite64 (s + Pushed) (pushed + count)
    count

/// Produce up to `frames` output frames and return their number. Unless `flush` is nonzero, stop
/// where the filter needs input that has not arrived. `volume` is left in the low word.
[<UnmanagedCallersOnly(EntryPoint = "RbtWaveRender")>]
let render (s: int64) (target: int64) (frames: int64) (flush: int64) (volume: int64) : int64 =
    let pushed = ptrRead64 (s + Pushed)
    let step = ptrRead64 (s + Step)
    let limit = if flush <> 0L || step = Phases then pushed else pushed - After
    let left = gainOf (volume &&& 0xFFFFL)
    let right = gainOf ((volume >>> 16) &&& 0xFFFFL)
    let mutable center = ptrRead64 (s + Center)
    let mutable phase = ptrRead64 (s + Phase)
    let mutable count = 0L
    while count < frames && center < limit do
        ptrWrite16 (target + count * 4L) (mix s center phase 0L left)
        ptrWrite16 (target + count * 4L + 2L) (mix s center phase 2L right)
        count <- count + 1L
        phase <- phase + step
        if phase >= Phases then
            phase <- phase - Phases
            center <- center + 1L
    ptrWrite64 (s + Center) center
    ptrWrite64 (s + Phase) phase
    count
