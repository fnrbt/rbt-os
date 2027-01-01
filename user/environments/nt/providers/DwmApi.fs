/// Pure-F# Desktop Window Manager (`dwmapi.dll`) inside `rbt_nt.dll`.
///
/// Implements capability-safe DWM composition attributes and modern Win10/11
/// window styling:
/// - `DwmIsCompositionEnabled` -> TRUE (always composited)
/// - `DwmGetWindowAttribute` / `DwmSetWindowAttribute` supporting:
///     * `DWMWA_NCRENDERING_ENABLED` (1), `DWMWA_NCRENDERING_POLICY` (2),
///       `DWMWA_TRANSITIONS_FORCEDISABLED` (3), `DWMWA_ALLOW_NCPAINT` (4),
///       `DWMWA_EXTENDED_FRAME_BOUNDS` (9), `DWMWA_CLOAK` (13), `DWMWA_CLOAKED` (14),
///       `DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1` (19),
///       `DWMWA_USE_IMMERSIVE_DARK_MODE` (20),
///       `DWMWA_WINDOW_CORNER_PREFERENCE` (33),
///       `DWMWA_BORDER_COLOR` (34), `DWMWA_CAPTION_COLOR` (35), `DWMWA_TEXT_COLOR` (36),
///       `DWMWA_VISIBLE_FRAME_BORDER_THICKNESS` (37),
///       `DWMWA_SYSTEMBACKDROP_TYPE` (38)
/// - `DwmExtendFrameIntoClientArea`
/// - `DwmFlush`
/// - `DwmGetCompositionTimingInfo` (exact 292-byte packed `DWM_TIMING_INFO`)
/// - `DwmGetColorizationColor`, `DwmEnableComposition`, `DwmEnableBlurBehindWindow`, `DwmDefWindowProc`
/// - Capability-safe denial (`E_ACCESSDENIED`) on `DwmRegisterThumbnail` /
///   `DwmUnregisterThumbnail` / `DwmUpdateThumbnailProperties` / `DwmQueryThumbnailSourceSize`
///   to prevent cross-application window snooping!
module Rbt.Nt.DwmApi

open System
open System.Runtime.InteropServices
open Rbt.Nt.D2dNativeMem

// ---- DWM Window Attributes (Win7 through Win11 22H2+) -----------------------

let [<Literal>] DWMWA_NCRENDERING_ENABLED = 1
let [<Literal>] DWMWA_NCRENDERING_POLICY = 2
let [<Literal>] DWMWA_TRANSITIONS_FORCEDISABLED = 3
let [<Literal>] DWMWA_ALLOW_NCPAINT = 4
let [<Literal>] DWMWA_CAPTION_BUTTON_BOUNDS = 5
let [<Literal>] DWMWA_NONCLIENT_RTL_LAYOUT = 6
let [<Literal>] DWMWA_FORCE_ICONIC_REPRESENTATION = 7
let [<Literal>] DWMWA_FLIP3D_POLICY = 8
let [<Literal>] DWMWA_EXTENDED_FRAME_BOUNDS = 9
let [<Literal>] DWMWA_HAS_ICONIC_BITMAP = 10
let [<Literal>] DWMWA_DISALLOW_PEEK = 11
let [<Literal>] DWMWA_EXCLUDED_FROM_PEEK = 12
let [<Literal>] DWMWA_CLOAK = 13
let [<Literal>] DWMWA_CLOAKED = 14
let [<Literal>] DWMWA_FREEZE_REPRESENTATION = 15
let [<Literal>] DWMWA_PASSIVE_UPDATE_MODE = 16
let [<Literal>] DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19
let [<Literal>] DWMWA_USE_IMMERSIVE_DARK_MODE = 20
let [<Literal>] DWMWA_WINDOW_CORNER_PREFERENCE = 33
let [<Literal>] DWMWA_BORDER_COLOR = 34
let [<Literal>] DWMWA_CAPTION_COLOR = 35
let [<Literal>] DWMWA_TEXT_COLOR = 36
let [<Literal>] DWMWA_VISIBLE_FRAME_BORDER_THICKNESS = 37
let [<Literal>] DWMWA_SYSTEMBACKDROP_TYPE = 38

