module DinahReplApp

// Capability-isolated interactive Dinah REPL application.
//
// - Receives its handed-in window (GpuPort, winW, winH); never spawns another
//   top-level window.
// - Renders a crisp classic Tk 8.6 GUI REPL via Rbt.Renderer (Raster backend) +
//   WebFont.scalableFace from MonoBuf with NotoSans fallback.
// - Responsive layout targets both desktop (760x480) and mobile portrait (390x656).
// - Holds only explicit grants: delegated WebNet endpoint (for Containers/1
//   and SshFs/1 control-agent RPC over vmnet), optional MonoBuf font buffer,
//   AppManager client and optional read-only log access.
// - Zero ambient globals, zero ambient filesystem or socket access.

open Units
open Base
open Page
open Ipc
open Net
open Proc
open RawSurface
open Rbt.Renderer
open Rbt.Renderer.Types

let readOnlyLogs = DinahLogs.readOnly

type Env =
    { NetFactory: WebFactory option
      ContainersCfg: ContainersSvc.Config
      SshHost: string
      SshPort: int
      SshUser: string
      SshPass: string
      AppMgr: AppManager.Client
      Logs: DinahLogs.Access option
      MonoBuf: FrozenBuf
      InitialCommands: string[] }

[<Literal>]
let private ToolbarH = 34
[<Literal>]
let private EntryBarH = 34
[<Literal>]
let private StatusH = 24
[<Literal>]
let private MaxLines = 220
[<Literal>]
let private MaxHistory = 32
[<Literal>]
let private MaxInputLen = 128

[<Literal>]
let private BtnLeftDown = 0x03010110 // buttonTag (0x03000000) | down (1<<16) | BTN_LEFT (0x110)

// Hitbox IDs
[<Literal>]
let private HitNone = 0
[<Literal>]
let private HitCtrsPs = 1
[<Literal>]
let private HitSshfsLs = 2
[<Literal>]
let private HitSshfsCat = 3
[<Literal>]
let private HitInspectPg = 4
[<Literal>]
let private HitClear = 5
[<Literal>]
let private HitEval = 6

// Transcript line tones (mapped to classic Tk light-theme colors & weights)
[<Literal>]
let private ToneOutput = 0
[<Literal>]
let private TonePrompt = 1
[<Literal>]
let private ToneInfo = 2
[<Literal>]
let private ToneOk = 3
[<Literal>]
let private ToneErr = 4
[<Literal>]
let private ToneWarn = 5
[<Literal>]
let private ToneMuted = 6

[<Struct>]
type private ReplLine =
    { Text: string
      Tone: int }

type private HitBox =
    { Id: int
      X: int
      Y: int
      W: int
      H: int }

type private Counter = { mutable Count: int }

type private UiState =
    { WinW: int
      WinH: int
      UiRegFonts: Text.FontData list
      UiBoldFonts: Text.FontData list
      TextRegFonts: Text.FontData list
      TextBoldFonts: Text.FontData list
      Raster: Backend
      Hits: ResizeArray<HitBox>
      mutable HoverId: int
      mutable Input: string
      mutable StatusText: string
      mutable StatusOk: bool
      Logs: DinahLogs.Access option
      mutable PendingLogs: DinahLogs.Cursor option
      mutable ScrollRows: int
      mutable PageRows: int
      mutable NetReady: bool
      mutable NegCount: int
      mutable HasMono: bool
      mutable Dirty: bool }

// ============================================================================
// Pure-F# string & parsing helpers (rbtc-safe, explicit string annotations)
// ============================================================================

