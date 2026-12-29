/// Application side of a single-window connection. No display or device API.
module Window

module Wire = WindowWire

[<Struct>]
type Rect = { X: int; Y: int; Width: int; Height: int }
let rect x y w h = { X = x; Y = y; Width = w; Height = h }
let unchanged () = rect 0 0 0 0
let private empty r = r.Width <= 0 || r.Height <= 0
let private right r = r.X + r.Width
let private bottom r = r.Y + r.Height
let private intersect a b =
    let x = max a.X b.X
    let y = max a.Y b.Y
    let x1 = min (int64 (right a)) (int64 b.X + int64 b.Width)
    let y1 = min (int64 (bottom a)) (int64 b.Y + int64 b.Height)
    if x1 <= int64 x || y1 <= int64 y then unchanged ()
    else rect x y (int x1 - x) (int y1 - y)

let union a b =
    if empty a then b
    elif empty b then a
    else
        let x = min a.X b.X
        let y = min a.Y b.Y
        rect x y (max (right a) (right b) - x) (max (bottom a) (bottom b) - y)

let private region kind r = Wire.rect kind r.X r.Y r.Width r.Height

type Configuration = { Serial: int; Bounds: Rect; States: int }
/// Unicode scalar arrays; a commit is a delta, not part of the preedit.
type Composition =
    { Source: int
      Preedit: int[]
      StartByte: int
      EndByte: int
      Commit: int[] }
type Event =
    | Configure
    | Key of code: int * value: int * mods: int
    | Text of Composition
    | Edit of command: int
    | Button of code: int * value: int
    | Pointer of x: int * y: int * buttons: int
    | Scroll of wheel: int * horizontal: int
    | Focus of bool
    | Released of serial: int * accepted: bool
    | Presented of serial: int
    | Close
    | Disconnected

/// CPU XRGB image. Reuse it between paints; the canvas consumes visible
/// runs immediately, so neither the host nor a frame holds on to its pixels.
module Image =
    type T = private { W: int; H: int; Pixels: int[] }
    let create width height color =
        { W = width; H = height; Pixels = Array.create (width * height) color }
    let put image x y color =
        if x >= 0 && x < image.W && y >= 0 && y < image.H then image.Pixels.[y * image.W + x] <- color
    let get image x y = image.Pixels.[y * image.W + x]
    let width image = image.W
    let height image = image.H

module Canvas =
    type T = internal { Clip: Rect; Left: int; Top: int; Emit: int64 -> unit }
    let private local c r = { r with X = r.X + c.Left; Y = r.Y + c.Top }
    let translate c x y = { c with Left = c.Left + x; Top = c.Top + y }
    let clip c r = { c with Clip = intersect c.Clip (local c r) }
    let private box c r brush =
        let visible = intersect c.Clip (local c r)
        if not (empty visible) then
            c.Emit brush
            c.Emit (region Wire.fillTag visible)
    let fill c r color = box c r (Wire.brush 0u color)
    let blend c r source destination = box c r (Wire.brush source destination)
    let line c x0 y0 x1 y1 radius color =
        Rbt.Renderer.PixelRaster.line x0 y0 x1 y1 radius (fun x y -> fill c (rect x y 1 1) color)
    let text c x y color (s: string) =
        let mutable left = c.Left + x
        let top = c.Top + y
        if top < bottom c.Clip && top > c.Clip.Y - 16 && not (empty c.Clip) then
            c.Emit (region Wire.clipTag c.Clip)
            c.Emit (Wire.brush 0u color)
            let mutable i = 0
            while i < s.Length && left < right c.Clip do
                if left > c.Clip.X - 8 then
                    c.Emit (Wire.glyph left top (int s.[i] &&& 127))
                i <- i + 1
                left <- left + 8
    /// The host clips actual ink, including overhangs beyond the advance.
    let textGlyph c x y color scalar =
        let left = c.Left + x
        let top = c.Top + y
        if not (empty c.Clip) && left >= -32768 && left <= 32767 && top >= -32768 && top <= 32767 then
            c.Emit (region Wire.clipTag c.Clip)
            c.Emit (Wire.brush 0u color)
            c.Emit (Wire.pair Wire.textGlyphTag left top (if Wire.validScalar scalar then scalar else 0xfffd))
    let image c x y bitmap =
        let area = local c (rect x y (Image.width bitmap) (Image.height bitmap))
        let visible = intersect c.Clip area
        for row = visible.Y to bottom visible - 1 do
            let mutable col = visible.X
            while col < right visible do
                let start = col
                let color = Image.get bitmap (col - area.X) (row - area.Y)
                col <- col + 1
                while col < right visible && Image.get bitmap (col - area.X) (row - area.Y) = color do
                    col <- col + 1
                c.Emit (Wire.brush 0u color)
                c.Emit (Wire.rect Wire.fillTag start row (col - start) 1)

