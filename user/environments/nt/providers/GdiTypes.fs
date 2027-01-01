/// Strongly-typed Pure-F# GDI32 handle table, object model, DC state stack,
/// and capability-isolated display DC policy for rbt_nt.dll.
///
/// Architectural invariants:
/// - Anti-Seam #1: Small GDI metadata (GdiObj, DCState, handle table, clip rects, fonts)
///   lives in clean typed F# objects inside rbt_nt.dll's unified managed heap.
/// - Off-heap bulk pixel buffers: ALL HBITMAP / DIBSection / surface pixel storage lives
///   strictly off-heap via RbtGdiMem.allocatePages / freePages (never byte[] on GC heap!),
///   with deterministic free on DeleteObject.
/// - Anti-Seam #4: Display/screen DCs created without an explicit surface capability are
///   IsolatedDisplayDCs and can NEVER read host framebuffer pixels.
module RbtGdiTypes

open EnvironmentBuffers
open RbtGdiMem

// ---- Win32 GDI Constants ----

// Stock Objects (0..19)
[<Literal>]
let WHITE_BRUSH = 0
[<Literal>]
let LTGRAY_BRUSH = 1
[<Literal>]
let GRAY_BRUSH = 2
[<Literal>]
let DKGRAY_BRUSH = 3
[<Literal>]
let BLACK_BRUSH = 4
[<Literal>]
let NULL_BRUSH = 5
[<Literal>]
let WHITE_PEN = 6
[<Literal>]
let BLACK_PEN = 7
[<Literal>]
let NULL_PEN = 8
[<Literal>]
let OEM_FIXED_FONT = 10
[<Literal>]
let ANSI_FIXED_FONT = 11
[<Literal>]
let ANSI_VAR_FONT = 12
[<Literal>]
let SYSTEM_FONT = 13
[<Literal>]
let DEVICE_DEFAULT_FONT = 14
[<Literal>]
let DEFAULT_PALETTE = 15
[<Literal>]
let SYSTEM_FIXED_FONT = 16
[<Literal>]
let DEFAULT_GUI_FONT = 17
[<Literal>]
let DC_BRUSH = 18
[<Literal>]
let DC_PEN = 19
[<Literal>]
let STOCK_LAST = 19

// Object Types (GetObjectType / GetCurrentObject)
[<Literal>]
let OBJ_PEN = 1
[<Literal>]
let OBJ_BRUSH = 2
[<Literal>]
let OBJ_DC = 3
[<Literal>]
let OBJ_METADC = 4
[<Literal>]
let OBJ_PAL = 5
[<Literal>]
let OBJ_FONT = 6
[<Literal>]
let OBJ_BITMAP = 7
[<Literal>]
let OBJ_REGION = 8
[<Literal>]
let OBJ_MEMDC = 10
[<Literal>]
let OBJ_EXTPEN = 11

// Brush Styles
[<Literal>]
let BS_SOLID = 0
[<Literal>]
let BS_NULL = 1
[<Literal>]
let BS_HATCHED = 2
[<Literal>]
let BS_PATTERN = 3

// Hatch Styles
[<Literal>]
let HS_HORIZONTAL = 0
[<Literal>]
let HS_VERTICAL = 1
[<Literal>]
let HS_FDIAGONAL = 2
[<Literal>]
let HS_BDIAGONAL = 3
[<Literal>]
let HS_CROSS = 4
[<Literal>]
let HS_DIAGCROSS = 5

// Pen Styles
[<Literal>]
let PS_SOLID = 0
[<Literal>]
let PS_DASH = 1
[<Literal>]
let PS_DOT = 2
[<Literal>]
let PS_DASHDOT = 3
[<Literal>]
let PS_DASHDOTDOT = 4
[<Literal>]
let PS_NULL = 5
[<Literal>]
let PS_INSIDEFRAME = 6

// ROP2 Codes
[<Literal>]
let R2_BLACK = 1
[<Literal>]
let R2_NOTMERGEPEN = 2
[<Literal>]
let R2_MASKNOTPEN = 3
[<Literal>]
let R2_NOTCOPYPEN = 4
[<Literal>]
let R2_MASKPENNOT = 5
[<Literal>]
let R2_NOT = 6
[<Literal>]
let R2_XORPEN = 7
[<Literal>]
let R2_NOTMASKPEN = 8
[<Literal>]
let R2_MASKPEN = 9
[<Literal>]
let R2_NOTXORPEN = 10
[<Literal>]
let R2_NOP = 11
[<Literal>]
let R2_MERGENOTPEN = 12
[<Literal>]
let R2_COPYPEN = 13
[<Literal>]
let R2_MERGEPENNOT = 14
[<Literal>]
let R2_MERGEPEN = 15
[<Literal>]
let R2_WHITE = 16