let [<Literal>] DWMWA_COLOR_DEFAULT = 0xFFFFFFFFu
let [<Literal>] DWMWA_COLOR_NONE = 0xFFFFFFFEu

// Exact size of packed Win64 DWM_TIMING_INFO (#include <pshpack1.h>):
// cbSize(4) + rateRefresh(8) + qpcRefreshPeriod(8) + rateCompose(8) + qpcVBlank(8) +
// cRefresh(8) + cDXRefresh(4) + qpcCompose(8) + cFrame(8) + cDXPresent(4) +
// cRefreshFrame(8) + cFrameSubmitted(8) + cDXPresentSubmitted(4) + cFrameConfirmed(8) +
// cDXPresentConfirmed(4) + cRefreshConfirmed(8) + cDXRefreshConfirmed(4) + cFramesLate(8) +
// cFramesOutstanding(4) + cFrameDisplayed(8) + qpcFrameDisplayed(8) +
// cRefreshFrameDisplayed(8) + cFrameComplete(8) + qpcFrameComplete(8) +
// cFramePending(8) + qpcFramePending(8) + cFramesDisplayed(8) + cFramesComplete(8) +
// cFramesPending(8) + cFramesAvailable(8) + cFramesDropped(8) + cFramesMissed(8) +
// cRefreshNextDisplayed(8) + cRefreshNextPresented(8) + cRefreshesDisplayed(8) +
// cRefreshesPresented(8) + cRefreshStarted(8) + cPixelsReceived(8) + cPixelsDrawn(8) +
// cBuffersEmpty(8) = 292 bytes!
let [<Literal>] DwmTimingInfoSize = 292

// ---- Per-HWND DWM State Table -----------------------------------------------

type DwmMargins =
    { Left: int
      Right: int
      Top: int
      Bottom: int }

type DwmRect =
    { Left: int
      Top: int
      Right: int
      Bottom: int }

type DwmWindowState =
    { Hwnd: int64
      mutable NcRenderingPolicy: int
      mutable TransitionsForceDisabled: int
      mutable AllowNcPaint: int
      mutable NonClientRtl: int
      mutable ForceIconicRep: int
      mutable Flip3dPolicy: int
      mutable HasIconicBitmap: int
      mutable DisallowPeek: int
      mutable ExcludedFromPeek: int
      mutable Cloak: int
      mutable ImmersiveDarkMode: int
      mutable CornerPreference: int
      mutable BorderColor: uint32
      mutable CaptionColor: uint32
      mutable TextColor: uint32
      mutable VisibleFrameBorderThickness: uint32
      mutable SystemBackdropType: int
      mutable FrameMargins: DwmMargins
      mutable ExtendedBounds: DwmRect
      mutable BlurBehindEnabled: bool }

let private windowStates = ResizeArray<DwmWindowState>()
let mutable private flushCount = 0L
let mutable private thumbnailDenyCount = 0L
let mutable private qpcScratch = 0L

