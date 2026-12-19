/// A background thread posts progress to the UI thread while the counter stays responsive.
[<AutoOpen>]
module DemoThread

open System.Threading

let run () =
    let progress = createSignal 0
    let clicks = createSignal 0
    let mutable busy = false

    createUIWindow "Background Thread - F#/.NET" 400 230 (rgb 240 240 240) |> ignore

    addLabel "A worker thread fills this while the UI stays live:" 16 14 360 18 |> ignore
    let bar = addProgress 16 40 368 20
    let pctLbl = addLabelR "0%" 340 66 44 18
    addLabel "Progress:" 16 66 60 18 |> ignore

    addLabel "Meanwhile, click freely (UI not frozen):" 16 100 360 18 |> ignore
    let clickLbl = addLabelR "0" 320 124 64 18
    addLabel "Clicks:" 250 124 60 18 |> ignore
    addButton "Click me" 16 122 100 26 (fun _ -> set clicks (get clicks + 1)) |> ignore

    // The worker never touches controls or signals directly.
    let worker () =
        postValue 0
        for i = 1 to 100 do
            Thread.Sleep 25
            postValue i

    addButton "Start work" 16 160 100 26 (fun _ ->
        if not busy then
            busy <- true
            startThread worker |> ignore)
    |> ignore

    onMarshal (fun value ->
        set progress value
        if value = 100 then busy <- false)

    createEffect (fun () -> setProgress bar (get progress)) |> ignore
    createEffect (fun () -> setText pctLbl $"{get progress}%%") |> ignore
    createEffect (fun () -> setInt clickLbl (get clicks)) |> ignore

    runUI ()
