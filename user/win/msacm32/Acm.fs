/// PCM and Microsoft ADPCM sample conversion for msacm32.dll, without a heap.
///
/// The C side has validated everything: formats, block sizes, each block's predictors and deltas,
/// buffer lengths, and that the buffers do not overlap. Every argument is an int64. Samples are
/// little-endian at any alignment, so they are accessed by byte.
module Acm

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"

let private read8 (at: int64) : int64 = int64 (ptrRead8 at) &&& 0xFFL
let private write8 (at: int64) (value: int64) : unit = ptrWrite8 at (int (value &&& 0xFFL))

let private read16 (at: int64) : int64 =
    ((read8 at ||| (read8 (at + 1L) <<< 8)) ^^^ 0x8000L) - 0x8000L

let private write16 (at: int64) (value: int64) : unit =
    write8 at value
    write8 (at + 1L) (value >>> 8)

let private saturate (value: int64) : int64 =
    if value > 32767L then 32767L elif value < -32768L then -32768L else value

// --- PCM --------------------------------------------------------------------

/// One sample as a signed 16-bit value.
let private load (at: int64) (bits: int64) : int64 =
    if bits = 8L then (read8 at - 128L) * 256L else read16 at

/// 8-bit output keeps the high byte, offset to unsigned.
let private store (at: int64) (bits: int64) (value: int64) : unit =
    if bits = 8L then write8 at ((value >>> 8) + 128L) else write16 at value

/// Convert one frame, whatever the rates.
let private convertFrame (from: int64) (into: int64) (sourceChannels: int64) (sourceBits: int64)
                         (targetChannels: int64) (targetBits: int64) : unit =
    let left = load from sourceBits
    let right = if sourceChannels = 2L then load (from + (sourceBits >>> 3)) sourceBits else left
    if targetChannels = 2L then
        store into targetBits left
        store (into + (targetBits >>> 3)) targetBits right
    elif sourceChannels = 2L then store into targetBits (saturate (left + right)) // As Windows: not the average.
    else store into targetBits left

/// Between equal rates.
[<UnmanagedCallersOnly(EntryPoint = "RbtAcmPcm")>]
let pcm (source: int64) (target: int64) (frames: int64) (sourceChannels: int64) (sourceBits: int64)
        (targetChannels: int64) (targetBits: int64) : unit =
    let sourceAlign = sourceChannels * (sourceBits >>> 3)
    let targetAlign = targetChannels * (targetBits >>> 3)
    let mutable from = source
    let mutable into = target
    let mutable i = 0L
    while i < frames do
        convertFrame from into sourceChannels sourceBits targetChannels targetBits
        from <- from + sourceAlign
        into <- into + targetAlign
        i <- i + 1L

/// Between unequal rates, by repeating or dropping frames. Returns the number of source frames consumed in the
/// low 32 bits, and of target frames written in the high 32, both unsigned: `frames` and `room` are below 2^32.
/// Fewer than `frames` are consumed only if the target filled up before all repeats of the next one were written.
/// Rates are below 2^32, so `phase` never exceeds 2^33.
[<UnmanagedCallersOnly(EntryPoint = "RbtAcmResample")>]
let resample (source: int64) (target: int64) (frames: int64) (room: int64) (sourceRate: int64) (targetRate: int64)
             (sourceChannels: int64) (sourceBits: int64) (targetChannels: int64) (targetBits: int64) : int64 =
    let sourceAlign = sourceChannels * (sourceBits >>> 3)
    let targetAlign = targetChannels * (targetBits >>> 3)
    let mutable from = source
    let mutable into = target
    let mutable written = 0L
    let mutable consumed = 0L
    let mutable phase = sourceRate / 2L
    let mutable full = false
    while consumed < frames && not full do
        phase <- phase + targetRate
        while phase > sourceRate && written < room do
            convertFrame from into sourceChannels sourceBits targetChannels targetBits
            into <- into + targetAlign
            written <- written + 1L
            phase <- phase - sourceRate
        if phase > sourceRate then full <- true
        else
            from <- from + sourceAlign
            consumed <- consumed + 1L
    consumed ||| (written <<< 32)

// --- Microsoft ADPCM --------------------------------------------------------

let [<Literal>] MinDelta = 16L
let [<Literal>] MaxDelta = 2796202L // (2^31 - 1) / 768: adapting it still fits 32 bits.

/// The standard coefficient pairs, in 1/256.
let private firstCoefficient (predictor: int64) : int64 =
    if predictor = 0L then 256L
    elif predictor = 1L then 512L
    elif predictor = 2L then 0L
    elif predictor = 3L then 192L
    elif predictor = 4L then 240L
    elif predictor = 5L then 460L
    else 392L

let private secondCoefficient (predictor: int64) : int64 =
    if predictor = 1L then -256L
    elif predictor = 3L then 64L
    elif predictor = 5L then -208L
    elif predictor = 6L then -232L
    else 0L

/// The step size's growth, in 1/256, after a signed 4-bit code.
let private adaptation (code: int64) : int64 =
    if code = -8L then 768L
    else
        let size = if code < 0L then 0L - code else code
        if size <= 3L then 230L
        elif size = 4L then 307L
        elif size = 5L then 409L
        elif size = 6L then 512L
        else 614L

/// Decode one channel of a block. The header holds, each for all channels in turn, the predictor
/// (1 byte), delta, sample1 and sample2 (2 bytes each). The codes that follow are interleaved by
/// channel, high nibble first. `count` is the number of codes for this channel.
let private decodeChannel (block: int64) (target: int64) (channels: int64) (channel: int64) (count: int64) : unit =
    let predictor = read8 (block + channel)
    let first = firstCoefficient predictor
    let second = secondCoefficient predictor
    let fields = block + channels + channel * 2L
    let codes = block + channels * 7L
    let align = channels * 2L
    let mutable delta = read16 fields
    let mutable sample1 = read16 (fields + align)
    let mutable sample2 = read16 (fields + align * 2L)
    let mutable into = target + channel * 2L
    write16 into sample2 // The older sample plays first.
    write16 (into + align) sample1
    into <- into + align * 2L
    let mutable nibble = channel
    let mutable i = 0L
    while i < count do
        let pair = read8 (codes + (nibble >>> 1))
        let bits = if (nibble &&& 1L) = 0L then pair >>> 4 else pair &&& 15L
        let code = (bits ^^^ 8L) - 8L
        let value = (sample1 * first + sample2 * second) / 256L + code * delta // Truncates toward zero.
        let clipped = saturate value
        write16 into clipped
        sample2 <- sample1
        sample1 <- clipped
        let next = delta * adaptation code / 256L
        delta <- (if next < MinDelta then MinDelta elif next > MaxDelta then MaxDelta else next)
        into <- into + align
        nibble <- nibble + channels
        i <- i + 1L

[<UnmanagedCallersOnly(EntryPoint = "RbtAcmAdpcm")>]
let adpcm (source: int64) (target: int64) (blocks: int64) (channels: int64) (blockBytes: int64) : unit =
    let codeBytes = blockBytes - channels * 7L
    let count = if channels = 1L then codeBytes * 2L else codeBytes
    // Two samples come from the header.
    let targetBytes = (count + 2L) * channels * 2L
    let mutable from = source
    let mutable into = target
    let mutable i = 0L
    while i < blocks do
        decodeChannel from into channels 0L count
        if channels = 2L then decodeChannel from into channels 1L count
        from <- from + blockBytes
        into <- into + targetBytes
        i <- i + 1L
