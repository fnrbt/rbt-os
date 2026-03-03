[<Struct>]
type BitTest = {
    [<Bits 4>] mutable lo: int
    [<Bits 4>] mutable hi: int
    mutable full: int
}

// Allocate a buffer and zero it
let buf = Array.zeroCreate<int> 16
let addr = objAddr buf + 16  // skip header + length

let mutable t = structAt<BitTest> addr

// Test bitfield writes
t.lo <- 0xA
t.hi <- 0x5

// Read back bitfields
let lo = t.lo
let hi = t.hi

// Read raw 32-bit word to verify packing
let raw = ptrRead32 addr

// Test non-bitfield field
t.full <- 42
let fv = t.full

// Print results
printfn "lo = %d (expected 10)" lo
printfn "hi = %d (expected 5)" hi
printfn "raw = %d (expected 90)" raw   // 0x5A = 90
printfn "full = %d (expected 42)" fv
