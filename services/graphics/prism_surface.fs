/// Off-heap Prism, Sumi and Solstice wallpapers and frosted glass for RBT-OS.
///
/// Full-resolution wallpapers live in immutable off-heap FrozenBuf grants and
/// 1/8-scale blur/atlas tables live in off-heap private buf allocations (Q16
/// fixed-point channels), keeping multi-megabyte pixel buffers completely out
/// of the compositor's Cheney copying heap even at 5K (5120x2880).
module Composit.Shell.PrismSurface

open Rbt.Renderer

let private rootf (v: float32) : float32 = float32 (sqrt (float v))
let inline private unit (v: float32) : float32 = max 0.0f (min 1.0f v)
let inline private channel (v: float32) : uint32 = uint32 (int (unit v * 255.0f + 0.5f))

/// Position hash in 0..1, for frost grain and dithering.
let private speckle (x: int) (y: int) : float32 =
    let a = (uint32 x * 374761393u) ^^^ (uint32 y * 668265263u)
    let b = (a ^^^ (a >>> 13)) * 1274126177u
    float32 (int ((b >>> 20) &&& 0xFFFu)) / 4095.0f

// ---------------------------------------------------------------------------
// Backdrop selection
// ---------------------------------------------------------------------------

[<Literal>]
let private Prism = 0
[<Literal>]
let private Sumi = 1
[<Literal>]
let private Solstice = 2
[<Literal>]
let private Custom = -1

[<Literal>]
let private Cell = 8
[<Literal>]
let private BlurRadius = 3
[<Literal>]
let private Q16Scale = 65536.0f
[<Literal>]
let private Q16Inv = 1.0f / 65536.0f

[<Literal>]
let private MaxBackdrops = 1
[<Literal>]
let private MaxTiles = 6
[<Literal>]
let private MaxTilePixels = 320000

let private styleOf (name: string) : int =
    if name = "sumi" || name = "Sumi" || name = "SUMI" then Sumi
    elif name = "solstice" || name = "Solstice" || name = "SOLSTICE" then Solstice
    else Prism

/// Flat colour shown wherever a painting is unavailable, as 0xFFRRGGBB.
let mattePixel (art: int) : uint32 =
    if art = Sumi then 0xFF2B2A28u
    elif art = Solstice then 0xFFD8C6A9u
    else 0xFF1B2631u

/// Off-heap full-resolution wallpaper handle. When Buf = noFrozenBuf, FillColor
/// is drawn directly with zero off-heap or on-heap pixel memory.
type OffHeapBackdrop =
    { Buf: FrozenBuf
      Width: int
      Height: int
      Stride: int
      FillColor: uint32 }

let private matteOffHeap (art: int) (width: int) (height: int) : OffHeapBackdrop =
    { Buf = noFrozenBuf; Width = width; Height = height; Stride = width * 4; FillColor = mattePixel art }

let private matteFramebuffer (art: int) (width: int) (height: int) : Framebuffer =
    let pixel = mattePixel art
    let r = byte ((pixel >>> 16) &&& 0xFFu)
    let g = byte ((pixel >>> 8) &&& 0xFFu)
    let b = byte (pixel &&& 0xFFu)
    Framebuffer.create width height (Color.rgba r g b 255uy)

/// 1/8-scale blur stored off-heap as Q16 int32[Across * Down * 4] (R, G, B, Clear).
type private OffHeapBlur =
    { Across: int
      Down: int
      Buf: int
      Bytes: int }

/// 1/8-scale graded material atlas stored off-heap as Q16 int32[Columns * Rows * 3] (R, G, B).
type private OffHeapAtlas =
    { Material: int
      Columns: int
      Rows: int
      Buf: int
      Bytes: int }

type private Backdrop =
    { Id: int
      Art: int
      Source: OffHeapBackdrop
      CustomFb: Framebuffer option
      mutable Blur: OffHeapBlur option
      mutable Atlases: OffHeapAtlas list }

type private Tile =
    { Backdrop: int
      Finish: int
      X: int
      Y: int
      Radius: int
      Header: bool
      Image: Framebuffer }

type private SurfaceState =
    { mutable OffHeapArtProvider: (int -> int -> int -> OffHeapBackdrop) option
      mutable FallbackArtProvider: (int -> int -> int -> Framebuffer) option
      mutable Generated: Backdrop list
      mutable Custom: Backdrop list
      mutable Selected: Backdrop option
      mutable Tiles: Tile list
      mutable LastId: int
      mutable Version: int
      mutable WallpaperArt: int
      mutable Material: int }

