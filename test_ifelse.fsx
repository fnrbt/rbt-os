// Test: code after if-else should execute
// Return value is our test result

let mutable result = 0

let x = 42
if x > 10 then
    result <- result + 1   // bit 0: then taken
else
    result <- result + 2   // bit 1: else taken

result <- result + 4       // bit 2: after if-else reached

// Nested if-else
let a = 1
let b = 2
if a > 0 then
    if b > 0 then
        result <- result + 8   // bit 3
    else
        result <- result + 16
else
    result <- result + 32

result <- result + 64   // bit 6: after nested if-else

// Triple nested
if a > 0 then
    if b > 0 then
        if x > 10 then
            result <- result + 128  // bit 7
        else
            result <- result + 256
    else
        result <- result + 512
else
    result <- result + 1024

result <- result + 2048   // bit 11: after triple

result
// Expected: 1 + 4 + 8 + 64 + 128 + 2048 = 2253
