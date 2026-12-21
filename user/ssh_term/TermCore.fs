module SshTerm.TermCore

// Pure-F# VT100/xterm-256color/truecolor terminal core aligned with Rbt.Term v0.2.0
// (Cell, Modes, VtParser, TerminalDocument, KeyEncoder). Compiles without BCL
// dependencies so it runs identically in rbt-os (#if !HOST_TEST) and dotnet fsi.

[<Literal>]
let FlagBold = 1
[<Literal>]
let FlagFaint = 2
[<Literal>]
let FlagItalic = 4
[<Literal>]
let FlagInverse = 8
[<Literal>]
let FlagStrikethrough = 16
[<Literal>]
let FlagBlink = 64
[<Literal>]
let FlagUnderline = 512 // bit 9 matching Rbt.Term.CellFlags Straight underline

[<Literal>]
let ModeAppCursorKeys = 1
[<Literal>]
let ModeAutoWrap = 2
[<Literal>]
let ModeAltScreen = 4
[<Literal>]
let ModeBracketedPaste = 128
[<Literal>]
let ModeFocusEvents = 512
[<Literal>]
let ModeCursorVisible = 4096

type ColorKind =
    | ColorDefault = 0
    | ColorIndexed = 1
    | ColorRgb = 2

[<Struct>]
type TermColor =
    { Kind: ColorKind
      R: int
      G: int
      B: int }
    static member Default = { Kind = ColorKind.ColorDefault; R = 0; G = 0; B = 0 }
    static member Indexed(i: int) = { Kind = ColorKind.ColorIndexed; R = i &&& 0xFF; G = 0; B = 0 }
    static member Rgb(r: int, g: int, b: int) = { Kind = ColorKind.ColorRgb; R = r &&& 0xFF; G = g &&& 0xFF; B = b &&& 0xFF }

/// Standard xterm 256-color palette -> 0xFFRRGGBB.
let ansiPaletteArgb (index: int) : int =
    let i = index &&& 0xFF
    match i with
    | 0 -> 0xFF2E3440 // Nord-tuned ANSI black
    | 1 -> 0xFFBF616A // red
    | 2 -> 0xFFA3BE8C // green
    | 3 -> 0xFFEBCB8B // yellow
    | 4 -> 0xFF81A1C1 // blue
    | 5 -> 0xFFB48EAD // magenta
    | 6 -> 0xFF88C0D0 // cyan
    | 7 -> 0xFFE5E9F0 // white
    | 8 -> 0xFF4C566A // bright black
    | 9 -> 0xFFD06F79 // bright red
    | 10 -> 0xFFB1D196 // bright green
    | 11 -> 0xFFF0D399 // bright yellow
    | 12 -> 0xFF88C0D0 // bright blue
    | 13 -> 0xFFC895BF // bright magenta
    | 14 -> 0xFF93CCDC // bright cyan
    | 15 -> 0xFFECEFF4 // bright white
    | n when n >= 16 && n <= 231 ->
        let c = n - 16
        let r = c / 36
        let g = (c % 36) / 6
        let b = c % 6
        let level v = if v = 0 then 0 else 55 + v * 40
        (0xFF <<< 24) ||| ((level r) <<< 16) ||| ((level g) <<< 8) ||| (level b)
    | n ->
        let v = 8 + (n - 232) * 10
        (0xFF <<< 24) ||| (v <<< 16) ||| (v <<< 8) ||| v

let resolveColorArgb (c: TermColor) (fallbackArgb: int) : int =
    match c.Kind with
    | ColorKind.ColorIndexed -> ansiPaletteArgb c.R
    | ColorKind.ColorRgb -> (0xFF <<< 24) ||| ((c.R &&& 0xFF) <<< 16) ||| ((c.G &&& 0xFF) <<< 8) ||| (c.B &&& 0xFF)
    | _ -> fallbackArgb

[<Struct>]
type TermCell =
    { CodePoint: int
      Flags: int
      Fg: TermColor
      Bg: TermColor }
    static member Blank =
        { CodePoint = 0x20
          Flags = 0
          Fg = TermColor.Default
          Bg = TermColor.Default }

