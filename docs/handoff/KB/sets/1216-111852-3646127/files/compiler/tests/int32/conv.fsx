// conversions between integer widths (and floats)
let mutable big = 0x123456789ABCDEF0L
let mutable neg = -1L
let mutable x = -5
let mutable u = 0xFFFFFFFBu
printfn "int %d %d %d" (int big) (int neg) (int 0x80000000L)
printfn "uint32 %d %d" (uint32 big) (uint32 x)
printfn "int16 %d %d" (int16 big) (int16 x)
printfn "uint16 %d %d" (uint16 big) (uint16 x)
printfn "sbyte %d %d" (sbyte big) (sbyte 200)
printfn "byte %d %d" (byte big) (byte x)
printfn "int64 %d %d" (int64 x) (int64 u)
printfn "int_of_u %d" (int u)
printfn "u_of_int %d" (uint32 x)
printfn "uint64 %d" (uint64 u)
printfn "i64 of byte %d" (int64 (byte x))
let mutable f = 3.9
let mutable g = -3.9
printfn "float %d %d" (int f) (int g)
printfn "tofloat %d %d" (int64 (float x * 2.0)) (int64 (float u * 2.0))
let mutable c = 'é'
printfn "char %d %d" (int c) (int (c + char 1))
printfn "char2 %d" (int (char (int 'A' + 2)))
printfn "charwrap %d" (int (char 65535 + char 1))
