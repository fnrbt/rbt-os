// Browser.VmWire.writeDrawOps -> Rbt.Renderer commands. The native worker
// owns neither a framebuffer nor pointers into the host. Finish decoding and
// resolving every asset before replacing the last good content frame.
module WebPaint

open Rbt.Stdlib
open Rbt.Stdlib.Trig
open Rbt.Renderer
open WebPaintPath

let width = 800
let height = 500

type Display =
    { Regular: Text.FontData
      Bold: Text.FontData
      Fonts: WebFont.Registry
      Frame: Framebuffer
      mutable Background: Color
      mutable HasFullFrame: bool
      mutable LastScrollX: float
      mutable LastScrollY: float
      mutable LastDocEpoch: int
      mutable CurrentDocEpoch: int }

let create () =
    { Regular = NotoSans.regular (); Bold = NotoSans.bold (); Fonts = WebFont.create ()
      Frame = Framebuffer.create width height Color.white; Background = Color.white
      HasFullFrame = false; LastScrollX = -1.0; LastScrollY = -1.0
      LastDocEpoch = -1; CurrentDocEpoch = 0 }

let invalidateFrame (display: Display) =
    display.HasFullFrame <- false

let setDocument (display: Display) (docEpoch: int) =
    if display.CurrentDocEpoch <> docEpoch then
        display.CurrentDocEpoch <- docEpoch
        display.HasFullFrame <- false

let nextDocument (display: Display) =
    display.CurrentDocEpoch <- display.CurrentDocEpoch + 1
    display.HasFullFrame <- false

let fontQuery display request size reply =
    WebPaintFonts.query display.Regular display.Bold request size reply

let registerFont display data = WebFont.register display.Fonts data

type private Reader =
    { Data: byte[]; End: int; mutable Pos: int; mutable Valid: bool; mutable IsDamagePatch: bool
      mutable Ops: int; mutable Glyphs: int; mutable PatternPixels: int
      Display: Display; Image: int -> (int * int * Framebuffer) option }

let private reserve r length =
    if not r.Valid || length < 0 || length > r.End - r.Pos then
        r.Valid <- false
        -1
    else
        let start = r.Pos
        r.Pos <- start + length
        start

let private octet r =
    let p = reserve r 1
    if p < 0 then 0 else int r.Data.[p]

let private flag r =
    let value = octet r
    if value > 1 then r.Valid <- false
    value = 1

let private integer r =
    let p = reserve r 4
    if p < 0 then 0 else BitConverter.ToInt32(r.Data, p)

let private length r stride limit =
    let n = integer r
    if n >= 0 && n <= limit && n <= (r.End - r.Pos) / stride then n
    else r.Valid <- false; 0

let private bounded r lo hi value =
    if value >= lo && value <= hi then value
    else r.Valid <- false; 0.0

let private number r =
    let p = reserve r 8
    if p < 0 then 0.0
    else bounded r -1048576.0 1048576.0 (System.BitConverter.Int64BitsToDouble(BitConverter.ToInt64(r.Data, p)))

let private size r = bounded r 0.0 1048576.0 (number r)
let private fontSize r = bounded r 0.0 512.0 (number r)
let private blur r = bounded r 0.0 128.0 (number r)
let private optional r = if flag r then Some (number r) else None
let private radius r = if flag r then Some (size r * 1.0<px>) else None
let private point r = vec2 (number r) (number r)
let private box r = rect (number r) (number r) (size r) (size r)
let private color r = Color.rgba (byte (octet r)) (byte (octet r)) (byte (octet r)) (byte (octet r))
let private rule r = if flag r then EvenOdd else NonZero
let private spread r = if flag r then Repeat else Pad

let private unitAt (data: byte[]) p = int data.[p] ||| (int data.[p+1] <<< 8)

let private text r =
    let n = length r 2 65536
    let p = reserve r (n * 2)
    if p < 0 || n = 0 then ""
    else
        let chars = Array.zeroCreate<char> n
        for i = 0 to n - 1 do chars.[i] <- char (unitAt r.Data (p + 2*i))
        System.String(chars)

