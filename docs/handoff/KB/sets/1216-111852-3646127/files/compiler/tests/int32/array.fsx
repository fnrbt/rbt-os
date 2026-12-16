// array index/length arithmetic with int
let arr = Array.init 10 (fun i -> i * 0x10000000)
printfn "len %d" arr.Length
for i in 0 .. arr.Length - 1 do printfn "a%d %d" i arr.[i]
let mutable s = 0
for v in arr do s <- s + v
printfn "sum %d" s
let idx = (0x7FFFFFFF + 6) &&& 7
printfn "idx %d %d" idx arr.[idx]
let mutable bb = 0xFFuy
let mutable b8 = 0x80uy
printfn "bytes %d %d %d" (int bb - 256) (int (sbyte b8)) (0x7Fuy + bb)