// Handle returns invalidated window pixels. Paint describes the scene, not
// a delta: the SDK repairs the selected back buffer and presents only damage.
type Application =
    { Handle: Configuration -> Event -> Rect
      Paint: Configuration -> Canvas.T -> unit }

type private Surface(invalidate: unit -> unit, close: unit -> unit) =
    interface GraphicsCaps.IWindow with
        member _.Invalidate() = invalidate ()
        member _.Close() = close ()

type private Gpu(present: int -> GraphicsCaps.Solid[] -> bool) =
    interface GraphicsCaps.IGpu with
        member _.Present(clear, solids) = present clear solids

// The staging buffer belongs to the granted connection, never to an app
// event. Only complete UTF-8 fields are published. Reject overlong encodings,
// surrogates and truncated snapshots rather than inserting partial text.
type private Input() =
    let mutable target = Wire.idle
    let mutable focused = false
    let mutable preedit = Array.empty<int>
    let mutable preeditBytes = 0
    let buffer = Array.zeroCreate<int> 1024
    let mutable field = -1
    let mutable length = 0
    let mutable bytes = 0
    let mutable remaining = 0
    let mutable scalar = 0
    let mutable minimum = 0
    let contents () = if length = 0 then Array.empty else Array.sub buffer 0 length
    let clear () =
        preedit <- Array.empty
        preeditBytes <- 0
        field <- -1
        length <- 0
        remaining <- 0
        bytes <- 0
    let disable () =
        clear ()
        target <- Wire.textInactive
    member _.Target = target
    member _.Focused = focused
    member _.Focus inside =
        focused <- inside
        if not inside && target <> Wire.idle then disable ()
    member _.Append kind octet =
        if kind > 1 || kind < field || (kind <> field && remaining <> 0) || octet < 0 || octet > 255 then false
        else
            if kind <> field then
                if field = 0 then
                    preedit <- contents ()
                    preeditBytes <- bytes
                length <- 0
                bytes <- 0
                field <- kind
            bytes <- bytes + 1
            let mutable ok = bytes <= buffer.Length
            if remaining > 0 then
                ok <- ok && octet >= 128 && octet < 192
                scalar <- (scalar <<< 6) ||| (octet &&& 63)
                remaining <- remaining - 1
            elif octet < 128 then
                scalar <- octet
                minimum <- 0
            elif octet >= 194 && octet <= 244 then
                remaining <- if octet < 224 then 1 elif octet < 240 then 2 else 3
                minimum <- if remaining = 1 then 128 elif remaining = 2 then 2048 else 65536
                scalar <- octet &&& (63 >>> remaining)
            else ok <- false
            if ok && remaining = 0 then
                ok <- scalar >= minimum && Wire.validScalar scalar
                if ok then
                    buffer.[length] <- scalar
                    length <- length + 1
            ok
    member _.Complete (word:int64) =
        let source = int word
        let first = int (word >>> 44) &&& 4095
        let last = int (word >>> 32) &&& 4095
        let size = if field = 0 then bytes else preeditBytes
        if remaining <> 0 || source < 0 || source > 4 || first > last || last > size then None
        else
            let snapshot =
                { Source = source; Preedit = if field = 0 then contents () else preedit
                  StartByte = if last = 0 then size else first
                  EndByte = if last = 0 then size else last
                  Commit = if field = 1 then contents () else Array.empty }
            clear ()
            Some snapshot
    interface GraphicsCaps.ITextInput with
        member _.SetCaret(x, y, width, height) =
            if focused && x >= 0 && y >= 0 && width > 0 && height > 0 &&
               width <= Wire.maxExtent - x && height <= Wire.maxExtent - y then
                target <- Wire.rect Wire.caretTag x y width height
            else disable ()
        member _.Disable() = disable ()