// ROP3 Codes
[<Literal>]
let SRCCOPY = 0x00CC0020u
[<Literal>]
let SRCPAINT = 0x00EE0086u
[<Literal>]
let SRCAND = 0x008800C6u
[<Literal>]
let SRCINVERT = 0x00660046u
[<Literal>]
let SRCERASE = 0x00440328u
[<Literal>]
let NOTSRCCOPY = 0x00330008u
[<Literal>]
let NOTSRCERASE = 0x001100A6u
[<Literal>]
let MERGECOPY = 0x00C000CAu
[<Literal>]
let MERGEPAINT = 0x00BB0226u
[<Literal>]
let PATCOPY = 0x00F00021u
[<Literal>]
let PATPAINT = 0x00FB0A09u
[<Literal>]
let PATINVERT = 0x005A0049u
[<Literal>]
let DSTINVERT = 0x00550009u
[<Literal>]
let BLACKNESS = 0x00000042u
[<Literal>]
let WHITENESS = 0x00FF0062u

// Region combine modes & complexity results
[<Literal>]
let RGN_AND = 1
[<Literal>]
let RGN_OR = 2
[<Literal>]
let RGN_XOR = 3
[<Literal>]
let RGN_DIFF = 4
[<Literal>]
let RGN_COPY = 5

[<Literal>]

let RGN_ERROR = 0
[<Literal>]
let NULLREGION = 1
[<Literal>]
let SIMPLEREGION = 2
[<Literal>]
let COMPLEXREGION = 3

// Background modes, text align, ETO flags
[<Literal>]
let TRANSPARENT = 1
[<Literal>]
let OPAQUE = 2

[<Literal>]

let ETO_OPAQUE = 0x0002
[<Literal>]
let ETO_CLIPPED = 0x0004

[<Literal>]

let TA_NOUPDATECP = 0
[<Literal>]
let TA_UPDATECP = 1
[<Literal>]
let TA_LEFT = 0
[<Literal>]
let TA_RIGHT = 2
[<Literal>]
let TA_CENTER = 6
[<Literal>]
let TA_TOP = 0
[<Literal>]
let TA_BOTTOM = 8
[<Literal>]
let TA_BASELINE = 24

// Map modes, fill modes, stretch modes, graphics modes
[<Literal>]
let MM_TEXT = 1
[<Literal>]
let MM_LOMETRIC = 2
[<Literal>]
let MM_HIMETRIC = 3
[<Literal>]
let MM_LOENGLISH = 4
[<Literal>]
let MM_HIENGLISH = 5
[<Literal>]
let MM_TWIPS = 6
[<Literal>]
let MM_ISOTROPIC = 7
[<Literal>]
let MM_ANISOTROPIC = 8

[<Literal>]

let ALTERNATE = 1
[<Literal>]
let WINDING = 2

[<Literal>]

let BLACKONWHITE = 1
[<Literal>]
let WHITEONBLACK = 2
[<Literal>]
let COLORONCOLOR = 3
[<Literal>]
let HALFTONE = 4

[<Literal>]

let GM_COMPATIBLE = 1
[<Literal>]
let GM_ADVANCED = 2

[<Literal>]

let CLR_INVALID = 0xFFFFFFFFu

// Device caps indices
[<Literal>]
let DRIVERVERSION = 0
[<Literal>]
let TECHNOLOGY = 2
[<Literal>]
let HORZSIZE = 4
[<Literal>]
let VERTSIZE = 6
[<Literal>]
let HORZRES = 8
[<Literal>]
let VERTRES = 10
[<Literal>]
let BITSPIXEL = 12
[<Literal>]
let PLANES = 14
[<Literal>]
let NUMBRUSHES = 16
[<Literal>]
let NUMPENS = 18
[<Literal>]
let NUMFONTS = 22
[<Literal>]
let NUMCOLORS = 24
[<Literal>]
let RASTERCAPS = 38
[<Literal>]
let ASPECTX = 40
[<Literal>]
let ASPECTY = 42
[<Literal>]
let ASPECTXY = 44
[<Literal>]
let LOGPIXELSX = 88
[<Literal>]
let LOGPIXELSY = 90
[<Literal>]
let SIZEPALETTE = 104
[<Literal>]
let NUMRESERVED = 106
[<Literal>]
let COLORRES = 108
[<Literal>]
let SHADEBLENDCAPS = 120

// ---- Color Conversion ----

/// Convert Win32 COLORREF (0x00BBGGRR) to internal BGRA32 (0xAARRGGBB, alpha=0xFF).
let inline colorRefToBgra (cr: uint32) : uint32 =
    let r = cr &&& 0xFFu
    let g = (cr >>> 8) &&& 0xFFu
    let b = (cr >>> 16) &&& 0xFFu
    0xFF000000u ||| (r <<< 16) ||| (g <<< 8) ||| b

/// Convert internal BGRA32 (0xAARRGGBB) to Win32 COLORREF (0x00BBGGRR).
let inline bgraToColorRef (bgra: uint32) : uint32 =
    let b = bgra &&& 0xFFu
    let g = (bgra >>> 8) &&& 0xFFu
    let r = (bgra >>> 16) &&& 0xFFu
    (b <<< 16) ||| (g <<< 8) ||| r

