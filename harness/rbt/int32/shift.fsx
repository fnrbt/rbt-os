// Shifts: int32 counts are masked with 31; >>> is arithmetic on int and logical on uint32.
open Output

let run ptr =
    let mutable one = 1
    let mutable m = -16
    let mutable u = 0x80000000u
    let counts = [| 0; 1; 31; 32; 33; 63; 64 |]
    for i in 0 .. counts.Length - 1 do
        let c = counts.[i]
        store ptr (6 * i) (int64 (one <<< c))
        store ptr (6 * i + 1) (int64 (m <<< c))
        store ptr (6 * i + 2) (int64 (m >>> c))
        store ptr (6 * i + 3) (int64 (0x40000000 >>> c))
        store ptr (6 * i + 4) (int64 (u >>> c))
        store ptr (6 * i + 5) (int64 (u <<< c))
    let mutable s16 = 0x4000s
    store ptr 42 (int64 (s16 <<< 1))
    store ptr 43 (int64 (s16 <<< 2))
    let mutable b = 0x81uy
    store ptr 44 (int64 (b <<< 1))
    store ptr 45 (int64 (b >>> 1))
    let mutable sb = -128y
    store ptr 46 (int64 (sb >>> 1))
    store ptr 47 (int64 (sb <<< 1))
    let mutable l = 1L
    store ptr 48 (l <<< 32)
    store ptr 49 (l <<< 63)
    ptr + 50L * 8L
