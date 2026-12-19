/// 7GUIs Task 1 — a button increments a signal, and an effect updates only the count label.
[<AutoOpen>]
module DemoCounter

let run () =
    let count = createSignal 0

    createUIWindow "Counter - 7GUIs" 300 120 (rgb 240 240 240) |> ignore
    let lbl = addLabelR "0" 28 34 90 22
    addButton "Count" 140 30 100 30 (fun _ -> set count (get count + 1)) |> ignore
    createEffect (fun () -> setInt lbl (get count)) |> ignore

    runUI ()
