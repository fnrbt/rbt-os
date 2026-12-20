module WasmMono

// XRGB8888 -> raw PBM raster. Rows are byte-aligned, black = 1, MSB first.
// One private Wasm page holds RGB, the previous error row (plus a right
// sentinel), and one packed output row. No state survives an image.
let convert width height (pixels: int[]) =
    let maxWidth = 8192
    if width < 1 || width > maxWidth || height < 1 || int64 width * int64 height <> int64 pixels.Length then None
    else
        let page = Array.zeroCreate<byte> 65536
        let errors = 4 * maxWidth
        let output = errors + maxWidth + 1
        let stride = (width + 7) / 8
        let raster = Array.zeroCreate<byte> (stride * height)
        for x = 0 to width do page.[errors + x] <- 128uy
        let mutable y = 0
        let mutable ok = true
        while ok && y < height do
            let row = y * width
            for x = 0 to width - 1 do
                let rgb = pixels.[row + x]
                let p = 4 * x
                page.[p] <- byte rgb
                page.[p + 1] <- byte (rgb >>> 8)
                page.[p + 2] <- byte (rgb >>> 16)
            match WasmDither.run page (int64 width) with
            | Some count when count = int64 stride ->
                Array.blit page output raster (y * stride) stride
                y <- y + 1
            | _ -> ok <- false
        if ok then Some raster else None
