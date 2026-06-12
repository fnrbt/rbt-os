/// 7GUIs Task 2 - Temperature Converter. Typing in one field converts into the
/// other. Each handler updates ONLY the opposite field (the cross-reference is
/// kept in two scratch slots so the handlers don't need a forward record ref),
/// guarded against the EN_CHANGE our own SetWindowText produces.
[<AutoOpen>]
module DemoTemp

let cSlot = win32Scratch () + 640
let fSlot = win32Scratch () + 644
let busy = createSignal 0

let _ = createUIWindow "Temperature Converter - 7GUIs" 384 92 (rgb 240 240 240)

let cE = addEdit "" 24 28 64 24 (fun self ->
    if busy.value = 0 then
        let c = getInt self
        busy.value <- 1
        setInt (ptrRead32 fSlot) (c * 9 / 5 + 32)
        busy.value <- 0)
ptrWrite32 cSlot cE
let _ = addLabel "Celsius   =" 96 31 74 18

let fE = addEdit "" 196 28 64 24 (fun self ->
    if busy.value = 0 then
        let f = getInt self
        busy.value <- 1
        setInt (ptrRead32 cSlot) ((f - 32) * 5 / 9)
        busy.value <- 0)
ptrWrite32 fSlot fE
let _ = addLabel "Fahrenheit" 268 31 88 18

runUI ()
