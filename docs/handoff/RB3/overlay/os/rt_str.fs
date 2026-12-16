[<AutoOpen>]
module RtStr

// ============================================================================
// rt_str.fs (layer v1, part of the runtime layer; tracks RB7/RB8 + RB5): the
// ONLY place that knows how a string is stored. OS code reads string text
// through these functions and never through an object header or objAddr.
//   fsc: a string is a heap object, header (byte length in bits 16..31) then
//        UTF-8 bytes at +16.
//   rbt (#if RBT): a UTF-16 object read through the runtime's string API
//        (rbt_prelude.fs rbt-only stubs, set RB7.5).
// Both give the same answer: the text as UTF-8 bytes (a lone surrogate reads
// as U+FFFD under rbt; fsc strings are already UTF-8).
// ============================================================================

#if RBT
/// The length of s in UTF-8 bytes.
let strByteLen (s: string) : int<bytes> = int (strUtf8Length s) * 1<bytes>

/// Byte i of s's UTF-8 encoding (0 when i is out of range). Walks the code
/// points up to byte i: no buffer, no allocation, exact for any text (the same
/// bytes as the fsc branch). O(i) per call, so a loop over every byte is
/// quadratic: fine for short names and messages; use strCopyBytes for long text.
/// Reads code units with strCharUnchecked (every index is < s.Length), so it neither throws nor
/// allocates: base.fs putS on the [<NoAlloc>] console path uses it.
let strByteAt (s: string) (i: int) : int =
    let n = s.Length
    let mutable pos = 0
    let mutable k = 0
    let mutable res = 0
    let mutable found = false
    while not found && k < n && i >= 0 do
        let mutable c = strCharUnchecked s k
        let mutable units = 1
        if c >= 0xD800 && c < 0xDC00 && k + 1 < n && strCharUnchecked s (k + 1) >= 0xDC00 && strCharUnchecked s (k + 1) < 0xE000 then
            c <- 0x10000 + ((c - 0xD800) <<< 10) + (strCharUnchecked s (k + 1) - 0xDC00)
            units <- 2
        elif c >= 0xD800 && c < 0xE000 then
            c <- 0xFFFD
        let len = if c < 0x80 then 1 elif c < 0x800 then 2 elif c < 0x10000 then 3 else 4
        if i < pos + len then
            let j = i - pos
            res <-
                if len = 1 then c
                elif j = 0 then
                    if len = 2 then 0xC0 ||| (c >>> 6)
                    elif len = 3 then 0xE0 ||| (c >>> 12)
                    else 0xF0 ||| (c >>> 18)
                else 0x80 ||| ((c >>> (6 * (len - 1 - j))) &&& 0x3F)
            found <- true
        pos <- pos + len
        k <- k + units
    res

/// Copies at most max bytes of s's UTF-8 text (whole code points) to dst;
/// returns the bytes written. Does not allocate.
let strCopyBytes (s: string) (dst: KPtr) (max: int<bytes>) : int<bytes> =
    int (strUtf8Encode s (kRaw dst) (int64 (int max))) * 1<bytes>

/// A new string (in the current heap) from n UTF-8 bytes at src; invalid bytes
/// become U+FFFD. rbt only: fsc has no way to build a string from raw bytes, so
/// under fsc a use of this is a compile error.
let strFromBytes (src: KPtr) (n: int<bytes>) : string = strFromUtf8 (kRaw src) (int64 (int n))
#else
let strByteLen (s: string) : int<bytes> = int ((kRd64 (kptrOfObj s) 0<bytes> >>> 16) &&& 0xFFFFL) * 1<bytes>

let strByteAt (s: string) (i: int) : int =
    if i < 0 || i >= int (strByteLen s) then 0 else kRd8 (kptrOfObj s) ((16 + i) * 1<bytes>)

let strCopyBytes (s: string) (dst: KPtr) (max: int<bytes>) : int<bytes> =
    let k = kptrOfObj s
    let len = int (strByteLen s)
    let mutable m = if int max < len then int max else len
    // Whole code points only, as under rbt: never end inside a UTF-8 sequence.
    while m > 0 && m < len && (kRd8 k ((16 + m) * 1<bytes>) &&& 0xC0) = 0x80 do
        m <- m - 1
    let mutable i = 0
    while i < m do
        kWr8 dst (i * 1<bytes>) (kRd8 k ((16 + i) * 1<bytes>))
        i <- i + 1
    m * 1<bytes>
#endif
