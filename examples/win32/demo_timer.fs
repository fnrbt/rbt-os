/// 7GUIs Task 4 - Timer. A gauge fills as time elapses; an elapsed readout
/// updates continuously; +/- adjust the duration; Reset zeroes the elapsed time.
/// The gauge is custom-drawn and damages only its own rectangle (InvalidateRect)
/// then repaints through an offscreen buffer, so it animates without flicker and
/// without disturbing the controls. Every 100ms WM_TIMER bumps the `elapsed`
/// signal; effects fan out to the gauge and the readout.
[<AutoOpen>]
module DemoTimer

let bgCol = rgb 240 240 240
let elapsed = createSignal 0      // tenths of a second
let duration = createSignal 50    // tenths (5.0 s)

// "S.T s" into the label
let showSecs (lbl: int) (tenths: int) : unit =
    let buf = win32Scratch () + 700
    let p = writeDigits buf 0 (tenths / 10)
    ptrWrite8 (buf + p) 46              // '.'
    ptrWrite8 (buf + p + 1) (48 + tenths % 10)
    ptrWrite8 (buf + p + 2) 32         // ' '
    ptrWrite8 (buf + p + 3) 115        // 's'
    ptrWrite8 (buf + p + 4) 0
    let _ = win32Call2 W32_SetWindowTextA lbl buf
    ()

let _ = createUIWindow "Timer - 7GUIs" 384 212 bgCol

// custom-drawn gauge
onPaintArea (fun hdc ->
    fillRect hdc 0 0 600 400 bgCol
    fillRect hdc 24 20 324 48 (rgb 200 200 200)
    let e = get elapsed
    let d = get duration
    let fw = if d > 0 then (let w = e * 300 / d in if w > 300 then 300 else w) else 0
    fillRect hdc 24 20 (24 + fw) 48 (rgb 60 150 240))

// when elapsed/duration change, damage ONLY the gauge rectangle
createEffect (fun () ->
    let _ = get elapsed
    let _ = get duration
    damage 22 18 304 32)
|> ignore

let _ = addLabel "Elapsed:" 24 78 70 18
let eLbl = addLabel "0.0 s" 100 78 90 18
createEffect (fun () -> showSecs eLbl (get elapsed)) |> ignore

let _ = addLabel "Duration:" 24 116 70 18
let dLbl = addLabel "5.0 s" 100 116 70 18
createEffect (fun () -> showSecs dLbl (get duration)) |> ignore
let _ = addButton "-" 184 112 36 26 (fun _ ->
    let d = get duration in set duration (if d > 10 then d - 10 else 0))
let _ = addButton "+" 226 112 36 26 (fun _ -> set duration (get duration + 10))

let _ = addButton "Reset" 24 152 120 30 (fun _ -> set elapsed 0)

onTick 100 (fun () ->
    if get elapsed < get duration then set elapsed (get elapsed + 1))

runUI ()