type ParserState =
    | Ground
    | Escape
    | EscIntermediate
    | CsiEntry
    | CsiParam
    | OscString
    | OscEsc
    | DcsIgnore

type TermDoc =
    { mutable Cols: int
      mutable Rows: int
      mutable Cells: TermCell[]
      mutable AltCells: TermCell[]
      mutable DirtyRows: bool[]
      mutable CursorX: int
      mutable CursorY: int
      mutable SavedCursorX: int
      mutable SavedCursorY: int
      mutable ScrollTop: int
      mutable ScrollBottom: int
      mutable Modes: int
      mutable CurFlags: int
      mutable CurFg: TermColor
      mutable CurBg: TermColor
      mutable Title: string
      mutable ScrollbackCount: int
      mutable Scrollback: TermCell[][]
      mutable ScrollbackCap: int
      // Parser state
      mutable State: ParserState
      mutable Params: int[]
      mutable ParamCount: int
      mutable CurParam: int
      mutable HasDigit: bool
      mutable CsiPrivate: int
      mutable OscBuf: string
      // UTF-8 decoder state
      mutable Utf8Remaining: int
      mutable Utf8Code: int
      mutable LastCodePoint: int }

let private blankGrid (cols: int) (rows: int) =
    let arr = Array.zeroCreate<TermCell> (cols * rows)
    for i = 0 to arr.Length - 1 do
        arr.[i] <- TermCell.Blank
    arr

let createDocument (cols: int) (rows: int) (scrollbackCap: int) : TermDoc =
    let c = max 2 cols
    let r = max 2 rows
    { Cols = c
      Rows = r
      Cells = blankGrid c r
      AltCells = blankGrid c r
      DirtyRows = Array.create r true
      CursorX = 0
      CursorY = 0
      SavedCursorX = 0
      SavedCursorY = 0
      ScrollTop = 0
      ScrollBottom = r - 1
      Modes = ModeAutoWrap ||| ModeCursorVisible
      CurFlags = 0
      CurFg = TermColor.Default
      CurBg = TermColor.Default
      Title = "ssh-term"
      ScrollbackCount = 0
      Scrollback = Array.zeroCreate<TermCell[]> (max 0 scrollbackCap)
      ScrollbackCap = max 0 scrollbackCap
      State = Ground
      Params = Array.zeroCreate<int> 16
      ParamCount = 0
      CurParam = 0
      HasDigit = false
      CsiPrivate = 0
      OscBuf = ""
      Utf8Remaining = 0
      Utf8Code = 0
      LastCodePoint = 0x20 }

let cellAt (doc: TermDoc) (col: int) (row: int) : TermCell =
    if col < 0 || col >= doc.Cols || row < 0 || row >= doc.Rows then TermCell.Blank
    else doc.Cells.[row * doc.Cols + col]

let private markDirty (doc: TermDoc) (row: int) =
    if row >= 0 && row < doc.Rows then doc.DirtyRows.[row] <- true

let markAllDirty (doc: TermDoc) =
    for r = 0 to doc.Rows - 1 do
        doc.DirtyRows.[r] <- true

let clearDirty (doc: TermDoc) =
    for r = 0 to doc.Rows - 1 do
        doc.DirtyRows.[r] <- false

let hasDirty (doc: TermDoc) =
    let mutable d = false
    for r = 0 to doc.Rows - 1 do
        if doc.DirtyRows.[r] then d <- true
    d

let private blankCellWith (doc: TermDoc) =
    { CodePoint = 0x20
      Flags = 0
      Fg = TermColor.Default
      Bg = doc.CurBg }

let private pushScrollback (doc: TermDoc) (rowIdx: int) =
    if doc.ScrollbackCap > 0 && (doc.Modes &&& ModeAltScreen) = 0 then
        let line = Array.zeroCreate<TermCell> doc.Cols
        let srcOff = rowIdx * doc.Cols
        for c = 0 to doc.Cols - 1 do
            line.[c] <- doc.Cells.[srcOff + c]
        let slot = doc.ScrollbackCount % doc.ScrollbackCap
        doc.Scrollback.[slot] <- line
        doc.ScrollbackCount <- doc.ScrollbackCount + 1

