[<AutoOpen>]
module Mem

// ============================================================================
// OS layer v1 (track RB5 for RC): bulk memory operations, byte order and checksums.
// Interface: docs/handoff/RC/layer/v1/mem.fsi. Drivers never write their own
// byte loops; the hot loops are here, marked `// RC-HOT`: each takes the raw
// int64 address once per call and loops on int64 indices.
// 32-bit results are in canonical form (sx32: low 32 bits, sign-extended).
//
// Lengths (RC.30, main 2026-12-16): int<bytes>, like addr.fs kCopy/kZero. Kernel buffers over 2 GB use
// the L forms, kCopyL/kZeroL (int64<bytes>), as kAddL does for offsets.
// Overlays: overlay/overlayStride here.
// Not here yet: kStaticBlock (RB2).
// ============================================================================

open Raw

// ---- copy / zero / fill ----

/// Forward copy of n bytes: 8-byte words (Raw.copyWords), then the byte tail. Safe when dst <= src.
let private memCopyFwd (dst: KPtr) (src: KPtr) (n: int64) =   // RC-HOT
    let d = int64 dst
    let s = int64 src
    // Raw.copyWords takes an int. Keep both its word count and its byte span
    // representable on int32, even when the entire range is larger.
    let mutable i = 0L
    while n - i >= 1073741824L do
        copyWords (d + i) (s + i) 134217728
        i <- i + 1073741824L
    let words = (n - i) >>> 3
    if words > 0L then
        copyWords (d + i) (s + i) (int words)
        i <- i + (words <<< 3)
    while i < n do
        wr8 (d + i) (rd8 (s + i))
        i <- i + 1L

/// Backward copy of n bytes: the byte tail first, then 8-byte words from the end. Safe when dst > src.
let private memCopyBack (dst: KPtr) (src: KPtr) (n: int64) =   // RC-HOT
    let d = int64 dst
    let s = int64 src
    let words = n >>> 3
    let mutable i = n
    while i > (words <<< 3) do
        i <- i - 1L
        wr8 (d + i) (rd8 (s + i))
    while i > 0L do
        i <- i - 8L
        wr64 (d + i) (rd64 (s + i))

/// Copy len bytes from src to dst. Overlapping ranges are copied as if through a temporary (memmove).
let kCopyL (dst: KPtr) (src: KPtr) (len: int64<bytes>) =
    let d = int64 dst
    let s = int64 src
    let n = int64 len
    if n > 0L && d <> s then
        if d > s && d - s < n then memCopyBack dst src n else memCopyFwd dst src n

/// Zero len bytes at k (8-byte words, byte tail).
let kZeroL (k: KPtr) (len: int64<bytes>) =   // RC-HOT
    let a = int64 k
    let n = int64 len
    let n8 = (n >>> 3) <<< 3
    let mutable i = 0L
    while i < n8 do
        wr64 (a + i) 0L
        i <- i + 8L
    while i < n do
        wr8 (a + i) 0
        i <- i + 1L

/// Store the 32-bit value count times from k (count 32-bit words).
let kFill32 (k: KPtr) (count: int) (value: int) =   // RC-HOT
    let a = int64 k
    let n = int64 count * 4L
    let mutable i = 0L
    while i < n do
        wr32 (a + i) value
        i <- i + 4L

/// One row of kCopyRows: rowBytes (a multiple of 4) as 8-byte words and a 4-byte tail.
let private memCopyRow (dst: KPtr) (src: KPtr) (rowBytes: int64) =   // RC-HOT
    let d = int64 dst
    let s = int64 src
    let n8 = (rowBytes >>> 3) <<< 3
    let mutable i = 0L
    while i < n8 do
        wr64 (d + i) (rd64 (s + i))
        i <- i + 8L
    if i < rowBytes then wr32 (d + i) (rd32 (s + i))

/// Strided 2-D copy: rows of rowBytes (any multiple of 4, 4-byte alignment) from src (srcStride apart) to dst
/// (dstStride apart). Either stride may be the larger one (tiled <-> linear both ways). Rows must not overlap.
let kCopyRows (dst: KPtr) (dstStride: int<bytes>) (src: KPtr) (srcStride: int<bytes>) (rowBytes: int<bytes>) (rows: int) =   // RC-HOT
    let rb = int64 (int rowBytes)
    let mutable d = dst
    let mutable s = src
    let mutable r = 0
    while r < rows do
        memCopyRow d s rb
        d <- kAdd d dstStride
        s <- kAdd s srcStride
        r <- r + 1