/// Make Win32 COLORREF from RGB channels.
let inline makeRgb (r: int) (g: int) (b: int) : uint32 =
    (uint32 (r &&& 0xFF)) ||| ((uint32 (g &&& 0xFF)) <<< 8) ||| ((uint32 (b &&& 0xFF)) <<< 16)

// ---- Core Strongly-Typed Geometry & GDI Objects ----

type GdiRect =
    { Left: int
      Top: int
      Right: int
      Bottom: int }

type GdiPoint =
    { X: int
      Y: int }

type GdiXForm =
    { M11: float32
      M12: float32
      M21: float32
      M22: float32
      Dx: float32
      Dy: float32 }

let identityXForm : GdiXForm =
    { M11 = 1.0f; M12 = 0.0f; M21 = 0.0f; M22 = 1.0f; Dx = 0.0f; Dy = 0.0f }

/// Off-heap backed bitmap: pixel storage lives strictly at `Bits` backed by canonical
/// `EnvironmentBuffers.BufRef` (zero pixel bytes on moving GC heap; GC cleaner automatically
/// reclaims pages if dropped, with optional deterministic release on Win32 DeleteObject).
type GdiBitmap =
    { Width: int
      Height: int
      Bpp: int
      Stride: int
      TopDown: bool
      IsDib: bool
      mutable Bits: int64
      mutable BitsPages: int
      mutable Buf: BufRef option
      OwnsBits: bool
      mutable Palette: uint32[] // <= 256 BGRA32 entries for indexed bitmaps
      IsStock: bool
      mutable SelectedCount: int }

type GdiPen =
    { Style: int
      Width: int
      Color: uint32 // COLORREF 0x00BBGGRR
      IsExtPen: bool
      IsStock: bool
      IsDCPen: bool
      mutable SelectedCount: int }

type GdiBrush =
    { Style: int
      Color: uint32 // COLORREF 0x00BBGGRR
      Hatch: int
      Pattern: GdiBitmap option
      IsStock: bool
      IsDCBrush: bool
      mutable SelectedCount: int }

type GdiFont =
    { Height: int
      Width: int
      Escapement: int
      Orientation: int
      Weight: int
      Italic: bool
      Underline: bool
      StrikeOut: bool
      CharSet: int
      OutPrecision: int
      ClipPrecision: int
      Quality: int
      PitchAndFamily: int
      FaceChars: int[] // UTF-16 code units (up to 31 chars)
      PixelHeight: int
      IsFixedPitch: bool
      IsStock: bool
      mutable SelectedCount: int }

type GdiRegion =
    { mutable Rects: GdiRect[] } // Normalized non-overlapping Y-X bands

type GdiPalette =
    { mutable Entries: uint32[] // COLORREF entries
      IsStock: bool
      mutable SelectedCount: int }

type GdiObj =
    | ObjBitmap of GdiBitmap
    | ObjPen of GdiPen
    | ObjBrush of GdiBrush
    | ObjFont of GdiFont
    | ObjRegion of GdiRegion
    | ObjPalette of GdiPalette

type DCKind =
    | MemoryDC
    | SurfaceDC of GdiBitmap
    /// Capability-gated display DC: NEVER reads host framebuffer pixels!
    | IsolatedDisplayDC

type DCState =
    { mutable BitmapH: int64
      mutable PenH: int64
      mutable BrushH: int64
      mutable FontH: int64
      mutable PaletteH: int64
      /// None = no user clip region (full surface); Some rects = explicit clip region in device coords
      mutable ClipRects: GdiRect[] option
      mutable PenX: int
      mutable PenY: int
      mutable TextColor: uint32
      mutable BkColor: uint32
      mutable BkMode: int
      mutable TextAlign: int
      mutable Rop2: int
      mutable MapMode: int
      mutable PolyFillMode: int
      mutable StretchMode: int
      mutable GraphicsMode: int
      mutable Layout: int
      mutable DCBrushColor: uint32
      mutable DCPenColor: uint32
      mutable BrushOrgX: int
      mutable BrushOrgY: int
      mutable ViewportOrgX: int
      mutable ViewportOrgY: int
      mutable ViewportExtX: int
      mutable ViewportExtY: int
      mutable WindowOrgX: int
      mutable WindowOrgY: int
      mutable WindowExtX: int
      mutable WindowExtY: int
      mutable WorldTransform: GdiXForm }

type GdiDC =
    { Kind: DCKind
      DefaultBitmapH: int64
      mutable State: DCState
      mutable SavedStack: DCState option[]
      mutable SavedDepth: int
      mutable Width: int
      mutable Height: int
      // Recorded vector path state (BeginPath / EndPath / StrokePath / FillPath)
      mutable PathOpen: bool
      mutable PathClosed: bool
      mutable PathPts: GdiPoint[]
      mutable PathCount: int
      mutable PathSubStarts: int[]
      mutable PathSubCount: int }