let private scrollUp (doc: TermDoc) (count: int) =
    let top = doc.ScrollTop
    let bot = doc.ScrollBottom
    let span = bot - top + 1
    let n = min span (max 1 count)
    for k = 0 to n - 1 do
        if top = 0 then pushScrollback doc (top + k)
    for r = top to bot - n do
        let dst = r * doc.Cols
        let src = (r + n) * doc.Cols
        for c = 0 to doc.Cols - 1 do
            doc.Cells.[dst + c] <- doc.Cells.[src + c]
        markDirty doc r
    let fill = blankCellWith doc
    for r = bot - n + 1 to bot do
        let dst = r * doc.Cols
        for c = 0 to doc.Cols - 1 do
            doc.Cells.[dst + c] <- fill
        markDirty doc r

let private scrollDown (doc: TermDoc) (count: int) =
    let top = doc.ScrollTop
    let bot = doc.ScrollBottom
    let span = bot - top + 1
    let n = min span (max 1 count)
    for r = bot downto top + n do
        let dst = r * doc.Cols
        let src = (r - n) * doc.Cols
        for c = 0 to doc.Cols - 1 do
            doc.Cells.[dst + c] <- doc.Cells.[src + c]
        markDirty doc r
    let fill = blankCellWith doc
    for r = top to top + n - 1 do
        let dst = r * doc.Cols
        for c = 0 to doc.Cols - 1 do
            doc.Cells.[dst + c] <- fill
        markDirty doc r

let private eraseRange (doc: TermDoc) (row: int) (c0: int) (c1: int) =
    if row >= 0 && row < doc.Rows then
        let lo = max 0 c0
        let hi = min (doc.Cols - 1) c1
        let fill = blankCellWith doc
        let baseIdx = row * doc.Cols
        for c = lo to hi do
            doc.Cells.[baseIdx + c] <- fill
        markDirty doc row

let private clamp (lo: int) (hi: int) (v: int) =
    if v < lo then lo elif v > hi then hi else v

let private paramAt (doc: TermDoc) (idx: int) (fallback: int) =
    if idx < doc.ParamCount && doc.Params.[idx] > 0 then doc.Params.[idx]
    else fallback

let private paramRaw (doc: TermDoc) (idx: int) =
    if idx < doc.ParamCount then doc.Params.[idx] else 0

let private resetSgr (doc: TermDoc) =
    doc.CurFlags <- 0
    doc.CurFg <- TermColor.Default
    doc.CurBg <- TermColor.Default