let private skipText r = reserve r (length r 2 1048576 * 2) |> ignore

let private path r =
    match WebPaintPath.parse (text r) with
    | Some segments -> segments
    | None -> r.Valid <- false; []

let private matrix r : Matrix3x2 =
    { M11 = number r; M12 = number r; M21 = number r; M22 = number r; DX = number r; DY = number r }

let private checkTransform r (m: Matrix3x2) =
    if not (abs m.M11 <= 256.0 && abs m.M12 <= 256.0 && abs m.M21 <= 256.0 && abs m.M22 <= 256.0 &&
            abs m.DX <= 16777216.0 && abs m.DY <= 16777216.0) then r.Valid <- false

let private sticky r sx sy =
    let b = box r
    let left = optional r
    let right = optional r
    let top = optional r
    let bottom = optional r
    let parent = if flag r then Some (box r) else None
    let port = box r
    let dx =
        match left, right with
        | Some l, _ ->
            let shift = max 0.0 (float (port.Pos.X - b.Pos.X) + l + sx)
            match parent with
            | Some p -> min shift (max 0.0 (float (p.Pos.X + p.Size.X - b.Pos.X - b.Size.X)))
            | None -> shift
        | _, Some edge ->
            let shift = min 0.0 (float (port.Pos.X + port.Size.X - b.Pos.X - b.Size.X) - edge + sx)
            match parent with
            | Some p -> max shift (min 0.0 (float (p.Pos.X - b.Pos.X)))
            | None -> shift
        | _ -> 0.0
    let dy =
        match top, bottom with
        | Some t, _ ->
            let shift = max 0.0 (float (port.Pos.Y - b.Pos.Y) + t + sy)
            match parent with
            | Some p -> min shift (max 0.0 (float (p.Pos.Y + p.Size.Y - b.Pos.Y - b.Size.Y)))
            | None -> shift
        | _, Some edge -> min 0.0 (float (port.Pos.Y + port.Size.Y - b.Pos.Y - b.Size.Y) - edge + sy)
        | _ -> 0.0
    if abs dx > 0.5 || abs dy > 0.5 then Matrix3x2.translate dx dy else Matrix3x2.identity

let private outline (b: Rect) radius =
    match radius with
    | Some cr when cr > 0.0<px> -> Raster.roundedRectPath b cr
    | _ ->
        let far = { X = b.Pos.X + b.Size.X; Y = b.Pos.Y + b.Size.Y }
        [ MoveTo b.Pos; LineTo { b.Pos with X = far.X }; LineTo far; LineTo { b.Pos with Y = far.Y }; Close ]

let private alpha opacity (c: Color) =
    if opacity = 1.0 then c else { c with A = byte (float c.A * opacity) }

let private stops r opacity =
    let n = length r 12 1024
    let mutable values = []
    for _ = 1 to n do
        let stop = { Offset = number r; StopColor = alpha opacity (color r) }
        values <- stop :: values
    List.rev values

