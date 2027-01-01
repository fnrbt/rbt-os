module SettingsSumi

// Sumi Design System & Wisp Widgets for RBT-OS Settings.
//
// 100% Sumi aesthetic matching Composit.Shell.Theme.sumiTheme and OsPanel.fs:
//   - Deep matte ink/charcoal surfaces (Dark) or warm washi paper (Light)
//   - Crisp square 0.0 corner radii throughout (ZERO Wisp.Tk86 bevels!)
//   - Vermilion (#E04A38) active seal accents & indicator bars
//   - Sharp 1px hairline structural rules
//   - Clean Inter / system sans typography with explicit SumiFonts injection
//     (zero global mutable state).

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout

// ── Pure rbtc-safe string formatters ─────────────────────────────────────

let intStr (n: int) : string =
    if n = 0 then "0"
    else
        let neg = n < 0
        let mutable v = if neg then -int64 n else int64 n
        let mutable out = ""
        while v > 0L do
            out <- string (char (48 + int (v % 10L))) + out
            v <- v / 10L
        if neg then "-" + out else out

let int64Str (n: int64) : string =
    if n = 0L then "0"
    else
        let neg = n < 0L
        let mutable v = if neg then -n else n
        let mutable out = ""
        while v > 0L do
            out <- string (char (48 + int (v % 10L))) + out
            v <- v / 10L
        if neg then "-" + out else out

let pad2 (n: int) : string =
    let v = if n < 0 then 0 elif n > 99 then 99 else n
    string (char (48 + v / 10)) + string (char (48 + v % 10))

let hexDigit (v: int) : char =
    let d = v &&& 0xF
    if d < 10 then char (48 + d) else char (65 + d - 10)

let hex16 (v: uint16) : string =
    let n = int v
    string (hexDigit (n >>> 12))
    + string (hexDigit (n >>> 8))
    + string (hexDigit (n >>> 4))
    + string (hexDigit n)

let bytesStr (b: int64) : string =
    if b < 1024L then int64Str b + " B"
    elif b < 1024L * 1024L then int64Str (b / 1024L) + " KiB"
    elif b < 1024L * 1024L * 1024L then
        let mb10 = (b * 10L) / (1024L * 1024L)
        int64Str (mb10 / 10L) + "." + int64Str (mb10 % 10L) + " MiB"
    else
        let gb10 = (b * 10L) / (1024L * 1024L * 1024L)
        int64Str (gb10 / 10L) + "." + int64Str (gb10 % 10L) + " GiB"

let pctStr (permille: int) : string =
    let p = if permille < 0 then 0 elif permille > 1000 then 1000 else permille
    intStr ((p + 5) / 10) + "%"

// ── Explicit Font Injection (zero globals) ───────────────────────────────

type SumiFonts =
    { Regular: Text.FontData
      Bold: Text.FontData }

let defaultFonts () : SumiFonts =
    { Regular = Wisp.Layout.Font.regular ()
      Bold = Wisp.Layout.Font.bold () }

// ── Sumi Token Palettes (Dark Ink / Light Washi / High Contrast) ─────────

type SumiPalette =
    { Name: string
      IsLight: bool
      Bg: Color
      RailBg: Color
      Surface: Color
      SurfaceElevated: Color
      SurfaceHover: Color
      Hairline: Color
      HairlineStrong: Color
      Accent: Color
      AccentHover: Color
      AccentWash: Color
      OnAccent: Color
      Text: Color
      TextMuted: Color
      TextSubtle: Color
      Success: Color
      SuccessWash: Color
      Warning: Color
      WarningWash: Color
      Danger: Color
      DangerWash: Color }