let private newState () : SurfaceState =
    { OffHeapArtProvider = None
      FallbackArtProvider = None
      Generated = []
      Custom = []
      Selected = None
      Tiles = []
      LastId = 0
      Version = 0
      WallpaperArt = Prism
      Material = Prism }

[<PerProc>]
let private state = newState ()

// ---- Off-heap Q16 int32 buffer helpers (contiguous fast-path + scatter fallback) ----

let inline private bufRdI32 (h: int) (idx: int) : int =
    let off = idx * 4
    let p = bufAtPtr h off 4
    if kIsNull p then 0 else kRd32 p 0<bytes>

let inline private bufWrI32 (h: int) (idx: int) (v: int) : unit =
    let off = idx * 4
    let p = bufAtPtr h off 4
    if not (kIsNull p) then kWr32 p 0<bytes> v

let inline private floatToQ16 (v: float32) : int = int (v * Q16Scale + 0.5f)
let inline private q16ToFloat (v: int) : float32 = float32 v * Q16Inv

let private releaseBackdropResources (b: Backdrop) =
    if b.Source.Buf <> noFrozenBuf then bufFrozenRelease b.Source.Buf
    match b.Blur with
    | Some blur when blur.Buf <> 0 -> bufRelease blur.Buf
    | _ -> ()
    b.Blur <- None
    for atlas in b.Atlases do
        if atlas.Buf <> 0 then bufRelease atlas.Buf
    b.Atlases <- []

let private releaseAllBackdrops (entries: Backdrop list) =
    for b in entries do releaseBackdropResources b

let private newBackdrop art (source: OffHeapBackdrop) (customFb: Framebuffer option) =
    state.LastId <- state.LastId + 1
    { Id = state.LastId; Art = art; Source = source; CustomFb = customFb; Blur = None; Atlases = [] }

let private select (next: Backdrop option) =
    let id (entry: Backdrop option) =
        match entry with
        | Some b -> b.Id
        | None -> 0
    if id next <> id state.Selected then
        state.Selected <- next
        state.Version <- state.Version + 1
        state.Tiles <- []

let backdropVersion () : int = state.Version

let wallpaperName () : string =
    if state.WallpaperArt = Sumi then "sumi"
    elif state.WallpaperArt = Solstice then "solstice"
    else "prism"

let configure (wallpaperName: string) (materialName: string) : unit =
    state.WallpaperArt <- styleOf wallpaperName
    let next = styleOf materialName
    if next <> state.Material then
        state.Material <- next
        state.Version <- state.Version + 1

let private findGenerated art width height =
    List.tryFind (fun (e: Backdrop) -> e.Art = art && e.Source.Width = width && e.Source.Height = height) state.Generated

let private renderOffHeapArt (art: int) (width: int) (height: int) : OffHeapBackdrop =
    match state.OffHeapArtProvider with
    | Some provider ->
        let img = provider art width height
        if img.Width = width && img.Height = height then img
        else
            if img.Buf <> noFrozenBuf then bufFrozenRelease img.Buf
            matteOffHeap art width height
    | None -> matteOffHeap art width height

let private generatedEntry w h : Backdrop =
    match findGenerated state.WallpaperArt w h with
    | Some entry -> entry
    | None ->
        // Release the previous off-heap wallpaper + blur + atlas immediately before allocating the replacement.
        let old = state.Generated
        state.Generated <- []
        match state.Selected with
        | Some current when current.Art <> Custom -> select None
        | _ -> ()
        releaseAllBackdrops old
        let entry = newBackdrop state.WallpaperArt (renderOffHeapArt state.WallpaperArt w h) None
        state.Generated <- [ entry ]
        entry

/// Off-heap wallpaper for an output size; also selects it as the glass backdrop.
/// Zero managed pixel allocation on the Cheney copying heap.
let wallpaperOffHeap (width: int) (height: int) : OffHeapBackdrop =
    let w = if width < 1 then 1 else width
    let h = if height < 1 then 1 else height
    match state.Generated with
    | head :: _ when head.Art = state.WallpaperArt && head.Source.Width = w && head.Source.Height = h ->
        match state.Selected with
        | Some current when current.Id = head.Id -> head.Source
        | _ ->
            select (Some head)
            head.Source
    | _ ->
        let entry = generatedEntry w h
        select (Some entry)
        entry.Source

