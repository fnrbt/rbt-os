// Array index/length arithmetic with int.
open Output

let run ptr =
    // The standalone JIT lowers array literals without a runtime allocator.
    let arr = [| 0; 0; 0; 0; 0; 0; 0; 0; 0; 0 |]
    for i in 0 .. arr.Length - 1 do arr.[i] <- i * 0x10000000
    store ptr 0 (int64 arr.Length)
    for i in 0 .. arr.Length - 1 do store ptr (1 + i) (int64 arr.[i])
    let mutable s = 0
    for v in arr do s <- s + v
    store ptr 11 (int64 s)
    let idx = (0x7FFFFFFF + 6) &&& 7
    store ptr 12 (int64 idx)
    store ptr 13 (int64 arr.[idx])
    let mutable bb = 0xFFuy
    let mutable b8 = 0x80uy
    store ptr 14 (int64 (int bb - 256))
    store ptr 15 (int64 (int (sbyte b8)))
    store ptr 16 (int64 (0x7Fuy + bb))
    ptr + 17L * 8L
