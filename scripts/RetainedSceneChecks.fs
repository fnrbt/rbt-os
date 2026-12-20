// Freestanding too: rbtc --run --entry main ../rbt-renderer/{PixelRaster,RectScene}.fs \
//     os/{app_canvas,pdf_scene}.fs scripts/RetainedSceneChecks.fs
module RetainedSceneChecks

open Rbt.Renderer

let private paper = 0xFF000000u
let private red = 0xFFFF0000u
let private green = 0xFF00FF00u
let private white = 0xFFFFFFFFu

let private checkScene () =
    let root = RectScene.viewport 16 12
    let box = RectScene.clip (RectScene.clip root 2 1 11 10) 1 2 15 8
    let outer = [| 0;0; 10;0; 10;8; 0;8 |]
    let hole = [| 1;1; 9;1; 9;7; 1;7 |]
    let ring = RectScene.path [| outer; hole |]
    let pixels = [| red; green; white; 0u |]
    let image = RectScene.image 2 2 pixels
    let mask = [| 0uy; 128uy; 255uy |]
    let glyph = RectScene.glyph 3 1 mask
    // Later producer writes must not alter either frame's resources.
    pixels.[0] <- green
    mask.[1] <- 0uy
    outer.[0] <- 10
    let next = RectScene.create 5
    let previous = RectScene.create 5
    let target = Array.zeroCreate<uint32> (16 * 12)
    let mutable writes = 0
    let mutable invalid = false
    let paint before after =
        let struct (x, y, w, h) = RectScene.damage 16 12 before after
        writes <- 0
        RectScene.repaint 16 12 paper before after (fun l t dw dh color ->
            if l < x || t < y || dw <= 0 || dh <= 0 || l + dw > x + w || t + dh > y + h then invalid <- true
            writes <- writes + dw * dh
            for row = t to t + dh - 1 do
                for col = l to l + dw - 1 do
                    let i = row * 16 + col
                    target.[i] <- PixelRaster.blend color target.[i])
        struct (x, y, w, h)
    let frame scene origin sprite =
        RectScene.clear scene
        RectScene.add scene -20 -20 80 80 paper
        RectScene.fillPath scene (RectScene.translate box 2 2) ring white
        RectScene.drawImage scene (RectScene.affine box 0 512 -512 0 origin 4) sprite
        RectScene.drawGlyph scene (RectScene.translate box 6 5) glyph 0x80000080u
        RectScene.fillRect scene box 2 1 11 2 0x80000000u
    let matches origin first =
        let mutable ok = true
        for y = 0 to 11 do
            for x = 0 to 15 do
                let border = x >= 2 && x < 12 && y >= 2 && y < 10 && (x = 2 || x = 11 || y = 2 || y = 9)
                let tile = x >= max 2 (origin - 4) && x < min 13 origin && y >= 4 && y < 8
                let expected =
                    if y = 2 && border then 0xFF7F7F7Fu
                    elif y = 5 && x = 7 then PixelRaster.blend 0x40000040u (if tile then first else paper)
                    elif y = 5 && x = 8 then PixelRaster.blend 0x80000080u (if tile then first else paper)
                    elif tile && x >= origin - 2 then (if y < 6 then first else green)
                    elif (tile && y < 6) || border then white
                    else paper
                if target.[y * 16 + x] <> expected then ok <- false
        ok
    frame next 9 image
    paint previous next |> ignore
    if not (matches 9 red) then 701
    else
        frame previous 9 image
        paint next previous |> ignore
        if writes <> 0 then 702
        else
            frame next 14 image
            let struct (x, y, w, h) = paint previous next
            if x <> 5 || y <> 4 || w <> 8 || h <> 4 || not (matches 14 red) then 703
            else
                frame previous 14 (RectScene.image 2 2 pixels)
                let struct (l, t, dw, dh) = paint next previous
                if l <> 10 || t <> 4 || dw <> 3 || dh <> 4 || not (matches 14 green) then 704
                else
                    RectScene.clear next
                    RectScene.fillRect next (RectScene.affine box 256 0 128 256 0 0) 0 0 4 8 red
                    RectScene.fillPath next (RectScene.affine root 256 0 0 0 2 0) ring white
                    paint previous next |> ignore
                    for row = 0 to 11 do
                        for col = 0 to 15 do
                            let shift = (row + 1) / 2
                            let inside = row >= 2 && row < 8 && col >= max 2 shift && col < 4 + shift
                            let expected = if inside then red else paper
                            if target.[row * 16 + col] <> expected then invalid <- true
                    if invalid then 705 else 42

// A reflection can change every covered pixel without changing the bounds.
// Moving just the scissor must also erase any no-longer-covered pixels.
let private checkTransforms () =
    let pixels = Array.zeroCreate<uint32> 4
    let image = RectScene.image 2 1 [| red; green |]
    let root = RectScene.viewport 4 1
    let a = RectScene.create 2
    let b = RectScene.create 2
    let draw before after view =
        RectScene.clear after
        RectScene.add after 2147483640 0 30 1 white
        RectScene.drawImage after view image
        RectScene.repaint 4 1 paper before after (fun x _ w _ color ->
            for i = x to x + w - 1 do pixels.[i] <- color)
    let parent = RectScene.affine root 512 0 0 256 0 0
    draw b a parent
    let flipped = RectScene.affine parent -256 0 0 256 2 0
    draw a b flipped
    if pixels.[0] <> green || pixels.[1] <> green || pixels.[2] <> red || pixels.[3] <> red then 709
    else
        draw b a (RectScene.clip flipped 1 0 2 1)
        if pixels.[0] <> paper || pixels.[1] <> green || pixels.[2] <> red || pixels.[3] <> paper then 710
        else
            RectScene.clear b
            RectScene.add b -30 0 20 1 white
            RectScene.drawImage b (RectScene.clip flipped 1 0 2 1) image
            let struct (_, _, w, _) = RectScene.damage 4 1 a b
            if w <> 0 then 711 else 42

let private checkPdf () =
    let icons = PdfScene.create ()
    let output = Array.zeroCreate<int> (180 * 32)
    let canvas: AppCanvas.Canvas =
        { Width = 180; Height = 32
          Fill = fun x y w h rgb ->
              for row = y to y + h - 1 do
                  for col = x to x + w - 1 do output.[row * 180 + col] <- rgb
          Text = fun _ _ _ _ -> failwith "unexpected text" }
    let check page scale back forward minus plus =
        PdfScene.controls icons canvas page 2 scale
        let sample x = output.[16 * 180 + x]
        sample 13 = back && sample 74 = forward && sample 104 = minus && sample 168 = plus &&
        sample 5 = 0x34465D && output.[4 * 180 + 4] = 0x182538 && sample 40 = 0
    if not (check 1 2500 0x8290A1 0xFFFFFF 0x8290A1 0xFFFFFF) then 706
    elif not (check 2 40000 0xFFFFFF 0x8290A1 0xFFFFFF 0x8290A1) then 707
    else
        output.[16 * 180 + 13] <- 0
        if not (check 2 40000 0xFFFFFF 0x8290A1 0xFFFFFF 0x8290A1) then 708 else 42

let main () =
    let result = checkScene ()
    if result <> 42 then result
    else
        let transformed = checkTransforms ()
        if transformed = 42 then checkPdf () else transformed