let private isSpace (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private strTrim (s: string) : string =
    let mutable lo = 0
    let mutable hi = s.Length
    while lo < hi && isSpace s.[lo] do lo <- lo + 1
    while hi > lo && isSpace s.[hi - 1] do hi <- hi - 1
    if lo = 0 && hi = s.Length then s
    elif hi <= lo then ""
    else s.Substring(lo, hi - lo)

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private strEndsWith (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let off = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            if s.[off + i] <> suffix.[i] then ok <- false
            i <- i + 1
        ok

let private toLowerAscii (s: string) : string =
    let n = s.Length
    if n = 0 then ""
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then s
        else
            let lim = min n 4095
            for i = 0 to lim - 1 do
                let c = int s.[i]
                let lc = if c >= 65 && c <= 90 then c + 32 else c
                kWr8 tmp (i * 1<bytes>) lc
            let res = strFromBytes tmp (lim * 1<bytes>)
            pageFreeK tmp
            res

let private indexOfChar (s: string) (target: char) (start: int) : int =
    let mutable i = max 0 start
    let mutable found = -1
    while found < 0 && i < s.Length do
        if s.[i] = target then found <- i
        i <- i + 1
    found

let private padRight (s: string) (width: int) : string =
    if s.Length >= width then
        if s.Length > width && width > 2 then s.Substring(0, width - 1) + "~"
        else s.Substring(0, width)
    else
        let mutable out = s
        while out.Length < width do
            out <- out + " "
        out

let private splitLines (s: string) : string[] =
    let lines = ResizeArray<string>()
    let mutable start = 0
    for i = 0 to s.Length - 1 do
        if s.[i] = '\n' then
            let mutable endIdx = i
            if endIdx > start && s.[endIdx - 1] = '\r' then endIdx <- endIdx - 1
            if endIdx > start then lines.Add(s.Substring(start, endIdx - start))
            else lines.Add("")
            start <- i + 1
    if start < s.Length then
        let mutable endIdx = s.Length
        if endIdx > start && s.[endIdx - 1] = '\r' then endIdx <- endIdx - 1
        lines.Add(s.Substring(start, endIdx - start))
    lines.ToArray()

let private extractArg (s: string) (prefix: string) : string option =
    let trimmed = strTrim s
    if not (strStartsWith trimmed prefix) || not (strEndsWith trimmed ")") then None
    else
        let innerLen = trimmed.Length - prefix.Length - 1
        if innerLen < 0 then None
        else
            let raw = strTrim (trimmed.Substring(prefix.Length, innerLen))
            if raw.Length >= 2 && ((raw.[0] = '"' && raw.[raw.Length - 1] = '"') || (raw.[0] = '\'' && raw.[raw.Length - 1] = '\'')) then
                Some (raw.Substring(1, raw.Length - 2))
            else
                Some raw

let private tryParseInt (s: string) : int option =
    let t = strTrim s
    if t.Length = 0 then None
    else
        let mutable i = 0
        let mutable neg = false
        if t.[0] = '-' then
            neg <- true
            i <- 1
        elif t.[0] = '+' then
            i <- 1
        if i >= t.Length then None
        else
            let mutable v = 0
            let mutable ok = true
            while ok && i < t.Length do
                let c = t.[i]
                if c >= '0' && c <= '9' then
                    v <- v * 10 + (int c - int '0')
                    i <- i + 1
                else
                    ok <- false
            if ok then Some (if neg then -v else v) else None

let private evalArith (expr: string) (vars: ResizeArray<string * string>) : string option =
    let t = strTrim expr
    if t.Length = 0 then None
    elif t.Length >= 2 && ((t.[0] = '"' && t.[t.Length - 1] = '"') || (t.[0] = '\'' && t.[t.Length - 1] = '\'')) then
        Some (t.Substring(1, t.Length - 2))
    else
        let lookup (name: string) : string option =
            let mutable res = None
            for i = 0 to vars.Count - 1 do
                let (k, v) = vars.[i]
                if k = name then res <- Some v
            res
        let resolveAtom (raw: string) : int option =
            let a = strTrim raw
            match tryParseInt a with
            | Some n -> Some n
            | None ->
                match lookup a with
                | Some v -> tryParseInt v
                | None -> None
        let findOp (op: char) =
            let mutable idx = -1
            let mutable i = 1
            while idx < 0 && i < t.Length - 1 do
                if t.[i] = op then idx <- i
                i <- i + 1
            idx
        let plus = findOp '+'
        let minus = findOp '-'
        let mul = findOp '*'
        let div = findOp '/'
        if plus > 0 then
            match resolveAtom (t.Substring(0, plus)), resolveAtom (t.Substring(plus + 1, t.Length - plus - 1)) with
            | Some a, Some b -> Some (string (a + b))
            | _ -> None
        elif minus > 0 then
            match resolveAtom (t.Substring(0, minus)), resolveAtom (t.Substring(minus + 1, t.Length - minus - 1)) with
            | Some a, Some b -> Some (string (a - b))
            | _ -> None
        elif mul > 0 then
            match resolveAtom (t.Substring(0, mul)), resolveAtom (t.Substring(mul + 1, t.Length - mul - 1)) with
            | Some a, Some b -> Some (string (a * b))
            | _ -> None
        elif div > 0 then
            match resolveAtom (t.Substring(0, div)), resolveAtom (t.Substring(div + 1, t.Length - div - 1)) with
            | Some a, Some b when b <> 0 -> Some (string (a / b))
            | _ -> None
        else
            match tryParseInt t with
            | Some n -> Some (string n)
            | None -> lookup t

// ============================================================================
// Local evdev-to-ASCII translator (matches Linux evdev codes in RawSurface)
// ============================================================================

let private evdevToAscii (code: int) (shift: bool) : char option =
    match code with
    | 2 -> Some (if shift then '!' else '1')
    | 3 -> Some (if shift then '@' else '2')
    | 4 -> Some (if shift then '#' else '3')
    | 5 -> Some (if shift then '$' else '4')
    | 6 -> Some (if shift then '%' else '5')
    | 7 -> Some (if shift then '^' else '6')
    | 8 -> Some (if shift then '&' else '7')
    | 9 -> Some (if shift then '*' else '8')
    | 10 -> Some (if shift then '(' else '9')
    | 11 -> Some (if shift then ')' else '0')
    | 12 -> Some (if shift then '_' else '-')
    | 13 -> Some (if shift then '+' else '=')
    | 16 -> Some (if shift then 'Q' else 'q')
    | 17 -> Some (if shift then 'W' else 'w')
    | 18 -> Some (if shift then 'E' else 'e')
    | 19 -> Some (if shift then 'R' else 'r')
    | 20 -> Some (if shift then 'T' else 't')
    | 21 -> Some (if shift then 'Y' else 'y')
    | 22 -> Some (if shift then 'U' else 'u')
    | 23 -> Some (if shift then 'I' else 'i')
    | 24 -> Some (if shift then 'O' else 'o')
    | 25 -> Some (if shift then 'P' else 'p')
    | 26 -> Some (if shift then '{' else '[')
    | 27 -> Some (if shift then '}' else ']')
    | 30 -> Some (if shift then 'A' else 'a')
    | 31 -> Some (if shift then 'S' else 's')
    | 32 -> Some (if shift then 'D' else 'd')
    | 33 -> Some (if shift then 'F' else 'f')
    | 34 -> Some (if shift then 'G' else 'g')
    | 35 -> Some (if shift then 'H' else 'h')
    | 36 -> Some (if shift then 'J' else 'j')
    | 37 -> Some (if shift then 'K' else 'k')
    | 38 -> Some (if shift then 'L' else 'l')
    | 39 -> Some (if shift then ':' else ';')
    | 40 -> Some (if shift then '"' else '\'')
    | 41 -> Some (if shift then '~' else '`')
    | 43 -> Some (if shift then '|' else '\\')
    | 44 -> Some (if shift then 'Z' else 'z')
    | 45 -> Some (if shift then 'X' else 'x')
    | 46 -> Some (if shift then 'C' else 'c')
    | 47 -> Some (if shift then 'V' else 'v')
    | 48 -> Some (if shift then 'B' else 'b')
    | 49 -> Some (if shift then 'N' else 'n')
    | 50 -> Some (if shift then 'M' else 'm')
    | 51 -> Some (if shift then '<' else ',')
    | 52 -> Some (if shift then '>' else '.')
    | 53 -> Some (if shift then '?' else '/')
    | 57 -> Some ' '
    | _ -> None

// ============================================================================
// AA font loading (MonoBuf raw TTF/OTF or RBTF catalog + NotoSans fallback)
// ============================================================================

let private readFrozenBytes (fb: FrozenBuf) : byte[] option =
    let total = bufFrozenLength fb
    if total <= 0 then None
    else
        let scratch = pageAllocK ()
        if kIsNull scratch then None
        else
            let bytes = Array.zeroCreate<byte> total
            let mutable off = 0
            let mutable ok = true
            while ok && off < total do
                let chunk = min (int pageBytes) (total - off)
                if not (bufFrozenCopyOut fb (off * 1<bytes>) scratch (chunk * 1<bytes>)) then
                    ok <- false
                else
                    for i = 0 to chunk - 1 do
                        bytes.[off + i] <- byte (kRd8 scratch (i * 1<bytes>))
                    off <- off + chunk
            pageFreeK scratch
            if ok then Some bytes else None

let private loadFonts (monoBuf: FrozenBuf) : Text.FontData list * Text.FontData list * Text.FontData list * Text.FontData list * bool =
    let notoReg = NotoSans.regular ()
    let notoBold = NotoSans.bold ()
    let uiReg = [ notoReg; notoBold ]
    let uiBold = [ notoBold; notoReg ]
    if monoBuf = noFrozenBuf || not (bufFrozenTake monoBuf) then
        uiReg, uiBold, uiReg, uiBold, false
    else
        let effUiReg, effUiBold, tReg, tBold, hasMono =
            match Fonts.openCatalog monoBuf with
            | Some cat ->
                let view = Fonts.grant cat Fonts.allowAll
                let registry = WebFont.create ()
                let loadFace (family: string) (weight: int) : Text.FontData option =
                    match Fonts.matchQuery view family weight false with
                    | None -> None
                    | Some info ->
                        match Fonts.readFace view info.Handle with
                        | None -> None
                        | Some bytes ->
                            let h = WebFont.register registry bytes
                            if h >= 3 then WebFont.scalableFace registry h else None
                let sReg = loadFace "sans-serif" 400
                let sBold = loadFace "sans-serif" 700
                let effUiR, effUiB =
                    match sReg, sBold with
                    | Some sr, Some sb -> [ sr; notoReg ], [ sb; notoBold ]
                    | Some sr, None -> [ sr; notoReg ], [ sr; notoBold ]
                    | None, Some sb -> [ notoReg; sb ], [ sb; notoBold ]
                    | None, None -> uiReg, uiBold
                let rOpt =
                    match loadFace "monospace" 400 with
                    | Some f -> Some f
                    | None -> sReg
                let bOpt =
                    match loadFace "monospace" 700 with
                    | Some f -> Some f
                    | None -> sBold
                match rOpt, bOpt with
                | Some r, Some b -> effUiR, effUiB, [ r; notoReg ], [ b; notoBold ], true
                | Some r, None -> effUiR, effUiB, [ r; notoReg ], [ r; notoBold ], true
                | None, Some b -> effUiR, effUiB, [ notoReg; b ], [ b; notoBold ], true
                | None, None -> effUiR, effUiB, effUiR, effUiB, false
            | None ->
                // Accept a single raw TTF/OTF face directly
                match readFrozenBytes monoBuf with
                | None -> uiReg, uiBold, uiReg, uiBold, false
                | Some bytes ->
                    let registry = WebFont.create ()
                    let h = WebFont.register registry bytes
                    match (if h >= 3 then WebFont.scalableFace registry h else None) with
                    | Some f -> uiReg, uiBold, [ f; notoReg ], [ f; notoBold ], true
                    | None -> uiReg, uiBold, uiReg, uiBold, false
        bufFrozenRelease monoBuf
        effUiReg, effUiBold, tReg, tBold, hasMono

// ============================================================================
// Classic Tk 8.6 Rbt.Renderer helpers
// ============================================================================

let private clipRectPath (x: float) (y: float) (w: float) (h: float) : PathSeg list =
    [ MoveTo (vec2 x y)
      LineTo (vec2 (x + w) y)
      LineTo (vec2 (x + w) (y + h))
      LineTo (vec2 x (y + h))
      Close ]

let private addText (acc: Cmd list) (fonts: Text.FontData list) (size: float) (x: float) (baselineY: float) (color: Color) (s: string) : Cmd list =
    if s.Length = 0 then acc
    else
        let runs = Text.layoutWithFallback fonts size s
        DrawGlyphs(vec2 x baselineY, runs, Solid color) :: acc

let private addFill (acc: Cmd list) (x: int) (y: int) (w: int) (h: int) (color: Color) : Cmd list =
    if w <= 0 || h <= 0 then acc
    else FillRect(rect (float x) (float y) (float w) (float h), color) :: acc

// Classic Tk 8.6 3D raised button (outer #555555, top/left #FFFFFF, bottom/right #707070, face #E4E4E4 / hover #EFEFEF)
let private addTkButton
    (acc: Cmd list)
    (hits: ResizeArray<HitBox>)
    (hoverId: int)
    (id: int)
    (x: int)
    (y: int)
    (w: int)
    (h: int)
    (fonts: Text.FontData list)
    (fontSize: float)
    (label: string)
    : Cmd list =

    hits.Add { Id = id; X = x; Y = y; W = w; H = h }
    let colOuter = Color.rgb 85uy 85uy 85uy       // #555555
    let colHighlight = Color.white                // #FFFFFF
    let colShadow = Color.rgb 112uy 112uy 112uy   // #707070
    let colFace =
        if hoverId = id then Color.rgb 239uy 239uy 239uy // #EFEFEF
        else Color.rgb 228uy 228uy 228uy                 // #E4E4E4
    let colText = Color.rgb 17uy 17uy 17uy        // #111111

    let tw = Text.measureWidthWithFallback fonts fontSize label
    let tx = float x + max 3.0 ((float w - tw) * 0.5)
    let baseline = float y + float h * 0.68

    let mutable c = acc
    c <- addFill c x y w h colOuter
    c <- addFill c (x + 1) (y + 1) (w - 2) (h - 2) colFace
    c <- addFill c (x + 1) (y + 1) (w - 2) 1 colHighlight
    c <- addFill c (x + 1) (y + 1) 1 (h - 2) colHighlight
    c <- addFill c (x + 1) (y + h - 2) (w - 2) 1 colShadow
    c <- addFill c (x + w - 2) (y + 1) 1 (h - 2) colShadow
    c <- addText c fonts fontSize tx baseline colText label
    c

// Classic Tk 8.6 3D sunken panel (fill #FFFFFF, top/left #6A6A6A + inner #9E9E9E, bottom/right #FFFFFF + inner #EAEAEA)
let private addTkSunkenBox (acc: Cmd list) (x: int) (y: int) (w: int) (h: int) (bg: Color) : Cmd list =
    let colShadow = Color.rgb 106uy 106uy 106uy      // #6A6A6A
    let colInnerShadow = Color.rgb 164uy 164uy 164uy // #A4A4A4
    let colInnerLight = Color.rgb 234uy 234uy 234uy  // #EAEAEA
    let colHighlight = Color.white                   // #FFFFFF
    let mutable c = acc
    c <- addFill c x y w h bg
    c <- addFill c x y w 1 colShadow
    c <- addFill c x y 1 h colShadow
    c <- addFill c (x + 1) (y + 1) (w - 2) 1 colInnerShadow
    c <- addFill c (x + 1) (y + 1) 1 (h - 2) colInnerShadow
    c <- addFill c x (y + h - 1) w 1 colHighlight
    c <- addFill c (x + w - 1) y 1 h colHighlight
    c <- addFill c (x + 1) (y + h - 2) (w - 2) 1 colInnerLight
    c <- addFill c (x + w - 2) (y + 1) 1 (h - 2) colInnerLight
    c

// Classic Tk 8.6 sunken status bar cell
let private addTkStatusCell (acc: Cmd list) (x: int) (y: int) (w: int) (h: int) : Cmd list =
    let colBg = Color.rgb 217uy 217uy 217uy       // #D9D9D9
    let colShadow = Color.rgb 122uy 122uy 122uy   // #7A7A7A
    let colHighlight = Color.white                // #FFFFFF
    let mutable c = acc
    c <- addFill c x y w h colBg
    c <- addFill c x y w 1 colShadow
    c <- addFill c x y 1 h colShadow
    c <- addFill c x (y + h - 1) w 1 colHighlight
    c <- addFill c (x + w - 1) y 1 h colHighlight
    c

let private toneStyle (tone: int) : Color * bool =
    match tone with
    | TonePrompt -> Color.rgb 11uy 74uy 139uy, true    // #0B4A8B bold navy
    | ToneInfo   -> Color.rgb 30uy 78uy 121uy, true    // #1E4E79 headings / info
    | ToneOk     -> Color.rgb 20uy 83uy 45uy, false    // #14532D success
    | ToneErr    -> Color.rgb 153uy 27uy 27uy, true    // #991B1B errors
    | ToneWarn   -> Color.rgb 146uy 64uy 14uy, false   // #92400E warnings
    | ToneMuted  -> Color.rgb 75uy 85uy 99uy, false    // #4B5563 muted
    | _          -> Color.rgb 30uy 36uy 48uy, false    // #1E2430 output / table rows

let private wrapLineToWidth
    (regFonts: Text.FontData list)
    (boldFonts: Text.FontData list)
    (fontSize: float)
    (maxWidth: float)
    (text: string)
    (tone: int)
    (out: ResizeArray<ReplLine>) =

    if text.Length = 0 then
        out.Add { Text = ""; Tone = tone }
    else
        let (_, isBold) = toneStyle tone
        let fonts = if isBold then boldFonts else regFonts
        let usableW = max 40.0 maxWidth
        let mutable off = 0
        while off < text.Length do
            let rem = text.Length - off
            let full = text.Substring(off, rem)
            if Text.measureWidthWithFallback fonts fontSize full <= usableW then
                out.Add { Text = full; Tone = tone }
                off <- text.Length
            else
                let mutable lo = 1
                let mutable hi = rem
                let mutable best = 1
                while lo <= hi do
                    let mid = (lo + hi) / 2
                    let candidate = text.Substring(off, mid)
                    if Text.measureWidthWithFallback fonts fontSize candidate <= usableW then
                        best <- mid
                        lo <- mid + 1
                    else
                        hi <- mid - 1
                let mutable breakLen = best
                if best < rem then
                    let mutable sp = -1
                    let minSp = max 1 (best / 2)
                    let mutable j = best
                    while sp < 0 && j >= minSp do
                        if text.[off + j] = ' ' then sp <- j
                        j <- j - 1
                    if sp >= minSp then breakLen <- sp
                out.Add { Text = text.Substring(off, breakLen); Tone = tone }
                off <- off + breakLen
                if breakLen < rem && text.[off] = ' ' then
                    off <- off + 1

let private visibleTail (fonts: Text.FontData list) (fontSize: float) (maxWidth: float) (text: string) : string * float =
    if text.Length = 0 then "", 0.0
    else
        let fullW = Text.measureWidthWithFallback fonts fontSize text
        if fullW <= maxWidth then text, fullW
        else
            let mutable lo = 1
            let mutable hi = text.Length
            let mutable bestStart = text.Length - 1
            let mutable bestW = 0.0
            while lo <= hi do
                let mid = (lo + hi) / 2
                let tail = text.Substring(mid, text.Length - mid)
                let w = Text.measureWidthWithFallback fonts fontSize tail
                if w <= maxWidth then
                    bestStart <- mid
                    bestW <- w
                    hi <- mid - 1
                else
                    lo <- mid + 1
            let out = text.Substring(bestStart, text.Length - bestStart)
            out, (if bestW > 0.0 then bestW else Text.measureWidthWithFallback fonts fontSize out)

let private renderUi (st: UiState) (lines: ResizeArray<ReplLine>) : Framebuffer =
    let w = max 240 st.WinW
    let h = max 160 st.WinH
    let compact = w < 520
    let marginX = if compact then 4 else 6

    st.Hits.Clear()

    // Classic Tk 8.6 light desktop palette
    let colWinBg = Color.rgb 217uy 217uy 217uy       // #D9D9D9
    let colWhite = Color.white                       // #FFFFFF
    let colDivDark = Color.rgb 138uy 138uy 138uy     // #8A8A8A
    let colNavy = Color.rgb 11uy 74uy 139uy          // #0B4A8B
    let colInputFg = Color.rgb 17uy 17uy 17uy        // #111111
    let colMuted = Color.rgb 75uy 85uy 99uy          // #4B5563
    let colLive = Color.rgb 20uy 83uy 45uy           // #14532D
    let colOffline = Color.rgb 153uy 27uy 27uy       // #991B1B

    let mutable cmds : Cmd list = []

    // Window background (#D9D9D9)
    cmds <- addFill cmds 0 0 w h colWinBg

    // ------------------------------------------------------------------------
    // Top raised toolbar (y = 0..34)
    // ------------------------------------------------------------------------
    cmds <- addFill cmds 0 0 w ToolbarH colWinBg
    cmds <- addFill cmds 0 (ToolbarH - 2) w 1 colDivDark
    cmds <- addFill cmds 0 (ToolbarH - 1) w 1 colWhite

    let btnY = 5
    let btnH = 24
    let btnFontSize = if compact then 10.5 else 11.0
    let btnGap = if compact then 4 else 6

    let wPs = if compact then 74 else 82
    let wLs = if compact then 68 else 78
    let wCat = if compact then 74 else 86
    let wInsp = if compact then 86 else 96
    let wClr = if compact then 60 else 64

    let mutable bx = marginX
    cmds <- addTkButton cmds st.Hits st.HoverId HitCtrsPs bx btnY wPs btnH st.UiRegFonts btnFontSize "ctrs.ps()"
    bx <- bx + wPs + btnGap
    cmds <- addTkButton cmds st.Hits st.HoverId HitSshfsLs bx btnY wLs btnH st.UiRegFonts btnFontSize "sshfs.ls"
    bx <- bx + wLs + btnGap
    cmds <- addTkButton cmds st.Hits st.HoverId HitSshfsCat bx btnY wCat btnH st.UiRegFonts btnFontSize "sshfs.cat"
    bx <- bx + wCat + btnGap
    cmds <- addTkButton cmds st.Hits st.HoverId HitInspectPg bx btnY wInsp btnH st.UiRegFonts btnFontSize "inspect pg"
    bx <- bx + wInsp + btnGap
    cmds <- addTkButton cmds st.Hits st.HoverId HitClear bx btnY wClr btnH st.UiRegFonts btnFontSize "Clear"

    if w >= 580 then
        let tag = "Dinah · Tk 8.6"
        let tagW = Text.measureWidthWithFallback st.UiRegFonts 10.5 tag
        cmds <- addText cmds st.UiRegFonts 10.5 (float (w - marginX - 4) - tagW) 21.0 colMuted tag

    // ------------------------------------------------------------------------
    // Center sunken white transcript pane
    // ------------------------------------------------------------------------
    let entryBarY = h - EntryBarH - StatusH
    let paneX = marginX
    let paneY = ToolbarH + 4
    let paneW = max 100 (w - marginX * 2)
    let paneH = max 60 (entryBarY - 2 - paneY)

    cmds <- addTkSunkenBox cmds paneX paneY paneW paneH colWhite

    let textFontSize = if st.HasMono then (if compact then 10.5 else 11.5) else (if compact then 11.0 else 11.5)
    let lineH = 16
    let innerX = paneX + 6
    let innerY = paneY + 4
    let innerW = max 40 (paneW - 12)
    let innerH = max 16 (paneH - 8)
    let visibleRows = max 1 (innerH / lineH)

    // Every transcript line occupies at least one row. Avoid measuring old
    // scrollback on each live update.
    st.PageRows <- max 1 (visibleRows - 1)
    let wrapped = ResizeArray<ReplLine>()
    for i = max 0 (lines.Count - visibleRows - st.ScrollRows) to lines.Count - 1 do
        let ln = lines.[i]
        wrapLineToWidth st.TextRegFonts st.TextBoldFonts textFontSize (float (innerW - 2)) ln.Text ln.Tone wrapped

    st.ScrollRows <- min st.ScrollRows (max 0 (wrapped.Count - visibleRows))
    let endRow = wrapped.Count - st.ScrollRows
    let startRow = max 0 (endRow - visibleRows)
    let mutable paneCmds : Cmd list = []
    let mutable drawY = innerY
    for r = startRow to endRow - 1 do
        let wl = wrapped.[r]
        if wl.Text.Length > 0 then
            let (fg, isBold) = toneStyle wl.Tone
            let fonts = if isBold then st.TextBoldFonts else st.TextRegFonts
            paneCmds <- addText paneCmds fonts textFontSize (float innerX) (float (drawY + 12)) fg wl.Text
        drawY <- drawY + lineH

    let paneClip = clipRectPath (float (paneX + 2)) (float (paneY + 2)) (float (paneW - 4)) (float (paneH - 4))
    cmds <- Cmd.Clip(paneClip, NonZero, List.rev paneCmds) :: cmds

    // ------------------------------------------------------------------------
    // Bottom classic Entry bar (y = winH - 58 .. winH - 24)
    // ------------------------------------------------------------------------
    cmds <- addFill cmds 0 entryBarY w EntryBarH colWinBg
    let promptLabel = "dinah>"
    let promptSize = if compact then 11.0 else 11.5
    cmds <- addText cmds st.UiBoldFonts promptSize (float (marginX + 2)) (float (entryBarY + 21)) colNavy promptLabel

    let evalW = if compact then 48 else 56
    let evalH = 24
    let evalX = w - marginX - evalW
    let evalY = entryBarY + 5

    let promptSlotW = if compact then 46 else 52
    let entryX = marginX + promptSlotW
    let entryY = entryBarY + 5
    let entryH = 24
    let entryW = max 60 (evalX - 6 - entryX)

    cmds <- addTkSunkenBox cmds entryX entryY entryW entryH colWhite

    let inputInnerW = float (max 24 (entryW - 14))
    let (shownInput, shownW) = visibleTail st.TextRegFonts textFontSize inputInnerW st.Input
    let mutEntryCmds : Cmd list =
        let baseCmds =
            if shownInput.Length > 0 then
                addText [] st.TextRegFonts textFontSize (float (entryX + 5)) (float (entryY + 16)) colInputFg shownInput
            else
                []
        // Crisp solid #111111 caret right after typed text
        let caretX = float (entryX + 5) + shownW + 1.0
        FillRect(rect caretX (float (entryY + 5)) 1.5 14.0, colInputFg) :: baseCmds

    let entryClip = clipRectPath (float (entryX + 2)) (float (entryY + 2)) (float (entryW - 4)) (float (entryH - 4))
    cmds <- Cmd.Clip(entryClip, NonZero, List.rev mutEntryCmds) :: cmds

    // Right-side 3D raised Eval button
    cmds <- addTkButton cmds st.Hits st.HoverId HitEval evalX evalY evalW evalH st.UiBoldFonts 11.0 "Eval"

    // ------------------------------------------------------------------------
    // Classic sunken status bar (y = winH - 24 .. winH)
    // ------------------------------------------------------------------------
    let statusBarY = h - StatusH
    cmds <- addFill cmds 0 statusBarY w StatusH colWinBg
    let cellY = statusBarY + 2
    let cellH = 19
    let rightW = if compact then 66 else 78
    let leftX = marginX
    let leftW = max 80 (w - marginX * 2 - rightW - 4)
    let rightX = leftX + leftW + 4

    cmds <- addTkStatusCell cmds leftX cellY leftW cellH
    let leftText =
        if st.PendingLogs.IsSome then st.StatusText
        elif compact then "Dinah REPL · CapRpc · Ctrs/1 + SshFs/1"
        else "Dinah REPL · shape-cached CapRpc · Containers/1 + SshFs/1"
    let leftClip = clipRectPath (float (leftX + 3)) (float (cellY + 1)) (float (leftW - 6)) (float (cellH - 2))
    let leftTextCmd = addText [] st.UiRegFonts 10.5 (float (leftX + 6)) (float (cellY + 13)) colMuted leftText
    cmds <- Cmd.Clip(leftClip, NonZero, List.rev leftTextCmd) :: cmds

    cmds <- addTkStatusCell cmds rightX cellY rightW cellH
    let stateLabel = if st.NetReady then "live" else "offline"
    let stateCol = if st.NetReady then colLive else colOffline
    let dotX = float (rightX + (if compact then 11 else 14))
    let dotY = float (cellY + 9) + 0.5
    cmds <- FillCircle(vec2 dotX dotY, 3.0<px>, stateCol) :: cmds
    cmds <- addText cmds st.UiBoldFonts 10.5 (dotX + 8.0) (float (cellY + 13)) stateCol stateLabel

    st.Raster.Init w h
    st.Raster.Submit (List.rev cmds)
    st.Raster.Finish ()

let private presentUi (surface: RawSurface.Client) (st: UiState) (lines: ResizeArray<ReplLine>) : bool =
    let frame = renderUi st lines
    st.Dirty <- false
    RawSurface.presentWith surface (fun h length ->
        RawSurface.copyPixels h frame.Px (length / 4))

let private hitTest (hits: ResizeArray<HitBox>) (x: int) (y: int) : int =
    let mutable found = HitNone
    let mutable i = hits.Count - 1
    while found = HitNone && i >= 0 do
        let b = hits.[i]
        if x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H then
            found <- b.Id
        i <- i - 1
    found

// ============================================================================
// Capability-scoped REPL evaluator
// ============================================================================

let private isRunningStatus (s: string) : bool =
    let lo = toLowerAscii s
    strStartsWith lo "up" || strStartsWith lo "running"

let private sanitizeTabs (text: string) : string =
    let mutable tabs = 0
    for i = 0 to text.Length - 1 do
        if text.[i] = '\t' then tabs <- tabs + 1
    if tabs = 0 then text
    else
        let out = Array.zeroCreate<char> (text.Length + tabs)
        let mutable w = 0
        for i = 0 to text.Length - 1 do
            let c = text.[i]
            if c = '\t' then
                out.[w] <- ' '
                out.[w + 1] <- ' '
                w <- w + 2
            else
                out.[w] <- c
                w <- w + 1
        System.String(out)

let private addLine (lines: ResizeArray<ReplLine>) (text: string) (tone: int) =
    if lines.Count >= MaxLines then
        lines.RemoveAt 0
    lines.Add { Text = sanitizeTabs text; Tone = tone }

let private addMultiLine (lines: ResizeArray<ReplLine>) (raw: string) (tone: int) (maxOut: int) =
    let parts = splitLines raw
    let startIdx = if maxOut > 0 && parts.Length > maxOut then parts.Length - maxOut else 0
    for i = startIdx to parts.Length - 1 do
        addLine lines parts.[i] tone

let private launchCodeOf (name: string) : (string * string) option =
    match toLowerAscii (strTrim name) with
    | "browser" | "web" -> Some ("browser", "browser")
    | "containers" | "wisp" | "podman" -> Some ("containers", "containers")
    | "dinah" | "dinah-repl" | "repl" -> Some ("dinah-repl", "dinah-repl")
    | "ssh" | "term" | "terminal" -> Some ("ssh-term", "ssh")
    | "linux" | "linux-mgr" | "compartments" | "flatpak" -> Some ("linux-mgr", "Linux Mgr")
    | "store" | "app-store" | "apps" | "flathub" -> Some ("app-store", "App Store")
    | "mobile" | "home" | "mobile-home" -> Some ("mobile-home", "mobile-home")
    | "notes" | "pkg-notes" -> Some ("pkg-notes", "Notes (.rbo)")
    | "logs" -> Some ("logs", "Logs")
    | _ -> None

let private setVar (vars: ResizeArray<string * string>) (name: string) (value: string) =
    let mutable updated = false
    for i = 0 to vars.Count - 1 do
        let (k, _) = vars.[i]
        if k = name then
            vars.[i] <- (name, value)
            updated <- true
    if not updated then
        vars.Add(name, value)

let private logCommand (cmd: string) =
    match cmd with
    | "logs.follow()" -> Some DinahLogs.Follow
    | "logs.errors()" -> Some DinahLogs.Errors
    | "logs.previous()" -> Some DinahLogs.Previous
    | "logs.crash()" -> Some DinahLogs.Crash
    | _ ->
        match extractArg cmd "logs.tail(" with
        | Some arg when arg.Length <= 3 ->
            match tryParseInt arg with
            | Some n when n > 0 && n <= DinahLogs.maxRows -> Some (DinahLogs.Tail n)
            | _ -> None
        | _ ->
            match extractArg cmd "logs.filter(" with
            | Some s when (strTrim s).Length > 0 -> Some (DinahLogs.Filter (strTrim s))
            | _ -> None

let private evalCommand
    (st: UiState)
    (cfg: ContainersSvc.Config)
    (sshHost: string)
    (sshPort: int)
    (sshUser: string)
    (appMgr: AppManager.Client)
    (netOpt: NetEndpoint option)
    (lines: ResizeArray<ReplLine>)
    (vars: ResizeArray<string * string>)
    (rawCmd: string)
    (negCount: Counter)
    : string * bool =

    let cmd = strTrim rawCmd
    if cmd.Length = 0 then
        "ready", true
    else
        addLine lines ("dinah> " + cmd) TonePrompt
        let lo = toLowerAscii cmd

        if lo = "help" then
            addLine lines "Bound capability shapes (0 ambient authority):" ToneInfo
            addLine lines ("  ctrs:  Containers/1  (" + cfg.Host + ":" + string cfg.Port + ")") ToneOutput
            addLine lines ("  sshfs: SshFs/1       (" + sshUser + "@" + sshHost + ":" + string sshPort + ")") ToneOutput
            addLine lines "  apps:  AppManager/1  (app manager capability)" ToneOutput
            if st.Logs.IsSome then addLine lines "  logs:  read-only system logs" ToneOutput
            addLine lines "Commands:" ToneInfo
            addLine lines "  help | vars | clear" ToneOutput
            addLine lines "  ctrs.ps() | ctrs.count()" ToneOutput
            addLine lines "  ctrs.inspect(\"name\") | ctrs.logs(\"name\")" ToneOutput
            addLine lines "  ctrs.restart(\"name\")" ToneOutput
            addLine lines "  sshfs.ls(\"/\") | sshfs.cat(\"/README.txt\")" ToneOutput
            addLine lines "  apps.list() | apps.open(\"browser\"|\"containers\"|\"ssh\"|\"linux\"|\"mobile\")" ToneOutput
            addLine lines "  linux  (open Linux Mgr — LinuxRun/1 compartments & Flatpak)" ToneOutput
            addLine lines "  store  (open App Store — Flathub & Packages/1)" ToneOutput
            addLine lines "  apps.reset(\"name\") | apps.create(\"name\")" ToneOutput
            addLine lines "  let x = 2 + 3  (simple bindings & arith)" ToneOutput
            if st.Logs.IsSome then
                addLine lines "  logs.tail(n) | logs.errors() | logs.filter(\"iwl\")" ToneOutput
                addLine lines "  logs.previous() | logs.crash() | apps.open(\"logs\")" ToneOutput
                addLine lines "  Snapshots: up to 200 records. PgUp/PgDn to scroll." ToneOutput
                addLine lines "  logs.follow()  (Esc or Ctrl+C to stop)" ToneOutput
            "help", true

        elif lo = "vars" then
            addLine lines "ctrs   : shape<Containers/1>  [ps, count, inspect, logs, restart]" ToneOk
            addLine lines "sshfs  : shape<SshFs/1>       [ls, cat]" ToneOk
            addLine lines "apps   : shape<AppManager/1>  [list, launch, activate, reset, createProfile]" ToneOk
            if st.Logs.IsSome then addLine lines "logs   : read-only [tail, follow, errors, filter, previous, crash]" ToneOk
            if vars.Count > 0 then
                for i = 0 to vars.Count - 1 do
                    let (k, v) = vars.[i]
                    addLine lines (k + " : value = " + v) ToneOutput
            "vars", true

        elif strStartsWith lo "logs." then
            match st.Logs, logCommand lo with
            | None, _ ->
                addLine lines "System log access not granted." ToneErr
                "access denied", false
            | Some _, None ->
                addLine lines "Use logs.tail(1-200), logs.filter(\"iwl\"), logs.errors(), logs.previous(), logs.crash() or logs.follow()." ToneErr
                "syntax error", false
            | Some logs, Some query ->
                let cursor = logs.Start query
                st.PendingLogs <- Some cursor
                if cursor.Live then "Live logs (Esc or Ctrl+C to stop)", true
                else "Reading logs (Esc to stop)", true

        elif lo = "clear" then
            lines.Clear()
            "cleared", true

        elif strStartsWith lo "let " then
            let rest = strTrim (cmd.Substring(4, cmd.Length - 4))
            let eq = indexOfChar rest '=' 0
            if eq <= 0 then
                addLine lines "syntax: let name = expr" ToneErr
                "syntax error", false
            else
                let name = strTrim (rest.Substring(0, eq))
                let expr = strTrim (rest.Substring(eq + 1, rest.Length - eq - 1))
                match evalArith expr vars with
                | Some v ->
                    setVar vars name v
                    addLine lines ("val " + name + " = " + v) ToneOk
                    "bound " + name, true
                | None ->
                    setVar vars name expr
                    addLine lines ("val " + name + " = " + expr) ToneOk
                    "bound " + name, true

        elif lo = "ctrs.ps()" then
            negCount.Count <- negCount.Count + 1
            match netOpt with
            | None ->
                addLine lines "ERR: no vmnet capability granted" ToneErr
                "offline", false
            | Some ep ->
                match ContainersSvc.ps ep cfg with
                | Error msg ->
                    addLine lines ("ERR ctrs.ps(): " + msg) ToneErr
                    msg, false
                | Ok items ->
                    if items.Length = 0 then
                        addLine lines "(no containers reported)" ToneWarn
                        "0 containers", true
                    else
                        addLine lines (padRight "NAME" 12 + " " + padRight "STATUS" 9 + " " + padRight "IP:PORT" 18 + " IMAGE") ToneInfo
                        for i = 0 to items.Length - 1 do
                            let c = items.[i]
                            let addr = c.Ip + ":" + string c.Port
                            let row = padRight c.Name 12 + " " + padRight c.Status 9 + " " + padRight addr 18 + " " + c.Image
                            addLine lines row (if isRunningStatus c.Status then ToneOk else ToneWarn)
                        string items.Length + " container(s)", true

        elif lo = "ctrs.count()" then
            negCount.Count <- negCount.Count + 1
            match netOpt with
            | None ->
                addLine lines "ERR: no vmnet capability granted" ToneErr
                "offline", false
            | Some ep ->
                match ContainersSvc.ps ep cfg with
                | Error msg ->
                    addLine lines ("ERR ctrs.count(): " + msg) ToneErr
                    msg, false
                | Ok items ->
                    let mutable running = 0
                    for i = 0 to items.Length - 1 do
                        if isRunningStatus items.[i].Status then running <- running + 1
                    addLine lines (string running + " running (" + string items.Length + " total)") ToneOk
                    string running + " running", true

        elif strStartsWith cmd "ctrs.inspect(" then
            negCount.Count <- negCount.Count + 1
            match extractArg cmd "ctrs.inspect(", netOpt with
            | None, _ ->
                addLine lines "syntax: ctrs.inspect(\"name\")" ToneErr
                "syntax error", false
            | Some _, None ->
                addLine lines "ERR: no vmnet capability granted" ToneErr
                "offline", false
            | Some name, Some ep ->
                match ContainersSvc.inspect ep cfg name with
                | Error msg ->
                    addLine lines ("ERR inspect: " + msg) ToneErr
                    msg, false
                | Ok text ->
                    addMultiLine lines text ToneOutput 16
                    "inspect " + name, true

        elif strStartsWith cmd "ctrs.logs(" then
            negCount.Count <- negCount.Count + 1
            match extractArg cmd "ctrs.logs(", netOpt with
            | None, _ ->
                addLine lines "syntax: ctrs.logs(\"name\")" ToneErr
                "syntax error", false
            | Some _, None ->
                addLine lines "ERR: no vmnet capability granted" ToneErr
                "offline", false
            | Some name, Some ep ->
                match ContainersSvc.logs ep cfg name with
                | Error msg ->
                    addLine lines ("ERR logs: " + msg) ToneErr
                    msg, false
                | Ok text ->
                    addMultiLine lines text ToneOutput 12
                    "logs " + name, true

        elif strStartsWith cmd "ctrs.restart(" then
            negCount.Count <- negCount.Count + 1
            match extractArg cmd "ctrs.restart(", netOpt with
            | None, _ ->
                addLine lines "syntax: ctrs.restart(\"name\")" ToneErr
                "syntax error", false
            | Some _, None ->
                addLine lines "ERR: no vmnet capability granted" ToneErr
                "offline", false
            | Some name, Some ep ->
                match ContainersSvc.restart ep cfg name with
                | Error msg ->
                    addLine lines ("ERR restart: " + msg) ToneErr
                    msg, false
                | Ok text ->
                    addMultiLine lines text ToneOk 6
                    "restarted " + name, true

        elif strStartsWith cmd "sshfs.ls(" then
            negCount.Count <- negCount.Count + 1
            match extractArg cmd "sshfs.ls(", netOpt with
            | None, _ ->
                addLine lines "syntax: sshfs.ls(\"/\")" ToneErr
                "syntax error", false
            | Some _, None ->
                addLine lines "ERR: no vmnet capability granted (SshFs/1)" ToneErr
                "offline", false
            | Some path, Some ep ->
                let target = if path.Length = 0 then "/" else path
                addLine lines ("[SshFs/1 scoped " + target + "]") ToneInfo
                match ContainersSvc.query ep cfg ("SSHFS_LS " + target) with
                | Error msg ->
                    addLine lines ("ERR sshfs.ls: " + msg) ToneErr
                    msg, false
                | Ok text ->
                    addMultiLine lines text ToneOutput 16
                    "sshfs.ls " + target, true

        elif strStartsWith cmd "sshfs.cat(" then
            negCount.Count <- negCount.Count + 1
            match extractArg cmd "sshfs.cat(", netOpt with
            | None, _ ->
                addLine lines "syntax: sshfs.cat(\"/README.txt\")" ToneErr
                "syntax error", false
            | Some _, None ->
                addLine lines "ERR: no vmnet capability granted (SshFs/1)" ToneErr
                "offline", false
            | Some path, Some ep ->
                let target = if path.Length = 0 then "/README.txt" else path
                addLine lines ("[SshFs/1 scoped " + target + "]") ToneInfo
                match ContainersSvc.query ep cfg ("SSHFS_CAT " + target) with
                | Error msg ->
                    addLine lines ("ERR sshfs.cat: " + msg) ToneErr
                    msg, false
                | Ok text ->
                    addMultiLine lines text ToneOutput 16
                    "sshfs.cat " + target, true

        elif strStartsWith cmd "apps.list(" then
            negCount.Count <- negCount.Count + 1
            if not (AppManager.clientAvailable appMgr) then
                addLine lines "ERR: AppManager/1 not wired" ToneErr
                "no appmgr", false
            else
                let items = AppManager.list appMgr
                addLine lines ("[AppManager/1 profiles: " + string items.Length + "]") ToneInfo
                for i = 0 to items.Length - 1 do
                    let p = items.[i]
                    addLine lines ("  " + p.Id + "  (" + p.Label + " · " + p.Badge + ")") ToneOutput
                "listed " + string items.Length, true

        elif strStartsWith cmd "apps.reset(" then
            negCount.Count <- negCount.Count + 1
            if not (strEndsWith cmd ")") then
                addLine lines "syntax: apps.reset(\"browser\")" ToneErr
                "syntax error", false
            else
                let innerLen = cmd.Length - 11 - 1
                let inner = if innerLen > 0 then strTrim (cmd.Substring(11, innerLen)) else ""
                let appRaw =
                    if inner.Length >= 2 && ((inner.[0] = '"' && inner.[inner.Length - 1] = '"') || (inner.[0] = '\'' && inner.[inner.Length - 1] = '\'')) then
                        inner.Substring(1, inner.Length - 2)
                    else inner
                match launchCodeOf appRaw with
                | None ->
                    addLine lines ("unknown app: " + appRaw) ToneErr
                    "unknown app", false
                | Some (profileId, label) ->
                    if not (AppManager.clientAvailable appMgr) then
                        addLine lines "ERR: AppManager/1 not wired" ToneErr
                        "no appmgr", false
                    elif AppManager.reset appMgr profileId then
                        addLine lines ("Reset profile " + label + " (blocks zeroed)") ToneOk
                        "reset " + label, true
                    else
                        addLine lines ("AppManager/1 reset denied: " + profileId) ToneWarn
                        "denied", false

        elif strStartsWith cmd "apps.create(" then
            negCount.Count <- negCount.Count + 1
            if not (strEndsWith cmd ")") then
                addLine lines "syntax: apps.create(\"browser\")" ToneErr
                "syntax error", false
            else
                let innerLen = cmd.Length - 12 - 1
                let inner = if innerLen > 0 then strTrim (cmd.Substring(12, innerLen)) else ""
                let appRaw =
                    if inner.Length >= 2 && ((inner.[0] = '"' && inner.[inner.Length - 1] = '"') || (inner.[0] = '\'' && inner.[inner.Length - 1] = '\'')) then
                        inner.Substring(1, inner.Length - 2)
                    else inner
                match launchCodeOf appRaw with
                | None ->
                    addLine lines ("unknown app: " + appRaw) ToneErr
                    "unknown app", false
                | Some (profileId, label) ->
                    if not (AppManager.clientAvailable appMgr) then
                        addLine lines "ERR: AppManager/1 not wired" ToneErr
                        "no appmgr", false
                    else
                        let n = AppManager.createProfile appMgr profileId
                        if n > 0 then
                            addLine lines ("Created profile " + label + " #" + string n) ToneOk
                            "created " + label + " #" + string n, true
                        else
                            addLine lines ("AppManager/1 create denied: " + profileId) ToneWarn
                            "denied", false

        elif lo = "linux" then
            negCount.Count <- negCount.Count + 1
            if not (AppManager.clientAvailable appMgr) then
                addLine lines "ERR: AppManager/1 not wired" ToneErr
                "no appmgr", false
            elif AppManager.activate appMgr "linux-mgr" 1 then
                addLine lines "Activated Linux Mgr (AppManager/1)" ToneOk
                "activated linux-mgr", true
            else
                addLine lines "Linux Mgr unavailable via AppManager/1" ToneWarn
                "unavailable", false

        elif lo = "store" then
            negCount.Count <- negCount.Count + 1
            if not (AppManager.clientAvailable appMgr) then
                addLine lines "ERR: AppManager/1 not wired" ToneErr
                "no appmgr", false
            elif AppManager.activate appMgr "app-store" 1 then
                addLine lines "Activated App Store (AppManager/1)" ToneOk
                "activated app-store", true
            else
                addLine lines "App Store unavailable via AppManager/1" ToneWarn
                "unavailable", false

        elif strStartsWith cmd "apps.open(" then
            negCount.Count <- negCount.Count + 1
            if not (strEndsWith cmd ")") then
                addLine lines "syntax: apps.open(\"browser\")" ToneErr
                "syntax error", false
            else
                let innerLen = cmd.Length - 10 - 1
                let inner = if innerLen > 0 then strTrim (cmd.Substring(10, innerLen)) else ""
                let comma = indexOfChar inner ',' 0
                let firstRaw = if comma >= 0 then strTrim (inner.Substring(0, comma)) else inner
                let appRaw =
                    if firstRaw.Length >= 2 && ((firstRaw.[0] = '"' && firstRaw.[firstRaw.Length - 1] = '"') || (firstRaw.[0] = '\'' && firstRaw.[firstRaw.Length - 1] = '\'')) then
                        firstRaw.Substring(1, firstRaw.Length - 2)
                    else firstRaw
                match launchCodeOf appRaw with
                | None ->
                    addLine lines ("unknown app: " + appRaw + " (try browser, containers, ssh, linux, mobile)") ToneErr
                    "unknown app", false
                | Some (profileId, label) ->
                    if not (AppManager.clientAvailable appMgr) then
                        addLine lines "ERR: AppManager/1 not wired" ToneErr
                        "no appmgr", false
                    elif AppManager.activate appMgr profileId 1 then
                        addLine lines ("Activated " + label + " (AppManager/1)") ToneOk
                        "activated " + label, true
                    else
                        addLine lines ("AppManager/1 denied or unavailable: " + profileId) ToneWarn
                        "unavailable", false

        else
            match evalArith cmd vars with
            | Some v ->
                addLine lines ("=> " + v) ToneOk
                "ok", true
            | None ->
                addLine lines ("unknown command: " + cmd + " (type 'help')") ToneErr
                "unknown command", false

// ============================================================================
// Worker loop & spawn wiring
// ============================================================================

let private run (gpuPort: GpuPort, winW: int, winH: int, netOpt: NetEndpoint option, cfg: ContainersSvc.Config, sshHost: string, sshPort: int, sshUser: string, appMgr: AppManager.Client, monoBuf: FrozenBuf, initCmds: string[], logs: DinahLogs.Access option) =
    bufCapStrict ()
    let (uiRegFonts, uiBoldFonts, textRegFonts, textBoldFonts, hasMono) = loadFonts monoBuf
    let safeW = max 240 winW
    let safeH = max 160 winH

    match RawSurface.openClient gpuPort safeW safeH with
    | None ->
        putS "[DINAH-REPL] FAIL window open\n"
    | Some surface ->
        let mutable netReady = false
        let activeNet =
            match netOpt with
            | Some ep ->
                if WebNet.init ep then
                    netReady <- true
                    Some ep
                else
                    None
            | None -> None

        let lines = ResizeArray<ReplLine>()
        let vars = ResizeArray<string * string>()
        let history = ResizeArray<string>()
        let negCount = { Count = 0 }
        let mutable histIdx = -1

        let st =
            { WinW = safeW
              WinH = safeH
              UiRegFonts = uiRegFonts
              UiBoldFonts = uiBoldFonts
              TextRegFonts = textRegFonts
              TextBoldFonts = textBoldFonts
              Raster = Raster.create ()
              Hits = ResizeArray<HitBox>()
              HoverId = HitNone
              Input = ""
              Logs = logs
              PendingLogs = None
              ScrollRows = 0
              PageRows = 1
              StatusText = if netReady then "vmnet online" else "offline mode"
              StatusOk = netReady
              NetReady = netReady
              NegCount = 0
              HasMono = hasMono
              Dirty = true }

        let runAndRecord (rawCmd: string) (addToHistory: bool) =
            if addToHistory && (strTrim rawCmd).Length > 0 then
                if history.Count >= MaxHistory then history.RemoveAt 0
                history.Add rawCmd
            histIdx <- history.Count
            st.PendingLogs <- None
            st.ScrollRows <- 0
            let (statusMsg, ok) = evalCommand st cfg sshHost sshPort sshUser appMgr activeNet lines vars rawCmd negCount
            st.StatusText <- statusMsg
            st.StatusOk <- ok
            st.NegCount <- negCount.Count
            st.Dirty <- true

        addLine lines "rbt-os Dinah REPL  (shape-cached CapRpc)" ToneInfo
        addLine lines ("Bounds: ctrs=" + cfg.Host + ":" + string cfg.Port + "  sshfs=" + sshHost) ToneMuted
        addLine lines "Click a toolbar button above or type 'help' below (Up/Down for history)." ToneMuted
        addLine lines "" ToneOutput

        // Pre-run InitialCommands while keeping the prompt live afterwards
        for i = 0 to initCmds.Length - 1 do
            let ic = initCmds.[i]
            if (strTrim ic).Length > 0 then
                runAndRecord ic true

        histIdx <- history.Count
        presentUi surface st lines |> ignore
        putS "[DINAH-REPL] ready\n"

        let mutable pointerX = 0
        let mutable pointerY = 0
        let mutable running = true
        while running do
            let ev =
                match st.Logs, st.PendingLogs with
                | Some access, Some cursor ->
                    let ready = Choose(Wrap(RawSurface.inputReady surface, fun _ -> 0), access.Ready cursor)
                    if syncUntil ready deadlineNever <> 0 && access.Step cursor then
                        DinahLogs.emit cursor (fun level text ->
                            let tone = if level >= 4 then ToneErr elif level = 3 then ToneWarn elif level < 2 then ToneMuted else ToneOutput
                            addLine lines text tone)
                        if not cursor.Live then st.PendingLogs <- None
                        st.Dirty <- true
                    RawSurface.tryPoll surface
                | _ -> RawSurface.pollUntil surface deadlineNever
            match ev.Scalar with
            | -1 | 0x06000000 -> running <- false
            | s when (s >>> 24) = 0x02 ->
                pointerX <- s &&& 0xFFF
                pointerY <- (s >>> 12) &&& 0xFFF
                let newHover = hitTest st.Hits pointerX pointerY
                if newHover <> st.HoverId then
                    st.HoverId <- newHover
                    st.Dirty <- true
            | BtnLeftDown ->
                match hitTest st.Hits pointerX pointerY with
                | HitCtrsPs -> runAndRecord "ctrs.ps()" true
                | HitSshfsLs -> runAndRecord "sshfs.ls(\"/\")" true
                | HitSshfsCat -> runAndRecord "sshfs.cat(\"/README.txt\")" true
                | HitInspectPg -> runAndRecord "ctrs.inspect(\"postgres\")" true
                | HitClear ->
                    st.PendingLogs <- None
                    st.ScrollRows <- 0
                    lines.Clear()
                    st.StatusText <- "cleared"
                    st.StatusOk <- true
                    st.Dirty <- true
                | HitEval ->
                    let submitted = st.Input
                    st.Input <- ""
                    runAndRecord submitted true
                | _ -> ()
            | key when key >>> 16 = 0x101 ->
                let code = key &&& 0xFFFF
                let shift = (ev.Mods &&& 0x22) <> 0
                match code with
                | 1 | 46 when st.PendingLogs.IsSome && (code = 1 || ev.Mods &&& 0x11 <> 0) ->
                    st.PendingLogs <- None
                    addLine lines "(stopped)" ToneMuted
                    st.Dirty <- true
                | 104 | 109 -> // Page Up / Down
                    if code = 104 then
                        st.PendingLogs <- None
                        st.ScrollRows <- st.ScrollRows + st.PageRows
                    else st.ScrollRows <- max 0 (st.ScrollRows - st.PageRows)
                    st.Dirty <- true
                | 28 -> // Enter
                    let submitted = st.Input
                    st.Input <- ""
                    runAndRecord submitted true
                | 14 -> // Backspace
                    if st.Input.Length > 0 then
                        st.Input <- st.Input.Substring(0, st.Input.Length - 1)
                        st.Dirty <- true
                | 103 -> // Up arrow
                    if history.Count > 0 && histIdx > 0 then
                        histIdx <- histIdx - 1
                        st.Input <- history.[histIdx]
                        st.Dirty <- true
                | 108 -> // Down arrow
                    if history.Count > 0 then
                        if histIdx < history.Count - 1 then
                            histIdx <- histIdx + 1
                            st.Input <- history.[histIdx]
                        else
                            histIdx <- history.Count
                            st.Input <- ""
                        st.Dirty <- true
                | _ ->
                    match evdevToAscii code shift with
                    | Some ch when st.Input.Length < MaxInputLen ->
                        st.Input <- st.Input + string ch
                        st.Dirty <- true
                    | _ -> ()
            | _ -> ()

            if st.Dirty then
                presentUi surface st lines |> ignore

        RawSurface.retire surface
        AppManager.closeClient appMgr
        if netReady then
            match netOpt with
            | Some ep -> netCloseEndpoint ep
            | None -> ()

let start (gpuPort: GpuPort) (winW: int) (winH: int) (env: Env) : ProcIdentity =
    let abort child =
        endpointAbort child
        if env.MonoBuf <> noFrozenBuf then bufFrozenReclaim env.MonoBuf child
    let id =
        spawnWithWiring "dinah-repl" 0 (heapSize 16777216L<bytes>) 524288L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                let movedAppMgr =
                    if AppManager.clientAvailable env.AppMgr then AppManager.moveClient env.AppMgr child
                    else AppManager.emptyClient
                if not (gpuPortAvailable boundGpu) then None
                elif env.MonoBuf <> noFrozenBuf && not (bufFrozenShare env.MonoBuf child) then None
                else
                    let boundNet =
                        match env.NetFactory with
                        | Some f -> Some (netWebDelegate f child)
                        | None -> None
                    Some (boundGpu, winW, winH, boundNet, env.ContainersCfg, env.SshHost, env.SshPort, env.SshUser, movedAppMgr, env.MonoBuf, env.InitialCommands, env.Logs))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        AppManager.closeClient env.AppMgr
        putS "[DINAH-REPL] FAIL spawn\n"
    id
