module RbtBare

open RbtLayerTest

let newline () =
    putc 13
    putc 10

let checkIfElse () =
    // Simple if/else, with a continuation after the branch.
    putc 49 // 1
    if 42 > 10 then putc 65 else putc 66
    putc 50 // 2
    newline ()

    // Separate continuations after the inner and outer branches.
    putc 51 // 3
    if 42 > 10 then
        if 42 > 20 then putc 67 else putc 68
        putc 69 // E
    else
        putc 70
    putc 52 // 4
    newline ()

    // A loop in a branch, followed by code inside and outside that branch.
    putc 53 // 5
    let mutable x = 3
    if x > 0 then
        let mutable i = 0
        while i < x do
            putc 46 // .
            i <- i + 1
        putc 71 // G
    else
        putc 72
    putc 54 // 6
    newline ()

    let a = 5
    let b = 3
    putc 55 // 7
    if a > 0 && b > 0 then putc 73 else putc 74
    putc 56 // 8
    newline ()

    // Three levels of nesting, each with its own continuation.
    putc 57 // 9
    if a > 0 then
        if b > 0 then
            if a > b then putc 75 else putc 76
            putc 77 // M
        else
            putc 78
        putc 79 // O
    else
        putc 80
    putc 48 // 0
    newline ()
    putc 33 // !
    newline ()

let checkTBlock () =
    // A taken if without else must not skip the rest of this loop body.
    let arr = [| 65; 10; 66 |] // A\nB
    let mutable i = 0
    while i < 3 do
        let c = arr.[i]
        if c = 10 then putc 13
        putc c
        i <- i + 1
    putc 33 // !
    newline ()

let checkPuts () =
    puts [| 72; 73; 10 |] // HI\n
    putc 65 // A
    newline ()
    putc 66 // B
    newline ()
    puts [| 79; 75; 10 |] // OK\n
    putc 67 // C
    newline ()

let check () =
    putS "\nBARE BEGIN\n"
    checkIfElse ()
    checkTBlock ()
    checkPuts ()

let main () = runLayerTest check