let private gradient r tag opacity =
    let b = box r
    let x, y = float b.Pos.X, float b.Pos.Y
    let w, h = float b.Size.X, float b.Size.Y
    let first = number r
    let second = if tag <> 44 then number r else 0.0
    let third = if tag <> 44 then number r else 0.0
    let fourth = if tag = 45 then number r else 0.0
    let colors = stops r opacity
    let shape = outline b (radius r)
    let mode = spread r
    let paint =
        if tag = 44 then
            let angle = radians first
            let dx, dy = sin angle, -cos angle
            let half = (abs (w * dx) + abs (h * dy)) * 0.5
            let cx, cy = x + w * 0.5, y + h * 0.5
            LinearGradient(vec2 (cx - dx*half) (cy - dy*half), vec2 (cx + dx*half) (cy + dy*half), colors, mode)
        elif tag = 45 then RadialGradient(vec2 first second, max 0.0 third * 1.0<px>, colors, mode)
        else ConicGradient(vec2 (x + w*second/100.0) (y + h*third/100.0), radians (first-90.0), colors, mode)
    if tag = 45 && third > 0.0 && fourth > 0.0 && abs (third-fourth) >= 0.01 && w > 0.0 && h > 0.0 then
        let gw = min 256 (max 2 (int (ceil w)))
        let gh = min 256 (max 2 (int (ceil h)))
        r.PatternPixels <- r.PatternPixels - gw*gh
        if r.PatternPixels < 0 then r.Valid <- false
        if r.Valid then
            let sorted = colors |> List.sortBy (fun stop -> stop.Offset) |> Array.ofList
            let pixels = Array.zeroCreate<uint32> (gw*gh)
            for py = 0 to gh-1 do
                let v = (y + (float py + 0.5)*h/float gh - second) / fourth
                for px = 0 to gw-1 do
                    let u = (x + (float px + 0.5)*w/float gw - first) / third
                    let t = Raster.applySpread mode (sqrt (u*u + v*v))
                    pixels.[py*gw+px] <- Raster.sampleGradientStopsSortedPremul sorted t
            let image = Framebuffer.ofArray pixels gw gh
            Clip(shape, NonZero, [DrawImage(image, rect 0.0 0.0 (float gw) (float gh), b, true)])
        else FillPath(shape, paint, NonZero)
    else FillPath(shape, paint, NonZero)

let private filters r =
    let count = length r 9 32
    let mutable items = []
    for _ = 1 to count do
        let tag = octet r
        let v = number r
        let filter =
            match tag with
            | 0 -> Grayscale v | 1 -> Sepia v | 2 -> Brightness v | 3 -> Contrast v
            | 4 -> Saturate v | 5 -> Invert v | 6 -> OpacityFilter v
            | 7 -> Blur (int (bounded r 0.0 128.0 v)) | 8 -> HueRotate v
            | _ -> r.Valid <- false; Blur 0
        items <- filter :: items
    List.rev items

let private blendMode r =
    match text r with
    | "normal" -> Normal | "multiply" -> Multiply | "screen" -> Screen | "overlay" -> Overlay
    | "darken" -> Darken | "lighten" -> Lighten | "color-dodge" -> ColorDodge | "color-burn" -> ColorBurn
    | "hard-light" -> HardLight | "soft-light" -> SoftLight | "difference" -> Difference | "exclusion" -> Exclusion
    | "hue" -> Hue | "saturation" -> Saturation | "color" -> ColorMode | "luminosity" -> Luminosity
    | _ -> r.Valid <- false; Normal

// A luminance mask is supplied in premultiplied BGRA, so these channel
// contributions already include source alpha.
let private luminance _ _ (pixels: uint32[]) =
    for i = 0 to pixels.Length - 1 do
        let p = pixels.[i]
        let v = (54 * int (Pixel.r p) + 183 * int (Pixel.g p) + 19 * int (Pixel.b p) + 128) >>> 8
        pixels.[i] <- uint32 v <<< 24
    pixels

type private State =
    { Fill: Color; Stroke: Color; Style: StrokeStyle; Opacity: float
      Font: Text.FontData; Size: float; Transform: Matrix3x2; World: Matrix3x2 }

let private initial display =
    { Fill = Color.black; Stroke = Color.black; Opacity = 1.0
      Style = { Width = 1.0<px>; Cap = Butt; Join = Miter; Paint = Solid Color.black
                DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 }
      Font = display.Regular; Size = 16.0; Transform = Matrix3x2.identity; World = Matrix3x2.identity }

let private style state = { state.Style with Paint = Solid (alpha state.Opacity state.Stroke) }

