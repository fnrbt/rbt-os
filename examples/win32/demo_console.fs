/// Console demo: FizzBuzz + a small multiplication table, printed to stdout.
[<AutoOpen>]
module DemoConsole

let putStr (s: string) = System.Console.Write(s)
let putLine (s: string) = System.Console.WriteLine(s)
let putc (c: int) = System.Console.Write(char c)
let putInt (n: int) = System.Console.Write(n)

let fizzbuzz (n: int) : unit =
    let mutable i = 1
    while i <= n do
        if i % 15 = 0 then putStr "FizzBuzz"
        elif i % 3 = 0 then putStr "Fizz"
        elif i % 5 = 0 then putStr "Buzz"
        else putInt i
        putc 10
        i <- i + 1

let table (n: int) : unit =
    let mutable r = 1
    while r <= n do
        let mutable c = 1
        while c <= n do
            let v = r * c
            if v < 10 then putc 32
            if v < 100 then putc 32
            putInt v
            putc 32
            c <- c + 1
        putc 10
        r <- r + 1

let run () =
    putLine "FizzBuzz 1..20:"
    fizzbuzz 20
    putc 10
    putLine "Multiplication table 1..9:"
    table 9
