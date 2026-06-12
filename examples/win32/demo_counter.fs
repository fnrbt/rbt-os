/// 7GUIs Task 1 - Counter. A label shows a number; the button increments it.
/// The label is wired to the count signal by an effect, so a click updates
/// only that one control (the OS repaints just the label).
[<AutoOpen>]
module DemoCounter

let count = createSignal 0

let _ = createUIWindow "Counter - 7GUIs" 300 120 (rgb 240 240 240)
let lbl = addLabelR "0" 28 34 90 22
let _ = addButton "Count" 140 30 100 30 (fun _ -> set count (get count + 1))

// fine-grained binding: when count changes, just this label repaints
createEffect (fun () -> setInt lbl (get count)) |> ignore

runUI ()
