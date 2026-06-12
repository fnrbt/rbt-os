/// Experiment 1 — the EN_CHANGE echo.
/// A bidirectional Celsius/Fahrenheit pair with NO re-entrancy protection in
/// user code: each handler writes the opposite field, and SetWindowText on an
/// EDIT echoes EN_CHANGE synchronously. Built once against the unguarded
/// framework (negative control), once against the selfWrite guard.
[<AutoOpen>]
module ExpEcho

type Fields = { mutable c: int; mutable f: int }
let fld = { c = 0; f = 0 }

let _ = createUIWindow "Echo Experiment" 384 92 (rgb 240 240 240)

fld.c <- addEdit "" 24 28 64 24 (fun self ->
    setInt fld.f (getInt self * 9 / 5 + 32))
let _ = addLabel "Celsius   =" 96 31 74 18

fld.f <- addEdit "" 196 28 64 24 (fun self ->
    setInt fld.c ((getInt self - 32) * 5 / 9))
let _ = addLabel "Fahrenheit" 268 31 88 18

runUI ()