let private glyphs r =
    let count = length r 18 r.Glyphs
    r.Glyphs <- r.Glyphs - count
    let ids = reserve r (count * 2)
    if integer r <> count then r.Valid <- false
    let positions = reserve r (count * 16)
    let face = integer r
    let size = fontSize r
    integer r |> ignore // weight is already resolved by the face handle
    flag r |> ignore
    let system = face = WebPaintFonts.regularId || face = WebPaintFonts.boldId
    let font =
        if system then
            if face = WebPaintFonts.boldId then r.Display.Bold else r.Display.Regular
        else
            match WebFont.face r.Display.Fonts face with
            | Some data -> data
            | None -> r.Valid <- false; r.Display.Regular
    let strike = if system then Some (WebPaintFonts.strike font) else None
    let limit =
        match strike with
        | Some pcf -> pcf.Metrics.Length + 1
        | None -> WebFont.glyphCount r.Display.Fonts face
    let glyphs = Array.zeroCreate<Text.PositionedGlyph> (if r.Valid then count else 0)
    if r.Valid then
        let finish = r.Pos
        r.Pos <- positions
        for i = 0 to count-1 do
            let id = unitAt r.Data (ids + 2*i)
            if id >= limit then r.Valid <- false
            let index = match strike with Some pcf -> WebPaintFonts.glyphId pcf id | None -> id
            let x = number r
            let y = number r
            glyphs.[i] <- { GlyphId = index; X = x; Y = y; XAdv = 0.0 }
        r.Pos <- finish
    let run: Text.GlyphRun = { Font = font; FontSize = size; Glyphs = glyphs }
    [run]

let private drawText r tag state =
    let mutable origin = vec2 0.0 0.0
    let runs =
        if tag = 35 || tag = 42 then
            let value = text r
            origin <- point r
            r.Glyphs <- r.Glyphs - value.Length
            if r.Glyphs < 0 then r.Valid <- false
            if r.Valid then Text.layout state.Font state.Size value else []
        else
            let runs = glyphs r
            if tag = 36 then skipText r
            runs
    if tag = 42 || tag = 43 then
        let offset = point r
        let blur = int (blur r)
        let shifted = { X = origin.X + offset.X; Y = origin.Y + offset.Y }
        let cmd = DrawGlyphs(shifted, runs, Solid (alpha state.Opacity (color r)))
        if blur > 0 then Filtered([Blur blur], [cmd]) else cmd
    else DrawGlyphs(origin, runs, Solid (alpha state.Opacity state.Fill))

let private image r tag opacity emit =
    let dst = box r
    let region = if tag = 40 then Some (box r) else None
    let w = integer r
    let h = integer r
    let handle = integer r
    if w <= 0 || h <= 0 || handle = 0 then r.Valid <- false
    if r.Valid then
        match r.Image handle with
        | Some (iw, ih, source) when iw = w && ih = h && source.W > 0 && source.H > 0 &&
                                    source.W <= source.Px.Length / source.H ->
            // VM source rectangles use intrinsic pixels. The decoder may
            // keep a reduced backing store to fit the tab's image budget.
            let src =
                match region with
                | None -> rect 0.0 0.0 (float source.W) (float source.H)
                | Some area ->
                    let sx, sy = float source.W / float w, float source.H / float h
                    rect (float area.Pos.X * sx) (float area.Pos.Y * sy) (float area.Size.X * sx) (float area.Size.Y * sy)
            let cmd = DrawImage(source, src, dst, tag <> 39)
            if opacity >= 1.0 then emit cmd
            elif opacity > 0.0 then emit (Filtered([OpacityFilter opacity], [cmd]))
        | _ -> r.Valid <- false

