// Test struct record support
// A struct record maps to MMIO-style field access via ptr_read/ptr_write

// Allocate a scratch buffer on the heap for testing
let buf = Array.zeroCreate<int> 16
let baseAddr = objAddr buf + 16  // skip 8-byte header + 8-byte length

[<Struct>]
type TestStruct = {
    mutable fieldA: int    // offset 0, 4 bytes
    mutable fieldB: int    // offset 4, 4 bytes
    mutable fieldC: int    // offset 8, 4 bytes
}

let mutable s = structAt<TestStruct> baseAddr

// Write via struct field access (compiles to ptr_write32)
s.fieldA <- 42
s.fieldB <- 100
s.fieldC <- 999

// Read back via struct field access (compiles to ptr_read32)
let a = s.fieldA
let b = s.fieldB
let c = s.fieldC

printfn "%d" a
printfn "%d" b
printfn "%d" c

// Test mixed-width struct
[<Struct>]
type MixedStruct = {
    mutable x: byte       // offset 0, width 1
    mutable y: int16      // offset 2, width 2 (aligned)
    mutable z: int        // offset 4, width 4 (aligned)
    mutable w: int64      // offset 8, width 8 (aligned)
}

let buf2 = Array.zeroCreate<int> 16
let base2 = objAddr buf2 + 16

let mutable m = structAt<MixedStruct> base2

m.x <- 171uy
m.y <- 4660s
m.z <- 57005
m.w <- 42L

printfn "%d" m.x
printfn "%d" m.y
printfn "%d" m.z
printfn "%d" m.w
