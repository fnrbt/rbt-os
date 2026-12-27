module SceneChecks

// Exercise the same decoded scene and alternating backing buffers on rbtc and
// .NET. The reference image comes from the tile's CSS, not the op decoder.
let check startsRight (frames: byte[][]) =
    let slots = Array.init 4 (fun _ -> Array.zeroCreate<uint32> 64000)
    let display = BrowserPaint.create slots.Length
    let mutable front = 1
    let mutable failure = 0
    for i = 0 to 6 do
        let mutable saved = 0
        let mutable presented = 0
        let mutable writes = 0
        let persist () = saved <- saved + 1; true
        let present (struct (x, y, w, h)) paint =
            presented <- presented + 1
            let correct =
                if i = 0 then x = 0 && y = 0 && w = 320 && h = 200
                elif i = 4 || i = 6 then x = 80 && y = 80 && w = 160 && h = 40
                else x = 40 && y = 60 && w = 240 && h = 80
            if not correct then failure <- 100 + i
            // Reuse the original pair, then paint two new slots while
            // earlier grants are still held and return to a released slot.
            front <- if i = 4 then 2 elif i = 5 then 3 elif i = 6 then 1 else 1 - front
            let pixels = slots.[front]
            paint front (fun l t dw dh color ->
                writes <- writes + dw * dh
                for row = t to t + dh - 1 do
                    for col = l to l + dw - 1 do
                        let index = row * 320 + col
                        pixels.[index] <- Rbt.Renderer.PixelRaster.blend color pixels.[index])
        let data = frames.[i]
        if not (BrowserPaint.update display data data.Length persist present) then failure <- 200 + i
        elif saved <> 1 || presented <> (if i = 1 then 0 else 1) then failure <- 300 + i
        elif (i = 1 || i = 3) && writes <> 0 then failure <- 400 + i
        elif i = 6 && writes >= 64000 then failure <- 500 + i
        let right = startsRight <> (i = 2 || i >= 5)
        let tileX = if right then 200 else 40
        let pixels = slots.[front]
        for y = 0 to 199 do
            for x = 0 to 319 do
                let tile = x >= tileX && x < tileX + 80 && y >= 60 && y < 140
                let shaded = (i = 4 || i = 5) && x >= 80 && x < 240 && y >= 80 && y < 120
                let expected =
                    if not tile then (if shaded then 0xFF0A111Cu else 0xFF142338u)
                    elif right then (if shaded then 0xFF7F4824u else 0xFFFF9048u)
                    else (if shaded then 0xFF1C6A58u else 0xFF39D5B0u)
                if pixels.[y * 320 + x] <> expected && failure = 0 then failure <- 600 + i
    if failure = 0 then 42 else failure
