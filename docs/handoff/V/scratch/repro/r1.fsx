let show (s: string) = printfn "%s" s
let pick (c: bool) = show (if c then "yes" else "no")
pick true
pick false
let n = 3
show (if n > 2 then "big" else "small")
