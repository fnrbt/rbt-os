/// DirectSound mixer, cursors and lock geometry for dsound.dll, without a heap.
///
/// dsound.c owns all storage and serializes every call here except RbtDsFormat. Voice, Span and
/// Consumed below are byte offsets of its structs, which it checks. Every argument is an int64:
/// pointers and signed values as such, DWORDs zero-extended.
///
/// A voice has two positions, each a frame plus a fraction in 1/48000 frame, so resampling is exact
/// at any rate. Mix is what has been rendered. Play is what the device has consumed, and only
/// RbtDsConsume advances it, by the span that was recorded when the period was rendered.
module Dsound

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

// --- struct Voice -----------------------------------------------------------

let [<Literal>] Data = 0L
let [<Literal>] Frames = 8L
let [<Literal>] Align = 16L
let [<Literal>] Channels = 24L
let [<Literal>] Bits = 32L
let [<Literal>] Rate = 40L
let [<Literal>] Left = 48L // Gains in 16.16
let [<Literal>] Right = 56L
let [<Literal>] Play = 64L
let [<Literal>] PlayFraction = 72L
let [<Literal>] Mix = 80L
let [<Literal>] MixFraction = 88L
let [<Literal>] Looping = 96L
let [<Literal>] Ended = 104L // The end of a one-shot is rendered but not consumed yet.
let [<Literal>] Fresh = 112L // Play was set, not reached, so a notification exactly there is due.
let [<Literal>] Playing = 120L
let [<Literal>] Spans = 128L // One for each period.

// struct Span
let [<Literal>] SpanBytes = 40L
let [<Literal>] Valid = 0L
let [<Literal>] Advance = 8L // Frames, counting every wrap.
let [<Literal>] NextFrame = 16L
let [<Literal>] NextFraction = 24L
let [<Literal>] SpanEnded = 32L

// struct Consumed
let [<Literal>] FromFrame = 0L
let [<Literal>] FromFresh = 8L
let [<Literal>] Moved = 16L
let [<Literal>] Stopped = 24L

let [<Literal>] OutputRate = 48000L
let [<Literal>] Periods = 4L // As in dsound.c, which checks this and LeadFrames.
let [<Literal>] LeadFrames = 4096L // Output frames that may be rendered ahead: all periods.
let [<Literal>] FloatLimit = 2305843009213693952L // 2^61, in units of the accumulator

let private get (s: int64) (field: int64) : int64 = ptrRead64 (s + field)
let private put (s: int64) (field: int64) (value: int64) : unit = ptrWrite64 (s + field) value
let private read16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL
let private read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL

// --- format and gain --------------------------------------------------------

/// Is this WAVEFORMATEX consistent mono or stereo, as unsigned 8-bit or signed 16-bit PCM or as 32-bit
/// float? It may be extensible, if that adds nothing: every bit is valid, and the speakers are
/// unspecified or the usual ones. Bits alone then tells the sample type.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsFormat")>]
let format (at: int64) : int64 =
    let given = read16 at
    let channels = read16 (at + 2L)
    let rate = read32 (at + 4L)
    let align = read16 (at + 12L)
    let bits = read16 (at + 14L)
    // Only PCM may lack cbSize, at 16, and only cbSize tells whether the extension follows.
    let tag =
        if given = 3L then (if read16 (at + 16L) = 0L then 3L else 0L)
        elif given <> 0xFFFEL then given
        elif read16 (at + 16L) <> 22L then 0L
        else
            let speakers = read32 (at + 20L)
            let usual = if channels = 1L then 4L else 3L // Front center, or front left and right
            // KSDATAFORMAT_SUBTYPE_* are a format tag followed by a fixed suffix.
            let known = read32 (at + 28L) = 0x100000L && ptrRead64 (at + 32L) = 0x719B3800AA000080L
            if known && read16 (at + 18L) = bits && (speakers = 0L || speakers = usual) then read32 (at + 24L)
            else 0L
    if ((tag = 1L && (bits = 8L || bits = 16L)) || (tag = 3L && bits = 32L))
       && (channels = 1L || channels = 2L)
       && rate >= 100L && rate <= 200000L && align * 8L = channels * bits
       && read32 (at + 8L) = rate * align then 1L
    else 0L

/// 10 ^ (level / 2000) in 16.16, for a level in hundredths of a decibel. -100 dB is silence.
let private gainOf (level: int64) : int64 =
    if level >= 0L then 65536L
    elif level <= -10000L then 0L
    else
        let x = float level * 0.0011512925464970228 / 1024.0
        let mutable power = 1.0 + x * (1.0 + x / 2.0 * (1.0 + x / 3.0 * (1.0 + x / 4.0 * (1.0 + x / 5.0))))
        let mutable i = 0L
        while i < 10L do
            power <- power * power
            i <- i + 1L
        int64 (power * 65536.0 + 0.5)

