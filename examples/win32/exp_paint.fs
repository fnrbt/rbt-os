/// Experiment 6 — OS paint coalescing. Both buttons issue several
/// invalidations in one handler, expected to produce one WM_PAINT.
/// The paint callback logs P<count> and draws both counters in the damaged band.
[<AutoOpen>]
module ExpPaint

let run () =
    let mutable paintCount = 0
    let mutable clickCount = 0
    let background = rgb 240 240 240
    let white = rgb 255 255 255

    createUIWindow "Paint Experiment" 420 220 background |> ignore

    onPaintArea (fun hdc ->
        paintCount <- paintCount + 1
        fillRect hdc 0 0 420 200 background
        fillRect hdc 20 60 120 100 (rgb 59 130 246)
        fillRect hdc 140 60 240 100 (rgb 134 197 94)
        drawText hdc 26 68 white "paints:"
        drawInt hdc 80 68 white paintCount
        drawText hdc 146 68 0 "clicks:"
        drawInt hdc 200 68 0 clickCount
        printfn "P%d" paintCount)

    addButton "2 damages" 20 16 100 28 (fun _ ->
        clickCount <- clickCount + 1
        damage 20 60 100 40
        damage 140 60 100 40) |> ignore

    addButton "10 damages" 130 16 100 28 (fun _ ->
        clickCount <- clickCount + 1
        for i = 0 to 4 do
            damage (20 + i * 20) 60 20 40
            damage (140 + i * 20) 60 20 40) |> ignore

    damage 20 60 220 40
    runUI ()
