module FSharpDinahLib

// Exported F# library functions compiled with `rbtc --dynamic-rbo --export ...`
// and called directly from Dinah code on the SAME moving-GC heap (zero-copy).
//
// Calling convention matches Dinah's method call ABI:
//   (_recv: int64) (_env: int64) <args...> -> result

let fib (_recv: int64) (_env: int64) (nSmi: int64) : int64 =
    let n = int (nSmi >>> 3)
    let mutable a = 0L
    let mutable b = 1L
    let mutable i = 0
    while i < n do
        let next = a + b
        a <- b
        b <- next
        i <- i + 1
    (a <<< 3) ||| 1L

let byteChecksum (_recv: int64) (_env: int64) (buf: byte[]) : int64 =
    let n = buf.Length
    let mutable sum = 0L
    let mutable i = 0
    while i < n do
        sum <- sum + int64 (i + 1) * int64 (int buf.[i])
        i <- i + 1
    (sum <<< 3) ||| 1L

let reverseUpper (_recv: int64) (_env: int64) (s: string) : string =
    // Trigger allocation-based moving GC(s) mid-call while both Dinah and F#
    // frames hold live references on the same stack.
    let mutable acc = 0
    let mutable k = 0
    while k < 64 do
        let tmp = Array.zeroCreate<byte> 4096
        tmp.[0] <- byte k
        acc <- acc + int tmp.[0]
        k <- k + 1
    let n = s.Length
    let mutable out = ""
    let mutable i = n - 1
    while i >= 0 do
        let c = int s.[i]
        let up = if c >= 97 && c <= 122 then c - 32 else c
        out <- out + string (char up)
        i <- i - 1
    if acc < 0 then "" else out

let concatRepeat (_recv: int64) (_env: int64) (s: string) (countSmi: int64) : string =
    let n = int (countSmi >>> 3)
    let mutable out = ""
    let mutable i = 0
    while i < n do
        out <- out + s
        i <- i + 1
    out

let main () : int64 =
    let mutable keep = 0L
    if keep <> 0L then
        let b = [| 1uy; 2uy |]
        let s = reverseUpper 0L 0L "ab"
        let s2 = concatRepeat 0L 0L s ((2L <<< 3) ||| 1L)
        keep <- fib 0L 0L ((5L <<< 3) ||| 1L) + byteChecksum 0L 0L b + int64 s2.Length
    keep
