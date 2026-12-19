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

let main (_: int) =
    if outer 1 = 1001 && helper 21 = 42 && f 1 = 101 && g 1 = 20 && h 1 = 103 && A.f 1 = 2 then 0 else 1
