// Division and remainder signs; MIN / -1 and MIN % -1 both throw.
open Output

let quotient (a: int) (b: int) =
    try int64 (a / b) with _ -> 0x100000000L

let remainder (a: int) (b: int) =
    try int64 (a % b) with _ -> 0x100000000L

let run ptr =
    store ptr 0 (quotient 7 2)
    store ptr 1 (quotient -7 2)
    store ptr 2 (quotient 7 -2)
    store ptr 3 (quotient -7 -2)
    store ptr 4 (remainder 7 2)
    store ptr 5 (remainder -7 2)
    store ptr 6 (remainder 7 -2)
    store ptr 7 (remainder -7 -2)
    let mutable ua = 0xFFFFFFFEu
    store ptr 8 (int64 (ua / 3u))
    store ptr 9 (int64 (ua % 7u))
    store ptr 10 (quotient -2147483648 2)
    store ptr 11 (remainder -2147483648 3)
    // The sentinel is outside the int32 result range, so a normal result cannot match it.
    store ptr 12 (quotient -2147483648 -1)
    store ptr 13 (remainder -2147483648 -1)
    ptr + 14L * 8L
