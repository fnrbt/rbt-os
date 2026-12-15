/// Animated bar chart in a window, drawn with gdi32 every frame.
///   dotnet run --project compiler -- --emit-win32 chart.exe examples/win32/win32.fs examples/win32/demo_chart.fs
[<AutoOpen>]
module DemoChart

let bg = rgb 24 24 34

let drawBars (hdc: int) (phase: int) : unit =
    let mutable i = 0
    while i < 12 do
        let h = 40 + ((i * 53 + phase) % 260)
        let x = 40 + i * 52
        let top = 400 - h
        let col = rgb (60 + i * 14) (200 - i * 12) (130 + i * 9)
        fillRect hdc x top (x + 40) 400 col
        i <- i + 1

let hwnd = createWindow "fsc bar chart (gdi32)" 700 470 bg

let mutable frame = 0
while windowOpen hwnd && frame < 400 do
    pumpMessages ()
    let hdc = getDC hwnd
    fillRect hdc 0 0 700 470 bg
    drawText hdc 40 18 (rgb 235 235 245) "Animated bars: F# compiled to a 32-bit PE, drawn via gdi32"
    drawBars hdc (frame * 9)
    releaseDC hwnd hdc
    sleep 30
    frame <- frame + 1