let darkPalette : SumiPalette =
    { Name = "Sumi Ink"
      IsLight = false
      Bg = Color.rgb 0x16uy 0x17uy 0x19uy
      RailBg = Color.rgb 0x1Cuy 0x1Duy 0x20uy
      Surface = Color.rgb 0x23uy 0x24uy 0x26uy
      SurfaceElevated = Color.rgb 0x2Duy 0x2Euy 0x31uy
      SurfaceHover = Color.rgb 0x36uy 0x37uy 0x3Cuy
      Hairline = Color.rgb 0x33uy 0x35uy 0x3Auy
      HairlineStrong = Color.rgb 0x48uy 0x4Auy 0x52uy
      Accent = Color.rgb 0xE0uy 0x4Auy 0x38uy         // Vermilion seal #E04A38
      AccentHover = Color.rgb 0xF2uy 0x60uy 0x42uy
      AccentWash = Color.rgba 0xE0uy 0x4Auy 0x38uy 34uy
      OnAccent = Color.rgb 0xFAuy 0xF6uy 0xEEuy
      Text = Color.rgb 0xF3uy 0xE9uy 0xD5uy           // Warm ivory ink
      TextMuted = Color.rgb 0xA8uy 0xA1uy 0x95uy
      TextSubtle = Color.rgb 0x78uy 0x73uy 0x6Auy
      Success = Color.rgb 0x8Fuy 0xB3uy 0x7Cuy        // Matcha green
      SuccessWash = Color.rgba 0x8Fuy 0xB3uy 0x7Cuy 32uy
      Warning = Color.rgb 0xE0uy 0xB0uy 0x50uy        // Ochre gold
      WarningWash = Color.rgba 0xE0uy 0xB0uy 0x50uy 32uy
      Danger = Color.rgb 0xE0uy 0x4Auy 0x38uy
      DangerWash = Color.rgba 0xE0uy 0x4Auy 0x38uy 38uy }

let lightPalette : SumiPalette =
    { Name = "Sumi Washi"
      IsLight = true
      Bg = Color.rgb 0xF3uy 0xEEuy 0xE4uy             // Warm washi paper
      RailBg = Color.rgb 0xE9uy 0xE2uy 0xD5uy
      Surface = Color.rgb 0xFBuy 0xF8uy 0xF2uy
      SurfaceElevated = Color.rgb 0xE4uy 0xDCuy 0xCEuy
      SurfaceHover = Color.rgb 0xDAuy 0xD1uy 0xC2uy
      Hairline = Color.rgb 0xCEuy 0xC5uy 0xB6uy
      HairlineStrong = Color.rgb 0xB3uy 0xA9uy 0x99uy
      Accent = Color.rgb 0xD4uy 0x40uy 0x2Euy         // Deep seal vermilion
      AccentHover = Color.rgb 0xE0uy 0x4Auy 0x38uy
      AccentWash = Color.rgba 0xD4uy 0x40uy 0x2Euy 28uy
      OnAccent = Color.rgb 0xFBuy 0xF8uy 0xF2uy
      Text = Color.rgb 0x1Auy 0x1Buy 0x1Duy           // Carbon sumi ink
      TextMuted = Color.rgb 0x5Buy 0x56uy 0x4Euy
      TextSubtle = Color.rgb 0x82uy 0x7Cuy 0x71uy
      Success = Color.rgb 0x45uy 0x70uy 0x3Euy
      SuccessWash = Color.rgba 0x45uy 0x70uy 0x3Euy 28uy
      Warning = Color.rgb 0xA6uy 0x73uy 0x14uy
      WarningWash = Color.rgba 0xA6uy 0x73uy 0x14uy 28uy
      Danger = Color.rgb 0xC8uy 0x35uy 0x24uy
      DangerWash = Color.rgba 0xC8uy 0x35uy 0x24uy 28uy }

let highContrastPalette : SumiPalette =
    { darkPalette with
        Name = "Sumi Contrast"
        Bg = Color.rgb 0x0Auy 0x0Buy 0x0Cuy
        RailBg = Color.rgb 0x10uy 0x11uy 0x13uy
        Surface = Color.rgb 0x16uy 0x17uy 0x1Auy
        SurfaceElevated = Color.rgb 0x22uy 0x24uy 0x28uy
        Hairline = Color.rgb 0x62uy 0x65uy 0x6Euy
        HairlineStrong = Color.rgb 0x90uy 0x94uy 0x9Euy
        Accent = Color.rgb 0xFFuy 0x5Buy 0x45uy
        Text = Color.rgb 0xFFuy 0xFFuy 0xFFuy
        TextMuted = Color.rgb 0xD2uy 0xCFuy 0xC7uy }

let paletteForMode (mode: Theme.ThemeMode) : SumiPalette =
    match mode with
    | Theme.ThemeMode.Light -> lightPalette
    | Theme.ThemeMode.Dark -> darkPalette
    | Theme.ThemeMode.HighContrast -> highContrastPalette

// ── Typography helpers ───────────────────────────────────────────────────

