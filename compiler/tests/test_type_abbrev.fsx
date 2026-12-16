// FCS keeps type abbreviations in expression types: a `for i in a .. b` loop
// variable is typed with the `int` abbreviation, a user `type Foo = int64`
// stays Foo. Every type test in lowering must see through them (an unstripped
// `i * 2` used to lower to a call to a nonexistent op_Multiply and abort).
type Foo = int64
type Small = byte
type Half = int16
type Name = string
type Real = float
type Pair = int * int
type IntFn = int -> int

[<Struct>]
type AbbrevStruct = {
    mutable a: Small
    mutable b: Half
    mutable c: Foo
    mutable d: int
}

let mutable failures = 0
let check (label: string) (got: int) (want: int) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" label got want
        failures <- failures + 1

// int loop variable in arithmetic, both operand orders
let loopMul (k: int) =
    let mutable s = 0
    for i in 0 .. k do s <- s + i * 2
    s
let loopOps (k: int) =
    let mutable s = 0
    for i in 1 .. k do s <- s + (i * i) / 2 - i % 3 + (i <<< 1) + (i &&& 1) - (-i)
    s
check "loopMul" (loopMul 50) 2550
check "loopOps" (loopOps 10) (let mutable s = 0 in (for i in 1 .. 10 do s <- s + (i * i) / 2 - i % 3 + (i <<< 1) + (i &&& 1) + i); s)

// list of tuples built from a loop variable (C's repro)
let churn (k: int) =
    let mutable l : (int * int) list = []
    for i in 0 .. k do l <- (i, i * 2) :: l
    match l with
    | (a, b) :: _ -> a + b
    | [] -> -1
check "churn" (churn 50) 150

// user abbreviations of int64 / float / string
let fooMul (x: Foo) (y: Foo) : Foo = x * y + x / y - x % y
check "fooMul" (int (fooMul 1000000L 7L)) (int (1000000L * 7L + 1000000L / 7L - 1000000L % 7L))
let fooLoop (n: Foo) =
    let mutable acc : Foo = 0L
    let mutable i : Foo = 0L
    while i < n do
        acc <- acc + i * 3L
        i <- i + 1L
    acc
check "fooLoop" (int (fooLoop 10L)) 135
let realOps (x: Real) (y: Real) : Real = x * y + x / y - y
check "realOps" (int (realOps 6.0 3.0 * 10.0)) 170
let fl (k: int) =
    let mutable s = 0.0
    for i in 0 .. k do s <- s + float i * 0.5
    int s
check "floatLoop" (fl 10) 27
let greet (n: Name) : Name = "hi " + n
check "nameLen" (String.length (greet "bob")) 6
check "nameEq" (if greet "x" = "hi x" then 1 else 0) 1
let p : Pair = (3, 4)
check "pair" (fst p * snd p) 12
let twice (f: IntFn) (x: int) = f (f x)
check "intFn" (twice (fun v -> v * 3) 2) 18
let composed : IntFn = (fun v -> v + 1) >> (fun v -> v * 10)
check "compose" (composed 4) 50

// struct fields declared with abbreviations get their real widths
let buf = Array.zeroCreate<int> 16
let addr = objAddr buf + 16
let mutable st = structAt<AbbrevStruct> addr
st.a <- 255uy
st.b <- 0x7FFFs
st.c <- 0x1_0000_0001L
st.d <- 77
check "st.a" (int st.a) 0xFF
check "st.b" (int st.b) 0x7FFF
check "st.c hi" (int (st.c >>> 32)) 1
check "st.d" st.d 77
// layout: a@0 (1 byte), b@2 (2), c@8 (8), d@16 (4)
check "raw b" (ptrRead16 (addr + 2)) 0x7FFF
check "raw c" (ptrRead32 (addr + 12)) 1
check "raw d" (ptrRead32 (addr + 16)) 77

printfn "failures %d" failures
failures
