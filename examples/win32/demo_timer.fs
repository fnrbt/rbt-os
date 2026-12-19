/// 7GUIs Task 4 — a 100 ms tick advances an elapsed-time signal.
/// The gauge repaints through an offscreen buffer, without disturbing the controls.
[<AutoOpen>]
module DemoTimer

let private showSecs lbl tenths =
    setText lbl $"{tenths / 10}.{tenths % 10} s"

let run () =
    let bgCol = rgb 240 240 240
    let elapsed = createSignal 0
    let duration = createSignal 50 // tenths of a second

    createUIWindow "Timer - 7GUIs" 384 212 bgCol |> ignore

    onPaintArea (fun hdc ->
        fillRect hdc 0 0 600 400 bgCol
        fillRect hdc 24 20 324 48 (rgb 200 200 200)
        let d = get duration
        let width = if d > 0 then min 300 (get elapsed * 300 / d) else 0
        if width > 0 then fillRect hdc 24 20 (24 + width) 48 (rgb 60 150 240))

    createEffect (fun () ->
        get elapsed |> ignore
        get duration |> ignore
        damage 22 18 304 32)
    |> ignore

    addLabel "Elapsed:" 24 78 70 18 |> ignore
    let elapsedLabel = addLabel "0.0 s" 100 78 90 18
    createEffect (fun () -> showSecs elapsedLabel (get elapsed)) |> ignore

    addLabel "Duration:" 24 116 70 18 |> ignore
    let durationLabel = addLabel "5.0 s" 100 116 70 18
    createEffect (fun () -> showSecs durationLabel (get duration)) |> ignore
    addButton "-" 184 112 36 26 (fun _ -> set duration (max 0 (get duration - 10))) |> ignore
    addButton "+" 226 112 36 26 (fun _ -> set duration (get duration + 10)) |> ignore

    addButton "Reset" 24 152 120 30 (fun _ -> set elapsed 0) |> ignore

    onTick 100 (fun () ->
        let current = get elapsed
        if current < get duration then set elapsed (current + 1))

    runUI ()