/// Pan attenuates the channel it moves away from, on top of the volume.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsGain")>]
let gain (v: int64) (volume: int64) (pan: int64) : unit =
    put v Left (gainOf (if pan > 0L then volume - pan else volume))
    put v Right (gainOf (if pan < 0L then volume + pan else volume))

// --- transport --------------------------------------------------------------

/// Invalidate every span, so that periods still queued no longer move this voice when consumed.
let private forget (v: int64) : unit =
    let mutable period = 0L
    while period < Periods do
        put (v + Spans + period * SpanBytes) Valid 0L
        period <- period + 1L
    put v Ended 0L

/// Disown what is rendered but not consumed; mixing resumes at the play position.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsHold")>]
let hold (v: int64) : unit =
    forget v
    put v Mix (get v Play)
    put v MixFraction (get v PlayFraction)

[<UnmanagedCallersOnly(EntryPoint = "RbtDsSeek")>]
let seek (v: int64) (frame: int64) : unit =
    forget v
    put v Play frame
    put v PlayFraction 0L
    put v Mix frame
    put v MixFraction 0L
    put v Fresh 1L

/// The write cursor in bytes. While playing it leads by at least four periods, whether or not they
/// are rendered yet, but always by less than the whole buffer.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsWriteCursor")>]
let writeCursor (v: int64) : int64 =
    let play = get v Play
    if get v Playing = 0L then play * get v Align
    else
        let mutable rendered = 0L
        let mutable period = 0L
        while period < Periods do
            let span = v + Spans + period * SpanBytes
            if get span Valid <> 0L then rendered <- rendered + get span Advance
            period <- period + 1L
        // Rounded up. What is rendered exceeds this only if the rate was lowered since.
        let lead = (LeadFrames * get v Rate + OutputRate - 1L) / OutputRate
        let frames = get v Frames
        let wanted = if rendered > lead then rendered else lead
        let ahead = if wanted >= frames then frames - 1L else wanted
        let at = play + ahead
        (if at >= frames then at - frames else at) * get v Align

// --- mixing -----------------------------------------------------------------

/// One channel of one PCM frame as a signed 16-bit value.
let private sample (at: int64) (bits: int64) : int64 =
    if bits = 8L then ((int64 (ptrRead8 at) &&& 0xFFL) - 128L) * 256L
    else ((read16 at) ^^^ 0x8000L) - 0x8000L

let private add (at: int64) (value: int64) : unit = ptrWrite64 at (ptrRead64 at + value)

/// The float32 at this address. Subnormals, infinities and NaNs become 0.
let private readFloat (at: int64) : float =
    let bits = read32 at
    let exponent = (bits >>> 23) &&& 255L
    if exponent = 0L || exponent = 255L then 0.0
    else
        System.BitConverter.Int64BitsToDouble (
            ((bits &&& 0x80000000L) <<< 32) ||| ((exponent + 896L) <<< 52) ||| ((bits &&& 0x7FFFFFL) <<< 29))

/// Add one channel, interpolated from the float32 at `a` to that at `b`. A double holds any finite
/// sample, so overrange ones are scaled by the gain first. Only then does the accumulator saturate,
/// at 2^61: over 20000 times full scale, with room for the PCM voices and for finishSample.
let private addFloat (at: int64) (a: int64) (b: int64) (fraction: int64) (gain: int64) : unit =
    let mutable value = readFloat a * float (OutputRate - fraction)
    if fraction <> 0L then value <- value + readFloat b * float fraction
    let scaled = value * 32768.0 * float gain
    let limit = float FloatLimit
    let part =
        if scaled >= limit then FloatLimit
        elif scaled <= 0.0 - limit then 0L - FloatLimit
        else int64 scaled
    let sum = ptrRead64 at + part
    ptrWrite64 at (if sum > FloatLimit then FloatLimit elif sum < 0L - FloatLimit then 0L - FloatLimit else sum)