let private applySgr (doc: TermDoc) =
    let count = if doc.ParamCount = 0 then 1 else doc.ParamCount
    let mutable i = 0
    while i < count do
        let p = if doc.ParamCount = 0 then 0 else doc.Params.[i]
        match p with
        | 0 -> resetSgr doc
        | 1 -> doc.CurFlags <- doc.CurFlags ||| FlagBold
        | 2 -> doc.CurFlags <- doc.CurFlags ||| FlagFaint
        | 3 -> doc.CurFlags <- doc.CurFlags ||| FlagItalic
        | 4 -> doc.CurFlags <- doc.CurFlags ||| FlagUnderline
        | 5 | 6 -> doc.CurFlags <- doc.CurFlags ||| FlagBlink
        | 7 -> doc.CurFlags <- doc.CurFlags ||| FlagInverse
        | 9 -> doc.CurFlags <- doc.CurFlags ||| FlagStrikethrough
        | 22 -> doc.CurFlags <- doc.CurFlags &&& (~~~(FlagBold ||| FlagFaint))
        | 23 -> doc.CurFlags <- doc.CurFlags &&& (~~~FlagItalic)
        | 24 -> doc.CurFlags <- doc.CurFlags &&& (~~~FlagUnderline)
        | 25 -> doc.CurFlags <- doc.CurFlags &&& (~~~FlagBlink)
        | 27 -> doc.CurFlags <- doc.CurFlags &&& (~~~FlagInverse)
        | 29 -> doc.CurFlags <- doc.CurFlags &&& (~~~FlagStrikethrough)
        | 39 -> doc.CurFg <- TermColor.Default
        | 49 -> doc.CurBg <- TermColor.Default
        | n when n >= 30 && n <= 37 -> doc.CurFg <- TermColor.Indexed(n - 30)
        | n when n >= 40 && n <= 47 -> doc.CurBg <- TermColor.Indexed(n - 40)
        | n when n >= 90 && n <= 97 -> doc.CurFg <- TermColor.Indexed(n - 90 + 8)
        | n when n >= 100 && n <= 107 -> doc.CurBg <- TermColor.Indexed(n - 100 + 8)
        | 38 | 48 ->
            let isFg = p = 38
            if i + 1 < count then
                let mode = doc.Params.[i + 1]
                if mode = 5 && i + 2 < count then
                    let col = TermColor.Indexed(doc.Params.[i + 2])
                    if isFg then doc.CurFg <- col else doc.CurBg <- col
                    i <- i + 2
                elif mode = 2 && i + 4 < count then
                    let col = TermColor.Rgb(doc.Params.[i + 2], doc.Params.[i + 3], doc.Params.[i + 4])
                    if isFg then doc.CurFg <- col else doc.CurBg <- col
                    i <- i + 4
        | _ -> ()
        i <- i + 1

let private setAltScreen (doc: TermDoc) (enable: bool) =
    let currentlyAlt = (doc.Modes &&& ModeAltScreen) <> 0
    if enable && not currentlyAlt then
        let tmp = doc.Cells
        doc.Cells <- doc.AltCells
        doc.AltCells <- tmp
        for i = 0 to doc.Cells.Length - 1 do
            doc.Cells.[i] <- TermCell.Blank
        doc.Modes <- doc.Modes ||| ModeAltScreen
        doc.SavedCursorX <- doc.CursorX
        doc.SavedCursorY <- doc.CursorY
        doc.CursorX <- 0
        doc.CursorY <- 0
        markAllDirty doc
    elif not enable && currentlyAlt then
        let tmp = doc.Cells
        doc.Cells <- doc.AltCells
        doc.AltCells <- tmp
        doc.Modes <- doc.Modes &&& (~~~ModeAltScreen)
        doc.CursorX <- clamp 0 (doc.Cols - 1) doc.SavedCursorX
        doc.CursorY <- clamp 0 (doc.Rows - 1) doc.SavedCursorY
        markAllDirty doc

let private applyDecMode (doc: TermDoc) (enable: bool) =
    for i = 0 to doc.ParamCount - 1 do
        match doc.Params.[i] with
        | 1 ->
            if enable then doc.Modes <- doc.Modes ||| ModeAppCursorKeys
            else doc.Modes <- doc.Modes &&& (~~~ModeAppCursorKeys)
        | 7 ->
            if enable then doc.Modes <- doc.Modes ||| ModeAutoWrap
            else doc.Modes <- doc.Modes &&& (~~~ModeAutoWrap)
        | 25 ->
            if enable then doc.Modes <- doc.Modes ||| ModeCursorVisible
            else doc.Modes <- doc.Modes &&& (~~~ModeCursorVisible)
        | 47 | 1047 | 1049 -> setAltScreen doc enable
        | 1004 ->
            if enable then doc.Modes <- doc.Modes ||| ModeFocusEvents
            else doc.Modes <- doc.Modes &&& (~~~ModeFocusEvents)
        | 2004 ->
            if enable then doc.Modes <- doc.Modes ||| ModeBracketedPaste
            else doc.Modes <- doc.Modes &&& (~~~ModeBracketedPaste)
        | _ -> ()

let private finishParam (doc: TermDoc) =
    if doc.ParamCount < doc.Params.Length then
        doc.Params.[doc.ParamCount] <- if doc.HasDigit then doc.CurParam else 0
        doc.ParamCount <- doc.ParamCount + 1
    doc.CurParam <- 0
    doc.HasDigit <- false

