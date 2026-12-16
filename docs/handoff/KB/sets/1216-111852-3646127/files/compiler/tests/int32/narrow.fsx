// int16 / sbyte / byte / uint16 arithmetic wraps at its own width
let mutable s = 32767s
let mutable sm = -32768s
let mutable y = -128y
let mutable b = 255uy
let mutable w = 65535us
printfn "s16 %d %d %d" (s + 1s) (sm - 1s) (s * s)
printfn "s8 %d %d %d" (y - 1y) (y * y) (-y)
printfn "u8 %d %d %d" (b + 1uy) (b * b) (0uy - 1uy)
printfn "u16 %d %d" (w + 1us) (w * w)
printfn "div16 %d %d" (sm / 3s) (sm % 7s)
