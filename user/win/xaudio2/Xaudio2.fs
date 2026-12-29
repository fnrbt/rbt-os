/// XAudio2 source voices for xaudio2_7.dll, without a heap: formats, buffer queue, resampling, mixing.
///
/// xaudio2.c owns all storage and serializes the calls for one engine. The offsets below are those of
/// its structs, which it checks. Every argument is an int64: pointers and signed values as such,
/// UINT32s zero-extended, and floats by address.
///
/// RbtXaNext runs a voice until something happens that the application must hear of, and returns that.
/// The caller reports it with no lock held, so the callback may change this very voice, and calls
/// again; a buffer submitted from OnBufferEnd therefore continues the stream without a gap.
///
/// A position is a frame plus Fraction / Unit, where Unit is 65536 times the output rate. While a
/// voice's frequency ratio is 1, resampling thus never drifts.
module Xaudio2

open System
open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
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

let [<Literal>] Channels = 0L // The first four are also what RbtXaFormat writes.
let [<Literal>] Kind = 8L
let [<Literal>] Align = 16L
let [<Literal>] Rate = 24L
let [<Literal>] OutputRate = 32L
let [<Literal>] StepWhole = 40L // Input frames per output frame
let [<Literal>] StepFraction = 48L
let [<Literal>] Playing = 56L
let [<Literal>] Filled = 64L // Output frames done in this pass
let [<Literal>] Position = 72L // In the first buffer; before that has begun, what the last one overshot.
let [<Literal>] Fraction = 80L
let [<Literal>] Played = 88L
let [<Literal>] StreamEnded = 96L // OnStreamEnd is due.
let [<Literal>] Connected = 104L
let [<Literal>] Gains = 112L // Double: source channel 0 to left and right, then source channel 1
let [<Literal>] Volume = 144L // Float, as are the next two
let [<Literal>] ChannelVolumes = 148L
let [<Literal>] Matrix = 156L // Source channel * 2 + output channel, which is not the API's order
let [<Literal>] Count = 176L
let [<Literal>] Queue = 184L

// struct Entry
let [<Literal>] EntryBytes = 64L
let [<Literal>] Data = 0L
let [<Literal>] Context = 8L
let [<Literal>] PlayBegin = 16L
let [<Literal>] PlayEnd = 24L
let [<Literal>] LoopBegin = 32L
let [<Literal>] LoopEnd = 40L
let [<Literal>] Loops = 48L
let [<Literal>] Flags = 56L

let [<Literal>] Last = 1L // XAUDIO2_END_OF_STREAM
let [<Literal>] Begun = 2L
let [<Literal>] Flushed = 4L // Only its OnBufferEnd is still to come.

let [<Literal>] MaxQueued = 64L
let [<Literal>] Infinite = 255L

// Kinds: bits per sample for PCM, or this
let [<Literal>] Float32 = 33L

// What RbtXaNext returns
let [<Literal>] Idle = 0L
let [<Literal>] BufferStart = 1L
let [<Literal>] BufferEnd = 2L
let [<Literal>] LoopEnded = 3L
let [<Literal>] StreamEnd = 4L

let private get (s: int64) (field: int64) : int64 = ptrRead64 (s + field)
let private put (s: int64) (field: int64) (value: int64) : unit = ptrWrite64 (s + field) value
let private read16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL
let private read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private readDouble (address: int64) : float = BitConverter.Int64BitsToDouble (ptrRead64 address)
let private writeDouble (address: int64) (value: float) : unit =
    ptrWrite64 address (BitConverter.DoubleToInt64Bits value)

let private isFinite (bits: int64) : bool = ((bits >>> 23) &&& 255L) <> 255L

/// Widen the bits of a float32. Subnormals, infinities and NaNs become 0.
let private widen (bits: int64) : float =
    let exponent = (bits >>> 23) &&& 255L
    if exponent = 0L || exponent = 255L then 0.0
    else
        BitConverter.Int64BitsToDouble (
            ((bits &&& 0x80000000L) <<< 32) ||| ((exponent + 896L) <<< 52) ||| ((bits &&& 0x7FFFFFL) <<< 29))