let private line r state emit =
    let a = point r
    let b = point r
    let pen = style state
    let simple p q = emit (StrokePath([MoveTo p; LineTo q], pen))
    match octet r with
    | 0 -> simple a b
    | 1 -> emit (StrokePath([MoveTo a; LineTo b], { pen with DashArray = [10.0<px>; 5.0<px>] }))
    | 2 -> emit (StrokePath([MoveTo a; LineTo b], { pen with DashArray = [2.0<px>; 3.0<px>] }))
    | 3 ->
        let shift = if abs (a.Y - b.Y) < 0.1<px> then vec2 0.0 (float pen.Width) else vec2 (float pen.Width) 0.0
        simple a b
        let shifted (p: Vec2) = { X = p.X + shift.X; Y = p.Y + shift.Y }
        simple (shifted a) (shifted b)
    | 4 ->
        if b.X - a.X > 16384.0<px> then r.Valid <- false
        let mutable x = a.X
        let mutable dy = -2.0<px>
        let mutable wave = [MoveTo a]
        while r.Valid && x < b.X do
            let cx = x + 1.5<px>
            x <- min b.X (x + 3.0<px>)
            wave <- QuadTo({ X = cx; Y = a.Y + dy }, { X = x; Y = a.Y }) :: wave
            dy <- -dy
        emit (StrokePath(List.rev wave, pen))
    | _ -> r.Valid <- false

let private figure r tag state =
    let b = box r
    let fill = alpha state.Opacity state.Fill
    match tag with
    | 17 -> FillRect(b, fill)
    | 18 -> StrokePath(outline b None, style state)
    | 19 -> FillRoundedRect(b, size r * 1.0<px>, fill)
    | 20 -> FillRoundedRect4(b, size r * 1.0<px>, size r * 1.0<px>, size r * 1.0<px>, size r * 1.0<px>, fill)
    | _ -> StrokeRoundedRect(b, size r * 1.0<px>, style state)

let private geometry r tag state =
    let segments =
        if tag <= 26 then
            let center = point r
            let rx = size r
            let ry = if tag >= 25 then size r else rx
            Raster.ellipsePath (float center.X) (float center.Y) rx ry
        else
            let n = length r 16 8192
            let mutable points = []
            for i = 1 to n do
                let op = if i = 1 then MoveTo (point r) else LineTo (point r)
                points <- op :: points
            if tag <> 29 && n > 0 then points <- Close :: points
            List.rev points
    if tag = 23 || tag = 25 || tag = 27 then FillPath(segments, Solid (alpha state.Opacity state.Fill), NonZero)
    else StrokePath(segments, style state)

let private pathPaint r tag state =
    let segments = path r
    if tag = 34 then StrokePath(segments, style state)
    else
        let fillRule = rule r
        let paint =
            match tag with
            | 31 -> LinearGradient(point r, point r, stops r state.Opacity, spread r)
            | 32 -> FocalRadialGradient(point r, size r * 1.0<px>, point r, stops r state.Opacity, spread r)
            | 33 ->
                let angle = radians (number r - 90.0)
                ConicGradient(point r, angle, stops r state.Opacity, spread r)
            | _ -> Solid (alpha state.Opacity state.Fill)
        FillPath(segments, paint, fillRule)

type private Scope =
    | Saved
    | Clipped of PathSeg list
    | Masked of Cmd list
    | FilterLayer of Filter list
    | BlendLayer of BlendMode

let private wrap matrix cmd =
    if matrix = Matrix3x2.identity then cmd else Group(matrix, 1.0, [cmd])

let private clipUnion r =
    let count = length r 53 256
    let mutable masks = []
    for _ = 1 to count do
        let segments = path r
        let fillRule = rule r
        let m = matrix r
        checkTransform r m
        masks <- wrap m (FillPath(segments, Solid Color.white, fillRule)) :: masks
    List.rev masks

let private pattern r segments fillRule commands =
    let w = size r
    let h = size r
    let pw = max 1 (int (round w))
    let ph = max 1 (int (round h))
    if pw > r.PatternPixels / ph then r.Valid <- false
    if r.Valid then
        r.PatternPixels <- r.PatternPixels - pw*ph
        let tile = Framebuffer.create pw ph (Color.rgba 0uy 0uy 0uy 0uy)
        for cmd in commands do Raster.dispatchWithTransformAA tile Matrix3x2.identity 4 cmd
        let m = Matrix3x2.scale (w / float pw) (h / float ph)
        FillPath(segments, TilingPaint(tile, m, Repeat, Repeat), fillRule)
    else FillPath([], NoPaint, fillRule)

