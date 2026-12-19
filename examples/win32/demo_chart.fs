/// Animated bar chart drawn with GDI.
[<AutoOpen>]
module DemoChart

let private drawBars hdc phase =
    for i = 0 to 11 do
        let height = 40 + ((i * 53 + phase) % 260)
        let x = 40 + i * 52
        let color = rgb (60 + i * 14) (200 - i * 12) (130 + i * 9)
        fillRect hdc x (400 - height) (x + 40) 400 color

let run () =
    let bg = rgb 24 24 34
    let hwnd = createWindow "Bar Chart (GDI) - F#/.NET" 700 470 bg

    let mutable frame = 0
    try
        while windowOpen hwnd && frame < 400 do
            pumpMessages ()
            if windowOpen hwnd then
                let hdc = getDC hwnd
                try
                    fillRect hdc 0 0 700 470 bg
                    drawText hdc 40 18 (rgb 235 235 245) "Animated bars: F# and .NET, drawn with GDI"
                    drawBars hdc (frame * 9)
                finally
                    releaseDC hwnd hdc
                sleep 30
                frame <- frame + 1
    finally
        if windowOpen hwnd then W32_DestroyWindow hwnd |> ignore
