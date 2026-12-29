module Actor

open Window

let private background = 0x102040
let private checkY bounds = bounds.Height - Wisp.Checkbox.size - 2

// Flat, axis-aligned right triangles. Draw back to front, sampling each
// scanline at pixel centers, including pixels exactly on the hypotenuse.
let private triangle canvas tint x y w h color =
    for row = 0 to h - 1 do
        let span = (w * (2 * (h - row) - 1) + h) / (2 * h)
        let r = rect x (y + row) span 1
        if tint then Canvas.blend canvas r 0x80004080u color
        else Canvas.fill canvas r color

let private start (caps: GraphicsCaps.Startup) =
    let captionX = 6 + Wisp.Checkbox.size + 4
    let mutable tint = false
    let mutable hint = false
    let mutable over = false
    let icon = Image.create Wisp.Checkbox.size Wisp.Checkbox.size background
    let updateIcon () = Widget.paint 1 (if tint then Wisp.Checkbox.full else 0) (Image.put icon)
    updateIcon ()
    let toggle bounds =
        tint <- not tint
        updateIcon ()
        let controls = rect 6 (checkY bounds) Wisp.Checkbox.size Wisp.Checkbox.size
        let left = bounds.Width * 20 / 160
        let top = bounds.Height * 16 / 120
        union controls (rect left top (bounds.Width * 144 / 160 - left) (bounds.Height * 104 / 120 - top))
    let handle config event =
        let bounds = config.Bounds
        match event with
        | Configure | Focus false -> over <- false; unchanged ()
        | Pointer(x, y, _) ->
            over <- Wisp.Checkbox.contains (x - 6) (y - checkY bounds)
            unchanged ()
        | Key(30, 1, _) ->
            hint <- not hint
            rect captionX (checkY bounds) 96 16
        | Button(0x110, 1) when over -> toggle bounds
        | Key(57, 1, _) -> toggle bounds
        | Key(1, 1, _) -> caps.Window.Close(); unchanged ()
        | _ -> unchanged ()
    let paint config canvas =
        let bounds = config.Bounds
        let horizontal x = x * bounds.Width / 160
        let vertical y = y * bounds.Height / 120
        let draw x y right bottom color =
            triangle canvas tint (horizontal x) (vertical y) (horizontal right - horizontal x) (vertical bottom - vertical y) color
        Canvas.fill canvas bounds background
        draw 64 24 144 104 0x00ff00
        draw 20 16 120 100 0xff0000
        let controls = Canvas.translate canvas 0 (checkY bounds)
        Canvas.image controls 6 0 icon
        Canvas.text controls captionX 0 0xe4e6ea (if hint then "Tint (Space)" else "Tint")
    { Handle = handle; Paint = paint }

let create () = run start