let rec private decode r sx sy depth =
    let count = length r 1 r.Ops
    r.Ops <- r.Ops - count
    if depth > 8 then r.Valid <- false
    let mutable state = initial r.Display
    let mutable stack: (Scope * State * Cmd list) list = []
    let mutable nesting = 0
    let mutable layers = 0
    let mutable commands = []
    let emit cmd = commands <- wrap state.Transform cmd :: commands
    let transform m =
        let local = Matrix3x2.multiply m state.Transform
        let world = Matrix3x2.multiply m state.World
        checkTransform r local
        checkTransform r world
        state <- { state with Transform = local; World = world }
    let push kind =
        nesting <- nesting + 1
        if nesting > 128 then r.Valid <- false
        stack <- (kind, state, commands) :: stack
        match kind with
        | Saved -> ()
        | _ ->
            layers <- layers + 1
            if layers > 12 then r.Valid <- false
            commands <- []
            state <- { state with Transform = Matrix3x2.identity }
    let pop tag =
        match stack with
        | [] -> r.Valid <- false
        | (kind, saved, parent) :: rest ->
            stack <- rest
            nesting <- nesting - 1
            match kind with
            | Saved ->
                if tag <> 1 then r.Valid <- false
                state <- saved
            | _ ->
                layers <- layers - 1
                let children = List.rev commands
                commands <- parent
                // Filter and blend layers isolate pixels, not the painter's
                // colors and font. Only Save and the clip scopes save those.
                state <-
                    match kind with
                    | FilterLayer _ | BlendLayer _ -> { state with Transform = saved.Transform; World = saved.World }
                    | _ -> saved
                match kind with
                | Clipped shape when tag = 16 ->
                    if not shape.IsEmpty && not children.IsEmpty then emit (Clip(shape, NonZero, children))
                | Masked mask when tag = 16 ->
                    if not mask.IsEmpty && not children.IsEmpty then emit (Mask(mask, children))
                | FilterLayer items when tag = 50 -> emit (Filtered(items, children))
                | BlendLayer mode when tag = 50 -> emit (Blend(mode, children))
                | _ -> r.Valid <- false
    let mutable i = 0
    while r.Valid && i < count do
        let tag = octet r
        match tag with
        | 0 -> push Saved
        | 1 | 16 | 50 -> pop tag
        | 2 -> transform (Matrix3x2.translate (number r) (number r))
        | 3 -> transform (Matrix3x2.rotate (radians (number r)))
        | 4 -> transform (Matrix3x2.scale (number r) (number r))
        | 5 ->
            let tangent x = sin x / cos x
            let tx = tangent (radians (number r))
            let ty = tangent (radians (number r))
            transform { Matrix3x2.identity with M12 = ty; M21 = tx }
        | 6 -> transform (matrix r)
        | 7 -> state <- { state with Fill = color r }
        | 8 -> state <- { state with Stroke = color r }
        | 9 -> state <- { state with Style = { state.Style with Width = size r * 1.0<px> } }
        | 10 ->
            let cap = match text r with "round" -> Round | "square" -> Square | "butt" -> Butt | _ -> r.Valid <- false; Butt
            state <- { state with Style = { state.Style with Cap = cap } }
        | 11 ->
            let join = match text r with "round" -> RoundJoin | "bevel" -> Bevel | "miter" -> Miter | _ -> r.Valid <- false; Miter
            state <- { state with Style = { state.Style with Join = join } }
        | 12 ->
            let n = length r 8 256
            let mutable pattern = []
            for _ = 1 to n do pattern <- (size r * 1.0<px>) :: pattern
            state <- { state with Style = { state.Style with DashArray = List.rev pattern; DashOffset = number r * 1.0<px> } }
        | 13 -> state <- { state with Opacity = state.Opacity * max 0.0 (min 1.0 (number r)) }
        | 14 ->
            let b = box r
            push (Clipped (if b.Size.X = 0.0<px> || b.Size.Y = 0.0<px> then [] else outline b None))
        | 15 -> push (Clipped (path r))
        | 17 | 18 | 19 | 20 | 21 -> emit (figure r tag state)
        | 22 -> line r state emit
        | 23 | 24 | 25 | 26 | 27 | 28 | 29 -> emit (geometry r tag state)
        | 30 | 31 | 32 | 33 | 34 -> emit (pathPaint r tag state)
        | 35 | 36 | 42 | 43 -> emit (drawText r tag state)
        | 37 ->
            let n = length r 4 256
            for _ = 1 to n do skipText r
            let size = fontSize r
            let weight = integer r
            flag r |> ignore
            state <- { state with Size = size; Font = if weight >= 600 then r.Display.Bold else r.Display.Regular }
        | 38 | 39 | 40 -> image r tag state.Opacity emit
        | 41 ->
            let b = box r
            let dx = number r
            let dy = number r
            let blur = blur r
            let sigma = if blur > 0.0 then max 1 (int (blur * 0.5)) else 0
            emit (BoxShadow(b, dx, dy, sigma, number r * 1.0<px>, alpha state.Opacity (color r), flag r, radius r))
        | 44 | 45 | 46 -> emit (gradient r tag state.Opacity)
        | 47 -> box r |> ignore; push (FilterLayer (filters r))
        | 48 -> push (FilterLayer [Blur (int (blur r))])
        | 49 ->
            let segments = path r
            let fillRule = rule r
            let inner = decode r 0.0 0.0 (depth+1)
            emit (pattern r segments fillRule inner)
        | 51 -> push (Masked (clipUnion r))
        | 52 -> transform (Matrix3x2.translate sx sy)
        | 53 -> transform (sticky r sx sy)
        | 54 | 56 ->
            let mask = decode r 0.0 0.0 (depth+1)
            push (Masked (if tag = 56 then [Filtered([Custom luminance], mask)] else mask))
        | 55 -> push (BlendLayer (blendMode r))
        | 57 ->
            let b = box r
            let clip = outline b (radius r)
            emit (BackdropFilter(clip, NonZero, filters r, []))
        | 58 ->
            let b = box r
            let bg = color r
            let inner = decode r sx sy (depth+1)
            if depth = 0 && count = 1 && nesting = 0 && bg.A = 255uy then
                r.IsDamagePatch <- true
            emit (Clip(outline b None, NonZero, FillRect(b, bg) :: inner))
        | _ -> r.Valid <- false
        i <- i+1
    if nesting <> 0 then r.Valid <- false
    if r.Valid then List.rev commands else []

