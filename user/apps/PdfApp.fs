module PdfApp

open AppCanvas
open PdfNavigation
open Rbt.Stdlib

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

type private Position = { Page: int; Fit: int; Zoom: int; X: int; Y: int }

// Store fractions of the scrollable range, not pixels in a particular
// window. Reopening in a different viewport still reaches the same edge.
let private fraction n range = if range <= 0 then 0 else (n * 10000 + range / 2) / range
let private offset n range = (n * range + 5000) / 10000

let private valid count pos =
    pos.Page >= 1 && pos.Page <= count && pos.Fit >= 0 && pos.Fit <= 2 &&
    (if pos.Fit = 0 then pos.Zoom >= 2500 && pos.Zoom <= 40000 else pos.Zoom = 0) &&
    pos.X >= 0 && pos.X <= 10000 && pos.Y >= 0 && pos.Y <= 10000

let private toolbar controls (canvas: Canvas) page count label scale fit mark prompt invalid unsaved =
    canvas.Fill 0 0 canvas.Width 32 0x182538
    let button x w (text: string) active enabled =
        let bg = if active then 0x176DA9 else 0x34465D
        canvas.Fill x 4 w 24 bg
        canvas.Text (x + (w - text.Length * 8) / 2) 8 (if enabled then 0xFFFFFF else 0x8290A1) text
    PdfScene.controls controls canvas page count scale
    canvas.Text 32 8 0xFFFFFF label
    let percent = scale / 100
    if percent >= 100 then canvas.Text 120 8 0xFFFFFF (digit (percent / 100))
    if percent >= 10 then canvas.Text 128 8 0xFFFFFF (digit (percent / 10 % 10))
    canvas.Text 136 8 0xFFFFFF (digit (percent % 10))
    canvas.Text 144 8 0xFFFFFF "%"
    button 188 48 "Width" (fit = 1) true
    button 240 40 "Page" (fit = 2) true
    if canvas.Width >= 384 then
        button 288 48 "B Mark" (mark = page) true
        button 340 40 "Jump" false (mark > 0)
    if unsaved then canvas.Text 388 8 0xFFAA82 "Unsaved"
    elif canvas.Width >= 396 + PdfPages.filename.Length * 8 then
        canvas.Text (canvas.Width - 8 - PdfPages.filename.Length * 8) 8 0xB9C9DC PdfPages.filename
    elif canvas.Width >= 460 then canvas.Text 388 8 0xB9C9DC "G To page"
    match prompt with
    | Some text ->
        canvas.Fill 4 4 276 24 0x34465D
        canvas.Text 12 8 0xFFFFFF "Page:"
        canvas.Text 60 8 0xFFFFFF text
        canvas.Text 152 8 (if invalid then 0xFFAA82 else 0xB9C9DC) (if invalid then "Out of range" else "Enter / Esc")
    | None -> ()

// Keep the point under the centre of the visible paper when zooming.
let private zoomOrigin extent viewport offset scale next =
    let visible = min viewport (extent * scale / 20000)
    max 0 (((offset * 2 + visible) * next / scale - viewport) / 2)

