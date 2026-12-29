module Actor

module Engine = Rbt.Ime.Engine
module Wire = WindowWire

// Only the provider can request this second paint stream. Neither the strings
// nor the raster commands are routed through the application actor.
let private panel () =
    let commands = Array.zeroCreate<int64> Wire.maxCommands
    let mutable count = 0
    let mutable cursor = 0
    let mutable color = -1
    let mutable backdrop = -1
    let emit word =
        if count < commands.Length then commands.[count] <- word
        count <- count + 1
    let brush rgb =
        if rgb <> color then
            if backdrop < 0 then backdrop <- rgb
            color <- rgb
            emit (Wire.brush 0u rgb)
    let fill x y w h rgb =
        brush rgb
        emit (Wire.rect Wire.fillTag x y w h)
    let glyph x y scalar rgb =
        brush rgb
        emit (Wire.pair Wire.textGlyphTag x y scalar)
    let draw (items: string[]) (itemCount: int) (selected: int) (reading: string) (maxWidth: int) (maxHeight: int) : int64 =
        // The first two slots hold the backdrop, whose size is known last.
        count <- 2
        cursor <- 0
        color <- -1
        backdrop <- -1
        let struct (w,h) = Candidate.draw items itemCount selected reading maxWidth maxHeight fill glyph
        emit Wire.submit
        if count > commands.Length || backdrop < 0 || w <= 0 || h <= 0 || w > maxWidth || h > maxHeight then
            count <- 0
            Wire.fault
        else
            // The surface is opaque: extend the widget's outermost color into
            // its corners instead of exposing stale pixels.
            commands.[0] <- Wire.brush 0u backdrop
            commands.[1] <- Wire.rect Wire.fillTag 0 0 w h
            Wire.rect Wire.damageTag 0 0 w h
    let next () =
        if cursor >= count then Wire.fault
        else
            let word = commands.[cursor]
            cursor <- cursor + 1
            word
    struct (draw, next)

let private validPanel (word: int64) : bool =
    let w = Wire.width word
    let h = Wire.height word
    Wire.tag word = ImeWire.panelTag && Wire.x word = 1 && Wire.y word = 0
    && w > 0 && w <= ImeWire.maxWidth && h > 0 && h <= ImeWire.maxHeight

let create () =
    let data = Rbt.Lang.NativeData.load ()
    let struct (draw, next) = panel ()
    let mutable state: Engine.State option = None
    let mutable preedit = ""
    let mutable commit = ""
    let mutable first = 0
    let mutable last = 0
    let mutable field = 0
    let mutable offset = 0
    let clear () =
        preedit <- ""
        commit <- ""
        field <- 0
        offset <- 0
    let read () =
        if field < 3 then
            if offset = preedit.Length then
                field <- 3
                offset <- 0
            elif offset < first then field <- 0
            elif offset < last then field <- 1
            else field <- 2
        let text = if field = 3 then commit else preedit
        if offset = text.Length then
            clear ()
            0L
        else
            let mutable cp = int text.[offset]
            offset <- offset + 1
            if cp >= 0xd800 && cp < 0xe000 then
                let low = if offset < text.Length then int text.[offset] else 0
                if cp < 0xdc00 && low >= 0xdc00 && low < 0xe000 then
                    cp <- 0x10000 + ((cp - 0xd800) <<< 10) + low - 0xdc00
                    offset <- offset + 1
                else cp <- 0xfffd
            ImeWire.scalar field cp
    fun word ->
        match state with
        | None when word <= ImeWire.select 1 && word >= ImeWire.select 3 ->
            state <- Some (Engine.createWith data (-10 - int word))
            0L
        | Some engine when word = ImeWire.reset ->
            Engine.reset engine
            clear ()
            0L
        | Some _ when word = ImeWire.next -> read ()
        | Some engine when engine.Session.Count > 0 && validPanel word ->
            // The local preedit is cleared once drained; ask the engine.
            let detail: string = Engine.detail engine
            let reading = if detail.Length = 0 then Engine.preedit engine else detail
            draw engine.Session.Items engine.Session.Count engine.Index reading (Wire.width word) (Wire.height word)
        | Some _ when word = Wire.next -> next ()
        | Some engine when word > 0L && word <= 0x110008L ->
            if Engine.feed engine (int word) then
                preedit <- Engine.preedit engine
                let a,b = Engine.preeditRange engine
                first <- a
                last <- b
                commit <- Engine.takeCommit engine
                if engine.Session.Count = 0 then 0L else 1L
            else ImeWire.ignored
        | _ -> ImeWire.fault
