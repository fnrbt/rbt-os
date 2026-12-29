// Freestanding too: rbtc --run --entry main ../rbt-renderer/{PixelRaster,RectScene}.fs \
//     lib/graphics/app_canvas.fs user/apps/PdfScene.fs scripts/RetainedSceneChecks.fs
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
                            // Each edge moves half a pixel per row: across the
                            // left half of its pixel, then across the right.
                            let edge = row / 2
                            let expected =
                                if row < 2 || row >= 8 || col < 2 || col < edge || col > edge + 4 then paper
                                elif col > edge && col < edge + 4 then red
                                elif (col = edge) = (row % 2 = 0) then 0xFFBF0000u // 3/4
                                else 0xFF400000u // 1/4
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

// A pixel on a transformed edge is composited once, at its own coverage. The
// interior of a translucent shape must show no seams between scanline runs.
let private checkTriangle () =
    let pixels = Array.zeroCreate<uint32> 64
    let before = RectScene.create 1
    let after = RectScene.create 1
    let view = RectScene.affine (RectScene.viewport 8 8) 0 512 -512 0 8 0
    let triangle = RectScene.path [| [| 0;0; 4;0; 0;4 |] |]
    RectScene.clear after
    // Doubled and turned by 90 degrees: (8,0), (8,8), (0,0).
    RectScene.fillPath after view triangle 0x80000080u
    RectScene.repaint 8 8 white before after (fun l t w h color ->
        for y = t to t + h - 1 do
            for x = l to l + w - 1 do
                pixels.[y * 8 + x] <- PixelRaster.blend color pixels.[y * 8 + x])
    let mutable ok = true
    for y = 0 to 7 do
        for x = 0 to 7 do
            let expected = if x > y then 0xFF7F7FFFu elif x = y then 0xFFBFBFFFu else white
            if pixels.[y * 8 + x] <> expected then ok <- false
    if ok then 42 else 712

let private checkLines () =
    let cover = Array.zeroCreate<byte> (16 * 16)
    // Counts: calls, then repeated, empty or out-of-bounds deposits.
    let counts = Array.zeroCreate<int> 2
    let draw x0 y0 x1 y1 width =
        for i = 0 to cover.Length - 1 do cover.[i] <- 0uy
        counts.[0] <- 0
        PixelRaster.lineAA x0 y0 x1 y1 width (fun x y coverage ->
            counts.[0] <- counts.[0] + 1
            if x < 0 || y < 0 || x >= 16 || y >= 16 || coverage = 0uy || cover.[y * 16 + x] <> 0uy then
                counts.[1] <- counts.[1] + 1
            else cover.[y * 16 + x] <- coverage)
    let crisp x y w h =
        let mutable ok = counts.[0] = w * h
        for row = y to y + h - 1 do
            for col = x to x + w - 1 do
                if cover.[row * 16 + col] <> 255uy then ok <- false
        ok
    // Aligned lines are solid to both end pixels, in either direction. Even
    // widths lean towards the origin rather than blurring both sides.
    let aligned x0 y0 x1 y1 width x y w h =
        draw x0 y0 x1 y1 width
        let forward = crisp x y w h
        draw x1 y1 x0 y0 width
        forward && crisp x y w h
    // Butt ends reach half a pixel beyond both endpoints, so the total is
    // width * (length + 1), here in 1/255 pixels. Reversal changes nothing.
    let sloped x0 y0 x1 y1 width area =
        draw x0 y0 x1 y1 width
        let forward = Array.copy cover
        let mutable total = 0
        for i = 0 to forward.Length - 1 do total <- total + int forward.[i]
        draw x1 y1 x0 y0 width
        let mutable same = true
        for i = 0 to forward.Length - 1 do
            if forward.[i] <> cover.[i] then same <- false
        same && abs (total - area) <= 128
    if PixelRaster.tint 0x80402010u 128uy <> 0x40201008u || PixelRaster.tint red 0uy <> 0u ||
       PixelRaster.tint red 255uy <> red then 713
    elif not (aligned 3 5 9 5 1 3 5 7 1 && aligned 3 5 9 5 2 3 4 7 2 && aligned 3 5 9 5 3 3 4 7 3) then 714
    elif not (aligned 5 3 5 9 1 5 3 1 7 && aligned 5 3 5 9 2 4 3 2 7 && aligned 5 3 5 9 3 4 3 3 7) then 715
    elif not (aligned 6 6 6 6 1 6 6 1 1 && aligned 6 6 6 6 2 5 5 2 2) then 716
    else
        draw 3 3 9 9 0
        if counts.[0] <> 0 then 717
        // Lengths 3 sqrt 5 and 5; both major axes and both signs of slope.
        elif not (sloped 4 5 10 8 2 3931 && sloped 5 10 8 4 2 3931 && sloped 4 9 8 6 3 4590) then 718
        else
            draw 3 3 7 7 1
            // Inside a 1px diagonal: two clipped corners, and the pieces of
            // them which fall in the neighbouring pixels.
            if cover.[5 * 16 + 5] <> 233uy || cover.[6 * 16 + 5] <> 64uy || cover.[5 * 16 + 6] <> 64uy then 719
            elif counts.[1] <> 0 then 720
            else 42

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
        if transformed <> 42 then transformed
        else
            let triangle = checkTriangle ()
            if triangle <> 42 then triangle
            else
                let lines = checkLines ()
                if lines = 42 then checkPdf () else lines
