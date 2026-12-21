// The VM shapes the original sfnt and sends glyph indices, not codepoints.
// RBT's Text.FontData is bitmap-only. Decode just the indexed TrueType
// outlines here: no hint interpreter, file access or native font library.
module WebFont

open Rbt.Renderer

type private Face = {
    Bytes: byte[]
    Em: int
    Count: int
    Loca: int
    LongOffsets: bool
    Glyf: int
    Length: int
    Hhea: int
    Hmtx: int
    Metrics: int
    Cmap: int
    CmapLen: int
    RasterId: int
}

// Raster caches by font ID across displays in the same process. Allocate
// from the opposite end of the ID space from Text.loadPcf.
[<RcAttrs.PerProc>]
let mutable private nextId = -1

type Registry = private {
    Faces: ResizeArray<Face>
    mutable Bytes: int
    Strikes: (int * int * Text.FontData) option[]
}

let create () = { Faces = ResizeArray<Face>(); Bytes = 0; Strikes = Array.create 64 None }

let private u16 (data: byte[]) pos = (int data.[pos] <<< 8) ||| int data.[pos+1]
let private word data pos = (u16 data pos <<< 16) ||| u16 data (pos+2)

let private offset face id =
    if face.LongOffsets then word face.Bytes (face.Loca + id*4)
    else 2 * u16 face.Bytes (face.Loca + id*2)

let private readFace (data: byte[]) =
    let tables = u16 data 4
    let directoryEnd = 12 + tables*16
    let version = word data 0
    if (version <> 0x10000 && version <> 0x74727565) || tables > 256 || directoryEnd > data.Length then None
    else
        let mutable valid = true
        let table tag minimum =
            let mutable start = 0
            let mutable size = 0
            for i = 0 to tables-1 do
                let p = 12 + 16*i
                if word data p = tag then
                    let pos = word data (p+8)
                    let n = word data (p+12)
                    if start <> 0 || pos < directoryEnd || pos > data.Length || n < minimum || n > data.Length-pos then
                        valid <- false
                    else
                        start <- pos
                        size <- n
            if start = 0 then valid <- false
            struct (start, size)
        let struct (head, _) = table 0x68656164 54
        let struct (maxp, _) = table 0x6D617870 6
        let struct (loca, locaSize) = table 0x6C6F6361 2
        let struct (glyf, length) = table 0x676C7966 10
        let struct (hhea, _) = table 0x68686561 36
        let struct (hmtx, hmtxSize) = table 0x686D7478 4
        let struct (cmap, cmapLen) = table 0x636D6170 12
        if not valid then None
        else
            let em = u16 data (head+18)
            let format = u16 data (head+50)
            let count = u16 data (maxp+4)
            let metrics = u16 data (hhea+34)
            if em < 16 || em > 16384 || format > 1 || locaSize < (count+1)*(2+2*format)
               || metrics < 1 || metrics > count || hmtxSize < (count+metrics)*2 then None
            else
                let face = { Bytes = data; Em = em; Count = count; Loca = loca; LongOffsets = format = 1
                             Glyf = glyf; Length = length; Hhea = hhea; Hmtx = hmtx; Metrics = metrics
                             Cmap = cmap; CmapLen = cmapLen; RasterId = nextId }
                let mutable prev = 0
                let mutable i = 0
                while valid && i <= count do
                    let next = offset face i
                    valid <- next >= prev && next <= length && (next = prev || next-prev >= 10)
                    prev <- next
                    i <- i+1
                if valid && prev > 0 then Some face else None

// Ownership of the syscall's private byte array transfers to the display.
// Handles 1 and 2 are the built-in bitmap faces; never alias a live VM ID.
let register registry (data: byte[]) =
    if data.Length < 12 || data.Length > 2097152 || registry.Bytes + data.Length > 8388608
       || registry.Faces.Count >= 32 then -1
    else
        match readFace data with
        | None -> -1
        | Some face ->
            nextId <- nextId - 1
            registry.Faces.Add face
            registry.Bytes <- registry.Bytes + data.Length
            registry.Faces.Count + 2

[<Struct>]
type private Point = { X: float; Y: float; OnCurve: bool; Last: bool }