/// Legacy Framebuffer accessor kept for API compatibility (compositor uses wallpaperOffHeap).
let wallpaper (width: int) (height: int) : Framebuffer =
    let w = if width < 1 then 1 else width
    let h = if height < 1 then 1 else height
    match state.FallbackArtProvider with
    | Some provider -> provider state.WallpaperArt w h
    | None -> matteFramebuffer state.WallpaperArt w h

let selectBackdrop (source: Framebuffer option) : unit =
    match source with
    | Some fb when fb.W > 0 && fb.H > 0 ->
        let same (e: Backdrop) =
            match e.CustomFb with
            | Some existing -> obj.ReferenceEquals(existing, fb)
            | None -> false
        match List.tryFind same state.Custom with
        | Some entry -> select (Some entry)
        | None ->
            let old = state.Custom
            state.Custom <- []
            releaseAllBackdrops old
            let src = { Buf = noFrozenBuf; Width = fb.W; Height = fb.H; Stride = fb.W * 4; FillColor = mattePixel Prism }
            let entry = newBackdrop Custom src (Some fb)
            state.Custom <- [ entry ]
            select (Some entry)
    | _ ->
        let old = state.Custom
        state.Custom <- []
        select None
        releaseAllBackdrops old

let setArtProvider (provider: int -> int -> int -> Framebuffer) : unit =
    state.FallbackArtProvider <- Some provider

let setOffHeapArtProvider (provider: int -> int -> int -> OffHeapBackdrop) : unit =
    state.OffHeapArtProvider <- Some provider
    let old = state.Generated
    state.Generated <- []
    match state.Selected with
    | Some current when current.Art <> Custom -> select None
    | _ -> ()
    releaseAllBackdrops old

/// Report off-heap memory usage: struct (wallpaperBytes, blurAndAtlasBytes).
let offHeapStats () : struct (int64 * int64) =
    let mutable wallBytes = 0L
    let mutable auxBytes = 0L
    let addEntry (b: Backdrop) =
        if b.Source.Buf <> noFrozenBuf then wallBytes <- wallBytes + int64 (bufFrozenLength b.Source.Buf)
        match b.Blur with
        | Some bl -> auxBytes <- auxBytes + int64 bl.Bytes
        | None -> ()
        for a in b.Atlases do auxBytes <- auxBytes + int64 a.Bytes
    for b in state.Generated do addEntry b
    for b in state.Custom do addEntry b
    struct (wallBytes, auxBytes)

// ---------------------------------------------------------------------------
// Glass (off-heap 1/8-scale Q16 Blur & Graded Atlas)
// ---------------------------------------------------------------------------

type private Finish =
    { Saturation: float32
      Tint: float32
      TintR: float32
      TintG: float32
      TintB: float32
      InkR: float32
      InkG: float32
      InkB: float32
      ShineR: float32
      ShineG: float32
      ShineB: float32
      RimFoot: float32
      RimTop: float32
      Wash: float32
      Shade: float32
      Frost: float32 }

let private prismFinish : Finish =
    { Saturation = 0.90f; Tint = 0.70f
      TintR = 0.070f; TintG = 0.102f; TintB = 0.145f
      InkR = 0.055f; InkG = 0.080f; InkB = 0.115f
      ShineR = 0.60f; ShineG = 0.82f; ShineB = 0.86f
      RimFoot = 0.08f; RimTop = 0.13f; Wash = 0.015f; Shade = 0.0f; Frost = 2.0f }

let private sumiFinish : Finish =
    { Saturation = 0.45f; Tint = 0.80f
      TintR = 0.094f; TintG = 0.090f; TintB = 0.086f
      InkR = 0.104f; InkG = 0.100f; InkB = 0.095f
      ShineR = 0.86f; ShineG = 0.82f; ShineB = 0.74f
      RimFoot = 0.06f; RimTop = 0.10f; Wash = 0.012f; Shade = 0.18f; Frost = 3.0f }

let private solsticeFinish : Finish =
    { Saturation = 0.85f; Tint = 0.84f
      TintR = 0.945f; TintG = 0.914f; TintB = 0.862f
      InkR = 0.925f; InkG = 0.890f; InkB = 0.832f
      ShineR = 1.0f; ShineG = 0.976f; ShineB = 0.930f
      RimFoot = 0.14f; RimTop = 0.30f; Wash = 0.10f; Shade = 0.13f; Frost = 2.5f }