let private emitCodePoint (doc: TermDoc) (cp: int) =
    if doc.CursorX >= doc.Cols then
        if (doc.Modes &&& ModeAutoWrap) <> 0 then
            doc.CursorX <- 0
            if doc.CursorY >= doc.ScrollBottom then scrollUp doc 1
            else doc.CursorY <- doc.CursorY + 1
        else
            doc.CursorX <- doc.Cols - 1
    let idx = doc.CursorY * doc.Cols + doc.CursorX
    doc.Cells.[idx] <-
        { CodePoint = cp
          Flags = doc.CurFlags
          Fg = doc.CurFg
          Bg = doc.CurBg }
    markDirty doc doc.CursorY
    doc.LastCodePoint <- cp
    doc.CursorX <- doc.CursorX + 1

let private dispatchCsi (doc: TermDoc) (ch: int) =
    if doc.HasDigit || doc.ParamCount > 0 then finishParam doc
    if doc.CsiPrivate = int '?' then
        match ch with
        | 0x68 -> applyDecMode doc true  // 'h'
        | 0x6C -> applyDecMode doc false // 'l'
        | _ -> ()
    else
        match ch with
        | 0x41 -> // 'A' CUU
            doc.CursorY <- max doc.ScrollTop (doc.CursorY - paramAt doc 0 1)
        | 0x42 -> // 'B' CUD
            doc.CursorY <- min doc.ScrollBottom (doc.CursorY + paramAt doc 0 1)
        | 0x43 -> // 'C' CUF
            doc.CursorX <- min (doc.Cols - 1) (doc.CursorX + paramAt doc 0 1)
        | 0x44 -> // 'D' CUB
            doc.CursorX <- max 0 (doc.CursorX - paramAt doc 0 1)
        | 0x45 -> // 'E' CNL
            doc.CursorX <- 0
            doc.CursorY <- min doc.ScrollBottom (doc.CursorY + paramAt doc 0 1)
        | 0x46 -> // 'F' CPL
            doc.CursorX <- 0
            doc.CursorY <- max doc.ScrollTop (doc.CursorY - paramAt doc 0 1)
        | 0x47 -> // 'G' CHA
            doc.CursorX <- clamp 0 (doc.Cols - 1) (paramAt doc 0 1 - 1)
        | 0x48 | 0x66 -> // 'H' / 'f' CUP
            let r = paramAt doc 0 1 - 1
            let c = paramAt doc 1 1 - 1
            doc.CursorY <- clamp 0 (doc.Rows - 1) r
            doc.CursorX <- clamp 0 (doc.Cols - 1) c
        | 0x4A -> // 'J' ED
            let mode = paramRaw doc 0
            match mode with
            | 0 ->
                eraseRange doc doc.CursorY doc.CursorX (doc.Cols - 1)
                for r = doc.CursorY + 1 to doc.Rows - 1 do eraseRange doc r 0 (doc.Cols - 1)
            | 1 ->
                for r = 0 to doc.CursorY - 1 do eraseRange doc r 0 (doc.Cols - 1)
                eraseRange doc doc.CursorY 0 doc.CursorX
            | 2 | 3 ->
                for r = 0 to doc.Rows - 1 do eraseRange doc r 0 (doc.Cols - 1)
            | _ -> ()
        | 0x4B -> // 'K' EL
            match paramRaw doc 0 with
            | 0 -> eraseRange doc doc.CursorY doc.CursorX (doc.Cols - 1)
            | 1 -> eraseRange doc doc.CursorY 0 doc.CursorX
            | 2 -> eraseRange doc doc.CursorY 0 (doc.Cols - 1)
            | _ -> ()
        | 0x53 -> scrollUp doc (paramAt doc 0 1)   // 'S' SU
        | 0x54 -> scrollDown doc (paramAt doc 0 1) // 'T' SD
        | 0x50 -> // 'P' DCH
            let n = min (doc.Cols - doc.CursorX) (paramAt doc 0 1)
            let baseIdx = doc.CursorY * doc.Cols
            for c = doc.CursorX to doc.Cols - 1 - n do
                doc.Cells.[baseIdx + c] <- doc.Cells.[baseIdx + c + n]
            eraseRange doc doc.CursorY (doc.Cols - n) (doc.Cols - 1)
        | 0x58 -> // 'X' ECH
            eraseRange doc doc.CursorY doc.CursorX (doc.CursorX + paramAt doc 0 1 - 1)
        | 0x62 -> // 'b' REP
            let n = min 256 (paramAt doc 0 1)
            for _i = 1 to n do
                emitCodePoint doc doc.LastCodePoint
        | 0x64 -> // 'd' VPA
            doc.CursorY <- clamp 0 (doc.Rows - 1) (paramAt doc 0 1 - 1)
        | 0x6D -> applySgr doc // 'm' SGR
        | 0x72 -> // 'r' DECSTBM
            let top = clamp 0 (doc.Rows - 1) (paramAt doc 0 1 - 1)
            let bot = clamp top (doc.Rows - 1) (paramAt doc 1 doc.Rows - 1)
            doc.ScrollTop <- top
            doc.ScrollBottom <- bot
            doc.CursorX <- 0
            doc.CursorY <- 0
        | 0x73 -> // 's' SCOSC
            doc.SavedCursorX <- doc.CursorX
            doc.SavedCursorY <- doc.CursorY
        | 0x75 -> // 'u' SCORC
            doc.CursorX <- clamp 0 (doc.Cols - 1) doc.SavedCursorX
            doc.CursorY <- clamp 0 (doc.Rows - 1) doc.SavedCursorY
        | _ -> ()

