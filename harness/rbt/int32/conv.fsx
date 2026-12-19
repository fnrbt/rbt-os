// Conversions between integer widths (and floats).
open Output

let run ptr =
    let mutable big = 0x123456789ABCDEF0L
    let mutable neg = -1L
    let mutable x = -5
    let mutable u = 0xFFFFFFFBu
    store ptr 0 (int64 (int big))
    store ptr 1 (int64 (int neg))
    store ptr 2 (int64 (int 0x80000000L))
    store ptr 3 (int64 (uint32 big))
    store ptr 4 (int64 (uint32 x))
    store ptr 5 (int64 (int16 big))
    store ptr 6 (int64 (int16 x))
    store ptr 7 (int64 (uint16 big))
    store ptr 8 (int64 (uint16 x))
    store ptr 9 (int64 (sbyte big))
    store ptr 10 (int64 (sbyte 200))
    store ptr 11 (int64 (byte big))
    store ptr 12 (int64 (byte x))
    store ptr 13 (int64 x)
    store ptr 14 (int64 u)
    store ptr 15 (int64 (int u))
    store ptr 16 (int64 (uint32 x))
    store ptr 17 (int64 (uint64 u))
    store ptr 18 (int64 (byte x))
    let mutable f = 3.9
    let mutable g = -3.9
    store ptr 19 (int64 (int f))
    store ptr 20 (int64 (int g))
    store ptr 21 (int64 (float x * 2.0))
    store ptr 22 (int64 (float u * 2.0))
    let mutable c = 'é'
    store ptr 23 (int64 (int c))
    store ptr 24 (int64 (int (c + char 1)))
    store ptr 25 (int64 (int (char (int 'A' + 2))))
    store ptr 26 (int64 (int (char 65535 + char 1)))
    ptr + 27L * 8L