let private getOrCreateWindow (hwnd: int64) : DwmWindowState =
    let mutable found = -1
    let mutable i = 0
    while i < windowStates.Count && found < 0 do
        if windowStates.[i].Hwnd = hwnd then found <- i
        i <- i + 1
    if found >= 0 then
        windowStates.[found]
    else
        let st =
            { Hwnd = hwnd
              NcRenderingPolicy = 0 // DWMNCRP_USEWINDOWSTYLE
              TransitionsForceDisabled = 0
              AllowNcPaint = 1
              NonClientRtl = 0
              ForceIconicRep = 0
              Flip3dPolicy = 0
              HasIconicBitmap = 0
              DisallowPeek = 0
              ExcludedFromPeek = 0
              Cloak = 0
              ImmersiveDarkMode = 0
              CornerPreference = 0 // DWMWCP_DEFAULT
              BorderColor = DWMWA_COLOR_DEFAULT
              CaptionColor = DWMWA_COLOR_DEFAULT
              TextColor = DWMWA_COLOR_DEFAULT
              VisibleFrameBorderThickness = 1u
              SystemBackdropType = 0 // DWMSBT_AUTO
              FrameMargins = { Left = 0; Right = 0; Top = 0; Bottom = 0 }
              ExtendedBounds = { Left = 0; Top = 0; Right = 800; Bottom = 600 }
              BlurBehindEnabled = false }
        windowStates.Add(st)
        st

let tryGetWindowState (hwnd: int64) : DwmWindowState option =
    let mutable found : DwmWindowState option = None
    let mutable i = 0
    while i < windowStates.Count && found.IsNone do
        if windowStates.[i].Hwnd = hwnd then found <- Some windowStates.[i]
        i <- i + 1
    found

let getFlushCount () : int64 = flushCount
let getThumbnailDenyCount () : int64 = thumbnailDenyCount

let resetDwmState () : unit =
    windowStates.Clear()
    flushCount <- 0L
    thumbnailDenyCount <- 0L

// ---- Core DWM Logic ---------------------------------------------------------

let dwmIsCompositionEnabledImpl (pfEnabled: int64) : int =
    if pfEnabled = 0L then E_INVALIDARG
    else
        write32 pfEnabled 1 // Composition is always enabled on RBT-OS compositor
        S_OK

let dwmSetWindowAttributeImpl (hwnd: int64) (dwAttribute: int) (pvAttribute: int64) (cbAttribute: int) : int =
    if hwnd = 0L then E_HANDLE
    elif pvAttribute = 0L then E_INVALIDARG
    else
        let st = getOrCreateWindow hwnd
        match dwAttribute with
        | DWMWA_NCRENDERING_ENABLED | DWMWA_CAPTION_BUTTON_BOUNDS | DWMWA_EXTENDED_FRAME_BOUNDS | DWMWA_CLOAKED ->
            E_INVALIDARG // read-only attributes
        | DWMWA_NCRENDERING_POLICY ->
            if cbAttribute < 4 then E_INVALIDARG
            else
                let v = read32 pvAttribute
                if v < 0 || v > 2 then E_INVALIDARG
                else st.NcRenderingPolicy <- v; S_OK
        | DWMWA_TRANSITIONS_FORCEDISABLED ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.TransitionsForceDisabled <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_ALLOW_NCPAINT ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.AllowNcPaint <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_NONCLIENT_RTL_LAYOUT ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.NonClientRtl <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_FORCE_ICONIC_REPRESENTATION ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.ForceIconicRep <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_FLIP3D_POLICY ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.Flip3dPolicy <- read32 pvAttribute; S_OK
        | DWMWA_HAS_ICONIC_BITMAP ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.HasIconicBitmap <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_DISALLOW_PEEK ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.DisallowPeek <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_EXCLUDED_FROM_PEEK ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.ExcludedFromPeek <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_CLOAK ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.Cloak <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 | DWMWA_USE_IMMERSIVE_DARK_MODE ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.ImmersiveDarkMode <- (if read32 pvAttribute <> 0 then 1 else 0); S_OK
        | DWMWA_WINDOW_CORNER_PREFERENCE ->
            if cbAttribute < 4 then E_INVALIDARG
            else
                let v = read32 pvAttribute
                if v < 0 || v > 3 then E_INVALIDARG
                else st.CornerPreference <- v; S_OK
        | DWMWA_BORDER_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.BorderColor <- readU32 pvAttribute; S_OK
        | DWMWA_CAPTION_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.CaptionColor <- readU32 pvAttribute; S_OK
        | DWMWA_TEXT_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else st.TextColor <- readU32 pvAttribute; S_OK
        | DWMWA_SYSTEMBACKDROP_TYPE ->
            if cbAttribute < 4 then E_INVALIDARG
            else
                let v = read32 pvAttribute
                if v < 0 || v > 4 then E_INVALIDARG
                else st.SystemBackdropType <- v; S_OK
        | _ -> E_INVALIDARG