let create (pages: PdfPages.Page[]) : App =
    let rows = Array.map indexRows pages
    let controls = PdfScene.create ()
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
    let mutable mark: Position option = None
    let mutable pending: Position option = None
    let mutable prompt: string option = None
    let mutable invalid = false
    let mutable moved = false
    let mutable unsaved = false

    let position () =
        match pending with
        | Some pos -> pos
        | None ->
            { Page = page; Fit = fit; Zoom = (if fit = 0 then scale else 0)
              X = fraction panX maxX; Y = fraction panY maxY }

    let restore pos =
        page <- pos.Page
        fit <- pos.Fit
        if fit = 0 then scale <- pos.Zoom
        pending <- Some pos

    // Fit modes recompute the scale for the new window, while a manual
    // zoom is remembered in the same hundredths of a percent as the UI.
    let attach (target: Store) =
        store <- Some target
        target.Load (fun source ->
            // The original 16-byte record has no pan or bookmark.
            if (source.Size <> 16 && source.Size <> 24 && source.Size <> 44) || source.Word 0 <> PdfPages.size then false
            else
                let read at =
                    { Page = source.Word at; Fit = source.Word (at + 4); Zoom = source.Word (at + 8)
                      X = (if source.Size = 16 then 0 else source.Word (at + 12))
                      Y = (if source.Size = 16 then 0 else source.Word (at + 16)) }
                let current = read 4
                let bookmark = if source.Size = 44 then Some (read 24) else None
                let ok = valid pages.Length current && (match bookmark with Some b -> valid pages.Length b | None -> true)
                if ok then
                    restore current
                    mark <- bookmark
                ok) |> ignore

    let save () =
        match store with
        | None -> ()
        | Some target ->
            let ok = target.Save (if mark.IsSome then 44 else 24) (fun dest ->
                let write at pos =
                    dest.Word at pos.Page
                    dest.Word (at + 4) pos.Fit
                    dest.Word (at + 8) pos.Zoom
                    dest.Word (at + 12) pos.X
                    dest.Word (at + 16) pos.Y
                dest.Word 0 PdfPages.size
                write 4 (position ())
                match mark with Some b -> write 24 b | None -> ())
            unsaved <- not ok

    let pan x y =
        let nx = max 0 (min maxX x)
        let ny = max 0 (min maxY y)
        let changed = nx <> panX || ny <> panY
        panX <- nx
        panY <- ny
        changed

    let paint (canvas: Canvas) =
        let p = pages.[page - 1]
        let width = max 1 (canvas.Width - 16)
        let height = max 1 (canvas.Height - 48)
        if (width <> vw || height <> vh) && pending.IsNone && (panX <> 0 || panY <> 0) then
            pending <- Some (position ())
        vw <- width
        vh <- height
        if fit <> 0 then
            let widthScale = (vw * 20000 + p.Width - 1) / p.Width
            scale <- if fit = 1 then widthScale else min widthScale ((vh * 20000 + p.Height - 1) / p.Height)
        let w = max 1 (p.Width * scale / 20000)
        let h = max 1 (p.Height * scale / 20000)
        maxX <- max 0 (w - vw)
        maxY <- max 0 (h - vh)
        match pending with
        | Some pos ->
            panX <- offset pos.X maxX
            panY <- offset pos.Y maxY
            pending <- None
        | None -> pan panX panY |> ignore
        let x = 8 + max 0 ((vw - w) / 2) - panX
        let y = 40 + max 0 ((vh - h) / 2) - panY
        canvas.Fill 0 32 canvas.Width (canvas.Height - 32) 0x526174
        canvas.Fill (x + 3) (y + 3) w h 0x334257
        canvas.Fill x y w h 0xFFFFFF
        if ink.Length < canvas.Width then ink <- Array.zeroCreate<int> canvas.Width
        draw canvas p rows.[page - 1] ink x y w h
        let marked = match mark with Some b -> b.Page | None -> 0
        toolbar controls canvas page pages.Length p.Label scale fit marked prompt invalid unsaved

    let command action =
        match action with
        | Turn delta ->
            let target = turn pages.Length page delta
            if page = target then false
            else
                page <- target
                pending <- None
                pan 0 0 |> ignore
                save ()
                true
        | Zoom steps ->
            let next = zoom scale steps
            if next = scale then false
            else
                let p = pages.[page - 1]
                pending <- None
                maxX <- max 0 (p.Width * next / 20000 - vw)
                maxY <- max 0 (p.Height * next / 20000 - vh)
                pan (zoomOrigin p.Width vw panX scale next) (zoomOrigin p.Height vh panY scale next) |> ignore
                scale <- next
                fit <- 0
                save ()
                true
        | FitWidth | FitPage ->
            let mode = if action = FitWidth then 1 else 2
            pending <- None
            let changed = pan 0 0
            if fit <> mode || changed then
                fit <- mode
                save ()
            true
        | Unbound -> false

    let bookmark () =
        mark <- match mark with Some b when b.Page = page -> None | _ -> Some (position ())
        save ()
        true

    let jump () =
        match mark with
        | Some b -> restore b; save (); true
        | None -> false

    let goTo () =
        prompt <- Some ""
        invalid <- false
        true

    let scroll y =
        if pan panX y then save (); true else false

    let key code mods =
        match prompt with
        | Some text ->
            invalid <- false
            if code = 1 then prompt <- None
            elif code = 14 then prompt <- Some (text.Substring(0, max 0 (text.Length - 1)))
            elif code >= 2 && code <= 11 && text.Length < 10 then prompt <- Some (text + digit ((code - 1) % 10))
            elif code = 28 then
                match Text.tryDecimal text with
                | Some n when n >= 1 && n <= pages.Length ->
                    prompt <- None
                    command (Turn (n - page)) |> ignore
                | _ -> invalid <- true
            true
        | None ->
            match code with
            | 34 -> goTo ()
            | 48 -> bookmark ()
            | 36 -> jump ()
            | 31 when mods &&& 0x11 <> 0 -> save (); true
            | 33 -> command FitPage
            | 103 -> scroll (panY - 48)
            | 108 -> scroll (panY + 48)
            | 102 when mods &&& 0x11 <> 0 -> command (Turn (1 - page))
            | 107 when mods &&& 0x11 <> 0 -> command (Turn (pages.Length - page))
            | 102 -> scroll 0
            | 107 -> scroll maxY
            | _ -> command (shortcut code)

    let pointer x y pressed =
        let first = pressed && not down
        let dx = lastX - x
        let dy = lastY - y
        lastX <- x
        lastY <- y
        down <- pressed
        if not pressed then
            let finalMove = dragging && pan (panX + dx) (panY + dy)
            dragging <- false
            if moved || finalMove then
                moved <- false
                let previous = unsaved
                save ()
                finalMove || previous <> unsaved
            else false
        elif first && prompt.IsSome then prompt <- None; true
        elif first then
            dragging <- y >= 32
            if y < 4 || y >= 28 then false
            elif x >= 4 && x < 28 then command (Turn -1)
            elif x >= 28 && x < 60 then goTo ()
            elif x >= 60 && x < 84 then command (Turn 1)
            elif x >= 92 && x < 116 then command (Zoom -1)
            elif x >= 156 && x < 180 then command (Zoom 1)
            elif x >= 188 && x < 236 then command FitWidth
            elif x >= 240 && x < 280 then command FitPage
            elif vw >= 368 && x >= 288 && x < 336 then bookmark ()
            elif vw >= 368 && x >= 340 && x < 380 then jump ()
            elif vw >= 444 && vw < 380 + PdfPages.filename.Length * 8 && x >= 388 && x < 460 && not unsaved then goTo ()
            else false
        elif dragging then
            let changed = pan (panX + dx) (panY + dy)
            moved <- moved || changed
            changed
        else false

    { Attach = attach; Paint = paint; Key = key; Pointer = pointer }
