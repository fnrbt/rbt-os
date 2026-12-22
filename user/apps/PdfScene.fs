module PdfScene

open Rbt.Renderer

// Cache just the four navigation buttons, not the variable-width labels or
// the document. AppCanvas may present a different backing store each paint.
type Controls = private {
    Button: RectScene.Image
    Arrow: RectScene.Path
    Minus: RectScene.Glyph
    Plus: RectScene.Glyph
    Pixels: uint32[]
    mutable Previous: RectScene.Scene
    mutable Next: RectScene.Scene
    mutable Enabled: int
}

let create () =
    let button = Array.init (24 * 24) (fun i ->
        let x = min (i % 24) (23 - i % 24)
        let y = min (i / 24) (23 - i / 24)
        if x + y < 2 then 0u
        elif i < 24 then 0xFF495D75u
        elif i >= 23 * 24 then 0xFF29394Fu
        else 0xFF34465Du)
    let sign plus =
        let mask = Array.init (12 * 12) (fun i ->
            let x = min (i % 12) (11 - i % 12)
            let y = min (i / 12) (11 - i / 12)
            let d = if plus then max x y else y
            if d = 5 then 255uy elif d = 4 then 64uy else 0uy)
        RectScene.glyph 12 12 mask
    { Button = RectScene.image 24 24 button
      Arrow = RectScene.path [| [| 8; 4; 17; 12; 8; 20; 8; 16; 13; 12; 8; 8 |] |]
      Minus = sign false; Plus = sign true
      Pixels = Array.zeroCreate (96 * 24)
      Previous = RectScene.create 8; Next = RectScene.create 8; Enabled = -1 }

let private update state enabled =
    let scene = state.Next
    RectScene.clear scene
    let root = RectScene.viewport 96 24
    for i = 0 to 3 do
        let button = RectScene.translate root (24 * i) 0
        RectScene.drawImage scene button state.Button
        let ink = if enabled &&& (1 <<< i) = 0 then 0xFF8290A1u else 0xFFFFFFFFu
        if i < 2 then
            let arrow = if i = 0 then RectScene.affine button -256 0 0 256 24 0 else button
            RectScene.fillPath scene arrow state.Arrow ink
        else
            let glyph = if i = 2 then state.Minus else state.Plus
            RectScene.drawGlyph scene (RectScene.translate button 6 6) glyph ink
    RectScene.repaint 96 24 0xFF182538u state.Previous scene (fun x y w h color ->
        for row = y to y + h - 1 do
            let start = row * 96 + x
            for k = start to start + w - 1 do
                state.Pixels.[k] <- PixelRaster.blend color state.Pixels.[k])
    state.Next <- state.Previous
    state.Previous <- scene
    state.Enabled <- enabled

let controls state (canvas: AppCanvas.Canvas) page count scale =
    let enabled = (if page > 1 then 1 else 0) ||| (if page < count then 2 else 0) |||
                  (if scale > 2500 then 4 else 0) ||| (if scale < 40000 then 8 else 0)
    if enabled <> state.Enabled then update state enabled
    for i = 0 to 3 do
        let x = if i = 0 then 4 elif i = 1 then 60 elif i = 2 then 92 else 156
        for y = 0 to 23 do
            let start = y * 96 + i * 24
            let mutable j = 0
            while j < 24 do
                let color = state.Pixels.[start + j]
                let first = j
                j <- j + 1
                while j < 24 && state.Pixels.[start + j] = color do j <- j + 1
                canvas.Fill (x + first) (y + 4) (j - first) 1 (int color &&& 0xFFFFFF)
