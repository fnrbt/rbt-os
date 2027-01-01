/// Pure-F# Windows Visual Styles / UxTheme (`uxtheme.dll`) inside `rbt_nt.dll`.
///
/// Implements 24 uxtheme.dll exports in 100% pure F# (ZERO C production code!),
/// backed directly by our in-process GDI rasterizer (`GdiExports`/`GdiRaster`)
/// and `UserExports` for clean offscreen buffered painting and theme rendering.
module Rbt.Nt.UxTheme

open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem
open RbtGdiTypes
open RbtGdiExports

// ---- Theme Handle Table -----------------------------------------------------

type private ThemeEntry =
    { mutable Alive: bool
      mutable Hwnd: int64
      mutable ClassName: string }

let private themeSlots = ResizeArray<ThemeEntry>()
let [<Literal>] private ThemeHandleBase = 0x54480000L // 'TH\0\0'

let private allocTheme (hwnd: int64) (cls: string) : int64 =
    let mutable idx = -1
    let mutable i = 0
    while i < themeSlots.Count && idx < 0 do
        if not themeSlots.[i].Alive then idx <- i
        i <- i + 1
    if idx < 0 then
        themeSlots.Add({ Alive = true; Hwnd = hwnd; ClassName = cls })
        ThemeHandleBase + int64 themeSlots.Count
    else
        themeSlots.[idx].Alive <- true
        themeSlots.[idx].Hwnd <- hwnd
        themeSlots.[idx].ClassName <- cls
        ThemeHandleBase + int64 (idx + 1)

let private tryGetTheme (hTheme: int64) : ThemeEntry option =
    let idx = int (hTheme - ThemeHandleBase) - 1
    if idx >= 0 && idx < themeSlots.Count && themeSlots.[idx].Alive then Some themeSlots.[idx]
    else None

// ---- Buffered Paint Handle Table --------------------------------------------

type private BufferedPaintEntry =
    { mutable Alive: bool
      mutable HdcTarget: int64
      mutable HdcMem: int64
      mutable Hbmp: int64
      mutable HoldBmp: int64
      mutable Left: int
      mutable Top: int
      mutable Width: int
      mutable Height: int }

let private bpSlots = ResizeArray<BufferedPaintEntry>()
let [<Literal>] private BpHandleBase = 0x42500000L // 'BP\0\0'
let mutable private bpInitCount = 0

let private allocBp (entry: BufferedPaintEntry) : int64 =
    let mutable idx = -1
    let mutable i = 0
    while i < bpSlots.Count && idx < 0 do
        if not bpSlots.[i].Alive then idx <- i
        i <- i + 1
    if idx < 0 then
        bpSlots.Add(entry)
        BpHandleBase + int64 bpSlots.Count
    else
        bpSlots.[idx] <- entry
        BpHandleBase + int64 (idx + 1)

let private tryGetBp (hbp: int64) : BufferedPaintEntry option =
    let idx = int (hbp - BpHandleBase) - 1
    if idx >= 0 && idx < bpSlots.Count && bpSlots.[idx].Alive then Some bpSlots.[idx]
    else None

// ---- Standard Windows Theme System Colors (COLORREF 0x00BBGGRR) -------------