// Preserve point order through composite transforms: component arguments
// can reference points in two contours rather than specifying an offset.
let private decode (face: Face) glyphId =
    let data = face.Bytes
    let points = ResizeArray<Point>()
    let mutable valid = true
    let mutable remaining = 64
    let rec read id depth =
        remaining <- remaining - 1
        if id < 0 || id >= face.Count || depth > 12 || remaining < 0 then valid <- false
        else
            let first = offset face id
            let limit = offset face (id+1)
            if first < 0 || limit > face.Length || limit < first then valid <- false
            elif limit <> first then
                let mutable pos = face.Glyf + first
                let stop = face.Glyf + limit
                let take () =
                    if pos >= stop then
                        valid <- false
                        0
                    else
                        pos <- pos+1
                        int data.[pos-1]
                let pair () =
                    let hi = take ()
                    (hi <<< 8) ||| take ()
                let signed () = (pair () ^^^ 32768) - 32768
                let contours = signed ()
                pos <- pos + 8 // ignore the supplied bbox; bound the actual transformed points below
                let basePoint = points.Count
                if pos > stop then valid <- false
                elif contours > 0 then
                    let ends = pos
                    pos <- pos + 2*contours
                    if pos+2 > stop then valid <- false
                    else
                        let count = 1 + u16 data (pos-2)
                        let instructions = pair ()
                        pos <- pos + instructions
                        if pos > stop || count > 2048-basePoint || contours > count then valid <- false
                        else
                            let flags = Array.zeroCreate<byte> count
                            let mutable i = 0
                            while valid && i < count do
                                let flag = take ()
                                let n = if flag &&& 8 = 0 then 1 else 1 + take ()
                                if n > count-i then valid <- false
                                else
                                    for j = i to i+n-1 do flags.[j] <- byte flag
                                    i <- i+n
                            let delta flag short same =
                                if flag &&& short <> 0 then
                                    let d = take ()
                                    if flag &&& same <> 0 then d else -d
                                elif flag &&& same <> 0 then 0
                                else signed ()
                            let mutable x = 0
                            let mutable last = ends
                            i <- 0
                            while valid && i < count do
                                let flag = int flags.[i]
                                x <- x + delta flag 2 16
                                let ending = u16 data last
                                if ending < i || ending >= count then valid <- false
                                points.Add { X = float x; Y = 0.0; OnCurve = flag &&& 1 <> 0; Last = i = ending }
                                if i = ending then last <- last+2
                                i <- i+1
                            if last <> ends+2*contours then valid <- false
                            let mutable y = 0
                            i <- 0
                            while valid && i < count do
                                y <- y + delta (int flags.[i]) 4 32
                                points.[basePoint+i] <- { points.[basePoint+i] with Y = float y }
                                i <- i+1
                elif contours = -1 then
                    let mutable more = true
                    while valid && more do
                        let flags = pair ()
                        let child = pair ()
                        let xy = flags &&& 2 <> 0
                        let argument () =
                            if flags &&& 1 <> 0 then (if xy then signed () else pair ())
                            elif xy then (take () ^^^ 128) - 128
                            else take ()
                        let a = argument ()
                        let b = argument ()
                        let scale () = float (signed ()) / 16384.0
                        let mutable xx, xyScale, yx, yy = 1.0, 0.0, 0.0, 1.0
                        match flags &&& 0xC8 with
                        | 0 -> ()
                        | 8 -> xx <- scale (); yy <- xx
                        | 64 -> xx <- scale (); yy <- scale ()
                        | 128 -> xx <- scale (); xyScale <- scale (); yx <- scale (); yy <- scale ()
                        | _ -> valid <- false
                        let start = points.Count
                        if valid then read child (depth+1)
                        if valid then
                            let tx x y = xx*x + yx*y
                            let ty x y = xyScale*x + yy*y
                            let mutable dx = float a
                            let mutable dy = float b
                            if not xy then
                                if a >= start-basePoint || b >= points.Count-start then valid <- false
                                else
                                    let p = points.[basePoint+a]
                                    let q = points.[start+b]
                                    dx <- p.X - tx q.X q.Y
                                    dy <- p.Y - ty q.X q.Y
                            elif flags &&& 0x800 <> 0 then
                                dx <- tx (float a) (float b)
                                dy <- ty (float a) (float b)
                            for i = start to points.Count-1 do
                                let p = points.[i]
                                points.[i] <- { p with X = tx p.X p.Y + dx; Y = ty p.X p.Y + dy }
                        more <- flags &&& 32 <> 0
                elif contours <> 0 then valid <- false
    read glyphId 0
    if valid && points.Count > 0 then Some points else None

