module Actor

open Window
open GraphicsCaps

// A two-state on-air indicator. Space or a click toggles it; Escape closes.
let private start (caps: Startup) =
    let mutable live = false
    let handle _ event =
        match event with
        | Key (57, 1, _) | Button (0x110, 1) ->
            live <- not live
            caps.Window.Invalidate()
        | Key (1, 1, _) -> caps.Window.Close()
        | _ -> ()
        unchanged ()
    let paint config canvas =
        let bounds = config.Bounds
        let w, h = bounds.Width, bounds.Height
        let x, y = w / 8, h / 5
        let color = if live then 0xf44b45 else 0x299b87
        let background = 0x171c26
        let hardware =
            match caps.Gpu with
            | Some gpu -> gpu.Present(background, [| Fill (x, y, w - x, h - y, color) |])
            | None -> false
        if not hardware then
            Canvas.fill canvas bounds background
            Canvas.fill canvas (rect x y (w - 2 * x) (h - 2 * y)) color
    { Handle = handle; Paint = paint }

let create () = run start
