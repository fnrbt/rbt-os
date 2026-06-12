/// 7GUIs Task 2 - Temperature Converter. Typing in one field converts into
/// the other; each handler updates ONLY the opposite field. No re-entrancy
/// guard is needed in user code: programmatic writes (setInt) raise the
/// framework's selfWrite counter, and the WM_COMMAND dispatcher drops the
/// EN_CHANGE echo that SetWindowText sends synchronously, so handlers only
/// ever fire for genuine user edits.
[<AutoOpen>]
module DemoTemp

type Fields = { mutable c: int; mutable f: int }

let fld = { c = 0; f = 0 }

let _ = createUIWindow "Temperature Converter - 7GUIs" 384 92 (rgb 240 240 240)

fld.c <- addEdit "" 24 28 64 24 (fun self ->
    setInt fld.f (getInt self * 9 / 5 + 32))
let _ = addLabel "Celsius   =" 96 31 74 18

fld.f <- addEdit "" 196 28 64 24 (fun self ->
    setInt fld.c ((getInt self - 32) * 5 / 9))
let _ = addLabel "Fahrenheit" 268 31 88 18

runUI ()
