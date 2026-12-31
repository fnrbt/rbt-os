/// Bitmap ranges shared by the page allocators of every architecture. Needs only units.fs and
/// addr.fs, and stays within the no-runtime subset: scalar locals and direct calls, no heap,
/// closures, tuples or module state. A map is an array of 64-bit words, lowest bit first. The
/// caller decides what a set bit means, serializes access and keeps indices nonnegative and
/// inside the map.
module PageScalar

/// Byte offset of the word that holds bit `idx`.
let bitmapWord (idx: int) : int<bytes> = (idx >>> 6) * 8<bytes>

/// Mask of the low `n` bits, 1 to 64.
let lowBits (n: int) : int64 = if n = 64 then -1L else (1L <<< n) - 1L

/// Set every bit in [start, finish) to `value`.
let bitmapWriteRange (map: KPtr) (start: int) (finish: int) (value: bool) : unit =
    let mutable i = start
    while i < finish do
        let shift = i &&& 63
        let room = 64 - shift
        let left = finish - i
        let n = if left < room then left else room
        let off = bitmapWord i
        if n = 64 then kWr64 map off (if value then -1L else 0L)
        else
            let mask = lowBits n <<< shift
            let old = kRd64 map off
            kWr64 map off (if value then old ||| mask else old &&& ~~~mask)
        i <- i + n

/// Find the first bit with the requested value, or finish; skip full words.
let bitmapFind (map: KPtr) (start: int) (finish: int) (value: bool) : int =
    let mutable i = start
    let mutable found = false
    while i < finish && not found do
        let off = bitmapWord i
        let word = kRd64 map off
        let bits = (if value then word else ~~~word) &&& (-1L <<< (i &&& 63))
        if bits = 0L then
            i <- (i ||| 63) + 1
        else
            i <- i &&& ~~~63
            let mutable b = bits
            // Binary search for the least significant matching bit.
            if b &&& 0xFFFFFFFFL = 0L then i <- i + 32; b <- b >>> 32
            if b &&& 0xFFFFL = 0L then i <- i + 16; b <- b >>> 16
            if b &&& 0xFFL = 0L then i <- i + 8; b <- b >>> 8
            if b &&& 0xFL = 0L then i <- i + 4; b <- b >>> 4
            if b &&& 3L = 0L then i <- i + 2; b <- b >>> 2
            if b &&& 1L = 0L then i <- i + 1
            found <- true
    if i < finish then i else finish
