module QrProbe

open AppCanvas

// Also compiled by the pinned native compiler. Sample the entire client area
// (before captions) so the quiet zone and module orientation are observable.
let frame (app: App) w h =
    let pixels = Array.zeroCreate<byte> (w * h)
    let fill x y width height color =
        let v = if color = 0 then 1uy elif color = 0xffffff then 2uy else 3uy
        for row = y to y + height - 1 do
            for col = x to x + width - 1 do pixels.[row * w + col] <- v
    app.Paint { Width = w; Height = h; Fill = fill; Text = fun _ _ _ _ -> () }
    pixels

let main () =
    let app = WasmApp.create ()
    if not (app.Key 57 0 && app.Key 16 0) then -1L
    else
        let pixels = frame app 480 320
        let mutable digest = 0
        for i = 0 to pixels.Length - 1 do digest <- (digest * 31) + int pixels.[i]
        int64 digest
