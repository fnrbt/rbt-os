module WebPlayback

// All synthesis, including packet boundaries, is indexed on the same 48 kHz
// sample clock. Do not accumulate durations rounded to microseconds.
let frames us = (us * 48L + 500L) / 1000L
let micros samples = samples * 1000L / 48L

// Containers with a millisecond timebase can alternate 21 and 22 ms for
// contiguous 1024-frame AAC packets. Preserve continuity within one tick,
// but leave a real gap silent and trim overlapping packets to the playhead.
let packetStart written ptsUs =
    let sample = frames ptsUs
    if abs (sample - written) <= 48L then written else sample

let private signed word = ((word &&& 65535) ^^^ 32768) - 32768
let sampleLeft pair = signed pair
let sampleRight pair = signed (pair >>> 16)
let private clip v = min 32767 (max -32768 v)
let stereo left right = (clip left &&& 65535) ||| (clip right <<< 16)

// Preserve the intrinsic size in the VM even when the host needs a smaller
// raster. A power-of-two reduction has a cheap, bounded sampling stride.
let scale width height budget =
    let mutable factor = 1
    let mutable w = width
    let mutable h = height
    while w > budget / h do
        factor <- factor * 2
        w <- (w + 1) / 2
        h <- (h + 1) / 2
    struct (w, h, factor)

// Decoder BGRA is straight; the premultiplied renderer must never expose
// the RGB bytes under a transparent source pixel.
let premultiply (pixel: uint32) =
    let a = pixel >>> 24
    if a = 255u then pixel
    elif a = 0u then 0u
    else
        let b = (pixel &&& 255u) * a + 127u
        let g = ((pixel >>> 8) &&& 255u) * a + 127u
        let r = ((pixel >>> 16) &&& 255u) * a + 127u
        (a <<< 24) ||| ((r / 255u) <<< 16) ||| ((g / 255u) <<< 8) ||| (b / 255u)