let private sysThemeColor (idx: int) : uint32 =
    match idx with
    | 0  -> 0x00C8C8C8u // COLOR_SCROLLBAR
    | 1  -> 0x003B291Eu // COLOR_BACKGROUND
    | 2  -> 0x00D1B499u // COLOR_ACTIVECAPTION
    | 3  -> 0x00DBCDBFu // COLOR_INACTIVECAPTION
    | 4  -> 0x00F0F0F0u // COLOR_MENU
    | 5  -> 0x00FFFFFFu // COLOR_WINDOW
    | 6  -> 0x00646464u // COLOR_WINDOWFRAME
    | 7  -> 0x00000000u // COLOR_MENUTEXT
    | 8  -> 0x00000000u // COLOR_WINDOWTEXT
    | 9  -> 0x00000000u // COLOR_CAPTIONTEXT
    | 10 -> 0x00B4B4B4u // COLOR_ACTIVEBORDER
    | 11 -> 0x00FCF7F4u // COLOR_INACTIVEBORDER
    | 12 -> 0x00ABABABu // COLOR_APPWORKSPACE
    | 13 -> 0x00D77800u // COLOR_HIGHLIGHT (Win10 Accent Blue)
    | 14 -> 0x00FFFFFFu // COLOR_HIGHLIGHTTEXT
    | 15 -> 0x00F0F0F0u // COLOR_BTNFACE
    | 16 -> 0x00A0A0A0u // COLOR_BTNSHADOW
    | 17 -> 0x006D6D6Du // COLOR_GRAYTEXT
    | 18 -> 0x00000000u // COLOR_BTNTEXT
    | 19 -> 0x00000000u // COLOR_INACTIVECAPTIONTEXT
    | 20 -> 0x00FFFFFFu // COLOR_BTNHIGHLIGHT
    | 21 -> 0x00696969u // COLOR_3DDKSHADOW
    | 22 -> 0x00E3E3E3u // COLOR_3DLIGHT
    | 23 -> 0x00000000u // COLOR_INFOTEXT
    | 24 -> 0x00E1FFFFu // COLOR_INFOBK
    | 26 -> 0x00CC6600u // COLOR_HOTLIGHT
    | 29 -> 0x00FF9933u // COLOR_MENUHILIGHT
    | 30 -> 0x00F0F0F0u // COLOR_MENUBAR
    | _  -> 0x00F0F0F0u