let private finishOf (style: int) : Finish =
    if style = Sumi then sumiFinish
    elif style = Solstice then solsticeFinish
    else prismFinish

/// Running box average along a row or column directly in off-heap Q16 int32 bufs.
let private blurLineOffHeap (srcBuf: int) (dstBuf: int) start stride count =
    let final = count - 1
    let divisor = 2 * BlurRadius + 1
    let mutable sum = 0L
    for i = -BlurRadius to BlurRadius do
        sum <- sum + int64 (bufRdI32 srcBuf (start + stride * max 0 (min final i)))
    for i = 0 to final do
        bufWrI32 dstBuf (start + stride * i) (int (sum / int64 divisor))
        sum <- sum + int64 (bufRdI32 srcBuf (start + stride * min final (i + BlurRadius + 1)))
                   - int64 (bufRdI32 srcBuf (start + stride * max 0 (i - BlurRadius)))

/// Downsample and blur a backdrop into an off-heap Q16 int32 buffer.
/// Never allocates a managed pixel or float32 array for the full screen or 1/8 atlas.
let private blurBackdropOffHeap (b: Backdrop) : OffHeapBlur =
    let w = max 1 b.Source.Width
    let h = max 1 b.Source.Height
    let columns = (w + Cell - 1) / Cell
    let rows = (h + Cell - 1) / Cell
    let cellCount = columns * rows
    let bytes = cellCount * 16
    let cellsBuf = bufAllocPrivate (bytes * 1<bytes>)
    if cellsBuf = 0 then
        { Across = 0; Down = 0; Buf = 0; Bytes = 0 }
    else
        match b.Source.Buf <> noFrozenBuf, b.CustomFb with
        | true, _ ->
            // Stream up to Cell (8) rows at a time from FrozenBuf through a tiny off-heap strip.
            let rowBytes = b.Source.Stride
            let stripBuf = bufAllocPrivate (rowBytes * Cell * 1<bytes>)
            let stripPtr = if stripBuf <> 0 then bufAddrPtr stripBuf else kptrNull
            if not (kIsNull stripPtr) then
                for cy = 0 to rows - 1 do
                    let y0 = cy * Cell
                    let y1 = min h (y0 + Cell) - 1
                    let stripH = y1 - y0 + 1
                    if bufFrozenCopyOut b.Source.Buf (y0 * rowBytes * 1<bytes>) stripPtr (stripH * rowBytes * 1<bytes>) then
                        for cx = 0 to columns - 1 do
                            let x0 = cx * Cell
                            let x1 = min w (x0 + Cell) - 1
                            let mutable a = 0
                            let mutable r = 0
                            let mutable g = 0
                            let mutable bl = 0
                            for dy = 0 to stripH - 1 do
                                let rowOff = dy * rowBytes
                                for x = x0 to x1 do
                                    let p = uint32 (kRd32 stripPtr ((rowOff + x * 4) * 1<bytes>))
                                    a <- a + int (p >>> 24)
                                    r <- r + int ((p >>> 16) &&& 0xFFu)
                                    g <- g + int ((p >>> 8) &&& 0xFFu)
                                    bl <- bl + int (p &&& 0xFFu)
                            let weight = 1.0f / (255.0f * float32 (stripH * (x1 - x0 + 1)))
                            let clear = 1.0f - float32 a * weight
                            let i = (cy * columns + cx) * 4
                            bufWrI32 cellsBuf i (floatToQ16 (float32 r * weight + prismFinish.InkR * clear))
                            bufWrI32 cellsBuf (i + 1) (floatToQ16 (float32 g * weight + prismFinish.InkG * clear))
                            bufWrI32 cellsBuf (i + 2) (floatToQ16 (float32 bl * weight + prismFinish.InkB * clear))
                            bufWrI32 cellsBuf (i + 3) (floatToQ16 clear)
            if stripBuf <> 0 then bufRelease stripBuf
        | false, Some fb ->
            let px = fb.Px
            for cy = 0 to rows - 1 do
                let y0 = cy * Cell
                let y1 = min h (y0 + Cell) - 1
                for cx = 0 to columns - 1 do
                    let x0 = cx * Cell
                    let x1 = min w (x0 + Cell) - 1
                    let mutable a = 0
                    let mutable r = 0
                    let mutable g = 0
                    let mutable bl = 0
                    for y = y0 to y1 do
                        let row = y * w
                        for x = x0 to x1 do
                            let p = px.[row + x]
                            a <- a + int (p >>> 24)
                            r <- r + int ((p >>> 16) &&& 0xFFu)
                            g <- g + int ((p >>> 8) &&& 0xFFu)
                            bl <- bl + int (p &&& 0xFFu)
                    let weight = 1.0f / (255.0f * float32 ((y1 - y0 + 1) * (x1 - x0 + 1)))
                    let clear = 1.0f - float32 a * weight
                    let i = (cy * columns + cx) * 4
                    bufWrI32 cellsBuf i (floatToQ16 (float32 r * weight + prismFinish.InkR * clear))
                    bufWrI32 cellsBuf (i + 1) (floatToQ16 (float32 g * weight + prismFinish.InkG * clear))
                    bufWrI32 cellsBuf (i + 2) (floatToQ16 (float32 bl * weight + prismFinish.InkB * clear))
                    bufWrI32 cellsBuf (i + 3) (floatToQ16 clear)
        | false, None ->
            // Flat matte colour: uniform cells with zero pixel scan needed.
            let p = b.Source.FillColor
            let rf = floatToQ16 (float32 ((p >>> 16) &&& 0xFFu) / 255.0f)
            let gf = floatToQ16 (float32 ((p >>> 8) &&& 0xFFu) / 255.0f)
            let bf = floatToQ16 (float32 (p &&& 0xFFu) / 255.0f)
            for cell = 0 to cellCount - 1 do
                let i = cell * 4
                bufWrI32 cellsBuf i rf
                bufWrI32 cellsBuf (i + 1) gf
                bufWrI32 cellsBuf (i + 2) bf
                bufWrI32 cellsBuf (i + 3) 0
        // Three box passes per axis in off-heap scratch, released immediately after.
        let scratchBuf = bufAllocPrivate (bytes * 1<bytes>)
        if scratchBuf <> 0 then
            for _ in 1 .. 3 do
                for c = 0 to 3 do
                    for y = 0 to rows - 1 do blurLineOffHeap cellsBuf scratchBuf (y * columns * 4 + c) 4 columns
                    for x = 0 to columns - 1 do blurLineOffHeap scratchBuf cellsBuf (x * 4 + c) (columns * 4) rows
            bufRelease scratchBuf
        { Across = columns; Down = rows; Buf = cellsBuf; Bytes = bytes }