// The framebuffer is exclusively page content. Chrome can move or repaint
// without modifying the document's origin, scroll offset or clip stack.
let paint display (data: byte[]) offset count scrollX scrollY resolveImage =
    if offset < 0 || count < 4 || count > 4194304 || offset > data.Length - count ||
       not (scrollX >= 0.0 && scrollX <= 1048576.0 && scrollY >= 0.0 && scrollY <= 1048576.0) then false
    else
        let r = { Data = data; Pos = offset; End = offset+count; Valid = true; IsDamagePatch = false
                  Ops = 65536; Glyphs = 131072; PatternPixels = 1048576; Display = display; Image = resolveImage }
        let commands = decode r scrollX scrollY 0
        if not r.Valid || r.Pos <> r.End then false
        else
            let view = Matrix3x2.translate (-scrollX) (-scrollY)
            let canReuseFrame =
                r.IsDamagePatch
                && display.HasFullFrame
                && display.LastDocEpoch = display.CurrentDocEpoch
                && display.LastScrollX = scrollX
                && display.LastScrollY = scrollY
            if not canReuseFrame then
                Raster.clearFb display.Frame display.Background
                display.HasFullFrame <- true
            display.LastScrollX <- scrollX
            display.LastScrollY <- scrollY
            display.LastDocEpoch <- display.CurrentDocEpoch
            for cmd in commands do Raster.dispatchWithTransformAA display.Frame view 4 cmd
            true
