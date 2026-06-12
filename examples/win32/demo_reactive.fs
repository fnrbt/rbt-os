/// Reactive counter: a signal incremented by a WM_TIMER. Each change marks the
/// window dirty (InvalidateRect); WM_PAINT redraws from the signals. `squared`
/// is a memo (recomputed only when count changes); a console effect logs ticks.
///   --emit-win32 reactive.exe examples/win32/win32.fs examples/win32/reactive.fs examples/win32/demo_reactive.fs
[<AutoOpen>]
module DemoReactive

// ---- 7-segment number rendering (built from filled rectangles) ----
let segMask (d: int) : int =
    if d = 0 then 0x3F
    elif d = 1 then 0x06
    elif d = 2 then 0x5B
    elif d = 3 then 0x4F
    elif d = 4 then 0x66
    elif d = 5 then 0x6D
    elif d = 6 then 0x7D
    elif d = 7 then 0x07
    elif d = 8 then 0x7F
    else 0x6F

let drawDigit (hdc: int) (x: int) (y: int) (d: int) (color: int) : unit =
    let w = 30
    let h = 50
    let t = 6
    let m = segMask d
    if m &&& 0x01 <> 0 then fillRect hdc (x + t) y (x + w - t) (y + t) color
    if m &&& 0x02 <> 0 then fillRect hdc (x + w - t) (y + t) (x + w) (y + h / 2) color
    if m &&& 0x04 <> 0 then fillRect hdc (x + w - t) (y + h / 2) (x + w) (y + h - t) color
    if m &&& 0x08 <> 0 then fillRect hdc (x + t) (y + h - t) (x + w - t) (y + h) color
    if m &&& 0x10 <> 0 then fillRect hdc x (y + h / 2) (x + t) (y + h - t) color
    if m &&& 0x20 <> 0 then fillRect hdc x (y + t) (x + t) (y + h / 2) color
    if m &&& 0x40 <> 0 then fillRect hdc (x + t) (y + h / 2 - t / 2) (x + w - t) (y + h / 2 + t / 2) color

let rec drawNumber (hdc: int) (x: int) (y: int) (n: int) (color: int) : int =
    if n < 10 then
        drawDigit hdc x y n color
        x + 40
    else
        let nx = drawNumber hdc x y (n / 10) color
        drawDigit hdc nx y (n % 10) color
        nx + 40

// ---- reactive state ----
let count = createSignal 0
let squared = createMemo (fun () -> get count * get count)

// fine-grained side-effect: logs to the console whenever count changes
createEffect (fun () ->
    putStr "tick: count="
    putInt (get count)
    putStr "  squared="
    putInt (get squared)
    putc 10)

let bgCol = rgb 16 18 26

let render (hdc: int) : unit =
    let c = get count
    let sq = get squared
    fillRect hdc 0 0 760 520 bgCol
    drawText hdc 30 18 (rgb 230 230 245) "Reactive Win32: signal -> InvalidateRect (damage) -> WM_PAINT -> render"
    drawText hdc 30 70 (rgb 130 200 250) "count"
    let _ = drawNumber hdc 30 95 c (rgb 120 200 250)
    fillRect hdc 30 165 (30 + c * 7) 195 (rgb 90 170 240)
    rectOutline hdc 30 165 (30 + 99 * 7) 195
    drawText hdc 30 235 (rgb 250 200 120) "squared - a memo, recomputed only when count changes"
    let _ = drawNumber hdc 30 260 sq (rgb 250 190 110)
    fillRect hdc 30 330 (30 + sq / 14) 360 (rgb 240 150 80)
    drawText hdc 30 410 (rgb 150 160 180) "Driven by a 200ms WM_TIMER. Close the window to quit."

let tick (_: int) : unit =
    let c = get count
    if c >= 99 then set count 0 else set count (c + 1)

runReactiveApp "fsc reactive (signals + damage repaint)" 760 520 bgCol 200 render tick
