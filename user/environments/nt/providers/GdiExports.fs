/// Thin Win64 ABI PE-boundary shims (`UnmanagedCallersOnly`) for Pure-F# GDI32 + MSIMG32
/// inside unified single-heap `rbt_nt.dll`.
///
/// Every Win64 parameter and return value crosses as `int64` (matching `Files.fs` / Win64 ABI);
/// 32-bit signed/unsigned arguments are extracted cleanly at the boundary, and all internal
/// GDI logic runs on strongly-typed F# objects (`RbtGdiTypes` / `RbtGdiFont` / `RbtGdiRaster`).
module RbtGdiExports

open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont
open RbtGdiRaster

// ---- Low-level ABI Conversion Helpers ----

let inline private i32 (v: int64) : int = int v
let inline private u32 (v: int64) : uint32 = uint32 (v &&& 0xFFFFFFFFL)
let inline private boolRes (b: bool) : int64 = if b then 1L else 0L

// Exact IEEE-754 float32 <-> int32 bit conversion (compatible with rbtc + .NET).
let private float32ToBits (value: float32) : int =
    let wide = System.BitConverter.DoubleToInt64Bits(float value)
    let sign = (wide >>> 32) &&& 0x80000000L
    let exp = int ((wide >>> 52) &&& 0x7FFL)
    let frac = wide &&& 0xFFFFFFFFFFFFFL
    let mag =
        if exp = 0x7FF then 0x7F800000L ||| (frac >>> 29)
        elif exp >= 897 then (int64 (exp - 896) <<< 23) ||| (frac >>> 29)
        elif exp >= 874 then (frac ||| 0x10000000000000L) >>> (926 - exp)
        else 0L
    int (sign ||| mag)

let private bitsToFloat32 (bits: int) : float32 =
    let u = int64 bits &&& 0xFFFFFFFFL
    let sign = (u &&& 0x80000000L) <<< 32
    let exp = int ((u >>> 23) &&& 0xFFL)
    let frac = u &&& 0x7FFFFFL
    let dBits =
        if exp = 0 then
            if frac = 0L then sign
            else
                // Normalize subnormal float32 into normal float64
                let mutable m = frac
                let mutable e = -126
                while (m &&& 0x800000L) = 0L do
                    m <- m <<< 1
                    e <- e - 1
                m <- m &&& 0x7FFFFFL
                sign ||| (int64 (e + 1023) <<< 52) ||| (m <<< 29)
        elif exp = 0xFF then
            sign ||| (0x7FFL <<< 52) ||| (frac <<< 29)
        else
            sign ||| (int64 (exp - 127 + 1023) <<< 52) ||| (frac <<< 29)
    float32 (System.BitConverter.Int64BitsToDouble dBits)

let private writePoint (ptr: int64) (x: int) (y: int) : unit =
    if validRange ptr 8L then
        ptrWrite32 ptr x
        ptrWrite32 (ptr + 4L) y

let private writeRect (ptr: int64) (r: GdiRect) : unit =
    if validRange ptr 16L then
        ptrWrite32 ptr r.Left
        ptrWrite32 (ptr + 4L) r.Top
        ptrWrite32 (ptr + 8L) r.Right
        ptrWrite32 (ptr + 12L) r.Bottom

let private readRect (ptr: int64) : GdiRect option =
    if validRange ptr 16L then
        Some
            { Left = ptrRead32 ptr
              Top = ptrRead32 (ptr + 4L)
              Right = ptrRead32 (ptr + 8L)
              Bottom = ptrRead32 (ptr + 12L) }
    else
        None

let private readPoints (ptr: int64) (count: int) : GdiPoint[] option =
    if count <= 0 || count > 65536 || not (validRange ptr (int64 count * 8L)) then
        None
    else
        let pts : GdiPoint[] = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            let off = ptr + int64 i * 8L
            pts.[i] <- { X = ptrRead32 off; Y = ptrRead32 (off + 4L) }
            i <- i + 1
        Some pts

// ---- Private Runtime / Capability Boundary Exports ----

/// Register off-heap page allocator callbacks (exact RBT-OS `rbt_env_pages` ABI).
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_env_pages")>]
#endif
let rbtEnvPages (allocFn: int64) (freeFn: int64) : int64 =
    registerPageAllocator allocFn freeFn

/// Capability-gated GetDC(hwnd): hwnd = 0 (desktop/screen) ALWAYS returns an
/// IsolatedDisplayDC that can NEVER read host framebuffer pixels.
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_get_dc")>]
#endif
let rbtGdiGetDC (hwnd: int64) : int64 =
    if hwnd = 0L then createIsolatedDisplayDC ()
    else createIsolatedDisplayDC ()

/// Explicitly capability-granted surface DC wrapping a known off-heap surface buffer.
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_create_surface_dc")>]
#endif
let rbtGdiCreateSurfaceDC (w: int64) (h: int64) (stride: int64) (bits: int64) (topDown: int64) : int64 =
    createSurfaceDC (i32 w) (i32 h) (i32 stride) bits (topDown <> 0L)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_fill_rect")>]
#endif
let rbtGdiFillRect (hdc: int64) (lprc: int64) (hbr: int64) : int64 =
    match readRect lprc with
    | Some r -> boolRes (fillRectWithBrush hdc r.Left r.Top r.Right r.Bottom hbr)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_frame_rect")>]
#endif
let rbtGdiFrameRect (hdc: int64) (lprc: int64) (hbr: int64) : int64 =
    match readRect lprc with
    | Some r -> boolRes (frameRectWithBrush hdc r.Left r.Top r.Right r.Bottom hbr)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_invert_rect")>]
#endif
let rbtGdiInvertRect (hdc: int64) (lprc: int64) : int64 =
    match readRect lprc with
    | Some r -> boolRes (invertRect hdc r.Left r.Top r.Right r.Bottom)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_live_pages")>]
#endif
let rbtGdiLivePages () : int64 =
    liveOffHeapPages ()

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_gc_collect_drain")>]
#endif
let rbtGdiGcCollectDrain () : int64 =
    int64 (collectAndDrainOffHeap ())

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_buf_stats")>]
#endif
let rbtGdiBufStats (outPtr: int64) : int64 =
    if not (validRange outPtr 64L) then 0L
    else
        let st = offHeapBufStats ()
        ptrWrite64 outPtr (int64 st.LiveBuffers)
        ptrWrite64 (outPtr + 8L) st.LiveBytes
        ptrWrite64 (outPtr + 16L) st.PeakBytes
        ptrWrite64 (outPtr + 24L) st.TotalAllocs
        ptrWrite64 (outPtr + 32L) st.TotalFrees
        ptrWrite64 (outPtr + 40L) st.ExplicitReleases
        ptrWrite64 (outPtr + 48L) st.CleanerFires
        ptrWrite64 (outPtr + 56L) (if st.UsingNativeCleanerTable then 1L else 0L)
        1L

/// Helper (kept in a separate stack frame) that allocates a GdiBitmap via EnvBuf.BufRef
/// and drops it without calling DeleteObject / releaseBitmapMemory, proving GC cleaner reclamation.
let private allocAndDropBitmapFrame (w: int) (h: int) : int64 =
    match allocBitmapRecord w h 32 true true false with
    | None -> 0L
    | Some bm ->
        if bm.Bits <> 0L then
            ptrWrite32 bm.Bits 0x11223344
        int64 bm.BitsPages

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_drop_bitmap_for_gc_test")>]
#endif
let rbtGdiDropBitmapForGcTest (w: int64) (h: int64) : int64 =
    allocAndDropBitmapFrame (i32 w) (i32 h)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gdi_reset")>]
#endif
let rbtGdiReset () : int64 =
    resetAll ()
    0L

// ---- DC Creation, Capability Isolation & Lifecycle ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateCompatibleDC")>]
#endif
let gdiCreateCompatibleDC (hdc: int64) : int64 =
    createCompatibleDC hdc

