// Every object of a record type carries one typeId, whatever the
// construction site, and typeIdOf<'T> () returns it (M's spawn copy
// recognises BufRefs by it; per-site ids broke that).
type BufRef = { BufH: int }
type Pair = { A: int; B: string }
let mutable failures = 0
let check (label: string) (got: int) (want: int) =
    if got <> want then
        printfn "FAIL %s: got %d want %d" label got want
        failures <- failures + 1
let tid (o: 'a) = (ptrRead64 (objAddr o) >>> 40) &&& 0xFFFF
let hold (h: int) = { BufH = h }
let init () = { BufH = 0 }
let b1 = hold 5
let b2 = init ()
let b3 = { BufH = 9 }
let p1 = { A = 1; B = "x" }
check "site1" (tid b1) (typeIdOf<BufRef> ())
check "site2" (tid b2) (typeIdOf<BufRef> ())
check "site3" (tid b3) (typeIdOf<BufRef> ())
check "pair" (tid p1) (typeIdOf<Pair> ())
check "distinct" (if typeIdOf<BufRef> () <> typeIdOf<Pair> () then 1 else 0) 1
printfn "failures %d" failures
failures
