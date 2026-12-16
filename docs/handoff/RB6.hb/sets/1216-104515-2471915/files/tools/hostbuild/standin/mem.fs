// STAND-IN for os/mem.fs, from layer/v1/mem.fsi (overlays come with the host overlay generator, step 2).
[<AutoOpen>]
module Mem
open Raw
let inline private a (k: KPtr) = int64 k
let kCopy (dst: KPtr) (src: KPtr) (len: int64<bytes>) =
    let n = int64 len
    if a dst <= a src || a dst >= a src + n then
        for i in 0L .. n - 1L do wr8 (a dst + i) (rd8 (a src + i))
    else
        for i in n - 1L .. -1L .. 0L do wr8 (a dst + i) (rd8 (a src + i))
let kZero (k: KPtr) (len: int64<bytes>) = for i in 0L .. int64 len - 1L do wr8 (a k + i) 0
let kFill32 (k: KPtr) (count: int) (value: int) = for i in 0 .. count - 1 do wr32 (a k + 4L * int64 i) value
let kCopyRows (dst: KPtr) (dstStride: int<bytes>) (src: KPtr) (srcStride: int<bytes>) (rowBytes: int<bytes>) (rows: int) =
    for r in 0 .. rows - 1 do
        let d = a dst + int64 r * int64 dstStride
        let s = a src + int64 r * int64 srcStride
        for i in 0L .. 4L .. int64 rowBytes - 1L do wr32 (d + i) (rd32 (s + i))
let kFlushRange (k: KPtr) (len: int64<bytes>) = for i in 0L .. 64L .. int64 len - 1L do clflush (a k + i)
let kFlushFence () = sfence ()
let kSum64 (k: KPtr) (len: int64<bytes>) : int64 =
    let mutable s = 0L
    for i in 0L .. 8L .. int64 len - 8L do s <- s + rd64 (a k + i)
    s
let kEq (x: KPtr) (y: KPtr) (len: int64<bytes>) =
    let mutable eq = true
    let mutable i = 0L
    while eq && i < int64 len do
        if rd8 (a x + i) <> rd8 (a y + i) then eq <- false
        i <- i + 1L
    eq
let be16 (k: KPtr) (off: int<bytes>) = let p = a k + int64 off in (rd8 p <<< 8) ||| rd8 (p + 1L)
let be32 (k: KPtr) (off: int<bytes>) =
    let p = a k + int64 off
    int (int32 ((rd8 p <<< 24) ||| (rd8 (p + 1L) <<< 16) ||| (rd8 (p + 2L) <<< 8) ||| rd8 (p + 3L)))
let be64 (k: KPtr) (off: int<bytes>) : int64 = (u32ToI64 (be32 k off) <<< 32) ||| u32ToI64 (be32 k (off + 4<bytes>))
let setBe16 (k: KPtr) (off: int<bytes>) (v: int) =
    let p = a k + int64 off
    wr8 p ((v >>> 8) &&& 0xFF); wr8 (p + 1L) (v &&& 0xFF)
let setBe32 (k: KPtr) (off: int<bytes>) (v: int) =
    let p = a k + int64 off
    for i in 0 .. 3 do wr8 (p + int64 i) ((v >>> (24 - 8 * i)) &&& 0xFF)
let setBe64 (k: KPtr) (off: int<bytes>) (v: int64) =
    setBe32 k off (int (int32 (v >>> 32))); setBe32 k (off + 4<bytes>) (int (int32 v))
let inetSum (k: KPtr) (len: int<bytes>) (init: int) : int =
    let mutable s = int64 init
    let n = int len
    let mutable i = 0
    while i + 1 < n do
        s <- s + int64 (be16 k (i * 1<bytes>))
        i <- i + 2
    if i < n then s <- s + int64 (kRd8 k (i * 1<bytes>) <<< 8)
    while s >>> 16 <> 0L do s <- (s &&& 0xFFFFL) + (s >>> 16)
    int s
let private table (poly: uint32) =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ in 0 .. 7 do c <- if c &&& 1u <> 0u then poly ^^^ (c >>> 1) else c >>> 1
        c)
let private t32 = table 0xEDB88320u
let private t32c = table 0x82F63B78u
let private update (t: uint32[]) (crc: int) (k: KPtr) (len: int64<bytes>) =
    let mutable c = uint32 crc
    for i in 0L .. int64 len - 1L do c <- t[int ((c ^^^ uint32 (rd8 (a k + i))) &&& 0xFFu)] ^^^ (c >>> 8)
    int c
let crc32Init : int = ones32
let crc32Update (crc: int) (k: KPtr) (len: int64<bytes>) = update t32 crc k len
let crc32Finish (crc: int) = crc ^^^ ones32
let crc32 (k: KPtr) (len: int64<bytes>) = crc32Finish (crc32Update crc32Init k len)
let crc32cUpdate (crc: int) (k: KPtr) (len: int64<bytes>) = update t32c crc k len
let crc32c (k: KPtr) (len: int64<bytes>) = (crc32cUpdate ones32 k len) ^^^ ones32
let private blocks = System.Collections.Generic.Dictionary<string, KPtr>()
let kStaticBlock (name: string) (size: int<bytes>) : KPtr =
    match blocks.TryGetValue name with
    | true, k -> k
    | _ ->
        let k = kvaOfPaddr (HostLayer.HostMem.allocPhys (int64 size) * 1L<paddr>)
        blocks[name] <- k
        k
let overlay<'T> (k: KPtr) : 'T = structAt<'T> (int64 k)
let overlaySize<'T> : int<bytes> = overlaySizeOf<'T> () * 1<bytes>
let overlayAt<'T> (k: KPtr) (index: int) : 'T = structAt<'T> (int64 k + int64 index * int64 (overlaySizeOf<'T> ()))
let overlayStride<'T> (k: KPtr) (stride: int<bytes>) (index: int) : 'T = structAt<'T> (int64 k + int64 index * int64 stride)