let run (start: GraphicsCaps.Startup -> Application) =
    let mutable app: Application option = None
    let mutable input: Input option = None
    let mutable config = { Serial = -1; Bounds = unchanged (); States = 0 }
    let mutable configuring = -1
    let mutable pending = -1
    let mutable dirty = unchanged ()
    let mutable previous = unchanged ()
    let mutable stopped = false
    let mutable painting = false
    let mutable commands = Array.zeroCreate<int64> 256
    let mutable count = 0
    let mutable cursor = 0
    let mutable brush = -1L
    let mutable clip = -1L
    let emit word =
        let kind = Wire.tag word
        if painting && count <= Wire.maxCommands && brush <> word && clip <> word then
            if kind = Wire.brushTag then brush <- word
            elif kind = Wire.clipTag then clip <- word
            if count < Wire.maxCommands then
                if count = commands.Length then
                    let larger = Array.zeroCreate<int64> (count * 2)
                    Array.blit commands 0 larger 0 count
                    commands <- larger
                commands.[count] <- word
            count <- count + 1
    // One fixed-size device batch. Validate before emitting anything so an
    // oversized batch can be repainted on the CPU in the same paint callback.
    let mutable inPaint = false
    let present clear (solids: GraphicsCaps.Solid[]) =
        let valid x = x >= 0 && x <= Wire.maxExtent
        let mutable words = 0
        let mutable ok =
            inPaint && count = 0 && clear >>> 24 = 0 && solids.Length > 0 && solids.Length <= 4 &&
            config.Bounds.Width <= GraphicsCaps.gpuWidth && config.Bounds.Height <= GraphicsCaps.gpuHeight
        let mutable i = 0
        while ok && i < solids.Length do
            let check x y r b rgb = valid x && valid y && valid r && valid b && rgb >>> 24 = 0
            match solids.[i] with
            | GraphicsCaps.Fill (x,y,r,b,rgb) ->
                ok <- check x y r b rgb && x < r && y < b
                words <- words + 3
            | GraphicsCaps.Triangle (x,y,r,b,u,v,rgb) ->
                ok <- check x y r b rgb && valid u && valid v
                words <- words + 4
            i <- i + 1
        if not ok || words > 13 then false
        else
            emit (Wire.gpuFrame clear solids.Length)
            for solid in solids do
                match solid with
                | GraphicsCaps.Fill (x,y,r,b,rgb) ->
                    emit (Wire.gpuFill x y r b)
                    emit (Wire.gpuEnd 0 0 rgb)
                | GraphicsCaps.Triangle (x,y,r,b,u,v,rgb) ->
                    emit (Wire.gpuTriangle x y r b)
                    emit (Wire.gpuEnd u v rgb)
            previous <- config.Bounds
            true
    let status () =
        if stopped then Wire.stop
        elif pending < 0 && not (empty dirty) then Wire.redraw
        else Wire.idle
    let dispatch event =
        let damage = (Option.get app).Handle config event
        dirty <- union dirty (intersect config.Bounds damage)
        status ()
    fun word ->
        let tag = Wire.tag word
        if stopped then Wire.stop
        elif app.IsNone then
            let granted = word = Wire.bindText false || word = Wire.bindText true
            if not granted && word <> Wire.bind false && word <> Wire.bind true then Wire.fault
            else
                let window = Surface((fun () -> dirty <- config.Bounds), (fun () -> stopped <- true))
                let gpu = if int word &&& 1 <> 0 then Some (Gpu(present) :> GraphicsCaps.IGpu) else None
                let text =
                    if granted then
                        let connection = Input()
                        input <- Some connection
                        Some (connection :> GraphicsCaps.ITextInput)
                    else None
                app <- Some (start { Window = window; Gpu = gpu; TextInput = text })
                status ()
        elif word = Wire.close || word = Wire.disconnected then
            stopped <- true
            match input with
            | Some connection -> connection.Focus false
            | None -> ()
            dispatch (if word = Wire.close then Close else Disconnected)
        elif painting then
            if word <> Wire.next then Wire.fault
            elif cursor = count then
                painting <- false
                Wire.submit
            else
                let result = commands.[cursor]
                cursor <- cursor + 1
                result
        elif tag = 1 then
            configuring <- int word
            Wire.idle
        elif tag = 2 then
            let serial = configuring
            configuring <- -1
            let w = Wire.x word
            let h = Wire.y word
            if serial <= config.Serial then status ()
            elif w = 0 || h = 0 then Wire.fault
            else
                config <- { Serial = serial; Bounds = rect 0 0 w h; States = Wire.states word }
                dirty <- config.Bounds
                previous <- config.Bounds
                dispatch Configure
        elif word = Wire.textTarget then
            match input with
            | Some connection -> connection.Target
            | None -> Wire.idle
        elif tag >= 27 && tag <= 29 then
            match input with
            | Some connection when connection.Focused && connection.Target <> Wire.idle ->
                if tag = 29 && (int word = Wire.editTab || connection.Target <> Wire.textInactive) then
                    dispatch (Edit(int word))
                elif connection.Target = Wire.textInactive then Wire.fault
                elif tag = 27 && connection.Append (Wire.code word) (int word) then Wire.idle
                elif tag = 28 then
                    match connection.Complete word with
                    | Some snapshot -> dispatch (Text snapshot)
                    | None -> Wire.fault
                else Wire.fault
            | _ -> Wire.fault
        elif tag = 3 then
            match input with
            | Some connection when connection.Target <> Wire.idle -> Wire.fault
            | _ -> dispatch (Key(Wire.code word, Wire.value word, int word))
        elif tag = 4 then dispatch (Button(Wire.code word, Wire.value word))
        elif tag = 5 then dispatch (Pointer(Wire.first word, Wire.second word, int word &&& 0xffffff))
        elif tag = 6 then dispatch (Scroll(Wire.first word, Wire.second word))
        elif tag = 7 then
            let inside = int word <> 0
            match input with
            | Some connection -> connection.Focus inside
            | None -> ()
            dispatch (Focus inside)
        elif tag = 8 && pending >= 0 then
            let serial = pending
            pending <- -1
            let accepted = int word <> 0
            if not accepted then
                dirty <- config.Bounds
                previous <- config.Bounds
            dispatch (Released(serial, accepted))
        elif tag = 9 then dispatch (Presented(int word))
        elif word = Wire.beginFrame && status () = Wire.redraw then
            // Two alternating buffers: the spare is one accepted frame behind
            // the front. Both must be initialized after every reconfiguration.
            let repair = union previous dirty
            previous <- dirty
            dirty <- unchanged ()
            pending <- config.Serial
            cursor <- 0
            count <- 0
            brush <- -1L
            clip <- -1L
            painting <- true
            inPaint <- true
            (Option.get app).Paint config { Clip = repair; Left = 0; Top = 0; Emit = emit }
            inPaint <- false
            if stopped then Wire.stop
            elif count > Wire.maxCommands then Wire.fault else region Wire.damageTag previous
        else Wire.fault
