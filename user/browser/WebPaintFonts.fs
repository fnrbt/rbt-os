// VmEntry delivers font bytes to Browser.Fonts. It is the VM, not the host,
// that shapes text and measures line breaks. Export the mapping and metrics
// of our actual renderer strikes; the bitmaps never cross the boundary.
module WebPaintFonts

open Rbt.Renderer
open Rbt.Stdlib

let regularId = 1
let boldId = 2

let strike (font: Text.FontData) =
    let (Text.BitmapFace pcf) = font.Face
    pcf

// SFNT shaping tables. cmap format 12 stores consecutive runs of codepoints
// and glyph IDs. Reserve ID zero for .notdef even when PCF's first glyph is
// printable; DrawGlyphs reverses this mapping at rasterization time.
let glyphId (font: Pcf.Font) id =
    if id = 0 then Option.defaultValue 0 font.DefaultGlyph else id - 1

let private faceBytes (font: Pcf.Font) =
    let groups = ResizeArray<struct (int * int * int)>()
    let mutable first = -1
    let mutable last = -1
    let mutable startId = 0
    let finish () = if first >= 0 then groups.Add(struct (first, last, startId))
    for cp = 0 to 65535 do
        match Pcf.glyphIndex font cp with
        | Some index ->
            if first < 0 || cp <> last + 1 || index + 1 <> startId + cp - first then
                finish ()
                first <- cp
                startId <- index + 1
            last <- cp
        | None -> ()
    finish ()
    let glyphs = 1 + font.Metrics.Length
    let cmap = 12 + 5 * 16
    let head = cmap + 28 + groups.Count * 12
    let hhea = head + 56
    let hmtx = hhea + 36
    let maxp = hmtx + 4 * glyphs
    let data = Array.zeroCreate<byte> (maxp + 8)
    let u16 pos value =
        data.[pos] <- byte (value >>> 8)
        data.[pos+1] <- byte value
    let u32 pos value =
        u16 pos (value >>> 16)
        u16 (pos+2) value
    let checksum start size =
        let mutable sum = 0u
        for i = 0 to (size + 3) / 4 - 1 do
            let p = start + i * 4
            let word = (uint32 data.[p] <<< 24) ||| (uint32 data.[p+1] <<< 16) |||
                       (uint32 data.[p+2] <<< 8) ||| uint32 data.[p+3]
            sum <- sum + word
        sum
    let table index tag start size =
        let p = 12 + index * 16
        u32 p tag
        u32 (p+4) (int (checksum start size))
        u32 (p+8) start
        u32 (p+12) size
    u32 0 0x10000
    u16 4 5
    u16 6 64
    u16 8 2
    u16 10 16
    u16 (cmap+2) 1
    u16 (cmap+4) 3
    u16 (cmap+6) 10
    u32 (cmap+8) 12
    u16 (cmap+12) 12
    u32 (cmap+16) (head - cmap - 12)
    u32 (cmap+24) groups.Count
    for i = 0 to groups.Count - 1 do
        let struct (lo, hi, id) = groups.[i]
        let p = cmap + 28 + 12 * i
        u32 p lo
        u32 (p+4) hi
        u32 (p+8) id
    u32 head 0x10000
    u32 (head+12) 0x5F0F3CF5
    u16 (head+18) font.PixelSize
    u32 hhea 0x10000
    u16 (hhea+4) font.Ascender
    u16 (hhea+6) (-font.Descender)
    u16 (hhea+34) glyphs
    for i = 0 to glyphs - 1 do
        let metric = font.Metrics.[glyphId font i]
        u16 (hmtx + i*4) metric.CharacterWidth
        u16 (hmtx + i*4 + 2) metric.LeftSideBearing
    u32 maxp 0x5000
    u16 (maxp+4) glyphs
    table 0 0x636D6170 cmap (head-cmap)
    table 1 0x68656164 head 54
    table 2 0x68686561 hhea 36
    table 3 0x686D7478 hmtx (maxp-hmtx)
    table 4 0x6D617870 maxp 6
    u32 (head+8) (int (0xB1B0AFBAu - checksum 0 data.Length))
    data

