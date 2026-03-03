// Test mutable variables in while loops after DU definition

let mutable x = 42
printfn "before DU: x = %d" x

type Foo = A of int | B

let mutable y = -1
let mutable i = 0
while i < 10 && y = -1 do
    if i = 3 then y <- i
    i <- i + 1
printfn "after DU loop: y = %d, i = %d" y i

// Also test: mutable initialized after DU, used in function
let mutable counter = 0
let inc () = counter <- counter + 1
inc ()
inc ()
inc ()
printfn "counter = %d" counter

// Test: function defined before DU, using mutables, called after
let mutable gVal = 100
let readGVal () = gVal
let writeGVal (v: int) = gVal <- v

let r1 = readGVal ()
printfn "gVal before DU write = %d" r1

// Define another DU
type Bar = X | Y of int

writeGVal 999
let r2 = readGVal ()
printfn "gVal after DU write = %d" r2
