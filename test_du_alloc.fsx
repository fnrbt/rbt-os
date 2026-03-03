// Minimal reproduction: functions defined before a DU type,
// called after. Tests if closure conversion handles LetType correctly.

// A mutable array (like pageBitmap)
let store = Array.create 10 0

let storeSet (idx: int) (v: int) =
    store.[idx] <- v

let storeGet (idx: int) =
    store.[idx]

// A function that uses storeGet in a loop (like pageAlloc)
let findNonZero () =
    let mutable i = 0
    let mutable found = -1
    while i < 10 && found = -1 do
        if storeGet i <> 0 then found <- i
        i <- i + 1
    found

// Set some values
storeSet 3 42
storeSet 7 99

// Call findNonZero BEFORE type definition
let r1 = findNonZero ()
printfn "before DU: findNonZero = %d" r1  // expect 3

// Define a DU type
type Event =
    | Always of int
    | Never
    | Choose of Event * Event

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> -1
    | Choose(a, b) ->
        let r = trySync a
        if r <> -1 then r
        else trySync b

// Call findNonZero AFTER type definition
let r2 = findNonZero ()
printfn "after DU: findNonZero = %d" r2  // expect 3

// Also test storeGet directly
let r3 = storeGet 3
printfn "direct storeGet 3 = %d" r3  // expect 42

// Use the DU too
let r4 = trySync (Choose(Never, Always 77))
printfn "trySync = %d" r4  // expect 77

// Verify store wasn't corrupted
let r5 = storeGet 7
printfn "storeGet 7 = %d" r5  // expect 99
