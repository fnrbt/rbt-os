module PdfApp

open AppCanvas
open PdfNavigation

// The packer renders at two pixels per PDF point. Project the scanline
// spans onto the current viewport, accumulating fractional pixel coverage
// so small type survives Fit Page. Only visible rows need to be decoded.
let private indexRows (page: PdfPages.Page) =
    let rows = Array.zeroCreate<int> (page.Height + 1)
    let mutable y = 0
    for i = 0 to page.Runs.Length - 1 do
        if int page.Runs.[i] = 126 then
            if y >= page.Height then failwith "PDF pack excess rows"
            y <- y + 1
            rows.[y] <- i + 1
    if y <> page.Height then failwith "PDF pack missing rows"
    rows

let private project (page: PdfPages.Page) (rows: int[]) (ink: int[]) row weight width left right =
    let unitX = page.Width
    let mutable x = -left * unitX
    let mutable i = rows.[row]
    let stop = rows.[row + 1] - 1
    let mutable touched = false
    while i < stop && x < right * unitX do
        let c = int page.Runs.[i]
        let n = if c < 92 then c - 35 else c - 36
        if n >= 80 then x <- x + (n - 79) * 10 * width
        else
            let x0 = x + (n / 8) * width
            x <- x0 + (1 + n % 8) * width
            let mutable a = max 0 x0
            let b = min x (right * unitX)
            while a < b do
                let k = a / unitX
                let next = min b ((k + 1) * unitX)
                ink.[k] <- ink.[k] + (next - a) * weight
                touched <- true
                a <- next
        i <- i + 1
    touched

let private draw (canvas: Canvas) (page: PdfPages.Page) rows (ink: int[]) x y w h =
    let left = max 0 (-x)
    let right = min canvas.Width (x + w) - (x + left)
    let area = page.Width * page.Height
    for dy = max 32 y to min canvas.Height (y + h) - 1 do
        let top = (dy - y) * page.Height
        let bottom = top + page.Height
        let mutable touched = false
        for row = top / h to (bottom - 1) / h do
            let weight = min bottom ((row + 1) * h) - max top (row * h)
            if project page rows ink row weight w left right then touched <- true
        if touched then
            let mutable start = 0
            let mutable shade = 0
            for k = 0 to right do
                let amount = if k = right then 0 else (ink.[k] * 15 + area / 2) / area
                if k < right then ink.[k] <- 0
                if amount <> shade then
                    if shade <> 0 then
                        canvas.Fill (x + left + start) dy (k - start) 1 ((15 - shade) * 0x111111)
                    start <- k
                    shade <- amount

let private digit n =
    match n with
    | 0 -> "0" | 1 -> "1" | 2 -> "2" | 3 -> "3" | 4 -> "4"
    | 5 -> "5" | 6 -> "6" | 7 -> "7" | 8 -> "8" | _ -> "9"

let private toolbar (canvas: Canvas) page count label scale fit =
    canvas.Fill 0 0 canvas.Width 32 0x182538
    let button x w (text: string) active enabled =
        let bg = if active then 0x176DA9 else 0x34465D
        canvas.Fill x 4 w 24 bg
        canvas.Text (x + (w - text.Length * 8) / 2) 8 (if enabled then 0xFFFFFF else 0x8290A1) text
    button 4 24 "<" false (page > 1)
    canvas.Text 32 8 0xFFFFFF label
    button 60 24 ">" false (page < count)
    button 92 24 "-" false (scale > 2500)
    let percent = scale / 100
    if percent >= 100 then canvas.Text 120 8 0xFFFFFF (digit (percent / 100))
    if percent >= 10 then canvas.Text 128 8 0xFFFFFF (digit (percent / 10 % 10))
    canvas.Text 136 8 0xFFFFFF (digit (percent % 10))
    canvas.Text 144 8 0xFFFFFF "%"
    button 156 24 "+" false (scale < 40000)
    button 188 48 "Width" (fit = 1) true
    button 240 40 "Page" (fit = 2) true
    if canvas.Width >= 296 + PdfPages.filename.Length * 8 then
        canvas.Text (canvas.Width - 8 - PdfPages.filename.Length * 8) 8 0xB9C9DC PdfPages.filename

// Keep the point under the centre of the visible paper when zooming.
let private zoomOrigin extent viewport offset scale next =
    let visible = min viewport (extent * scale / 20000)
    max 0 (((offset * 2 + visible) * next / scale - viewport) / 2)