let private gradeAtlasOffHeap (style: int) (blur: OffHeapBlur) : OffHeapAtlas =
    if blur.Buf = 0 || blur.Across <= 0 || blur.Down <= 0 then
        { Material = style; Columns = 0; Rows = 0; Buf = 0; Bytes = 0 }
    else
        let finish = finishOf style
        let columns = blur.Across
        let rows = blur.Down
        let bytes = columns * rows * 12
        let atlasBuf = bufAllocPrivate (bytes * 1<bytes>)
        if atlasBuf = 0 then
            { Material = style; Columns = 0; Rows = 0; Buf = 0; Bytes = 0 }
        else
            let inkR = finish.InkR - prismFinish.InkR
            let inkG = finish.InkG - prismFinish.InkG
            let inkB = finish.InkB - prismFinish.InkB
            for cell = 0 to columns * rows - 1 do
                let i = cell * 3
                let j = cell * 4
                let clear = q16ToFloat (bufRdI32 blur.Buf (j + 3))
                let r = q16ToFloat (bufRdI32 blur.Buf j) + inkR * clear
                let g = q16ToFloat (bufRdI32 blur.Buf (j + 1)) + inkG * clear
                let b = q16ToFloat (bufRdI32 blur.Buf (j + 2)) + inkB * clear
                let grey = 0.2126f * r + 0.7152f * g + 0.0722f * b
                let r = unit (grey + (r - grey) * finish.Saturation)
                let g = unit (grey + (g - grey) * finish.Saturation)
                let b = unit (grey + (b - grey) * finish.Saturation)
                bufWrI32 atlasBuf i (floatToQ16 (r + (finish.TintR - r) * finish.Tint))
                bufWrI32 atlasBuf (i + 1) (floatToQ16 (g + (finish.TintG - g) * finish.Tint))
                bufWrI32 atlasBuf (i + 2) (floatToQ16 (b + (finish.TintB - b) * finish.Tint))
            { Material = style; Columns = columns; Rows = rows; Buf = atlasBuf; Bytes = bytes }

