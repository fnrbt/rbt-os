/// DirectSound mixer, cursors and lock geometry for dsound.dll, without a heap.
///
/// dsound.c owns all storage and serializes every call here that reads or writes shared state. Voice,
/// Span, Consumed, Region and Storage below are byte offsets of its structs, which it checks. Every
/// argument is an int64: pointers and signed values as such, DWORDs zero-extended.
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
let [<Literal>] Fresh = 112L // First span after starting, seeking or resuming includes its start.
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

// struct Region: one outstanding Lock. Its second part, if any, starts at 0.
let [<Literal>] RegionNext = 0L
let [<Literal>] RegionOffset = 8L
let [<Literal>] FirstBytes = 16L
let [<Literal>] SecondBytes = 24L
let [<Literal>] RegionOwner = 32L

// struct Storage
let [<Literal>] Regions = 8L // The outstanding ones, of all duplicates
let [<Literal>] Deferred = 16L // May any mark be set?
let [<Literal>] Staging = 24L
// A bit for each byte that was unlocked but is not published yet. 0 until two nonempty regions have
// been outstanding at once: before that no byte is ever deferred, so nothing here uses it.
let [<Literal>] Marks = 32L
let [<Literal>] Samples = 48L // In place, unlike the others

let [<Literal>] OutputRate = 48000L
let [<Literal>] Periods = 4L // As in dsound.c, which checks this.
let [<Literal>] LeadsPerSecond = 100L // The write cursor leads by at least 10 ms.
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
    put v Fresh 1L

[<UnmanagedCallersOnly(EntryPoint = "RbtDsSeek")>]
let seek (v: int64) (frame: int64) : unit =
    forget v
    put v Play frame
    put v PlayFraction 0L
    put v Mix frame
    put v MixFraction 0L
    put v Fresh 1L

/// The write cursor in bytes. While playing it leads by 10 ms of source frames at the current rate,
/// rounded down and modulo the buffer, as Wine's does, or by all that this voice has rendered and the
/// device has not consumed, if that is more. Other voices' queued sound does not count.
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
        let frames = get v Frames
        // At most 2000 frames. Dividing by a variable would raise, which needs a heap.
        let mutable lead = get v Rate / LeadsPerSecond
        while lead >= frames do lead <- lead - frames
        // Compared after wrapping, so that a short buffer's lead cannot land in what is rendered.
        let at =
            if rendered >= lead then get v Mix
            elif play + lead >= frames then play + lead - frames
            else play + lead
        at * get v Align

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

/// Resolve a Lock into the geometry of `region`. Without `wraps` it is cut at the end of the buffer.
/// It may be empty. Returns 0 for invalid arguments, and then leaves `region` alone.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsLock")>]
let lockRegion (size: int64) (offset: int64) (bytes: int64) (flags: int64) (cursor: int64) (wraps: int64)
               (region: int64) : int64 =
    let at = if (flags &&& 1L) <> 0L then cursor else offset
    let length = if (flags &&& 2L) <> 0L then size else bytes
    if flags > 3L || at >= size || length > size then 0L
    else
        let room = size - at
        let first = if length < room then length else room
        put region RegionOffset at
        put region FirstBytes first
        put region SecondBytes (if wraps <> 0L then length - first else 0L)
        1L

/// The region that an Unlock by `owner` ends: one of exactly these lengths if there is one, otherwise
/// one that is at least as long. Returns 0 if there is neither.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsFind")>]
let findRegion (regions: int64) (owner: int64) (offset: int64) (first: int64) (second: int64) : int64 =
    let mutable found = 0L
    let mutable exact = 0L
    let mutable region = regions
    while region <> 0L && exact = 0L do
        let firstRoom = get region FirstBytes
        let secondRoom = get region SecondBytes
        if get region RegionOwner = owner && get region RegionOffset = offset
           && first <= firstRoom && second <= secondRoom then
            if first = firstRoom && second = secondRoom then
                found <- region
                exact <- 1L
            elif found = 0L then found <- region
        region <- get region RegionNext
    found