let dwmGetWindowAttributeImpl (hwnd: int64) (dwAttribute: int) (pvAttribute: int64) (cbAttribute: int) : int =
    if hwnd = 0L then E_HANDLE
    elif pvAttribute = 0L then E_INVALIDARG
    else
        let st = getOrCreateWindow hwnd
        match dwAttribute with
        | DWMWA_NCRENDERING_ENABLED ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (if st.NcRenderingPolicy = 1 then 0 else 1); S_OK
        | DWMWA_NCRENDERING_POLICY ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.NcRenderingPolicy; S_OK
        | DWMWA_TRANSITIONS_FORCEDISABLED ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.TransitionsForceDisabled; S_OK
        | DWMWA_ALLOW_NCPAINT ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.AllowNcPaint; S_OK
        | DWMWA_NONCLIENT_RTL_LAYOUT ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.NonClientRtl; S_OK
        | DWMWA_FORCE_ICONIC_REPRESENTATION ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.ForceIconicRep; S_OK
        | DWMWA_FLIP3D_POLICY ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.Flip3dPolicy; S_OK
        | DWMWA_EXTENDED_FRAME_BOUNDS ->
            if cbAttribute < 16 then E_INVALIDARG
            else
                write32 pvAttribute st.ExtendedBounds.Left
                write32 (pvAttribute + 4L) st.ExtendedBounds.Top
                write32 (pvAttribute + 8L) st.ExtendedBounds.Right
                write32 (pvAttribute + 12L) st.ExtendedBounds.Bottom
                S_OK
        | DWMWA_HAS_ICONIC_BITMAP ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.HasIconicBitmap; S_OK
        | DWMWA_DISALLOW_PEEK ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.DisallowPeek; S_OK
        | DWMWA_EXCLUDED_FROM_PEEK ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.ExcludedFromPeek; S_OK
        | DWMWA_CLOAK ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.Cloak; S_OK
        | DWMWA_CLOAKED ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (if st.Cloak <> 0 then 1 else 0); S_OK
        | DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 | DWMWA_USE_IMMERSIVE_DARK_MODE ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.ImmersiveDarkMode; S_OK
        | DWMWA_WINDOW_CORNER_PREFERENCE ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.CornerPreference; S_OK
        | DWMWA_BORDER_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (int st.BorderColor); S_OK
        | DWMWA_CAPTION_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (int st.CaptionColor); S_OK
        | DWMWA_TEXT_COLOR ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (int st.TextColor); S_OK
        | DWMWA_VISIBLE_FRAME_BORDER_THICKNESS ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute (int st.VisibleFrameBorderThickness); S_OK
        | DWMWA_SYSTEMBACKDROP_TYPE ->
            if cbAttribute < 4 then E_INVALIDARG
            else write32 pvAttribute st.SystemBackdropType; S_OK
        | _ -> E_INVALIDARG

let dwmExtendFrameIntoClientAreaImpl (hwnd: int64) (pMarInset: int64) : int =
    if hwnd = 0L then E_HANDLE
    elif pMarInset = 0L then E_INVALIDARG
    else
        let st = getOrCreateWindow hwnd
        st.FrameMargins <-
            { Left = read32 pMarInset
              Right = read32 (pMarInset + 4L)
              Top = read32 (pMarInset + 8L)
              Bottom = read32 (pMarInset + 12L) }
        S_OK

let dwmFlushImpl () : int =
    flushCount <- flushCount + 1L
    S_OK

