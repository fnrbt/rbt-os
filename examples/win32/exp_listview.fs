/// Experiment 9 — a virtual ListView with 100,000 rows but no stored row text.
/// The control pulls visible text through LVN_GETDISPINFOA. When the multiplier
/// signal changes, the ListView redraws and fetches the visible values again.
/// Stats logs D<n>, the total number of display callbacks so far.
[<AutoOpen>]
module ExpListView

let run () =
    let rowCount = 100_000
    let mutable displayCount = 0
    let multiplier = createSignal 3

    createUIWindow "Virtual ListView - 100k rows" 480 420 (rgb 240 240 240) |> ignore
    let lv = addListViewV 11 11 300 340
    lvAddCol lv 0 130 "Item"
    lvAddCol lv 1 130 "Value (item x mult)"

    onNotify lv -150 (fun notification -> // LVN_GETDISPINFOA
        displayCount <- displayCount + 1
        if lvDispWantsText notification then
            let row = lvDispItem notification
            let text =
                if lvDispSub notification = 0 then $"Row {row}"
                else string (int64 row * int64 (get multiplier))
            lvDispSetString notification text
        0)
    lvSetCount lv rowCount

    addLabel "Selected:" 330 20 70 18 |> ignore
    let selectionLabel = addLabelR "-" 402 20 60 18
    let updateSelection _ =
        setInt selectionLabel (lvSelected lv)
        0
    // Virtual mode can report a bulk change rather than an individual row.
    onNotify lv -101 updateSelection // LVN_ITEMCHANGED
    onNotify lv -115 updateSelection // LVN_ODSTATECHANGED

    addLabel "Multiplier:" 330 60 70 18 |> ignore
    let multiplierLabel = addLabelR "3" 402 60 40 18
    addButton "mult +1" 330 86 75 23 (fun _ -> set multiplier (get multiplier + 1)) |> ignore
    addButton "Stats" 330 118 75 23 (fun _ -> printfn "D%d" displayCount) |> ignore

    createEffect (fun () ->
        setInt multiplierLabel (get multiplier)
        lvRedraw lv 0 (rowCount - 1)) |> ignore

    runUI ()
