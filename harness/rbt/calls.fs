module Calls

let tileWidth = 512

let seven a b c d e f g = sprintf "%d:%d" (a + b + c + d + e + f + g) (a * g)
let invoke (fn: int -> int -> int -> int -> int -> int -> string) = fn 1 2 3 4 5 6

let main (seed: int) =
    let mutable count = seed
    let six a b c d e f =
        count <- count + 1
        sprintf "%d:%d" (a + b + c + d + e + f + count) (a + f)
    let mutable acc = 0
    let mutable x = 0
    while x < 4096 do
        let t = (x / tileWidth) * 4096 + x % tileWidth
        acc <- if x % 3 = 0 then acc + t else acc - t / 7
        x <- x + 4
    if seven 1 2 3 4 5 6 7 <> "28:7" then 1
    elif invoke six <> "22:7" || count <> 1 then 2
    elif acc <> 3568589 || -17 / 4 <> -4 || -17 % 4 <> -1 then 3
    else 0