// ---- Handle Encoding ----
// Stock objects:   0x80000000L | stockIndex (0..19)
// Default 1x1 BM:  0x80000100L (internal 1x1 monochrome bitmap for fresh MemoryDCs)
// DC handles:      0x00010000L | (gen <<< 20) | slot
// Object handles:  0x00020000L | (gen <<< 20) | slot

[<Literal>]

let private MaxDcs = 1024
[<Literal>]
let private MaxObjs = 8192
[<Literal>]
let private MaxSavedStack = 64

[<Literal>]

let private TagStock = 0x80000000L
[<Literal>]
let private TagDC = 0x00010000L
[<Literal>]
let private TagObj = 0x00020000L
[<Literal>]
let DefaultMonoBitmapHandle = 0x80000100L

type private DcSlot =
    { mutable Gen: int
      mutable Value: GdiDC option }

type private ObjSlot =
    { mutable Gen: int
      mutable Value: GdiObj option }

let private makeDefaultPaletteEntries () : uint32[] =
    [| 0x000000u; 0x000080u; 0x008000u; 0x008080u
       0x800000u; 0x800080u; 0x808000u; 0xC0C0C0u
       0xC0DCC0u; 0xF0CAA6u; 0xF0FBFFu; 0xA4A0A0u
       0x808080u; 0x0000FFu; 0x00FF00u; 0x00FFFFu
       0xFF0000u; 0xFF00FFu; 0xFFFF00u; 0xFFFFFFu |]

let private makeStockFont (face: string) (pxHeight: int) (weight: int) (fixedPitch: bool) : GdiFont =
    { Height = -pxHeight
      Width = 0
      Escapement = 0
      Orientation = 0
      Weight = weight
      Italic = false
      Underline = false
      StrikeOut = false
      CharSet = 1 // DEFAULT_CHARSET
      OutPrecision = 0
      ClipPrecision = 0
      Quality = 0
      PitchAndFamily = if fixedPitch then 0x31 else 0x22
      FaceChars = stringToCodeUnits face
      PixelHeight = pxHeight
      IsFixedPitch = fixedPitch
      IsStock = true
      SelectedCount = 0 }

let computeStride (w: int) (bpp: int) : int =
    if w <= 0 || bpp <= 0 then 0
    else
        let bits = int64 w * int64 bpp
        if bits > 0x7FFFFFF0L then -1
        else int (((bits + 31L) / 32L) * 4L)

let private makeDefaultBitmapPalette (bpp: int) : uint32[] =
    if bpp = 1 then
        [| 0xFF000000u; 0xFFFFFFFFu |]
    elif bpp = 4 then
        let p : uint32[] = Array.zeroCreate 16
        let d = makeDefaultPaletteEntries ()
        for i = 0 to 15 do p.[i] <- colorRefToBgra d.[i]
        p
    elif bpp = 8 then
        let p : uint32[] = Array.zeroCreate 256
        for i = 0 to 255 do
            let c = uint32 i
            p.[i] <- 0xFF000000u ||| (c <<< 16) ||| (c <<< 8) ||| c
        p
    else
        Array.zeroCreate 0

/// Allocate a new off-heap cleaner-backed GdiBitmap via EnvironmentBuffers.BufRef.
/// Returns None if dimensions are invalid or OOM.
let allocBitmapRecord (w: int) (h: int) (bpp: int) (topDown: bool) (isDib: bool) (isStock: bool) : GdiBitmap option =
    if w <= 0 || h <= 0 || (bpp <> 1 && bpp <> 4 && bpp <> 8 && bpp <> 16 && bpp <> 24 && bpp <> 32) then
        None
    else
        let stride = computeStride w bpp
        if stride <= 0 then
            None
        else
            let totalBytes = int64 stride * int64 h
            let pages = pagesFor totalBytes
            if pages <= 0 then
                None
            else
                let allocBytes = int64 pages * PageBytes
                match allocOffHeapBuf allocBytes with
                | None -> None
                | Some bufRef ->
                    let bits = EnvironmentBuffers.addr bufRef
                    if bits = 0L then
                        releaseOffHeapBuf bufRef
                        None
                    else
                        Some
                            { Width = w
                              Height = h
                              Bpp = bpp
                              Stride = stride
                              TopDown = topDown
                              IsDib = isDib
                              Bits = bits
                              BitsPages = pages
                              Buf = Some bufRef
                              OwnsBits = true
                              Palette = makeDefaultBitmapPalette bpp
                              IsStock = isStock
                              SelectedCount = 0 }

/// Wrap an externally owned off-heap surface buffer (e.g. capability-granted window framebuffer).
let wrapExternalSurface (w: int) (h: int) (stride: int) (bits: int64) (topDown: bool) : GdiBitmap option =
    if w <= 0 || h <= 0 || stride < w * 4 || not (validRange bits (int64 stride * int64 h)) then
        None
    else
        Some
            { Width = w
              Height = h
              Bpp = 32
              Stride = stride
              TopDown = topDown
              IsDib = true
              Bits = bits
              BitsPages = 0
              Buf = None
              OwnsBits = false
              Palette = Array.zeroCreate 0
              IsStock = false
              SelectedCount = 0 }

