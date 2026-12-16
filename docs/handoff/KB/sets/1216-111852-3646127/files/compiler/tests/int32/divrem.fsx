// division and remainder signs; MIN / -1 throws (rbt-known-diff)
let mutable a = 7
let mutable b = -7
let mutable two = 2
let mutable m2 = -2
printfn "div %d %d %d %d" (a / two) (b / two) (a / m2) (b / m2)
printfn "rem %d %d %d %d" (a % two) (b % two) (a % m2) (b % m2)
let mutable ua = 0xFFFFFFFEu
printfn "udiv %d %d" (ua / 3u) (ua % 7u)
let mutable mn = -2147483648
let mutable m1 = -1
printfn "mindiv2 %d %d" (mn / 2) (mn % 3)
let r = try string (mn / m1) with _ -> "throws"
printfn "min/-1 %s" r // rbt-known-diff
let r2 = try string (mn % m1) with _ -> "throws"
printfn "min%%-1 %s" r2 // rbt-known-diff
// x / 0 is not here: it is #DE (no handler under fsc), and try/with around
// it does not compile in fsc today
