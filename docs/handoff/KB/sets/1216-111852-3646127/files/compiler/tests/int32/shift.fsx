// shifts: counts masked & 31, >>> arithmetic on int, logical on uint32
let mutable one = 1
let mutable m = -16
let mutable u = 0x80000000u
for c in [0; 1; 31; 32; 33; 63; 64] do
    let mutable cc = c
    printfn "shl %d: %d %d" c (one <<< cc) (m <<< cc)
    printfn "sar %d: %d %d" c (m >>> cc) (0x40000000 >>> cc)
    printfn "shru %d: %d %d" c (u >>> cc) (u <<< cc)
let mutable s16 = 0x4000s
printfn "shl16 %d %d" (s16 <<< 1) (s16 <<< 2)
let mutable b = 0x81uy
printfn "shl8 %d %d" (b <<< 1) (b >>> 1)
let mutable sb = -128y
printfn "sar8 %d %d" (sb >>> 1) (sb <<< 1)
let mutable l = 1L
printfn "shl64 %d %d" (l <<< 32) (l <<< 63)