let private rasterize (points: ResizeArray<Point>) scale advance : Pcf.GlyphBitmap option =
    let mutable left, right, top, bottom = 4096.0, -4096.0, 4096.0, -4096.0
    for i = 0 to points.Count-1 do
        let p = points.[i]
        let x = p.X * scale
        let y = -p.Y * scale
        left <- min x left
        right <- max x right
        top <- min y top
        bottom <- max y bottom
    if left < -4096.0 || right > 4096.0 || top < -4096.0 || bottom > 4096.0 ||
       right-left > 512.0 || bottom-top > 512.0 || right <= left || bottom <= top then None
    else
        let bx = int (floor left)
        let by = int (floor top)
        let w = int (ceil right) - bx
        let h = int (ceil bottom) - by
        let point i =
            let p = points.[i]
            vec2 (p.X * scale - float bx) (-p.Y * scale - float by)
        let midpoint (a: Vec2) (b: Vec2) : Vec2 =
            { X = (a.X+b.X)*0.5; Y = (a.Y+b.Y)*0.5 }
        let mutable path = []
        let mutable first = 0
        for last = 0 to points.Count-1 do
            if points.[last].Last then
                // Adjacent off-curve controls imply an on-curve midpoint,
                // including across the seam of a closed contour.
                if first < last then
                    let mutable start = first
                    let mutable finish = last
                    let origin =
                        if points.[first].OnCurve then start <- first+1; point first
                        elif points.[last].OnCurve then finish <- last-1; point last
                        else midpoint (point first) (point last)
                    path <- MoveTo origin :: path
                    let mutable control = origin
                    let mutable pending = false
                    for i = start to finish do
                        let p = point i
                        if points.[i].OnCurve then
                            path <- (if pending then QuadTo(control, p) else LineTo p) :: path
                            pending <- false
                        else
                            if pending then path <- QuadTo(control, midpoint control p) :: path
                            control <- p
                            pending <- true
                    if pending then path <- QuadTo(control, origin) :: path
                    path <- Close :: path
                first <- last+1
        let contours = Raster.flattenPath (List.rev path)
        let mutable edges = 0
        for contour in contours do edges <- edges + List.length contour
        if edges = 0 || edges > 8192 || edges*h > 524288 || w*h > 65536 then None
        else
            let alpha = Raster.buildClipMaskAA w h contours 4 NonZero
            Some { Alpha = alpha; W = w; H = h; BearingX = bx; BearingY = by
                   Advance = advance; ByteSize = alpha.Length }

// This is a pre-shaped strike: the VM owns cmap and positioning. No local
// codepoint lookup or per-size array of thousands of glyph metrics is needed.
let private strike (font: Face) ppem : Text.FontData =
    let scale = float ppem / float font.Em
    let pixels value = int (round (float value * scale))
    let signed pos = (u16 font.Bytes pos ^^^ 32768) - 32768
    let advance id = pixels (u16 font.Bytes (font.Hmtx + 4 * min id (font.Metrics-1)))
    let readGlyph id =
        match decode font id with
        | None -> None
        | Some points -> rasterize points scale (advance id)
    let pcf: Pcf.Font =
        { Metrics = [||]; ReadGlyph = readGlyph; Lookup = fun _ -> None
          DefaultGlyph = Some 0; PixelSize = ppem
          Ascender = pixels (signed (font.Hhea+4)); Descender = pixels (-signed (font.Hhea+6))
          DefaultAdvance = advance 0; Properties = Map.empty; Name = None }
    { Face = Text.BitmapFace pcf; Id = font.RasterId }

let private findCmapFormat4 (data: byte[]) cmap cmapLen =
    if cmap <= 0 || cmapLen < 4 || cmap + cmapLen > data.Length then -1
    else
        let n = u16 data (cmap + 2)
        let mutable best = -1
        let mutable bestPri = 0
        let limit = cmap + cmapLen
        for i = 0 to n - 1 do
            let recOff = cmap + 4 + i * 8
            if recOff + 8 <= limit then
                let pid = u16 data recOff
                let eid = u16 data (recOff + 2)
                let sub = cmap + word data (recOff + 4)
                if sub >= cmap && sub + 16 <= limit && u16 data sub = 4 then
                    let pri = if pid = 3 && eid = 1 then 3 elif pid = 0 && eid = 3 then 2 else 1
                    if pri > bestPri then
                        bestPri <- pri
                        best <- sub
        best

