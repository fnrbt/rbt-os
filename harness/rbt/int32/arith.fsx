// Int32 wraparound: signed arithmetic, unsigned arithmetic and comparisons.
open Output

let run ptr =
    let mutable mx = 2147483647
    let mutable mn = -2147483648
    let mutable one = 1
    let mutable m1 = -1
    let mutable big = 65536
    let mutable k = 123456789
    store ptr 0 (int64 (mx + one))
    store ptr 1 (int64 (mn - one))
    store ptr 2 (int64 (big * big))
    store ptr 3 (int64 (k * 31))
    store ptr 4 (int64 (mx * mx))
    store ptr 5 (int64 (-mn))
    store ptr 6 (int64 (-mx))
    store ptr 7 (int64 (mn * m1))
    let mutable acc = 0
    for i in 1 .. 100 do acc <- acc * 31 + i
    store ptr 8 (int64 acc)
    let mutable h = 0x811C9DC5u
    for i in 0 .. 9 do h <- (h ^^^ uint32 i) * 16777619u
    store ptr 9 (int64 h)
    store ptr 10 (int64 (int h))
    let mutable u = 0u
    store ptr 11 (int64 (u - 1u))
    store ptr 12 (int64 (0xFFFFFFFFu + 1u))
    store ptr 13 (int64 (int 0xFFFFFFFF))
    store ptr 14 (int64 (int 0x80000000))
    store ptr 15 (int64 (int 0x7FFFFFFF))
    store ptr 16 (int64 (mn &&& 0x7FFFFFFF))
    store ptr 17 (int64 (~~~mx))
    store ptr 18 (int64 (mx ^^^ m1))
    store ptr 19 (int64 (min mn mx))
    store ptr 20 (int64 (max mn mx))
    store ptr 21 (if mn < mx then 1L else 0L)
    store ptr 22 (if mx + one < 0 then 1L else 0L)
    store ptr 23 (int64 (compare (mx + one) 0))
    ptr + 24L * 8L