let private readFloat (address: int64) : float = widen (read32 address)

// --- formats and levels -----------------------------------------------------

/// Check a WAVEFORMATEX and describe it in the first four fields of `out`. Returns 0, 1 if it is
/// invalid, or 2 if XAudio2 has such a format but this implementation does not.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaFormat")>]
let format (at: int64) (out: int64) : int64 =
    let given = read16 at
    let channels = read16 (at + 2L)
    let rate = read32 (at + 4L)
    let align = read16 (at + 12L)
    let bits = read16 (at + 14L)
    let extensible = given = 0xFFFEL
    let extended = extensible && read16 (at + 16L) >= 22L
    // KSDATAFORMAT_SUBTYPE_* are a format tag followed by a fixed suffix.
    let tag =
        if not extensible then given
        elif not extended then 0L
        elif read32 (at + 28L) = 0x100000L && ptrRead64 (at + 32L) = 0x719B3800AA000080L then read32 (at + 24L)
        else 0xFFFFL
    // Fewer valid bits than the container has are left-justified, so they need no other treatment.
    let valid = if extended then read16 (at + 18L) else bits
    if tag = 0L || rate < 1000L || rate > 200000L || channels < 1L || channels > 64L then 1L
    elif tag <> 1L && tag <> 3L then 2L
    elif align * 8L <> channels * bits || read32 (at + 8L) <> rate * align || valid < 1L || valid > bits then 1L
    elif tag = 1L && bits <> 8L && bits <> 16L && bits <> 24L && bits <> 32L then 1L
    elif tag = 3L && bits <> 32L then (if bits = 64L then 2L else 1L)
    elif channels > 2L then 2L
    else
        put out Channels channels
        put out Kind (if tag = 3L then Float32 else bits)
        put out Align align
        put out Rate rate
        0L

/// Are these `count` floats usable as volumes, that is at most 2^24 in magnitude?
[<UnmanagedCallersOnly(EntryPoint = "RbtXaLevels")>]
let levels (at: int64) (count: int64) : int64 =
    let mutable good = 1L
    let mutable i = 0L
    while i < count do
        if (read32 (at + i * 4L) &&& 0x7FFFFFFFL) > 0x4B800000L then good <- 0L
        i <- i + 1L
    good

/// Combine the voice's volumes with its output matrix.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaGain")>]
let gain (v: int64) : unit =
    let volume = if get v Connected <> 0L then readFloat (v + Volume) else 0.0
    let mutable i = 0L
    while i < 4L do
        let own = readFloat (v + ChannelVolumes + (i >>> 1) * 4L)
        writeDouble (v + Gains + i * 8L) (volume * own * readFloat (v + Matrix + i * 4L))
        i <- i + 1L

let private unitOf (outputRate: int64) : int64 = outputRate * 65536L

/// Is this float a frequency ratio? The limits are 1/1024 and 1024.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaRatio")>]
let ratioValid (at: int64) : int64 =
    let bits = read32 at
    if bits >= 0x3A800000L && bits <= 0x44800000L then 1L else 0L

/// Set the pace for the voice's Rate and OutputRate and the frequency ratio at `ratio`.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaPace")>]
let pace (v: int64) (ratio: int64) : unit =
    let output = get v OutputRate
    let step = int64 (float (get v Rate) * readFloat ratio * 65536.0 + 0.5)
    // Division by a variable could raise, which needs a heap.
    let whole = if output = 48000L then step / 3145728000L else step / 2890137600L
    put v StepWhole whole
    put v StepFraction (step - whole * unitOf output)
    // The unit may have changed with the output rate.
    if get v Fraction >= unitOf output then put v Fraction 0L

// --- queue ------------------------------------------------------------------