let private finishOsc (doc: TermDoc) =
    let s = doc.OscBuf
    let semi = s.IndexOf(';')
    if semi > 0 then
        let cmd = s.Substring(0, semi)
        if cmd = "0" || cmd = "2" then
            doc.Title <- s.Substring(semi + 1)
    doc.OscBuf <- ""

let feedByte (doc: TermDoc) (b: byte) =
    let v = int b
    match doc.State with
    | Ground ->
        if doc.Utf8Remaining > 0 then
            if (v &&& 0xC0) = 0x80 then
                doc.Utf8Code <- (doc.Utf8Code <<< 6) ||| (v &&& 0x3F)
                doc.Utf8Remaining <- doc.Utf8Remaining - 1
                if doc.Utf8Remaining = 0 then
                    emitCodePoint doc doc.Utf8Code
            else
                doc.Utf8Remaining <- 0
        elif v = 0x1B then
            doc.State <- Escape
        elif v = 0x0D then // CR
            doc.CursorX <- 0
        elif v = 0x0A || v = 0x0B || v = 0x0C then // LF/VT/FF
            if doc.CursorY >= doc.ScrollBottom then scrollUp doc 1
            else doc.CursorY <- doc.CursorY + 1
        elif v = 0x08 then // BS
            if doc.CursorX > 0 then doc.CursorX <- doc.CursorX - 1
        elif v = 0x09 then // HT
            let next = ((doc.CursorX / 8) + 1) * 8
            doc.CursorX <- min (doc.Cols - 1) next
        elif v >= 0x20 && v < 0x7F then
            emitCodePoint doc v
        elif v >= 0xC2 && v <= 0xDF then
            doc.Utf8Code <- v &&& 0x1F
            doc.Utf8Remaining <- 1
        elif v >= 0xE0 && v <= 0xEF then
            doc.Utf8Code <- v &&& 0x0F
            doc.Utf8Remaining <- 2
        elif v >= 0xF0 && v <= 0xF4 then
            doc.Utf8Code <- v &&& 0x07
            doc.Utf8Remaining <- 3
    | Escape ->
        match v with
        | 0x5B -> // '[' CSI
            doc.State <- CsiEntry
            doc.ParamCount <- 0
            doc.CurParam <- 0
            doc.HasDigit <- false
            doc.CsiPrivate <- 0
        | 0x5D -> // ']' OSC
            doc.State <- OscString
            doc.OscBuf <- ""
        | 0x50 -> // 'P' DCS
            doc.State <- DcsIgnore
        | 0x37 -> // '7' DECSC
            doc.SavedCursorX <- doc.CursorX
            doc.SavedCursorY <- doc.CursorY
            doc.State <- Ground
        | 0x38 -> // '8' DECRC
            doc.CursorX <- clamp 0 (doc.Cols - 1) doc.SavedCursorX
            doc.CursorY <- clamp 0 (doc.Rows - 1) doc.SavedCursorY
            doc.State <- Ground
        | 0x4D -> // 'M' RI
            if doc.CursorY <= doc.ScrollTop then scrollDown doc 1
            else doc.CursorY <- doc.CursorY - 1
            doc.State <- Ground
        | 0x63 -> // 'c' RIS
            for i = 0 to doc.Cells.Length - 1 do doc.Cells.[i] <- TermCell.Blank
            doc.CursorX <- 0
            doc.CursorY <- 0
            doc.ScrollTop <- 0
            doc.ScrollBottom <- doc.Rows - 1
            resetSgr doc
            markAllDirty doc
            doc.State <- Ground
        | x when x >= 0x20 && x <= 0x2F ->
            doc.State <- EscIntermediate
        | _ ->
            doc.State <- Ground
    | EscIntermediate ->
        if v = 0x1B then doc.State <- Escape
        elif v >= 0x20 && v <= 0x2F then ()
        else doc.State <- Ground
    | CsiEntry ->
        if v = int '?' || v = int '>' || v = int '=' then
            doc.CsiPrivate <- v
            doc.State <- CsiParam
        elif v >= 0x30 && v <= 0x39 then
            doc.CurParam <- v - 0x30
            doc.HasDigit <- true
            doc.State <- CsiParam
        elif v = 0x3B then
            finishParam doc
            doc.State <- CsiParam
        elif v >= 0x40 && v <= 0x7E then
            dispatchCsi doc v
            doc.State <- Ground
        else
            doc.State <- CsiParam
    | CsiParam ->
        if v >= 0x30 && v <= 0x39 then
            doc.CurParam <- doc.CurParam * 10 + (v - 0x30)
            doc.HasDigit <- true
        elif v = 0x3B then
            finishParam doc
        elif v >= 0x40 && v <= 0x7E then
            dispatchCsi doc v
            doc.State <- Ground
        elif v = 0x1B then
            doc.State <- Escape
    | OscString ->
        if v = 0x07 then
            finishOsc doc
            doc.State <- Ground
        elif v = 0x1B then
            doc.State <- OscEsc
        elif doc.OscBuf.Length < 256 && v >= 0x20 && v < 0x7F then
            doc.OscBuf <- doc.OscBuf + string (char v)
    | OscEsc ->
        if v = 0x5C then // ST (ESC \)
            finishOsc doc
            doc.State <- Ground
        else
            doc.State <- Ground
    | DcsIgnore ->
        if v = 0x07 || v = 0x5C then
            doc.State <- Ground

