// fsc --int32 differential corpus: int32 wraparound (reference: dotnet fsi)
let mutable mx = 2147483647
let mutable mn = -2147483648
let mutable one = 1
let mutable m1 = -1
let mutable big = 65536
let mutable k = 123456789
printfn "add %d" (mx + one)
printfn "sub %d" (mn - one)
printfn "mul %d" (big * big)
printfn "mul2 %d" (k * 31)
printfn "mul3 %d" (mx * mx)
printfn "neg %d" (-mn)
printfn "neg2 %d" (-mx)
printfn "abs-ish %d" (mn * m1)
let mutable acc = 0
for i in 1 .. 100 do acc <- acc * 31 + i
printfn "hash %d" acc
let mutable h = 0x811C9DC5u
for i in 0 .. 9 do h <- (h ^^^ uint32 i) * 16777619u
printfn "fnv %d" h
printfn "fnvint %d" (int h)
let mutable u = 0u
printfn "uwrap %d" (u - 1u)
printfn "uwrap2 %d" (0xFFFFFFFFu + 1u)
printfn "hex %d %d %d" 0xFFFFFFFF 0x80000000 0x7FFFFFFF
printfn "and %d" (mn &&& 0x7FFFFFFF)
printfn "not %d" (~~~mx)
printfn "xor %d" (mx ^^^ m1)
printfn "minmax %d %d" (min mn mx) (max mn mx)
printfn "cmp %d %d %d" (if mn < mx then 1 else 0) (if mx + one < 0 then 1 else 0) (compare (mx + one) 0)