// ---- Core 17 Requested UxTheme Exports --------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenThemeData")>]
let expOpenThemeData (hwnd: int64) (pszClassList: int64) : int64 =
    if pszClassList = 0L then 0L
    else
        let cls = readWideString pszClassList 256
        if cls.Length = 0 then 0L
        else allocTheme hwnd cls

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseThemeData")>]
let expCloseThemeData (hTheme: int64) : int64 =
    match tryGetTheme hTheme with
    | Some e ->
        e.Alive <- false
        e.Hwnd <- 0L
        e.ClassName <- ""
        int64 S_OK
    | None -> int64 E_HANDLE

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawThemeBackground")>]
let expDrawThemeBackground (hTheme: int64) (hdc: int64) (_iPartId: int64) (iStateId: int64)
                           (pRect: int64) (_pClipRect: int64) : int64 =
    if hdc = 0L || pRect = 0L then int64 E_INVALIDARG
    else
        let _ = tryGetTheme hTheme
        let bgCol =
            match int iStateId with
            | 2 -> 0x00FCECE0L // hot/hover tint
            | 3 -> 0x00F4DACCL // pressed tint
            | 4 -> 0x00E6E6E6L // disabled tint
            | _ -> 0x00F0F0F0L // normal face
        let hBr = gdiCreateSolidBrush bgCol
        if hBr <> 0L then
            let _ = rbtGdiFillRect hdc pRect hBr
            let _ = gdiDeleteObject hBr
            ()
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawThemeText")>]
let expDrawThemeText (_hTheme: int64) (hdc: int64) (_iPartId: int64) (_iStateId: int64)
                     (pszText: int64) (cchText: int64) (_dwTextFlags: int64) (_dwTextFlags2: int64)
                     (pRect: int64) : int64 =
    if hdc = 0L || pszText = 0L || pRect = 0L then int64 E_INVALIDARG
    else
        let left = read32 (pRect + 0L)
        let top = read32 (pRect + 4L)
        let len =
            let n = int cchText
            if n < 0 then (readWideString pszText 4096).Length else n
        let _ = gdiExtTextOutW hdc (int64 left) (int64 top) 0L pRect pszText (int64 len) 0L
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawThemeTextEx")>]
let expDrawThemeTextEx (hTheme: int64) (hdc: int64) (iPartId: int64) (iStateId: int64)
                       (pszText: int64) (cchText: int64) (dwFlags: int64)
                       (pRect: int64) (_pOptions: int64) : int64 =
    expDrawThemeText hTheme hdc iPartId iStateId pszText cchText dwFlags 0L pRect

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemePartSize")>]
let expGetThemePartSize (_hTheme: int64) (_hdc: int64) (_iPartId: int64) (_iStateId: int64)
                        (prc: int64) (_eSize: int64) (psz: int64) : int64 =
    if psz = 0L then int64 E_POINTER
    else
        if prc <> 0L then
            let w = max 1 (read32 (prc + 8L) - read32 (prc + 0L))
            let h = max 1 (read32 (prc + 12L) - read32 (prc + 4L))
            write32 (psz + 0L) w
            write32 (psz + 4L) h
        else
            write32 (psz + 0L) 16
            write32 (psz + 4L) 16
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemeColor")>]
let expGetThemeColor (_hTheme: int64) (_iPartId: int64) (_iStateId: int64) (iPropId: int64) (pColor: int64) : int64 =
    if pColor = 0L then int64 E_POINTER
    else
        let col =
            match int iPropId with
            | 3803 -> 0x00000000u // TMT_TEXTCOLOR
            | 3802 -> 0x00F0F0F0u // TMT_FILLCOLOR
            | 3801 -> 0x00ADADADu // TMT_BORDERCOLOR
            | _    -> 0x00000000u
        write32 pColor (int col)
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemeSysColor")>]
let expGetThemeSysColor (_hTheme: int64) (iColorId: int64) : int64 =
    int64 (sysThemeColor (int iColorId))

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemeBackgroundContentRect")>]
let expGetThemeBackgroundContentRect (_hTheme: int64) (_hdc: int64) (_iPartId: int64) (_iStateId: int64)
                                     (pBoundingRect: int64) (pContentRect: int64) : int64 =
    if pBoundingRect = 0L || pContentRect = 0L then int64 E_POINTER
    else
        let l = read32 (pBoundingRect + 0L)
        let t = read32 (pBoundingRect + 4L)
        let r = read32 (pBoundingRect + 8L)
        let b = read32 (pBoundingRect + 12L)
        write32 (pContentRect + 0L) (if r - l > 4 then l + 1 else l)
        write32 (pContentRect + 4L) (if b - t > 4 then t + 1 else t)
        write32 (pContentRect + 8L) (if r - l > 4 then r - 1 else r)
        write32 (pContentRect + 12L) (if b - t > 4 then b - 1 else b)
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsAppThemed")>]
let expIsAppThemed () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsThemeActive")>]
let expIsThemeActive () : int64 = 1L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowTheme")>]
let expSetWindowTheme (_hwnd: int64) (_pszSubAppName: int64) (_pszSubIdList: int64) : int64 = int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnableThemeDialogTexture")>]
let expEnableThemeDialogTexture (_hwnd: int64) (_dwFlags: int64) : int64 = int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BufferedPaintInit")>]
let expBufferedPaintInit () : int64 =
    bpInitCount <- bpInitCount + 1
    int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BufferedPaintUnInit")>]
let expBufferedPaintUnInit () : int64 =
    if bpInitCount > 0 then bpInitCount <- bpInitCount - 1
    int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BeginBufferedPaint")>]