/// Capability gate: CreateDCW("DISPLAY", ...) / CreateDCA / CreateIC* NEVER bind to host
/// framebuffer pixels — always returns an IsolatedDisplayDC!
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDCW")>]
#endif
let gdiCreateDCW (_driver: int64) (_device: int64) (_port: int64) (_initData: int64) : int64 =
    createIsolatedDisplayDC ()

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDCA")>]
#endif
let gdiCreateDCA (_driver: int64) (_device: int64) (_port: int64) (_initData: int64) : int64 =
    createIsolatedDisplayDC ()

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateICW")>]
#endif
let gdiCreateICW (_driver: int64) (_device: int64) (_port: int64) (_initData: int64) : int64 =
    createIsolatedDisplayDC ()

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateICA")>]
#endif
let gdiCreateICA (_driver: int64) (_device: int64) (_port: int64) (_initData: int64) : int64 =
    createIsolatedDisplayDC ()

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteDC")>]
#endif
let gdiDeleteDC (hdc: int64) : int64 =
    boolRes (deleteDC hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SaveDC")>]
#endif
let gdiSaveDC (hdc: int64) : int64 =
    int64 (saveDC hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RestoreDC")>]
#endif
let gdiRestoreDC (hdc: int64) (saved: int64) : int64 =
    boolRes (restoreDC hdc (i32 saved))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiFlush")>]
#endif
let gdiFlush () : int64 = 1L

// ---- Stock & Generic Object Management ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStockObject")>]
#endif
let gdiGetStockObject (idx: int64) : int64 =
    stockHandle (i32 idx)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SelectObject")>]
#endif
let gdiSelectObject (hdc: int64) (hobj: int64) : int64 =
    selectObject hdc hobj

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteObject")>]
#endif
let gdiDeleteObject (hobj: int64) : int64 =
    boolRes (deleteObject hobj)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentObject")>]
#endif
let gdiGetCurrentObject (hdc: int64) (objType: int64) : int64 =
    getCurrentObject hdc (i32 objType)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetObjectType")>]
#endif
let gdiGetObjectType (h: int64) : int64 =
    int64 (getObjectType h)

let private writeBitmapStruct (buf: int64) (bm: GdiBitmap) : unit =
    ptrWrite32 buf 0               // bmType
    ptrWrite32 (buf + 4L) bm.Width
    ptrWrite32 (buf + 8L) bm.Height
    ptrWrite32 (buf + 12L) bm.Stride
    ptrWrite16 (buf + 16L) 1       // bmPlanes
    ptrWrite16 (buf + 18L) bm.Bpp  // bmBitsPixel
    ptrWrite32 (buf + 20L) 0       // Win64 pad
    ptrWrite64 (buf + 24L) (if bm.IsDib then bm.Bits else 0L)

let private writeDibSectionStruct (buf: int64) (bm: GdiBitmap) : unit =
    writeBitmapStruct buf bm
    let h = buf + 32L
    ptrWrite32 h 40
    ptrWrite32 (h + 4L) bm.Width
    ptrWrite32 (h + 8L) (if bm.TopDown then -bm.Height else bm.Height)
    ptrWrite16 (h + 12L) 1
    ptrWrite16 (h + 14L) bm.Bpp
    ptrWrite32 (h + 16L) 0 // BI_RGB
    ptrWrite32 (h + 20L) (bm.Stride * bm.Height)
    ptrWrite32 (h + 24L) 0
    ptrWrite32 (h + 28L) 0
    ptrWrite32 (h + 32L) bm.Palette.Length
    ptrWrite32 (h + 36L) 0
    ptrWrite32 (buf + 72L) 0
    ptrWrite32 (buf + 76L) 0
    ptrWrite32 (buf + 80L) 0
    ptrWrite32 (buf + 84L) 0
    ptrWrite64 (buf + 88L) 0L
    ptrWrite32 (buf + 96L) 0
    ptrWrite32 (buf + 100L) 0

let private writeLogFontHeader (buf: int64) (f: GdiFont) : unit =
    ptrWrite32 buf f.Height
    ptrWrite32 (buf + 4L) f.Width
    ptrWrite32 (buf + 8L) f.Escapement
    ptrWrite32 (buf + 12L) f.Orientation
    ptrWrite32 (buf + 16L) f.Weight
    ptrWrite8 (buf + 20L) (if f.Italic then 1 else 0)
    ptrWrite8 (buf + 21L) (if f.Underline then 1 else 0)
    ptrWrite8 (buf + 22L) (if f.StrikeOut then 1 else 0)
    ptrWrite8 (buf + 23L) f.CharSet
    ptrWrite8 (buf + 24L) f.OutPrecision
    ptrWrite8 (buf + 25L) f.ClipPrecision
    ptrWrite8 (buf + 26L) f.Quality
    ptrWrite8 (buf + 27L) f.PitchAndFamily

let private getObjectCore (h: int64) (cb: int) (buf: int64) (wide: bool) : int64 =
    match lookupObj h with
    | None -> 0L
    | Some (ObjBitmap bm) ->
        if buf = 0L then
            if bm.IsDib && cb >= 104 then 104L else 32L
        elif bm.IsDib && cb >= 104 && validRange buf 104L then
            writeDibSectionStruct buf bm
            104L
        elif cb >= 32 && validRange buf 32L then
            writeBitmapStruct buf bm
            32L
        else 0L
    | Some (ObjBrush br) ->
        if buf = 0L then 16L
        elif cb >= 16 && validRange buf 16L then
            ptrWrite32 buf br.Style
            ptrWriteU32 (buf + 4L) br.Color
            ptrWrite64 (buf + 8L) (int64 br.Hatch)
            16L
        else 0L
    | Some (ObjPen p) ->
        if buf = 0L then 16L
        elif cb >= 16 && validRange buf 16L then
            ptrWrite32 buf p.Style
            ptrWrite32 (buf + 4L) p.Width
            ptrWrite32 (buf + 8L) 0
            ptrWriteU32 (buf + 12L) p.Color
            16L
        else 0L
    | Some (ObjFont f) ->
        let need = if wide then 92 else 60
        if buf = 0L then int64 need
        elif cb >= need && validRange buf (int64 need) then
            writeLogFontHeader buf f
            if wide then writeWideFixed (buf + 28L) f.FaceChars 32
            else writeAnsiFixed (buf + 28L) f.FaceChars 32
            int64 need
        else 0L
    | Some (ObjPalette pal) ->
        if buf = 0L then 2L
        elif cb >= 2 && validRange buf 2L then
            ptrWrite16 buf pal.Entries.Length
            2L
        else 0L
    | Some (ObjRegion _) -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetObjectW")>]
#endif
let gdiGetObjectW (h: int64) (cb: int64) (buf: int64) : int64 =
    getObjectCore h (i32 cb) buf true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetObjectA")>]
#endif
let gdiGetObjectA (h: int64) (cb: int64) (buf: int64) : int64 =
    getObjectCore h (i32 cb) buf false

// ---- Bitmaps, DIBSections & DIB Transfers ----

let private readDibPalette (bmi: int64) (biSize: int) (bpp: int) (clrUsed: int) : uint32[] =
    if bpp > 8 then Array.zeroCreate 0
    else
        let maxC = 1 <<< bpp
        let count = if clrUsed > 0 && clrUsed <= maxC then clrUsed else maxC
        let pal : uint32[] = Array.zeroCreate maxC
        let tableAddr = bmi + int64 biSize
        if validRange tableAddr (int64 count * 4L) then
            let mutable i = 0
            while i < count do
                let q = ptrReadU32 (tableAddr + int64 i * 4L)
                pal.[i] <- 0xFF000000u ||| (q &&& 0x00FFFFFFu)
                i <- i + 1
        pal

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateCompatibleBitmap")>]
#endif
let gdiCreateCompatibleBitmap (hdc: int64) (w: int64) (h: int64) : int64 =
    createCompatibleBitmap hdc (i32 w) (i32 h)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateBitmap")>]
#endif
let gdiCreateBitmap (w: int64) (h: int64) (planes: int64) (bpp: int64) (lpvBits: int64) : int64 =
    let iw = i32 w
    let ih = i32 h
    let effBpp = (i32 planes) * (i32 bpp)
    let hb = createBitmapObj iw ih (if effBpp <= 0 then 1 else effBpp) true false
    if hb <> 0L && lpvBits <> 0L then
        match lookupObj hb with
        | Some (ObjBitmap bm) ->
            // CreateBitmap rows are WORD (2-byte) aligned in Win32.
            let srcStride = (((iw * bm.Bpp) + 15) / 16) * 2
            let copyRowBytes = if srcStride < bm.Stride then srcStride else bm.Stride
            if validRange lpvBits (int64 srcStride * int64 ih) then
                let mutable y = 0
                while y < ih do
                    copyNative (bm.Bits + int64 y * int64 bm.Stride) (lpvBits + int64 y * int64 srcStride) (int64 copyRowBytes)
                    y <- y + 1
        | _ -> ()
    hb

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDIBSection")>]
#endif
let gdiCreateDIBSection (_hdc: int64) (pbmi: int64) (_usage: int64) (ppvBits: int64)
                        (_hSection: int64) (_offset: int64) : int64 =
    if not (validRange pbmi 40L) then
        0L
    else
        let biSize = ptrRead32 pbmi
        let w = ptrRead32 (pbmi + 4L)
        let rawH = ptrRead32 (pbmi + 8L)
        let bpp = ptrRead16 (pbmi + 14L)
        let clrUsed = ptrRead32 (pbmi + 32L)
        let topDown = rawH < 0
        let h = if rawH < 0 then -rawH else rawH
        if biSize < 40 || w <= 0 || h <= 0 then
            0L
        else
            let hb = createBitmapObj w h (if bpp = 0 then 32 else bpp) topDown true
            if hb = 0L then
                0L
            else
                match lookupObj hb with
                | Some (ObjBitmap bm) ->
                    if bm.Bpp <= 8 then
                        bm.Palette <- readDibPalette pbmi biSize bm.Bpp clrUsed
                    if ppvBits <> 0L && validRange ppvBits 8L then
                        ptrWrite64 ppvBits bm.Bits
                    hb
                | _ ->
                    let _ = deleteObject hb
                    0L

/// Copy pixels from a raw DIB buffer (described by BITMAPINFOHEADER) into a target GdiBitmap.
let private copyFromDibToBitmap (dst: GdiBitmap) (srcBits: int64) (bmi: int64)
                                (startScan: int) (cScanLines: int) : int =
    if not (validRange bmi 40L) || srcBits = 0L || dst.Bits = 0L then 0
    else
        let biSize = ptrRead32 bmi
        let sw = ptrRead32 (bmi + 4L)
        let rawH = ptrRead32 (bmi + 8L)
        let sbpp = ptrRead16 (bmi + 14L)
        let clrUsed = ptrRead32 (bmi + 32L)
        let srcTopDown = rawH < 0
        let sh = if rawH < 0 then -rawH else rawH
        let srcStride = computeStride sw sbpp
        if sw <= 0 || sh <= 0 || srcStride <= 0 then 0
        else
            let srcPal = readDibPalette bmi biSize sbpp clrUsed
            let srcView : GdiBitmap =
                { Width = sw; Height = sh; Bpp = sbpp; Stride = srcStride
                  TopDown = srcTopDown; IsDib = true; Bits = srcBits; BitsPages = 0; Buf = None
                  OwnsBits = false; Palette = srcPal; IsStock = false; SelectedCount = 0 }
            let lines =
                let maxL = sh - startScan
                let n = if cScanLines < maxL then cScanLines else maxL
                if n < 0 then 0 else n
            let copyW = if sw < dst.Width then sw else dst.Width
            let mutable copied = 0
            let mutable line = 0
            while line < lines do
                let scanIdx = startScan + line
                let logicalY = if srcTopDown then scanIdx else (sh - 1 - scanIdx)
                if logicalY >= 0 && logicalY < dst.Height then
                    let mutable x = 0
                    while x < copyW do
                        writePixelBgra dst x logicalY (readPixelBgra srcView x logicalY)
                        x <- x + 1
                    copied <- copied + 1
                line <- line + 1
            copied

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDIBits")>]
#endif
let gdiSetDIBits (_hdc: int64) (hbmp: int64) (uStartScan: int64) (cScanLines: int64)
                 (lpvBits: int64) (lpbmi: int64) (_fuColorUse: int64) : int64 =
    match lookupObj hbmp with
    | Some (ObjBitmap bm) ->
        int64 (copyFromDibToBitmap bm lpvBits lpbmi (i32 uStartScan) (i32 cScanLines))
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDIBits")>]
#endif
let gdiGetDIBits (_hdc: int64) (hbmp: int64) (uStartScan: int64) (cScanLines: int64)
                 (lpvBits: int64) (lpbi: int64) (_uUsage: int64) : int64 =
    match lookupObj hbmp with
    | Some (ObjBitmap src) when validRange lpbi 40L ->
        let biSize = ptrRead32 lpbi
        let reqBpp = ptrRead16 (lpbi + 14L)
        if lpvBits = 0L then
            // Info query mode: fill BITMAPINFOHEADER
            ptrWrite32 (lpbi + 4L) src.Width
            ptrWrite32 (lpbi + 8L) (if src.TopDown then -src.Height else src.Height)
            ptrWrite16 (lpbi + 12L) 1
            let outBpp = if reqBpp = 0 then src.Bpp else reqBpp
            ptrWrite16 (lpbi + 14L) outBpp
            ptrWrite32 (lpbi + 16L) 0 // BI_RGB
            ptrWrite32 (lpbi + 20L) (computeStride src.Width outBpp * src.Height)
            ptrWrite32 (lpbi + 32L) (if outBpp <= 8 then (1 <<< outBpp) else 0)
            ptrWrite32 (lpbi + 36L) 0
            1L
        else
            let dw = ptrRead32 (lpbi + 4L)
            let rawH = ptrRead32 (lpbi + 8L)
            let dstTopDown = rawH < 0
            let dh = if rawH < 0 then -rawH else rawH
            let outBpp = if reqBpp = 0 then 32 else reqBpp
            let dstStride = computeStride dw outBpp
            if dw <= 0 || dh <= 0 || dstStride <= 0 then 0L
            else
                let dstPal =
                    if outBpp <= 8 && src.Palette.Length > 0 then src.Palette
                    else readDibPalette lpbi biSize outBpp (ptrRead32 (lpbi + 32L))
                let dstView : GdiBitmap =
                    { Width = dw; Height = dh; Bpp = outBpp; Stride = dstStride
                      TopDown = dstTopDown; IsDib = true; Bits = lpvBits; BitsPages = 0; Buf = None
                      OwnsBits = false; Palette = dstPal; IsStock = false; SelectedCount = 0 }
                let startScan = i32 uStartScan
                let reqLines = i32 cScanLines
                let maxLines = if dh - startScan < reqLines then dh - startScan else reqLines
                let copyW = if src.Width < dw then src.Width else dw
                let mutable copied = 0
                let mutable line = 0
                while line < maxLines do
                    let scanIdx = startScan + line
                    let logicalY = if dstTopDown then scanIdx else (dh - 1 - scanIdx)
                    if logicalY >= 0 && logicalY < src.Height then
                        let mutable x = 0
                        while x < copyW do
                            writePixelBgra dstView x logicalY (readPixelBgra src x logicalY)
                            x <- x + 1
                        copied <- copied + 1
                    line <- line + 1
                int64 copied
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDIBitsToDevice")>]
#endif
let gdiSetDIBitsToDevice (hdc: int64) (xDst: int64) (yDst: int64) (w: int64) (h: int64)
                         (xSrc: int64) (ySrc: int64) (_startScan: int64) (_cScans: int64)
                         (lpvBits: int64) (lpbmi: int64) (_colorUse: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lpbmi 40L && lpvBits <> 0L ->
        if isIsolatedDisplayDC dc then int64 (i32 h)
        else
            match getDCTargetBitmap dc with
            | None -> 0L
            | Some dstBm ->
                let biSize = ptrRead32 lpbmi
                let sw = ptrRead32 (lpbmi + 4L)
                let rawH = ptrRead32 (lpbmi + 8L)
                let sbpp = ptrRead16 (lpbmi + 14L)
                let clrUsed = ptrRead32 (lpbmi + 32L)
                let srcTopDown = rawH < 0
                let sh = if rawH < 0 then -rawH else rawH
                let srcStride = computeStride sw sbpp
                if sw <= 0 || sh <= 0 || srcStride <= 0 then 0L
                else
                    let srcPal = readDibPalette lpbmi biSize sbpp clrUsed
                    let srcView : GdiBitmap =
                        { Width = sw; Height = sh; Bpp = sbpp; Stride = srcStride
                          TopDown = srcTopDown; IsDib = true; Bits = lpvBits; BitsPages = 0; Buf = None
                          OwnsBits = false; Palette = srcPal; IsStock = false; SelectedCount = 0 }
                    let dx0, dy0 = lpToDp dc.State (i32 xDst) (i32 yDst)
                    let iw = i32 w
                    let ih = i32 h
                    let sx0 = i32 xSrc
                    let sy0 = if srcTopDown then i32 ySrc else (sh - ih - i32 ySrc)
                    let mutable rows = 0
                    let mutable r = 0
                    while r < ih do
                        let py = dy0 + r
                        let sy = sy0 + r
                        if py >= 0 && py < dstBm.Height && sy >= 0 && sy < sh then
                            let mutable c = 0
                            while c < iw do
                                let px = dx0 + c
                                let sx = sx0 + c
                                if sx >= 0 && sx < sw && px >= 0 && px < dstBm.Width then
                                    let ok =
                                        match dc.State.ClipRects with
                                        | None -> true
                                        | Some rects -> rgnPtIn rects px py
                                    if ok then
                                        writePixelBgra dstBm px py (readPixelBgra srcView sx sy)
                                c <- c + 1
                            rows <- rows + 1
                        r <- r + 1
                    int64 rows
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_StretchDIBits")>]
#endif
let gdiStretchDIBits (hdc: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                     (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64)
                     (lpBits: int64) (lpbmi: int64) (_iUsage: int64) (rop: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lpbmi 40L && lpBits <> 0L ->
        let biSize = ptrRead32 lpbmi
        let sw = ptrRead32 (lpbmi + 4L)
        let rawH = ptrRead32 (lpbmi + 8L)
        let sbpp = ptrRead16 (lpbmi + 14L)
        let clrUsed = ptrRead32 (lpbmi + 32L)
        let srcTopDown = rawH < 0
        let sh = if rawH < 0 then -rawH else rawH
        let srcStride = computeStride sw sbpp
        if sw <= 0 || sh <= 0 || srcStride <= 0 then 0L
        else
            let srcPal = readDibPalette lpbmi biSize sbpp clrUsed
            let srcView : GdiBitmap =
                { Width = sw; Height = sh; Bpp = sbpp; Stride = srcStride
                  TopDown = srcTopDown; IsDib = true; Bits = lpBits; BitsPages = 0; Buf = None
                  OwnsBits = false; Palette = srcPal; IsStock = false; SelectedCount = 0 }
            let tmpDc = allocDC (SurfaceDC srcView) sw sh
            if tmpDc = 0L then 0L
            else
                let syAdj = if srcTopDown then i32 ySrc else (sh - i32 hSrc - i32 ySrc)
                let ok = stretchBlt hdc (i32 xDst) (i32 yDst) (i32 wDst) (i32 hDst)
                                    tmpDc (i32 xSrc) syAdj (i32 wSrc) (i32 hSrc) (u32 rop)
                let _ = deleteDC tmpDc
                if ok then int64 (i32 hSrc) else 0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDIBColorTable")>]
#endif
let gdiGetDIBColorTable (hdc: int64) (iStart: int64) (cEntries: int64) (prgbq: int64) : int64 =
    match lookupDC hdc with
    | Some dc when prgbq <> 0L ->
        match getDCTargetBitmap dc with
        | Some bm when bm.Palette.Length > 0 ->
            let start = i32 iStart
            let count = i32 cEntries
            let avail = bm.Palette.Length - start
            let n = if count < avail then count else avail
            if start < 0 || n <= 0 || not (validRange prgbq (int64 n * 4L)) then 0L
            else
                let mutable i = 0
                while i < n do
                    ptrWriteU32 (prgbq + int64 i * 4L) (bm.Palette.[start + i] &&& 0x00FFFFFFu)
                    i <- i + 1
                int64 n
        | _ -> 0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDIBColorTable")>]
#endif
let gdiSetDIBColorTable (hdc: int64) (iStart: int64) (cEntries: int64) (prgbq: int64) : int64 =
    match lookupDC hdc with
    | Some dc when prgbq <> 0L ->
        match getDCTargetBitmap dc with
        | Some bm when bm.Palette.Length > 0 ->
            let start = i32 iStart
            let count = i32 cEntries
            let avail = bm.Palette.Length - start
            let n = if count < avail then count else avail
            if start < 0 || n <= 0 || not (validRange prgbq (int64 n * 4L)) then 0L
            else
                let mutable i = 0
                while i < n do
                    let q = ptrReadU32 (prgbq + int64 i * 4L)
                    bm.Palette.[start + i] <- 0xFF000000u ||| (q &&& 0x00FFFFFFu)
                    i <- i + 1
                int64 n
        | _ -> 0L
    | _ -> 0L

// ---- Blitting, AlphaBlend, TransparentBlt, Pixels ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_BitBlt")>]
#endif
let gdiBitBlt (hdcDst: int64) (x: int64) (y: int64) (cx: int64) (cy: int64)
              (hdcSrc: int64) (x1: int64) (y1: int64) (rop: int64) : int64 =
    boolRes (bitBlt hdcDst (i32 x) (i32 y) (i32 cx) (i32 cy) hdcSrc (i32 x1) (i32 y1) (u32 rop))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_StretchBlt")>]
#endif
let gdiStretchBlt (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                  (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (rop: int64) : int64 =
    boolRes (stretchBlt hdcDst (i32 xDst) (i32 yDst) (i32 wDst) (i32 hDst)
                        hdcSrc (i32 xSrc) (i32 ySrc) (i32 wSrc) (i32 hSrc) (u32 rop))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PatBlt")>]
#endif
let gdiPatBlt (hdc: int64) (x: int64) (y: int64) (w: int64) (h: int64) (rop: int64) : int64 =
    boolRes (patBlt hdc (i32 x) (i32 y) (i32 w) (i32 h) (u32 rop))

let private alphaBlendImpl (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                           (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (ftn: int64) : int64 =
    let bf = u32 ftn
    let blendOp = int (bf &&& 0xFFu)
    let srcConstAlpha = int ((bf >>> 16) &&& 0xFFu)
    let alphaFmt = int ((bf >>> 24) &&& 0xFFu)
    boolRes (alphaBlend hdcDst (i32 xDst) (i32 yDst) (i32 wDst) (i32 hDst)
                        hdcSrc (i32 xSrc) (i32 ySrc) (i32 wSrc) (i32 hSrc)
                        blendOp srcConstAlpha alphaFmt)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiAlphaBlend")>]
#endif
let gdiAlphaBlend (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                  (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (ftn: int64) : int64 =
    alphaBlendImpl hdcDst xDst yDst wDst hDst hdcSrc xSrc ySrc wSrc hSrc ftn

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_AlphaBlend")>]
#endif
let msimgAlphaBlend (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                    (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (ftn: int64) : int64 =
    alphaBlendImpl hdcDst xDst yDst wDst hDst hdcSrc xSrc ySrc wSrc hSrc ftn

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiTransparentBlt")>]
#endif
let gdiTransparentBlt (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                      (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (cr: int64) : int64 =
    boolRes (transparentBlt hdcDst (i32 xDst) (i32 yDst) (i32 wDst) (i32 hDst)
                            hdcSrc (i32 xSrc) (i32 ySrc) (i32 wSrc) (i32 hSrc) (u32 cr))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TransparentBlt")>]
#endif
let msimgTransparentBlt (hdcDst: int64) (xDst: int64) (yDst: int64) (wDst: int64) (hDst: int64)
                        (hdcSrc: int64) (xSrc: int64) (ySrc: int64) (wSrc: int64) (hSrc: int64) (cr: int64) : int64 =
    boolRes (transparentBlt hdcDst (i32 xDst) (i32 yDst) (i32 wDst) (i32 hDst)
                            hdcSrc (i32 xSrc) (i32 ySrc) (i32 wSrc) (i32 hSrc) (u32 cr))

let private gradientFillImpl (hdc: int64) (pVertex: int64) (nVertex: int64)
                             (pMesh: int64) (nMesh: int64) (ulMode: int64) : int64 =
    let nv = i32 nVertex
    let nm = i32 nMesh
    let mode = i32 ulMode
    if nv <= 0 || nm <= 0 || not (validRange pVertex (int64 nv * 16L)) || not (validRange pMesh (int64 nm * 8L)) then
        0L
    elif mode <> 0 && mode <> 1 then // GRADIENT_FILL_RECT_H = 0, GRADIENT_FILL_RECT_V = 1
        0L
    else
        let vertical = mode = 1
        let mutable ok = true
        let mutable m = 0
        while m < nm && ok do
            let idx0 = ptrRead32 (pMesh + int64 m * 8L)
            let idx1 = ptrRead32 (pMesh + int64 m * 8L + 4L)
            if idx0 >= 0 && idx0 < nv && idx1 >= 0 && idx1 < nv then
                let v0 = pVertex + int64 idx0 * 16L
                let v1 = pVertex + int64 idx1 * 16L
                ok <- gradientFillRect hdc
                          (ptrRead32 v0) (ptrRead32 (v0 + 4L))
                          (ptrRead32 v1) (ptrRead32 (v1 + 4L))
                          (ptrRead16 (v0 + 8L) >>> 8) (ptrRead16 (v0 + 10L) >>> 8) (ptrRead16 (v0 + 12L) >>> 8)
                          (ptrRead16 (v1 + 8L) >>> 8) (ptrRead16 (v1 + 10L) >>> 8) (ptrRead16 (v1 + 12L) >>> 8)
                          vertical
            else
                ok <- false
            m <- m + 1
        boolRes ok

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiGradientFill")>]
#endif
let gdiGradientFill (hdc: int64) (pVertex: int64) (nVertex: int64) (pMesh: int64) (nMesh: int64) (ulMode: int64) : int64 =
    gradientFillImpl hdc pVertex nVertex pMesh nMesh ulMode

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GradientFill")>]
#endif
let msimgGradientFill (hdc: int64) (pVertex: int64) (nVertex: int64) (pMesh: int64) (nMesh: int64) (ulMode: int64) : int64 =
    gradientFillImpl hdc pVertex nVertex pMesh nMesh ulMode

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPixel")>]
#endif
let gdiSetPixel (hdc: int64) (x: int64) (y: int64) (cr: int64) : int64 =
    int64 (setPixel hdc (i32 x) (i32 y) (u32 cr))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPixelV")>]
#endif
let gdiSetPixelV (hdc: int64) (x: int64) (y: int64) (cr: int64) : int64 =
    boolRes (setPixel hdc (i32 x) (i32 y) (u32 cr) <> CLR_INVALID)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPixel")>]
#endif
let gdiGetPixel (hdc: int64) (x: int64) (y: int64) : int64 =
    int64 (getPixel hdc (i32 x) (i32 y))

// ---- Pens & Brushes ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateSolidBrush")>]
#endif
let gdiCreateSolidBrush (cr: int64) : int64 =
    createSolidBrush (u32 cr)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateHatchBrush")>]
#endif
let gdiCreateHatchBrush (hatch: int64) (cr: int64) : int64 =
    createHatchBrush (i32 hatch) (u32 cr)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePatternBrush")>]
#endif
let gdiCreatePatternBrush (hbmp: int64) : int64 =
    createPatternBrush hbmp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateBrushIndirect")>]
#endif
let gdiCreateBrushIndirect (plb: int64) : int64 =
    if not (validRange plb 16L) then 0L
    else
        let style = ptrRead32 plb
        let color = ptrReadU32 (plb + 4L)
        let hatch = int (ptrRead64 (plb + 8L))
        createBrushIndirect style color hatch

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePen")>]
#endif
let gdiCreatePen (style: int64) (width: int64) (cr: int64) : int64 =
    createPen (i32 style) (i32 width) (u32 cr) false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePenIndirect")>]
#endif
let gdiCreatePenIndirect (plp: int64) : int64 =
    if not (validRange plp 16L) then 0L
    else
        let style = ptrRead32 plp
        let width = ptrRead32 (plp + 4L)
        let color = ptrReadU32 (plp + 12L)
        createPen style width color false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtCreatePen")>]
#endif
let gdiExtCreatePen (penStyle: int64) (width: int64) (plb: int64) (_cStyle: int64) (_pStyle: int64) : int64 =
    if not (validRange plb 16L) then 0L
    else
        let color = ptrReadU32 (plb + 4L)
        createPen (i32 penStyle &&& 0xF) (i32 width) color true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDCBrushColor")>]
#endif
let gdiSetDCBrushColor (hdc: int64) (cr: int64) : int64 =
    match lookupDC hdc with
    | None -> int64 CLR_INVALID
    | Some dc ->
        let prev = dc.State.DCBrushColor
        dc.State.DCBrushColor <- u32 cr &&& 0x00FFFFFFu
        int64 prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDCBrushColor")>]
#endif
let gdiGetDCBrushColor (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.DCBrushColor
    | None -> int64 CLR_INVALID

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDCPenColor")>]
#endif
let gdiSetDCPenColor (hdc: int64) (cr: int64) : int64 =
    match lookupDC hdc with
    | None -> int64 CLR_INVALID
    | Some dc ->
        let prev = dc.State.DCPenColor
        dc.State.DCPenColor <- u32 cr &&& 0x00FFFFFFu
        int64 prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDCPenColor")>]
#endif
let gdiGetDCPenColor (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.DCPenColor
    | None -> int64 CLR_INVALID

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetBrushOrgEx")>]
#endif
let gdiSetBrushOrgEx (hdc: int64) (x: int64) (y: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        writePoint lppt dc.State.BrushOrgX dc.State.BrushOrgY
        dc.State.BrushOrgX <- i32 x
        dc.State.BrushOrgY <- i32 y
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBrushOrgEx")>]
#endif
let gdiGetBrushOrgEx (hdc: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lppt 8L ->
        writePoint lppt dc.State.BrushOrgX dc.State.BrushOrgY
        1L
    | _ -> 0L

// ---- Shapes & Lines ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Rectangle")>]
#endif
let gdiRectangle (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    boolRes (rectangle hdc (i32 l) (i32 t) (i32 r) (i32 b))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RoundRect")>]
#endif
let gdiRoundRect (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64) (ew: int64) (eh: int64) : int64 =
    boolRes (roundRect hdc (i32 l) (i32 t) (i32 r) (i32 b) (i32 ew) (i32 eh))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Ellipse")>]
#endif
let gdiEllipse (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    boolRes (ellipse hdc (i32 l) (i32 t) (i32 r) (i32 b))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MoveToEx")>]
#endif
let gdiMoveToEx (hdc: int64) (x: int64) (y: int64) (lppt: int64) : int64 =
    match moveToEx hdc (i32 x) (i32 y) with
    | Some (px, py) ->
        writePoint lppt px py
        1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCurrentPositionEx")>]
#endif
let gdiGetCurrentPositionEx (hdc: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lppt 8L ->
        writePoint lppt dc.State.PenX dc.State.PenY
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LineTo")>]
#endif
let gdiLineTo (hdc: int64) (x: int64) (y: int64) : int64 =
    boolRes (lineTo hdc (i32 x) (i32 y))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Polyline")>]
#endif
let gdiPolyline (hdc: int64) (apt: int64) (cpt: int64) : int64 =
    match readPoints apt (i32 cpt) with
    | Some pts -> boolRes (polyline hdc pts)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PolyPolyline")>]
#endif
let gdiPolyPolyline (hdc: int64) (apt: int64) (asz: int64) (csz: int64) : int64 =
    let polyCount = i32 csz
    if polyCount <= 0 || not (validRange asz (int64 polyCount * 4L)) then 0L
    else
        let mutable ok = true
        let mutable ptOffset = 0L
        let mutable i = 0
        while i < polyCount && ok do
            let n = ptrRead32 (asz + int64 i * 4L)
            match readPoints (apt + ptOffset * 8L) n with
            | Some pts -> ok <- polyline hdc pts
            | None -> ok <- false
            ptOffset <- ptOffset + int64 n
            i <- i + 1
        boolRes ok

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Polygon")>]
#endif
let gdiPolygon (hdc: int64) (apt: int64) (cpt: int64) : int64 =
    match readPoints apt (i32 cpt) with
    | Some pts -> boolRes (polygon hdc pts)
    | None -> 0L

// ---- Regions & Clipping ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateRectRgn")>]
#endif
let gdiCreateRectRgn (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    createRectRgn (i32 l) (i32 t) (i32 r) (i32 b)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateRectRgnIndirect")>]
#endif
let gdiCreateRectRgnIndirect (lprc: int64) : int64 =
    match readRect lprc with
    | Some r -> createRectRgn r.Left r.Top r.Right r.Bottom
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateEllipticRgn")>]
#endif
let gdiCreateEllipticRgn (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    createEllipticRgn (i32 l) (i32 t) (i32 r) (i32 b)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateRoundRectRgn")>]
#endif
let gdiCreateRoundRectRgn (l: int64) (t: int64) (r: int64) (b: int64) (ew: int64) (eh: int64) : int64 =
    createRoundRectRgn (i32 l) (i32 t) (i32 r) (i32 b) (i32 ew) (i32 eh)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePolygonRgn")>]
#endif
let gdiCreatePolygonRgn (pptl: int64) (cPoint: int64) (iMode: int64) : int64 =
    match readPoints pptl (i32 cPoint) with
    | Some pts -> createPolygonRgn pts (i32 iMode)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtCreateRegion")>]
#endif
let gdiExtCreateRegion (_lpx: int64) (nCount: int64) (lpData: int64) : int64 =
    let cb = i32 nCount
    if cb < 32 || not (validRange lpData (int64 cb)) then 0L
    else
        let rCount = ptrRead32 (lpData + 8L)
        if rCount < 0 || 32 + rCount * 16 > cb then 0L
        else
            let mutable acc = emptyRects
            let mutable i = 0
            while i < rCount do
                let off = lpData + 32L + int64 i * 16L
                let r = rgnRect (ptrRead32 off) (ptrRead32 (off + 4L)) (ptrRead32 (off + 8L)) (ptrRead32 (off + 12L))
                acc <- rgnCombineRects acc r RGN_OR
                i <- i + 1
            allocObj (ObjRegion { Rects = acc })

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CombineRgn")>]
#endif
let gdiCombineRgn (hrgnDst: int64) (hrgnSrc1: int64) (hrgnSrc2: int64) (iMode: int64) : int64 =
    int64 (combineRgn hrgnDst hrgnSrc1 hrgnSrc2 (i32 iMode))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SelectClipRgn")>]
#endif
let gdiSelectClipRgn (hdc: int64) (hrgn: int64) : int64 =
    int64 (selectClipRgn hdc hrgn)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IntersectClipRect")>]
#endif
let gdiIntersectClipRect (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    int64 (intersectClipRect hdc (i32 l) (i32 t) (i32 r) (i32 b))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExcludeClipRect")>]
#endif
let gdiExcludeClipRect (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    int64 (excludeClipRect hdc (i32 l) (i32 t) (i32 r) (i32 b))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipBox")>]
#endif
let gdiGetClipBox (hdc: int64) (lprc: int64) : int64 =
    let c, rc = getClipBox hdc
    if c <> RGN_ERROR then writeRect lprc rc
    int64 c

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipRgn")>]
#endif
let gdiGetClipRgn (hdc: int64) (hrgn: int64) : int64 =
    int64 (getClipRgn hdc hrgn)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetRgnBox")>]
#endif
let gdiGetRgnBox (hrgn: int64) (lprc: int64) : int64 =
    match lookupObj hrgn with
    | Some (ObjRegion rgn) ->
        let c = rgnComplexity rgn.Rects
        writeRect lprc (rgnBounds rgn.Rects)
        int64 c
    | _ -> int64 RGN_ERROR

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_OffsetRgn")>]
#endif
let gdiOffsetRgn (hrgn: int64) (dx: int64) (dy: int64) : int64 =
    int64 (offsetRgn hrgn (i32 dx) (i32 dy))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetRectRgn")>]
#endif
let gdiSetRectRgn (hrgn: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    boolRes (setRectRgn hrgn (i32 l) (i32 t) (i32 r) (i32 b))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PtInRegion")>]
#endif
let gdiPtInRegion (hrgn: int64) (x: int64) (y: int64) : int64 =
    boolRes (ptInRegion hrgn (i32 x) (i32 y))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RectVisible")>]
#endif
let gdiRectVisible (hdc: int64) (lprc: int64) : int64 =
    match readRect lprc with
    | Some r -> boolRes (rectVisible hdc r.Left r.Top r.Right r.Bottom)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EqualRgn")>]
#endif
let gdiEqualRgn (hrgn1: int64) (hrgn2: int64) : int64 =
    match lookupObj hrgn1, lookupObj hrgn2 with
    | Some (ObjRegion r1), Some (ObjRegion r2) -> boolRes (rgnEqual r1.Rects r2.Rects)
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FillRgn")>]
#endif
let gdiFillRgn (hdc: int64) (hrgn: int64) (hbr: int64) : int64 =
    boolRes (fillRgn hdc hrgn hbr)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FrameRgn")>]
#endif
let gdiFrameRgn (hdc: int64) (hrgn: int64) (hbr: int64) (w: int64) (h: int64) : int64 =
    boolRes (frameRgn hdc hrgn hbr (i32 w) (i32 h))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InvertRgn")>]
#endif
let gdiInvertRgn (hdc: int64) (hrgn: int64) : int64 =
    boolRes (invertRgn hdc hrgn)

// ---- Fonts, Text Rendering & Text Metrics ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFontIndirectW")>]
#endif
let gdiCreateFontIndirectW (lplf: int64) : int64 =
    if not (validRange lplf 92L) then 0L
    else
        let face = readWideCodeUnits (lplf + 28L) 32
        createFontObj
            (ptrRead32 lplf) (ptrRead32 (lplf + 4L)) (ptrRead32 (lplf + 8L)) (ptrRead32 (lplf + 12L))
            (ptrRead32 (lplf + 16L)) (ptrRead8 (lplf + 20L) <> 0) (ptrRead8 (lplf + 21L) <> 0)
            (ptrRead8 (lplf + 22L) <> 0) (ptrRead8 (lplf + 23L)) (ptrRead8 (lplf + 24L))
            (ptrRead8 (lplf + 25L)) (ptrRead8 (lplf + 26L)) (ptrRead8 (lplf + 27L)) face

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFontIndirectA")>]
#endif
let gdiCreateFontIndirectA (lplf: int64) : int64 =
    if not (validRange lplf 60L) then 0L
    else
        let face = readAnsiCodeUnits (lplf + 28L) 32
        createFontObj
            (ptrRead32 lplf) (ptrRead32 (lplf + 4L)) (ptrRead32 (lplf + 8L)) (ptrRead32 (lplf + 12L))
            (ptrRead32 (lplf + 16L)) (ptrRead8 (lplf + 20L) <> 0) (ptrRead8 (lplf + 21L) <> 0)
            (ptrRead8 (lplf + 22L) <> 0) (ptrRead8 (lplf + 23L)) (ptrRead8 (lplf + 24L))
            (ptrRead8 (lplf + 25L)) (ptrRead8 (lplf + 26L)) (ptrRead8 (lplf + 27L)) face

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFontW")>]
#endif
let gdiCreateFontW (cH: int64) (cW: int64) (cEsc: int64) (cOri: int64) (cWeight: int64)
                   (bItalic: int64) (bUnder: int64) (bStrike: int64) (iCharSet: int64)
                   (iOutPrec: int64) (iClipPrec: int64) (iQual: int64) (iPitchFam: int64)
                   (pszFace: int64) : int64 =
    let face = if pszFace <> 0L then readWideCodeUnits pszFace 32 else Array.zeroCreate 0
    createFontObj (i32 cH) (i32 cW) (i32 cEsc) (i32 cOri) (i32 cWeight)
                  (i32 bItalic <> 0) (i32 bUnder <> 0) (i32 bStrike <> 0)
                  (i32 iCharSet) (i32 iOutPrec) (i32 iClipPrec) (i32 iQual) (i32 iPitchFam) face

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateFontA")>]
#endif
let gdiCreateFontA (cH: int64) (cW: int64) (cEsc: int64) (cOri: int64) (cWeight: int64)
                   (bItalic: int64) (bUnder: int64) (bStrike: int64) (iCharSet: int64)
                   (iOutPrec: int64) (iClipPrec: int64) (iQual: int64) (iPitchFam: int64)
                   (pszFace: int64) : int64 =
    let face = if pszFace <> 0L then readAnsiCodeUnits pszFace 32 else Array.zeroCreate 0
    createFontObj (i32 cH) (i32 cW) (i32 cEsc) (i32 cOri) (i32 cWeight)
                  (i32 bItalic <> 0) (i32 bUnder <> 0) (i32 bStrike <> 0)
                  (i32 iCharSet) (i32 iOutPrec) (i32 iClipPrec) (i32 iQual) (i32 iPitchFam) face

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TextOutW")>]
#endif
let gdiTextOutW (hdc: int64) (x: int64) (y: int64) (lpStr: int64) (c: int64) : int64 =
    let count = i32 c
    if count < 0 || (count > 0 && not (validRange lpStr (int64 count * 2L))) then 0L
    else
        let chars = readWideExact lpStr count
        boolRes (extTextOut hdc (i32 x) (i32 y) 0 None chars None)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TextOutA")>]
#endif
let gdiTextOutA (hdc: int64) (x: int64) (y: int64) (lpStr: int64) (c: int64) : int64 =
    let count = i32 c
    if count < 0 || (count > 0 && not (validRange lpStr (int64 count))) then 0L
    else
        let chars = readAnsiExact lpStr count
        boolRes (extTextOut hdc (i32 x) (i32 y) 0 None chars None)

let private readDxArray (lpDx: int64) (count: int) : int[] option =
    if lpDx = 0L || count <= 0 || not (validRange lpDx (int64 count * 4L)) then None
    else
        let arr : int[] = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            arr.[i] <- ptrRead32 (lpDx + int64 i * 4L)
            i <- i + 1
        Some arr

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtTextOutW")>]
#endif
let gdiExtTextOutW (hdc: int64) (x: int64) (y: int64) (options: int64) (lprc: int64)
                   (lpStr: int64) (c: int64) (lpDx: int64) : int64 =
    let count = i32 c
    if count < 0 || (count > 0 && not (validRange lpStr (int64 count * 2L))) then 0L
    else
        let rcOpt = if lprc <> 0L then readRect lprc else None
        let chars = readWideExact lpStr count
        let dxOpt = readDxArray lpDx count
        boolRes (extTextOut hdc (i32 x) (i32 y) (i32 options) rcOpt chars dxOpt)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ExtTextOutA")>]
#endif
let gdiExtTextOutA (hdc: int64) (x: int64) (y: int64) (options: int64) (lprc: int64)
                   (lpStr: int64) (c: int64) (lpDx: int64) : int64 =
    let count = i32 c
    if count < 0 || (count > 0 && not (validRange lpStr (int64 count))) then 0L
    else
        let rcOpt = if lprc <> 0L then readRect lprc else None
        let chars = readAnsiExact lpStr count
        let dxOpt = readDxArray lpDx count
        boolRes (extTextOut hdc (i32 x) (i32 y) (i32 options) rcOpt chars dxOpt)

let private getTextExtentCore (hdc: int64) (lpStr: int64) (c: int) (lpsz: int64) (wide: bool) : int64 =
    if c < 0 || not (validRange lpsz 8L) then 0L
    elif c > 0 && not (validRange lpStr (int64 c * (if wide then 2L else 1L))) then 0L
    else
        let chars = if wide then readWideExact lpStr c else readAnsiExact lpStr c
        match getTextExtentPoint32 hdc chars with
        | Some (w, h) ->
            writePoint lpsz w h
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextExtentPoint32W")>]
#endif
let gdiGetTextExtentPoint32W (hdc: int64) (lpStr: int64) (c: int64) (lpsz: int64) : int64 =
    getTextExtentCore hdc lpStr (i32 c) lpsz true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextExtentPoint32A")>]
#endif
let gdiGetTextExtentPoint32A (hdc: int64) (lpStr: int64) (c: int64) (lpsz: int64) : int64 =
    getTextExtentCore hdc lpStr (i32 c) lpsz false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextExtentPointW")>]
#endif
let gdiGetTextExtentPointW (hdc: int64) (lpStr: int64) (c: int64) (lpsz: int64) : int64 =
    getTextExtentCore hdc lpStr (i32 c) lpsz true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextExtentPointA")>]
#endif
let gdiGetTextExtentPointA (hdc: int64) (lpStr: int64) (c: int64) (lpsz: int64) : int64 =
    getTextExtentCore hdc lpStr (i32 c) lpsz false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextExtentExPointW")>]
#endif
let gdiGetTextExtentExPointW (hdc: int64) (lpStr: int64) (cch: int64) (nMaxExtent: int64)
                             (lpnFit: int64) (alpDx: int64) (lpSize: int64) : int64 =
    let count = i32 cch
    let maxExt = i32 nMaxExtent
    if count < 0 || not (validRange lpSize 8L) then 0L
    else
        match lookupDC hdc with
        | Some dc ->
            match getDCFont dc with
            | Some font ->
                let chars = readWideExact lpStr count
                let mutable acc = 0
                let mutable fit = 0
                let mutable i = 0
                while i < count do
                    acc <- acc + charAdvance font chars.[i]
                    if alpDx <> 0L && validRange (alpDx + int64 i * 4L) 4L then
                        ptrWrite32 (alpDx + int64 i * 4L) acc
                    if lpnFit <> 0L && acc <= maxExt then
                        fit <- i + 1
                    i <- i + 1
                if lpnFit <> 0L && validRange lpnFit 4L then
                    ptrWrite32 lpnFit fit
                let _, h = measureCodeUnits font chars
                writePoint lpSize acc h
                1L
            | None -> 0L
        | None -> 0L

let private writeTextMetricsHeader (ptr: int64) (m: GdiTextMetrics) : unit =
    ptrWrite32 ptr m.Height
    ptrWrite32 (ptr + 4L) m.Ascent
    ptrWrite32 (ptr + 8L) m.Descent
    ptrWrite32 (ptr + 12L) m.InternalLeading
    ptrWrite32 (ptr + 16L) m.ExternalLeading
    ptrWrite32 (ptr + 20L) m.AveCharWidth
    ptrWrite32 (ptr + 24L) m.MaxCharWidth
    ptrWrite32 (ptr + 28L) m.Weight
    ptrWrite32 (ptr + 32L) m.Overhang
    ptrWrite32 (ptr + 36L) m.DigitizedAspectX
    ptrWrite32 (ptr + 40L) m.DigitizedAspectY

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextMetricsW")>]
#endif
let gdiGetTextMetricsW (hdc: int64) (lptm: int64) : int64 =
    if not (validRange lptm 60L) then 0L
    else
        match getTextMetricsDC hdc with
        | None -> 0L
        | Some m ->
            writeTextMetricsHeader lptm m
            ptrWrite16 (lptm + 44L) m.FirstChar
            ptrWrite16 (lptm + 46L) m.LastChar
            ptrWrite16 (lptm + 48L) m.DefaultChar
            ptrWrite16 (lptm + 50L) m.BreakChar
            ptrWrite8 (lptm + 52L) (if m.Italic then 1 else 0)
            ptrWrite8 (lptm + 53L) (if m.Underlined then 1 else 0)
            ptrWrite8 (lptm + 54L) (if m.StruckOut then 1 else 0)
            ptrWrite8 (lptm + 55L) m.PitchAndFamily
            ptrWrite8 (lptm + 56L) m.CharSet
            1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextMetricsA")>]
#endif
let gdiGetTextMetricsA (hdc: int64) (lptm: int64) : int64 =
    if not (validRange lptm 56L) then 0L
    else
        match getTextMetricsDC hdc with
        | None -> 0L
        | Some m ->
            writeTextMetricsHeader lptm m
            ptrWrite8 (lptm + 44L) m.FirstChar
            ptrWrite8 (lptm + 45L) m.LastChar
            ptrWrite8 (lptm + 46L) m.DefaultChar
            ptrWrite8 (lptm + 47L) m.BreakChar
            ptrWrite8 (lptm + 48L) (if m.Italic then 1 else 0)
            ptrWrite8 (lptm + 49L) (if m.Underlined then 1 else 0)
            ptrWrite8 (lptm + 50L) (if m.StruckOut then 1 else 0)
            ptrWrite8 (lptm + 51L) m.PitchAndFamily
            ptrWrite8 (lptm + 52L) m.CharSet
            1L

let private getCharWidthRange (hdc: int64) (iFirst: int) (iLast: int) (lpBuf: int64) : int64 =
    if iLast < iFirst || not (validRange lpBuf (int64 (iLast - iFirst + 1) * 4L)) then 0L
    else
        match lookupDC hdc with
        | Some dc ->
            match getDCFont dc with
            | Some font ->
                let mutable ch = iFirst
                let mutable idx = 0
                while ch <= iLast do
                    ptrWrite32 (lpBuf + int64 idx * 4L) (charAdvance font ch)
                    ch <- ch + 1
                    idx <- idx + 1
                1L
            | None -> 0L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCharWidthW")>]
#endif
let gdiGetCharWidthW (hdc: int64) (iFirst: int64) (iLast: int64) (lpBuf: int64) : int64 =
    getCharWidthRange hdc (i32 iFirst) (i32 iLast) lpBuf

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCharWidth32W")>]
#endif
let gdiGetCharWidth32W (hdc: int64) (iFirst: int64) (iLast: int64) (lpBuf: int64) : int64 =
    getCharWidthRange hdc (i32 iFirst) (i32 iLast) lpBuf

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCharABCWidthsW")>]
#endif
let gdiGetCharABCWidthsW (hdc: int64) (uFirst: int64) (uLast: int64) (lpAbc: int64) : int64 =
    let f = i32 uFirst
    let l = i32 uLast
    if l < f || not (validRange lpAbc (int64 (l - f + 1) * 12L)) then 0L
    else
        match lookupDC hdc with
        | Some dc ->
            match getDCFont dc with
            | Some font ->
                let mutable ch = f
                let mutable idx = 0
                while ch <= l do
                    let abc = charAbc font ch
                    let off = lpAbc + int64 idx * 12L
                    ptrWrite32 off abc.A
                    ptrWrite32 (off + 4L) abc.B
                    ptrWrite32 (off + 8L) abc.C
                    ch <- ch + 1
                    idx <- idx + 1
                1L
            | None -> 0L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCharWidthInfo")>]
#endif
let gdiGetCharWidthInfo (hdc: int64) (pInfo: int64) : int64 =
    if not (validRange pInfo 12L) then 0L
    else
        match getTextMetricsDC hdc with
        | Some m ->
            ptrWrite32 pInfo 0
            ptrWrite32 (pInfo + 4L) 0
            ptrWrite32 (pInfo + 8L) m.AveCharWidth
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiGetCharDimensions")>]
#endif
let gdiGetCharDimensions (hdc: int64) (lptm: int64) (pHeight: int64) : int64 =
    match getTextMetricsDC hdc with
    | None -> 0L
    | Some m ->
        if lptm <> 0L then
            let _ = gdiGetTextMetricsW hdc lptm
            ()
        if pHeight <> 0L && validRange pHeight 4L then
            ptrWrite32 pHeight m.Height
        int64 m.AveCharWidth

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GdiGetCodePage")>]
#endif
let gdiGetCodePage (_hdc: int64) : int64 = 1252L // CP_ACP Western Latin

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextCharsetInfo")>]
#endif
let gdiGetTextCharsetInfo (hdc: int64) (lpSig: int64) (_dwFlags: int64) : int64 =
    match lookupDC hdc with
    | Some dc ->
        let cs =
            match getDCFont dc with
            | Some f -> f.CharSet
            | None -> 0
        if lpSig <> 0L && validRange lpSig 24L then
            zeroNative lpSig 24L
            ptrWrite32 lpSig 1 // Latin-1 Unicode subset bit
        int64 cs
    | None -> 1L // DEFAULT_CHARSET

// ---- DC Attributes, Colors, Coordinates & Transforms ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetTextColor")>]
#endif
let gdiSetTextColor (hdc: int64) (cr: int64) : int64 =
    match lookupDC hdc with
    | None -> int64 CLR_INVALID
    | Some dc ->
        let prev = dc.State.TextColor
        dc.State.TextColor <- u32 cr &&& 0x00FFFFFFu
        int64 prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextColor")>]
#endif
let gdiGetTextColor (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.TextColor
    | None -> int64 CLR_INVALID

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetBkColor")>]
#endif
let gdiSetBkColor (hdc: int64) (cr: int64) : int64 =
    match lookupDC hdc with
    | None -> int64 CLR_INVALID
    | Some dc ->
        let prev = dc.State.BkColor
        dc.State.BkColor <- u32 cr &&& 0x00FFFFFFu
        int64 prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBkColor")>]
#endif
let gdiGetBkColor (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.BkColor
    | None -> int64 CLR_INVALID

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetBkMode")>]
#endif
let gdiSetBkMode (hdc: int64) (mode: int64) : int64 =
    let m = i32 mode
    match lookupDC hdc with
    | Some dc when m = TRANSPARENT || m = OPAQUE ->
        let prev = dc.State.BkMode
        dc.State.BkMode <- m
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetBkMode")>]
#endif
let gdiGetBkMode (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.BkMode
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetTextAlign")>]
#endif
let gdiSetTextAlign (hdc: int64) (align: int64) : int64 =
    match lookupDC hdc with
    | None -> 0xFFFFFFFFL
    | Some dc ->
        let prev = dc.State.TextAlign
        dc.State.TextAlign <- i32 align
        int64 prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTextAlign")>]
#endif
let gdiGetTextAlign (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.TextAlign
    | None -> 0xFFFFFFFFL

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetROP2")>]
#endif
let gdiSetROP2 (hdc: int64) (rop2: int64) : int64 =
    let r = i32 rop2
    match lookupDC hdc with
    | Some dc when r >= R2_BLACK && r <= R2_WHITE ->
        let prev = dc.State.Rop2
        dc.State.Rop2 <- r
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetROP2")>]
#endif
let gdiGetROP2 (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.Rop2
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMapMode")>]
#endif
let gdiSetMapMode (hdc: int64) (mode: int64) : int64 =
    let m = i32 mode
    match lookupDC hdc with
    | Some dc when m >= MM_TEXT && m <= MM_ANISOTROPIC ->
        let prev = dc.State.MapMode
        dc.State.MapMode <- m
        if m = MM_TEXT then
            dc.State.WindowExtX <- 1
            dc.State.WindowExtY <- 1
            dc.State.ViewportExtX <- 1
            dc.State.ViewportExtY <- 1
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMapMode")>]
#endif
let gdiGetMapMode (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.MapMode
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPolyFillMode")>]
#endif
let gdiSetPolyFillMode (hdc: int64) (mode: int64) : int64 =
    let m = i32 mode
    match lookupDC hdc with
    | Some dc when m = ALTERNATE || m = WINDING ->
        let prev = dc.State.PolyFillMode
        dc.State.PolyFillMode <- m
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPolyFillMode")>]
#endif
let gdiGetPolyFillMode (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.PolyFillMode
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetStretchBltMode")>]
#endif
let gdiSetStretchBltMode (hdc: int64) (mode: int64) : int64 =
    let m = i32 mode
    match lookupDC hdc with
    | Some dc when m >= BLACKONWHITE && m <= HALFTONE ->
        let prev = dc.State.StretchMode
        dc.State.StretchMode <- m
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetStretchBltMode")>]
#endif
let gdiGetStretchBltMode (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.StretchMode
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetGraphicsMode")>]
#endif
let gdiSetGraphicsMode (hdc: int64) (mode: int64) : int64 =
    let m = i32 mode
    match lookupDC hdc with
    | Some dc when m = GM_COMPATIBLE || m = GM_ADVANCED ->
        let prev = dc.State.GraphicsMode
        dc.State.GraphicsMode <- m
        int64 prev
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetGraphicsMode")>]
#endif
let gdiGetGraphicsMode (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.GraphicsMode
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetLayout")>]
#endif
let gdiSetLayout (hdc: int64) (layout: int64) : int64 =
    match lookupDC hdc with
    | Some dc ->
        let prev = dc.State.Layout
        dc.State.Layout <- i32 layout
        int64 prev
    | None -> 0xFFFFFFFFL

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetLayout")>]
#endif
let gdiGetLayout (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some dc -> int64 dc.State.Layout
    | None -> 0xFFFFFFFFL

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetViewportOrgEx")>]
#endif
let gdiSetViewportOrgEx (hdc: int64) (x: int64) (y: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        writePoint lppt dc.State.ViewportOrgX dc.State.ViewportOrgY
        dc.State.ViewportOrgX <- i32 x
        dc.State.ViewportOrgY <- i32 y
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetViewportOrgEx")>]
#endif
let gdiGetViewportOrgEx (hdc: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lppt 8L ->
        writePoint lppt dc.State.ViewportOrgX dc.State.ViewportOrgY
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_OffsetViewportOrgEx")>]
#endif
let gdiOffsetViewportOrgEx (hdc: int64) (dx: int64) (dy: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        writePoint lppt dc.State.ViewportOrgX dc.State.ViewportOrgY
        dc.State.ViewportOrgX <- dc.State.ViewportOrgX + i32 dx
        dc.State.ViewportOrgY <- dc.State.ViewportOrgY + i32 dy
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowOrgEx")>]
#endif
let gdiSetWindowOrgEx (hdc: int64) (x: int64) (y: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        writePoint lppt dc.State.WindowOrgX dc.State.WindowOrgY
        dc.State.WindowOrgX <- i32 x
        dc.State.WindowOrgY <- i32 y
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowOrgEx")>]
#endif
let gdiGetWindowOrgEx (hdc: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lppt 8L ->
        writePoint lppt dc.State.WindowOrgX dc.State.WindowOrgY
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_OffsetWindowOrgEx")>]
#endif
let gdiOffsetWindowOrgEx (hdc: int64) (dx: int64) (dy: int64) (lppt: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        writePoint lppt dc.State.WindowOrgX dc.State.WindowOrgY
        dc.State.WindowOrgX <- dc.State.WindowOrgX + i32 dx
        dc.State.WindowOrgY <- dc.State.WindowOrgY + i32 dy
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetViewportExtEx")>]
#endif
let gdiSetViewportExtEx (hdc: int64) (x: int64) (y: int64) (lpsz: int64) : int64 =
    match lookupDC hdc with
    | Some dc when i32 x <> 0 && i32 y <> 0 ->
        writePoint lpsz dc.State.ViewportExtX dc.State.ViewportExtY
        dc.State.ViewportExtX <- i32 x
        dc.State.ViewportExtY <- i32 y
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetViewportExtEx")>]
#endif
let gdiGetViewportExtEx (hdc: int64) (lpsz: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lpsz 8L ->
        writePoint lpsz dc.State.ViewportExtX dc.State.ViewportExtY
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowExtEx")>]
#endif
let gdiSetWindowExtEx (hdc: int64) (x: int64) (y: int64) (lpsz: int64) : int64 =
    match lookupDC hdc with
    | Some dc when i32 x <> 0 && i32 y <> 0 ->
        writePoint lpsz dc.State.WindowExtX dc.State.WindowExtY
        dc.State.WindowExtX <- i32 x
        dc.State.WindowExtY <- i32 y
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowExtEx")>]
#endif
let gdiGetWindowExtEx (hdc: int64) (lpsz: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lpsz 8L ->
        writePoint lpsz dc.State.WindowExtX dc.State.WindowExtY
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWorldTransform")>]
#endif
let gdiSetWorldTransform (hdc: int64) (lpxf: int64) : int64 =
    match lookupDC hdc with
    | Some dc when dc.State.GraphicsMode = GM_ADVANCED && validRange lpxf 24L ->
        let m11 = bitsToFloat32 (ptrRead32 lpxf)
        let m12 = bitsToFloat32 (ptrRead32 (lpxf + 4L))
        let m21 = bitsToFloat32 (ptrRead32 (lpxf + 8L))
        let m22 = bitsToFloat32 (ptrRead32 (lpxf + 12L))
        let dx = bitsToFloat32 (ptrRead32 (lpxf + 16L))
        let dy = bitsToFloat32 (ptrRead32 (lpxf + 20L))
        if m11 * m22 - m12 * m21 = 0.0f then 0L
        else
            dc.State.WorldTransform <- { M11 = m11; M12 = m12; M21 = m21; M22 = m22; Dx = dx; Dy = dy }
            1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWorldTransform")>]
#endif
let gdiGetWorldTransform (hdc: int64) (lpxf: int64) : int64 =
    match lookupDC hdc with
    | Some dc when validRange lpxf 24L ->
        let m = dc.State.WorldTransform
        ptrWrite32 lpxf (float32ToBits m.M11)
        ptrWrite32 (lpxf + 4L) (float32ToBits m.M12)
        ptrWrite32 (lpxf + 8L) (float32ToBits m.M21)
        ptrWrite32 (lpxf + 12L) (float32ToBits m.M22)
        ptrWrite32 (lpxf + 16L) (float32ToBits m.Dx)
        ptrWrite32 (lpxf + 20L) (float32ToBits m.Dy)
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LPtoDP")>]
#endif
let gdiLPtoDP (hdc: int64) (lppt: int64) (c: int64) : int64 =
    let count = i32 c
    match lookupDC hdc with
    | Some dc when count > 0 && validRange lppt (int64 count * 8L) ->
        let mutable i = 0
        while i < count do
            let off = lppt + int64 i * 8L
            let dx, dy = lpToDp dc.State (ptrRead32 off) (ptrRead32 (off + 4L))
            ptrWrite32 off dx
            ptrWrite32 (off + 4L) dy
            i <- i + 1
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DPtoLP")>]
#endif
let gdiDPtoLP (hdc: int64) (lppt: int64) (c: int64) : int64 =
    let count = i32 c
    match lookupDC hdc with
    | Some dc when count > 0 && validRange lppt (int64 count * 8L) ->
        let mutable i = 0
        while i < count do
            let off = lppt + int64 i * 8L
            let lx, ly = dpToLp dc.State (ptrRead32 off) (ptrRead32 (off + 4L))
            ptrWrite32 off lx
            ptrWrite32 (off + 4L) ly
            i <- i + 1
        1L
    | _ -> 0L

// ---- Device Caps, Palettes & Hardware Capability Denials ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDeviceCaps")>]
#endif
let gdiGetDeviceCaps (hdc: int64) (index: int64) : int64 =
    int64 (getDeviceCaps hdc (i32 index))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNearestColor")>]
#endif
let gdiGetNearestColor (hdc: int64) (cr: int64) : int64 =
    match lookupDC hdc with
    | Some _ -> int64 (u32 cr &&& 0x00FFFFFFu)
    | None -> int64 CLR_INVALID

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePalette")>]
#endif
let gdiCreatePalette (plpal: int64) : int64 =
    if not (validRange plpal 4L) then 0L
    else
        let n = ptrRead16 (plpal + 2L)
        if n <= 0 || n > 256 || not (validRange (plpal + 4L) (int64 n * 4L)) then 0L
        else
            let entries : uint32[] = Array.zeroCreate n
            let mutable i = 0
            while i < n do
                entries.[i] <- ptrReadU32 (plpal + 4L + int64 i * 4L) &&& 0x00FFFFFFu
                i <- i + 1
            allocObj (ObjPalette { Entries = entries; IsStock = false; SelectedCount = 0 })

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SelectPalette")>]
#endif
let gdiSelectPalette (hdc: int64) (hpal: int64) (_bForceBkgd: int64) : int64 =
    selectPalette hdc hpal

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RealizePalette")>]
#endif
let gdiRealizePalette (hdc: int64) : int64 =
    match lookupDC hdc with
    | Some _ -> 0L
    | None -> 0xFFFFFFFFL

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemPaletteEntries")>]
#endif
let gdiGetSystemPaletteEntries (hdc: int64) (iStart: int64) (cEntries: int64) (pPal: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some _ ->
        match lookupObj (stockHandle DEFAULT_PALETTE) with
        | Some (ObjPalette pal) ->
            let start = i32 iStart
            let req = i32 cEntries
            if pPal = 0L then int64 pal.Entries.Length
            elif start < 0 || start >= pal.Entries.Length then 0L
            else
                let avail = pal.Entries.Length - start
                let n = if req < avail then req else avail
                if n <= 0 || not (validRange pPal (int64 n * 4L)) then 0L
                else
                    let mutable i = 0
                    while i < n do
                        ptrWriteU32 (pPal + int64 i * 4L) pal.Entries.[start + i]
                        i <- i + 1
                    int64 n
        | _ -> 0L

/// Capability hygiene: gamma LUT manipulation on display hardware is denied (returns FALSE).
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDeviceGammaRamp")>]
#endif
let gdiSetDeviceGammaRamp (_hdc: int64) (_lpRamp: int64) : int64 = 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDeviceGammaRamp")>]
#endif
let gdiGetDeviceGammaRamp (_hdc: int64) (_lpRamp: int64) : int64 = 0L

// ---- Milestone 2 GDI32: Paths, Beziers, Arcs & Enhanced Metafile Playback ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_BeginPath")>]
#endif
let gdiBeginPath (hdc: int64) : int64 = boolRes (beginPath hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndPath")>]
#endif
let gdiEndPath (hdc: int64) : int64 = boolRes (endPath hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrokePath")>]
#endif
let gdiStrokePath (hdc: int64) : int64 = boolRes (strokePath hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FillPath")>]
#endif
let gdiFillPath (hdc: int64) : int64 = boolRes (fillPath hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_StrokeAndFillPath")>]
#endif
let gdiStrokeAndFillPath (hdc: int64) : int64 = boolRes (strokeAndFillPath hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PolyBezier")>]
#endif
let gdiPolyBezier (hdc: int64) (apt: int64) (cpt: int64) : int64 =
    match readPoints apt (i32 cpt) with
    | Some pts -> boolRes (polyBezier hdc pts)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Arc")>]
#endif
let gdiArc (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64)
           (x1: int64) (y1: int64) (x2: int64) (y2: int64) : int64 =
    boolRes (arc hdc (i32 l) (i32 t) (i32 r) (i32 b) (i32 x1) (i32 y1) (i32 x2) (i32 y2))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Pie")>]
#endif
let gdiPie (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64)
           (x1: int64) (y1: int64) (x2: int64) (y2: int64) : int64 =
    boolRes (pie hdc (i32 l) (i32 t) (i32 r) (i32 b) (i32 x1) (i32 y1) (i32 x2) (i32 y2))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_Chord")>]
#endif
let gdiChord (hdc: int64) (l: int64) (t: int64) (r: int64) (b: int64)
             (x1: int64) (y1: int64) (x2: int64) (y2: int64) : int64 =
    boolRes (chord hdc (i32 l) (i32 t) (i32 r) (i32 b) (i32 x1) (i32 y1) (i32 x2) (i32 y2))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PlayEnhMetaFile")>]
#endif
let gdiPlayEnhMetaFile (hdc: int64) (hemf: int64) (lprect: int64) : int64 =
    let rcOpt = if lprect <> 0L then readRect lprect else None
    boolRes (playEnhMetaFile hdc hemf rcOpt)
