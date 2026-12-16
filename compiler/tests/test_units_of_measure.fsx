// Units of measure are erased: +, -, *, /, %, unary -, comparisons, min/max,
// mixed-measure products and quotients, LanguagePrimitives.*WithMeasure and
// measured values in records, arrays, mutables and parameters are ordinary
// int/int64 arithmetic (used to abort fsc: `3L<kva> + 8L<kva>`).
[<Measure>] type kva
[<Measure>] type pid
[<Measure>] type bytes
[<Measure>] type sec
type KPtr = int64<kva>
type R = { P: KPtr; N: int<bytes> }
let mutable fails = 0
let check (name: string) (got: int64) (want: int64) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" name got want
        fails <- fails + 1
let a : KPtr = 3L<kva>
let b = a + 8L<kva>
let c = b - 1L<kva>
check "add64" (int64 b) 11L
check "sub64" (int64 c) 10L
check "neg64" (int64 (-a)) -3L
let n = 5<bytes>
let m = n * 3
let q = m / 5<bytes>                       // dimensionless
let rate = 100<bytes> / 4<sec>             // int<bytes/sec>
let area = n * n                           // int<bytes^2>
let back = rate * 2<sec>                   // int<bytes>
check "mul" (int64 (int m)) 15L
check "div-same" (int64 q) 3L
check "div-mixed" (int64 (int rate)) 25L
check "mul-mixed" (int64 (int area)) 25L
check "mul-back" (int64 (int back)) 50L
check "mod" (int64 (int (m % 4<bytes>))) 3L
let big = 0x1_0000_0000L<kva> * 3L
check "mul64" (int64 big) 0x3_0000_0000L
check "div64" (int64 (big / 2L)) 0x1_8000_0000L
check "ratio64" (big / 0x1_0000_0000L<kva>) 3L
let w = LanguagePrimitives.Int64WithMeasure<kva> 4096L
let p = LanguagePrimitives.Int32WithMeasure<pid> 7
check "Int64WithMeasure" (int64 (w + a)) 4099L
check "Int32WithMeasure" (int64 (int (p + 1<pid>))) 8L
check "cmp" (if b > a && a < b && b >= b && a <= a && a <> b && b = 11L<kva> && not (a = b) then 1L else 0L) 1L
check "minmax" (int64 (max a b) * 100L + int64 (min a b)) 1103L
check "compare" (int64 (compare a b)) -1L
let mutable g : KPtr = 0L<kva>
for i in 1 .. 4 do g <- g + 16L<kva>
check "mutable" (int64 g) 64L
let addK (k: KPtr) (off: int64<kva>) : KPtr = k + off
check "param" (int64 (addK 0x1000L<kva> 0x20L<kva>)) 0x1020L
let r = { P = a + 1L<kva>; N = 2<bytes> * 8 }
check "record" (int64 r.P + int64 (int r.N)) 20L
let arr = [| 1L<kva>; 2L<kva>; 40L<kva> |]
check "array" (int64 (arr.[0] + arr.[1] + arr.[2])) 43L
let mutable sum = 0L<kva>
for x in arr do sum <- sum + x
check "forin" (int64 sum) 43L
let half (x: int64<'u>) : int64<'u> = x / 2L
check "generic-measure" (int64 (half 10L<kva>)) 5L
check "shift" (int64 ((int64 b) <<< 4)) 176L
if fails = 0 then printfn "units of measure ok" else failwithf "%d unit-of-measure check(s) failed" fails