let fitText (font: Text.FontData) (size: float) (maxW: float) (text: string) : string =
    if text.Length = 0 || maxW <= 4.0 then ""
    elif Text.measureWidth font size text <= maxW then text
    else
        let ellipsis = "..."
        let mutable lo = 0
        let mutable hi = text.Length - 1
        while lo < hi do
            let mid = (lo + hi + 1) / 2
            if Text.measureWidth font size (text.Substring(0, mid) + ellipsis) <= maxW then lo <- mid
            else hi <- mid - 1
        if lo <= 0 then "" else text.Substring(0, lo) + ellipsis

let textLineH (font: Text.FontData) (size: float) : float =
    ceil (Text.ascender font size - Text.descender font size) + 2.0

let sumiTextf (fonts: SumiFonts) (size: float) (bold: bool) (color: unit -> Color) (get: unit -> string) : Element =
    let str = ref ""
    let e = Element()
    let font = if bold then fonts.Bold else fonts.Regular
    let lh = textLineH font size
    e.LayoutFn <- fun el c ->
        let w = Text.measureWidth font size str.Value
        el.Size <- BoxConstraints.constrain c { W = min c.MaxW w; H = lh }
    e.PaintFn <- fun el x y ->
        let shown = fitText font size (el.Size.W + 1.0) str.Value
        if shown.Length = 0 then []
        else [ DrawGlyphs(vec2 x (y + Text.ascender font size + 1.0), Text.layout font size shown, Solid (color ())) ]
    effect (fun () ->
        let s = get ()
        if s <> str.Value then
            str.Value <- s
            markNeedsLayout e)
    |> ignore
    e

let sumiText (fonts: SumiFonts) (size: float) (bold: bool) (color: Color) (s: string) : Element =
    sumiTextf fonts size bold (fun () -> color) (fun () -> s)

// ── Sharp 1px hairline border + square surface primitives ────────────────

let squareBorderCmds (x: float) (y: float) (w: float) (h: float) (borderColor: Color) : Cmd list =
    [ FillRect(rect x y w 1.0, borderColor)
      FillRect(rect x (y + h - 1.0) w 1.0, borderColor)
      FillRect(rect x y 1.0 h, borderColor)
      FillRect(rect (x + w - 1.0) y 1.0 h, borderColor) ]

/// Sharp 0.0-radius card with 1px hairline border and internal padding.
let sumiCard (p: SumiPalette) (padX: float) (padY: float) (child: Element) : Element =
    let inner = padXY padX padY child
    let e = Element()
    inner.Parent <- Some e
    e.Children.Add inner
    e.LayoutFn <- fun el c ->
        inner.Layout { MinW = max 0.0 (c.MinW - 2.0); MaxW = max 0.0 (c.MaxW - 2.0); MinH = 0.0; MaxH = max 0.0 (c.MaxH - 2.0) }
        inner.X <- 1.0
        inner.Y <- 1.0
        let w = if c.MinW > 0.0 then max c.MinW (inner.Size.W + 2.0) else inner.Size.W + 2.0
        el.Size <- BoxConstraints.constrain c { W = w; H = inner.Size.H + 2.0 }
    e.PaintFn <- fun el x y ->
        FillRect(rect x y el.Size.W el.Size.H, p.Surface)
        :: squareBorderCmds x y el.Size.W el.Size.H p.Hairline
        @ inner.Paint(x, y)
    e

/// Sharp 1px section header with subtle uppercase label.
let sumiSectionHeader (fonts: SumiFonts) (p: SumiPalette) (title: string) : Element =
    columnA MStart CStretch 6.0
        [ sumiText fonts 10.5 true p.TextMuted title
          hrule 1.0 p.Hairline ]

// ── Geometric 14x14 Sumi Category Icons (pure FillRect/Line, 0.0 radii) ──

type IconKind =
    | IconVpn
    | IconBluetooth
    | IconDisplay
    | IconSound
    | IconPower
    | IconAppearance
    | IconInput
    | IconClipboard
    | IconNotify
    | IconPrivacy
    | IconCompartments
    | IconStorage
    | IconHardware
    | IconUpdates
    | IconClock