let feedBytes (doc: TermDoc) (bytes: byte[]) (offset: int) (length: int) =
    for i = 0 to length - 1 do
        feedByte doc bytes.[offset + i]

let feedAscii (doc: TermDoc) (s: string) =
    for i = 0 to s.Length - 1 do
        feedByte doc (byte (int s.[i] &&& 0xFF))

let resize (doc: TermDoc) (newCols: int) (newRows: int) =
    let c = max 2 newCols
    let r = max 2 newRows
    let next = blankGrid c r
    let copyCols = min c doc.Cols
    let copyRows = min r doc.Rows
    for row = 0 to copyRows - 1 do
        for col = 0 to copyCols - 1 do
            next.[row * c + col] <- doc.Cells.[row * doc.Cols + col]
    doc.Cols <- c
    doc.Rows <- r
    doc.Cells <- next
    doc.AltCells <- blankGrid c r
    doc.DirtyRows <- Array.create r true
    doc.CursorX <- clamp 0 (c - 1) doc.CursorX
    doc.CursorY <- clamp 0 (r - 1) doc.CursorY
    doc.ScrollTop <- 0
    doc.ScrollBottom <- r - 1

/// Extract plain ASCII text of a row (trailing spaces trimmed) for assertions/logs.
let rowText (doc: TermDoc) (row: int) : string =
    if row < 0 || row >= doc.Rows then ""
    else
        let baseIdx = row * doc.Cols
        let mutable last = doc.Cols - 1
        while last >= 0 && doc.Cells.[baseIdx + last].CodePoint = 0x20 do
            last <- last - 1
        if last < 0 then ""
        else
            let chars = Array.zeroCreate<char> (last + 1)
            for c = 0 to last do
                let cp = doc.Cells.[baseIdx + c].CodePoint
                chars.[c] <- if cp >= 32 && cp <= 126 then char cp else '?'
            System.String(chars)