let create (pages: PdfPages.Page[]) : App =
    let rows = Array.map indexRows pages
    let mutable page = 1
    let mutable fit = 2
    let mutable scale = 10000
    let mutable panX = 0
    let mutable panY = 0
    let mutable maxX = 0
    let mutable maxY = 0
    let mutable vw = 0
    let mutable vh = 0
    let mutable ink = Array.zeroCreate<int> 0
    let mutable down = false
    let mutable dragging = false
    let mutable lastX = 0
    let mutable lastY = 0
    let mutable store = None

    // Fit modes recompute the scale for the new window, while a manual
    // zoom is remembered in the same hundredths of a percent as the UI.
    let attach (target: Store) =
        store <- Some target
        target.Load (fun source ->
            if source.Size <> 16 || source.Word 0 <> PdfPages.size then false
            else
                let savedPage = source.Word 4
                let mode = source.Word 8
                let zoom = source.Word 12
                if savedPage < 1 || savedPage > pages.Length || mode < 0 || mode > 2 ||
                   (if mode = 0 then zoom < 2500 || zoom > 40000 else zoom <> 0) then false
                else
                    page <- savedPage
                    fit <- mode
                    if fit = 0 then scale <- zoom
                    true) |> ignore

    let save () =
        match store with
        | None -> ()
        | Some target ->
            target.Save 16 (fun dest ->
                dest.Word 0 PdfPages.size
                dest.Word 4 page
                dest.Word 8 fit
                dest.Word 12 (if fit = 0 then scale else 0)) |> ignore

    let pan x y =
        let nx = max 0 (min maxX x)
        let ny = max 0 (min maxY y)
        let changed = nx <> panX || ny <> panY
        panX <- nx
        panY <- ny
        changed

    let paint (canvas: Canvas) =
        let p = pages.[page - 1]
        vw <- max 1 (canvas.Width - 16)
        vh <- max 1 (canvas.Height - 48)
        if fit <> 0 then
            let widthScale = (vw * 20000 + p.Width - 1) / p.Width
            scale <- if fit = 1 then widthScale else min widthScale ((vh * 20000 + p.Height - 1) / p.Height)
        let w = max 1 (p.Width * scale / 20000)
        let h = max 1 (p.Height * scale / 20000)
        maxX <- max 0 (w - vw)
        maxY <- max 0 (h - vh)
        pan panX panY |> ignore
        let x = 8 + max 0 ((vw - w) / 2) - panX
        let y = 40 + max 0 ((vh - h) / 2) - panY
        canvas.Fill 0 32 canvas.Width (canvas.Height - 32) 0x526174
        canvas.Fill (x + 3) (y + 3) w h 0x334257
        canvas.Fill x y w h 0xFFFFFF
        if ink.Length < canvas.Width then ink <- Array.zeroCreate<int> canvas.Width
        draw canvas p rows.[page - 1] ink x y w h
        toolbar canvas page pages.Length p.Label scale fit

    let command action =
        match action with
        | Turn delta ->
            let target = turn pages.Length page delta
            if page = target then false
            else
                page <- target
                pan 0 0 |> ignore
                save ()
                true
        | Zoom steps ->
            let next = zoom scale steps
            if next = scale then false
            else
                let p = pages.[page - 1]
                panX <- zoomOrigin p.Width vw panX scale next
                panY <- zoomOrigin p.Height vh panY scale next
                scale <- next
                fit <- 0
                save ()
                true
        | FitWidth | FitPage ->
            let mode = if action = FitWidth then 1 else 2
            if fit <> mode then
                fit <- mode
                save ()
            pan 0 0 |> ignore
            true
        | Unbound -> false

    let key code _ =
        match code with
        | 33 -> command FitPage
        | 103 -> pan panX (panY - 48)
        | 108 -> pan panX (panY + 48)
        | 102 -> pan panX 0
        | 107 -> pan panX maxY
        | _ -> command (shortcut code)

    let pointer x y pressed =
        let first = pressed && not down
        let dx = lastX - x
        let dy = lastY - y
        lastX <- x
        lastY <- y
        down <- pressed
        if not pressed then dragging <- false; false
        elif first then
            dragging <- y >= 32
            if y < 4 || y >= 28 then false
            elif x >= 4 && x < 28 then command (Turn -1)
            elif x >= 60 && x < 84 then command (Turn 1)
            elif x >= 92 && x < 116 then command (Zoom -1)
            elif x >= 156 && x < 180 then command (Zoom 1)
            elif x >= 188 && x < 236 then command FitWidth
            elif x >= 240 && x < 280 then command FitPage
            else false
        elif dragging then pan (panX + dx) (panY + dy)
        else false

    { Attach = attach; Paint = paint; Key = key; Pointer = pointer }
