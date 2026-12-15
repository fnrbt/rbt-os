// The same type name defined in two modules: each keeps its own layout
// (multi-file OS builds share one flat scope; types used to be keyed by the
// bare name, so the second Cfg silently replaced the first).
module A =
    type Cfg = { X: int; Y: int }
    type Shape = Circle of int | Square of int * int
    [<Struct>]
    type Regs = { mutable lo: byte; mutable hi: int }
    let mk () = { X = 1; Y = 2 }
    let sum (c: Cfg) = c.X + c.Y
    let area (s: Shape) = match s with Circle r -> 3 * r * r | Square (a, b) -> a * b
module B =
    type Cfg = { Name: string; Z: int; W: int }
    type Shape = Tri of int * int * int | Dot
    [<Struct>]
    type Regs = { mutable a: int; mutable b: int64; mutable c: byte }
    let mk () = { Name = "b"; Z = 30; W = 40 }
    let sum (c: Cfg) = c.Z + c.W + String.length c.Name
    let perim (s: Shape) = match s with Tri (a, b, c) -> a + b + c | Dot -> 0
let mutable failures = 0
let check (label: string) (got: int) (want: int) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" label got want
        failures <- failures + 1
check "A.sum" (A.sum (A.mk ())) 3
check "B.sum" (B.sum (B.mk ())) 71
check "A.area" (A.area (A.Square (4, 5)) + A.area (A.Circle 2)) 32
check "B.perim" (B.perim (B.Tri (3, 4, 5)) + B.perim B.Dot) 12
let buf = Array.zeroCreate<int> 16
let addr = objAddr buf + 16
let mutable ra = structAt<A.Regs> addr
ra.lo <- 7uy
ra.hi <- 1234
check "A.Regs.hi raw" (ptrRead32 (addr + 4)) 1234
let mutable rb = structAt<B.Regs> (addr + 32)
rb.a <- 5
rb.b <- 0x1_0000_0002L
rb.c <- 9uy
check "B.Regs.b raw" (ptrRead32 (addr + 32 + 8)) 2
check "B.Regs.c raw" (ptrRead8 (addr + 32 + 16)) 9
printfn "failures %d" failures
failures