let expBeginBufferedPaint (hdcTarget: int64) (prcTarget: int64) (_dwFormat: int64)
                          (_pPaintParams: int64) (phdc: int64) : int64 =
    if hdcTarget = 0L || prcTarget = 0L || phdc = 0L then 0L
    else
        let l = read32 (prcTarget + 0L)
        let t = read32 (prcTarget + 4L)
        let r = read32 (prcTarget + 8L)
        let b = read32 (prcTarget + 12L)
        let w = max 1 (r - l)
        let h = max 1 (b - t)
        let memDc = gdiCreateCompatibleDC hdcTarget
        if memDc = 0L then
            write64 phdc hdcTarget
            allocBp { Alive = true; HdcTarget = hdcTarget; HdcMem = 0L; Hbmp = 0L; HoldBmp = 0L; Left = l; Top = t; Width = w; Height = h }
        else
            let hbmp = gdiCreateCompatibleBitmap hdcTarget (int64 w) (int64 h)
            let oldBmp = if hbmp <> 0L then gdiSelectObject memDc hbmp else 0L
            write64 phdc memDc
            allocBp { Alive = true; HdcTarget = hdcTarget; HdcMem = memDc; Hbmp = hbmp; HoldBmp = oldBmp; Left = l; Top = t; Width = w; Height = h }

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndBufferedPaint")>]
let expEndBufferedPaint (hBufferedPaint: int64) (fUpdateTarget: int64) : int64 =
    match tryGetBp hBufferedPaint with
    | None -> int64 E_HANDLE
    | Some bp ->
        if bp.HdcMem <> 0L then
            if fUpdateTarget <> 0L && bp.HdcTarget <> 0L then
                let _ = gdiBitBlt bp.HdcTarget (int64 bp.Left) (int64 bp.Top) (int64 bp.Width) (int64 bp.Height) bp.HdcMem 0L 0L 0x00CC0020L
                ()
            if bp.HoldBmp <> 0L then let _ = gdiSelectObject bp.HdcMem bp.HoldBmp in ()
            if bp.Hbmp <> 0L then let _ = gdiDeleteObject bp.Hbmp in ()
            let _ = gdiDeleteDC bp.HdcMem
            ()
        bp.Alive <- false
        int64 S_OK

// ---- Extra High-Leverage UxTheme Exports (Edge 159 / Notepad++ / SumatraPDF) -

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawThemeParentBackground")>]
let expDrawThemeParentBackground (_hwnd: int64) (_hdc: int64) (_prc: int64) : int64 = int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemeFont")>]
let expGetThemeFont (_hTheme: int64) (_hdc: int64) (_iPartId: int64) (_iStateId: int64) (_iPropId: int64) (pFont: int64) : int64 =
    if pFont = 0L then int64 E_POINTER
    else
        zeroMem pFont 92L // sizeof(LOGFONTW)
        write32 (pFont + 0L) -12 // lfHeight
        write32 (pFont + 16L) 400 // lfWeight
        let _ = writeWideString (pFont + 28L) 32 "Segoe UI"
        int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetThemeTransitionDuration")>]
let expGetThemeTransitionDuration (_hTheme: int64) (_iPartId: int64) (_iStateIdFrom: int64)
                                  (_iStateIdTo: int64) (_iPropId: int64) (pdwDuration: int64) : int64 =
    if pdwDuration <> 0L then write32 pdwDuration 0
    int64 S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BeginBufferedAnimation")>]
let expBeginBufferedAnimation (_hwnd: int64) (hdcTarget: int64) (rcTarget: int64) (dwFormat: int64)
                              (pPaintParams: int64) (_pAnimParams: int64) (phdcFrom: int64) (phdcTo: int64) : int64 =
    if phdcFrom <> 0L then write64 phdcFrom 0L
    if phdcTo <> 0L then expBeginBufferedPaint hdcTarget rcTarget dwFormat pPaintParams phdcTo
    else 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndBufferedAnimation")>]
let expEndBufferedAnimation (hbpAnim: int64) (fUpdateTarget: int64) : int64 =
    expEndBufferedPaint hbpAnim fUpdateTarget

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BufferedPaintRenderAnimation")>]
let expBufferedPaintRenderAnimation (_hwnd: int64) (_hdcTarget: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_BufferedPaintStopAllAnimations")>]
let expBufferedPaintStopAllAnimations (_hwnd: int64) : int64 = int64 S_OK