let private blurOf (backdrop: Backdrop) : OffHeapBlur =
    match backdrop.Blur with
    | Some blur -> blur
    | None ->
        let blur = blurBackdropOffHeap backdrop
        backdrop.Blur <- Some blur
        blur

let private atlasOf (style: int) (backdrop: Backdrop) : OffHeapAtlas =
    match List.tryFind (fun (a: OffHeapAtlas) -> a.Material = style) backdrop.Atlases with
    | Some atlas -> atlas
    | None ->
        let atlas = gradeAtlasOffHeap style (blurOf backdrop)
        backdrop.Atlases <- atlas :: backdrop.Atlases
        atlas

let private cut (finish: Finish) (atlas: OffHeapAtlas) limitX limitY screenX screenY width height radius header : Framebuffer =
    let pixels = Array.zeroCreate<uint32> (width * height)
    let hasAtlas = atlas.Buf <> 0 && atlas.Columns > 0 && atlas.Rows > 0 && limitX > 0 && limitY > 0
    let inkR = finish.InkR
    let inkG = finish.InkG
    let inkB = finish.InkB
    let shineR = finish.ShineR
    let shineG = finish.ShineG
    let shineB = finish.ShineB
    let frost = finish.Frost
    let w = float32 width
    let h = float32 height
    let rad = float32 radius
    for y = 0 to height - 1 do
        let top = float32 y + 0.5f
        let edgeY = if header then top else min top (h - top)
        let fall = 1.0f - top / h
        let rimLight = finish.RimFoot + finish.RimTop * fall * fall
        let wash = finish.Wash * max 0.0f (1.0f - top / 14.0f)
        let foot = if header then 0.0f else finish.Shade * max 0.0f (1.0f - (h - top) / 18.0f)
        let keepR = 1.0f - 0.60f * foot
        let keepG = 1.0f - 0.78f * foot
        let keepB = 1.0f - foot
        let sy = screenY + y
        let rowInside = hasAtlas && sy >= 0 && sy < limitY
        let ay = if rowInside then max 0.0f (min (float32 (atlas.Rows - 1)) ((float32 sy + 0.5f) / float32 Cell - 0.5f)) else 0.0f
        let iy = int ay
        let ty = ay - float32 iy
        let upper = iy * atlas.Columns
        let lower = if hasAtlas then (min (atlas.Rows - 1) (iy + 1)) * atlas.Columns else 0
        for x = 0 to width - 1 do
            let left = float32 x + 0.5f
            let edgeX = min left (w - left)
            let inside =
                if edgeX < rad && edgeY < rad then
                    let dx = rad - edgeX
                    let dy = rad - edgeY
                    rad - rootf (dx * dx + dy * dy)
                else min edgeX edgeY
            let coverage = unit (inside + 0.5f)
            if coverage > 0.0f then
                let mutable r = inkR
                let mutable g = inkG
                let mutable b = inkB
                let sx = screenX + x
                if rowInside && sx >= 0 && sx < limitX then
                    let ax = max 0.0f (min (float32 (atlas.Columns - 1)) ((float32 sx + 0.5f) / float32 Cell - 0.5f))
                    let ix = int ax
                    let tx = ax - float32 ix
                    let jx = min (atlas.Columns - 1) (ix + 1)
                    let p00 = (upper + ix) * 3
                    let p10 = (upper + jx) * 3
                    let p01 = (lower + ix) * 3
                    let p11 = (lower + jx) * 3
                    let w00 = (1.0f - tx) * (1.0f - ty)
                    let w10 = tx * (1.0f - ty)
                    let w01 = (1.0f - tx) * ty
                    let w11 = tx * ty
                    r <- q16ToFloat (bufRdI32 atlas.Buf p00) * w00 + q16ToFloat (bufRdI32 atlas.Buf p10) * w10
                         + q16ToFloat (bufRdI32 atlas.Buf p01) * w01 + q16ToFloat (bufRdI32 atlas.Buf p11) * w11
                    g <- q16ToFloat (bufRdI32 atlas.Buf (p00 + 1)) * w00 + q16ToFloat (bufRdI32 atlas.Buf (p10 + 1)) * w10
                         + q16ToFloat (bufRdI32 atlas.Buf (p01 + 1)) * w01 + q16ToFloat (bufRdI32 atlas.Buf (p11 + 1)) * w11
                    b <- q16ToFloat (bufRdI32 atlas.Buf (p00 + 2)) * w00 + q16ToFloat (bufRdI32 atlas.Buf (p10 + 2)) * w10
                         + q16ToFloat (bufRdI32 atlas.Buf (p01 + 2)) * w01 + q16ToFloat (bufRdI32 atlas.Buf (p11 + 2)) * w11
                let shine = wash + rimLight * unit (1.5f - inside)
                let dither = (speckle sx sy - 0.5f) / 255.0f * frost
                r <- r * keepR
                g <- g * keepG
                b <- b * keepB
                let red = r + (shineR - r) * shine + dither
                let green = g + (shineG - g) * shine + dither
                let blue = b + (shineB - b) * shine + dither
                pixels.[y * width + x] <-
                    (channel coverage <<< 24)
                    ||| (channel (unit red * coverage) <<< 16)
                    ||| (channel (unit green * coverage) <<< 8)
                    ||| channel (unit blue * coverage)
    Framebuffer.ofArray pixels width height