let private entry (v: int64) (index: int64) : int64 = v + Queue + index * EntryBytes

/// The first buffer from `index` on that has not been flushed, or Count
let private unflushed (v: int64) (index: int64) : int64 =
    let count = get v Count
    let mutable i = index
    while i < count && (get (entry v i) Flags &&& Flushed) <> 0L do
        i <- i + 1L
    i

let private remove (v: int64) (index: int64) : unit =
    let count = get v Count - 1L
    let mutable at = entry v index
    let stop = entry v count
    while at < stop do
        ptrWrite64 at (ptrRead64 (at + EntryBytes))
        at <- at + 8L
    put v Count count

/// Queue an XAUDIO2_BUFFER, which is packed. Returns 0, 1 if it is invalid, or 2 if the queue is full.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaSubmit")>]
let submit (v: int64) (buffer: int64) : int64 =
    let flags = read32 buffer
    let bytes = read32 (buffer + 4L)
    let data = ptrRead64 (buffer + 8L)
    let start = read32 (buffer + 16L)
    let length = read32 (buffer + 20L)
    let loopStart = read32 (buffer + 24L)
    let loopLength = read32 (buffer + 28L)
    let loops = read32 (buffer + 32L)
    // Alignments are 1, 2, 3, 4, 6 and 8. Division by a variable could raise, which needs a heap.
    let align = get v Align
    let frames =
        if align = 1L then bytes
        elif align = 2L then bytes / 2L
        elif align = 3L then bytes / 3L
        elif align = 4L then bytes / 4L
        elif align = 6L then bytes / 6L
        else bytes / 8L
    let stop = if length = 0L then frames else start + length
    let loopStop = if loopLength = 0L then stop else loopStart + loopLength
    let looped =
        if loops = 0L then loopStart = 0L && loopLength = 0L
        else loops <= Infinite && loopStart < loopStop && loopStop > start && loopStop <= stop
    if (flags &&& ~~~0x40L) <> 0L || data = 0L || bytes = 0L || bytes > 0x80000000L || frames * align <> bytes
       || start >= stop || stop > frames || not looped then 1L
    elif get v Count >= MaxQueued then 2L
    else
        let e = entry v (get v Count)
        put e Data data
        put e Context (ptrRead64 (buffer + 36L))
        put e PlayBegin start
        put e PlayEnd stop
        put e LoopBegin loopStart
        put e LoopEnd loopStop
        put e Loops loops
        put e Flags (if flags <> 0L then Last else 0L)
        put v Count (get v Count + 1L)
        0L

/// Drop every buffer but the one a started voice is in the middle of. They stay queued until
/// RbtXaNext has returned their ends.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaFlush")>]
let flush (v: int64) : unit =
    let count = get v Count
    let head = unflushed v 0L
    let kept = get v Playing <> 0L && head < count && (get (entry v head) Flags &&& Begun) <> 0L
    let mutable i = if kept then head + 1L else head
    while i < count do
        let e = entry v i
        put e Flags (get e Flags ||| Flushed)
        i <- i + 1L
    if not kept then
        put v Position 0L
        put v Fraction 0L

/// Discontinuity: the stream ends with what is queued now.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaDiscontinuity")>]
let discontinuity (v: int64) : unit =
    let i = get v Count - 1L
    if i >= 0L then
        let e = entry v i
        put e Flags (get e Flags ||| Last)

/// Leave the current buffer's loop at the end of this round.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaExitLoop")>]
let exitLoop (v: int64) : unit =
    let head = unflushed v 0L
    if head < get v Count then put (entry v head) Loops 0L

/// The context of the current or next buffer, or 0
[<UnmanagedCallersOnly(EntryPoint = "RbtXaCurrent")>]
let current (v: int64) : int64 =
    let head = unflushed v 0L
    if head < get v Count then get (entry v head) Context else 0L