let private putInt (bytes: byte[]) pos value =
    for i = 0 to 3 do bytes.[pos+i] <- byte (value >>> (8*i))

// Browser.Fonts.buildSpec appends :bold and then optionally :italic.
let private suffix (data: byte[]) start ending (token: string) =
    let pos = ending - token.Length * 2
    let mutable same = pos >= start
    let mutable i = 0
    while same && i < token.Length do
        same <- data.[pos + i*2] = byte token.[i] && data.[pos + i*2 + 1] = 0uy
        i <- i + 1
    same

let private matches (request: byte[]) size (reply: byte[]) =
    let count = BitConverter.ToInt32(request, 1)
    let family = "Noto Sans"
    let stride = 12 + 2 * family.Length
    if count < 1 || count > 64 || reply.Length < 5 + count * stride then -1
    else
        reply.[0] <- 19uy
        putInt reply 1 count
        let mutable pos = 5
        let mutable valid = true
        for i = 0 to count - 1 do
            if size - pos < 4 then valid <- false
            elif valid then
                let units = BitConverter.ToInt32(request, pos)
                pos <- pos + 4
                if units < 0 || units > (size - pos) / 2 then valid <- false
                else
                    let ending = pos + units * 2
                    let stop = if suffix request pos ending ":italic" then ending - 14 else ending
                    let id = if suffix request pos stop ":bold" then boldId else regularId
                    let p = 5 + stride * i
                    putInt reply p id
                    putInt reply (p+4) 1
                    putInt reply (p+8) family.Length
                    for j = 0 to family.Length - 1 do
                        reply.[p+12+2*j] <- byte family.[j]
                        reply.[p+13+2*j] <- 0uy
                    pos <- ending
        if valid && pos = size then 5 + stride * count else -1

let mutable private cachedRegularStrike : Pcf.Font option = None
let mutable private cachedRegularBytes : byte[] = [||]
let mutable private cachedBoldStrike : Pcf.Font option = None
let mutable private cachedBoldBytes : byte[] = [||]

let private cachedFaceBytes (isBold: bool) (font: Text.FontData) : byte[] =
    let pcf = strike font
    if isBold then
        match cachedBoldStrike with
        | Some prev when obj.ReferenceEquals(prev, pcf) && cachedBoldBytes.Length > 0 ->
            cachedBoldBytes
        | _ ->
            let built = faceBytes pcf
            cachedBoldStrike <- Some pcf
            cachedBoldBytes <- built
            built
    else
        match cachedRegularStrike with
        | Some prev when obj.ReferenceEquals(prev, pcf) && cachedRegularBytes.Length > 0 ->
            cachedRegularBytes
        | _ ->
            let built = faceBytes pcf
            cachedRegularStrike <- Some pcf
            cachedRegularBytes <- built
            built

// For a face slice the transport moves the trailing bytes to a VM-owned
// immutable chain, inserts that handle at byte 1, and returns the 9-byte header.
let query regular bold (request: byte[]) size (reply: byte[]) =
    if size < 1 || size > request.Length || reply.Length < 5 then -1
    else
        match request.[0] with
        | 21uy when size = 1 ->
            reply.[0] <- 21uy
            putInt reply 1 regularId
            5
        | 19uy when size >= 5 -> matches request size reply
        | 20uy when size = 13 && reply.Length >= 9 ->
            let id = BitConverter.ToInt32(request, 1)
            let start = BitConverter.ToInt32(request, 5)
            let count = BitConverter.ToInt32(request, 9)
            if (id <> regularId && id <> boldId) || start < 0 || count <= 0 then -1
            else
                let data = cachedFaceBytes (id = boldId) (if id = boldId then bold else regular)
                let length = min count (data.Length - start)
                if length < 0 || length > reply.Length - 9 then -1
                else
                    reply.[0] <- 10uy
                    putInt reply 1 0
                    putInt reply 5 data.Length
                    Array.blit data start reply 9 length
                    9 + length
        | _ -> -1