/// Keyboard encoder matching Rbt.Term.KeyEncoder semantics.
module KeyEncoder =
    type TermKey =
        | CharKey of ch: char
        | Enter
        | Backspace
        | Tab
        | EscapeKey
        | Up
        | Down
        | Right
        | Left
        | Home
        | End
        | PageUp
        | PageDown
        | Insert
        | Delete
        | Fn of n: int

    let private ascii (s: string) =
        let out = Array.zeroCreate<byte> s.Length
        for i = 0 to s.Length - 1 do
            out.[i] <- byte (int s.[i] &&& 0x7F)
        out

    let encodeKey (modes: int) (ctrl: bool) (alt: bool) (key: TermKey) : byte[] =
        let appCursor = (modes &&& ModeAppCursorKeys) <> 0
        let raw =
            match key with
            | CharKey c ->
                let code = int c
                if ctrl && code >= int 'a' && code <= int 'z' then [| byte (code - int 'a' + 1) |]
                elif ctrl && code >= int 'A' && code <= int 'Z' then [| byte (code - int 'A' + 1) |]
                elif ctrl && c = ' ' then [| 0uy |]
                else [| byte (code &&& 0x7F) |]
            | Enter -> [| 0x0Duy |]
            | Backspace -> [| 0x7Fuy |]
            | Tab -> [| 0x09uy |]
            | EscapeKey -> [| 0x1Buy |]
            | Up -> ascii (if appCursor then "\x1bOA" else "\x1b[A")
            | Down -> ascii (if appCursor then "\x1bOB" else "\x1b[B")
            | Right -> ascii (if appCursor then "\x1bOC" else "\x1b[C")
            | Left -> ascii (if appCursor then "\x1bOD" else "\x1b[D")
            | Home -> ascii (if appCursor then "\x1bOH" else "\x1b[H")
            | End -> ascii (if appCursor then "\x1bOF" else "\x1b[F")
            | PageUp -> ascii "\x1b[5~"
            | PageDown -> ascii "\x1b[6~"
            | Insert -> ascii "\x1b[2~"
            | Delete -> ascii "\x1b[3~"
            | Fn 1 -> ascii "\x1bOP"
            | Fn 2 -> ascii "\x1bOQ"
            | Fn 3 -> ascii "\x1bOR"
            | Fn 4 -> ascii "\x1bOS"
            | Fn 5 -> ascii "\x1b[15~"
            | Fn 6 -> ascii "\x1b[17~"
            | Fn 7 -> ascii "\x1b[18~"
            | Fn 8 -> ascii "\x1b[19~"
            | Fn 9 -> ascii "\x1b[20~"
            | Fn 10 -> ascii "\x1b[21~"
            | Fn 11 -> ascii "\x1b[23~"
            | Fn 12 -> ascii "\x1b[24~"
            | Fn _ -> [||]
        if alt && raw.Length > 0 && raw.[0] <> 0x1Buy then
            Array.append [| 0x1Buy |] raw
        else
            raw

    let encodePaste (modes: int) (bytes: byte[]) : byte[] =
        if (modes &&& ModeBracketedPaste) <> 0 then
            Array.concat [| ascii "\x1b[200~"; bytes; ascii "\x1b[201~" |]
        else
            bytes