/// Does RbtXaNext have anything to return even if the voice is stopped?
[<UnmanagedCallersOnly(EntryPoint = "RbtXaPending")>]
let pending (v: int64) : int64 =
    let count = get v Count
    let mutable found = get v StreamEnded
    let mutable i = 0L
    while i < count do
        if (get (entry v i) Flags &&& Flushed) <> 0L then found <- 1L
        i <- i + 1L
    found

// --- passes -----------------------------------------------------------------

/// Start a pass of `frames` output frames. Returns how many bytes the queue is short of for it.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaBegin")>]
let beginPass (v: int64) (frames: int64) : int64 =
    put v Filled 0L
    let output = get v OutputRate
    let total = get v Fraction + frames * get v StepFraction + unitOf output - 1L
    let partial = if output = 48000L then total / 3145728000L else total / 2890137600L
    let mutable needed = get v Position + frames * get v StepWhole + partial
    let mutable endless = false
    let count = get v Count
    let mutable i = 0L
    while i < count do
        let e = entry v i
        let flags = get e Flags
        if (flags &&& Flushed) = 0L then
            // Position counts from the start of a buffer's data once that has begun.
            if (flags &&& Begun) <> 0L then needed <- needed - get e PlayEnd
            else needed <- needed - (get e PlayEnd - get e PlayBegin)
            let loops = get e Loops
            if loops = Infinite then endless <- true
            else needed <- needed - loops * (get e LoopEnd - get e LoopBegin)
        i <- i + 1L
    let bytes = needed * get v Align
    if endless || needed <= 0L then 0L elif bytes > 0xFFFFFFFFL then 0xFFFFFFFFL else bytes

/// One channel of one frame, in units of a 16-bit sample
let private sample (at: int64) (kind: int64) : float =
    if kind = 16L then float ((read16 at ^^^ 0x8000L) - 0x8000L)
    elif kind = Float32 then readFloat at * 32768.0
    elif kind = 8L then float (((int64 (ptrRead8 at) &&& 0xFFL) - 128L) * 256L)
    elif kind = 24L then
        let value = read16 at ||| ((int64 (ptrRead8 (at + 2L)) &&& 0xFFL) <<< 16)
        float ((value ^^^ 0x800000L) - 0x800000L) / 256.0
    else float ((read32 at ^^^ 0x80000000L) - 0x80000000L) / 65536.0

/// Mix the buffer at queue index `head` up to `stop` or the end of the pass.
let private run (v: int64) (head: int64) (stop: int64) (target: int64) (frames: int64) : unit =
    let e = entry v head
    let kind = get v Kind
    let align = get v Align
    let stereo = get v Channels = 2L
    let other = align >>> 1
    let data = get e Data
    let unit = unitOf (get v OutputRate)
    let scale = 1.0 / float unit
    let whole = get v StepWhole
    let part = get v StepFraction
    let gainLL = readDouble (v + Gains)
    let gainLR = readDouble (v + Gains + 8L)
    let gainRL = readDouble (v + Gains + 16L)
    let gainRR = readDouble (v + Gains + 24L)
    // The frame that follows the last one here: that of the loop or the next buffer, else the same.
    let next = unflushed v (head + 1L)
    let after =
        if get e Loops <> 0L then data + get e LoopBegin * align
        elif (get e Flags &&& Last) = 0L && next < get v Count then
            let n = entry v next
            get n Data + get n PlayBegin * align
        else data + (stop - 1L) * align
    let start = get v Position
    let mutable position = start
    let mutable fraction = get v Fraction
    let mutable i = get v Filled
    while i < frames && position < stop do
        let a = data + position * align
        let b = if position + 1L < stop then a + align else after
        let mutable first = sample a kind
        if fraction <> 0L then first <- first + (sample b kind - first) * (float fraction * scale)
        let mutable left = first * gainLL
        let mutable right = first * gainLR
        if stereo then
            let mutable second = sample (a + other) kind
            if fraction <> 0L then second <- second + (sample (b + other) kind - second) * (float fraction * scale)
            left <- left + second * gainRL
            right <- right + second * gainRR
        let out = target + i * 16L
        writeDouble out (readDouble out + left)
        writeDouble (out + 8L) (readDouble (out + 8L) + right)
        position <- position + whole
        fraction <- fraction + part
        if fraction >= unit then
            fraction <- fraction - unit
            position <- position + 1L
        i <- i + 1L
    put v Position position
    put v Fraction fraction
    put v Played (get v Played + position - start)
    put v Filled i