let sumiIcon (kind: IconKind) (color: Color) : Element =
    canvas 14.0 14.0 (fun x y _ _ ->
        match kind with
        | IconVpn ->
            // Crisp hexagonal/square shield outline + center seal dot
            squareBorderCmds (x + 2.0) (y + 1.0) 10.0 11.0 color
            @ [ FillRect(rect (x + 5.0) (y + 4.0) 4.0 5.0, color) ]
        | IconBluetooth ->
            [ Line(vec2 (x + 7.0) (y + 1.0), vec2 (x + 7.0) (y + 13.0), color, 1.3<px>)
              Line(vec2 (x + 7.0) (y + 1.0), vec2 (x + 11.0) (y + 4.5), color, 1.3<px>)
              Line(vec2 (x + 11.0) (y + 4.5), vec2 (x + 3.5) (y + 9.5), color, 1.3<px>)
              Line(vec2 (x + 7.0) (y + 13.0), vec2 (x + 11.0) (y + 9.5), color, 1.3<px>)
              Line(vec2 (x + 11.0) (y + 9.5), vec2 (x + 3.5) (y + 4.5), color, 1.3<px>) ]
        | IconDisplay ->
            squareBorderCmds (x + 1.0) (y + 2.0) 12.0 8.0 color
            @ [ FillRect(rect (x + 6.0) (y + 10.0) 2.0 2.0, color)
                FillRect(rect (x + 4.0) (y + 12.0) 6.0 1.0, color) ]
        | IconSound ->
            [ FillRect(rect (x + 2.0) (y + 5.0) 3.0 4.0, color)
              FillTri(vec2 (x + 5.0) (y + 5.0), vec2 (x + 8.0) (y + 2.0), vec2 (x + 8.0) (y + 12.0), color)
              FillTri(vec2 (x + 5.0) (y + 5.0), vec2 (x + 5.0) (y + 9.0), vec2 (x + 8.0) (y + 12.0), color)
              FillRect(rect (x + 10.0) (y + 4.0) 1.0 6.0, color)
              FillRect(rect (x + 12.0) (y + 2.5) 1.0 9.0, color) ]
        | IconPower ->
            squareBorderCmds (x + 1.0) (y + 3.0) 10.0 8.0 color
            @ [ FillRect(rect (x + 3.0) (y + 5.0) 5.0 4.0, color)
                FillRect(rect (x + 11.0) (y + 5.0) 2.0 4.0, color) ]
        | IconAppearance ->
            squareBorderCmds (x + 2.0) (y + 2.0) 10.0 10.0 color
            @ [ FillRect(rect (x + 2.0) (y + 2.0) 5.0 10.0, color) ]
        | IconInput ->
            squareBorderCmds (x + 1.0) (y + 3.0) 12.0 8.0 color
            @ [ FillRect(rect (x + 3.0) (y + 5.0) 2.0 1.5, color)
                FillRect(rect (x + 6.0) (y + 5.0) 2.0 1.5, color)
                FillRect(rect (x + 9.0) (y + 5.0) 2.0 1.5, color)
                FillRect(rect (x + 4.0) (y + 8.0) 6.0 1.5, color) ]
        | IconClipboard ->
            squareBorderCmds (x + 2.0) (y + 2.0) 10.0 11.0 color
            @ [ FillRect(rect (x + 5.0) (y + 1.0) 4.0 2.0, color)
                FillRect(rect (x + 4.0) (y + 6.0) 6.0 1.0, color)
                FillRect(rect (x + 4.0) (y + 9.0) 4.0 1.0, color) ]
        | IconNotify ->
            squareBorderCmds (x + 3.0) (y + 2.0) 8.0 8.0 color
            @ [ FillRect(rect (x + 2.0) (y + 10.0) 10.0 1.0, color)
                FillRect(rect (x + 6.0) (y + 11.0) 2.0 2.0, color) ]
        | IconPrivacy ->
            squareBorderCmds (x + 2.0) (y + 6.0) 10.0 7.0 color
            @ squareBorderCmds (x + 4.0) (y + 2.0) 6.0 5.0 color
            @ [ FillRect(rect (x + 6.0) (y + 8.0) 2.0 3.0, color) ]
        | IconCompartments ->
            squareBorderCmds (x + 1.0) (y + 1.0) 5.0 5.0 color
            @ squareBorderCmds (x + 8.0) (y + 1.0) 5.0 5.0 color
            @ squareBorderCmds (x + 1.0) (y + 8.0) 5.0 5.0 color
            @ [ FillRect(rect (x + 8.0) (y + 8.0) 5.0 5.0, color) ]
        | IconStorage ->
            squareBorderCmds (x + 2.0) (y + 2.0) 10.0 10.0 color
            @ [ FillRect(rect (x + 2.0) (y + 8.0) 10.0 1.0, color)
                FillRect(rect (x + 9.0) (y + 10.0) 2.0 1.0, color) ]
        | IconHardware ->
            squareBorderCmds (x + 3.0) (y + 3.0) 8.0 8.0 color
            @ [ FillRect(rect (x + 5.0) (y + 5.0) 4.0 4.0, color)
                FillRect(rect (x + 5.0) (y + 1.0) 1.0 2.0, color)
                FillRect(rect (x + 8.0) (y + 1.0) 1.0 2.0, color)
                FillRect(rect (x + 5.0) (y + 11.0) 1.0 2.0, color)
                FillRect(rect (x + 8.0) (y + 11.0) 1.0 2.0, color)
                FillRect(rect (x + 1.0) (y + 5.0) 2.0 1.0, color)
                FillRect(rect (x + 1.0) (y + 8.0) 2.0 1.0, color)
                FillRect(rect (x + 11.0) (y + 5.0) 2.0 1.0, color)
                FillRect(rect (x + 11.0) (y + 8.0) 2.0 1.0, color) ]
        | IconUpdates ->
            squareBorderCmds (x + 2.0) (y + 2.0) 10.0 10.0 color
            @ [ FillRect(rect (x + 6.0) (y + 4.0) 2.0 6.0, color)
                FillRect(rect (x + 4.0) (y + 6.0) 6.0 2.0, color) ]
        | IconClock ->
            squareBorderCmds (x + 2.0) (y + 2.0) 10.0 10.0 color
            @ [ FillRect(rect (x + 6.0) (y + 4.0) 1.5 4.0, color)
                FillRect(rect (x + 6.0) (y + 7.0) 4.0 1.5, color) ])