/// Add up to `count` stereo output frames of a playing voice to the accumulator, and record them as
/// the span of `period`. Returns 0 if the voice has nothing to play.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsMix")>]
let mix (v: int64) (target: int64) (count: int64) (period: int64) : int64 =
    if get v Playing = 0L || get v Ended <> 0L then 0L
    else
        let data = get v Data
        let frames = get v Frames
        let align = get v Align
        let bits = get v Bits
        let stereo = get v Channels = 2L
        let rate = get v Rate
        let looping = get v Looping <> 0L
        let left = get v Left
        let right = get v Right
        let start = get v Mix
        let mutable frame = start
        let mutable fraction = get v MixFraction
        let mutable advance = 0L
        let mutable ended = 0L
        let mutable i = 0L
        while i < count && ended = 0L do
            // A loop interpolates into its start; a one-shot holds its last frame.
            let after = if frame + 1L < frames then frame + 1L elif looping then 0L else frame
            let a = data + frame * align
            let b = data + after * align
            if bits = 32L then
                let other = if stereo then 4L else 0L
                addFloat (target + i * 16L) a b fraction left
                addFloat (target + i * 16L + 8L) (a + other) (b + other) fraction right
            else
                let first = sample a bits * (OutputRate - fraction) + sample b bits * fraction
                let second =
                    if stereo then
                        let other = bits / 8L
                        sample (a + other) bits * (OutputRate - fraction) + sample (b + other) bits * fraction
                    else first
                add (target + i * 16L) (first * left)
                add (target + i * 16L + 8L) (second * right)
            let next = fraction + rate
            let step = next / OutputRate
            fraction <- next - step * OutputRate
            frame <- frame + step
            advance <- advance + step
            if frame >= frames then
                if looping then
                    // At most 5 frames a step. Dividing by a variable would raise, which needs a heap.
                    while frame >= frames do frame <- frame - frames
                else
                    ended <- 1L
                    advance <- frames - start
                    frame <- 0L
                    fraction <- 0L
            i <- i + 1L
        let span = v + Spans + period * SpanBytes
        put span Advance advance
        put span NextFrame frame
        put span NextFraction fraction
        put span SpanEnded ended
        put span Valid 1L
        put v Mix frame
        put v MixFraction fraction
        put v Ended ended
        1L

/// Apply the master gain. This is the only place that rounds to 16 bits or clips to them.
let private finishSample (total: int64) (master: int64) : int =
    let value = (total / OutputRate * master + 0x80000000L) >>> 32
    let clipped = if value > 32767L then 32767L elif value < -32768L then -32768L else value
    int (clipped &&& 0xFFFFL)

[<UnmanagedCallersOnly(EntryPoint = "RbtDsFinish")>]
let finish (source: int64) (target: int64) (count: int64) (left: int64) (right: int64) : unit =
    let mutable i = 0L
    while i < count do
        ptrWrite16 (target + i * 4L) (finishSample (ptrRead64 (source + i * 16L)) left)
        ptrWrite16 (target + i * 4L + 2L) (finishSample (ptrRead64 (source + i * 16L + 8L)) right)
        i <- i + 1L

// --- consumption ------------------------------------------------------------

/// The device has consumed `period`. Returns 0 if the voice no longer has a part in it; otherwise
/// moves the play position and describes the move in `out`.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsConsume")>]
let consume (v: int64) (period: int64) (out: int64) : int64 =
    let span = v + Spans + period * SpanBytes
    if get span Valid = 0L then 0L
    else
        put span Valid 0L
        put out FromFrame (get v Play)
        put out FromFresh (get v Fresh)
        put out Moved (get span Advance)
        put v Play (get span NextFrame)
        put v PlayFraction (get span NextFraction)
        let ended = get span SpanEnded <> 0L
        // Looping may have been requested after the end was rendered: then this is a wrap.
        let stopped = ended && get v Looping = 0L
        if ended then put v Ended 0L
        if stopped then put v Playing 0L
        put v Fresh (if stopped then 1L else 0L)
        put out Stopped (if stopped then 1L else 0L)
        1L

/// Did that move reach byte `offset`? Positions count when the cursor arrives at or passes them.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsCrossed")>]
let crossed (consumed: int64) (offset: int64) (align: int64) (size: int64) : int64 =
    let start = get consumed FromFrame * align
    let stop = start + get consumed Moved * align
    let ahead = offset > start || (offset = start && get consumed FromFresh <> 0L)
    if ahead then (if offset <= stop then 1L else 0L)
    elif get consumed Stopped = 0L && offset + size <= stop then 1L
    else 0L

// --- locks ------------------------------------------------------------------

/// Resolve a Lock into out = { offset, first bytes, second bytes }. Without `wraps` the region is
/// cut at the end of the buffer. Returns 0 for invalid arguments.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsLock")>]
let lockRegion (size: int64) (offset: int64) (bytes: int64) (flags: int64) (cursor: int64) (wraps: int64)
               (out: int64) : int64 =
    let at = if (flags &&& 1L) <> 0L then cursor else offset
    let length = if (flags &&& 2L) <> 0L then size else bytes
    if flags > 3L || at >= size || length = 0L || length > size then 0L
    else
        let room = size - at
        let first = if length < room then length else room
        put out 0L at
        put out 8L first
        put out 16L (if wraps <> 0L then length - first else 0L)
        1L

[<UnmanagedCallersOnly(EntryPoint = "RbtDsCopy")>]
let copy (target: int64) (source: int64) (bytes: int64) : unit =
    let mutable i = 0L
    while i + 8L <= bytes do
        ptrWrite64 (target + i) (ptrRead64 (source + i))
        i <- i + 8L
    while i < bytes do
        ptrWrite8 (target + i) (ptrRead8 (source + i))
        i <- i + 1L