let releaseBitmapMemory (bm: GdiBitmap) : unit =
    if bm.OwnsBits then
        match bm.Buf with
        | Some bufRef ->
            releaseOffHeapBuf bufRef
            bm.Buf <- None
            bm.Bits <- 0L
            bm.BitsPages <- 0
        | None ->
            if bm.Bits <> 0L && bm.BitsPages > 0 then
                let _ok = freePages bm.Bits bm.BitsPages
                bm.Bits <- 0L
                bm.BitsPages <- 0

/// Deep-copy an off-heap bitmap (used by CreatePatternBrush / CopyImage / CreateIconIndirect).
let cloneBitmapOffHeap (src: GdiBitmap) : GdiBitmap option =
    match allocBitmapRecord src.Width src.Height src.Bpp src.TopDown src.IsDib false with
    | None -> None
    | Some dst ->
        let copyBytes = int64 src.Stride * int64 src.Height
        if copyBytes > 0L then
            match dst.Buf, src.Buf with
            | Some dBuf, Some sBuf ->
                let _ = EnvironmentBuffers.copyBytes dBuf 0L sBuf 0L copyBytes
                ()
            | _ ->
                if src.Bits <> 0L && dst.Bits <> 0L then
                    copyNative dst.Bits src.Bits copyBytes
        if src.Palette.Length > 0 then
            let pal : uint32[] = Array.zeroCreate src.Palette.Length
            let mutable i = 0
            while i < src.Palette.Length do
                pal.[i] <- src.Palette.[i]
                i <- i + 1
            dst.Palette <- pal
        Some dst

let private buildStockObjects () : GdiObj option[] =
    let arr : GdiObj option[] = Array.create 20 None
    let mkBrush style color isDC =
        Some (ObjBrush { Style = style; Color = color; Hatch = 0; Pattern = None; IsStock = true; IsDCBrush = isDC; SelectedCount = 0 })
    let mkPen style color isDC =
        Some (ObjPen { Style = style; Width = 1; Color = color; IsExtPen = false; IsStock = true; IsDCPen = isDC; SelectedCount = 0 })
    arr.[WHITE_BRUSH] <- mkBrush BS_SOLID 0x00FFFFFFu false
    arr.[LTGRAY_BRUSH] <- mkBrush BS_SOLID 0x00C0C0C0u false
    arr.[GRAY_BRUSH] <- mkBrush BS_SOLID 0x00808080u false
    arr.[DKGRAY_BRUSH] <- mkBrush BS_SOLID 0x00404040u false
    arr.[BLACK_BRUSH] <- mkBrush BS_SOLID 0x00000000u false
    arr.[NULL_BRUSH] <- mkBrush BS_NULL 0x00000000u false
    arr.[WHITE_PEN] <- mkPen PS_SOLID 0x00FFFFFFu false
    arr.[BLACK_PEN] <- mkPen PS_SOLID 0x00000000u false
    arr.[NULL_PEN] <- mkPen PS_NULL 0x00000000u false
    arr.[OEM_FIXED_FONT] <- Some (ObjFont (makeStockFont "Terminal" 12 400 true))
    arr.[ANSI_FIXED_FONT] <- Some (ObjFont (makeStockFont "Courier" 13 400 true))
    arr.[ANSI_VAR_FONT] <- Some (ObjFont (makeStockFont "MS Sans Serif" 13 400 false))
    arr.[SYSTEM_FONT] <- Some (ObjFont (makeStockFont "System" 16 700 false))
    arr.[DEVICE_DEFAULT_FONT] <- Some (ObjFont (makeStockFont "System" 16 400 false))
    arr.[DEFAULT_PALETTE] <- Some (ObjPalette { Entries = makeDefaultPaletteEntries (); IsStock = true; SelectedCount = 0 })
    arr.[SYSTEM_FIXED_FONT] <- Some (ObjFont (makeStockFont "Fixedsys" 16 400 true))
    arr.[DEFAULT_GUI_FONT] <- Some (ObjFont (makeStockFont "MS Shell Dlg" 13 400 false))
    arr.[DC_BRUSH] <- mkBrush BS_SOLID 0x00FFFFFFu true
    arr.[DC_PEN] <- mkPen PS_SOLID 0x00000000u true
    arr

let mutable private initialized = false
let mutable private stockObjects : GdiObj option[] = Array.create 20 None
// Zero-allocation 1x1 sentinel bitmap metadata for stock default mono bitmap (Bits = 0L => black/0 pixels, writes ignored until real bitmap selected).
let mutable private defaultMonoBitmap : GdiBitmap option = None
let mutable private dcTable : DcSlot[] = Array.zeroCreate 0
let mutable private objTable : ObjSlot[] = Array.zeroCreate 0