// ---- cache flush ----

/// CPUID.(EAX=7,ECX=0):EBX bit 23 (CLFLUSHOPT). STUB until hw.fs lands (cpuFeature): false, so every CPU
/// takes the clflush path, which is correct everywhere (just slower on CPUs that have clflushopt).
let memHasClflushopt () : bool = false

let private memFlushLines (start: KPtr) (finish: KPtr) =   // RC-HOT
    let mutable p = int64 start
    let e = int64 finish
    while p < e do
        clflush p
        p <- p + 64L

let private memFlushLinesOpt (start: KPtr) (finish: KPtr) =   // RC-HOT
    let mutable p = int64 start
    let e = int64 finish
    while p < e do
        clflushopt p
        p <- p + 64L

/// Write back and invalidate every 64-byte cache line of [k, k + len). No fence: flush all spans, then call
/// kFlushFence once.
let kFlushRange (k: KPtr) (len: int<bytes>) =
    let a = int64 k
    let finish = kAdd k len
    let first = kptrOf ((a >>> 6) <<< 6)
    if memHasClflushopt () then memFlushLinesOpt first finish else memFlushLines first finish

/// Orders the preceding kFlushRange flushes (clflushopt needs a fence; mfence also covers clflush).
let kFlushFence () = mfence ()

// ---- sums and compares ----

/// Sum (wrapping) of the 64-bit words of [k, k + len); a partial last word is ignored.
let kSum64 (k: KPtr) (len: int<bytes>) : int64 =   // RC-HOT
    let a = int64 k
    let n8 = (int64 (int len) >>> 3) <<< 3
    let mutable sum = 0L
    let mutable i = 0L
    while i < n8 do
        sum <- sum + rd64 (a + i)
        i <- i + 8L
    sum

/// True when the len bytes at x and y are equal.
let kEq (x: KPtr) (y: KPtr) (len: int<bytes>) : bool =   // RC-HOT
    let a = int64 x
    let b = int64 y
    let n = int64 (int len)
    let n8 = (n >>> 3) <<< 3
    let mutable same = true
    let mutable i = 0L
    while same && i < n8 do
        if rd64 (a + i) <> rd64 (b + i) then same <- false
        i <- i + 8L
    while same && i < n do
        if rd8 (a + i) <> rd8 (b + i) then same <- false
        i <- i + 1L
    same

// ---- byte order (big-endian fields at k + off; little-endian = kRd16/kRd32/kRd64) ----

let private memBe32At (ptr: KPtr) : int64 =
    let p = int64 ptr
    (int64 (rd8 p) <<< 24) ||| (int64 (rd8 (p + 1L)) <<< 16) ||| (int64 (rd8 (p + 2L)) <<< 8) ||| int64 (rd8 (p + 3L))

let private memSetBe32At (ptr: KPtr) (v: int64) =
    let p = int64 ptr
    wr8 p (int ((v >>> 24) &&& 255L))
    wr8 (p + 1L) (int ((v >>> 16) &&& 255L))
    wr8 (p + 2L) (int ((v >>> 8) &&& 255L))
    wr8 (p + 3L) (int (v &&& 255L))

/// The big-endian 16-bit field at k + off (0..65535).
let be16 (k: KPtr) (off: int<bytes>) : int =
    let p = int64 k + int64 (int off)
    (rd8 p <<< 8) ||| rd8 (p + 1L)

/// The big-endian 32-bit field at k + off, in canonical form (sx32).
let be32 (k: KPtr) (off: int<bytes>) : int = sx32 (memBe32At (kAdd k off))

/// The big-endian 64-bit field at k + off.
let be64 (k: KPtr) (off: int<bytes>) : int64 =
    let p = kAdd k off
    (memBe32At p <<< 32) ||| memBe32At (kAdd p 4<bytes>)

let setBe16 (k: KPtr) (off: int<bytes>) (v: int) =
    let p = int64 k + int64 (int off)
    let w = int64 v
    wr8 p (int ((w >>> 8) &&& 255L))
    wr8 (p + 1L) (int (w &&& 255L))