let dwmGetCompositionTimingInfoImpl (_hwnd: int64) (pTimingInfo: int64) : int =
    if pTimingInfo = 0L then E_INVALIDARG
    else
        let cb = read32 pTimingInfo
        if cb <> DwmTimingInfoSize then E_INVALIDARG
        else
            zeroMem pTimingInfo (int64 DwmTimingInfoSize)
            if qpcScratch = 0L then qpcScratch <- allocNativePages 4096L
            let qpcNow, qpcFreq =
                if qpcScratch <> 0L then
                    let _ = winQueryPerformanceCounter qpcScratch
                    let _ = winQueryPerformanceFrequency (qpcScratch + 8L)
                    let c = read64 qpcScratch
                    let f = read64 (qpcScratch + 8L)
                    (c, if f > 0L then f else 10000000L)
                else (1000000L, 10000000L)
            let period = qpcFreq / 60L
            let frameNum = flushCount + 1L
            // Packed DWM_TIMING_INFO offsets (1-byte packed):
            write32 (pTimingInfo + 0L) DwmTimingInfoSize   // cbSize
            write32 (pTimingInfo + 4L) 60                  // rateRefresh.uiNumerator
            write32 (pTimingInfo + 8L) 1                   // rateRefresh.uiDenominator
            write64 (pTimingInfo + 12L) period             // qpcRefreshPeriod
            write32 (pTimingInfo + 20L) 60                 // rateCompose.uiNumerator
            write32 (pTimingInfo + 24L) 1                  // rateCompose.uiDenominator
            write64 (pTimingInfo + 28L) qpcNow             // qpcVBlank
            write64 (pTimingInfo + 36L) frameNum           // cRefresh
            write32 (pTimingInfo + 44L) (int frameNum)     // cDXRefresh
            write64 (pTimingInfo + 48L) qpcNow             // qpcCompose
            write64 (pTimingInfo + 56L) frameNum           // cFrame
            write32 (pTimingInfo + 64L) (int frameNum)     // cDXPresent
            write64 (pTimingInfo + 68L) frameNum           // cRefreshFrame
            write64 (pTimingInfo + 76L) frameNum           // cFrameSubmitted
            write32 (pTimingInfo + 84L) (int frameNum)     // cDXPresentSubmitted
            write64 (pTimingInfo + 88L) frameNum           // cFrameConfirmed
            write32 (pTimingInfo + 96L) (int frameNum)     // cDXPresentConfirmed
            write64 (pTimingInfo + 100L) frameNum          // cRefreshConfirmed
            write32 (pTimingInfo + 108L) (int frameNum)    // cDXRefreshConfirmed
            write64 (pTimingInfo + 124L) frameNum          // cFrameDisplayed
            write64 (pTimingInfo + 132L) qpcNow            // qpcFrameDisplayed
            write64 (pTimingInfo + 140L) frameNum          // cRefreshFrameDisplayed
            write64 (pTimingInfo + 148L) frameNum          // cFrameComplete
            write64 (pTimingInfo + 156L) qpcNow            // qpcFrameComplete
            write64 (pTimingInfo + 180L) frameNum          // cFramesDisplayed
            write64 (pTimingInfo + 188L) frameNum          // cFramesComplete
            S_OK

/// Capability-safe denial: NEVER allow one application to snoop another window's
/// framebuffer via DWM thumbnails. Always zeroes `*phThumbnailId` and returns `E_ACCESSDENIED`.
let dwmRegisterThumbnailImpl (_hwndDest: int64) (_hwndSrc: int64) (phThumbnailId: int64) : int =
    if phThumbnailId <> 0L then write64 phThumbnailId 0L
    thumbnailDenyCount <- thumbnailDenyCount + 1L
    E_ACCESSDENIED

let dwmGetColorizationColorImpl (pcrColorization: int64) (pfOpaqueBlend: int64) : int =
    if pcrColorization = 0L || pfOpaqueBlend = 0L then E_INVALIDARG
    else
        write32 pcrColorization 0xCC2563EB // RBT accent blue (ARGB)
        write32 pfOpaqueBlend 0
        S_OK