let private cmapLookup4 (data: byte[]) sub (cp: int) : int option =
    if sub < 0 || cp < 0 || cp > 0xFFFF then None
    else
        let segCount = u16 data (sub + 6) / 2
        let endBase = sub + 14
        let startBase = endBase + segCount * 2 + 2
        let deltaBase = startBase + segCount * 2
        let rangeBase = deltaBase + segCount * 2
        if rangeBase + segCount * 2 > data.Length then None
        else
            let mutable lo = 0
            let mutable hi = segCount - 1
            let mutable found = -1
            while lo <= hi && found < 0 do
                let mid = (lo + hi) / 2
                let e = u16 data (endBase + mid * 2)
                if cp > e then lo <- mid + 1
                else
                    let s = u16 data (startBase + mid * 2)
                    if cp < s then hi <- mid - 1
                    else found <- mid
            if found < 0 then None
            else
                let s = u16 data (startBase + found * 2)
                let delta = u16 data (deltaBase + found * 2)
                let roPos = rangeBase + found * 2
                let ro = u16 data roPos
                let gid =
                    if ro = 0 then (cp + delta) &&& 0xFFFF
                    else
                        let gPos = roPos + ro + (cp - s) * 2
                        if gPos + 2 > data.Length then 0
                        else
                            let raw = u16 data gPos
                            if raw = 0 then 0 else (raw + delta) &&& 0xFFFF
                if gid = 0 then None else Some gid

let glyphCount (registry: Registry) handle =
    if handle < 3 || handle-3 >= registry.Faces.Count then 0
    else registry.Faces.[handle-3].Count

let face (registry: Registry) handle ppem =
    if glyphCount registry handle = 0 || ppem < 1 || ppem > 512 then None
    else
        let slot = (handle*31 + ppem) &&& (registry.Strikes.Length-1)
        match registry.Strikes.[slot] with
        | Some (id, size, font) when id = handle && size = ppem -> Some font
        | _ ->
            let font = strike registry.Faces.[handle-3] ppem
            registry.Strikes.[slot] <- Some (handle, ppem, font)
            Some font

/// Multi-size 4x-AA TrueType face with BMP cmap format 4 lookup and exact
/// proportional advances for host UI rendering (Wisp BrowserChrome, wm2 titles).
let scalableFace (registry: Registry) handle : Text.FontData option =
    if glyphCount registry handle = 0 then None
    else
        let f = registry.Faces.[handle - 3]
        let sub = findCmapFormat4 f.Bytes f.Cmap f.CmapLen
        if sub < 0 then None
        else
            let em = float f.Em
            let signed pos = (u16 f.Bytes pos ^^^ 32768) - 32768
            let asc = float (signed (f.Hhea + 4))
            let desc = float (-signed (f.Hhea + 6))
            let lineGap = float (signed (f.Hhea + 8))
            let rawAdvance id = float (u16 f.Bytes (f.Hmtx + 4 * min id (f.Metrics - 1)))
            let sf: Text.ScalableFont =
                { Lookup = fun cp -> cmapLookup4 f.Bytes sub cp
                  DefaultGlyph = Some 0
                  Rasterize = fun id ppem ->
                      if ppem < 1 || ppem > 256 then None
                      else
                          let scale = float ppem / em
                          let advPx = int (round (rawAdvance id * scale))
                          match decode f id with
                          | None -> None
                          | Some points -> rasterize points scale advPx
                  Advance = fun id fontSize -> rawAdvance id * fontSize / em
                  Ascender = fun fontSize -> asc * fontSize / em
                  Descender = fun fontSize -> desc * fontSize / em
                  LineHeight = fun fontSize -> (asc + desc + max 0.0 lineGap) * fontSize / em
                  UnitsPerEm = em }
            Some { Face = Text.ScalableFace sf; Id = f.RasterId - 200000 }

/// TrueType 4x-AA strike with BMP cmap format 4 lookup + scaled metrics for
/// direct host UI rendering (e.g. BrowserChrome) without a separate shaper.
let faceWithLookup (registry: Registry) handle ppem : Text.FontData option =
    if ppem < 1 || ppem > 512 then None
    else scalableFace registry handle
