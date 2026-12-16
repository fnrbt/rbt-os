// A top-level x before M: references resolve per FCS symbol, never by name
let mutable x = 100L
let count = 1000
// Module-level values inside a nested module (RC: os/raw.fs embedded as
// `module Raw =` in the layer tests) are module globals like top-level ones.
module M =
    let mutable x = 0L
    let f () = x <- 5L; x
    let st : int64[] = Array.zeroCreate 2
    let bump () = st.[1] <- st.[1] + 1L; st.[1]
    module Inner =
        let mutable count = 0
        let tick () = count <- count + 1; count
// ... and one after M with the same name as M.Inner.count / M.st
let st : int64[] = [| 40L; 41L; 42L |]
let readTopX () = x
let mutable fails = 0
let check name (got: int64) (want: int64) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" name got want
        fails <- fails + 1
check "mutable" (M.f ()) 5L
check "mutable read" M.x 5L
M.x <- 9L
check "mutable outer write" M.x 9L
check "array 1" (M.bump ()) 1L
check "array 2" (M.bump ()) 2L
check "inner 1" (int64 (M.Inner.tick ())) 1L
check "inner 2" (int64 (M.Inner.tick ())) 2L
check "inner read" (int64 M.Inner.count) 2L
// each name resolves to its own symbol: top-level x/count/st vs M.x/M.Inner.count/M.st
check "top x" x 100L
check "top x via fn" (readTopX ()) 100L
x <- 101L
check "top x write" x 101L
check "M.x untouched" M.x 9L
check "M.f after top write" (M.f ()) 5L
check "top x after M.f" x 101L
check "top count" (int64 count) 1000L
check "inner count" (int64 M.Inner.count) 2L
check "top st" st.[2] 42L
check "M.st" M.st.[1] 2L
if fails = 0 then printfn "nested module state ok" else failwithf "%d check(s) failed" fails