/// Continue until the next event or the end of the pass (Idle), adding stereo frames to `target`. An
/// event's buffer context goes to `out`. With `frames` 0 this only returns events already due.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaNext")>]
let next (v: int64) (target: int64) (frames: int64) (out: int64) : int64 =
    let mutable result = -1L
    while result < 0L do
        let count = get v Count
        let head = unflushed v 0L
        put out 0L 0L
        if get v StreamEnded <> 0L then
            put v StreamEnded 0L
            result <- StreamEnd
        elif count <> 0L && (get (entry v 0L) Flags &&& Flushed) <> 0L then
            put out 0L (get (entry v 0L) Context)
            remove v 0L
            result <- BufferEnd
        elif head < count && unflushed v (head + 1L) <> head + 1L then
            put out 0L (get (entry v (head + 1L)) Context)
            remove v (head + 1L)
            result <- BufferEnd
        elif get v Playing = 0L then result <- Idle
        else
            // Nothing is flushed any more, so the first buffer is the current one.
            let e = entry v 0L
            let flags = if count = 0L then 0L else get e Flags
            let position = get v Position
            let looping = count <> 0L && get e Loops <> 0L
            let stop = if count = 0L then 0L elif looping then get e LoopEnd else get e PlayEnd
            if (flags &&& Begun) <> 0L && position >= stop then
                // Reported in the pass that reaches it, even if the pass is complete.
                put out 0L (get e Context)
                if looping then
                    put v Position (get e LoopBegin + position - stop)
                    if get e Loops <> Infinite then put e Loops (get e Loops - 1L)
                    result <- LoopEnded
                else
                    put v Position (position - stop)
                    if (flags &&& Last) <> 0L then
                        put v Position 0L
                        put v Fraction 0L
                        put v Played 0L
                        put v StreamEnded 1L
                    remove v 0L
                    result <- BufferEnd
            elif get v Filled >= frames then result <- Idle
            elif count = 0L then
                // Starved: silence, and whatever comes next starts at its own beginning.
                put v Played (get v Played - position)
                put v Position 0L
                put v Fraction 0L
                put v Filled frames
            elif (flags &&& Begun) = 0L then
                put e Flags (flags ||| Begun)
                put v Position (get e PlayBegin + position)
                put out 0L (get e Context)
                result <- BufferStart
            else run v 0L stop target frames
    result

/// The only place that rounds to 16 bits or clips
let private finishSample (value: float) : int =
    let clipped = if value > 32767.0 then 32767.0 elif value < -32768.0 then -32768.0 else value
    int ((int64 (clipped + 32768.5) - 32768L) &&& 0xFFFFL)

/// Convert a pass to 16 bits. `levels` has the mastering volume and its two channel volumes.
[<UnmanagedCallersOnly(EntryPoint = "RbtXaFinish")>]
let finish (source: int64) (target: int64) (frames: int64) (levels: int64) : unit =
    let volume = readFloat levels
    let left = volume * readFloat (levels + 4L)
    let right = volume * readFloat (levels + 8L)
    let mutable i = 0L
    while i < frames do
        ptrWrite16 (target + i * 4L) (finishSample (readDouble (source + i * 16L) * left))
        ptrWrite16 (target + i * 4L + 2L) (finishSample (readDouble (source + i * 16L + 8L) * right))
        i <- i + 1L
