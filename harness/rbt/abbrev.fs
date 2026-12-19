type Foo = int64
type Small = byte
type Pair = int * int
type Real = float
type Name = string
type IntFn = int -> int
let main (_: int) =
    let mutable sum = 0
    for i in 0 .. 50 do sum <- sum + i * 2
    let foo (x: Foo) (y: Foo) = x * y + x / y - x % y
    let p: Pair = (3, 4)
    let b: Small = 255uy
    let mutable ops = 0
    for i in 1 .. 10 do ops <- ops + (i * i) / 2 - i % 3 + (i <<< 1) + (i &&& 1) - (-i)
    let mutable l : (int * int) list = []
    for i in 0 .. 50 do l <- (i, i * 2) :: l
    let churn = match l with | (a, b) :: _ -> a + b | [] -> -1
    let mutable acc: Foo = 0L
    let mutable i: Foo = 0L
    while i < 10L do
        acc <- acc + i * 3L
        i <- i + 1L
    let realOps (x: Real) (y: Real) = x * y + x / y - y
    let greet (n: Name) : Name = "hi " + n
    let twice (f: IntFn) x = f (f x)
    let composed : IntFn = (fun v -> v + 1) >> (fun v -> v * 10)
    if sum = 2550 && ops = 350 && churn = 150 &&
       foo 1000000L 7L = 7142856L && acc = 135L &&
       int (realOps 6.0 3.0 * 10.0) = 170 &&
       (greet "bob").Length = 6 && greet "x" = "hi x" &&
       fst p * snd p = 12 && int b = 255 &&
       twice (fun v -> v * 3) 2 = 18 && composed 4 = 50 then 0 else 1