// ── Sumi Interactive Controls ────────────────────────────────────────────

/// Crisp square Sumi toggle switch (38x18, 0.0 radius).
let sumiToggle (p: SumiPalette) (get: unit -> bool) (onToggle: unit -> unit) : Element =
    clickable onToggle
        (canvas 38.0 18.0 (fun x y w h ->
            let on = get ()
            let trackBg = if on then p.Accent else p.SurfaceElevated
            let borderCol = if on then p.Accent else p.HairlineStrong
            let thumbX = if on then x + w - 15.0 else x + 3.0
            let thumbCol = if on then p.OnAccent else p.TextMuted
            [ FillRect(rect x y w h, trackBg) ]
            @ squareBorderCmds x y w h borderCol
            @ [ FillRect(rect thumbX (y + 3.0) 12.0 12.0, thumbCol) ]))

/// Precision horizontal Sumi slider (0..1000 permille), square thumb, live drag.
let sumiSlider (p: SumiPalette) (width: float) (getPermille: unit -> int) (onChange: int -> unit) : Element =
    let thumbW = 10.0
    let dragging = ref false
    let updateFromX lx =
        let t = max 0.0 (min 1.0 ((lx - thumbW / 2.0) / max 1.0 (width - thumbW)))
        let next = int (t * 1000.0 + 0.5)
        onChange next
    pointerRegion
        (fun kind lx _ ->
            match kind with
            | Down -> dragging.Value <- true; updateFromX lx
            | Move -> if dragging.Value then updateFromX lx
            | Up -> dragging.Value <- false)
        (canvas width 20.0 (fun x y w h ->
            let raw = getPermille ()
            let clamped = if raw < 0 then 0 elif raw > 1000 then 1000 else raw
            let t = float clamped / 1000.0
            let cy = y + h / 2.0
            let trackY = cy - 2.0
            let tx = x + t * (w - thumbW)
            let fillW = tx - x + thumbW / 2.0
            [ FillRect(rect x trackY w 4.0, p.SurfaceElevated)
              FillRect(rect x trackY fillW 4.0, p.Accent)
              FillRect(rect tx (cy - 7.0) thumbW 14.0, p.Text) ]
            @ squareBorderCmds tx (cy - 7.0) thumbW 14.0 p.Bg))

type ButtonStyle =
    | BtnPrimary
    | BtnSecondary
    | BtnDanger
    | BtnSelected

