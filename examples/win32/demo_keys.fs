/// Move a box with the arrow keys using polled keyboard state. Esc quits.
[<AutoOpen>]
module DemoKeys

let run () =
    let bg = rgb 16 18 28
    let hwnd = createWindow "Keyboard Input - F#/.NET" 640 480 bg
    let mutable x = 280
    let mutable y = 200
    let mutable running = true

    try
        while running do
            pumpMessages ()
            running <- windowOpen hwnd && not (keyDown keyEsc)
            if running then
                if keyDown keyLeft then x <- x - 7
                if keyDown keyRight then x <- x + 7
                if keyDown keyUp then y <- y - 7
                if keyDown keyDownArrow then y <- y + 7

                let hdc = getDC hwnd
                try
                    fillRect hdc 0 0 640 480 bg
                    drawText hdc 20 16 (rgb 220 220 235) "Move the box with the arrow keys.  Esc to quit."
                    fillRect hdc x y (x + 80) (y + 80) (rgb 240 165 45)
                    rectOutline hdc x y (x + 80) (y + 80)
                finally
                    releaseDC hwnd hdc
                sleep 16
    finally
        if windowOpen hwnd then W32_DestroyWindow hwnd |> ignore
