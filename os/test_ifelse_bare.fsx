// Minimal UEFI test: if-else followed by code
// Tests whether code after an if-else block executes on bare metal

let com1 = 0x3F8

let uartInit () =
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x80
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    portOut8 (com1 + 3) 0x03
    portOut8 (com1 + 2) 0xC7
    portOut8 (com1 + 4) 0x03

let serialWait () =
    let mutable ready = 0
    while ready = 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20

let putc (c: int) =
    serialWait ()
    portOut8 com1 c

let nl () = putc 13; putc 10

uartInit ()

// Test 1: simple if-else followed by code
putc 49  // "1"
if 42 > 10 then
    putc 65  // "A" (then branch)
else
    putc 66  // "B" (else branch)
putc 50  // "2" — after if-else
nl ()
// Expected: 1A2

// Test 2: nested if-else followed by code
putc 51  // "3"
if 42 > 10 then
    if 42 > 20 then
        putc 67  // "C"
    else
        putc 68  // "D"
    putc 69  // "E" — after inner if
else
    putc 70  // "F"
putc 52  // "4" — after outer if
nl ()
// Expected: 3CE4

// Test 3: while loop inside if-else, followed by code
putc 53  // "5"
let mutable x = 3
if x > 0 then
    let mutable i = 0
    while i < x do
        putc 46  // "."
        i <- i + 1
    putc 71  // "G" — after while
else
    putc 72  // "H"
putc 54  // "6" — after if
nl ()
// Expected: 5...G6

// Test 4: && condition followed by code
putc 55  // "7"
let a = 5
let b = 3
if a > 0 && b > 0 then
    putc 73  // "I"
else
    putc 74  // "J"
putc 56  // "8" — after &&-if
nl ()
// Expected: 7I8

// Test 5: deeply nested (3 levels) followed by code
putc 57  // "9"
if a > 0 then
    if b > 0 then
        if a > b then
            putc 75  // "K"
        else
            putc 76  // "L"
        putc 77  // "M" — after innermost
    else
        putc 78  // "N"
    putc 79  // "O" — after middle
else
    putc 80  // "P"
putc 48  // "0" — after outermost
nl ()
// Expected: 9KMO0

// Done
putc 33  // "!"
nl ()
