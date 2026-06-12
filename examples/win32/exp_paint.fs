/// Experiment 6 — OS paint coalescing: N InvalidateRect calls in one handler
/// produce exactly ONE WM_PAINT. The paint callback logs "P<count>" per run
/// and draws the counters inside the damaged band so they stay fresh.
/// Hypothesis: paints advance by exactly 1 per button click whether the
/// handler issues 2 damages or 10.
[<AutoOpen>]
module ExpPaint

let mutable paintCount = 0
let mutable clickCount = 0

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

let _ = createUIWindow "Paint Experiment" 420 220 (rgb 240 240 240)

onPaintArea (fun hdc ->
    paintCount <- paintCount + 1
    fillRect hdc 0 0 420 200 (rgb 240 240 240)
    fillRect hdc 20 60 120 100 (rgb 59 130 246)
    fillRect hdc 140 60 240 100 (rgb 134 197 94)
    drawText hdc 26 68 (rgb 255 255 255) "paints:"
    drawInt hdc 80 68 (rgb 255 255 255) paintCount
    drawText hdc 146 68 0 "clicks:"
    drawInt hdc 200 68 0 clickCount
    win32Putc 80                       // 'P'
    putN paintCount
    win32Putc 10)

let _ = addButton "2 damages" 20 16 100 28 (fun _ ->
    clickCount <- clickCount + 1
    damage 20 60 100 40
    damage 140 60 100 40)

let _ = addButton "10 damages" 130 16 100 28 (fun _ ->
    clickCount <- clickCount + 1
    let mutable i = 0
    while i < 10 do
        damage (20 + i * 20) 60 18 40
        i <- i + 1)

runUI ()