/// Stores the low 32 bits of v big-endian at k + off.
let setBe32 (k: KPtr) (off: int<bytes>) (v: int) = memSetBe32At (kAdd k off) (u32ToI64 v)

let setBe64 (k: KPtr) (off: int<bytes>) (v: int64) =
    let p = kAdd k off
    memSetBe32At p ((v >>> 32) &&& 4294967295L)
    memSetBe32At (kAdd p 4<bytes>) (v &&& 4294967295L)

// ---- checksums ----

/// Internet checksum (RFC 1071): the one's-complement sum of the big-endian 16-bit words of [k, k + len)
/// (an odd last byte is the high byte of a word padded with zero), added to init (a previous sum or a
/// pseudo-header sum) and folded to 16 bits. Not complemented: the header field is ~sum &&& 0xFFFF.
let inetSum (k: KPtr) (len: int<bytes>) (init: int) : int =   // RC-HOT
    let a = int64 k
    let n = int64 (int len)
    let n2 = (n >>> 1) <<< 1
    let mutable sum = u32ToI64 init
    let mutable i = 0L
    while i < n2 do
        sum <- sum + ((int64 (rd8 (a + i)) <<< 8) ||| int64 (rd8 (a + i + 1L)))
        i <- i + 2L
    if n2 < n then sum <- sum + (int64 (rd8 (a + n2)) <<< 8)
    while (sum >>> 16) <> 0L do
        sum <- (sum &&& 65535L) + (sum >>> 16)
    int sum

/// Reflected CRC update over [a, a + n) with polynomial poly (reflected form), table-free: 8 branch-free
/// shift/xor steps per byte. crc is the 32-bit register as an int64 in 0..2^32-1.
let private memCrcUpdate (poly: int64) (crc: int64) (addr: KPtr) (n: int64) : int64 =   // RC-HOT
    let a = int64 addr
    let mutable c = crc
    let mutable i = 0L
    while i < n do
        c <- c ^^^ int64 (rd8 (a + i))
        let mutable b = 0
        while b < 8 do
            c <- (c >>> 1) ^^^ (poly &&& (0L - (c &&& 1L)))
            b <- b + 1
        i <- i + 1L
    c

/// IEEE 802.3 CRC-32 (reflected, polynomial 0xEDB88320) and Castagnoli CRC-32C (0x82F63B78).
let memCrc32Poly : int64 = 3988292384L
let memCrc32cPoly : int64 = 2197175160L

/// CRC32 incrementally: crc32Finish (crc32Update (crc32Update crc32Init k1 n1) k2 n2).
let crc32Init : int = ones32
let crc32Update (crc: int) (k: KPtr) (len: int<bytes>) : int =
    sx32 (memCrcUpdate memCrc32Poly (u32ToI64 crc) k (int64 (int len)))
let crc32Finish (crc: int) : int = sx32 (u32ToI64 crc ^^^ 4294967295L)
/// CRC32 (IEEE) of [k, k + len): check value of "123456789" is 0xCBF43926.
let crc32 (k: KPtr) (len: int<bytes>) : int = crc32Finish (crc32Update crc32Init k len)

/// CRC32C incrementally, with the same init (crc32Init) and finish (crc32Finish) as crc32.
let crc32cUpdate (crc: int) (k: KPtr) (len: int<bytes>) : int =
    sx32 (memCrcUpdate memCrc32cPoly (u32ToI64 crc) k (int64 (int len)))
/// CRC32C (Castagnoli) of [k, k + len): check value of "123456789" is 0xE3069283.
let crc32c (k: KPtr) (len: int<bytes>) : int = crc32Finish (crc32cUpdate crc32Init k len)

// ---- typed overlays (RC.30) ----

/// The [<Struct; RawOverlay>] record 'T viewed at k: field reads/writes go to memory (the record type IS
/// the layout). Replaces kStruct, which stays as an alias until its callers move.
let overlay<'T> (k: KPtr) : 'T = Raw.structAt<'T> (int64 k)
/// Element index of an array of 'T laid out with an explicit stride (on-disk/variable strides, GPT; or any
/// array until overlayAt exists).
let overlayStride<'T> (k: KPtr) (stride: int<bytes>) (index: int) : 'T =
    Raw.structAt<'T> (int64 k + int64 (int stride) * int64 index)