let private copyBytes (target: int64) (source: int64) (bytes: int64) : unit =
    let mutable output = target
    let mutable input = source
    let mutable left = bytes
    while left >= 32L do
        ptrWrite64 output (ptrRead64 input)
        ptrWrite64 (output + 8L) (ptrRead64 (input + 8L))
        ptrWrite64 (output + 16L) (ptrRead64 (input + 16L))
        ptrWrite64 (output + 24L) (ptrRead64 (input + 24L))
        output <- output + 32L
        input <- input + 32L
        left <- left - 32L
    while left >= 8L do
        ptrWrite64 output (ptrRead64 input)
        output <- output + 8L
        input <- input + 8L
        left <- left - 8L
    while left > 0L do
        ptrWrite8 output (ptrRead8 input)
        output <- output + 1L
        input <- input + 1L
        left <- left - 1L

[<UnmanagedCallersOnly(EntryPoint = "RbtDsCopy")>]
let copy (target: int64) (source: int64) (bytes: int64) : unit = copyBytes target source bytes

/// Where the outstanding regions that contain byte `at` end, or `at` itself if none does.
let private coveredUntil (regions: int64) (at: int64) : int64 =
    let mutable last = at
    let mutable region = regions
    while region <> 0L do
        let first = get region RegionOffset
        let firstEnd = first + get region FirstBytes
        let secondEnd = get region SecondBytes // This part starts at 0.
        if first <= at && firstEnd > last then last <- firstEnd
        if secondEnd > last then last <- secondEnd
        region <- get region RegionNext
    last

/// Where the first outstanding region after the uncovered byte `at` starts, but at most `stop`.
let private freeUntil (regions: int64) (at: int64) (stop: int64) : int64 =
    let mutable last = stop
    let mutable region = regions
    while region <> 0L do
        let first = get region RegionOffset
        if first > at && first < last then last <- first
        region <- get region RegionNext
    last

/// 1 <<< (at &&& 7)
let private markOf (at: int64) : int64 =
    (if (at &&& 1L) <> 0L then 2L else 1L)
    * (if (at &&& 2L) <> 0L then 4L else 1L)
    * (if (at &&& 4L) <> 0L then 16L else 1L)

/// Mark bytes as unlocked but not published.
let private defer (s: int64) (start: int64) (stop: int64) : unit =
    let marks = get s Marks
    let mutable at = start
    while at < stop do
        let address = marks + (at >>> 3)
        if (at &&& 7L) = 0L && at + 8L <= stop then
            ptrWrite8 address 255
            at <- at + 8L
        else
            let marked = int64 (ptrRead8 address) &&& 0xFFL
            ptrWrite8 address (int (marked ||| markOf at))
            at <- at + 1L
    put s Deferred 1L

/// Publish the marked bytes among these, and clear their marks.
let private publish (s: int64) (start: int64) (stop: int64) : unit =
    let marks = get s Marks
    let staging = get s Staging
    let data = s + Samples
    let mutable at = start
    while at < stop do
        let address = marks + (at >>> 3)
        let marked = int64 (ptrRead8 address) &&& 0xFFL
        let whole = (at &&& 7L) = 0L && at + 8L <= stop
        if whole && marked = 0L then at <- at + 8L
        elif whole && marked = 255L then
            ptrWrite64 (data + at) (ptrRead64 (staging + at))
            ptrWrite8 address 0
            at <- at + 8L
        else
            let mark = markOf at
            if (marked &&& mark) <> 0L then
                ptrWrite8 (data + at) (ptrRead8 (staging + at))
                ptrWrite8 address (int (marked - mark))
            at <- at + 1L

/// One part of a region that is no longer outstanding, of which the bytes before `written` were
/// reported as written.
let private settlePart (s: int64) (start: int64) (written: int64) (stop: int64) : unit =
    let regions = get s Regions
    let mutable at = start
    while at < stop do
        let covered = coveredUntil regions at
        let next = if covered > at then covered else freeUntil regions at stop
        let last = if written < next then written else next
        if covered > at then
            if last > at then defer s at last
        elif get s Deferred = 0L then
            if last > at then copyBytes (s + Samples + at) (get s Staging + at) (last - at)
        else
            if last > at then defer s at last
            publish s at next
        at <- next

/// `region` has left the list of outstanding ones. Publish what was written there, now or in earlier
/// regions, except where another outstanding region lets the application write: those bytes are not
/// even read, and wait until the last such region ends.
[<UnmanagedCallersOnly(EntryPoint = "RbtDsSettle")>]
let settle (s: int64) (region: int64) (first: int64) (second: int64) : unit =
    let offset = get region RegionOffset
    settlePart s offset (offset + first) (offset + get region FirstBytes)
    settlePart s 0L second (get region SecondBytes)