let private makeNullSentinelBitmap (w: int) (h: int) (bpp: int) : GdiBitmap =
    { Width = w
      Height = h
      Bpp = bpp
      Stride = computeStride w bpp
      TopDown = true
      IsDib = false
      Bits = 0L
      BitsPages = 0
      Buf = None
      OwnsBits = false
      Palette = [| 0xFF000000u; 0xFFFFFFFFu |]
      IsStock = true
      SelectedCount = 0 }

let ensureInit () : unit =
    if not initialized then
        initialized <- true
        stockObjects <- buildStockObjects ()
        defaultMonoBitmap <- Some (makeNullSentinelBitmap 1 1 1)
        dcTable <- Array.init MaxDcs (fun _ -> { Gen = 1; Value = None })
        objTable <- Array.init MaxObjs (fun _ -> { Gen = 1; Value = None })

/// Release all live objects & off-heap bitmap pages and reset tables cleanly.
let resetAll () : unit =
    if initialized then
        let mutable i = 0
        while i < objTable.Length do
            match objTable.[i].Value with
            | Some (ObjBitmap bm) -> releaseBitmapMemory bm
            | Some (ObjBrush br) ->
                match br.Pattern with
                | Some pat -> releaseBitmapMemory pat
                | None -> ()
            | _ -> ()
            i <- i + 1
    initialized <- false
    ensureInit ()

// ---- Handle Lookup & Lifecycle ----

let stockHandle (idx: int) : int64 =
    ensureInit ()
    if idx >= 0 && idx <= STOCK_LAST && stockObjects.[idx].IsSome then
        TagStock ||| int64 idx
    else
        0L

let isStockHandle (h: int64) : bool =
    (h &&& TagStock) <> 0L