/// Crisp square Sumi button with 1px hairline border.
let sumiButton (fonts: SumiFonts) (p: SumiPalette) (style: ButtonStyle) (label: string) (minW: float) (height: float) (onClick: unit -> unit) : Element =
    let font = fonts.Bold
    let size = 11.5
    let tw = Text.measureWidth font size label
    let w = max minW (ceil tw + 22.0)
    clickable onClick
        (canvas w height (fun x y bw bh ->
            let bg, border, fg =
                match style with
                | BtnPrimary -> p.Accent, p.Accent, p.OnAccent
                | BtnSecondary -> p.SurfaceElevated, p.HairlineStrong, p.Text
                | BtnDanger -> p.DangerWash, p.Danger, p.Danger
                | BtnSelected -> p.AccentWash, p.Accent, p.Text
            let shown = fitText font size (bw - 10.0) label
            let sw = Text.measureWidth font size shown
            let tx = x + (bw - sw) / 2.0
            let ty = y + (bh - (Text.ascender font size - Text.descender font size)) / 2.0 + Text.ascender font size
            [ FillRect(rect x y bw bh, bg) ]
            @ squareBorderCmds x y bw bh border
            @ [ DrawGlyphs(vec2 tx ty, Text.layout font size shown, Solid fg) ]))

type BadgeTone =
    | ToneGood
    | ToneAccent
    | ToneWarn
    | ToneDanger
    | ToneMuted

/// Sharp square uppercase Sumi status tag.
let sumiBadge (fonts: SumiFonts) (p: SumiPalette) (tone: BadgeTone) (label: string) : Element =
    let font = fonts.Bold
    let size = 10.0
    let tw = Text.measureWidth font size label
    let w = ceil tw + 14.0
    let h = 20.0
    canvas w h (fun x y bw bh ->
        let bg, border, fg =
            match tone with
            | ToneGood -> p.SuccessWash, p.Success, p.Success
            | ToneAccent -> p.AccentWash, p.Accent, p.Accent
            | ToneWarn -> p.WarningWash, p.Warning, p.Warning
            | ToneDanger -> p.DangerWash, p.Danger, p.Danger
            | ToneMuted -> p.SurfaceElevated, p.HairlineStrong, p.TextMuted
        let ty = y + (bh - (Text.ascender font size - Text.descender font size)) / 2.0 + Text.ascender font size
        [ FillRect(rect x y bw bh, bg) ]
        @ squareBorderCmds x y bw bh border
        @ [ DrawGlyphs(vec2 (x + 7.0) ty, Text.layout font size label, Solid fg) ])

/// Square Sumi progress bar (ratio in 0.0..1.0).
let sumiProgressBar (p: SumiPalette) (width: float) (height: float) (ratio: float) (fillColor: Color) : Element =
    let r = max 0.0 (min 1.0 ratio)
    canvas width height (fun x y w h ->
        [ FillRect(rect x y w h, p.SurfaceElevated)
          FillRect(rect x y (w * r) h, fillColor) ]
        @ squareBorderCmds x y w h p.Hairline)

/// Sidebar category row with a sharp 3px left vermilion active bar.
let sumiSidebarItem
    (fonts: SumiFonts)
    (p: SumiPalette)
    (width: float)
    (icon: IconKind)
    (label: string)
    (selected: bool)
    (onClick: unit -> unit)
    : Element =
    let bg = if selected then p.AccentWash else Color.rgba 0uy 0uy 0uy 0uy
    let fg = if selected then p.Text else p.TextMuted
    let iconCol = if selected then p.Accent else p.TextMuted
    let indicator =
        if selected then sizedBox 3.0 34.0 (fill p.Accent)
        else sizedBox 3.0 34.0 empty
    clickable onClick
        (sizedBox width 34.0
            (background bg
                (rowA MStart CCenter 0.0
                    [ indicator
                      sizedBox 12.0 1.0 empty
                      sumiIcon icon iconCol
                      sizedBox 10.0 1.0 empty
                      expanded 1 (sumiText fonts 12.5 selected fg label)
                      sizedBox 10.0 1.0 empty ])))

/// Clean Sumi seal mark (matches AppearancePanel's Sumi hanko stamp).
let sumiSealMark (p: SumiPalette) : Element =
    canvas 16.0 16.0 (fun x y _ _ ->
        [ FillRect(rect x y 16.0 16.0, p.Accent)
          FillRect(rect (x + 3.0) (y + 3.0) 10.0 2.0, p.OnAccent)
          FillRect(rect (x + 7.0) (y + 5.0) 2.0 8.0, p.OnAccent)
          FillRect(rect (x + 10.0) (y + 8.0) 3.0 2.0, p.OnAccent) ])
