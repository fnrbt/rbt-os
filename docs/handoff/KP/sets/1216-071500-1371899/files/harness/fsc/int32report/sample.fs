// int32-report sample: one site per category (see harness/fsc/int32_report.sh)
module Sample

[<Measure>] type kptr
type KPtr = int64<kptr>
let mutable gK : KPtr = 0L<kptr>               // scalar with a unit: not listed

let mutable gCounter = 0                       // scalar: not listed (RC.md 9.3)
let lapic = 0xFEE00000                         // HEX possible
let page = Array.zeroCreate<int> 8             // GLOBAL possible (module heap value)
let mutable gTable = Array.zeroCreate<int> 4   // GLOBAL likely
let addr = objAddr page + 16                   // origin objAddr
let hi (x: int) = x <<< 32                     // SHIFT32 certain
let sh (x: int) (n: int) = x <<< n             // SHIFT32 possible
let mask = 1 <<< 31                            // ARITH possible (same 32-bit pattern)
let big = 70000 * 70000                        // ARITH certain (constant overflow)
let off = addr + 8                             // ARITH likely (origin objAddr)
ptrWrite32 addr 0                              // PTR certain (address param)
let ringPut (rb: int) (value: int) = ptrWrite32 rb value   // RING32 likely via the call below
ringPut addr (addr + 8)                        // value param gets objAddr (cross-function)
let q (a: int) (b: int) = a / b                // DIV possible
let w = int64 (ptrRead64 addr)                 // not listed: ported form (int64 producer)
let widen (x: int) = int64 x                   // CONV possible
let cnt = int (int64 (ptrRead64 addr))               // explicit int ends the origin
let cntNext = cnt + 1                          // ARITH possible, no origin
let rawWord (x: int64) : int = int x           // os/addr.fs: int64 under ADDR64
ptrWrite32 (rawWord 4096L) 0                   // not listed: already ported
gCounter <- gCounter + hi 1 + sh 1 2 + big % 7 + off % 3 + q 7 2 + int w + mask + int (widen 1) + cntNext

