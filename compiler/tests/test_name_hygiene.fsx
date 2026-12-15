// Name binding must follow F# scoping, not bare names:
//  - a local function shadowing a later top-level one (V's r3.fsx)
//  - the same top-level name in two modules (later uses bind to the later
//    definition; qualified uses and uses inside the first module to the first)
module A =
    let f (x: int) = x + 1
    let g (x: int) = f x * 10
module B =
    let f (x: int) = x + 100
    let h (x: int) = f x + A.f x
open A
open B
let outer (x: int) =
    let helper (a: int) = a + 1000
    helper x
let helper (a: int) = a * 2
let r1 = outer 1          // 1001
let r2 = helper 21        // 42
let r3 = f 1              // B.f: 101
let r4 = g 1              // A.g uses A.f: 20
let r5 = h 1              // 101 + 2 = 103
let r6 = A.f 1            // 2
printfn "%d %d %d %d %d %d" r1 r2 r3 r4 r5 r6
if r1 <> 1001 || r2 <> 42 || r3 <> 101 || r4 <> 20 || r5 <> 103 || r6 <> 2 then
    failwith "name binding"
