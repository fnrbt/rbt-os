/// Interactive demo: move a box with the arrow keys, Esc to quit.
/// Input is polled with GetAsyncKeyState — no custom WndProc needed.
///   dotnet run --project compiler -- --emit-win32 keys.exe examples/win32/win32.fs examples/win32/demo_keys.fs
[<AutoOpen>]
module DemoKeys

let bg = rgb 16 18 28

let hwnd = createWindow "fsc - arrow keys move the box, Esc quits" 640 480 bg

let mutable x = 280
let mutable y = 200
let mutable running = true

while running && windowOpen hwnd do
    pumpMessages ()
    if keyDown keyEsc then running <- false
    if keyDown keyLeft then x <- x - 7
    if keyDown keyRight then x <- x + 7
    if keyDown keyUp then y <- y - 7
    if keyDown keyDownArrow then y <- y + 7
    let hdc = getDC hwnd
    fillRect hdc 0 0 640 480 bg
    drawText hdc 20 16 (rgb 220 220 235) "Move the box with the arrow keys.  Esc to quit."
    fillRect hdc x y (x + 80) (y + 80) (rgb 240 165 45)
    rectOutline hdc x y (x + 80) (y + 80)
    releaseDC hwnd hdc
    sleep 16
