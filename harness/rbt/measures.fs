[<Measure>] type kva
[<Measure>] type bytes
[<Measure>] type sec
[<Measure>] type pid
type KPtr = int64<kva>
type R = { P: KPtr; N: int<bytes> }
let main (_: int) =
    let a = 3L<kva>
    let b = a + 8L<kva>
    let n = 5<bytes>
    let rate = 100<bytes> / 4<sec>
    let big = 0x100000000L<kva> * 3L
    let mutable sum = 0L<kva>
    for x in [| 1L<kva>; 2L<kva>; 40L<kva> |] do sum <- sum + x
    let w = 4096L * 1L<kva>
    let p = 7 * 1<pid>
    let r = { P = a + 1L<kva>; N = 2<bytes> * 8 }
    let mutable g = 0L<kva>
    for _ in 1 .. 4 do g <- g + 16L<kva>
    let addK (k: KPtr) (off: KPtr) = k + off
    let ok = int64 b = 11L && int64 (b - 1L<kva>) = 10L && int64 (-a) = -3L &&
             int (n * 3) = 15 && n * 3 / n = 3 && int rate = 25 &&
             int (n * n) = 25 && int (rate * 2<sec>) = 50 &&
             int (n * 3 % 4<bytes>) = 3 && int64 big = 0x300000000L &&
             int64 (big / 2L) = 0x180000000L && big / 0x100000000L<kva> = 3L &&
             sum = 43L<kva> && w + a = 4099L<kva> && p + 1<pid> = 8<pid> &&
             b > a && a < b && b >= b && a <= a && a <> b && b = 11L<kva> &&
             max a b = b && min a b = a && compare a b = -1 &&
             g = 64L<kva> && addK 0x1000L<kva> 0x20L<kva> = 0x1020L<kva> &&
             int64 r.P + int64 (int r.N) = 20L &&
             (int64 b <<< 4) = 176L
    if ok then 0 else 1