let lookupObj (h: int64) : GdiObj option =
    ensureInit ()
    if h = 0L then
        None
    elif h = DefaultMonoBitmapHandle then
        match defaultMonoBitmap with
        | Some bm -> Some (ObjBitmap bm)
        | None -> None
    elif (h &&& TagStock) <> 0L then
        let idx = int (h &&& 0xFFFFL)
        if idx >= 0 && idx <= STOCK_LAST && h = (TagStock ||| int64 idx) then
            stockObjects.[idx]
        else
            None
    elif (h &&& 0x000F0000L) = TagObj then
        let slot = int (h &&& 0xFFFFL)
        let gen = int ((h >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxObjs then
            let entry = objTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else
            None
    else
        None

let lookupDC (h: int64) : GdiDC option =
    ensureInit ()
    if h = 0L then
        None
    elif (h &&& 0x000F0000L) = TagDC && (h &&& TagStock) = 0L then
        let slot = int (h &&& 0xFFFFL)
        let gen = int ((h >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxDcs then
            let entry = dcTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else
            None
    else
        None

let allocObj (obj: GdiObj) : int64 =
    ensureInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxObjs && found < 0 do
        if objTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then
        0L
    else
        let slot = objTable.[found]
        slot.Value <- Some obj
        TagObj ||| (int64 slot.Gen <<< 20) ||| int64 found

let private makeInitialDCState (defaultBmpH: int64) : DCState =
    { BitmapH = defaultBmpH
      PenH = stockHandle BLACK_PEN
      BrushH = stockHandle WHITE_BRUSH
      FontH = stockHandle SYSTEM_FONT
      PaletteH = stockHandle DEFAULT_PALETTE
      ClipRects = None
      PenX = 0
      PenY = 0
      TextColor = 0x00000000u
      BkColor = 0x00FFFFFFu
      BkMode = OPAQUE
      TextAlign = TA_LEFT ||| TA_TOP
      Rop2 = R2_COPYPEN
      MapMode = MM_TEXT
      PolyFillMode = ALTERNATE
      StretchMode = BLACKONWHITE
      GraphicsMode = GM_COMPATIBLE
      Layout = 0
      DCBrushColor = 0x00FFFFFFu
      DCPenColor = 0x00000000u
      BrushOrgX = 0
      BrushOrgY = 0
      ViewportOrgX = 0
      ViewportOrgY = 0
      ViewportExtX = 1
      ViewportExtY = 1
      WindowOrgX = 0
      WindowOrgY = 0
      WindowExtX = 1
      WindowExtY = 1
      WorldTransform = identityXForm }

let cloneRects (rects: GdiRect[]) : GdiRect[] =
    let out : GdiRect[] = Array.zeroCreate rects.Length
    let mutable i = 0
    while i < rects.Length do
        out.[i] <- rects.[i]
        i <- i + 1
    out

let cloneDCState (s: DCState) : DCState =
    { BitmapH = s.BitmapH
      PenH = s.PenH
      BrushH = s.BrushH
      FontH = s.FontH
      PaletteH = s.PaletteH
      ClipRects =
          match s.ClipRects with
          | None -> None
          | Some r -> Some (cloneRects r)
      PenX = s.PenX
      PenY = s.PenY
      TextColor = s.TextColor
      BkColor = s.BkColor
      BkMode = s.BkMode
      TextAlign = s.TextAlign
      Rop2 = s.Rop2
      MapMode = s.MapMode
      PolyFillMode = s.PolyFillMode
      StretchMode = s.StretchMode
      GraphicsMode = s.GraphicsMode
      Layout = s.Layout
      DCBrushColor = s.DCBrushColor
      DCPenColor = s.DCPenColor
      BrushOrgX = s.BrushOrgX
      BrushOrgY = s.BrushOrgY
      ViewportOrgX = s.ViewportOrgX
      ViewportOrgY = s.ViewportOrgY
      ViewportExtX = s.ViewportExtX
      ViewportExtY = s.ViewportExtY
      WindowOrgX = s.WindowOrgX
      WindowOrgY = s.WindowOrgY
      WindowExtX = s.WindowExtX
      WindowExtY = s.WindowExtY
      WorldTransform = s.WorldTransform }

let adjustSelectedCount (h: int64) (delta: int) : unit =
    match lookupObj h with
    | Some (ObjBitmap bm) when not bm.IsStock -> bm.SelectedCount <- bm.SelectedCount + delta
    | Some (ObjPen p) when not p.IsStock -> p.SelectedCount <- p.SelectedCount + delta
    | Some (ObjBrush b) when not b.IsStock -> b.SelectedCount <- b.SelectedCount + delta
    | Some (ObjFont f) when not f.IsStock -> f.SelectedCount <- f.SelectedCount + delta
    | Some (ObjPalette p) when not p.IsStock -> p.SelectedCount <- p.SelectedCount + delta
    | _ -> ()

let allocDC (kind: DCKind) (w: int) (h: int) : int64 =
    ensureInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxDcs && found < 0 do
        if dcTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then
        0L
    else
        let defaultBmpH = DefaultMonoBitmapHandle
        let dc : GdiDC =
            { Kind = kind
              DefaultBitmapH = defaultBmpH
              State = makeInitialDCState defaultBmpH
              SavedStack = Array.zeroCreate 0
              SavedDepth = 0
              Width = w
              Height = h
              PathOpen = false
              PathClosed = false
              PathPts = Array.zeroCreate 0
              PathCount = 0
              PathSubStarts = Array.zeroCreate 0
              PathSubCount = 0 }
        let slot = dcTable.[found]
        slot.Value <- Some dc
        TagDC ||| (int64 slot.Gen <<< 20) ||| int64 found

let private releaseStateSelection (s: DCState) : unit =
    adjustSelectedCount s.BitmapH -1
    adjustSelectedCount s.PenH -1
    adjustSelectedCount s.BrushH -1
    adjustSelectedCount s.FontH -1
    adjustSelectedCount s.PaletteH -1

let private retainStateSelection (s: DCState) : unit =
    adjustSelectedCount s.BitmapH 1
    adjustSelectedCount s.PenH 1
    adjustSelectedCount s.BrushH 1
    adjustSelectedCount s.FontH 1
    adjustSelectedCount s.PaletteH 1

let deleteDC (hdc: int64) : bool =
    ensureInit ()
    if (hdc &&& 0x000F0000L) <> TagDC || (hdc &&& TagStock) <> 0L then
        false
    else
        let slotIdx = int (hdc &&& 0xFFFFL)
        let gen = int ((hdc >>> 20) &&& 0x7FFFL)
        if slotIdx < 0 || slotIdx >= MaxDcs then
            false
        else
            let entry = dcTable.[slotIdx]
            if entry.Gen <> gen then
                false
            else
                match entry.Value with
                | None -> false
                | Some dc ->
                    releaseStateSelection dc.State
                    let mutable d = 0
                    while d < dc.SavedDepth do
                        match dc.SavedStack.[d] with
                        | Some st ->
                            releaseStateSelection st
                            dc.SavedStack.[d] <- None
                        | None -> ()
                        d <- d + 1
                    entry.Value <- None
                    entry.Gen <- if entry.Gen >= 32000 then 1 else entry.Gen + 1
                    true

let saveDC (hdc: int64) : int =
    match lookupDC hdc with
    | None -> 0
    | Some dc ->
        if dc.SavedDepth >= MaxSavedStack then
            0
        else
            let stack =
                if dc.SavedStack.Length = 0 then
                    let s : DCState option[] = Array.create MaxSavedStack None
                    dc.SavedStack <- s
                    s
                else dc.SavedStack
            let snap = cloneDCState dc.State
            retainStateSelection snap
            stack.[dc.SavedDepth] <- Some snap
            dc.SavedDepth <- dc.SavedDepth + 1
            dc.SavedDepth

let restoreDC (hdc: int64) (saved: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        let targetIdx =
            if saved < 0 then dc.SavedDepth + saved
            elif saved > 0 then saved - 1
            else -1
        if targetIdx < 0 || targetIdx >= dc.SavedDepth then
            false
        else
            releaseStateSelection dc.State
            let mutable d = dc.SavedDepth - 1
            while d > targetIdx do
                match dc.SavedStack.[d] with
                | Some st ->
                    releaseStateSelection st
                    dc.SavedStack.[d] <- None
                | None -> ()
                d <- d - 1
            match dc.SavedStack.[targetIdx] with
            | None -> false
            | Some restored ->
                dc.SavedStack.[targetIdx] <- None
                dc.SavedDepth <- targetIdx
                dc.State <- restored
                true

/// Strict Win32 deletion semantics:
/// - Deleting a stock object is a no-op returning true (does not destroy it).
/// - Deleting an object currently selected into any DC (or saved DC stack) fails (returns false).
/// - Deleting an HBITMAP/PatternBrush deterministically frees its off-heap pages!
let deleteObject (h: int64) : bool =
    ensureInit ()
    if h = 0L then
        false
    elif h = DefaultMonoBitmapHandle then
        true
    elif (h &&& TagStock) <> 0L then
        let idx = int (h &&& 0xFFFFL)
        idx >= 0 && idx <= STOCK_LAST && h = (TagStock ||| int64 idx) && stockObjects.[idx].IsSome
    elif (h &&& 0x000F0000L) = TagObj then
        let slotIdx = int (h &&& 0xFFFFL)
        let gen = int ((h >>> 20) &&& 0x7FFFL)
        if slotIdx < 0 || slotIdx >= MaxObjs then
            false
        else
            let entry = objTable.[slotIdx]
            if entry.Gen <> gen then
                false
            else
                match entry.Value with
                | None -> false
                | Some obj ->
                    let selectedCount =
                        match obj with
                        | ObjBitmap bm -> bm.SelectedCount
                        | ObjPen p -> p.SelectedCount
                        | ObjBrush b -> b.SelectedCount
                        | ObjFont f -> f.SelectedCount
                        | ObjPalette p -> p.SelectedCount
                        | ObjRegion _ -> 0
                    if selectedCount > 0 then
                        false
                    else
                        match obj with
                        | ObjBitmap bm -> releaseBitmapMemory bm
                        | ObjBrush br ->
                            match br.Pattern with
                            | Some pat -> releaseBitmapMemory pat
                            | None -> ()
                        | _ -> ()
                        entry.Value <- None
                        entry.Gen <- if entry.Gen >= 32000 then 1 else entry.Gen + 1
                        true
    else
        false

let getObjectType (h: int64) : int =
    match lookupDC h with
    | Some dc ->
        match dc.Kind with
        | MemoryDC -> OBJ_MEMDC
        | SurfaceDC _ | IsolatedDisplayDC -> OBJ_DC
    | None ->
        match lookupObj h with
        | Some (ObjPen p) -> if p.IsExtPen then OBJ_EXTPEN else OBJ_PEN
        | Some (ObjBrush _) -> OBJ_BRUSH
        | Some (ObjFont _) -> OBJ_FONT
        | Some (ObjBitmap _) -> OBJ_BITMAP
        | Some (ObjRegion _) -> OBJ_REGION
        | Some (ObjPalette _) -> OBJ_PAL
        | None -> 0

let getCurrentObject (hdc: int64) (objType: int) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        if objType = OBJ_PEN || objType = OBJ_EXTPEN then dc.State.PenH
        elif objType = OBJ_BRUSH then dc.State.BrushH
        elif objType = OBJ_FONT then dc.State.FontH
        elif objType = OBJ_BITMAP then dc.State.BitmapH
        elif objType = OBJ_PAL then dc.State.PaletteH
        else 0L

/// Get the active drawing bitmap for a DC. IsolatedDisplayDC returns None (cannot scrape!).
let getDCTargetBitmap (dc: GdiDC) : GdiBitmap option =
    match dc.Kind with
    | SurfaceDC bm -> Some bm
    | IsolatedDisplayDC -> None
    | MemoryDC ->
        match lookupObj dc.State.BitmapH with
        | Some (ObjBitmap bm) -> Some bm
        | _ -> defaultMonoBitmap

/// True if this DC is a capability-isolated display DC (cannot be scraped!).
let isIsolatedDisplayDC (dc: GdiDC) : bool =
    match dc.Kind with
    | IsolatedDisplayDC -> true
    | _ -> false

let getDCBrush (dc: GdiDC) : GdiBrush option =
    match lookupObj dc.State.BrushH with
    | Some (ObjBrush b) ->
        if b.IsDCBrush then
            Some { b with Color = dc.State.DCBrushColor }
        else
            Some b
    | _ -> None

let getDCPen (dc: GdiDC) : GdiPen option =
    match lookupObj dc.State.PenH with
    | Some (ObjPen p) ->
        if p.IsDCPen then
            Some { p with Color = dc.State.DCPenColor }
        else
            Some p
    | _ -> None

let getDCFont (dc: GdiDC) : GdiFont option =
    match lookupObj dc.State.FontH with
    | Some (ObjFont f) -> Some f
    | _ -> None
