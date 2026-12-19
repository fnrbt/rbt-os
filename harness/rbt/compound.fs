// Regression: assigning a compound (if/match) expression to a module-level
// mutable, array element, record field or call argument inside a function.
// Used to store 0 whichever branch ran (LIRToSTX dropped the CF operand).
type R = { mutable F: int }

let main (_: int) =
    let mutable gW = 0
    let arr = Array.zeroCreate<int> 4
    let rcd = { F = 0 }
    let mutable fails = 0
    let check (name: string) (got: int) (expected: int) =
        if got <> expected then
            fails <- fails + 1
            printfn "FAIL %s: got %d expected %d" name got expected
    let setIf (x: int) (y: int) = gW <- if x > 1 then x else y
    let setMatch (x: int) =
        gW <- match x with
              | 0 -> 10
              | 1 -> 11
              | _ -> 12
    let setArr (x: int) (y: int) = arr.[1] <- if x > 1 then x else y
    let setArrMatch (x: int) =
        arr.[2] <- match x with
                   | 3 -> 33
                   | _ -> 44
    let setField (x: int) (y: int) = rcd.F <- if x > 1 then x else y
    let add (a: int) (b: int) = a + b
    let callArg (x: int) = add 100 (if x > 1 then x else 5)
    let opArg (x: int) = 1000 + (match x with 1 -> 1 | _ -> 2)
    let nested (x: int) (y: int) =
        gW <- if x > 1 then (if y > 1 then 1 else 2) else (if y > 1 then 3 else 4)
    setIf 1 7
    check "if else" gW 7
    setIf 9 7
    check "if then" gW 9
    setMatch 0
    check "match 0" gW 10
    setMatch 1
    check "match 1" gW 11
    setMatch 5
    check "match _" gW 12
    setArr 1 7
    check "arr else" arr.[1] 7
    setArr 9 7
    check "arr then" arr.[1] 9
    setArrMatch 3
    check "arr match" arr.[2] 33
    setArrMatch 4
    check "arr match _" arr.[2] 44
    setField 1 7
    check "field else" rcd.F 7
    setField 8 7
    check "field then" rcd.F 8
    check "call arg" (callArg 1) 105
    check "call arg then" (callArg 3) 103
    check "op arg" (opArg 1) 1001
    check "op arg _" (opArg 9) 1002
    nested 2 2
    check "nested 1" gW 1
    nested 2 0
    check "nested 2" gW 2
    nested 0 2
    check "nested 3" gW 3
    nested 0 0
    check "nested 4" gW 4
    if fails = 0 then printfn "PASS set_compound"
    fails