let rec private trimTiles count budget (items: Tile list) =
    match items with
    | tile :: rest when count > 0 ->
        let left = budget - tile.Image.W * tile.Image.H
        if left < 0 then [] else tile :: trimTiles (count - 1) left rest
    | _ -> []

let rec private findTile backdrop style x y w h radius header (items: Tile list) : Tile list =
    match items with
    | t :: rest ->
        if t.Backdrop = backdrop && t.Finish = style && t.X = x && t.Y = y && t.Radius = radius
           && t.Header = header && t.Image.W = w && t.Image.H = h then items
        else findTile backdrop style x y w h radius header rest
    | [] -> items

let private emptyAtlas : OffHeapAtlas = { Material = Prism; Columns = 0; Rows = 0; Buf = 0; Bytes = 0 }

let private glassTile header screenX screenY width height radius =
    let w = max 1 width
    let h = max 1 height
    let radius = max 0 (min radius (min (w / 2) (if header then h else h / 2)))
    let backdrop =
        match state.Selected with
        | Some b -> b.Id
        | None -> 0
    let style = if header then Prism else state.Material
    match findTile backdrop style screenX screenY w h radius header state.Tiles with
    | tile :: _ -> tile.Image
    | [] ->
        let budget = MaxTilePixels - w * h
        if budget >= 0 then state.Tiles <- trimTiles (MaxTiles - 1) budget state.Tiles
        let image =
            match state.Selected with
            | Some b -> cut (finishOf style) (atlasOf style b) b.Source.Width b.Source.Height screenX screenY w h radius header
            | None -> cut (finishOf style) emptyAtlas 0 0 screenX screenY w h radius header
        if budget >= 0 then
            state.Tiles <-
                { Backdrop = backdrop; Finish = style; X = screenX; Y = screenY; Radius = radius; Header = header; Image = image }
                :: state.Tiles
        image

let glass (screenX: int) (screenY: int) (width: int) (height: int) (radius: int) : Framebuffer =
    glassTile false screenX screenY width height radius

let headerGlass (screenX: int) (screenY: int) (width: int) (height: int) (radius: int) : Framebuffer =
    glassTile true screenX screenY width height radius

// Isolate per-process desktop state cleanly across child spawns (Services.withoutDesktop).
do Services.isolate (fun () -> state.OffHeapArtProvider) (fun v -> state.OffHeapArtProvider <- v) (fun () -> None)
do Services.isolate (fun () -> state.FallbackArtProvider) (fun v -> state.FallbackArtProvider <- v) (fun () -> None)
do Services.isolate (fun () -> state.Generated) (fun v -> state.Generated <- v) (fun () -> [])
do Services.isolate (fun () -> state.Custom) (fun v -> state.Custom <- v) (fun () -> [])
do Services.isolate (fun () -> state.Selected) (fun v -> state.Selected <- v) (fun () -> None)
do Services.isolate (fun () -> state.Tiles) (fun v -> state.Tiles <- v) (fun () -> [])
do Services.isolate (fun () -> state.LastId) (fun v -> state.LastId <- v) (fun () -> 0)
do Services.isolate (fun () -> state.Version) (fun v -> state.Version <- v) (fun () -> 0)
do Services.isolate (fun () -> state.WallpaperArt) (fun v -> state.WallpaperArt <- v) (fun () -> Prism)
do Services.isolate (fun () -> state.Material) (fun v -> state.Material <- v) (fun () -> Prism)