// ---- Win64 DLL Exports (for dwmapi.dll facade -> rbt_nt.dll) ----------------

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmIsCompositionEnabled")>]
#endif
let DwmIsCompositionEnabled (pfEnabled: int64) : int =
    dwmIsCompositionEnabledImpl pfEnabled

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmEnableComposition")>]
#endif
let DwmEnableComposition (_uCompositionAction: uint32) : int =
    S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmGetWindowAttribute")>]
#endif
let DwmGetWindowAttribute (hwnd: int64) (dwAttribute: uint32) (pvAttribute: int64) (cbAttribute: uint32) : int =
    dwmGetWindowAttributeImpl hwnd (int dwAttribute) pvAttribute (int cbAttribute)

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmSetWindowAttribute")>]
#endif
let DwmSetWindowAttribute (hwnd: int64) (dwAttribute: uint32) (pvAttribute: int64) (cbAttribute: uint32) : int =
    dwmSetWindowAttributeImpl hwnd (int dwAttribute) pvAttribute (int cbAttribute)

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmExtendFrameIntoClientArea")>]
#endif
let DwmExtendFrameIntoClientArea (hwnd: int64) (pMarInset: int64) : int =
    dwmExtendFrameIntoClientAreaImpl hwnd pMarInset

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmFlush")>]
#endif
let DwmFlush () : int =
    dwmFlushImpl ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmGetCompositionTimingInfo")>]
#endif
let DwmGetCompositionTimingInfo (hwnd: int64) (pTimingInfo: int64) : int =
    dwmGetCompositionTimingInfoImpl hwnd pTimingInfo

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmRegisterThumbnail")>]
#endif
let DwmRegisterThumbnail (hwndDest: int64) (hwndSrc: int64) (phThumbnailId: int64) : int =
    dwmRegisterThumbnailImpl hwndDest hwndSrc phThumbnailId

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmUnregisterThumbnail")>]
#endif
let DwmUnregisterThumbnail (_hThumbnailId: int64) : int =
    E_ACCESSDENIED

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmUpdateThumbnailProperties")>]
#endif
let DwmUpdateThumbnailProperties (_hThumbnailId: int64) (_ptnProperties: int64) : int =
    E_ACCESSDENIED

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmQueryThumbnailSourceSize")>]
#endif
let DwmQueryThumbnailSourceSize (_hThumbnailId: int64) (pSize: int64) : int =
    if pSize <> 0L then
        write32 pSize 0
        write32 (pSize + 4L) 0
    E_ACCESSDENIED

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmGetColorizationColor")>]
#endif
let DwmGetColorizationColor (pcrColorization: int64) (pfOpaqueBlend: int64) : int =
    dwmGetColorizationColorImpl pcrColorization pfOpaqueBlend

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmEnableBlurBehindWindow")>]
#endif
let DwmEnableBlurBehindWindow (hwnd: int64) (pBlurBehind: int64) : int =
    if hwnd = 0L then E_HANDLE
    elif pBlurBehind = 0L then E_INVALIDARG
    else
        let st = getOrCreateWindow hwnd
        let flags = read32 pBlurBehind
        if (flags &&& 1) <> 0 then
            st.BlurBehindEnabled <- read32 (pBlurBehind + 4L) <> 0
        S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DwmDefWindowProc")>]
#endif
let DwmDefWindowProc (_hwnd: int64) (_msg: uint32) (_wParam: int64) (_lParam: int64) (plResult: int64) : int =
    if plResult <> 0L then write64 plResult 0L
    0 // FALSE: let caller's DefWindowProc handle it

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDwmGetFlushCount")>]
#endif
let RbtDwmGetFlushCount () : int64 = flushCount

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDwmGetThumbnailDenyCount")>]
#endif
let RbtDwmGetThumbnailDenyCount () : int64 = thumbnailDenyCount
