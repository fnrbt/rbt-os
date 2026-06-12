/// 7GUIs Task 2 - Temperature Converter. Typing in one field converts into the
/// other. Each handler updates ONLY the opposite field, guarded against the
/// EN_CHANGE our own SetWindowText produces. The two EDIT handles live in a
/// record whose fields are assigned straight from addEdit — the callbacks
/// capture the record and read the sibling field (no scratch-slot workaround).
[<AutoOpen>]
module DemoTemp

type Fields = { mutable c: int; mutable f: int }

let fld = { c = 0; f = 0 }
let busy = createSignal 0

let _ = createUIWindow "Temperature Converter - 7GUIs" 384 92 (rgb 240 240 240)

fld.c <- addEdit "" 24 28 64 24 (fun self ->
    if busy.value = 0 then
        let c = getInt self
        busy.value <- 1
        setInt fld.f (c * 9 / 5 + 32)
        busy.value <- 0)
let _ = addLabel "Celsius   =" 96 31 74 18

fld.f <- addEdit "" 196 28 64 24 (fun self ->
    if busy.value = 0 then
        let f = getInt self
        busy.value <- 1
        setInt fld.c ((f - 32) * 5 / 9)
        busy.value <- 0)
let _ = addLabel "Fahrenheit" 268 31 88 18

runUI ()
